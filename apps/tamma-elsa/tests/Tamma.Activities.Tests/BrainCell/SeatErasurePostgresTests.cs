using System.Collections.Concurrent;
using System.Diagnostics;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Real PostgreSQL 16 integration tests for seat erasure across two cells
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

    /// <summary>Asserts none of the forbidden tokens appear in any table in schema <c>"Elsa"</c>.</summary>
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
            PostgresSeatErasureStore.ErasuresTableName,
            PostgresSeatErasureStore.OwnersTableName,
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
            while (await reader.ReadAsync())
                tables.Add(reader.GetString(0));

        foreach (var required in expectedTables)
            tables.Should().Contain(required, $"table \"Elsa\".\"{required}\" must exist and be checked");

        foreach (var table in tables)
        {
            foreach (var token in forbiddenTokens)
            {
                await using var checkCmd = new NpgsqlCommand($"""
                    SELECT COUNT(*) FROM "Elsa"."{table}" t WHERE t::text LIKE @pattern;
                    """, conn);
                checkCmd.Parameters.AddWithValue("pattern", $"%{token}%");
                Convert.ToInt64(await checkCmd.ExecuteScalarAsync())
                    .Should().Be(0, $"table \"Elsa\".\"{table}\" must contain zero occurrences of '{token}'");
            }
        }
    }

    /// <summary>Asserts zero rows exist for any of <paramref name="instanceIds"/> across all 6 Elsa instance tables.</summary>
    private static async Task AssertNoInstanceRowsByIdAsync(string connStr, params string[] instanceIds)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        var checks = new (string Table, string Col)[]
        {
            ("WorkflowInstances", "Id"),
            ("Bookmarks", "WorkflowInstanceId"),
            ("BookmarkQueueItems", "WorkflowInstanceId"),
            ("WorkflowInboxMessages", "WorkflowInstanceId"),
            ("ActivityExecutionRecords", "WorkflowInstanceId"),
            ("WorkflowExecutionLogRecords", "WorkflowInstanceId"),
        };
        foreach (var (table, col) in checks)
        {
            await using var cmd = new NpgsqlCommand(
                $"""SELECT COUNT(*) FROM "Elsa"."{table}" WHERE "{col}" = ANY(@ids);""", conn);
            cmd.Parameters.AddWithValue("ids", instanceIds);
            Convert.ToInt64(await cmd.ExecuteScalarAsync())
                .Should().Be(0, $"table \"Elsa\".\"{table}\" must have zero rows for erased instance ids");
        }
    }

    private static async Task InstallHoldTriggerAsync(
        string connStr, string table, string matchColumn, string matchValue, long gateKey)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await BrainCellPostgresTests.ExecAsync(conn, $"""
            CREATE OR REPLACE FUNCTION "Elsa".tamma_test_hold_write() RETURNS trigger AS $$
            BEGIN
                IF NEW."{matchColumn}" = '{matchValue.Replace("'", "''")}' THEN
                    PERFORM pg_advisory_xact_lock({gateKey});
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;

            DROP TRIGGER IF EXISTS trg_tamma_test_hold_write ON "Elsa"."{table}";
            CREATE TRIGGER trg_tamma_test_hold_write
            BEFORE INSERT ON "Elsa"."{table}"
            FOR EACH ROW EXECUTE FUNCTION "Elsa".tamma_test_hold_write();
            """);
    }

    private static async Task RemoveHoldTriggerAsync(string connStr, string table)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await BrainCellPostgresTests.ExecAsync(conn, $"""
            DROP TRIGGER IF EXISTS trg_tamma_test_hold_write ON "Elsa"."{table}";
            DROP FUNCTION IF EXISTS "Elsa".tamma_test_hold_write();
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

    private static async Task<int> TerminateWaitersOnAdvisoryKeyAsync(string connStr, long key)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            SELECT COUNT(*) FROM (
                SELECT pg_terminate_backend(pid)
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND granted = FALSE
                  AND pid <> pg_backend_pid()
                  AND ((classid::bigint << 32) | (objid::bigint & 4294967295)) = @k
            ) t;
            """, conn);
        cmd.Parameters.AddWithValue("k", key);
        return Convert.ToInt32(await cmd.ExecuteScalarAsync());
    }

    private static async Task InsertQueueAndInboxRowsAsync(string connStr, string instanceId, string markerText)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO "Elsa"."BookmarkQueueItems"
                ("Id", "WorkflowInstanceId", "CorrelationId", "BookmarkId", "StimulusHash", "ActivityInstanceId", "ActivityTypeName", "CreatedAt", "SerializedOptions", "TenantId")
            VALUES (@qid, @inst, @marker, 'bm-q', 'sh', 'ai', 'Test', NOW(), @marker, NULL);
            INSERT INTO "Elsa"."WorkflowInboxMessages"
                ("Id", "ActivityTypeName", "Hash", "WorkflowInstanceId", "CorrelationId", "ActivityInstanceId", "CreatedAt", "ExpiresAt", "SerializedBookmarkPayload", "SerializedInput")
            VALUES (@iid, 'Test', 'ih', @inst, @marker, 'ai', NOW(), NOW() + INTERVAL '1 hour', @marker, @marker);
            """, conn);
        cmd.Parameters.AddWithValue("qid", "q-" + Guid.NewGuid().ToString("N")[..12]);
        cmd.Parameters.AddWithValue("iid", "i-" + Guid.NewGuid().ToString("N")[..12]);
        cmd.Parameters.AddWithValue("inst", instanceId);
        cmd.Parameters.AddWithValue("marker", markerText);
        await cmd.ExecuteNonQueryAsync();
    }

    // ── (1) Minimal privileges, concurrent boot, cell off creates no tables ──

    [Test]
    public async Task Schema_creation_uses_minimal_privileges_and_only_data_rights_after_setup()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_privs", async connStr =>
        {
            var suffix = Guid.NewGuid().ToString("N")[..10];
            var createRole = $"tamma_se_create_{suffix}";
            var dmlRole = $"tamma_se_dml_{suffix}";
            const string pw = "test_seat_erase_pw_932";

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

                // Two cells booting concurrently with USAGE+CREATE succeed once.
                var storeA = new PostgresSeatErasureStore(createConn);
                var storeB = new PostgresSeatErasureStore(createConn);
                await Task.WhenAll(storeA.EnsureSchemaAsync(), storeB.EnsureSchemaAsync());
                storeA.IsReady.Should().BeTrue();
                storeB.IsReady.Should().BeTrue();

                // After first setup, SELECT/INSERT/UPDATE/DELETE only is enough.
                await using (var admin = new NpgsqlConnection(connStr))
                {
                    await admin.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(admin, $"""
                        GRANT SELECT, INSERT, UPDATE, DELETE ON "Elsa"."{PostgresSeatErasureStore.ErasuresTableName}" TO {dmlRole};
                        GRANT SELECT, INSERT, UPDATE, DELETE ON "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" TO {dmlRole};
                        """);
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

    // ── (2) Both orders across two cells + queue & inbox rows (erase + retention) ──

    [Test]
    public async Task Erase_and_start_both_orders_across_two_cells_with_queue_and_inbox_rows()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_both_orders", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-pg-101";
                const string seatId = "seat-pg-202";
                const string deviceId = "device-pg-303";
                const string requestText = "UniqueRequestTextAlpha98765";
                const string typedAnswer = "UniqueTypedHumanAnswer54321";
                var caller = SeatCaller(tenantId, seatId);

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

                // Add BookmarkQueueItems and WorkflowInboxMessages rows for the erased run.
                await InsertQueueAndInboxRowsAsync(connStr, started.ElsaInstanceId, requestText);

                // Sibling seat run (also with queue & inbox rows) to verify normal retention delete too.
                var siblingCaller = SeatCaller("tenant-keep-999", "seat-keep-888");
                string sibId;
                using (var scope = spA.CreateScope())
                {
                    var sib = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-sibling", siblingCaller, "SiblingTitle", "dev-sib"), default);
                    sib.Ok.Should().BeTrue();
                    sibId = sib.Value!.ElsaInstanceId;
                }
                await InsertQueueAndInboxRowsAsync(connStr, sibId, "SiblingQueueMarker");

                // Erase on Cell B.
                using (var scope = spB.CreateScope())
                {
                    var erased = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                        .EraseAsync(caller, default);
                    erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
                    erased.Value!.Erased.Should().BeTrue();
                    erased.Value.Deleted.Should().Be(1);
                }

                // Late START on Cell A is refused with 400 invalid_caller.
                using (var scope = spA.CreateScope())
                {
                    var lateStart = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-order-2", caller, requestText, deviceId), default);
                    lateStart.StatusCode.Should().Be(400);
                    lateStart.Error.Should().Be(ElsaBrainCellBridgeService.SeatErasedError);
                }

                await AssertNoInstanceRowsByIdAsync(connStr, started.ElsaInstanceId);
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, deviceId, requestText, typedAnswer);

                // Normal retention delete on sibling removes queue & inbox rows AND removes its owner row last.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "CreatedAt" = NOW() - INTERVAL '200 hours', "UpdatedAt" = NOW() - INTERVAL '200 hours'
                        WHERE "Id" = '{sibId}';
                        """);
                }
                var retention = new DesktopCellRetentionService(
                    spA.GetRequiredService<IServiceScopeFactory>(),
                    spA.GetRequiredService<BrainCellOptions>(),
                    TimeProvider.System,
                    new DesktopCellRetentionMetrics(),
                    NullLogger<DesktopCellRetentionService>.Instance);
                (await retention.SweepOnceAsync(default)).Should().Be(1);
                await AssertNoInstanceRowsByIdAsync(connStr, sibId);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(
                            conn, $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id""", ("id", sibId)))
                        .Should().Be(0, "normal retention delete must remove the owner row last");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── (3) Killed between bookmark/log and instance, for root and child ──

    [Test]
    public async Task Killed_between_bookmark_log_and_instance_for_root_and_child_erased_by_id()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_half_written", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-half-1";
                const string seatId = "seat-half-1";
                const string rootId = "root-killed-before-inst";
                const string childId = "child-killed-before-inst";
                const string marker = "HalfWrittenUniquePayload444";
                var caller = SeatCaller(tenantId, seatId);

                var store = sp.GetRequiredService<ISeatErasureStore>();
                await store.ReserveOwnerAsync(rootId, rootId, CellPool.Desktop.ToWire(), tenantId, seatId, TimeSpan.FromSeconds(5), default);
                await store.ReserveOwnerAsync(childId, rootId, CellPool.Desktop.ToWire(), tenantId, seatId, TimeSpan.FromSeconds(5), default);

                // Write bookmarks, activity execution records, execution logs, queue items and inbox messages
                // with NO WorkflowInstances row (process killed mid-DefaultCommitStateHandler).
                using (var scope = sp.CreateScope())
                {
                    var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
                    var actStore = scope.ServiceProvider.GetRequiredService<IActivityExecutionStore>();
                    var logStore = scope.ServiceProvider.GetRequiredService<IWorkflowExecutionLogStore>();
                    foreach (var id in new[] { rootId, childId })
                    {
                        await bmStore.SaveAsync(new StoredBookmark
                        {
                            Id = "bm-" + id,
                            Name = "WaitForDesktopStep",
                            Hash = "h-" + id,
                            WorkflowInstanceId = id,
                            CorrelationId = marker,
                            ActivityInstanceId = "ai",
                            CreatedAt = DateTimeOffset.UtcNow,
                        }, default);
                        await actStore.SaveAsync(new ActivityExecutionRecord
                        {
                            Id = "act-" + id,
                            WorkflowInstanceId = id,
                            ActivityId = "a1",
                            ActivityNodeId = "n1",
                            ActivityType = "Test",
                            ActivityName = marker,
                            StartedAt = DateTimeOffset.UtcNow,
                        }, default);
                        await logStore.AddAsync(new WorkflowExecutionLogRecord
                        {
                            Id = "log-" + id,
                            WorkflowDefinitionId = DesktopCyclePolicy.RootWorkflowId,
                            WorkflowDefinitionVersionId = "v1",
                            WorkflowInstanceId = id,
                            WorkflowVersion = 1,
                            ActivityInstanceId = "ai",
                            ActivityId = "a1",
                            ActivityType = "Test",
                            ActivityName = "Test",
                            ActivityNodeId = "n1",
                            Timestamp = DateTimeOffset.UtcNow,
                            Sequence = 1,
                            EventName = "Started",
                            Message = marker,
                        }, default);
                        await InsertQueueAndInboxRowsAsync(connStr, id, marker);
                    }
                }

                using (var scope = sp.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                        .EraseAsync(caller, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    res.Value!.Erased.Should().BeTrue();
                }

                await AssertNoInstanceRowsByIdAsync(connStr, rootId, childId);
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, marker);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── (4) Transaction lock on saving connection (commit + dropped connection) ──

    [Test]
    public async Task Start_transaction_lock_serializes_with_erase_and_dropped_saving_connection_rolls_back()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_tx_lock", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                // Case A: START holds pg_advisory_xact_lock_shared inside its saving transaction until commit.
                const string tenantA = "tenant-tx-a";
                const string seatA = "seat-tx-a";
                const string runA = "run-tx-commit";
                const string textA = "TxCommitPayload555";
                const long gateA = 8_765_432_301L;
                var callerA = SeatCaller(tenantA, seatA);

                await InstallHoldTriggerAsync(connStr, "WorkflowInstances", "CorrelationId", runA, gateA);
                await using (var gateConn = new NpgsqlConnection(connStr))
                {
                    await gateConn.OpenAsync();
                    await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", gateConn))
                    {
                        hold.Parameters.AddWithValue("k", gateA);
                        await hold.ExecuteNonQueryAsync();
                    }

                    var startTask = Task.Run(async () =>
                    {
                        using var scope = spA.CreateScope();
                        return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                            .StartAsync(StartReq(runA, callerA, textA, "dev-a"), default);
                    });

                    await WaitForAdvisoryLockWaiterAsync(connStr, gateA, TimeSpan.FromSeconds(15));

                    var eraseTask = Task.Run(async () =>
                    {
                        using var scope = spB.CreateScope();
                        return await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                            .EraseAsync(callerA, default);
                    });

                    await Task.Delay(250);
                    eraseTask.IsCompleted.Should().BeFalse("erase exclusive xact barrier must wait while START holds shared xact lock");

                    await using (var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", gateConn))
                    {
                        unlock.Parameters.AddWithValue("k", gateA);
                        await unlock.ExecuteNonQueryAsync();
                    }

                    var startRes = await startTask;
                    var eraseRes = await eraseTask;
                    startRes.Ok.Should().BeTrue();
                    eraseRes.Ok.Should().BeTrue($"{eraseRes.StatusCode} {eraseRes.Error}");
                    eraseRes.Value!.Deleted.Should().Be(1);
                }
                await RemoveHoldTriggerAsync(connStr, "WorkflowInstances");
                await AssertNothingInElsaSchemaAsync(connStr, tenantA, seatA, textA);

                // Case B: saving connection drops after checking the mark and before commit -> rolls back,
                // releases pg_advisory_xact_lock_shared, erase succeeds and leaves zero rows in every table.
                const string tenantB = "tenant-tx-b";
                const string seatB = "seat-tx-b";
                const string runB = "run-tx-drop";
                const string textB = "TxDropPayload666";
                const long gateB = 8_765_432_302L;
                var callerB = SeatCaller(tenantB, seatB);

                await InstallHoldTriggerAsync(connStr, "WorkflowInstances", "CorrelationId", runB, gateB);
                await using (var gateConn = new NpgsqlConnection(connStr))
                {
                    await gateConn.OpenAsync();
                    await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", gateConn))
                    {
                        hold.Parameters.AddWithValue("k", gateB);
                        await hold.ExecuteNonQueryAsync();
                    }

                    var startTask = Task.Run(async () =>
                    {
                        using var scope = spA.CreateScope();
                        try
                        {
                            return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                                .StartAsync(StartReq(runB, callerB, textB, "dev-b"), default);
                        }
                        catch
                        {
                            return BrainCellResult<InternalCellDirectiveResponse>.Fail(503, "dropped");
                        }
                    });

                    await WaitForAdvisoryLockWaiterAsync(connStr, gateB, TimeSpan.FromSeconds(15));
                    (await TerminateWaitersOnAdvisoryKeyAsync(connStr, gateB)).Should().BeGreaterThanOrEqualTo(1);

                    using (var scope = spB.CreateScope())
                    {
                        var eraseRes = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                            .EraseAsync(callerB, default);
                        eraseRes.Ok.Should().BeTrue($"{eraseRes.StatusCode} {eraseRes.Error}");
                    }

                    await startTask;
                    await using (var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", gateConn))
                    {
                        unlock.Parameters.AddWithValue("k", gateB);
                        await unlock.ExecuteNonQueryAsync();
                    }
                }
                await RemoveHoldTriggerAsync(connStr, "WorkflowInstances");
                await AssertNothingInElsaSchemaAsync(connStr, tenantB, seatB, textB);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── (5) Bulk SQL save (ExecuteSqlRawAsync) intercepted during an erase ──

    [Test]
    public async Task Bulk_sql_save_during_erase_is_guarded_by_command_interceptor()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_bulk_sql", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-bulk-1";
                const string seatId = "seat-bulk-1";
                const string instId = "inst-bulk-1";
                const string bulkText = "BulkSqlUniquePayload777";
                var caller = SeatCaller(tenantId, seatId);
                var seatStore = spA.GetRequiredService<ISeatErasureStore>();

                // 1. Mark seat erased on Cell B -> bulk SQL save (EFCoreActivityExecutionStore.AddManyAsync -> BulkInsertAsync -> ExecuteSqlRawAsync)
                // under SeatWriteContext MUST be rejected with SeatErasedException and insert zero rows!
                using (var scope = spB.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default)).Ok.Should().BeTrue();

                var lease = new SeatWriteLease(
                    CellPool.Desktop.ToWire(),
                    SeatErasureKeys.ComputeSeatHash(CellPool.Desktop.ToWire(), tenantId, seatId),
                    SeatErasureKeys.ComputeAdvisoryLockKey(CellPool.Desktop.ToWire(), tenantId, seatId),
                    seatStore,
                    TimeSpan.FromSeconds(5));

                using (SeatWriteContext.Push(lease))
                using (var scope = spA.CreateScope())
                {
                    var actStore = scope.ServiceProvider.GetRequiredService<IActivityExecutionStore>();
                    var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
                    await FluentActions.Awaiting(() => actStore.AddManyAsync(new[]
                    {
                        new ActivityExecutionRecord
                        {
                            Id = "act-bulk-rejected",
                            WorkflowInstanceId = instId,
                            ActivityId = "a1",
                            ActivityNodeId = "n1",
                            ActivityType = "Test",
                            ActivityName = bulkText,
                            StartedAt = DateTimeOffset.UtcNow,
                        },
                    })).Should().ThrowAsync<SeatErasedException>();

                    await FluentActions.Awaiting(() => bmStore.SaveManyAsync(new[]
                    {
                        new StoredBookmark
                        {
                            Id = "bm-bulk-rejected",
                            WorkflowInstanceId = instId,
                            Name = "Test",
                            Hash = "h",
                            CorrelationId = bulkText,
                        },
                    }, default).AsTask()).Should().ThrowAsync<SeatErasedException>();
                }
                await AssertNoInstanceRowsByIdAsync(connStr, instId);
                await AssertNothingInElsaSchemaAsync(connStr, bulkText);

                // 2. Bulk SQL save in-flight BEFORE mark (held by BEFORE INSERT trigger on ActivityExecutionRecords)
                // holds pg_advisory_xact_lock_shared until commit -> erase waits, then deletes the bulk-inserted row!
                const string tenant2 = "tenant-bulk-2";
                const string seat2 = "seat-bulk-2";
                const string inst2 = "inst-bulk-2";
                const string bulkText2 = "BulkSqlHeldPayload888";
                const long gateKey = 8_765_432_311L;
                var caller2 = SeatCaller(tenant2, seat2);

                await seatStore.ReserveOwnerAsync(inst2, inst2, CellPool.Desktop.ToWire(), tenant2, seat2, TimeSpan.FromSeconds(5), default);
                await InstallHoldTriggerAsync(connStr, "ActivityExecutionRecords", "WorkflowInstanceId", inst2, gateKey);
                await using (var gateConn = new NpgsqlConnection(connStr))
                {
                    await gateConn.OpenAsync();
                    await using (var hold = new NpgsqlCommand("SELECT pg_advisory_lock(@k)", gateConn))
                    {
                        hold.Parameters.AddWithValue("k", gateKey);
                        await hold.ExecuteNonQueryAsync();
                    }

                    var lease2 = new SeatWriteLease(
                        CellPool.Desktop.ToWire(),
                        SeatErasureKeys.ComputeSeatHash(CellPool.Desktop.ToWire(), tenant2, seat2),
                        SeatErasureKeys.ComputeAdvisoryLockKey(CellPool.Desktop.ToWire(), tenant2, seat2),
                        seatStore,
                        TimeSpan.FromSeconds(10));

                    var bulkTask = Task.Run(async () =>
                    {
                        using var _ = SeatWriteContext.Push(lease2);
                        using var scope = spA.CreateScope();
                        await scope.ServiceProvider.GetRequiredService<IActivityExecutionStore>().AddManyAsync(new[]
                        {
                            new ActivityExecutionRecord
                            {
                                Id = "act-bulk-held",
                                WorkflowInstanceId = inst2,
                                ActivityId = "a1",
                                ActivityNodeId = "n1",
                                ActivityType = "Test",
                                ActivityName = bulkText2,
                                StartedAt = DateTimeOffset.UtcNow,
                            },
                        });
                    });

                    await WaitForAdvisoryLockWaiterAsync(connStr, gateKey, TimeSpan.FromSeconds(15));
                    var eraseTask = Task.Run(async () =>
                    {
                        using var scope = spB.CreateScope();
                        return await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                            .EraseAsync(caller2, default);
                    });

                    await Task.Delay(250);
                    eraseTask.IsCompleted.Should().BeFalse("erase must wait for bulk SQL transaction holding shared seat lock");

                    await using (var unlock = new NpgsqlCommand("SELECT pg_advisory_unlock(@k)", gateConn))
                    {
                        unlock.Parameters.AddWithValue("k", gateKey);
                        await unlock.ExecuteNonQueryAsync();
                    }

                    await bulkTask;
                    (await eraseTask).Ok.Should().BeTrue();
                }
                await RemoveHoldTriggerAsync(connStr, "ActivityExecutionRecords");
                await AssertNoInstanceRowsByIdAsync(connStr, inst2);
                await AssertNothingInElsaSchemaAsync(connStr, tenant2, seat2, bulkText2);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── (6) Unreadable rows (this seat, other seat, unknown owner reported ONCE across cells) ──

    [Test]
    public async Task Unreadable_rows_for_this_seat_other_seat_and_unknown_owner_reported_once_across_cells()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_unreadable", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, markBackfillDone: false);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, markBackfillDone: false);
            try
            {
                const string tenantId = "tenant-unrd-1";
                const string seatId = "seat-unrd-1";
                const string requestText = "UnreadableOwnedPayload333";
                var caller = SeatCaller(tenantId, seatId);
                var otherCaller = SeatCaller("tenant-other-2", "seat-other-2");
                var thirdCaller = SeatCaller("tenant-third-3", "seat-third-3");

                string ownedId, otherId, unknownId;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    ownedId = (await bridge.StartAsync(StartReq("run-owned-corrupt", caller, requestText, "d1"), default)).Value!.ElsaInstanceId;
                    otherId = (await bridge.StartAsync(StartReq("run-other-corrupt", otherCaller, "OtherCorrupt", "d2"), default)).Value!.ElsaInstanceId;
                    unknownId = (await bridge.StartAsync(StartReq("run-unknown-corrupt", thirdCaller, "UnknownCorrupt", "d3"), default)).Value!.ElsaInstanceId;
                }

                // Corrupt Data on all 3 rows; remove owner row ONLY from unknownId (simulating existing broken row).
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var corrupt = new NpgsqlCommand($"""
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Data" = @bad, "DataCompressionAlgorithm" = 'None'
                        WHERE "Id" = ANY(@ids);
                        DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @unknown;
                        """, conn);
                    corrupt.Parameters.AddWithValue("bad", "{corrupt-json");
                    corrupt.Parameters.AddWithValue("ids", new[] { ownedId, otherId, unknownId });
                    corrupt.Parameters.AddWithValue("unknown", unknownId);
                    await corrupt.ExecuteNonQueryAsync();
                }

                // Run backfill on BOTH cells concurrently -> unknown owner reported EXACTLY ONCE total!
                var logA = new CapturingLogger<BrainCellSeatErasureMaintenanceService>();
                var logB = new CapturingLogger<BrainCellSeatErasureMaintenanceService>();
                var metricsA = spA.GetRequiredService<SeatErasureMetrics>();
                var metricsB = spB.GetRequiredService<SeatErasureMetrics>();
                var maintA = new BrainCellSeatErasureMaintenanceService(
                    spA.GetRequiredService<IServiceScopeFactory>(), spA.GetRequiredService<BrainCellOptions>(),
                    spA.GetRequiredService<ISeatErasureStore>(), metricsA, TimeProvider.System, logA);
                var maintB = new BrainCellSeatErasureMaintenanceService(
                    spB.GetRequiredService<IServiceScopeFactory>(), spB.GetRequiredService<BrainCellOptions>(),
                    spB.GetRequiredService<ISeatErasureStore>(), metricsB, TimeProvider.System, logB);

                await Task.WhenAll(maintA.RunOwnerBackfillOnceAsync(default), maintB.RunOwnerBackfillOnceAsync(default));

                // Re-running backfill again still emits zero extra reports.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn,
                        $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.ErasuresTableName}" WHERE entry_key LIKE 'backfill:%';""");
                }
                await maintA.RunOwnerBackfillOnceAsync(default);
                await maintB.RunOwnerBackfillOnceAsync(default);

                (metricsA.UnreadableUnknownOwnerCount + metricsB.UnreadableUnknownOwnerCount).Should().Be(1);
                logA.Entries.Concat(logB.Entries).Where(e => e.Level == LogLevel.Error)
                    .Should().ContainSingle(e =>
                        e.EventId == BrainCellSeatEraser.UnreadableUnknownOwnerEventId
                        && e.Message.Contains(unknownId)
                        && !e.Message.Contains("tenant-third-3")
                        && !e.Message.Contains("seat-third-3"));

                // While unknownId exists, erase answers 503 and never deletes unknownId.
                for (var i = 0; i < 4; i++)
                {
                    using var scope = (i % 2 == 0 ? spA : spB).CreateScope();
                    var blocked = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    blocked.StatusCode.Should().Be(503);
                    blocked.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }

                // Remove unknownId (operator resolution), prune unknown-owner marker, then erase succeeds on FIRST call!
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""DELETE FROM "Elsa"."WorkflowInstances" WHERE "Id" = '{unknownId}';""");
                }
                await maintA.RunSecondPassOnceAsync(default);

                using (var scope = spB.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    res.Value!.Erased.Should().BeTrue();
                    res.Value.Deleted.Should().Be(1);
                }

                await AssertNoInstanceRowsByIdAsync(connStr, ownedId);
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, requestText);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(
                            conn, """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", otherId)))
                        .Should().Be(1, "another seat's unreadable row must remain untouched");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── (7) Two cells erasing simultaneously + retries + second pass + start after expiry ──

    [Test]
    public async Task Two_cells_erasing_simultaneously_late_write_gone_after_second_pass_and_start_after_expiry()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_concurrent_2nd", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var caller = SeatCaller("tenant-conc-1", "seat-conc-1");
                var ids = new List<string>();
                for (var i = 0; i < 6; i++)
                {
                    using var scope = (i % 2 == 0 ? spA : spB).CreateScope();
                    var s = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq($"run-conc-{i}", caller, $"Title-{i}", "dev-c"), default);
                    s.Ok.Should().BeTrue();
                    ids.Add(s.Value!.ElsaInstanceId);
                }

                // Two cells erase the same seat concurrently + retry.
                var results = await Task.WhenAll(
                    Task.Run(async () => { using var s = spA.CreateScope(); return await s.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default); }),
                    Task.Run(async () => { using var s = spB.CreateScope(); return await s.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default); }),
                    Task.Run(async () => { using var s = spA.CreateScope(); return await s.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default); }));
                results.Should().OnlyContain(r => r.Ok && r.Value!.Erased);
                results.Sum(r => r.Value!.Deleted).Should().Be(6);
                await AssertNoInstanceRowsByIdAsync(connStr, ids.ToArray());

                // Simulate a late write landing for an erased instance id after erased: true.
                var lateId = ids[0];
                const string lateMarker = "LateWriteAfterErase999";
                await InsertQueueAndInboxRowsAsync(connStr, lateId, lateMarker);

                // Stop BOTH cells completely and boot two fresh cells against the same database
                // to prove the second pass survives a full restart of both cells.
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
                (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
                (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);

                // Age erased_at past 65 minutes and run second pass on restarted Cell B -> late write and owner rows removed.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        UPDATE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        SET erased_at = NOW() - INTERVAL '70 minutes';
                        UPDATE "Elsa"."{PostgresSeatErasureStore.ErasuresTableName}"
                        SET expires_at = NOW() - INTERVAL '1 minute'
                        WHERE entry_key LIKE 'seat:%';
                        """);
                }

                var maint = new BrainCellSeatErasureMaintenanceService(
                    spB.GetRequiredService<IServiceScopeFactory>(), spB.GetRequiredService<BrainCellOptions>(),
                    spB.GetRequiredService<ISeatErasureStore>(), spB.GetRequiredService<SeatErasureMetrics>(),
                    TimeProvider.System, NullLogger<BrainCellSeatErasureMaintenanceService>.Instance);
                await maint.RunSecondPassOnceAsync(default);

                await AssertNoInstanceRowsByIdAsync(connStr, ids.ToArray());
                await AssertNothingInElsaSchemaAsync(connStr, lateMarker);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(
                            conn, $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = ANY(@ids)""", ("ids", ids.ToArray())))
                        .Should().Be(0, "second pass must delete expired erased owner rows");
                }

                // Now that the mark expired, a new start for the same seat succeeds.
                using (var scope = spA.CreateScope())
                {
                    var afterExpiry = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-after-expiry", caller, "After expiry", "dev-c"), default);
                    afterExpiry.Ok.Should().BeTrue($"{afterExpiry.StatusCode} {afterExpiry.Error}");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── (8) Running next-step, continue, timer and parked-run repair against erase ──

    [Test]
    public async Task Running_next_step_continue_timer_and_parked_run_against_erase_leave_nothing()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_live_ops", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-live-1";
                const string seatId = "seat-live-1";
                const string marker = "LiveOpsEraseText12345";
                var caller = SeatCaller(tenantId, seatId);

                InternalCellDirectiveResponse fanoutRoot, parkedRoot;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    fanoutRoot = (await bridge.StartAsync(StartReq("run-live-1", caller, marker, "d1", ["fanout:2"]), default)).Value!;
                    parkedRoot = (await bridge.StartAsync(StartReq("run-live-2", caller, marker, "d2"), default)).Value!;
                }

                // Make parkedRoot look idle so BrainCellParkedRunService targets it concurrently with erase.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "UpdatedAt" = NOW() - INTERVAL '48 hours'
                        WHERE "Id" = '{parkedRoot.ElsaInstanceId}';
                        """);
                }

                var parkedSvc = new BrainCellParkedRunService(
                    spA.GetRequiredService<IServiceScopeFactory>(),
                    spA.GetRequiredService<BrainCellOptions>(),
                    TimeProvider.System,
                    NullLogger<BrainCellParkedRunService>.Instance);

                // Race NextStep (spawns children), Continue, ParkedRun sweep, and delay-bookmark repair against EraseAsync.
                var nextTask = Task.Run(async () =>
                {
                    using var scope = spA.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(
                        new InternalCellNextStepRequest
                        {
                            RunId = "run-live-1",
                            Caller = caller,
                            ElsaInstanceId = fanoutRoot.ElsaInstanceId,
                            BookmarkToken = fanoutRoot.BookmarkToken,
                            StepSeq = 1,
                            StageId = "plan",
                            Receipt = BrainCellPostgresTests.ValidReceipt(),
                        }, default);
                });
                var contTask = Task.Run(async () =>
                {
                    using var scope = spA.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(
                        new InternalCellContinueRequest { RunId = "run-live-2", Caller = caller, ElsaInstanceId = parkedRoot.ElsaInstanceId }, default);
                });
                var parkedTask = Task.Run(() => parkedSvc.SweepOnceAsync(default));
                var repairTask = Task.Run(async () =>
                {
                    using var scope = spA.CreateScope();
                    var b = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    await b.RepairMissingDelayBookmarksWithStatusAsync(default);
                });
                var eraseTask = Task.Run(async () =>
                {
                    using var scope = spB.CreateScope();
                    return await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                });

                await Task.WhenAll(nextTask, contTask, parkedTask, repairTask, eraseTask);
                // Run one settling erase after concurrent in-flight calls finish (normal retry path).
                using (var scope = spB.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default)).Ok.Should().BeTrue();

                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, marker);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── (9) Backfill: old runs without owner rows, erase before done, non-Brain skipped ──

    [Test]
    public async Task Backfill_blocks_erase_until_done_reads_child_own_state_and_skips_non_brain_runs()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_backfill", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, markBackfillDone: false);
            try
            {
                const string tenantId = "tenant-bf-1";
                const string seatId = "seat-bf-1";
                const string marker = "PreE1BackfillText456";
                var caller = SeatCaller(tenantId, seatId);

                InternalCellDirectiveResponse root;
                IReadOnlyList<InternalChildSpawn> children;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    root = (await bridge.StartAsync(StartReq("run-bf", caller, marker, "d-bf", ["fanout:2"]), default)).Value!;
                    var spawned = await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-bf",
                        Caller = caller,
                        ElsaInstanceId = root.ElsaInstanceId,
                        BookmarkToken = root.BookmarkToken,
                        StepSeq = 1,
                        StageId = "plan",
                        Receipt = BrainCellPostgresTests.ValidReceipt(),
                    }, default);
                    children = spawned.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
                }

                // Wipe owner rows to simulate existing runs without owner rows, and insert a non-Brain Elsa workflow row.
                using (var scope = sp.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = "non-brain-pg-1",
                        DefinitionId = "create-issues",
                        DefinitionVersionId = "create-issues:v1",
                        Version = 1,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = "non-brain-pg-1", DefinitionId = "create-issues" },
                    }, default);
                }
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn,
                        $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}";""");
                }

                // Erase before backfill completes -> 503 seat_busy.
                using (var scope = sp.CreateScope())
                {
                    var blocked = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    blocked.StatusCode.Should().Be(503);
                    blocked.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }

                // Run backfill -> populates root + both children from their own state, skips non-Brain run.
                var maint = new BrainCellSeatErasureMaintenanceService(
                    sp.GetRequiredService<IServiceScopeFactory>(), sp.GetRequiredService<BrainCellOptions>(),
                    sp.GetRequiredService<ISeatErasureStore>(), sp.GetRequiredService<SeatErasureMetrics>(),
                    TimeProvider.System, NullLogger<BrainCellSeatErasureMaintenanceService>.Instance);
                (await maint.RunOwnerBackfillOnceAsync(default)).Should().BeTrue();

                using (var scope = sp.CreateScope())
                {
                    var erased = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
                    erased.Value!.Deleted.Should().Be(1 + children.Count);
                }

                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, marker);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(
                            conn, """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = 'non-brain-pg-1'"""))
                        .Should().Be(1, "non-Brain workflow must stay untouched");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── (10) 4-connection lock pool, no lock name in timeout exception, 10,000 instances < 5 s ──

    [Test]
    public async Task Lock_pool_of_four_and_10000_instances_erase_within_five_seconds()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_scale_10k", async connStr =>
        {
            // Verify timeout exception on PostgresAdvisoryDistributedLockProvider omits the lock name (no tenant/seat).
            var smallLockProvider = new PostgresAdvisoryDistributedLockProvider(connStr, maxPoolSize: 4);
            var sensitiveLockName = "tamma:brain-cell:start:secret-tenant-xyz:run-1";
            await using (var held = await smallLockProvider.AcquireLockAsync(sensitiveLockName, TimeSpan.FromSeconds(5)))
            {
                var act = () => smallLockProvider.AcquireLockAsync(sensitiveLockName, TimeSpan.FromMilliseconds(150)).AsTask();
                var ex = (await act.Should().ThrowAsync<TimeoutException>()).Which;
                ex.Message.Should().NotContain("secret-tenant-xyz");
                ex.Message.Should().NotContain(sensitiveLockName);
            }

            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, maxLockPoolSize: 4);
            try
            {
                const string tenantId = "tenant-10k";
                const string seatId = "seat-10k";
                const int count = 10_000;
                var caller = SeatCaller(tenantId, seatId);
                var seatHash = SeatErasureKeys.ComputeSeatHash(CellPool.Desktop.ToWire(), tenantId, seatId);

                // Seed 1 template instance + bookmark via Elsa stores, then clone 10,000 rows via jsonb_populate_record.
                const string tplInstId = "tpl-10k-inst";
                const string tplBmId = "tpl-10k-bm";
                using (var scope = sp.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = tplInstId,
                        DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                        DefinitionVersionId = "v1",
                        Version = 1,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = tplInstId, DefinitionId = DesktopCyclePolicy.RootWorkflowId },
                    }, default);
                    await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().SaveAsync(new StoredBookmark
                    {
                        Id = tplBmId,
                        Name = "Test",
                        Hash = "h",
                        WorkflowInstanceId = tplInstId,
                        CreatedAt = DateTimeOffset.UtcNow,
                    }, default);
                }

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var seed = new NpgsqlCommand($"""
                        INSERT INTO "Elsa"."WorkflowInstances"
                        SELECT (jsonb_populate_record(
                            NULL::"Elsa"."WorkflowInstances",
                            to_jsonb(tpl) || jsonb_build_object('Id', 'inst-10k-' || g)
                        )).*
                        FROM "Elsa"."WorkflowInstances" tpl, generate_series(1, {count}) g
                        WHERE tpl."Id" = @tplInst;

                        INSERT INTO "Elsa"."Bookmarks"
                        SELECT (jsonb_populate_record(
                            NULL::"Elsa"."Bookmarks",
                            to_jsonb(tpl) || jsonb_build_object('Id', 'bm-10k-' || g, 'WorkflowInstanceId', 'inst-10k-' || g)
                        )).*
                        FROM "Elsa"."Bookmarks" tpl, generate_series(1, {count}) g
                        WHERE tpl."Id" = @tplBm;

                        DELETE FROM "Elsa"."Bookmarks" WHERE "Id" = @tplBm;
                        DELETE FROM "Elsa"."WorkflowInstances" WHERE "Id" = @tplInst;

                        INSERT INTO "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                            (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at)
                        SELECT 'inst-10k-' || g, 'inst-10k-' || g, 'desktop', @tenant, @seat, @hash, NOW()
                        FROM generate_series(1, {count}) g;
                        """, conn);
                    seed.Parameters.AddWithValue("tplInst", tplInstId);
                    seed.Parameters.AddWithValue("tplBm", tplBmId);
                    seed.Parameters.AddWithValue("tenant", tenantId);
                    seed.Parameters.AddWithValue("seat", seatId);
                    seed.Parameters.AddWithValue("hash", seatHash);
                    await seed.ExecuteNonQueryAsync();
                }

                var sw = Stopwatch.StartNew();
                using (var scope = sp.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    sw.Stop();
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    res.Value!.Erased.Should().BeTrue();
                    res.Value.Deleted.Should().Be(count);
                }

                sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(5),
                    $"erasing {count} instances took {sw.Elapsed.TotalSeconds:0.00}s, must be < 5s");

                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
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
