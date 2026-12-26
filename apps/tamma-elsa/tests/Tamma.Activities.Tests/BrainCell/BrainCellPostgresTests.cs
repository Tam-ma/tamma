using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.EntityFrameworkCore.Extensions;
using Elsa.EntityFrameworkCore.Modules.Management;
using Elsa.EntityFrameworkCore.Modules.Runtime;
using Elsa.Extensions;
using Elsa.Scheduling;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Real PostgreSQL 16 integration tests for #914 / #916 (activated when <c>TAMMA_PG_TEST_CONN</c>
/// is set; in CI run by the dedicated PostgreSQL 16 job where skipped tests fail the job).
/// Covers:
/// (1) Claim-fence schema creation in <c>"Elsa"</c> under a restricted role with NO rights on <c>public</c>,
///     fail-closed health check on permission error, and two-process simultaneous startup;
/// (2) <c>pg_terminate_backend</c> lock loss + transactional <c>FOR UPDATE</c> claim fencing across
///     state, bookmarks (save + delete), child runs, and remote events;
/// (3) Real <c>SIGKILL</c> after coded fan-out child creation before parent save;
/// (4) <see cref="BrainCellSeatEraser"/> &amp; retention claim fencing, tombstones, pruning, and unknown-id non-creation;
/// (5) Real <c>SIGKILL</c> pre-save approve -&gt; decline (store shows only decline) and post-save pre-flush -&gt; continue;
/// (6) Missing <c>Elsa.Delay</c> timeout bookmark repair on PostgreSQL.
/// </summary>
[TestFixture]
[Category("Postgres")]
public class BrainCellPostgresTests
{
    public const string ConnEnvVar = "TAMMA_PG_TEST_CONN";

    private static string RequireConnStr()
    {
        var conn = Environment.GetEnvironmentVariable(ConnEnvVar);
        if (string.IsNullOrWhiteSpace(conn))
            Assert.Ignore($"{ConnEnvVar} is not set.");
        return conn!;
    }

