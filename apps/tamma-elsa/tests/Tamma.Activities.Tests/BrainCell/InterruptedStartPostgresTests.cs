using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Real PostgreSQL 16 integration tests for finishing an interrupted start and maintaining the
/// permanent start ledger across multiple cells (runs in CI's PostgreSQL 16 job when
/// <c>TAMMA_PG_TEST_CONN</c> is set).
/// </summary>
[TestFixture]
[Category("Postgres")]
public class InterruptedStartPostgresTests
{
    private const string Hash1 = "sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private const string Hash2 = "sha256:bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb";
    private const string DeviceTag1 = "devtag-pg-1";

    private static string RequireConnStr()
    {
        var conn = Environment.GetEnvironmentVariable(BrainCellPostgresTests.ConnEnvVar);
        if (string.IsNullOrWhiteSpace(conn))
            Assert.Ignore($"{BrainCellPostgresTests.ConnEnvVar} is not set.");
        return conn!;
    }

    private static BrainFlowFile TwoStepFlow(string id) => SampleSubFlows.File(id, """
    {
      "stages": [
        { "stage_id": "step_one", "title": "Step one", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": {"goto": "step_two"}, "failed": "escalate" }
        },
        { "stage_id": "step_two", "title": "Step two", "role": "architect", "kind": "work",
          "allowed_tools": ["read"], "max_retries": 0,
          "routes": { "pass": "complete", "failed": "escalate" }
        }
      ]
    }
    """, contract: null);

    private static InternalCellStartRequest StartReq(
        string runId,
        InternalCaller caller,
        string workflowId = DesktopCyclePolicy.RootWorkflowId,
        string? startHash = Hash1,
        string? startDevice = DeviceTag1,
        bool? onlyExisting = null) => new()
    {
        RunId = runId,
        Caller = caller,
        WorkflowId = workflowId,
        Issue = new IssueContext
        {
            Title = "Finish interrupted start on Postgres",
            Summary = string.Empty,
            Labels = ["tamma:chore"],
            Language = "csharp",
        },
        ProtocolVersion = "v2",
        RunContext = new RunContext { DeviceId = "dev-pg", ThreadId = $"th-{runId}", Origin = RunOrigin.Chat },
        StartHash = startHash,
        StartDevice = startDevice,
        OnlyExisting = onlyExisting,
    };

