using System.Collections.Concurrent;
using System.Data.Common;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Real PostgreSQL 16 integration tests for seat erasure and start exclusion across two cells
/// (activated when <c>TAMMA_PG_TEST_CONN</c> is set in CI's PostgreSQL 16 job).
/// </summary>
[TestFixture]
[Category("Postgres")]
public class SeatErasurePostgresTests
{
    private static string RequireConnStr()
    {
        var conn = Environment.GetEnvironmentVariable(BrainCellPostgresTests.ConnEnvVar);
        if (string.IsNullOrWhiteSpace(conn))
            Assert.Ignore($"{BrainCellPostgresTests.ConnEnvVar} is not set.");
        return conn!;
    }

    private static InternalCaller SeatCaller(string tenantId, string seatId, CellPool pool = CellPool.Desktop) => new()
    {
        TenantId = tenantId,
        SeatId = seatId,
        SeatTier = SeatTier.Pro,
        Pool = pool,
    };

    private static InternalCellStartRequest StartReq(
        string runId,
        InternalCaller caller,
        string title,
        string deviceId,
        List<string>? labels = null) => new()
    {
        RunId = runId,
        Caller = caller,
        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
        Issue = new IssueContext
        {
            Title = title,
            Summary = $"summary-{title}",
            Labels = labels ?? ["docs"],
            Language = "csharp",
        },
        ProtocolVersion = "v2",
        RunContext = new RunContext { DeviceId = deviceId, ThreadId = $"th-{runId}", Origin = RunOrigin.Chat },
    };