    internal static InternalCaller CallerFor(CellPool pool, string seatId = "seat-pg-916") => new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = seatId,
        SeatTier = SeatTier.Pro,
        Pool = pool,
    };

    internal static StepReceipt ValidReceipt() => new()
    {
        Status = ReceiptStatus.Succeeded,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
    };

    internal static BrainFlowFile MakeGateCatalogFlow(string id)
    {
        var specJson = """
        {
          "stages": [
            { "stage_id": "first", "title": "First", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "ask", "title": "Ask", "role": "developer", "kind": "gate", "max_retries": 0, "timeout": "none" },
            { "stage_id": "last", "title": "Last", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        var json = JsonNode.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson(
            id, id, new[] { "desktop", "saas" },
            JsonSerializer.Deserialize<CatalogFlowSpec>(specJson)!, "1.0.0"))!.AsObject();
        return BrainFlowCatalog.Parse(json.ToJsonString());
    }

    internal static async Task<(ServiceProvider Sp, List<IHostedService> Hosted, PostgresRunClaimFence Fence)> BuildPgHostAsync(
        string connStr,
        CellPool pool,
        string? eventApiUrl = null,
        HttpMessageHandler? eventHandler = null,
        Action<IServiceCollection>? customize = null,
        IInterceptor? extraSaveInterceptor = null,
        BrainFlowFile[]? extraCatalogFlows = null)
    {
        IServiceCollection services = new ServiceCollection();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Warning));
        services.AddSingleton(TimeProvider.System);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["ConnectionStrings:DefaultConnection"] = connStr,
                ["Tamma:ApiUrl"] = eventApiUrl ?? "http://tamma.test",
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton<ICellCapabilityPolicy>(
            pool == CellPool.Desktop ? CellCapabilityPolicy.Desktop : CellCapabilityPolicy.Saas);
        services.AddSingleton<WorkflowSeedReadiness>();

        IDistributedLockProvider distLock = new PostgresAdvisoryDistributedLockProvider(connStr, maxPoolSize: 16);
        services.AddSingleton(distLock);

        var fence = new PostgresRunClaimFence(connStr);
        var saveInterceptor = new RunClaimFencingSaveChangesInterceptor();
        var cmdInterceptor = new RunClaimFencingCommandInterceptor();
        services.AddSingleton<IRunClaimFence>(fence);
        services.AddSingleton(fence);

        if (eventHandler is not null)
        {
            services.AddSingleton(_ => new TammaApiClient(
                new HttpClient(eventHandler), NullLogger<TammaApiClient>.Instance, config));
        }
        else if (!string.IsNullOrWhiteSpace(eventApiUrl))
        {
            services.AddSingleton(_ => new TammaApiClient(
                new HttpClient { BaseAddress = new Uri(eventApiUrl) }, NullLogger<TammaApiClient>.Instance, config));
        }

        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement(m => m.UseEntityFrameworkCore(ef =>
            {
                ef.UsePostgreSql(connStr);
                var orig = ef.DbContextOptionsBuilder;
                ef.DbContextOptionsBuilder = (sp, db) =>
                {
                    orig(sp, db);
                    if (extraSaveInterceptor is not null)
                        db.AddInterceptors(saveInterceptor, cmdInterceptor, extraSaveInterceptor);
                    else
                        db.AddInterceptors(saveInterceptor, cmdInterceptor);
                };
                ef.RunMigrations = true;
            }));
            elsa.UseWorkflowRuntime(r =>
            {
                r.UseEntityFrameworkCore(ef =>
                {
                    ef.UsePostgreSql(connStr);
                    var orig = ef.DbContextOptionsBuilder;
                    ef.DbContextOptionsBuilder = (sp, db) =>
                    {
                        orig(sp, db);
                        db.AddInterceptors(saveInterceptor, cmdInterceptor);
                    };
                    ef.RunMigrations = true;
                });
                r.DistributedLockProvider = _ => distLock;
            });
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        services.AddSingleFireScheduler();

        var runtimeDesc = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(runtimeDesc);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowRuntime),
            sp =>
            {
                var inner = runtimeDesc switch
                {
                    { ImplementationInstance: IWorkflowRuntime i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowRuntime)f(sp),
                    { ImplementationType: { } t } => (IWorkflowRuntime)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException(),
                };
                return new DistributedLockingWorkflowRuntime(
                    inner,
                    sp.GetRequiredService<IDistributedLockProvider>(),
                    sp.GetRequiredService<BrainCellInstanceLocks>(),
                    TimeSpan.FromSeconds(15),
                    sp.GetService<IWorkflowScheduler>(),
                    claimFence: sp.GetRequiredService<IRunClaimFence>(),
                    events: sp.GetService<TammaApiClient>(),
                    capabilities: sp.GetService<ICellCapabilityPolicy>());
            },
            runtimeDesc.Lifetime));

        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true,
            Pool = pool,
            CellId = "pg-test-cell",
            Key = new byte[32],
            PackVersion = "tamma-elsa@pg-test",
            EnableFullV3 = true,
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddScoped<BrainCellSeatEraser>();
        customize?.Invoke(services);

        var sp = services.BuildServiceProvider();
        var hosted = sp.GetServices<IHostedService>().ToList();
        foreach (var h in hosted) await h.StartAsync(CancellationToken.None);

        await fence.EnsureSchemaAsync(CancellationToken.None);
        if (extraCatalogFlows is { Length: > 0 })
        {
            var seeder = new WorkflowSeeder(
                sp.GetRequiredService<IServiceScopeFactory>(),
                config,
                NullLogger<WorkflowSeeder>.Instance,
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<WorkflowSeedReadiness>(),
                distLock,
                claimFence: fence);
            await seeder.SeedLocalFlowsAsync(
                extraCatalogFlows,
                sp.GetRequiredService<BrainFlowStoreState>(),
                CancellationToken.None);
        }
        else
        {
            await SampleFlowCell.SeedAsync(sp);
        }
        sp.GetRequiredService<WorkflowSeedReadiness>().MarkReady();

        return (sp, hosted, fence);
    }

    internal static async Task StopPgHostAsync(ServiceProvider sp, List<IHostedService> hosted)
    {
        foreach (var h in Enumerable.Reverse(hosted))
        {
            try { await h.StopAsync(CancellationToken.None); } catch { }
        }
        await sp.DisposeAsync();
    }

    // ── (1) Restricted role (no right on public) + fail-closed health ───

    [Test]
    public async Task Restricted_role_without_create_on_public_creates_claim_table_in_Elsa_and_unauthorized_role_fails_health()
    {
        var adminConnStr = RequireConnStr();
        // Ensure Elsa migrations ran at least once so schema "Elsa" exists.
        var (bootSp, bootHosted, _) = await BuildPgHostAsync(adminConnStr, CellPool.Desktop);
        await StopPgHostAsync(bootSp, bootHosted);

        const string elsaOnlyRole = "tamma_r3_elsa_only";
        const string noDdlRole = "tamma_r3_no_ddl";
        const string rolePass = "tamma_r3_throwaway_pass";

        var baseBuilder = new NpgsqlConnectionStringBuilder(adminConnStr);
        var elsaOnlyConn = new NpgsqlConnectionStringBuilder(adminConnStr) { Username = elsaOnlyRole, Password = rolePass, Pooling = false }.ConnectionString;
        var noDdlConn = new NpgsqlConnectionStringBuilder(adminConnStr) { Username = noDdlRole, Password = rolePass, Pooling = false }.ConnectionString;

        await using (var admin = new NpgsqlConnection(adminConnStr))
        {
            await admin.OpenAsync();
            await ExecAsync(admin, """DROP TABLE IF EXISTS "Elsa"."tamma_brain_run_claims";""");
            await ExecAsync(admin, "REVOKE CREATE ON SCHEMA public FROM PUBLIC;");
            await ExecAsync(admin, $"""
                DO $$ BEGIN
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{elsaOnlyRole}') THEN
                        CREATE ROLE {elsaOnlyRole} LOGIN PASSWORD '{rolePass}';
                    END IF;
                    IF NOT EXISTS (SELECT 1 FROM pg_roles WHERE rolname = '{noDdlRole}') THEN
                        CREATE ROLE {noDdlRole} LOGIN PASSWORD '{rolePass}';
                    END IF;
                END $$;
                """);
            await ExecAsync(admin, $"GRANT CONNECT ON DATABASE \"{baseBuilder.Database}\" TO {elsaOnlyRole}, {noDdlRole};");
            await ExecAsync(admin, $"REVOKE ALL ON SCHEMA public FROM {elsaOnlyRole}, {noDdlRole};");
            await ExecAsync(admin, $"GRANT USAGE, CREATE ON SCHEMA \"Elsa\" TO {elsaOnlyRole};");
            await ExecAsync(admin, $"GRANT SELECT ON ALL TABLES IN SCHEMA \"Elsa\" TO {elsaOnlyRole};");
            await ExecAsync(admin, $"GRANT USAGE ON SCHEMA \"Elsa\" TO {noDdlRole};");
            await ExecAsync(admin, $"REVOKE CREATE ON SCHEMA \"Elsa\" FROM {noDdlRole};");
        }

        try
        {
            // 1. Role WITHOUT CREATE on "Elsa" or public: WorkflowSeeder fails closed and /health returns 503!
            var noDdlFence = new PostgresRunClaimFence(noDdlConn);
            var readiness = new WorkflowSeedReadiness();
            var flowState = new BrainFlowStoreState(new BrainFlowStoreOptions());
            var options = new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "no-ddl-cell", Key = new byte[32] };
            var services = new ServiceCollection().BuildServiceProvider();
            var seeder = new WorkflowSeeder(
                services.GetRequiredService<IServiceScopeFactory>(),
                new ConfigurationBuilder().Build(),
                NullLogger<WorkflowSeeder>.Instance,
                options,
                readiness,
                claimFence: noDdlFence);

            await seeder.RunSeedLoopAsync(maxAttempts: 3, retryDelay: TimeSpan.FromMilliseconds(50), CancellationToken.None);

            noDdlFence.IsReady.Should().BeFalse();
            readiness.IsReady.Should().BeFalse();
            readiness.HasFailed.Should().BeTrue();
            readiness.FailureReason.Should().Be("claim_fence_failed");

            var healthResult = (Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<Dictionary<string, object?>>)
                BrainCellEndpoints.Health(options, flowState, readiness);
            healthResult.StatusCode.Should().Be(503);
            healthResult.Value!["ready"].Should().Be(false);
            healthResult.Value!["reason"].Should().Be("claim_fence_failed");

            // 2. Role WITH CREATE on "Elsa" and ZERO rights on public: creates table in "Elsa" cleanly!
            var elsaOnlyFence = new PostgresRunClaimFence(elsaOnlyConn);
            await elsaOnlyFence.EnsureSchemaAsync(CancellationToken.None);
            elsaOnlyFence.IsReady.Should().BeTrue();

            var acq = (await elsaOnlyFence.AcquireAsync("role-test-inst", createIfMissing: true, CancellationToken.None))!;
            acq.Generation.Should().Be(1);
            await elsaOnlyFence.RecordBookmarkClaimAsync("role-test-inst", acq.Generation, "bm-1", CancellationToken.None);
            (await elsaOnlyFence.IsCurrentAsync("role-test-inst", acq.Generation, CancellationToken.None)).Should().BeTrue();

            // 3. Once table exists, even a role with NO CREATE privilege anywhere succeeds (checks existence first)!
            await using (var admin = new NpgsqlConnection(adminConnStr))
            {
                await admin.OpenAsync();
                await ExecAsync(admin, $"GRANT SELECT, INSERT, UPDATE, DELETE ON \"Elsa\".\"tamma_brain_run_claims\" TO {noDdlRole};");
            }
            var existingOnlyFence = new PostgresRunClaimFence(noDdlConn);
            await existingOnlyFence.EnsureSchemaAsync(CancellationToken.None);
            existingOnlyFence.IsReady.Should().BeTrue();
        }
        finally
        {
            await using var admin = new NpgsqlConnection(adminConnStr);
            await admin.OpenAsync();
            await ExecAsync(admin, """DROP TABLE IF EXISTS "Elsa"."tamma_brain_run_claims";""");
            await ExecAsync(admin, "GRANT CREATE ON SCHEMA public TO PUBLIC;");
            await ExecAsync(admin, $"REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA \"Elsa\" FROM {elsaOnlyRole}, {noDdlRole};");
            await ExecAsync(admin, $"REVOKE ALL PRIVILEGES ON SCHEMA \"Elsa\" FROM {elsaOnlyRole}, {noDdlRole};");
            await ExecAsync(admin, $"REVOKE ALL PRIVILEGES ON DATABASE \"{baseBuilder.Database}\" FROM {elsaOnlyRole}, {noDdlRole};");
            await ExecAsync(admin, $"DROP ROLE IF EXISTS {elsaOnlyRole};");
            await ExecAsync(admin, $"DROP ROLE IF EXISTS {noDdlRole};");
        }
    }

    // ── (2) Two OS processes starting simultaneously ────────────────────

    [Test]
    public async Task Two_processes_starting_simultaneously_create_claim_table_once_under_advisory_lock()
    {
        var connStr = RequireConnStr();
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await ExecAsync(conn, """DROP TABLE IF EXISTS "Elsa"."tamma_brain_run_claims";""");
        }

        var p1 = StartWorkerProcess(connStr, "ensure-schema", "");
        var p2 = StartWorkerProcess(connStr, "ensure-schema", "");
        await Task.WhenAll(p1.WaitForExitAsync(), p2.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(60));

        var out1 = await p1.StandardOutput.ReadToEndAsync();
        var err1 = await p1.StandardError.ReadToEndAsync();
        var out2 = await p2.StandardOutput.ReadToEndAsync();
        var err2 = await p2.StandardError.ReadToEndAsync();
        p1.ExitCode.Should().Be(0, $"worker 1 failed:\n{out1}\n{err1}");
        p2.ExitCode.Should().Be(0, $"worker 2 failed:\n{out2}\n{err2}");

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.tables
                    WHERE table_schema = 'Elsa' AND table_name = 'tamma_brain_run_claims'
                );
                """, conn);
            (await cmd.ExecuteScalarAsync()).Should().Be(true);
        }
    }

    // ── (3) Real pg_terminate_backend + durable transactional fencing ───

    [Test]
    public async Task Pg_terminate_backend_fences_stale_writer_across_state_bookmarks_children_and_events()
    {
        var connStr = RequireConnStr();
        var pausedAfterClaim = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var releaseA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var sinkA = new CaptureHandler();
        var sinkB = new CaptureHandler();

        var (spA, hostedA, fenceA) = await BuildPgHostAsync(connStr, CellPool.Saas, eventHandler: sinkA, customize: services =>
        {
            var bmDesc = services.Last(d => d.ServiceType == typeof(IBookmarkStore));
            services.Remove(bmDesc);
            services.Add(new ServiceDescriptor(
                typeof(IBookmarkStore),
                sp =>
                {
                    var inner = bmDesc.ImplementationFactory is not null
                        ? (IBookmarkStore)bmDesc.ImplementationFactory(sp)
                        : (IBookmarkStore)ActivatorUtilities.CreateInstance(sp, bmDesc.ImplementationType!);
                    return new PauseAfterClaimBookmarkStore(inner, pausedAfterClaim, releaseA.Task);
                },
                bmDesc.Lifetime));
        });
        var (spB, hostedB, _) = await BuildPgHostAsync(connStr, CellPool.Saas, eventHandler: sinkB);
        var caller = CallerFor(CellPool.Saas);

        try
        {
            InternalCellDirectiveResponse start;
            using (var scope = spB.CreateScope())
            {
                var b = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var r = await b.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-term-" + Guid.NewGuid().ToString("N")[..8],
                    Caller = caller,
                    WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                    Issue = new IssueContext { Title = "Fencing test", Summary = string.Empty, Labels = new() { "fanout:2", "tamma:chore" }, Language = "csharp" },
                    ProtocolVersion = "v2",
                }, default);
                r.Ok.Should().BeTrue($"{r.StatusCode} {r.Error}");
                start = r.Value!;
            }

            var req = new InternalCellNextStepRequest
            {
                RunId = "run-pg-term",
                Caller = caller,
                ElsaInstanceId = start.ElsaInstanceId,
                BookmarkToken = start.BookmarkToken,
                StepSeq = 1,
                StageId = "plan",
                Receipt = ValidReceipt(),
            };

            var taskA = Task.Run(async () =>
            {
                using var scope = spA.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                    .NextStepAsync(req, CancellationToken.None);
            });
            await pausedAfterClaim.Task.WaitAsync(TimeSpan.FromSeconds(15));

            var killed = await TerminateAdvisoryLockBackendAsync(connStr, start.ElsaInstanceId);
            killed.Should().Be(1);

            BrainCellResult<InternalCellDirectiveResponse> resB;
            using (var scope = spB.CreateScope())
            {
                resB = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                    .NextStepAsync(req, CancellationToken.None);
            }
            resB.Ok.Should().BeTrue($"{resB.StatusCode} {resB.Error}");
            ((InternalCellDecision.SpawnSubWorkflows)resB.Value!.Decision).Body.Children.Should().HaveCount(2);

            releaseA.TrySetResult();
            var resA = await taskA;
            (resA.Ok, resA.StatusCode, resA.Error).Should().Be((false, 503, "instance_unavailable"));

            // Prove transactional FOR UPDATE fencing even when CancellationToken is NOT cancelled!
            using (WorkflowRunClaimContext.Push(new RunClaimLease(start.ElsaInstanceId, 1, CancellationToken.None, fenceA)))
            {
                using var scope = spA.CreateScope();
                var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();

                var loaded = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = start.ElsaInstanceId }))!;
                loaded.WorkflowState.Properties["Tamma:StaleWrite"] = "bad";
                await FluentActions.Awaiting(() => instStore.SaveAsync(loaded, CancellationToken.None).AsTask())
                    .Should().ThrowAsync<RunClaimLostException>();

                await FluentActions.Awaiting(() => bmStore.SaveAsync(new StoredBookmark
                {
                    Id = "stale-bm-from-a",
                    Name = "tamma-brain-step",
                    WorkflowInstanceId = start.ElsaInstanceId,
                    Hash = "stale",
                    CreatedAt = DateTimeOffset.UtcNow,
                }, CancellationToken.None).AsTask()).Should().ThrowAsync<RunClaimLostException>();

                await FluentActions.Awaiting(() => bmStore.DeleteAsync(
                    new BookmarkFilter { WorkflowInstanceId = start.ElsaInstanceId }, CancellationToken.None).AsTask())
                    .Should().ThrowAsync<RunClaimLostException>();

                await FluentActions.Awaiting(() => instStore.SaveAsync(new WorkflowInstance
                {
                    Id = "stale-child-from-a",
                    DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                    DefinitionVersionId = loaded.DefinitionVersionId,
                    ParentWorkflowInstanceId = start.ElsaInstanceId,
                    Status = WorkflowStatus.Running,
                    SubStatus = WorkflowSubStatus.Suspended,
                    CreatedAt = DateTimeOffset.UtcNow,
                    UpdatedAt = DateTimeOffset.UtcNow,
                }, CancellationToken.None).AsTask()).Should().ThrowAsync<RunClaimLostException>();

                (await EventPersistenceMiddleware.FlushFence.Value!(CancellationToken.None)).Should().BeFalse();
            }

            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            var children = Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "ParentWorkflowInstanceId" = @id""", ("id", start.ElsaInstanceId)));
            var parentBms = Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id""", ("id", start.ElsaInstanceId)));
            var claimGen = Convert.ToInt64(await ScalarAsync(conn, """SELECT generation FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", start.ElsaInstanceId)));
            var data = (string)(await ScalarAsync(conn, """SELECT "Data" FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", start.ElsaInstanceId)))!;

            claimGen.Should().Be(2);
            children.Should().Be(2);
            parentBms.Should().Be(1);
            data.Should().NotContain("Tamma:StaleWrite");
            sinkA.Events.Should().BeEmpty();
            sinkB.Events.Select(e => e.Id).Should().OnlyHaveUniqueItems();
        }
        finally
        {
            await StopPgHostAsync(spA, hostedA);
            await StopPgHostAsync(spB, hostedB);
        }
    }

    // ── (4) Real SIGKILL after coded SpawnAsync created children ────────

    [Test]
    public async Task Real_SIGKILL_after_coded_fanout_children_created_reuses_exact_same_children_on_continue()
    {
        var connStr = RequireConnStr();
        var (sp, hosted, _) = await BuildPgHostAsync(connStr, CellPool.Desktop);
        var caller = CallerFor(CellPool.Desktop);
        try
        {
            InternalCellDirectiveResponse start;
            using (var scope = sp.CreateScope())
            {
                var r = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-fanout-kill-" + Guid.NewGuid().ToString("N")[..8],
                    Caller = caller,
                    WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                    Issue = new IssueContext { Title = "Fanout kill", Summary = string.Empty, Labels = new() { "fanout:2", "tamma:chore" }, Language = "csharp" },
                    ProtocolVersion = "v2",
                }, default);
                r.Ok.Should().BeTrue($"{r.StatusCode} {r.Error}");
                start = r.Value!;
            }

            var marker = Path.Combine(Path.GetTempPath(), $"tamma-fanout-kill-{Guid.NewGuid():N}.txt");
            var worker = StartWorkerProcess(connStr, "kill-fanout", $"{start.ElsaInstanceId}|{start.BookmarkToken}|{marker}");
            try
            {
                await WaitForFileAsync(marker, worker, TimeSpan.FromSeconds(45));
                worker.Kill(entireProcessTree: true);
                await worker.WaitForExitAsync();
            }
            finally
            {
                if (File.Exists(marker)) File.Delete(marker);
            }

            var beforeIds = await ChildIdsAsync(connStr, start.ElsaInstanceId);
            beforeIds.Should().HaveCount(2);

            using (var scope = sp.CreateScope())
            {
                var cont = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = "run-pg-fanout-kill",
                    ElsaInstanceId = start.ElsaInstanceId,
                    Caller = caller,
                }, default);
                cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
                var spawned = ((InternalCellDecision.SpawnSubWorkflows)cont.Value!.Decision).Body.Children;
                spawned.Select(c => c.ElsaInstanceId).OrderBy(x => x, StringComparer.Ordinal).Should().Equal(beforeIds);
            }

            (await ChildIdsAsync(connStr, start.ElsaInstanceId)).Should().Equal(beforeIds);
        }
        finally
        {
            await StopPgHostAsync(sp, hosted);
        }
    }

    // ── (5) Eraser/retention claims, tombstones, pruning, unknown ids ───

    [Test]
    public async Task Seat_eraser_and_retention_fence_stale_writers_leave_tombstones_prune_old_ones_and_skip_unknown_ids()
    {
        var connStr = RequireConnStr();
        var (sp, hosted, fence) = await BuildPgHostAsync(connStr, CellPool.Desktop);
        var seatId = "seat-erase-" + Guid.NewGuid().ToString("N")[..8];
        var caller = CallerFor(CellPool.Desktop, seatId);
        try
        {
            // Unknown id must NOT create a row in "Elsa"."tamma_brain_run_claims".
            var unknownId = "unknown-pg-" + Guid.NewGuid().ToString("N")[..12];
            using (var scope = sp.CreateScope())
            {
                var r = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = "run-unknown",
                    ElsaInstanceId = unknownId,
                    Caller = caller,
                }, default);
                (r.Ok, r.StatusCode, r.Error).Should().Be((false, 404, "unknown_instance"));
            }

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", unknownId)))
                    .Should().Be(0, "unknown ids must never create claim rows");
            }

            // Start a run, grab a stale writer generation (gen=1), then erase the seat.
            InternalCellDirectiveResponse run;
            WorkflowInstance snapshot;
            using (var scope = sp.CreateScope())
            {
                run = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-erase-" + Guid.NewGuid().ToString("N")[..8],
                    Caller = caller,
                    WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                    Issue = new IssueContext { Title = "Erase tombstone", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                    ProtocolVersion = "v2",
                }, default)).Value!;
                snapshot = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindAsync(new WorkflowInstanceFilter { Id = run.ElsaInstanceId }))!;
            }

            var staleAcq = (await fence.AcquireAsync(run.ElsaInstanceId, createIfMissing: false, CancellationToken.None))!;
            staleAcq.Generation.Should().Be(1);

            using (var scope = sp.CreateScope())
            {
                var eraser = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();
                var erased = await eraser.EraseAsync(caller, default);
                erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
                erased.Value!.Deleted.Should().Be(1);
            }

            // Tombstone remains with bumped generation (2) and blocks the stale gen=1 writer from resurrecting the run!
            using (WorkflowRunClaimContext.Push(new RunClaimLease(run.ElsaInstanceId, staleAcq.Generation, CancellationToken.None, fence)))
            {
                using var scope = sp.CreateScope();
                var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                await FluentActions.Awaiting(() => instStore.SaveAsync(snapshot, CancellationToken.None).AsTask())
                    .Should().ThrowAsync<RunClaimLostException>();
            }

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", run.ElsaInstanceId)))
                    .Should().Be(0, "erased run must not be resurrected");
                Convert.ToInt64(await ScalarAsync(conn, """SELECT generation FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", run.ElsaInstanceId)))
                    .Should().Be(2);
            }

            // Fresh tombstone is NOT pruned inside retention window; once past cutoff it IS pruned!
            await fence.PruneExpiredTombstonesAsync(DateTimeOffset.UtcNow - PostgresRunClaimFence.DefaultTombstoneRetention, CancellationToken.None);
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", run.ElsaInstanceId)))
                    .Should().Be(1);
            }

            (await fence.PruneExpiredTombstonesAsync(DateTimeOffset.UtcNow.AddMinutes(5), CancellationToken.None))
                .Should().BeGreaterThanOrEqualTo(1);
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", run.ElsaInstanceId)))
                    .Should().Be(0);
            }
        }
        finally
        {
            await StopPgHostAsync(sp, hosted);
        }
    }

    // ── (6) Missing Elsa.Delay bookmark repair on PostgreSQL ────────────

    [Test]
    public async Task Missing_Elsa_Delay_row_repaired_and_expires_on_Postgres()
    {
        var connStr = RequireConnStr();
        var caller = CallerFor(CellPool.Desktop);
        string instId;
        {
            var (sp, hosted, _) = await BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                using var scope = sp.CreateScope();
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var s = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-delay-" + Guid.NewGuid().ToString("N")[..8],
                    Caller = caller,
                    WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                    Issue = new IssueContext
                    {
                        Title = "Delay repair",
                        Summary = string.Empty,
                        Labels = new() { "plan-approval", "wait-timeout:1", "tamma:chore" },
                        Language = "csharp",
                    },
                    ProtocolVersion = "v2",
                }, default)).Value!;
                var w = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-delay",
                    Caller = caller,
                    ElsaInstanceId = s.ElsaInstanceId,
                    BookmarkToken = s.BookmarkToken,
                    StepSeq = 1,
                    StageId = "plan",
                    Receipt = ValidReceipt(),
                }, default)).Value!;
                instId = w.ElsaInstanceId;
            }
            finally
            {
                await StopPgHostAsync(sp, hosted);
            }
        }

        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""DELETE FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id AND "Name" = 'Elsa.Delay'""", conn);
            cmd.Parameters.AddWithValue("id", instId);
            (await cmd.ExecuteNonQueryAsync()).Should().Be(1);
        }

        var (sp2, hosted2, _) = await BuildPgHostAsync(connStr, CellPool.Desktop);
        try
        {
            using (var scope = sp2.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var repaired = await bridge.RepairMissingDelayBookmarksAsync(default);
                repaired.Should().BeGreaterThanOrEqualTo(1);
            }

            var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
            string status = "";
            while (DateTimeOffset.UtcNow < deadline)
            {
                await using var conn = new NpgsqlConnection(connStr);
                await conn.OpenAsync();
                status = (string)(await ScalarAsync(conn, """SELECT "Status" FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", instId)))!;
                if (status == "Finished") break;
                await Task.Delay(150);
            }
            status.Should().Be("Finished");
        }
        finally
        {
            await StopPgHostAsync(sp2, hosted2);
        }
    }

    // ── (7) Real SIGKILL: pre-save approve -> decline & post-save pre-flush -> continue ──

    [Test]
    public async Task Real_SIGKILL_approve_before_save_then_decline_and_save_before_flush_then_continue()
    {
        var connStr = RequireConnStr();
        const string gateFlowId = "pg-gate-916";
        var caller = CallerFor(CellPool.Saas);
        using var eventServer = new LocalEventCaptureServer();
        var (sp, hosted, _) = await BuildPgHostAsync(
            connStr, CellPool.Saas, eventApiUrl: eventServer.BaseUrl,
            extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) });

        try
        {
            // Part A: Approve -> SIGKILL BEFORE WorkflowState save -> decline -> store shows ONLY decline.
            InternalCellDirectiveResponse waitA;
            using (var scope = sp.CreateScope())
            {
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var s0 = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-ev-a-" + Guid.NewGuid().ToString("N")[..8],
                    Caller = caller,
                    WorkflowId = gateFlowId,
                    Issue = new IssueContext { Title = "Event A", Summary = string.Empty, Labels = new(), Language = "csharp" },
                    ProtocolVersion = "v3",
                    RunContext = new RunContext { DeviceId = "d1", ThreadId = "t1", ProjectId = "p1", Origin = RunOrigin.Chat },
                    Capabilities = new() { BrainCellCapabilities.FullV3 },
                }, default)).Value!;
                waitA = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-ev-a",
                    Caller = caller,
                    ElsaInstanceId = s0.ElsaInstanceId,
                    BookmarkToken = s0.BookmarkToken,
                    StepSeq = 1,
                    StageId = "first",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                }, default)).Value!;
            }

            var waitIdA = ((InternalCellDecision.AwaitHuman)waitA.Decision).Wait.WaitId;
            var markerA = Path.Combine(Path.GetTempPath(), $"tamma-ev-a-{Guid.NewGuid():N}.txt");
            var workerA = StartWorkerProcess(
                connStr, "kill-before-save-approve",
                $"{waitA.ElsaInstanceId}|{waitA.BookmarkToken}|{waitIdA}|{markerA}|{eventServer.BaseUrl}|{gateFlowId}");
            try
            {
                await WaitForFileAsync(markerA, workerA, TimeSpan.FromSeconds(45));
                workerA.Kill(entireProcessTree: true);
                await workerA.WaitForExitAsync();
            }
            finally
            {
                if (File.Exists(markerA)) File.Delete(markerA);
            }

            eventServer.EventsFor(waitA.ElsaInstanceId, "BRAIN.RUN.RESUMED").Should().BeEmpty(
                "killed before state save: approval must NOT have reached event store");

            using (var scope = sp.CreateScope())
            {
                var declined = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().RespondAsync(new InternalCellRespondRequest
                {
                    RunId = "run-pg-ev-a",
                    Caller = caller,
                    ElsaInstanceId = waitA.ElsaInstanceId,
                    BookmarkToken = waitA.BookmarkToken,
                    WaitId = waitIdA,
                    Choice = "decline",
                    AnsweredBy = AnsweredBy.User,
                }, default);
                declined.Ok.Should().BeTrue($"{declined.StatusCode} {declined.Error}");
            }

            var resumedA = eventServer.EventsFor(waitA.ElsaInstanceId, "BRAIN.RUN.RESUMED");
            resumedA.Should().ContainSingle();
            resumedA[0].RawJson.Should().Contain("\"decline\"");
            resumedA[0].RawJson.Should().NotContain("\"approve\"");

            // Part B: Approve -> WorkflowState SAVED -> SIGKILL BEFORE flush -> continue twice -> exactly one event!
            InternalCellDirectiveResponse waitB;
            using (var scope = sp.CreateScope())
            {
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var s0 = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-ev-b-" + Guid.NewGuid().ToString("N")[..8],
                    Caller = caller,
                    WorkflowId = gateFlowId,
                    Issue = new IssueContext { Title = "Event B", Summary = string.Empty, Labels = new(), Language = "csharp" },
                    ProtocolVersion = "v3",
                    RunContext = new RunContext { DeviceId = "d1", ThreadId = "t1", ProjectId = "p1", Origin = RunOrigin.Chat },
                    Capabilities = new() { BrainCellCapabilities.FullV3 },
                }, default)).Value!;
                waitB = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-ev-b",
                    Caller = caller,
                    ElsaInstanceId = s0.ElsaInstanceId,
                    BookmarkToken = s0.BookmarkToken,
                    StepSeq = 1,
                    StageId = "first",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                }, default)).Value!;
            }

            var waitIdB = ((InternalCellDecision.AwaitHuman)waitB.Decision).Wait.WaitId;
            var markerB = Path.Combine(Path.GetTempPath(), $"tamma-ev-b-{Guid.NewGuid():N}.txt");
            var workerB = StartWorkerProcess(
                connStr, "kill-before-flush-approve",
                $"{waitB.ElsaInstanceId}|{waitB.BookmarkToken}|{waitIdB}|{markerB}|{eventServer.BaseUrl}|{gateFlowId}");
            try
            {
                await WaitForFileAsync(markerB, workerB, TimeSpan.FromSeconds(45));
                workerB.Kill(entireProcessTree: true);
                await workerB.WaitForExitAsync();
            }
            finally
            {
                if (File.Exists(markerB)) File.Delete(markerB);
            }

            eventServer.EventsFor(waitB.ElsaInstanceId, "BRAIN.RUN.RESUMED").Should().BeEmpty(
                "killed after state save and before event flush");

            using (var scope = sp.CreateScope())
            {
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var c1 = await bridge.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = "run-pg-ev-b",
                    ElsaInstanceId = waitB.ElsaInstanceId,
                    Caller = caller,
                }, default);
                c1.Ok.Should().BeTrue($"{c1.StatusCode} {c1.Error}");
                var c2 = await bridge.ContinueAsync(new InternalCellContinueRequest
                {
                    RunId = "run-pg-ev-b",
                    ElsaInstanceId = waitB.ElsaInstanceId,
                    Caller = caller,
                }, default);
                c2.Ok.Should().BeTrue($"{c2.StatusCode} {c2.Error}");
            }

            var resumedB = eventServer.EventsFor(waitB.ElsaInstanceId, "BRAIN.RUN.RESUMED");
            resumedB.Should().ContainSingle("continue flushes saved event once and never duplicates it");
            resumedB[0].RawJson.Should().Contain("\"approve\"");
        }
        finally
        {
            await StopPgHostAsync(sp, hosted);
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static Process StartWorkerProcess(string connStr, string cmd, string args)
    {
        var dllPath = typeof(BrainCellPostgresTests).Assembly.Location;
        var psi = new ProcessStartInfo("dotnet")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("vstest");
        psi.ArgumentList.Add(dllPath);
        psi.ArgumentList.Add("--TestCaseFilter:FullyQualifiedName~BrainCellKillWorker.RunWorkerIfRequestedAsync");
        psi.Environment[ConnEnvVar] = connStr;
        psi.Environment["TAMMA_PG_WORKER_CMD"] = cmd;
        psi.Environment["TAMMA_PG_WORKER_ARGS"] = args;
        return Process.Start(psi) ?? throw new InvalidOperationException("Failed to start worker process.");
    }

    private static async Task WaitForFileAsync(string path, Process worker, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            if (File.Exists(path)) return;
            if (worker.HasExited)
            {
                var stdout = await worker.StandardOutput.ReadToEndAsync();
                var stderr = await worker.StandardError.ReadToEndAsync();
                throw new InvalidOperationException($"Worker exited early ({worker.ExitCode}) before writing marker:\n{stdout}\n{stderr}");
            }
            await Task.Delay(50);
        }
        throw new TimeoutException($"Timed out waiting for worker marker {path}.");
    }

    private static async Task<List<string>> ChildIdsAsync(string connStr, string parentId)
    {
        var ids = new List<string>();
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""SELECT "Id" FROM "Elsa"."WorkflowInstances" WHERE "ParentWorkflowInstanceId" = @id ORDER BY "Id" """, conn);
        cmd.Parameters.AddWithValue("id", parentId);
        await using var r = await cmd.ExecuteReaderAsync();
        while (await r.ReadAsync()) ids.Add(r.GetString(0));
        return ids;
    }

    private static async Task<int> TerminateAdvisoryLockBackendAsync(string connStr, string instanceId)
    {
        var key = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(WorkflowInstanceLock.KeyForInstance(instanceId));
        var classId = (uint)((ulong)key >> 32);
        var objId = (uint)((ulong)key & 0xFFFFFFFFUL);
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT pg_terminate_backend(l.pid)
            FROM pg_locks l
            WHERE l.locktype = 'advisory'
              AND l.objsubid = 1
              AND l.classid = @c::oid
              AND l.objid = @o::oid
              AND l.pid <> pg_backend_pid();
            """, conn);
        cmd.Parameters.AddWithValue("c", (long)classId);
        cmd.Parameters.AddWithValue("o", (long)objId);
        await using var r = await cmd.ExecuteReaderAsync();
        var killed = 0;
        while (await r.ReadAsync())
            if (r.GetBoolean(0)) killed++;
        return killed;
    }

    private static async Task ExecAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<object?> ScalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteScalarAsync();
    }

    private sealed class PauseAfterClaimBookmarkStore(IBookmarkStore inner, TaskCompletionSource paused, Task release) : IBookmarkStore
    {
        private int _tripped;
        public ValueTask SaveAsync(StoredBookmark record, CancellationToken ct = default) => inner.SaveAsync(record, ct);
        public ValueTask SaveManyAsync(IEnumerable<StoredBookmark> records, CancellationToken ct = default) => inner.SaveManyAsync(records, ct);
        public ValueTask<StoredBookmark?> FindAsync(BookmarkFilter filter, CancellationToken ct = default) => inner.FindAsync(filter, ct);
        public ValueTask<IEnumerable<StoredBookmark>> FindManyAsync(BookmarkFilter filter, CancellationToken ct = default) => inner.FindManyAsync(filter, ct);
        public async ValueTask<long> DeleteAsync(BookmarkFilter filter, CancellationToken ct = default)
        {
            var count = await inner.DeleteAsync(filter, ct).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(filter.BookmarkId) && count > 0 && Interlocked.Exchange(ref _tripped, 1) == 0)
            {
                paused.TrySetResult();
                await release.ConfigureAwait(false);
            }
            return count;
        }
    }

    private sealed class CaptureHandler : HttpMessageHandler
    {
        private readonly ConcurrentQueue<(Guid Id, string Type, string RawJson)> _events = new();
        public List<(Guid Id, string Type, string RawJson)> Events => _events.ToList();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                using var doc = JsonDocument.Parse(body);
                if (doc.RootElement.TryGetProperty("events", out var arr))
                {
                    foreach (var el in arr.EnumerateArray())
                    {
                        var id = el.TryGetProperty("id", out var idEl) && Guid.TryParse(idEl.GetString(), out var g) ? g : Guid.Empty;
                        var type = el.TryGetProperty("eventType", out var tEl) ? tEl.GetString() ?? "" : "";
                        _events.Enqueue((id, type, el.GetRawText()));
                    }
                }
            }
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true}") };
        }
    }

    private sealed class LocalEventCaptureServer : IDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly CancellationTokenSource _cts = new();
        private readonly ConcurrentQueue<(Guid Id, string InstanceId, string Type, string RawJson)> _events = new();
        private readonly Task _loop;

        public string BaseUrl { get; }

        public LocalEventCaptureServer()
        {
            int port;
            using (var probe = new TcpListener(IPAddress.Loopback, 0))
            {
                probe.Start();
                port = ((IPEndPoint)probe.LocalEndpoint).Port;
            }
            BaseUrl = $"http://127.0.0.1:{port}";
            _listener.Prefixes.Add(BaseUrl + "/");
            _listener.Start();
            _loop = Task.Run(ListenAsync);
        }

        public List<(Guid Id, string InstanceId, string Type, string RawJson)> EventsFor(string instanceId, string type)
            => _events.Where(e => e.InstanceId == instanceId && e.Type == type).ToList();

        private async Task ListenAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                HttpListenerContext ctx;
                try { ctx = await _listener.GetContextAsync().ConfigureAwait(false); }
                catch { break; }

                try
                {
                    using var reader = new StreamReader(ctx.Request.InputStream, Encoding.UTF8);
                    var body = await reader.ReadToEndAsync().ConfigureAwait(false);
                    if (!string.IsNullOrWhiteSpace(body))
                    {
                        using var doc = JsonDocument.Parse(body);
                        if (doc.RootElement.TryGetProperty("events", out var arr))
                        {
                            foreach (var el in arr.EnumerateArray())
                            {
                                var id = el.TryGetProperty("id", out var idEl) && Guid.TryParse(idEl.GetString(), out var g) ? g : Guid.Empty;
                                var inst = el.TryGetProperty("workflowInstanceId", out var iEl) ? iEl.GetString() ?? "" : "";
                                var type = el.TryGetProperty("eventType", out var tEl) ? tEl.GetString() ?? "" : "";
                                _events.Enqueue((id, inst, type, el.GetRawText()));
                            }
                        }
                    }
                    var resp = Encoding.UTF8.GetBytes("{\"ok\":true}");
                    ctx.Response.StatusCode = 201;
                    ctx.Response.ContentType = "application/json";
                    ctx.Response.ContentLength64 = resp.Length;
                    await ctx.Response.OutputStream.WriteAsync(resp).ConfigureAwait(false);
                    ctx.Response.Close();
                }
                catch
                {
                    try { ctx.Response.Abort(); } catch { }
                }
            }
        }

        public void Dispose()
        {
            _cts.Cancel();
            try { _listener.Stop(); _listener.Close(); } catch { }
            _cts.Dispose();
        }
    }
}

/// <summary>
/// Child-process worker entry point spawned by <see cref="BrainCellPostgresTests"/> for real
/// multi-process startup and real <c>SIGKILL</c> tests. No-op (passes in &lt;1 ms) when
/// <c>TAMMA_PG_WORKER_CMD</c> is unset so normal test slices never skip it.
/// </summary>
[TestFixture]
public class BrainCellKillWorker
{
    [Test]
    public async Task RunWorkerIfRequestedAsync()
    {
        var cmd = Environment.GetEnvironmentVariable("TAMMA_PG_WORKER_CMD");
        if (string.IsNullOrWhiteSpace(cmd)) return;

        var connStr = Environment.GetEnvironmentVariable(BrainCellPostgresTests.ConnEnvVar)
            ?? throw new InvalidOperationException($"{BrainCellPostgresTests.ConnEnvVar} is required for worker.");
        var parts = (Environment.GetEnvironmentVariable("TAMMA_PG_WORKER_ARGS") ?? string.Empty).Split('|');

        switch (cmd)
        {
            case "ensure-schema":
            {
                var fence = new PostgresRunClaimFence(connStr);
                await fence.EnsureSchemaAsync(CancellationToken.None);
                fence.IsReady.Should().BeTrue();
                break;
            }
            case "kill-fanout":
            {
                var (instId, bm, marker) = (parts[0], parts[1], parts[2]);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.BeforeFanOutResumeForTesting = async () =>
                    {
                        await File.WriteAllTextAsync(marker, $"pid:{Environment.ProcessId}");
                        await Task.Delay(Timeout.Infinite);
                    };
                    await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-fanout-kill",
                        Caller = BrainCellPostgresTests.CallerFor(CellPool.Desktop),
                        ElsaInstanceId = instId,
                        BookmarkToken = bm,
                        StepSeq = 1,
                        StageId = "plan",
                        Receipt = BrainCellPostgresTests.ValidReceipt(),
                    }, CancellationToken.None);
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
                }
                break;
            }
            case "kill-before-save-approve":
            {
                var (instId, bm, waitId, marker, eventUrl, gateFlowId) = (parts[0], parts[1], parts[2], parts[3], parts[4], parts[5]);
                var pauseInterceptor = new PauseBeforeInstanceSaveInterceptor(instId, marker);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Saas, eventApiUrl: eventUrl, extraSaveInterceptor: pauseInterceptor,
                    extraCatalogFlows: new[] { BrainCellPostgresTests.MakeGateCatalogFlow(gateFlowId) });
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    await bridge.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-pg-ev-a",
                        Caller = BrainCellPostgresTests.CallerFor(CellPool.Saas),
                        ElsaInstanceId = instId,
                        BookmarkToken = bm,
                        WaitId = waitId,
                        Choice = "approve",
                        AnsweredBy = AnsweredBy.User,
                    }, CancellationToken.None);
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
                }
                break;
            }
            case "kill-before-flush-approve":
            {
                var (instId, bm, waitId, marker, eventUrl, gateFlowId) = (parts[0], parts[1], parts[2], parts[3], parts[4], parts[5]);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Saas, eventApiUrl: eventUrl,
                    extraCatalogFlows: new[] { BrainCellPostgresTests.MakeGateCatalogFlow(gateFlowId) });
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.BeforeFlushSavedEventsForTesting = async () =>
                    {
                        await File.WriteAllTextAsync(marker, $"pid:{Environment.ProcessId}");
                        await Task.Delay(Timeout.Infinite);
                    };
                    await bridge.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-pg-ev-b",
                        Caller = BrainCellPostgresTests.CallerFor(CellPool.Saas),
                        ElsaInstanceId = instId,
                        BookmarkToken = bm,
                        WaitId = waitId,
                        Choice = "approve",
                        AnsweredBy = AnsweredBy.User,
                    }, CancellationToken.None);
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
                }
                break;
            }
            default:
                throw new InvalidOperationException($"Unknown worker command: {cmd}");
        }
    }

    private sealed class PauseBeforeInstanceSaveInterceptor(string targetInstanceId, string markerFile) : SaveChangesInterceptor
    {
        private int _tripped;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db
                && db.ChangeTracker.Entries<WorkflowInstance>().Any(e => e.Entity.Id == targetInstanceId)
                && Interlocked.Exchange(ref _tripped, 1) == 0)
            {
                await File.WriteAllTextAsync(markerFile, $"pid:{Environment.ProcessId}", cancellationToken).ConfigureAwait(false);
                await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
    }
}