    [Test]
    public async Task Concurrent_start_ledger_schema_creation_by_two_cells_succeeds_cleanly_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "start_ledger_init", async connStr =>
        {
            var ledgerA = new PostgresWorkflowStartLedger(connStr);
            var ledgerB = new PostgresWorkflowStartLedger(connStr);

            await Task.WhenAll(ledgerA.EnsureSchemaAsync(), ledgerB.EnsureSchemaAsync());
            ledgerA.IsReady.Should().BeTrue();
            ledgerB.IsReady.Should().BeTrue();

            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT COUNT(*)
                FROM information_schema.columns
                WHERE table_schema = 'Elsa' AND table_name = 'tamma_brain_start_ledger';
                """, conn);
            Convert.ToInt64(await cmd.ExecuteScalarAsync()).Should().Be(12);
        });
    }

    [Test]
    public async Task Held_insert_trigger_both_orders_leaves_one_instance_and_created_record_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "held_insert", async connStr =>
        {
            var caller = BrainCellPostgresTests.CallerFor(CellPool.Desktop, seatId: "seat-pg-held");
            var runLateFirst = "run-pg-held-late-first";
            var runSecondFirst = "run-pg-held-second-first";
            var rootLateFirst = ElsaBrainCellBridgeService.RootInstanceId(CellPool.Desktop, caller.TenantId, runLateFirst);
            var rootSecondFirst = ElsaBrainCellBridgeService.RootInstanceId(CellPool.Desktop, caller.TenantId, runSecondFirst);
            const long gateKey = 8_765_432_109L;

            // Order 1: A's INSERT is held by a PostgreSQL BEFORE INSERT trigger; A's advisory locks
            // drop (without client-side query cancellation, modeling a dead cell whose already-sent
            // INSERT still commits in PostgreSQL); B receives the same START; then A's late INSERT
            // is released and commits first. Result: 1 row, 1 first step, state 'created'.
            var (spA1, hostedA1, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                customize: s => s.Replace(ServiceDescriptor.Singleton<IDistributedLockProvider>(
                    new NonCancellingLockProvider(new PostgresAdvisoryDistributedLockProvider(connStr, maxPoolSize: 8)))));
            var (spB1, hostedB1, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                await InstallInsertHoldTriggerAsync(connStr, rootLateFirst, gateKey);

                await using var gateConn = new NpgsqlConnection(connStr);
                await gateConn.OpenAsync();
                await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", gateConn))
                {
                    hold.Parameters.AddWithValue("k", gateKey);
                    await hold.ExecuteNonQueryAsync();
                }

                var startATask = Task.Run(async () =>
                {
                    using var scope = spA1.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runLateFirst, caller), default);
                });

                // Wait until A's INSERT is blocked inside the PostgreSQL trigger on gateKey.
                await WaitForAdvisoryLockWaiterAsync(connStr, gateKey, TimeSpan.FromSeconds(15));

                // Terminate A's advisory lock backends (start lock + instance lock) while leaving A's
                // EF Core INSERT transaction alive and blocked on the trigger.
                var startLockKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(
                    ElsaBrainCellBridgeService.StartLockKey(CellPool.Desktop, caller.TenantId, runLateFirst));
                var instLockKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(
                    WorkflowInstanceLock.KeyForInstance(rootLateFirst));
                await TerminateAdvisoryLockHoldersAsync(connStr, [startLockKey, instLockKey]);

                // Now start B on the same START while A's INSERT is still held in PostgreSQL.
                var startBTask = Task.Run(async () =>
                {
                    using var scope = spB1.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runLateFirst, caller), default);
                });

                // Wait until B has actually acquired the start lock and is racing A's held INSERT.
                await WaitForAdvisoryLockHolderAsync(connStr, startLockKey, TimeSpan.FromSeconds(15));

                // Release the trigger gate so A's late INSERT finishes and commits first.
                await using (var rel = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", gateConn))
                {
                    rel.Parameters.AddWithValue("k", gateKey);
                    await rel.ExecuteNonQueryAsync();
                }

                var resB = await startBTask.WaitAsync(TimeSpan.FromSeconds(20));
                try { await startATask.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }

                resB.Ok.Should().BeTrue($"peer cell B must finish cleanly when late INSERT commits first, got {resB.StatusCode} {resB.Error}");
                resB.Value!.ElsaInstanceId.Should().Be(rootLateFirst);
                resB.Value.Decision.Should().BeOfType<InternalCellDecision.Execute>();
                (await CountInstancesByCorrelationAsync(connStr, runLateFirst)).Should().Be(1);
                (await ReadLedgerStateAsync(connStr, "desktop", caller.TenantId, runLateFirst)).Should().Be(StartLedgerState.Created);
            }
            finally
            {
                await DropInsertHoldTriggerAsync(connStr);
                await BrainCellPostgresTests.StopPgHostAsync(spA1, hostedA1);
                await BrainCellPostgresTests.StopPgHostAsync(spB1, hostedB1);
            }

            // Order 2: A is paused right before its INSERT enters the DB; A's advisory locks drop;
            // B wins, inserts the row (claim gen 2), marks ledger 'created' and answers 200; then
            // A's late INSERT is released and must be rejected without creating a second row or overwriting B's row.
            var aPaused = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var releaseA = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            var pauseInterceptor = new PauseBeforeInsertInterceptor(rootSecondFirst, aPaused, releaseA);

            var (spA2, hostedA2, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                extraSaveInterceptor: pauseInterceptor,
                extraInterceptorFirst: true,
                customize: s => s.Replace(ServiceDescriptor.Singleton<IDistributedLockProvider>(
                    new NonCancellingLockProvider(new PostgresAdvisoryDistributedLockProvider(connStr, maxPoolSize: 8)))));
            var (spB2, hostedB2, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var startA2 = Task.Run(async () =>
                {
                    using var scope = spA2.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runSecondFirst, caller), default);
                });

                await aPaused.Task.WaitAsync(TimeSpan.FromSeconds(15));

                // Drop A's advisory locks so B can take over and commit first.
                var startLockKey2 = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(
                    ElsaBrainCellBridgeService.StartLockKey(CellPool.Desktop, caller.TenantId, runSecondFirst));
                var instLockKey2 = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(
                    WorkflowInstanceLock.KeyForInstance(rootSecondFirst));
                await TerminateAdvisoryLockHoldersAsync(connStr, [startLockKey2, instLockKey2]);

                // B finishes creating the run first.
                BrainCellResult<InternalCellDirectiveResponse> resB2;
                using (var scope = spB2.CreateScope())
                {
                    resB2 = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runSecondFirst, caller), default);
                }
                resB2.Ok.Should().BeTrue($"{resB2.StatusCode} {resB2.Error}");
                resB2.Value!.ElsaInstanceId.Should().Be(rootSecondFirst);
                resB2.Value.Repeated.Should().BeFalse();
                resB2.Value.Decision.Should().BeOfType<InternalCellDecision.Execute>();

                // Release A's late INSERT; claim generation / PK refuses it cleanly.
                releaseA.TrySetResult(true);
                try { await startA2.WaitAsync(TimeSpan.FromSeconds(10)); } catch { }

                (await CountInstancesByCorrelationAsync(connStr, runSecondFirst)).Should().Be(1);
                (await ReadLedgerStateAsync(connStr, "desktop", caller.TenantId, runSecondFirst)).Should().Be(StartLedgerState.Created);

                // B's first step bookmark is still intact and playable.
                using (var scope = spB2.CreateScope())
                {
                    var replayB = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runSecondFirst, caller), default);
                    replayB.Ok.Should().BeTrue();
                    replayB.Value!.Repeated.Should().BeTrue();
                    replayB.Value.BookmarkToken.Should().Be(resB2.Value.BookmarkToken);
                }
            }
            finally
            {
                releaseA.TrySetResult(true);
                await BrainCellPostgresTests.StopPgHostAsync(spA2, hostedA2);
                await BrainCellPostgresTests.StopPgHostAsync(spB2, hostedB2);
            }
        });
    }

    [Test]
    public async Task Start_ledger_cleanup_concurrent_starts_stored_claim_and_seat_erase_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "start_ledger_life", async connStr =>
        {
            var twoStep = TwoStepFlow("sample-pg-start-two");
            var caller = BrainCellPostgresTests.CallerFor(CellPool.Desktop, seatId: "seat-pg-life");
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop, extraCatalogFlows: [twoStep]);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop, extraCatalogFlows: [twoStep]);
            try
            {
                // (0) only_existing: true on an unknown start -> 404 unknown_start, writes nothing.
                using (var scope = spA.CreateScope())
                {
                    var oe = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-pg-oe-unknown", caller, workflowId: "sample-pg-start-two", onlyExisting: true), default);
                    (oe.StatusCode, oe.Error).Should().Be((404, "unknown_start"));
                }
                (await ReadLedgerStateAsync(connStr, "desktop", caller.TenantId, "run-pg-oe-unknown")).Should().BeNull();
                (await CountInstancesByCorrelationAsync(connStr, "run-pg-oe-unknown")).Should().Be(0);

                // (a) Concurrent START on two cells -> 1 row, one repeated:false and one repeated:true.
                var runConcurrent = "run-pg-concurrent";
                var gate = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var tA = Task.Run(async () =>
                {
                    await gate.Task;
                    using var scope = spA.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runConcurrent, caller, workflowId: "sample-pg-start-two"), default);
                });
                var tB = Task.Run(async () =>
                {
                    await gate.Task;
                    using var scope = spB.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runConcurrent, caller, workflowId: "sample-pg-start-two"), default);
                });
                gate.TrySetResult(true);
                var pair = await Task.WhenAll(tA, tB);
                pair[0].Ok.Should().BeTrue();
                pair[1].Ok.Should().BeTrue();
                pair[0].Value!.ElsaInstanceId.Should().Be(pair[1].Value!.ElsaInstanceId);
                pair.Select(r => r.Value!.Repeated).Should().BeEquivalentTo(new bool?[] { false, true });
                (await CountInstancesByCorrelationAsync(connStr, runConcurrent)).Should().Be(1);

                // (b) Different hash -> 409 start_request_mismatch.
                using (var scope = spB.CreateScope())
                {
                    var mm = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runConcurrent, caller, workflowId: "sample-pg-start-two", startHash: Hash2), default);
                    (mm.StatusCode, mm.Error).Should().Be((409, "start_request_mismatch"));
                }

                // (c) First step receipt accepted, killed before save -> peer START finishes stored claim -> 409 run_already_advanced.
                using (var scope = spA.CreateScope())
                {
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("simulated kill after claim");
                    await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = runConcurrent, Caller = caller,
                        ElsaInstanceId = pair[0].Value!.ElsaInstanceId,
                        BookmarkToken = pair[0].Value!.BookmarkToken,
                        StepSeq = 1, StageId = "step_one",
                        Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
                    }, default)).Should().ThrowAsync<InvalidOperationException>();
                }
                using (var scope = spB.CreateScope())
                {
                    var adv = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runConcurrent, caller, workflowId: "sample-pg-start-two"), default);
                    (adv.StatusCode, adv.Error, adv.Repeated, adv.StartDevice)
                        .Should().Be((409, "run_already_advanced", true, DeviceTag1));
                }

                // (d) Cleanup (delete workflow instance) -> same START returns 409 instance_finished, no new run.
                using (var scope = spB.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceManager>()
                        .BulkDeleteAsync(new WorkflowInstanceFilter { Id = pair[0].Value!.ElsaInstanceId });
                }
                (await CountInstancesByCorrelationAsync(connStr, runConcurrent)).Should().Be(0);
                using (var scope = spB.CreateScope())
                {
                    var fin = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runConcurrent, caller, workflowId: "sample-pg-start-two"), default);
                    (fin.StatusCode, fin.Error).Should().Be((409, "instance_finished"));
                }
                (await CountInstancesByCorrelationAsync(connStr, runConcurrent)).Should().Be(0);

                // (e) Seat erase keeps the record as 'ended' with seat_id and start_device emptied.
                using (var scope = spB.CreateScope())
                {
                    var eraser = scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>();
                    (await eraser.EraseAsync(caller, default)).Ok.Should().BeTrue();
                }
                var erasedRec = await spB.GetRequiredService<PostgresWorkflowStartLedger>()
                    .FindAsync("desktop", caller.TenantId, runConcurrent, default);
                erasedRec.Should().NotBeNull();
                erasedRec!.State.Should().Be(StartLedgerState.Ended);
                erasedRec.SeatId.Should().BeEmpty();
                erasedRec.StartDevice.Should().BeNull();
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
            }
        });
    }

    // ── PostgreSQL trigger & inspection helpers ─────────────────────────

    private static async Task InstallInsertHoldTriggerAsync(string connStr, string targetId, long gateKey)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand($"""
            CREATE OR REPLACE FUNCTION "Elsa".tamma_test_hold_insert_fn()
            RETURNS trigger AS $$
            BEGIN
                IF NEW."Id" = '{targetId.Replace("'", "''")}' THEN
                    PERFORM pg_advisory_xact_lock({gateKey});
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;

            DROP TRIGGER IF EXISTS tamma_test_hold_insert ON "Elsa"."WorkflowInstances";
            CREATE TRIGGER tamma_test_hold_insert
            BEFORE INSERT ON "Elsa"."WorkflowInstances"
            FOR EACH ROW EXECUTE FUNCTION "Elsa".tamma_test_hold_insert_fn();
            """, conn);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task DropInsertHoldTriggerAsync(string connStr)
    {
        try
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                DROP TRIGGER IF EXISTS tamma_test_hold_insert ON "Elsa"."WorkflowInstances";
                DROP FUNCTION IF EXISTS "Elsa".tamma_test_hold_insert_fn();
                """, conn);
            await cmd.ExecuteNonQueryAsync();
        }
        catch { }
    }

    private static async Task WaitForAdvisoryLockWaiterAsync(string connStr, long gateKey, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT COUNT(*)
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND granted = FALSE
                  AND ((classid::bigint << 32) | (objid::bigint & 4294967295)) = @k;
                """, conn);
            cmd.Parameters.AddWithValue("k", gateKey);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for INSERT to block on the PostgreSQL trigger lock.");
    }

    private static async Task WaitForAdvisoryLockHolderAsync(string connStr, long key, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT COUNT(*)
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND granted = TRUE
                  AND pid <> pg_backend_pid()
                  AND ((classid::bigint << 32) | (objid::bigint & 4294967295)) = @k;
                """, conn);
            cmd.Parameters.AddWithValue("k", key);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for peer cell to acquire the advisory lock.");
    }

    private static async Task TerminateAdvisoryLockHoldersAsync(string connStr, long[] keys)
    {
        var pids = new List<int>();
        await using (var conn = new NpgsqlConnection(connStr))
        {
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT pid, pg_terminate_backend(pid)
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND granted = TRUE
                  AND pid <> pg_backend_pid()
                  AND ((classid::bigint << 32) | (objid::bigint & 4294967295)) = ANY(@keys);
                """, conn);
            cmd.Parameters.AddWithValue("keys", keys);
            await using var reader = await cmd.ExecuteReaderAsync();
            while (await reader.ReadAsync())
                pids.Add(reader.GetInt32(0));
        }

        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var check = new NpgsqlCommand("""
                SELECT COUNT(*)
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND granted = TRUE
                  AND pid <> pg_backend_pid()
                  AND ((classid::bigint << 32) | (objid::bigint & 4294967295)) = ANY(@keys);
                """, conn);
            check.Parameters.AddWithValue("keys", keys);
            var remainingLocks = Convert.ToInt64(await check.ExecuteScalarAsync());
            long remainingPids = 0;
            if (pids.Count > 0)
            {
                await using var pidCheck = new NpgsqlCommand(
                    "SELECT COUNT(*) FROM pg_stat_activity WHERE pid = ANY(@pids);", conn);
                pidCheck.Parameters.AddWithValue("pids", pids.ToArray());
                remainingPids = Convert.ToInt64(await pidCheck.ExecuteScalarAsync());
            }
            if (remainingLocks == 0 && remainingPids == 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for terminated advisory-lock backends to exit.");
    }

    private static async Task<long> CountInstancesByCorrelationAsync(string connStr, string correlationId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "CorrelationId" = @c;
            """, conn);
        cmd.Parameters.AddWithValue("c", correlationId);
        return Convert.ToInt64(await cmd.ExecuteScalarAsync());
    }

    private static async Task<string?> ReadLedgerStateAsync(string connStr, string pool, string tenantId, string runId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT state FROM "Elsa"."tamma_brain_start_ledger"
            WHERE pool = @p AND tenant_id = @t AND run_id = @r;
            """, conn);
        cmd.Parameters.AddWithValue("p", pool);
        cmd.Parameters.AddWithValue("t", tenantId);
        cmd.Parameters.AddWithValue("r", runId);
        return (await cmd.ExecuteScalarAsync())?.ToString();
    }

    private sealed class PauseBeforeInsertInterceptor(
        string targetId,
        TaskCompletionSource<bool> onPaused,
        TaskCompletionSource<bool> release) : SaveChangesInterceptor
    {
        private int _tripped;

        public override async ValueTask<InterceptionResult<int>> SavingChangesAsync(
            DbContextEventData eventData, InterceptionResult<int> result, CancellationToken cancellationToken = default)
        {
            if (eventData.Context is { } db
                && db.ChangeTracker.Entries<WorkflowInstance>().Any(e => e.State == EntityState.Added && e.Entity.Id == targetId)
                && Interlocked.Exchange(ref _tripped, 1) == 0)
            {
                onPaused.TrySetResult(true);
                await release.Task.WaitAsync(TimeSpan.FromSeconds(15), cancellationToken).ConfigureAwait(false);
            }
            return result;
        }
    }

    /// <summary>
    /// Wraps <see cref="PostgresAdvisoryDistributedLockProvider"/> while suppressing
    /// <see cref="IDistributedSynchronizationHandle.HandleLostToken"/> so terminating the advisory-lock
    /// backend does not send an Npgsql CancelRequest to the simulated dead cell's in-flight SQL INSERT.
    /// </summary>
    private sealed class NonCancellingLockProvider(IDistributedLockProvider inner) : IDistributedLockProvider
    {
        public IDistributedLock CreateLock(string name) => new WrappedLock(inner.CreateLock(name));

        private sealed class WrappedLock(IDistributedLock inner) : IDistributedLock
        {
            public string Name => inner.Name;
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken ct = default)
                => new WrappedHandle(inner.Acquire(timeout, ct));
            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken ct = default)
                => new WrappedHandle(await inner.AcquireAsync(timeout, ct).ConfigureAwait(false));
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken ct = default)
                => inner.TryAcquire(timeout, ct) is { } h ? new WrappedHandle(h) : null;
            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken ct = default)
                => await inner.TryAcquireAsync(timeout, ct).ConfigureAwait(false) is { } h ? new WrappedHandle(h) : null;
        }

        private sealed class WrappedHandle(IDistributedSynchronizationHandle inner) : IDistributedSynchronizationHandle
        {
            public CancellationToken HandleLostToken => CancellationToken.None;
            public void Dispose() => inner.Dispose();
            public ValueTask DisposeAsync() => inner.DisposeAsync();
        }
    }
}
