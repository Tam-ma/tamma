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
using Tamma.Activities.Tests.Workflows;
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
/// (1) Claim-fence schema creation in <c>"Elsa"</c> under a restricted role with NO rights on <c>public</c>
///     in its own throwaway database, read-only claim-table rejection, fail-closed health check, and two-process startup (isolated DB);
/// (2) <c>pg_terminate_backend</c> lock loss + transactional <c>FOR UPDATE</c> claim fencing across
///     state, bookmarks (save + delete), child runs, and remote events;
/// (3) Real <c>SIGKILL</c> after coded fan-out child creation before parent save;
/// (4) <see cref="BrainCellSeatEraser"/> &amp; retention claim fencing (including live claim bump before delete),
///   <item>Eraser and retention write refusal and unknown-id non-creation;</item>
/// (5) Parameterized 6-case real <c>SIGKILL</c> proof (before-claim, after-claim, before-save × step &amp; answer)
///     with an unkeyed external PostgreSQL effect table and second worker takeover;
/// (6) Pre-fix stuck run (switch off = untouched, switch on = freed) for step &amp; answer;
/// (7) Real <c>SIGKILL</c> approve-after-claim -&gt; decline (approve counts, decline refused with 409, 1 effect);
/// (8) Two concurrent OS workers sending the same request simultaneously (1 effect);
/// (9) Missing <c>Elsa.Delay</c> timeout bookmark repair on PostgreSQL.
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
        BrainFlowFile[]? extraCatalogFlows = null,
        bool resumeUnclaimed = false,
        bool recordEffects = false,
        int? maxLockPoolSize = null,
        bool installSeatSchema = true,
        Action<Elsa.Features.Services.IModule>? customizeElsa = null,
        bool installClaimSchema = true)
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

        IDistributedLockProvider distLock = new PostgresAdvisoryDistributedLockProvider(connStr, maxPoolSize: maxLockPoolSize ?? 16);
        services.AddSingleton(distLock);

        var fence = new PostgresRunClaimFence(connStr);
        var seatStore = new PostgresSeatErasureStore(connStr);
        var saveInterceptor = new RunClaimFencingSaveChangesInterceptor();
        var cmdInterceptor = new RunClaimFencingCommandInterceptor();
        services.AddSingleton<IRunClaimFence>(fence);
        services.AddSingleton(fence);
        services.AddSingleton<ISeatErasureStore>(seatStore);
        services.AddSingleton(seatStore);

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
            customizeElsa?.Invoke(elsa);
        });

        services.AddSingleFireScheduler();
        services.AddErasedRunSkippingWorkflowResumer();
        services.AddSchemaGatedBackgroundExecution();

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
                    brainCellOptions: sp.GetRequiredService<BrainCellOptions>(),
                    readiness: sp.GetRequiredService<WorkflowSeedReadiness>(),
                    flowState: sp.GetService<BrainFlowStoreState>(),
                    instances: sp.GetService<IWorkflowInstanceStore>(),
                    seatErasureStore: sp.GetService<ISeatErasureStore>());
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
            ResumeUnclaimed = resumeUnclaimed,
        });
        if (recordEffects)
        {
            services.AddNotificationHandler<EffectRecorderHandler, Elsa.Workflows.Notifications.ActivityExecuted>(
                _ => new EffectRecorderHandler(connStr));
        }
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddScoped<BrainCellSeatEraser>();
        customize?.Invoke(services);
        ElsaRuntimeHarness.WrapSchedulerForTestHost(services);

        var sp = services.BuildServiceProvider();
        var hosted = sp.GetServices<IHostedService>().ToList();
        foreach (var h in hosted) await h.StartAsync(CancellationToken.None);

        if (installClaimSchema)
            await fence.EnsureSchemaAsync(CancellationToken.None);
        var activeSeatStore = sp.GetRequiredService<ISeatErasureStore>();
        if (installSeatSchema)
            await activeSeatStore.EnsureSchemaAsync(CancellationToken.None);
        if (extraCatalogFlows is { Length: > 0 })
        {
            var seeder = new WorkflowSeeder(
                sp.GetRequiredService<IServiceScopeFactory>(),
                config,
                NullLogger<WorkflowSeeder>.Instance,
                sp.GetRequiredService<BrainCellOptions>(),
                sp.GetRequiredService<WorkflowSeedReadiness>(),
                distLock,
                claimFence: fence,
                seatErasureStore: seatStore);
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
        try { await ElsaRuntimeHarness.StopAsync(sp); } catch { }
        await sp.DisposeAsync();
    }

    // ── (1) Restricted role (isolated DB, no right on public, read-only rejected) ──

    [Test]
    public async Task Restricted_role_without_create_on_public_creates_claim_table_in_Elsa_and_readonly_or_unauthorized_role_fails_health()
    {
        var adminConnStr = RequireConnStr();
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var isolatedDbName = $"tamma_r4_role_{suffix}";
        var elsaOnlyRole = $"tamma_r4_elsa_{suffix}";
        var noDdlRole = $"tamma_r4_noddl_{suffix}";
        const string rolePass = "tamma_r4_throwaway_pass";

        var isolatedAdminConn = new NpgsqlConnectionStringBuilder(adminConnStr) { Database = isolatedDbName, Pooling = false }.ConnectionString;
        var elsaOnlyConn = new NpgsqlConnectionStringBuilder(isolatedAdminConn) { Username = elsaOnlyRole, Password = rolePass, Pooling = false }.ConnectionString;
        var noDdlConn = new NpgsqlConnectionStringBuilder(isolatedAdminConn) { Username = noDdlRole, Password = rolePass, Pooling = false }.ConnectionString;

        await using (var rootAdmin = new NpgsqlConnection(adminConnStr))
        {
            await rootAdmin.OpenAsync();
            await ExecAsync(rootAdmin, $"CREATE DATABASE \"{isolatedDbName}\";");
            await ExecAsync(rootAdmin, $"CREATE ROLE {elsaOnlyRole} LOGIN PASSWORD '{rolePass}';");
            await ExecAsync(rootAdmin, $"CREATE ROLE {noDdlRole} LOGIN PASSWORD '{rolePass}';");
        }

        try
        {
            // Run Elsa migrations in the isolated throwaway DB so schema "Elsa" exists, then drop the claim table.
            var (bootSp, bootHosted, _) = await BuildPgHostAsync(isolatedAdminConn, CellPool.Desktop);
            await StopPgHostAsync(bootSp, bootHosted);

            await using (var isoAdmin = new NpgsqlConnection(isolatedAdminConn))
            {
                await isoAdmin.OpenAsync();
                await ExecAsync(isoAdmin, """DROP TABLE IF EXISTS "Elsa"."tamma_brain_run_claims";""");
                await ExecAsync(isoAdmin, "REVOKE CREATE ON SCHEMA public FROM PUBLIC;");
                await ExecAsync(isoAdmin, $"GRANT CONNECT ON DATABASE \"{isolatedDbName}\" TO {elsaOnlyRole}, {noDdlRole};");
                await ExecAsync(isoAdmin, $"REVOKE ALL ON SCHEMA public FROM {elsaOnlyRole}, {noDdlRole};");
                await ExecAsync(isoAdmin, $"GRANT USAGE, CREATE ON SCHEMA \"Elsa\" TO {elsaOnlyRole};");
                await ExecAsync(isoAdmin, $"GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA \"Elsa\" TO {elsaOnlyRole};");
                await ExecAsync(isoAdmin, $"GRANT USAGE ON SCHEMA \"Elsa\" TO {noDdlRole};");
                await ExecAsync(isoAdmin, $"REVOKE CREATE ON SCHEMA \"Elsa\" FROM {noDdlRole};");
            }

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
            var claimRes = await elsaOnlyFence.TryClaimBookmarkAsync(
                "role-test-inst", acq.Generation, "bm-1", "{\"ok\":\"1\"}",
                allowUnclaimedRecovery: true, deleteBookmarkFallback: null, CancellationToken.None);
            claimRes.Outcome.Should().Be(BookmarkClaimOutcome.ClaimedUnclaimedRecovery);
            await elsaOnlyFence.ClearBookmarkClaimAsync("role-test-inst", acq.Generation, CancellationToken.None);
            (await elsaOnlyFence.IsCurrentAsync("role-test-inst", acq.Generation, CancellationToken.None)).Should().BeTrue();

            // 3. Read-only role (SELECT only on existing claim table) MUST NOT count as ready!
            await using (var isoAdmin = new NpgsqlConnection(isolatedAdminConn))
            {
                await isoAdmin.OpenAsync();
                await ExecAsync(isoAdmin, $"GRANT SELECT ON \"Elsa\".\"tamma_brain_run_claims\" TO {noDdlRole};");
            }
            var readOnlyFence = new PostgresRunClaimFence(noDdlConn);
            await FluentActions.Awaiting(() => readOnlyFence.EnsureSchemaAsync(CancellationToken.None))
                .Should().ThrowAsync<PostgresException>()
                .Where(ex => ex.SqlState == "42501");
            readOnlyFence.IsReady.Should().BeFalse("a read-only claim table must never count as ready");

            // 4. Once DML rights (INSERT/UPDATE/DELETE) are granted, no-CREATE role passes write probe and becomes ready!
            await using (var isoAdmin = new NpgsqlConnection(isolatedAdminConn))
            {
                await isoAdmin.OpenAsync();
                await ExecAsync(isoAdmin, $"GRANT SELECT, INSERT, UPDATE, DELETE ON \"Elsa\".\"tamma_brain_run_claims\" TO {noDdlRole};");
            }
            var dmlFence = new PostgresRunClaimFence(noDdlConn);
            await dmlFence.EnsureSchemaAsync(CancellationToken.None);
            dmlFence.IsReady.Should().BeTrue();

            // Rolled-back write probe must leave zero probe rows behind.
            await using (var isoAdmin = new NpgsqlConnection(isolatedAdminConn))
            {
                await isoAdmin.OpenAsync();
                Convert.ToInt64(await ScalarAsync(isoAdmin,
                    """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = '__tamma_claim_probe__'"""))
                    .Should().Be(0);
            }
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var rootAdmin = new NpgsqlConnection(adminConnStr);
            await rootAdmin.OpenAsync();
            await ExecAsync(rootAdmin, $"DROP DATABASE IF EXISTS \"{isolatedDbName}\" WITH (FORCE);");
            await ExecAsync(rootAdmin, $"DROP ROLE IF EXISTS {elsaOnlyRole};");
            await ExecAsync(rootAdmin, $"DROP ROLE IF EXISTS {noDdlRole};");
        }
    }

    // ── (2) Two OS processes starting simultaneously ────────────────────

    // ── (2) Two OS processes starting simultaneously (isolated DB) ──────

    [Test]
    public async Task Two_processes_starting_simultaneously_create_claim_table_once_under_advisory_lock()
    {
        var adminConnStr = RequireConnStr();
        await WithIsolatedDatabaseAsync(adminConnStr, "sim", async isoConnStr =>
        {
            var p1 = StartWorkerProcess(isoConnStr, "ensure-schema", "");
            var p2 = StartWorkerProcess(isoConnStr, "ensure-schema", "");
            await Task.WhenAll(p1.WaitForExitAsync(), p2.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(60));

            var out1 = await p1.StandardOutput.ReadToEndAsync();
            var err1 = await p1.StandardError.ReadToEndAsync();
            var out2 = await p2.StandardOutput.ReadToEndAsync();
            var err2 = await p2.StandardError.ReadToEndAsync();
            p1.ExitCode.Should().Be(0, $"worker 1 failed:\n{out1}\n{err1}");
            p2.ExitCode.Should().Be(0, $"worker 2 failed:\n{out2}\n{err2}");

            await using var conn = new NpgsqlConnection(isoConnStr);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT EXISTS (
                    SELECT 1 FROM information_schema.tables
                    WHERE table_schema = 'Elsa' AND table_name = 'tamma_brain_run_claims'
                );
                """, conn);
            (await cmd.ExecuteScalarAsync()).Should().Be(true);
        });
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

        var (spA, hostedA, fenceA) = await BuildPgHostAsync(connStr, CellPool.Saas, eventHandler: sinkA);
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
                var bridgeA = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridgeA.AfterBookmarkClaimForTesting = async () =>
                {
                    pausedAfterClaim.TrySetResult();
                    await releaseA.Task;
                };
                return await bridgeA.NextStepAsync(req, CancellationToken.None);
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

            claimGen.Should().Be(3);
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

    // ── (5) Erase and retention delayed-write refusal and unknown ids ──

    [Test]
    public async Task Erase_and_retention_refuse_delayed_writes_and_skip_unknown_instances()
    {
        var adminConnStr = RequireConnStr();
        await WithIsolatedDatabaseAsync(adminConnStr, "erase", async connStr =>
        {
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

            // Start a run, grab a stale writer generation (gen=1).
            InternalCellDirectiveResponse run;
            WorkflowInstance snapshot;
            using (var scope = sp.CreateScope())
            {
                run = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-erase-" + Guid.NewGuid().ToString("N")[..8],
                    Caller = caller,
                    WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                    Issue = new IssueContext { Title = "Erase delayed write", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                    ProtocolVersion = "v2",
                }, default)).Value!;
                snapshot = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindAsync(new WorkflowInstanceFilter { Id = run.ElsaInstanceId }))!;
            }

            var staleAcq = await fence.AcquireAsync(run.ElsaInstanceId, createIfMissing: false, CancellationToken.None);
            staleAcq.Should().NotBeNull("existing instance must acquire a live claim generation before erase");
            staleAcq!.Generation.Should().BeGreaterOrEqualTo(1);

            // Verify erasure and subsequent write refusal.
            BrainCellResult<EraseSeatResponse> erased;
            using (var scope = sp.CreateScope())
            {
                var eraser = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();
                erased = await eraser.EraseAsync(caller, default);
            }
            erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
            erased.Value!.Deleted.Should().Be(1);

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", run.ElsaInstanceId)))
                    .Should().Be(0);
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id""", ("id", run.ElsaInstanceId)))
                    .Should().Be(0);
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", run.ElsaInstanceId)))
                    .Should().Be(0, "seat erasure must remove claim rows too");
            }

            // Check a delayed save.
            using (var scope = sp.CreateScope())
            {
                var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var ex = await FluentActions.Awaiting(() => instStore.SaveAsync(snapshot, CancellationToken.None).AsTask())
                    .Should().ThrowAsync<Exception>();
                SeatErasureErrors.IsInstanceErased(ex.Which).Should().BeTrue();
            }

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", run.ElsaInstanceId)))
                    .Should().Be(0, "erased run must not be resurrected");
            }

            // Retention deletes the instance, claim row, and owner row in one transaction.
            var retCaller = CallerFor(CellPool.Desktop, seatId: "seat-pg-ret-" + Guid.NewGuid().ToString("N")[..6]);
            InternalCellDirectiveResponse retRun;
            WorkflowInstance retSnapshot;
            using (var scope = sp.CreateScope())
            {
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var retRunId = "run-pg-ret-" + Guid.NewGuid().ToString("N")[..8];
                retRun = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = retRunId,
                    Caller = retCaller,
                    WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                    Issue = new IssueContext { Title = "Retention cleanup", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                    ProtocolVersion = "v2",
                }, default)).Value!;
                var cancelled = await bridge.CancelAsync(new InternalCellCancelRequest
                {
                    RunId = retRunId,
                    Caller = retCaller,
                    ElsaInstanceId = retRun.ElsaInstanceId,
                }, default);
                cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");
                retSnapshot = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                    .FindAsync(new WorkflowInstanceFilter { Id = retRun.ElsaInstanceId }))!;
            }

            var staleRetAcq = await fence.AcquireAsync(retRun.ElsaInstanceId, createIfMissing: false, CancellationToken.None);
            staleRetAcq.Should().NotBeNull("existing instance must acquire a live claim generation before retention delete");
            staleRetAcq!.Generation.Should().BeGreaterOrEqualTo(1);
            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                await ExecAsync(conn, """UPDATE "Elsa"."WorkflowInstances" SET "UpdatedAt" = @old, "CreatedAt" = @old, "FinishedAt" = @old WHERE "Id" = @id""",
                    ("old", DateTimeOffset.UtcNow.AddDays(-5)), ("id", retRun.ElsaInstanceId));
            }

            var retention = new DesktopCellRetentionService(
                sp.GetRequiredService<IServiceScopeFactory>(),
                sp.GetRequiredService<BrainCellOptions>(),
                new FixedClock(DateTimeOffset.UtcNow.AddDays(5)),
                new DesktopCellRetentionMetrics(),
                NullLogger<DesktopCellRetentionService>.Instance);
            (await retention.SweepOnceAsync(CancellationToken.None)).Should().Be(1);

            await using (var conn = new NpgsqlConnection(connStr))
            {
                await conn.OpenAsync();
                Convert.ToInt64(await ScalarAsync(conn, """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", retRun.ElsaInstanceId)))
                    .Should().Be(0, "retention deletes the claim row together with the instance and owner row");
                Convert.ToInt64(await ScalarAsync(conn, $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id""", ("id", retRun.ElsaInstanceId)))
                    .Should().Be(0, "retention deletes the owner row in the same transaction");
            }

            using (WorkflowRunClaimContext.Push(new RunClaimLease(retRun.ElsaInstanceId, staleRetAcq.Generation, CancellationToken.None, fence)))
            {
                using var scope = sp.CreateScope();
                var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                await FluentActions.Awaiting(() => instStore.SaveAsync(retSnapshot, CancellationToken.None).AsTask())
                    .Should().ThrowAsync<RunClaimLostException>();
            }

            // Without a claim lease, the guard trigger also refuses saving the removed run.
            using (var scope = sp.CreateScope())
            {
                var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var ex = await FluentActions.Awaiting(() => instStore.SaveAsync(retSnapshot, CancellationToken.None).AsTask())
                    .Should().ThrowAsync<Exception>();
                SeatErasureErrors.IsInstanceErased(ex.Which).Should().BeTrue();
            }
        }
        finally
        {
            await StopPgHostAsync(sp, hosted);
        }
        });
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
            // Wait past the 1 s deadline so the indexed sweep fires it directly from state.
            await Task.Delay(1200);
            var sweep = new BrainCellOverdueTimerService(
                sp2.GetRequiredService<IServiceScopeFactory>(),
                sp2.GetRequiredService<BrainCellOptions>(),
                sp2.GetRequiredService<TimeProvider>(),
                NullLogger<BrainCellOverdueTimerService>.Instance,
                sp2.GetRequiredService<WorkflowSeedReadiness>(),
                sp2.GetService<BrainFlowStoreState>())
            {
                OverdueGrace = TimeSpan.Zero,
            };
            var fired = await sweep.SweepOnceAsync(default);
            fired.Should().BeGreaterThanOrEqualTo(1);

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

    // ── (7) Coordinator Proof: 6-case real SIGKILL (before-claim, after-claim, before-save × step & answer) ──

    [TestCase("step", "before-claim")]
    [TestCase("step", "after-claim")]
    [TestCase("step", "before-save")]
    [TestCase("answer", "before-claim")]
    [TestCase("answer", "after-claim")]
    [TestCase("answer", "before-save")]
    public async Task Real_SIGKILL_recovery_across_all_three_kill_points_for_step_and_answer(string kind, string killPoint)
    {
        var adminConnStr = RequireConnStr();
        const string gateFlowId = "pg-gate-916";
        var caller = CallerFor(CellPool.Saas);
        using var eventServer = new LocalEventCaptureServer();

        await WithIsolatedDatabaseAsync(adminConnStr, $"k_{kind}_{killPoint.Replace("-", "")}", async isoConnStr =>
        {
            var (sp, hosted, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, eventApiUrl: eventServer.BaseUrl,
                extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                recordEffects: true);
            try
            {
                await CreateEffectLogTableAsync(isoConnStr);

                InternalCellDirectiveResponse target;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var s0 = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = $"run-pg-kill-{kind}-{killPoint}",
                        Caller = caller,
                        WorkflowId = gateFlowId,
                        Issue = new IssueContext { Title = $"Kill {kind} {killPoint}", Summary = string.Empty, Labels = new(), Language = "csharp" },
                        ProtocolVersion = "v3",
                        RunContext = new RunContext { DeviceId = "d1", ThreadId = "t1", ProjectId = "p1", Origin = RunOrigin.Chat },
                        Capabilities = new() { BrainCellCapabilities.FullV3 },
                    }, default)).Value!;

                    target = kind == "step"
                        ? s0
                        : (await bridge.NextStepAsync(new InternalCellNextStepRequest
                        {
                            RunId = $"run-pg-kill-{kind}-{killPoint}",
                            Caller = caller,
                            ElsaInstanceId = s0.ElsaInstanceId,
                            BookmarkToken = s0.BookmarkToken,
                            StepSeq = 1,
                            StageId = "first",
                            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                        }, default)).Value!;
                }

                var waitId = kind == "answer"
                    ? ((InternalCellDecision.AwaitHuman)target.Decision).Wait.WaitId
                    : string.Empty;
                var effectsBefore = await EffectCountAsync(isoConnStr, target.ElsaInstanceId);

                // Worker 1 executes and is SIGKILLed at the exact requested point.
                var marker = Path.Combine(Path.GetTempPath(), $"tamma-r5-kill-{Guid.NewGuid():N}.txt");
                var worker1 = StartWorkerProcess(
                    isoConnStr, "kill-transition",
                    $"{kind}|{killPoint}|{target.ElsaInstanceId}|{target.BookmarkToken}|{waitId}|{marker}|{eventServer.BaseUrl}|{gateFlowId}");
                try
                {
                    await WaitForFileAsync(marker, worker1, TimeSpan.FromSeconds(45));
                    worker1.Kill(entireProcessTree: true);
                    await worker1.WaitForExitAsync();
                }
                finally
                {
                    if (File.Exists(marker)) File.Delete(marker);
                }

                // Worker 2 (separate OS process) takes over and sends the exact same request again.
                var resultFile = Path.Combine(Path.GetTempPath(), $"tamma-r5-res-{Guid.NewGuid():N}.txt");
                var worker2 = StartWorkerProcess(
                    isoConnStr, "replay-transition",
                    $"{kind}|{target.ElsaInstanceId}|{target.BookmarkToken}|{waitId}|{resultFile}|{eventServer.BaseUrl}|{gateFlowId}|approve");
                try
                {
                    await worker2.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60));
                    var out2 = await worker2.StandardOutput.ReadToEndAsync();
                    var err2 = await worker2.StandardError.ReadToEndAsync();
                    worker2.ExitCode.Should().Be(0, $"worker 2 failed:\n{out2}\n{err2}");
                    var outcome = (await File.ReadAllTextAsync(resultFile)).Trim();
                    outcome.Should().Be(kind == "step" ? "ok:await_human" : "ok:execute:last");
                }
                finally
                {
                    if (File.Exists(resultFile)) File.Delete(resultFile);
                }

                var effectsDelta = await EffectCountAsync(isoConnStr, target.ElsaInstanceId) - effectsBefore;
                await using var conn = new NpgsqlConnection(isoConnStr);
                await conn.OpenAsync();
                var storedInput = await ScalarAsync(conn,
                    """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                    ("id", target.ElsaInstanceId));
                var bmCount = Convert.ToInt64(await ScalarAsync(conn,
                    """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id""",
                    ("id", target.ElsaInstanceId)));

                (storedInput is null or DBNull).Should().BeTrue("stored input must be cleared after state commit");
                bmCount.Should().Be(1, "no orphan bookmarks may remain after recovery");

                TestContext.Progress.WriteLine($"[sigkill-6] kind={kind} killPoint={killPoint} externalEffectDelta={effectsDelta} bookmarks={bmCount}");
                if (killPoint == "before-save")
                {
                    // Elsa executes activities before PersistWorkflowInstanceMiddleware commits WorkflowInstances;
                    // a non-idempotent unkeyed external write in the burst therefore runs twice across a pre-save SIGKILL,
                    // while all BrainCell-owned effects (bookmarks, ledger, deterministic event IDs) deduplicate to 1.
                    effectsDelta.Should().Be(2, "unkeyed autocommit write inside activity executes once before pre-save SIGKILL and once on replay");
                    var distinctEventIds = eventServer.EventsFor(
                            target.ElsaInstanceId,
                            kind == "step"
                                ? $"BRAIN.{DesktopRunEventKinds.AwaitingHuman.ToUpperInvariant()}"
                                : $"BRAIN.{DesktopRunEventKinds.Resumed.ToUpperInvariant()}")
                        .Select(e => e.Id).Distinct().Count();
                    distinctEventIds.Should().Be(1, "BrainCell event IDs deduplicate to 1 even across pre-save SIGKILL");
                }
                else
                {
                    effectsDelta.Should().Be(1, $"external unkeyed effect table must have exactly 1 row for {kind}/{killPoint}");
                }
            }
            finally
            {
                await StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── (8) Coordinator Proof: pre-fix stuck run (switch off = untouched, switch on = freed) ──

    [Test]
    public async Task Pre_fix_stuck_run_is_untouched_with_switch_off_and_freed_with_switch_on_for_step_and_answer()
    {
        var adminConnStr = RequireConnStr();
        const string gateFlowId = "pg-gate-916";
        var caller = CallerFor(CellPool.Saas);

        await WithIsolatedDatabaseAsync(adminConnStr, "prefix", async isoConnStr =>
        {
            await CreateEffectLogTableAsync(isoConnStr);

            // Create a stuck run at step "first" (bookmark deleted directly in SQL, no claim stored, orphan bookmark present).
            var (spOff, hostedOff, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                resumeUnclaimed: false, recordEffects: true);
            InternalCellDirectiveResponse s0;
            try
            {
                using (var scope = spOff.CreateScope())
                {
                    s0 = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-pg-prefix",
                        Caller = caller,
                        WorkflowId = gateFlowId,
                        Issue = new IssueContext { Title = "Pre-fix stuck", Summary = string.Empty, Labels = new(), Language = "csharp" },
                        ProtocolVersion = "v3",
                        RunContext = new RunContext { DeviceId = "d1", ThreadId = "t1", ProjectId = "p1", Origin = RunOrigin.Chat },
                        Capabilities = new() { BrainCellCapabilities.FullV3 },
                    }, default)).Value!;
                }

                await SimulatePreFixStuckBookmarkAsync(isoConnStr, s0.ElsaInstanceId, s0.BookmarkToken, "orphan-step-prefix");

                // Switch OFF: refused with 409 bookmark_claimed, orphan untouched, 0 effects!
                using (var scope = spOff.CreateScope())
                {
                    var refused = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-prefix",
                        Caller = caller,
                        ElsaInstanceId = s0.ElsaInstanceId,
                        BookmarkToken = s0.BookmarkToken,
                        StepSeq = 1,
                        StageId = "first",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                    }, default);
                    (refused.Ok, refused.StatusCode, refused.Error).Should().Be((false, 409, "bookmark_claimed"));
                }
                (await BookmarkExistsAsync(isoConnStr, "orphan-step-prefix")).Should().BeTrue("switch OFF must not prune or modify stuck run");
                (await EffectCountAsync(isoConnStr, s0.ElsaInstanceId)).Should().Be(0);
            }
            finally
            {
                await StopPgHostAsync(spOff, hostedOff);
            }

            // Switch ON: frees the stuck step run -> moves to AwaitHuman("ask") with 1 effect!
            InternalCellDirectiveResponse wait;
            var (spOn, hostedOn, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                resumeUnclaimed: true, recordEffects: true);
            try
            {
                using (var scope = spOn.CreateScope())
                {
                    var freed = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-prefix",
                        Caller = caller,
                        ElsaInstanceId = s0.ElsaInstanceId,
                        BookmarkToken = s0.BookmarkToken,
                        StepSeq = 1,
                        StageId = "first",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                    }, default);
                    freed.Ok.Should().BeTrue($"{freed.StatusCode} {freed.Error}");
                    wait = freed.Value!;
                }
                wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
                (await BookmarkExistsAsync(isoConnStr, "orphan-step-prefix")).Should().BeFalse();
                (await EffectCountAsync(isoConnStr, s0.ElsaInstanceId)).Should().Be(1);
            }
            finally
            {
                await StopPgHostAsync(spOn, hostedOn);
            }

            // Now simulate a pre-fix stuck human answer at "ask"!
            await SimulatePreFixStuckBookmarkAsync(isoConnStr, wait.ElsaInstanceId, wait.BookmarkToken, "orphan-wait-prefix");
            var waitId = ((InternalCellDecision.AwaitHuman)wait.Decision).Wait.WaitId;

            var (spOff2, hostedOff2, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                resumeUnclaimed: false, recordEffects: true);
            try
            {
                using var scope = spOff2.CreateScope();
                var refused = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().RespondAsync(new InternalCellRespondRequest
                {
                    RunId = "run-pg-prefix",
                    Caller = caller,
                    ElsaInstanceId = wait.ElsaInstanceId,
                    BookmarkToken = wait.BookmarkToken,
                    WaitId = waitId,
                    Choice = "approve",
                    AnsweredBy = AnsweredBy.User,
                }, default);
                (refused.Ok, refused.StatusCode, refused.Error).Should().Be((false, 409, "bookmark_claimed"));
                (await BookmarkExistsAsync(isoConnStr, "orphan-wait-prefix")).Should().BeTrue();
                (await EffectCountAsync(isoConnStr, s0.ElsaInstanceId)).Should().Be(1);
            }
            finally
            {
                await StopPgHostAsync(spOff2, hostedOff2);
            }

            var (spOn2, hostedOn2, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                resumeUnclaimed: true, recordEffects: true);
            try
            {
                using var scope = spOn2.CreateScope();
                var freed = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().RespondAsync(new InternalCellRespondRequest
                {
                    RunId = "run-pg-prefix",
                    Caller = caller,
                    ElsaInstanceId = wait.ElsaInstanceId,
                    BookmarkToken = wait.BookmarkToken,
                    WaitId = waitId,
                    Choice = "approve",
                    AnsweredBy = AnsweredBy.User,
                }, default);
                freed.Ok.Should().BeTrue($"{freed.StatusCode} {freed.Error}");
                freed.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                    .Which.Step.StageId.Should().Be("last");
                (await EffectCountAsync(isoConnStr, s0.ElsaInstanceId)).Should().Be(2);
            }
            finally
            {
                await StopPgHostAsync(spOn2, hostedOn2);
            }
        });
    }

    // ── (9) Coordinator Proof: approve -> SIGKILL -> decline (approve counts, decline refused) ──

    [Test]
    public async Task Real_SIGKILL_approve_after_claim_then_decline_applies_approve_and_refuses_decline()
    {
        var adminConnStr = RequireConnStr();
        const string gateFlowId = "pg-gate-916";
        var caller = CallerFor(CellPool.Saas);
        using var eventServer = new LocalEventCaptureServer();

        await WithIsolatedDatabaseAsync(adminConnStr, "appdec", async isoConnStr =>
        {
            var (sp, hosted, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, eventApiUrl: eventServer.BaseUrl,
                extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                recordEffects: true);
            try
            {
                await CreateEffectLogTableAsync(isoConnStr);

                InternalCellDirectiveResponse waitA;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var s0 = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-pg-appdec",
                        Caller = caller,
                        WorkflowId = gateFlowId,
                        Issue = new IssueContext { Title = "Approve then decline", Summary = string.Empty, Labels = new(), Language = "csharp" },
                        ProtocolVersion = "v3",
                        RunContext = new RunContext { DeviceId = "d1", ThreadId = "t1", ProjectId = "p1", Origin = RunOrigin.Chat },
                        Capabilities = new() { BrainCellCapabilities.FullV3 },
                    }, default)).Value!;
                    waitA = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-appdec",
                        Caller = caller,
                        ElsaInstanceId = s0.ElsaInstanceId,
                        BookmarkToken = s0.BookmarkToken,
                        StepSeq = 1,
                        StageId = "first",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                    }, default)).Value!;
                }

                var waitIdA = ((InternalCellDecision.AwaitHuman)waitA.Decision).Wait.WaitId;
                var effectsBefore = await EffectCountAsync(isoConnStr, waitA.ElsaInstanceId);

                // Worker 1 claims "approve" and is SIGKILLed right after claim.
                var marker = Path.Combine(Path.GetTempPath(), $"tamma-appdec-{Guid.NewGuid():N}.txt");
                var worker1 = StartWorkerProcess(
                    isoConnStr, "kill-transition",
                    $"answer|after-claim|{waitA.ElsaInstanceId}|{waitA.BookmarkToken}|{waitIdA}|{marker}|{eventServer.BaseUrl}|{gateFlowId}");
                try
                {
                    await WaitForFileAsync(marker, worker1, TimeSpan.FromSeconds(45));
                    worker1.Kill(entireProcessTree: true);
                    await worker1.WaitForExitAsync();
                }
                finally
                {
                    if (File.Exists(marker)) File.Delete(marker);
                }

                // Verify claim row holds the stored approve input and bookmark row is gone.
                await using (var conn = new NpgsqlConnection(isoConnStr))
                {
                    await conn.OpenAsync();
                    ((string?)await ScalarAsync(conn, """SELECT claimed_bookmark_id FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", waitA.ElsaInstanceId)))
                        .Should().Be(waitA.BookmarkToken);
                    (await ScalarAsync(conn, """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", waitA.ElsaInstanceId)))
                        .Should().BeOfType<string>();
                }

                // Worker 2 sends "decline": "approve" MUST execute and advance to "last",
                // while "decline" MUST be rejected with 409 not_awaiting_human!
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var declined = await bridge.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-pg-appdec",
                        Caller = caller,
                        ElsaInstanceId = waitA.ElsaInstanceId,
                        BookmarkToken = waitA.BookmarkToken,
                        WaitId = waitIdA,
                        Choice = "decline",
                        AnsweredBy = AnsweredBy.User,
                    }, default);
                    (declined.Ok, declined.StatusCode, declined.Error).Should().Be((false, 409, "not_awaiting_human"));

                    var cont = await bridge.ContinueAsync(new InternalCellContinueRequest
                    {
                        RunId = "run-pg-appdec",
                        ElsaInstanceId = waitA.ElsaInstanceId,
                        Caller = caller,
                    }, default);
                    cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
                    cont.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                        .Which.Step.StageId.Should().Be("last");
                }

                (await EffectCountAsync(isoConnStr, waitA.ElsaInstanceId) - effectsBefore).Should().Be(1);
                var resumed = eventServer.EventsFor(waitA.ElsaInstanceId, "BRAIN.RUN.RESUMED");
                resumed.Should().ContainSingle();
                resumed[0].RawJson.Should().Contain("\"approve\"");
                resumed[0].RawJson.Should().NotContain("\"decline\"");
            }
            finally
            {
                await StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── (10) Coordinator Proof: two workers send the same request simultaneously -> 1 effect ──

    [Test]
    public async Task Two_workers_concurrent_same_request_produces_one_effect_on_Postgres()
    {
        var adminConnStr = RequireConnStr();
        const string gateFlowId = "pg-gate-916";
        var caller = CallerFor(CellPool.Saas);

        await WithIsolatedDatabaseAsync(adminConnStr, "race2", async isoConnStr =>
        {
            var (sp, hosted, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                recordEffects: true);
            InternalCellDirectiveResponse s0;
            try
            {
                await CreateEffectLogTableAsync(isoConnStr);
                using var scope = sp.CreateScope();
                s0 = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-race2",
                    Caller = caller,
                    WorkflowId = gateFlowId,
                    Issue = new IssueContext { Title = "Concurrent race", Summary = string.Empty, Labels = new(), Language = "csharp" },
                    ProtocolVersion = "v3",
                    RunContext = new RunContext { DeviceId = "d1", ThreadId = "t1", ProjectId = "p1", Origin = RunOrigin.Chat },
                    Capabilities = new() { BrainCellCapabilities.FullV3 },
                }, default)).Value!;
            }
            finally
            {
                await StopPgHostAsync(sp, hosted);
            }

            var ready1 = Path.Combine(Path.GetTempPath(), $"tamma-r1-{Guid.NewGuid():N}.txt");
            var ready2 = Path.Combine(Path.GetTempPath(), $"tamma-r2-{Guid.NewGuid():N}.txt");
            var goFile = Path.Combine(Path.GetTempPath(), $"tamma-go-{Guid.NewGuid():N}.txt");
            var res1 = Path.Combine(Path.GetTempPath(), $"tamma-o1-{Guid.NewGuid():N}.txt");
            var res2 = Path.Combine(Path.GetTempPath(), $"tamma-o2-{Guid.NewGuid():N}.txt");
            var p1 = StartWorkerProcess(isoConnStr, "race-step", $"{s0.ElsaInstanceId}|{s0.BookmarkToken}|{gateFlowId}|{ready1}|{goFile}|{res1}");
            var p2 = StartWorkerProcess(isoConnStr, "race-step", $"{s0.ElsaInstanceId}|{s0.BookmarkToken}|{gateFlowId}|{ready2}|{goFile}|{res2}");
            try
            {
                await Task.WhenAll(
                    WaitForFileAsync(ready1, p1, TimeSpan.FromSeconds(45)),
                    WaitForFileAsync(ready2, p2, TimeSpan.FromSeconds(45)));
                await File.WriteAllTextAsync(goFile, "go");
                await Task.WhenAll(p1.WaitForExitAsync(), p2.WaitForExitAsync()).WaitAsync(TimeSpan.FromSeconds(60));

                var out1 = await p1.StandardOutput.ReadToEndAsync();
                var err1 = await p1.StandardError.ReadToEndAsync();
                var out2 = await p2.StandardOutput.ReadToEndAsync();
                var err2 = await p2.StandardError.ReadToEndAsync();
                p1.ExitCode.Should().Be(0, $"worker 1 failed:\n{out1}\n{err1}");
                p2.ExitCode.Should().Be(0, $"worker 2 failed:\n{out2}\n{err2}");

                var outcomes = new[]
                {
                    (await File.ReadAllTextAsync(res1)).Trim(),
                    (await File.ReadAllTextAsync(res2)).Trim(),
                }.OrderBy(x => x, StringComparer.Ordinal).ToArray();
                outcomes.Should().Equal("409:awaiting_human", "ok:await_human");
                (await EffectCountAsync(isoConnStr, s0.ElsaInstanceId)).Should().Be(1,
                    "concurrent duplicate requests from two OS workers must produce exactly 1 external effect");
            }
            finally
            {
                foreach (var f in new[] { ready1, ready2, goFile, res1, res2 })
                    if (File.Exists(f)) File.Delete(f);
            }
        });
    }

    // ── (11) Round 6 Proof: approve -> SIGKILL after claim -> /continue (nobody sends answer again) ──

    [TestCase(false)]
    [TestCase(true)]
    public async Task Real_SIGKILL_approve_after_claim_then_continue_advances_with_approve(bool resumeUnclaimed)
    {
        var adminConnStr = RequireConnStr();
        const string gateFlowId = "pg-gate-916";
        var caller = CallerFor(CellPool.Saas);
        using var eventServer = new LocalEventCaptureServer();

        await WithIsolatedDatabaseAsync(adminConnStr, $"cont_{resumeUnclaimed.ToString().ToLowerInvariant()}", async isoConnStr =>
        {
            await CreateEffectLogTableAsync(isoConnStr);
            InternalCellDirectiveResponse waitA;
            long effectsBefore;
            var (sp1, hosted1, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, eventApiUrl: eventServer.BaseUrl,
                extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                resumeUnclaimed: resumeUnclaimed, recordEffects: true);
            try
            {
                using var scope = sp1.CreateScope();
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var s0 = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-cont",
                    Caller = caller,
                    WorkflowId = gateFlowId,
                    Issue = new IssueContext { Title = "Approve then continue", Summary = string.Empty, Labels = new(), Language = "csharp" },
                    ProtocolVersion = "v3",
                    RunContext = new RunContext { DeviceId = "d1", ThreadId = "t1", ProjectId = "p1", Origin = RunOrigin.Chat },
                    Capabilities = new() { BrainCellCapabilities.FullV3 },
                }, default)).Value!;
                waitA = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-cont",
                    Caller = caller,
                    ElsaInstanceId = s0.ElsaInstanceId,
                    BookmarkToken = s0.BookmarkToken,
                    StepSeq = 1,
                    StageId = "first",
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                }, default)).Value!;
                effectsBefore = await EffectCountAsync(isoConnStr, waitA.ElsaInstanceId);
            }
            finally
            {
                await StopPgHostAsync(sp1, hosted1);
            }

            var waitIdA = ((InternalCellDecision.AwaitHuman)waitA.Decision).Wait.WaitId;
            var marker = Path.Combine(Path.GetTempPath(), $"tamma-cont-{Guid.NewGuid():N}.txt");
            var worker1 = StartWorkerProcess(
                isoConnStr, "kill-transition",
                $"answer|after-claim|{waitA.ElsaInstanceId}|{waitA.BookmarkToken}|{waitIdA}|{marker}|{eventServer.BaseUrl}|{gateFlowId}");
            try
            {
                await WaitForFileAsync(marker, worker1, TimeSpan.FromSeconds(45));
                worker1.Kill(entireProcessTree: true);
                await worker1.WaitForExitAsync();
            }
            finally
            {
                if (File.Exists(marker)) File.Delete(marker);
            }

            // Nobody sends the answer again: /continue finishes the stored "approve" and returns the step AFTER it.
            var (sp2, hosted2, _) = await BuildPgHostAsync(
                isoConnStr, CellPool.Saas, eventApiUrl: eventServer.BaseUrl,
                extraCatalogFlows: new[] { MakeGateCatalogFlow(gateFlowId) },
                resumeUnclaimed: resumeUnclaimed, recordEffects: true);
            try
            {
                using (var scope = sp2.CreateScope())
                {
                    var cont = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(new InternalCellContinueRequest
                    {
                        RunId = "run-pg-cont",
                        ElsaInstanceId = waitA.ElsaInstanceId,
                        Caller = caller,
                    }, default);
                    cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
                    cont.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                        .Which.Step.StageId.Should().Be("last");
                }

                (await EffectCountAsync(isoConnStr, waitA.ElsaInstanceId) - effectsBefore).Should().Be(1);
                await using var conn = new NpgsqlConnection(isoConnStr);
                await conn.OpenAsync();
                var storedInput = await ScalarAsync(conn,
                    """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                    ("id", waitA.ElsaInstanceId));
                (storedInput is null or DBNull).Should().BeTrue("stored claim input must be cleared once /continue advances the state");
                Convert.ToInt64(await ScalarAsync(conn,
                    """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id""",
                    ("id", waitA.ElsaInstanceId))).Should().Be(1);
            }
            finally
            {
                await StopPgHostAsync(sp2, hosted2);
            }
        });
    }

    // ── (12) Round 6 Proof: timely approve -> SIGKILL -> deadline passes -> continue or timer = approved ──

    [TestCase("continue", true)]
    [TestCase("timer", true)]
    public async Task Real_SIGKILL_timely_approve_after_claim_survives_deadline_via_continue_or_timer(string mode, bool resumeUnclaimed)
    {
        var adminConnStr = RequireConnStr();
        var caller = CallerFor(CellPool.Desktop);

        await WithIsolatedDatabaseAsync(adminConnStr, $"t_{mode}", async isoConnStr =>
        {
            InternalCellDirectiveResponse wait;
            var (sp1, hosted1, _) = await BuildPgHostAsync(isoConnStr, CellPool.Desktop, resumeUnclaimed: resumeUnclaimed);
            try
            {
                using var scope = sp1.CreateScope();
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var s0 = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = $"run-pg-timely-{mode}",
                    Caller = caller,
                    WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                    Issue = new IssueContext
                    {
                        Title = "Timely approve before SIGKILL",
                        Summary = string.Empty,
                        Labels = new() { "plan-approval", "wait-timeout:25", "tamma:chore" },
                        Language = "csharp",
                    },
                    ProtocolVersion = "v2",
                }, default)).Value!;
                wait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = $"run-pg-timely-{mode}",
                    Caller = caller,
                    ElsaInstanceId = s0.ElsaInstanceId,
                    BookmarkToken = s0.BookmarkToken,
                    StepSeq = 1,
                    StageId = "plan",
                    Receipt = ValidReceipt(),
                }, default)).Value!;
            }
            finally
            {
                await StopPgHostAsync(sp1, hosted1);
            }

            var humanWait = wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            humanWait.ExpiresAtMs.Should().BeGreaterThan(0);

            // Worker 1 accepts "approve" IN TIME (before the 15s deadline) and is SIGKILLed right after claim.
            var marker = Path.Combine(Path.GetTempPath(), $"tamma-timely-{Guid.NewGuid():N}.txt");
            var worker1 = StartWorkerProcess(
                isoConnStr, "kill-timed-approve",
                $"{wait.ElsaInstanceId}|{wait.BookmarkToken}|{humanWait.WaitId}|{marker}");
            try
            {
                await WaitForFileAsync(marker, worker1, TimeSpan.FromSeconds(22));
                worker1.Kill(entireProcessTree: true);
                await worker1.WaitForExitAsync();
            }
            finally
            {
                if (File.Exists(marker)) File.Delete(marker);
            }

            // Verify acceptance timestamp stored in claim is strictly before expiresAtMs.
            await using (var conn = new NpgsqlConnection(isoConnStr))
            {
                await conn.OpenAsync();
                var storedJson = (string?)await ScalarAsync(conn,
                    """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                    ("id", wait.ElsaInstanceId));
                storedJson.Should().NotBeNullOrWhiteSpace();
                var storedDict = JsonSerializer.Deserialize<Dictionary<string, string>>(storedJson!)!;
                storedDict.Should().ContainKey(DesktopStepMailbox.InputHumanAcceptedAtMs);
                long.Parse(storedDict[DesktopStepMailbox.InputHumanAcceptedAtMs], System.Globalization.CultureInfo.InvariantCulture)
                    .Should().BeLessThan(humanWait.ExpiresAtMs, "worker 1 must have accepted the answer before the deadline");
            }

            // Wait until the deadline has genuinely passed.
            var remainingMs = humanWait.ExpiresAtMs - DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() + 600;
            if (remainingMs > 0)
                await Task.Delay((int)remainingMs);
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().Should().BeGreaterThan(humanWait.ExpiresAtMs);

            if (mode == "continue")
            {
                // Remove Elsa.Delay row so startup scheduling cannot race ContinueAsync; proves ContinueAsync itself finishes the approval.
                await using var conn = new NpgsqlConnection(isoConnStr);
                await conn.OpenAsync();
                await using var cmd = new NpgsqlCommand(
                    """DELETE FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id AND "Name" = 'Elsa.Delay'""", conn);
                cmd.Parameters.AddWithValue("id", wait.ElsaInstanceId);
                await cmd.ExecuteNonQueryAsync();
            }

            var (sp2, hosted2, _) = await BuildPgHostAsync(isoConnStr, CellPool.Desktop, resumeUnclaimed: resumeUnclaimed);
            try
            {
                if (mode == "continue")
                {
                    using var scope = sp2.CreateScope();
                    var cont = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(new InternalCellContinueRequest
                    {
                        RunId = $"run-pg-timely-{mode}",
                        ElsaInstanceId = wait.ElsaInstanceId,
                        Caller = caller,
                    }, default);
                    cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
                    cont.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                        .Which.Step.StageId.Should().Be("implement");
                }
                else
                {
                    // Timer mode: do NOT call ContinueAsync or RespondAsync — let the overdue DelayFor timer fire!
                    var deadline = DateTimeOffset.UtcNow.AddSeconds(15);
                    object? storedInput = "pending";
                    while (DateTimeOffset.UtcNow < deadline)
                    {
                        await using var conn = new NpgsqlConnection(isoConnStr);
                        await conn.OpenAsync();
                        storedInput = await ScalarAsync(conn,
                            """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                            ("id", wait.ElsaInstanceId));
                        if (storedInput is null or DBNull) break;
                        await Task.Delay(150);
                    }
                    (storedInput is null or DBNull).Should().BeTrue("overdue DelayFor timer must finish the stored timely approval");
                }

                using (var scope = sp2.CreateScope())
                {
                    var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = wait.ElsaInstanceId }))!;
                    inst.Status.Should().Be(WorkflowStatus.Running, "timely approval must not be expired");
                    var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty]);
                    dir!.Kind.Should().Be(DesktopDirectiveKinds.Execute);
                    dir.StageId.Should().Be("implement");

                    var events = DesktopEventLedger.ReadEvents(inst.WorkflowState);
                    events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Resumed && e.Choice == "approve");
                    events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired);
                }
            }
            finally
            {
                await StopPgHostAsync(sp2, hosted2);
            }
        });
    }

    // ── (13) Round 6 Proof: kill after sending Git flow waiting event -> 1 event (stable waitId) ──

    [Test]
    public async Task Real_SIGKILL_git_flow_before_save_emits_one_waiting_event_with_stable_wait_id()
    {
        var adminConnStr = RequireConnStr();
        var caller = CallerFor(CellPool.Saas);
        using var eventServer = new LocalEventCaptureServer();
        var awaitingEventType = $"BRAIN.{DesktopRunEventKinds.AwaitingHuman.ToUpperInvariant()}";

        await WithIsolatedDatabaseAsync(adminConnStr, "gitwait", async isoConnStr =>
        {
            InternalCellDirectiveResponse hygiene;
            var (sp1, hosted1, _) = await BuildPgHostAsync(isoConnStr, CellPool.Saas, eventApiUrl: eventServer.BaseUrl);
            try
            {
                using var scope = sp1.CreateScope();
                var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                var s0 = (await bridge.StartAsync(new InternalCellStartRequest
                {
                    RunId = "run-pg-gitwait",
                    Caller = caller,
                    WorkflowId = RepoGitPolicy.GitCommitPushId,
                    Issue = new IssueContext { Title = "Git kill waiting event", Summary = string.Empty, Labels = new(), Language = "csharp" },
                    ProtocolVersion = "v2",
                }, default)).Value!;
                hygiene = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = "run-pg-gitwait",
                    Caller = caller,
                    ElsaInstanceId = s0.ElsaInstanceId,
                    BookmarkToken = s0.BookmarkToken,
                    StepSeq = 1,
                    StageId = RepoGitPolicy.Stage,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "staged" },
                }, default)).Value!;
            }
            finally
            {
                await StopPgHostAsync(sp1, hosted1);
            }

            // Worker 1 advances hygiene-check -> approve (empty WaitId in git-commit-push), sends
            // BRAIN.RUN.AWAITING_HUMAN to eventServer, then pauses before WorkflowInstances save and is SIGKILLed!
            var marker = Path.Combine(Path.GetTempPath(), $"tamma-gitwait-{Guid.NewGuid():N}.txt");
            var worker1 = StartWorkerProcess(
                isoConnStr, "kill-git-before-save",
                $"{hygiene.ElsaInstanceId}|{hygiene.BookmarkToken}|{marker}|{eventServer.BaseUrl}");
            try
            {
                await WaitForFileAsync(marker, worker1, TimeSpan.FromSeconds(45));
                eventServer.EventsFor(hygiene.ElsaInstanceId, awaitingEventType)
                    .Should().ContainSingle("worker 1 must have already sent the Git flow waiting event before SIGKILL");
                worker1.Kill(entireProcessTree: true);
                await worker1.WaitForExitAsync();
            }
            finally
            {
                if (File.Exists(marker)) File.Delete(marker);
            }

            // Host 2 replays the hygiene-check step -> derives the exact same waitId and event id!
            var (sp2, hosted2, _) = await BuildPgHostAsync(isoConnStr, CellPool.Saas, eventApiUrl: eventServer.BaseUrl);
            try
            {
                InternalCellDirectiveResponse wait;
                using (var scope = sp2.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-gitwait",
                        Caller = caller,
                        ElsaInstanceId = hygiene.ElsaInstanceId,
                        BookmarkToken = hygiene.BookmarkToken,
                        StepSeq = 2,
                        StageId = RepoGitPolicy.HygieneCheck,
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "clean" },
                    }, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    wait = res.Value!;
                }

                var humanWait = wait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
                humanWait.StageId.Should().Be(RepoGitPolicy.Approve);
                humanWait.WaitId.Should().StartWith("wait-").And.HaveLength(16);

                var delivered = eventServer.EventsFor(hygiene.ElsaInstanceId, awaitingEventType);
                delivered.Should().HaveCount(2, "event was delivered once before SIGKILL and once on replay");
                delivered.Select(e => e.Id).Distinct().Should().ContainSingle(
                    "Git flow waiting event must keep the exact same deterministic event id across pre-save SIGKILL");
                delivered.Should().OnlyContain(e => e.RawJson.Contains(humanWait.WaitId),
                    "both deliveries must carry the same deterministic waitId");

                using (var scope = sp2.CreateScope())
                {
                    var inst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = hygiene.ElsaInstanceId }))!;
                    DesktopEventLedger.ReadEvents(inst.WorkflowState)
                        .Count(e => e.Kind == DesktopRunEventKinds.AwaitingHuman).Should().Be(1);
                }
            }
            finally
            {
                await StopPgHostAsync(sp2, hosted2);
            }
        });
    }

    // ── (14) Round 7 Point 1: concurrent AcquireAsync sees claim committed while blocked on row lock ──

    [Test]
    public async Task AcquireAsync_returns_claim_committed_by_concurrent_transaction_while_waiting_on_row_lock()
    {
        var adminConnStr = RequireConnStr();
        var caller = CallerFor(CellPool.Desktop);

        await WithIsolatedDatabaseAsync(adminConnStr, "r7epq", async isoConnStr =>
        {
            var (sp, hosted, fence) = await BuildPgHostAsync(isoConnStr, CellPool.Desktop);
            try
            {
                InternalCellDirectiveResponse s0;
                using (var scope = sp.CreateScope())
                {
                    s0 = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-r7-epq",
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = "EPQ acquire", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                        ProtocolVersion = "v2",
                    }, default)).Value!;
                }

                // StartAsync acquired gen=1 at creation; acquiring again advances to gen=2 with no claimed input yet.
                var gen1 = (await fence.AcquireAsync(s0.ElsaInstanceId, createIfMissing: false, CancellationToken.None))!;
                gen1.Generation.Should().Be(2);
                gen1.PreviousClaimedBookmarkId.Should().BeNull();

                const string expectedBm = "bm-approve-r7";
                const string expectedInput = """{"brainCellHumanChoice":"approve"}""";

                // Connection A holds an open transaction that writes the approval claim (not yet committed).
                await using var connA = new NpgsqlConnection(isoConnStr);
                await connA.OpenAsync();
                await using var txA = await connA.BeginTransactionAsync();
                await using (var updA = new NpgsqlCommand("""
                    UPDATE "Elsa"."tamma_brain_run_claims"
                    SET claimed_bookmark_id = @bm,
                        claimed_input_json  = @input,
                        updated_at          = NOW()
                    WHERE instance_id = @id AND generation = @gen;
                    """, connA, txA))
                {
                    updA.Parameters.AddWithValue("bm", expectedBm);
                    updA.Parameters.AddWithValue("input", expectedInput);
                    updA.Parameters.AddWithValue("id", s0.ElsaInstanceId);
                    updA.Parameters.AddWithValue("gen", gen1.Generation);
                    (await updA.ExecuteNonQueryAsync()).Should().Be(1);
                }

                // Connection B starts AcquireAsync BEFORE A commits -> B takes its statement snapshot
                // and blocks on A's row lock in ON CONFLICT DO UPDATE.
                var acqBTask = fence.AcquireAsync(s0.ElsaInstanceId, createIfMissing: false, CancellationToken.None);

                // Wait deterministically until PostgreSQL reports B is actively blocked on the row lock.
                await using var connObs = new NpgsqlConnection(isoConnStr);
                await connObs.OpenAsync();
                var waitDeadline = DateTimeOffset.UtcNow.AddSeconds(10);
                long waiting = 0;
                while (DateTimeOffset.UtcNow < waitDeadline)
                {
                    waiting = Convert.ToInt64(await ScalarAsync(connObs, """
                        SELECT COUNT(*)
                        FROM pg_stat_activity
                        WHERE datname = current_database()
                          AND pid <> pg_backend_pid()
                          AND wait_event_type = 'Lock'
                          AND query LIKE '%tamma_brain_run_claims%';
                        """));
                    if (waiting >= 1) break;
                    await Task.Delay(25);
                }
                waiting.Should().BeGreaterThanOrEqualTo(1, "B's AcquireAsync must be blocked on A's row lock before A commits");

                // Now A commits its approval claim; B wakes up via EvalPlanQual and MUST see A's committed claim!
                await txA.CommitAsync();

                var acqB = (await acqBTask.WaitAsync(TimeSpan.FromSeconds(10)))!;
                acqB.Generation.Should().Be(gen1.Generation + 1);
                acqB.PreviousClaimedBookmarkId.Should().Be(expectedBm, "RETURNING must reflect A's newly committed claim, not an older CTE snapshot");
                acqB.PreviousClaimedInputJson.Should().Be(expectedInput);
            }
            finally
            {
                await StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── (15) Round 7 Point 4 + null WorkflowState save keeps stored claim ──

    [Test]
    public async Task Deleting_one_instance_under_multiple_held_leases_clears_only_the_deleted_instance_claim()
    {
        var adminConnStr = RequireConnStr();
        var caller = CallerFor(CellPool.Desktop);

        await WithIsolatedDatabaseAsync(adminConnStr, "r7del", async isoConnStr =>
        {
            var (sp, hosted, fence) = await BuildPgHostAsync(isoConnStr, CellPool.Desktop);
            try
            {
                InternalCellDirectiveResponse runA, runB;
                WorkflowInstance loadedB;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    runA = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-r7-del-a",
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = "Del A", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                        ProtocolVersion = "v2",
                    }, default)).Value!;
                    runB = (await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = "run-r7-del-b",
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = "Del B", Summary = string.Empty, Labels = new() { "tamma:chore" }, Language = "csharp" },
                        ProtocolVersion = "v2",
                    }, default)).Value!;
                    loadedB = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = runB.ElsaInstanceId }))!;
                }

                // Store claimed inputs on both runA and runB.
                var acqA = (await fence.AcquireAsync(runA.ElsaInstanceId, createIfMissing: false, CancellationToken.None))!;
                var acqB = (await fence.AcquireAsync(runB.ElsaInstanceId, createIfMissing: false, CancellationToken.None))!;
                (await fence.TryClaimBookmarkAsync(runA.ElsaInstanceId, acqA.Generation, runA.BookmarkToken, """{"k":"a"}""", false, null, CancellationToken.None))
                    .Outcome.Should().Be(BookmarkClaimOutcome.ClaimedFresh);
                (await fence.TryClaimBookmarkAsync(runB.ElsaInstanceId, acqB.Generation, runB.BookmarkToken, """{"k":"b"}""", false, null, CancellationToken.None))
                    .Outcome.Should().Be(BookmarkClaimOutcome.ClaimedFresh);

                // Saving a WorkflowInstance with WorkflowState == null (unknown live bookmarks) under a valid lease
                // must NOT throw NullReferenceException and must NOT clear the stored claim input on either the
                // parent lease or the null-state instance's own lease!
                var nullStateId = "null-state-" + Guid.NewGuid().ToString("N")[..12];
                await sp.GetRequiredService<ISeatErasureStore>().ReserveOwnerAsync(
                    nullStateId, runB.ElsaInstanceId, CellPool.Desktop.ToWire(), caller.TenantId, caller.SeatId,
                    TimeSpan.FromSeconds(5), CancellationToken.None, parentId: runB.ElsaInstanceId);
                using (WorkflowRunClaimContext.Push(new RunClaimLease(runB.ElsaInstanceId, acqB.Generation, CancellationToken.None, fence)))
                {
                    using var scope = sp.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = nullStateId,
                        DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                        DefinitionVersionId = loadedB.DefinitionVersionId,
                        ParentWorkflowInstanceId = runB.ElsaInstanceId,
                        Status = WorkflowStatus.Running,
                        SubStatus = WorkflowSubStatus.Suspended,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    }, CancellationToken.None);
                }
                var acqNull = (await fence.AcquireAsync(nullStateId, createIfMissing: false, CancellationToken.None))!;
                (await fence.TryClaimBookmarkAsync(nullStateId, acqNull.Generation, "bm-null-state", """{"k":"null"}""", true, null, CancellationToken.None))
                    .Outcome.Should().Be(BookmarkClaimOutcome.ClaimedUnclaimedRecovery);
                using (WorkflowRunClaimContext.Push(new RunClaimLease(nullStateId, acqNull.Generation, CancellationToken.None, fence)))
                {
                    using var scope = sp.CreateScope();
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = nullStateId,
                        DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                        DefinitionVersionId = loadedB.DefinitionVersionId,
                        ParentWorkflowInstanceId = runB.ElsaInstanceId,
                        Status = WorkflowStatus.Running,
                        SubStatus = WorkflowSubStatus.Suspended,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                    }, CancellationToken.None);
                }

                await using (var conn = new NpgsqlConnection(isoConnStr))
                {
                    await conn.OpenAsync();
                    ((string?)await ScalarAsync(conn,
                        """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                        ("id", runB.ElsaInstanceId))).Should().Be("""{"k":"b"}""",
                        "saving a child with null WorkflowState must keep parent's stored claim intact");
                    ((string?)await ScalarAsync(conn,
                        """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                        ("id", nullStateId))).Should().Be("""{"k":"null"}""",
                        "saving an instance with null WorkflowState under its own lease must keep its stored claim intact");
                }

                // Hold BOTH leases simultaneously, delete ONLY runA -> only runA's claim is cleared; runB's stays!
                using (WorkflowRunClaimContext.Push(new RunClaimLease(runB.ElsaInstanceId, acqB.Generation, CancellationToken.None, fence)))
                using (WorkflowRunClaimContext.Push(new RunClaimLease(runA.ElsaInstanceId, acqA.Generation, CancellationToken.None, fence)))
                {
                    using var scope = sp.CreateScope();
                    var deleted = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .DeleteAsync(new WorkflowInstanceFilter { Id = runA.ElsaInstanceId }, CancellationToken.None);
                    deleted.Should().Be(1);
                }

                await using (var conn = new NpgsqlConnection(isoConnStr))
                {
                    await conn.OpenAsync();
                    var inputA = await ScalarAsync(conn,
                        """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                        ("id", runA.ElsaInstanceId));
                    var inputB = await ScalarAsync(conn,
                        """SELECT claimed_input_json FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                        ("id", runB.ElsaInstanceId));
                    var bmB = await ScalarAsync(conn,
                        """SELECT claimed_bookmark_id FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""",
                        ("id", runB.ElsaInstanceId));

                    (inputA is null or DBNull).Should().BeTrue("deleted instance's stored claim must be cleared");
                    inputB.Should().Be("""{"k":"b"}""", "non-deleted held instance's stored claim must NOT be cleared");
                    bmB.Should().Be(runB.BookmarkToken);
                }
            }
            finally
            {
                await StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    internal static Process StartWorkerProcess(string connStr, string cmd, string args)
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

    internal static async Task WaitForFileAsync(string path, Process worker, TimeSpan timeout)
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

    internal static Task ExecAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters)
        => ExecAsync(conn, sql, null, parameters);

    internal static async Task ExecAsync(NpgsqlConnection conn, string sql, NpgsqlTransaction? tx, params (string Name, object Value)[] parameters)
    {
        await using var cmd = tx is null ? new NpgsqlCommand(sql, conn) : new NpgsqlCommand(sql, conn, tx);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        await cmd.ExecuteNonQueryAsync();
    }

    internal static async Task<object?> ScalarAsync(NpgsqlConnection conn, string sql, params (string Name, object Value)[] parameters)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        foreach (var (name, value) in parameters) cmd.Parameters.AddWithValue(name, value);
        return await cmd.ExecuteScalarAsync();
    }

    internal static async Task WithIsolatedDatabaseAsync(string adminConnStr, string label, Func<string, Task> test)
    {
        var dbName = $"tamma_r5_{label}_{Guid.NewGuid():N}"[..36];
        var isoConnStr = new NpgsqlConnectionStringBuilder(adminConnStr) { Database = dbName }.ConnectionString;
        await using (var admin = new NpgsqlConnection(adminConnStr))
        {
            await admin.OpenAsync();
            await ExecAsync(admin, $"CREATE DATABASE \"{dbName}\";");
        }
        try
        {
            await test(isoConnStr);
        }
        finally
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(adminConnStr);
            await admin.OpenAsync();
            await ExecAsync(admin, $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);");
        }
    }

    private static async Task CreateEffectLogTableAsync(string connStr)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await ExecAsync(conn, $"""
            CREATE SCHEMA IF NOT EXISTS "Elsa";
            CREATE TABLE IF NOT EXISTS "Elsa"."{EffectRecorderHandler.TableName}" (
                instance_id TEXT NOT NULL,
                at_utc TIMESTAMPTZ NOT NULL DEFAULT NOW()
            );
            """);
    }

    private static async Task<long> EffectCountAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        return Convert.ToInt64(await ScalarAsync(conn,
            $"""SELECT COUNT(*) FROM "Elsa"."{EffectRecorderHandler.TableName}" WHERE instance_id = @id""",
            ("id", instanceId)));
    }

    private static async Task SimulatePreFixStuckBookmarkAsync(string connStr, string instanceId, string bookmarkId, string orphanId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        // Copy bookmark row as an orphan with a different Id, then delete the real bookmark row
        // and clear claim_bookmark_id/claimed_input_json (simulating a run stuck before this fix).
        await using (var cmd = new NpgsqlCommand("""
            INSERT INTO "Elsa"."Bookmarks"
            SELECT * FROM jsonb_populate_record(
                NULL::"Elsa"."Bookmarks",
                (SELECT to_jsonb(b) || jsonb_build_object('Id', @orphan::text, 'Hash', 'orphan-hash'::text)
                 FROM "Elsa"."Bookmarks" AS b WHERE b."Id" = @bm LIMIT 1)
            );
            DELETE FROM "Elsa"."Bookmarks" WHERE "Id" = @bm AND "WorkflowInstanceId" = @id;
            DELETE FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id;
            """, conn))
        {
            cmd.Parameters.AddWithValue("bm", bookmarkId);
            cmd.Parameters.AddWithValue("id", instanceId);
            cmd.Parameters.AddWithValue("orphan", orphanId);
            await cmd.ExecuteNonQueryAsync();
        }
    }

    private static async Task<bool> BookmarkExistsAsync(string connStr, string bookmarkId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        return Convert.ToInt64(await ScalarAsync(conn,
            """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "Id" = @bm""", ("bm", bookmarkId))) > 0;
    }

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    internal sealed class EffectRecorderHandler(string connStr)
        : Elsa.Mediator.Contracts.INotificationHandler<Elsa.Workflows.Notifications.ActivityExecuted>
    {
        public const string TableName = "tamma_r5_effect_log";

        public async Task HandleAsync(Elsa.Workflows.Notifications.ActivityExecuted notification, CancellationToken cancellationToken)
        {
            if (notification.ActivityExecutionContext.Activity is not AdvanceCatalogFlow)
                return;
            var instId = notification.ActivityExecutionContext.WorkflowExecutionContext.Id;
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync(cancellationToken).ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand(
                $"""INSERT INTO "Elsa"."{TableName}" (instance_id, at_utc) VALUES (@id, NOW());""", conn);
            cmd.Parameters.AddWithValue("id", instId);
            await cmd.ExecuteNonQueryAsync(cancellationToken).ConfigureAwait(false);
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
            case "kill-transition":
            {
                var (kind, killPoint, instId, bm, waitId, marker, eventUrl, gateFlowId) =
                    (parts[0], parts[1], parts[2], parts[3], parts[4], parts[5], parts[6], parts[7]);
                IInterceptor? saveInterceptor = killPoint == "before-save"
                    ? new PauseBeforeInstanceSaveInterceptor(instId, marker)
                    : null;
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Saas, eventApiUrl: eventUrl, extraSaveInterceptor: saveInterceptor,
                    extraCatalogFlows: new[] { BrainCellPostgresTests.MakeGateCatalogFlow(gateFlowId) },
                    recordEffects: true);
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    if (killPoint == "before-claim")
                    {
                        bridge.BeforeBookmarkClaimForTesting = async () =>
                        {
                            await File.WriteAllTextAsync(marker, $"pid:{Environment.ProcessId}");
                            await Task.Delay(Timeout.Infinite);
                        };
                    }
                    else if (killPoint == "after-claim")
                    {
                        bridge.AfterBookmarkClaimForTesting = async () =>
                        {
                            await File.WriteAllTextAsync(marker, $"pid:{Environment.ProcessId}");
                            await Task.Delay(Timeout.Infinite);
                        };
                    }

                    if (kind == "step")
                    {
                        await bridge.NextStepAsync(new InternalCellNextStepRequest
                        {
                            RunId = "run-pg-kill",
                            Caller = BrainCellPostgresTests.CallerFor(CellPool.Saas),
                            ElsaInstanceId = instId,
                            BookmarkToken = bm,
                            StepSeq = 1,
                            StageId = "first",
                            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                        }, CancellationToken.None);
                    }
                    else
                    {
                        await bridge.RespondAsync(new InternalCellRespondRequest
                        {
                            RunId = "run-pg-kill",
                            Caller = BrainCellPostgresTests.CallerFor(CellPool.Saas),
                            ElsaInstanceId = instId,
                            BookmarkToken = bm,
                            WaitId = waitId,
                            Choice = "approve",
                            AnsweredBy = AnsweredBy.User,
                        }, CancellationToken.None);
                    }
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
                }
                break;
            }
            case "replay-transition":
            {
                var (kind, instId, bm, waitId, resultFile, eventUrl, gateFlowId, choice) =
                    (parts[0], parts[1], parts[2], parts[3], parts[4], parts[5], parts[6], parts[7]);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Saas, eventApiUrl: eventUrl,
                    extraCatalogFlows: new[] { BrainCellPostgresTests.MakeGateCatalogFlow(gateFlowId) },
                    recordEffects: true);
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    BrainCellResult<InternalCellDirectiveResponse> res = kind == "step"
                        ? await bridge.NextStepAsync(new InternalCellNextStepRequest
                        {
                            RunId = "run-pg-kill",
                            Caller = BrainCellPostgresTests.CallerFor(CellPool.Saas),
                            ElsaInstanceId = instId,
                            BookmarkToken = bm,
                            StepSeq = 1,
                            StageId = "first",
                            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                        }, CancellationToken.None)
                        : await bridge.RespondAsync(new InternalCellRespondRequest
                        {
                            RunId = "run-pg-kill",
                            Caller = BrainCellPostgresTests.CallerFor(CellPool.Saas),
                            ElsaInstanceId = instId,
                            BookmarkToken = bm,
                            WaitId = waitId,
                            Choice = choice,
                            AnsweredBy = AnsweredBy.User,
                        }, CancellationToken.None);

                    var summary = !res.Ok
                        ? $"{res.StatusCode}:{res.Error}"
                        : res.Value!.Decision switch
                        {
                            InternalCellDecision.AwaitHuman => "ok:await_human",
                            InternalCellDecision.Execute ex => $"ok:execute:{ex.Step.StageId}",
                            _ => $"ok:{res.Value.Decision.GetType().Name}",
                        };
                    await File.WriteAllTextAsync(resultFile, summary);
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
                }
                break;
            }
            case "race-step":
            {
                var (instId, bm, gateFlowId, readyFile, goFile, resultFile) =
                    (parts[0], parts[1], parts[2], parts[3], parts[4], parts[5]);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Saas,
                    extraCatalogFlows: new[] { BrainCellPostgresTests.MakeGateCatalogFlow(gateFlowId) },
                    recordEffects: true);
                try
                {
                    await File.WriteAllTextAsync(readyFile, $"pid:{Environment.ProcessId}");
                    var deadline = DateTimeOffset.UtcNow.AddSeconds(30);
                    while (!File.Exists(goFile) && DateTimeOffset.UtcNow < deadline)
                        await Task.Delay(10);

                    using var scope = sp.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var res = await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-race2",
                        Caller = BrainCellPostgresTests.CallerFor(CellPool.Saas),
                        ElsaInstanceId = instId,
                        BookmarkToken = bm,
                        StepSeq = 1,
                        StageId = "first",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer },
                    }, CancellationToken.None);

                    var summary = !res.Ok
                        ? $"{res.StatusCode}:{res.Error}"
                        : res.Value!.Decision is InternalCellDecision.AwaitHuman ? "ok:await_human" : "ok:other";
                    await File.WriteAllTextAsync(resultFile, summary);
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
                }
                break;
            }
            case "kill-timed-approve":
            {
                var (instId, bm, waitId, marker) = (parts[0], parts[1], parts[2], parts[3]);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.AfterBookmarkClaimForTesting = async () =>
                    {
                        await File.WriteAllTextAsync(marker, $"pid:{Environment.ProcessId}");
                        await Task.Delay(Timeout.Infinite);
                    };
                    await bridge.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-pg-timely",
                        Caller = BrainCellPostgresTests.CallerFor(CellPool.Desktop),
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
            case "kill-git-before-save":
            {
                var (instId, bm, marker, eventUrl) = (parts[0], parts[1], parts[2], parts[3]);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Saas, eventApiUrl: eventUrl,
                    extraSaveInterceptor: new PauseBeforeInstanceSaveInterceptor(instId, marker));
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-pg-gitwait",
                        Caller = BrainCellPostgresTests.CallerFor(CellPool.Saas),
                        ElsaInstanceId = instId,
                        BookmarkToken = bm,
                        StepSeq = 2,
                        StageId = RepoGitPolicy.HygieneCheck,
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "clean" },
                    }, CancellationToken.None);
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
                }
                break;
            }
            case "seat-erase-kill-root":
            {
                var (tenantId, seatId, runId, marker) = (parts[0], parts[1], parts[2], parts[3]);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Desktop,
                    extraSaveInterceptor: new PauseBeforeNewInstanceSaveInterceptor(parentIdFilter: null, marker));
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    await bridge.StartAsync(new InternalCellStartRequest
                    {
                        RunId = runId,
                        Caller = new InternalCaller { TenantId = tenantId, SeatId = seatId, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop },
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = "KillRootHalfWrittenPayload", Summary = "s", Labels = new() { "docs" }, Language = "csharp" },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-kill-root", ThreadId = "th-kill-root", Origin = RunOrigin.Chat },
                    }, CancellationToken.None);
                }
                finally
                {
                    await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
                }
                break;
            }
            case "seat-erase-kill-child":
            {
                var (tenantId, seatId, runId, parentId, bm, marker) = (parts[0], parts[1], parts[2], parts[3], parts[4], parts[5]);
                var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                    connStr, CellPool.Desktop,
                    extraSaveInterceptor: new PauseBeforeNewInstanceSaveInterceptor(parentIdFilter: parentId, marker));
                try
                {
                    using var scope = sp.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = runId,
                        Caller = new InternalCaller { TenantId = tenantId, SeatId = seatId, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop },
                        ElsaInstanceId = parentId,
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
            default:
                throw new InvalidOperationException($"Unknown worker command: {cmd}");
        }
    }

    private sealed class PauseBeforeNewInstanceSaveInterceptor(string? parentIdFilter, string markerFile) : SaveChangesInterceptor
    {
        private int _tripped;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db)
            {
                var match = db.ChangeTracker.Entries<WorkflowInstance>()
                    .FirstOrDefault(e => e.State == Microsoft.EntityFrameworkCore.EntityState.Added
                        && (parentIdFilter is null
                            ? string.IsNullOrEmpty(e.Entity.ParentWorkflowInstanceId)
                            : string.Equals(e.Entity.ParentWorkflowInstanceId, parentIdFilter, StringComparison.Ordinal)));
                if (match is not null && Interlocked.Exchange(ref _tripped, 1) == 0)
                {
                    await File.WriteAllTextAsync(markerFile, match.Entity.Id, cancellationToken).ConfigureAwait(false);
                    await Task.Delay(Timeout.Infinite, cancellationToken).ConfigureAwait(false);
                }
            }
            return result;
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