    /// <summary>
    /// Scans every table in the <c>"Elsa"</c> schema (instances, bookmarks, activity records,
    /// execution logs, stored triggers, claim rows, seat-erasure marks) by casting each row to
    /// text and asserts none of the erased seat's values appear anywhere.
    /// </summary>
    private static async Task AssertNothingInElsaSchemaAsync(string connStr, params string[] forbiddenTokens)
    {
        var expectedTables = new[]
        {
            "WorkflowInstances",
            "Bookmarks",
            "BookmarkQueueItems",
            "WorkflowInboxMessages",
            "ActivityExecutionRecords",
            "WorkflowExecutionLogRecords",
            "Triggers",
            PostgresRunClaimFence.TableName,
            PostgresSeatErasureStore.TableName,
        };

        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();

        var tables = new List<string>();
        await using (var listCmd = new NpgsqlCommand("""
            SELECT table_name
            FROM information_schema.tables
            WHERE table_schema = 'Elsa' AND table_type = 'BASE TABLE'
            ORDER BY table_name;
            """, conn))
        await using (var reader = await listCmd.ExecuteReaderAsync())
        {
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));
        }

        foreach (var required in expectedTables)
            tables.Should().Contain(required, $"table \"Elsa\".\"{required}\" must exist and be checked");

        foreach (var table in tables)
        {
            foreach (var token in forbiddenTokens)
            {
                await using var checkCmd = new NpgsqlCommand($"""
                    SELECT COUNT(*)
                    FROM "Elsa"."{table}" t
                    WHERE t::text LIKE @pattern;
                    """, conn);
                checkCmd.Parameters.AddWithValue("pattern", $"%{token}%");
                var hits = Convert.ToInt64(await checkCmd.ExecuteScalarAsync());
                hits.Should().Be(0, $"table \"Elsa\".\"{table}\" must contain zero occurrences of '{token}'");
            }
        }
    }

    private static async Task InstallInsertHoldTriggerAsync(string connStr, string correlationId, long gateKey)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await BrainCellPostgresTests.ExecAsync(conn, $"""
            CREATE OR REPLACE FUNCTION "Elsa".tamma_test_hold_seat_start() RETURNS trigger AS $$
            BEGIN
                IF NEW."CorrelationId" = '{correlationId.Replace("'", "''")}' THEN
                    PERFORM pg_advisory_xact_lock({gateKey});
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;

            DROP TRIGGER IF EXISTS trg_tamma_test_hold_seat_start ON "Elsa"."WorkflowInstances";
            CREATE TRIGGER trg_tamma_test_hold_seat_start
            BEFORE INSERT ON "Elsa"."WorkflowInstances"
            FOR EACH ROW EXECUTE FUNCTION "Elsa".tamma_test_hold_seat_start();
            """);
    }

    private static async Task RemoveInsertHoldTriggerAsync(string connStr)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await BrainCellPostgresTests.ExecAsync(conn, """
            DROP TRIGGER IF EXISTS trg_tamma_test_hold_seat_start ON "Elsa"."WorkflowInstances";
            DROP FUNCTION IF EXISTS "Elsa".tamma_test_hold_seat_start();
            """);
    }

    private static async Task WaitForAdvisoryLockWaiterAsync(string connStr, long key, TimeSpan timeout)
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
            cmd.Parameters.AddWithValue("k", key);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync()) > 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Timed out waiting for blocked waiter on advisory lock {key}.");
    }

    [Test]
    public async Task Schema_creation_uses_minimal_privileges_and_two_cells_boot_concurrently()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "seat_erase_schema", async connStr =>
        {
            var suffix = Guid.NewGuid().ToString("N")[..10];
            var createRole = $"tamma_se_create_{suffix}";
            var dmlRole = $"tamma_se_dml_{suffix}";
            var pw = "test_seat_erase_pw_931";

            await using (var admin = new NpgsqlConnection(connStr))
            {
                await admin.OpenAsync();
                await BrainCellPostgresTests.ExecAsync(admin, """CREATE SCHEMA IF NOT EXISTS "Elsa";""");
                await BrainCellPostgresTests.ExecAsync(admin, $"""
                    CREATE ROLE {createRole} LOGIN PASSWORD '{pw}';
                    CREATE ROLE {dmlRole} LOGIN PASSWORD '{pw}';
                    REVOKE ALL ON SCHEMA public FROM PUBLIC;
                    GRANT USAGE, CREATE ON SCHEMA "Elsa" TO {createRole};
                    GRANT USAGE ON SCHEMA "Elsa" TO {dmlRole};
                    """);
            }

            try
            {
                var createConn = new NpgsqlConnectionStringBuilder(connStr) { Username = createRole, Password = pw }.ConnectionString;
                var dmlConn = new NpgsqlConnectionStringBuilder(connStr) { Username = dmlRole, Password = pw }.ConnectionString;

                // Two cells booting concurrently with only USAGE+CREATE on "Elsa" succeed cleanly.
                var storeA = new PostgresSeatErasureStore(createConn);
                var storeB = new PostgresSeatErasureStore(createConn);
                await Task.WhenAll(storeA.EnsureSchemaAsync(), storeB.EnsureSchemaAsync());
                storeA.IsReady.Should().BeTrue();
                storeB.IsReady.Should().BeTrue();

                // A role with ONLY SELECT/INSERT/UPDATE/DELETE on the existing table succeeds without DDL privileges.
                await using (var admin = new NpgsqlConnection(connStr))
                {
                    await admin.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(admin,
                        $"""GRANT SELECT, INSERT, UPDATE, DELETE ON "Elsa"."{PostgresSeatErasureStore.TableName}" TO {dmlRole};""");
                }
                var storeDml = new PostgresSeatErasureStore(dmlConn);
                await storeDml.EnsureSchemaAsync();
                storeDml.IsReady.Should().BeTrue();
            }
            finally
            {
                await using var admin = new NpgsqlConnection(connStr);
                await admin.OpenAsync();
                await BrainCellPostgresTests.ExecAsync(admin, $"""
                    DROP OWNED BY {dmlRole};
                    DROP ROLE IF EXISTS {dmlRole};
                    DROP OWNED BY {createRole};
                    DROP ROLE IF EXISTS {createRole};
                    """);
            }
        });
    }

    [Test]
    public async Task Erase_and_start_both_orders_across_two_cells_leave_no_seat_data_in_any_table()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "seat_erase_two_cells", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-pg-erase-uniq-101";
                const string seatId = "seat-pg-erase-uniq-202";
                const string deviceId = "device-pg-erase-uniq-303";
                const string requestText = "UniqueRequestTextAlpha98765";
                const string typedAnswer = "UniqueTypedHumanAnswer54321";
                var caller = SeatCaller(tenantId, seatId);

                // Order 1: START + human wait answer saved on Cell A, then erase on Cell B.
                InternalCellDirectiveResponse started;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var s = await bridge.StartAsync(
                        StartReq("run-order-1", caller, requestText, deviceId, ["docs", "plan-approval"]), default);
                    s.Ok.Should().BeTrue($"{s.StatusCode} {s.Error}");
                    started = s.Value!;

                    var toWait = await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-order-1",
                        Caller = caller,
                        ElsaInstanceId = started.ElsaInstanceId,
                        BookmarkToken = started.BookmarkToken,
                        StepSeq = 1,
                        StageId = "plan",
                        Receipt = BrainCellPostgresTests.ValidReceipt(),
                    }, default);
                    toWait.Ok.Should().BeTrue();
                    var wait = toWait.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

                    var answered = await bridge.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-order-1",
                        Caller = caller,
                        ElsaInstanceId = started.ElsaInstanceId,
                        BookmarkToken = toWait.Value.BookmarkToken,
                        WaitId = wait.WaitId,
                        Choice = "approve",
                        Answer = typedAnswer,
                        AnsweredBy = AnsweredBy.User,
                    }, default);
                    answered.Ok.Should().BeTrue();
                }

                // Keep a sibling seat's run intact to verify isolation.
                var siblingCaller = SeatCaller("tenant-keep-999", "seat-keep-888");
                using (var scope = spA.CreateScope())
                {
                    var sib = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-sibling", siblingCaller, "SiblingTitle", "dev-sib"), default);
                    sib.Ok.Should().BeTrue();
                }

                using (var scope = spB.CreateScope())
                {
                    var erased = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                        .EraseAsync(caller, default);
                    erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
                    erased.Value!.Erased.Should().BeTrue();
                    erased.Value.Deleted.Should().Be(1);
                }

                // Order 2: erase answered on Cell B; START arriving on Cell A afterwards is refused.
                using (var scope = spA.CreateScope())
                {
                    var lateStart = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-order-2", caller, requestText, deviceId), default);
                    lateStart.Ok.Should().BeFalse();
                    lateStart.StatusCode.Should().Be(400);
                    lateStart.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);
                }

                // Every table in "Elsa" contains zero traces of the erased seat.
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, deviceId, requestText, typedAnswer);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    [Test]
    public async Task Start_held_before_commit_by_trigger_while_erase_runs_leaves_nothing()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "seat_erase_trigger", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-trig-erase-401";
                const string seatId = "seat-trig-erase-402";
                const string deviceId = "device-trig-erase-403";
                const string requestText = "TriggerHeldRequestText777";
                const string runId = "run-trig-held";
                const long gateKey = 8_765_432_221L;
                var caller = SeatCaller(tenantId, seatId);

                await InstallInsertHoldTriggerAsync(connStr, runId, gateKey);
                await using var gateConn = new NpgsqlConnection(connStr);
                await gateConn.OpenAsync();
                await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", gateConn))
                {
                    hold.Parameters.AddWithValue("k", gateKey);
                    await hold.ExecuteNonQueryAsync();
                }

                // Cell A's START enters PostgreSQL and blocks inside the BEFORE INSERT trigger.
                var startTask = Task.Run(async () =>
                {
                    using var scope = spA.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runId, caller, requestText, deviceId), default);
                });

                await WaitForAdvisoryLockWaiterAsync(connStr, gateKey, TimeSpan.FromSeconds(15));

                // While Cell A's START is held before commit, a short-timeout erase on Cell B gets 503 seat_busy.
                using (var scope = spB.CreateScope())
                {
                    var shortEraser = new BrainCellSeatEraser(
                        spB.GetRequiredService<IServiceScopeFactory>(),
                        spB.GetRequiredService<BrainCellOptions>(),
                        spB.GetRequiredService<ILogger<BrainCellSeatEraser>>(),
                        spB.GetRequiredService<ISeatErasureStore>(),
                        spB.GetRequiredService<SeatErasureMetrics>())
                    {
                        LockTimeout = TimeSpan.FromMilliseconds(250),
                    };
                    var busy = await shortEraser.EraseAsync(caller, default);
                    busy.Ok.Should().BeFalse();
                    busy.StatusCode.Should().Be(503);
                    busy.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }

                // Now start a waiting erase on Cell B and release Cell A's held INSERT.
                var eraseTask = Task.Run(async () =>
                {
                    using var scope = spB.CreateScope();
                    var waitingEraser = new BrainCellSeatEraser(
                        spB.GetRequiredService<IServiceScopeFactory>(),
                        spB.GetRequiredService<BrainCellOptions>(),
                        spB.GetRequiredService<ILogger<BrainCellSeatEraser>>(),
                        spB.GetRequiredService<ISeatErasureStore>(),
                        spB.GetRequiredService<SeatErasureMetrics>())
                    {
                        LockTimeout = TimeSpan.FromSeconds(15),
                    };
                    return await waitingEraser.EraseAsync(caller, default);
                });

                await Task.Delay(200);
                await using (var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", gateConn))
                {
                    unlock.Parameters.AddWithValue("k", gateKey);
                    await unlock.ExecuteNonQueryAsync();
                }

                var startRes = await startTask;
                var eraseRes = await eraseTask;
                startRes.Ok.Should().BeTrue();
                eraseRes.Ok.Should().BeTrue($"{eraseRes.StatusCode} {eraseRes.Error}");
                eraseRes.Value!.Erased.Should().BeTrue();
                eraseRes.Value.Deleted.Should().Be(1);

                await RemoveInsertHoldTriggerAsync(connStr);
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, deviceId, requestText);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    [Test]
    public async Task Start_held_before_commit_with_terminated_seat_lock_rolls_back_before_commit()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "seat_erase_trig_drop", async connStr =>
        {
            const string tenantId = "tenant-drop-411";
            const string seatId = "seat-drop-412";
            const string deviceId = "device-drop-413";
            const string requestText = "DroppedLockHeldRequestText888";
            const string runId = "run-drop-held";
            const long gateKey = 8_765_432_229L;
            var caller = SeatCaller(tenantId, seatId);

            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop,
                customize: s =>
                {
                    var pgStore = new PostgresSeatErasureStore(connStr, maxLockPoolSize: 16);
                    s.AddSingleton<ISeatErasureStore>(new NonCancellingSeatStore(pgStore));
                });
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                await InstallInsertHoldTriggerAsync(connStr, runId, gateKey);
                await using var gateConn = new NpgsqlConnection(connStr);
                await gateConn.OpenAsync();
                await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", gateConn))
                {
                    hold.Parameters.AddWithValue("k", gateKey);
                    await hold.ExecuteNonQueryAsync();
                }

                var startTask = Task.Run(async () =>
                {
                    using var scope = spA.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runId, caller, requestText, deviceId), default);
                });

                await WaitForAdvisoryLockWaiterAsync(connStr, gateKey, TimeSpan.FromSeconds(15));

                // Terminate Cell A's shared seat-lock backend while its INSERT transaction stays held in Postgres.
                var seatLockKey = SeatErasureKeys.ComputeAdvisoryLockKey(
                    CellPool.Desktop.ToWire(), caller.TenantId, caller.SeatId);
                await TerminateAdvisoryLockHoldersAsync(connStr, [seatLockKey]);

                // Cell B acquires the exclusive seat lock, commits the erasure mark, scans, and answers erased: true.
                using (var scope = spB.CreateScope())
                {
                    var eraseRes = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                        .EraseAsync(caller, default);
                    eraseRes.Ok.Should().BeTrue($"{eraseRes.StatusCode} {eraseRes.Error}");
                    eraseRes.Value!.Erased.Should().BeTrue();
                }

                // Release Cell A's trigger: SavedChangesAsync checks the erasure mark before COMMIT and rolls back.
                await using (var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", gateConn))
                {
                    unlock.Parameters.AddWithValue("k", gateKey);
                    await unlock.ExecuteNonQueryAsync();
                }

                var startRes = await startTask;
                startRes.Ok.Should().BeFalse();
                startRes.StatusCode.Should().Be(400);
                startRes.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);

                await RemoveInsertHoldTriggerAsync(connStr);
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, deviceId, requestText);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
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
            if (Convert.ToInt64(await check.ExecuteScalarAsync()) == 0)
                return;
            await Task.Delay(50);
        }
        throw new TimeoutException("Timed out waiting for terminated advisory-lock backends to exit.");
    }

    private sealed class NonCancellingSeatStore(PostgresSeatErasureStore inner) : ISeatErasureStore
    {
        public bool IsReady => inner.IsReady;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public async Task<ISeatLockHandle?> TryAcquireSharedSeatLockAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
            => await inner.TryAcquireSharedSeatLockAsync(pool, tenantId, seatId, timeout, ct).ConfigureAwait(false) is { } h
                ? new NonCancellingHandle(h) : null;
        public Task<ISeatLockHandle?> TryAcquireExclusiveSeatLockAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct)
            => inner.TryAcquireExclusiveSeatLockAsync(pool, tenantId, seatId, timeout, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct)
            => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct)
            => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task VerifyStartNotErasedInTransactionAsync(DbConnection? conn, DbTransaction? tx, string seatHash, CancellationToken ct)
            => inner.VerifyStartNotErasedInTransactionAsync(conn, tx, seatHash, ct);
        public Task<int> PruneExpiredAsync(CancellationToken ct) => inner.PruneExpiredAsync(ct);
        public Task<int> IncrementUnreadableAttemptAsync(string instanceId, CancellationToken ct)
            => inner.IncrementUnreadableAttemptAsync(instanceId, ct);
        public Task ClearUnreadableAttemptsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
            => inner.ClearUnreadableAttemptsAsync(instanceIds, ct);
        public Task<string?> TryGetParentInstanceIdAsync(string instanceId, CancellationToken ct)
            => inner.TryGetParentInstanceIdAsync(instanceId, ct);
        public Task<IReadOnlyList<string>> GetChildInstanceIdsAsync(string parentInstanceId, CancellationToken ct)
            => inner.GetChildInstanceIdsAsync(parentInstanceId, ct);
        public Task<long> ForceDeleteInstanceRowsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct)
            => inner.ForceDeleteInstanceRowsAsync(instanceIds, ct);

        private sealed class NonCancellingHandle(ISeatLockHandle innerHandle) : ISeatLockHandle
        {
            public string SeatHash => innerHandle.SeatHash;
            public CancellationToken HandleLostToken => CancellationToken.None;
            public ValueTask DisposeAsync() => innerHandle.DisposeAsync();
        }
    }

    [Test]
    public async Task Other_rows_deleted_during_scan_does_not_skip_erased_seats_runs()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "seat_erase_scan_shift", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-scan-501";
                const string seatId = "seat-scan-502";
                const string deviceId = "device-scan-503";
                const string requestText = "ScanShiftRequestText666";
                var caller = SeatCaller(tenantId, seatId);
                var otherCaller = SeatCaller("tenant-other-599", "seat-other-599");

                var otherIds = new List<string>();
                var ownedCount = 60;
                for (var i = 0; i < ownedCount; i++)
                {
                    using var scope = sp.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var o = await bridge.StartAsync(StartReq($"run-other-{i}", otherCaller, $"Other {i}", "dev-o"), default);
                    o.Ok.Should().BeTrue();
                    otherIds.Add(o.Value!.ElsaInstanceId);
                    var m = await bridge.StartAsync(StartReq($"run-mine-{i}", caller, $"{requestText}-{i}", deviceId), default);
                    m.Ok.Should().BeTrue();
                }

                var eraser = new BrainCellSeatEraser(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<BrainCellOptions>(),
                    sp.GetRequiredService<ILogger<BrainCellSeatEraser>>(),
                    sp.GetRequiredService<ISeatErasureStore>(),
                    sp.GetRequiredService<SeatErasureMetrics>())
                {
                    LockTimeout = TimeSpan.FromSeconds(10),
                    OnScanBatchForTesting = async (batchIndex, ct) =>
                    {
                        if (batchIndex == 0)
                        {
                            using var scope = sp.CreateScope();
                            await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceManager>()
                                .BulkDeleteAsync(new WorkflowInstanceFilter { Ids = otherIds.Take(15).ToList() }, ct);
                        }
                    },
                };

                var res = await eraser.EraseAsync(caller, default);
                res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                res.Value!.Erased.Should().BeTrue();
                res.Value.Deleted.Should().Be(ownedCount);

                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, deviceId, requestText);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    [Test]
    public async Task Unreadable_rows_for_this_seat_other_seat_and_unknown_owner_on_Postgres()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "seat_erase_unreadable", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-unrd-601";
                const string seatId = "seat-unrd-602";
                const string deviceId = "device-unrd-603";
                const string requestText = "UnreadableOwnedRequestText333";
                var caller = SeatCaller(tenantId, seatId);
                var otherCaller = SeatCaller("tenant-other-699", "seat-other-699");

                string otherId;
                string ownedCorruptId;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    otherId = (await bridge.StartAsync(StartReq("run-other-corrupt", otherCaller, "OtherCorrupt", "dev-oc"), default)).Value!.ElsaInstanceId;
                    ownedCorruptId = (await bridge.StartAsync(StartReq("run-owned-corrupt", caller, requestText, deviceId), default)).Value!.ElsaInstanceId;
                }

                // Corrupt both rows' Data JSON directly in PostgreSQL while leaving ownership in tamma_brain_run_claims.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var cmd = new NpgsqlCommand("""
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Data" = '{corrupt-json', "DataCompressionAlgorithm" = 'None'
                        WHERE "Id" = ANY(@ids);
                        """, conn);
                    cmd.Parameters.AddWithValue("ids", new[] { otherId, ownedCorruptId });
                    await cmd.ExecuteNonQueryAsync();
                }

                // First 5 erasure calls alternating between Cell A and Cell B return 503 seat_busy (durable DB counter).
                for (var i = 1; i <= BrainCellSeatEraser.UnreadableForceDeleteAfterFailures; i++)
                {
                    var host = i % 2 == 1 ? spA : spB;
                    using var scope = host.CreateScope();
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                        .EraseAsync(caller, default);
                    res.Ok.Should().BeFalse($"call {i} must return 503");
                    res.StatusCode.Should().Be(503);
                    res.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }

                // Call 6 deletes the confirmed-owner corrupt row (and leaves otherCaller's corrupt row untouched).
                using (var scope = spB.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                        .EraseAsync(caller, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    res.Value!.Erased.Should().BeTrue();
                    res.Value.Deleted.Should().Be(1);
                }

                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, deviceId, requestText);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(
                            conn, """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", otherId)))
                        .Should().Be(1, "another seat's unreadable row must remain untouched");
                }

                // Now strip ownership from otherId so its owner is unknown: erasing a third seat never deletes it
                // and raises the fixed error log + counter metric on every call.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var cmd = new NpgsqlCommand($"""
                        DELETE FROM "Elsa"."{PostgresRunClaimFence.TableName}" WHERE instance_id = @id;
                        """, conn);
                    cmd.Parameters.AddWithValue("id", otherId);
                    await cmd.ExecuteNonQueryAsync();
                }

                var thirdCaller = SeatCaller("tenant-third-701", "seat-third-702");
                var captureLogger = new CapturingLogger<BrainCellSeatEraser>();
                var metrics = spA.GetRequiredService<SeatErasureMetrics>();
                var beforeMetric = metrics.UnreadableUnknownOwnerCount;
                for (var i = 1; i <= BrainCellSeatEraser.UnreadableForceDeleteAfterFailures + 2; i++)
                {
                    var eraser = new BrainCellSeatEraser(
                        spA.GetRequiredService<IServiceScopeFactory>(),
                        spA.GetRequiredService<BrainCellOptions>(),
                        captureLogger,
                        spA.GetRequiredService<ISeatErasureStore>(),
                        metrics);
                    var res = await eraser.EraseAsync(thirdCaller, default);
                    res.StatusCode.Should().Be(503);
                    res.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }

                (metrics.UnreadableUnknownOwnerCount - beforeMetric)
                    .Should().Be(BrainCellSeatEraser.UnreadableForceDeleteAfterFailures + 2);
                captureLogger.Entries.Where(e => e.Level == LogLevel.Error)
                    .Should().AllSatisfy(e =>
                    {
                        e.EventId.Should().Be(BrainCellSeatEraser.UnreadableUnknownOwnerEventId);
                        e.Message.Should().Contain(otherId);
                        e.Message.Should().NotContain("tenant-third-701");
                        e.Message.Should().NotContain("seat-third-702");
                    });
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(
                            conn, """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", otherId)))
                        .Should().Be(1, "unknown-owner unreadable row must never be deleted");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    [Test]
    public async Task Another_seats_start_is_not_blocked_and_seat_can_start_after_mark_expires()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "seat_erase_expiry", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var seat1 = SeatCaller("tenant-exp-801", "seat-exp-1");
                var seat2 = SeatCaller("tenant-exp-801", "seat-exp-2");

                // While seat-1's exclusive lock is held on Cell A, seat-2's START on Cell B succeeds immediately.
                var storeA = spA.GetRequiredService<ISeatErasureStore>();
                await using (var exclusive = await storeA.TryAcquireExclusiveSeatLockAsync(
                    CellPool.Desktop.ToWire(), seat1.TenantId, seat1.SeatId, TimeSpan.FromSeconds(2), default))
                {
                    exclusive.Should().NotBeNull();
                    using var scope = spB.CreateScope();
                    var otherStart = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-other-seat", seat2, "Other seat ok", "dev-2"), default);
                    otherStart.Ok.Should().BeTrue();
                }

                // Erase seat-1 -> START refused on Cell B.
                using (var scope = spA.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(seat1, default)).Ok.Should().BeTrue();

                using (var scope = spB.CreateScope())
                {
                    var refused = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-refused", seat1, "Refused", "dev-1"), default);
                    refused.StatusCode.Should().Be(400);
                    refused.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);
                }

                // Expire the mark in Postgres -> seat-1 can start again on Cell B.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        UPDATE "Elsa"."{PostgresSeatErasureStore.TableName}"
                        SET expires_at = NOW() - INTERVAL '1 second';
                        """);
                }

                using (var scope = spB.CreateScope())
                {
                    var allowed = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-after-expiry", seat1, "Allowed after expiry", "dev-1"), default);
                    allowed.Ok.Should().BeTrue($"{allowed.StatusCode} {allowed.Error}");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    [Test]
    public async Task Child_spawn_and_continue_exclude_erased_seat_across_two_cells()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "seat_erase_children", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-ch-901";
                const string seatId = "seat-ch-902";
                const string deviceId = "device-ch-903";
                const string requestText = "ChildSpawnEraseText999";
                var caller = SeatCaller(tenantId, seatId);

                InternalCellDirectiveResponse root;
                using (var scope = spA.CreateScope())
                {
                    var s = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-fanout-erase", caller, requestText, deviceId, ["fanout:2"]), default);
                    s.Ok.Should().BeTrue();
                    root = s.Value!;
                }

                // Race NextStep (which spawns 2 fan-out children) on Cell A against EraseAsync on Cell B.
                var nextTask = Task.Run(async () =>
                {
                    using var scope = spA.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .NextStepAsync(new InternalCellNextStepRequest
                        {
                            RunId = "run-fanout-erase",
                            Caller = caller,
                            ElsaInstanceId = root.ElsaInstanceId,
                            BookmarkToken = root.BookmarkToken,
                            StepSeq = 1,
                            StageId = "plan",
                            Receipt = BrainCellPostgresTests.ValidReceipt(),
                        }, default);
                });
                var eraseTask = Task.Run(async () =>
                {
                    for (var i = 0; i < 5; i++)
                    {
                        using var scope = spB.CreateScope();
                        var r = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                            .EraseAsync(caller, default);
                        if (r.Ok) return r;
                        await Task.Delay(100);
                    }
                    using var finalScope = spB.CreateScope();
                    return await finalScope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                        .EraseAsync(caller, default);
                });

                await nextTask;
                var eraseRes = await eraseTask;
                eraseRes.Ok.Should().BeTrue($"{eraseRes.StatusCode} {eraseRes.Error}");
                eraseRes.Value!.Erased.Should().BeTrue();

                // Continue and NextStep after erasure cannot recreate or advance anything.
                using (var scope = spA.CreateScope())
                {
                    var cont = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .ContinueAsync(new InternalCellContinueRequest
                        {
                            RunId = "run-fanout-erase",
                            Caller = caller,
                            ElsaInstanceId = root.ElsaInstanceId,
                        }, default);
                    cont.Ok.Should().BeFalse();
                    cont.StatusCode.Should().Be(404);
                }

                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, deviceId, requestText);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    private sealed class CapturingLogger<T> : ILogger<T>
    {
        public sealed record Entry(LogLevel Level, EventId EventId, string Message);
        public ConcurrentQueue<Entry> Entries { get; } = new();

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => Entries.Enqueue(new Entry(logLevel, eventId, formatter(state, exception)));
    }
}
