using System.Collections.Concurrent;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Elsa.Common.Models;
using Elsa.Extensions;
using Elsa.Features.Services;
using Elsa.Scheduling;
using Elsa.Scheduling.Activities;
using Elsa.Scheduling.Schedules;
using Elsa.Scheduling.Tasks;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Models;
using Elsa.Workflows.Options;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Requests;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.LlmCall;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Scheduling;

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

    /// <summary>Asserts zero rows exist for any of <paramref name="instanceIds"/> across all 7 guarded tables.</summary>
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
            (PostgresRunClaimFence.TableName, "instance_id"),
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

    /// <summary>
    /// Installs a hold trigger named <c>trg_tamma_z_test_hold_write</c> so it runs alphabetically
    /// AFTER <c>trg_tamma_guard_erased_instance</c>, meaning the guard trigger's <c>FOR SHARE</c>
    /// lock on <c>tamma_brain_run_owners</c> is already held while this trigger waits on <paramref name="gateKey"/>.
    /// </summary>
    private static async Task InstallHoldTriggerAsync(
        string connStr, string table, string triggerEvent, string matchColumn, string matchValue, long gateKey)
    {
        var isDelete = triggerEvent.Equals("DELETE", StringComparison.OrdinalIgnoreCase);
        var rowRef = isDelete ? "OLD" : "NEW";
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await BrainCellPostgresTests.ExecAsync(conn, $"""
            CREATE OR REPLACE FUNCTION "Elsa".tamma_test_hold_write() RETURNS trigger AS $$
            BEGIN
                IF {rowRef}."{matchColumn}" = '{matchValue.Replace("'", "''")}' THEN
                    PERFORM pg_advisory_xact_lock({gateKey});
                END IF;
                RETURN {rowRef};
            END;
            $$ LANGUAGE plpgsql;

            DROP TRIGGER IF EXISTS trg_tamma_z_test_hold_write ON "Elsa"."{table}";
            CREATE TRIGGER trg_tamma_z_test_hold_write
            BEFORE {triggerEvent} ON "Elsa"."{table}"
            FOR EACH ROW EXECUTE FUNCTION "Elsa".tamma_test_hold_write();
            """);
    }

    private static async Task RemoveHoldTriggerAsync(string connStr, string table)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await BrainCellPostgresTests.ExecAsync(conn, $"""
            DROP TRIGGER IF EXISTS trg_tamma_z_test_hold_write ON "Elsa"."{table}";
            DROP FUNCTION IF EXISTS "Elsa".tamma_test_hold_write();
            """);
    }

    private static async Task<int> WaitForAdvisoryLockWaiterPidAsync(string connStr, long key, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await using var cmd = new NpgsqlCommand("""
                SELECT pid
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND granted = FALSE
                  AND ((classid::bigint << 32) | (objid::bigint & 4294967295)) = @k
                LIMIT 1;
                """, conn);
            cmd.Parameters.AddWithValue("k", key);
            var raw = await cmd.ExecuteScalarAsync();
            if (raw is int pid) return pid;
            await Task.Delay(50);
        }
        throw new TimeoutException($"Timed out waiting for blocked waiter on advisory lock {key}.");
    }

    private static async Task InsertQueueAndInboxRowsAsync(string connStr, string instanceId, string markerText, string? bookmarkId = null)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync();
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO "Elsa"."BookmarkQueueItems"
                ("Id", "WorkflowInstanceId", "CorrelationId", "BookmarkId", "StimulusHash", "ActivityInstanceId", "ActivityTypeName", "CreatedAt", "SerializedOptions", "TenantId")
            VALUES (@qid, @inst, @marker, @bmId, 'sh', 'ai', 'Test', NOW(), @marker, NULL);
            INSERT INTO "Elsa"."WorkflowInboxMessages"
                ("Id", "ActivityTypeName", "Hash", "WorkflowInstanceId", "CorrelationId", "ActivityInstanceId", "CreatedAt", "ExpiresAt", "SerializedBookmarkPayload", "SerializedInput")
            VALUES (@iid, 'Test', 'ih', @inst, @marker, 'ai', NOW(), NOW() + INTERVAL '1 hour', @marker, @marker);
            """, conn);
        cmd.Parameters.AddWithValue("qid", "q-" + Guid.NewGuid().ToString("N")[..12]);
        cmd.Parameters.AddWithValue("iid", "i-" + Guid.NewGuid().ToString("N")[..12]);
        cmd.Parameters.AddWithValue("inst", instanceId);
        cmd.Parameters.AddWithValue("bmId", bookmarkId ?? "bm-q");
        cmd.Parameters.AddWithValue("marker", markerText);
        await cmd.ExecuteNonQueryAsync();
    }

    private static async Task<string> SeedBookmarkTemplateJsonAsync(IServiceProvider sp, string connStr, string templateId = "tpl-bm-seed")
    {
        const string tplInstId = "tbr-tpl-inst";
        var seatStore = sp.GetRequiredService<ISeatErasureStore>();
        await seatStore.ReserveOwnerAsync(tplInstId, tplInstId, CellPool.Desktop.ToWire(), "tpl-tenant", "tpl-seat", TimeSpan.FromSeconds(5), default);
        try
        {
            using (var scope = sp.CreateScope())
            {
                await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().SaveAsync(new StoredBookmark
                {
                    Id = templateId,
                    Name = "Test",
                    Hash = "h",
                    WorkflowInstanceId = tplInstId,
                    CreatedAt = DateTimeOffset.UtcNow,
                }, default);
            }
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            var json = (string)(await BrainCellPostgresTests.ScalarAsync(conn,
                """SELECT to_jsonb(b)::text FROM "Elsa"."Bookmarks" b WHERE b."Id" = @id;""", ("id", templateId)))!;
            await BrainCellPostgresTests.ExecAsync(conn, """DELETE FROM "Elsa"."Bookmarks" WHERE "Id" = @id;""", ("id", templateId));
            return json;
        }
        finally
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync();
            await BrainCellPostgresTests.ExecAsync(conn,
                $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = '{tplInstId}';""");
        }
    }

    private static NpgsqlCommand BuildCloneBookmarkCmd(
        NpgsqlConnection conn, NpgsqlTransaction? tx, string templateJson, string bookmarkId, string instanceId)
    {
        const string sql = """
            INSERT INTO "Elsa"."Bookmarks"
            SELECT (jsonb_populate_record(
                NULL::"Elsa"."Bookmarks",
                @tpl::jsonb || jsonb_build_object('Id', @id, 'WorkflowInstanceId', @inst)
            )).*;
            """;
        var cmd = tx is null ? new NpgsqlCommand(sql, conn) : new NpgsqlCommand(sql, conn, tx);
        cmd.Parameters.AddWithValue("tpl", templateJson);
        cmd.Parameters.AddWithValue("id", bookmarkId);
        cmd.Parameters.AddWithValue("inst", instanceId);
        return cmd;
    }

    // ── (0) Npgsql transaction-object reuse proof + database trigger enforcement ──

    [Test]
    public async Task Npgsql_reuses_transaction_object_and_trigger_refuses_second_write_after_commit_rollback_and_pooled_reopen()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_npgsql_reuse", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var pool = CellPool.Desktop.ToWire();
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                var bmTemplate = await SeedBookmarkTemplateJsonAsync(sp, connStr);
                var pooledConnStr = new NpgsqlConnectionStringBuilder(connStr)
                {
                    Pooling = true,
                    MaxPoolSize = 1,
                }.ConnectionString;

                async Task RunReuseCaseAsync(string caseName, string instanceId, string seatId, bool rollbackFirst, bool reopenPooled)
                {
                    await seatStore.ReserveOwnerAsync(instanceId, instanceId, pool, "tenant-reuse", seatId, TimeSpan.FromSeconds(5), default);

                    NpgsqlTransaction tx1;
                    NpgsqlConnection conn1 = new(pooledConnStr);
                    await conn1.OpenAsync();
                    try
                    {
                        tx1 = await conn1.BeginTransactionAsync();
                        await using (var cmd = BuildCloneBookmarkCmd(conn1, tx1, bmTemplate, $"bm-1-{caseName}", instanceId))
                            await cmd.ExecuteNonQueryAsync();
                        if (rollbackFirst) await tx1.RollbackAsync();
                        else await tx1.CommitAsync();
                        await tx1.DisposeAsync();
                    }
                    finally
                    {
                        if (reopenPooled) await conn1.DisposeAsync();
                    }

                    // Erase the seat between the first and second transactions.
                    using (var scope = sp.CreateScope())
                    {
                        var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                            .EraseAsync(SeatCaller("tenant-reuse", seatId), default);
                        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    }

                    // Second transaction reuses the exact same NpgsqlTransaction object; trigger still refuses with P0410.
                    NpgsqlConnection conn2 = reopenPooled ? new NpgsqlConnection(pooledConnStr) : conn1;
                    if (reopenPooled) await conn2.OpenAsync();
                    try
                    {
                        await using var tx2 = await conn2.BeginTransactionAsync();
                        ReferenceEquals(tx1, tx2).Should().BeTrue(
                            $"Npgsql reuses NpgsqlTransaction objects ({caseName})");

                        await using var cmd2 = BuildCloneBookmarkCmd(conn2, tx2, bmTemplate, $"bm-2-{caseName}", instanceId);
                        var ex = await FluentActions.Awaiting(() => cmd2.ExecuteNonQueryAsync())
                            .Should().ThrowAsync<PostgresException>();
                        ex.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState,
                            $"database trigger must refuse write on reused transaction ({caseName})");
                        SeatErasureErrors.IsInstanceErased(ex.Which).Should().BeTrue();
                    }
                    finally
                    {
                        await conn2.DisposeAsync();
                    }
                }

                await RunReuseCaseAsync("after_commit", "tbr-inst-reuse-commit", "seat-reuse-1", rollbackFirst: false, reopenPooled: false);
                await RunReuseCaseAsync("after_rollback", "tbr-inst-reuse-rollback", "seat-reuse-2", rollbackFirst: true, reopenPooled: false);
                await RunReuseCaseAsync("pooled_reopen", "tbr-inst-reuse-reopen", "seat-reuse-3", rollbackFirst: false, reopenPooled: true);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── (1) Concurrent schema & trigger installation across two booting cells ──

    [Test]
    public async Task Schema_and_triggers_install_idempotently_across_concurrent_cells()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_concurrent_boot", async connStr =>
        {
            // Start from an empty database (Elsa migrations + claim fence only; seat-erasure tables and triggers absent).
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr, CellPool.Desktop, installSeatSchema: false);
            try
            {
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn, """
                        SELECT COUNT(*) FROM information_schema.tables
                        WHERE table_schema = 'Elsa' AND table_name IN ('tamma_brain_run_owners', 'tamma_brain_seat_erasures');
                        """)).Should().Be(0, "database must start without seat-erasure tables before concurrent install");
                }

                var storeA = new PostgresSeatErasureStore(connStr);
                var storeB = new PostgresSeatErasureStore(connStr);
                await Task.WhenAll(storeA.EnsureSchemaAsync(), storeB.EnsureSchemaAsync());
                storeA.IsReady.Should().BeTrue();
                storeB.IsReady.Should().BeTrue();
                (await storeA.VerifyTriggersEnabledAsync()).Should().BeTrue();
                (await storeB.VerifyTriggersEnabledAsync()).Should().BeTrue();
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── (1a) Held START blocks erase on owner row lock; release & terminated backend both end clean ──

    [Test]
    public async Task Held_start_blocks_erase_on_owner_row_lock_then_completes_cleanly_on_release_and_kill()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_held_start", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                // Sub-case 1: held START releases and commits; erase unblocks and deletes everything on first erase.
                await RunHeldStartCaseAsync(connStr, spA, spB, "tenant-hs-1", "seat-hs-1", "run-hs-release", 92000101L, terminateStart: false);

                // Sub-case 2: held START backend is terminated via pg_terminate_backend; erase unblocks and returns erased: true.
                await RunHeldStartCaseAsync(connStr, spA, spB, "tenant-hs-2", "seat-hs-2", "run-hs-kill", 92000102L, terminateStart: true);
            }
            finally
            {
                await RemoveHoldTriggerAsync(connStr, "WorkflowInstances");
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    private static async Task RunHeldStartCaseAsync(
        string connStr,
        ServiceProvider spA,
        ServiceProvider spB,
        string tenantId,
        string seatId,
        string runId,
        long gateKey,
        bool terminateStart)
    {
        var caller = SeatCaller(tenantId, seatId);
        var seatHash = SeatErasureKeys.ComputeSeatHash(CellPool.Desktop.ToWire(), tenantId, seatId);

        await InstallHoldTriggerAsync(connStr, "WorkflowInstances", "INSERT", "CorrelationId", runId, gateKey);
        NpgsqlConnection? gateConn = new(connStr);
        await gateConn.OpenAsync();
        await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_lock({gateKey});");

        try
        {
            var startTask = Task.Run(async () =>
            {
                using var scope = spA.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                    .StartAsync(StartReq(runId, caller, $"HeldStart-{runId}", $"dev-{runId}"), default);
            });

            // Wait for START's saving backend to reach the hold trigger (after guard trigger took FOR SHARE on owner row).
            var startPid = await WaitForAdvisoryLockWaiterPidAsync(connStr, gateKey, TimeSpan.FromSeconds(15));

            // Confirm START's backend holds a lock on tamma_brain_run_owners.
            await using (var obs = new NpgsqlConnection(connStr))
            {
                await obs.OpenAsync();
                var ownerLocks = Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs, $"""
                    SELECT COUNT(*)
                    FROM pg_locks l
                    JOIN pg_class c ON c.oid = l.relation
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE l.pid = @pid
                      AND n.nspname = 'Elsa'
                      AND c.relname = '{PostgresSeatErasureStore.OwnersTableName}'
                      AND l.granted = TRUE;
                    """, ("pid", startPid)));
                ownerLocks.Should().BeGreaterThan(0, "saving START backend must hold FOR SHARE lock on owner row");
            }

            // Launch Erase on Cell B.
            var eraseTask = Task.Run(async () =>
            {
                using var scope = spB.CreateScope();
                return await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>()
                    .EraseAsync(caller, default);
            });

            // Wait until Erase commits the seat mark AND blocks on startPid's owner row lock.
            var blockedConfirmed = false;
            var markConfirmed = false;
            var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
            while (DateTimeOffset.UtcNow < deadline)
            {
                if (eraseTask.IsCompleted)
                {
                    // Print full diagnostic before failing so any premature exit is immediately clear.
                    try
                    {
                        var early = await eraseTask;
                        Assert.Fail($"Erase completed before held START finished: ok={early.Ok} status={early.StatusCode} error={early.Error} deleted={early.Value?.Deleted}");
                    }
                    catch (Exception ex)
                    {
                        Assert.Fail($"Erase threw before held START finished: {ex}");
                    }
                }

                await using var obs = new NpgsqlConnection(connStr);
                await obs.OpenAsync();
                markConfirmed = Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs, $"""
                    SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.ErasuresTableName}"
                    WHERE entry_key = @k AND expires_at > NOW();
                    """, ("k", SeatErasureKeys.SeatMarkKey(seatHash)))) > 0;
                blockedConfirmed = Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs, """
                    SELECT COUNT(*)
                    FROM pg_stat_activity a
                    WHERE a.pid <> @startPid
                      AND a.query LIKE '%tamma_brain_run_owners%'
                      AND @startPid = ANY(pg_blocking_pids(a.pid));
                    """, ("startPid", startPid))) > 0;

                if (markConfirmed && blockedConfirmed) break;
                await Task.Delay(50);
            }

            markConfirmed.Should().BeTrue("erasure mark must already be committed while erase waits on owner row lock");
            blockedConfirmed.Should().BeTrue("erase must be waiting on START backend's FOR SHARE lock on tamma_brain_run_owners");

            if (terminateStart)
            {
                await using var killConn = new NpgsqlConnection(connStr);
                await killConn.OpenAsync();
                await BrainCellPostgresTests.ExecAsync(killConn, $"SELECT pg_terminate_backend({startPid});");
            }

            // Release gate so START either finishes cleanly (release) or has already rolled back (kill).
            await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_unlock({gateKey});");
            await gateConn.DisposeAsync();
            gateConn = null;

            var eraseResult = await eraseTask;
            eraseResult.Ok.Should().BeTrue($"{eraseResult.StatusCode} {eraseResult.Error}");
            eraseResult.Value!.Erased.Should().BeTrue();

            try { await startTask; } catch { /* terminated backend throws on START */ }

            // Zero rows left after the FIRST erase (no second erase needed).
            await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, runId, $"HeldStart-{runId}", $"dev-{runId}");
        }
        finally
        {
            if (gateConn is not null)
            {
                try { await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_unlock({gateKey});"); } catch { }
                await gateConn.DisposeAsync();
            }
            await RemoveHoldTriggerAsync(connStr, "WorkflowInstances");
        }
    }

    // ── (1b) First claim during erase + live NextStep/Respond/Continue/DelayFor/Repair/ParkedRun ──

    [Test]
    public async Task First_claim_during_erase_and_live_ops_leave_zero_rows_after_first_erase()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_live_ops", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, fenceB) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                // Sub-case 1: First claim taken on Cell B during erase (before and after erased_at),
                // plus held NextStep, Respond, and Continue -> 0 rows after FIRST erased: true.
                const string tenantId = "tenant-live-1";
                const string seatId = "seat-live-1";
                var caller = SeatCaller(tenantId, seatId);

                InternalCellDirectiveResponse runNext, runRespond, runContinue;
                const string unclaimedId = "tbr-zzzz-live-unclaimed-1";
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    runNext = (await bridge.StartAsync(StartReq("run-live-next", caller, "LiveNextTitle", "dev-live-1"), default)).Value!;
                    runContinue = (await bridge.StartAsync(StartReq("run-live-cont", caller, "LiveContTitle", "dev-live-1"), default)).Value!;

                    var rWaitStart = (await bridge.StartAsync(StartReq("run-live-resp", caller, "LiveRespTitle", "dev-live-1", ["docs", "plan-approval"]), default)).Value!;
                    runRespond = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-live-resp",
                        Caller = caller,
                        ElsaInstanceId = rWaitStart.ElsaInstanceId,
                        BookmarkToken = rWaitStart.BookmarkToken,
                        StepSeq = 1,
                        StageId = "plan",
                        Receipt = BrainCellPostgresTests.ValidReceipt(),
                    }, default)).Value!;
                }

                // Seed the unclaimed run with a fixed id that deterministically sorts after runNext's hex GUID.
                string.CompareOrdinal(runNext.ElsaInstanceId, unclaimedId).Should().BeLessThan(0);
                await spA.GetRequiredService<ISeatErasureStore>().ReserveOwnerAsync(
                    unclaimedId, unclaimedId, CellPool.Desktop.ToWire(), tenantId, seatId, TimeSpan.FromSeconds(5), default);
                using (var scope = spA.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = unclaimedId,
                        DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                        DefinitionVersionId = "v1",
                        Version = 1,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState
                        {
                            Id = unclaimedId,
                            DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                            Properties = new Dictionary<string, object>
                            {
                                [ElsaBrainCellBridgeService.PropTenant] = tenantId,
                                [ElsaBrainCellBridgeService.PropSeat] = seatId,
                                [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire(),
                                [ElsaBrainCellBridgeService.PropRunId] = "run-live-claim",
                            },
                        },
                    }, default);
                }

                // Confirm unclaimedId has NO claim row yet.
                await using (var obs = new NpgsqlConnection(connStr))
                {
                    await obs.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs,
                            """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", unclaimedId)))
                        .Should().Be(0);
                }

                // Hold NextStep's UPDATE on runNext so Erase blocks on runNext's owner lock (before erased_at commits).
                const long gateKey = 92000201L;
                await InstallHoldTriggerAsync(connStr, "WorkflowInstances", "UPDATE", "Id", runNext.ElsaInstanceId, gateKey);
                NpgsqlConnection? gateConn = new(connStr);
                await gateConn.OpenAsync();
                await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_lock({gateKey});");

                try
                {
                    var nextTask = Task.Run(async () =>
                    {
                        using var scope = spA.CreateScope();
                        return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(
                            new InternalCellNextStepRequest
                            {
                                RunId = "run-live-next",
                                Caller = caller,
                                ElsaInstanceId = runNext.ElsaInstanceId,
                                BookmarkToken = runNext.BookmarkToken,
                                StepSeq = 1,
                                StageId = "plan",
                                Receipt = BrainCellPostgresTests.ValidReceipt(),
                            }, default);
                    });

                    var nextPid = await WaitForAdvisoryLockWaiterPidAsync(connStr, gateKey, TimeSpan.FromSeconds(15));

                    // Start Erase on Cell B and wait deterministically until it is blocked by nextPid on tamma_brain_run_owners.
                    var eraseTask = Task.Run(async () =>
                    {
                        using var scope = spB.CreateScope();
                        return await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    });

                    var eraseBlocked = false;
                    var blockDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
                    while (DateTimeOffset.UtcNow < blockDeadline)
                    {
                        await using var obs = new NpgsqlConnection(connStr);
                        await obs.OpenAsync();
                        eraseBlocked = Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs, """
                            SELECT COUNT(*) FROM pg_stat_activity a
                            WHERE a.pid <> @nextPid
                              AND a.query LIKE '%tamma_brain_run_owners%'
                              AND @nextPid = ANY(pg_blocking_pids(a.pid));
                            """, ("nextPid", nextPid))) > 0;
                        if (eraseBlocked) break;
                        await Task.Delay(50);
                    }
                    eraseBlocked.Should().BeTrue("erase must be deterministically waiting on runNext's owner lock");

                    // Case A (claim wins before erased_at commits): first claim on unclaimedId MUST succeed right now,
                    // and then be deleted by erase step (d).
                    var firstClaim = await fenceB.AcquireAsync(unclaimedId, createIfMissing: true, default);
                    firstClaim.Should().NotBeNull("claim acquired before erased_at commits must succeed");
                    await using (var obs = new NpgsqlConnection(connStr))
                    {
                        await obs.OpenAsync();
                        Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs,
                                """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", unclaimedId)))
                            .Should().Be(1, "first claim row exists while erase is waiting");
                    }

                    // Release gate -> nextTask commits -> erase completes and deletes everything including unclaimedId's claim.
                    await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_unlock({gateKey});");
                    await gateConn.DisposeAsync();
                    gateConn = null;

                    var erased = await eraseTask;
                    erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
                    erased.Value!.Erased.Should().BeTrue();
                    var nextRes = await nextTask;
                    (nextRes.Ok || (nextRes.StatusCode == 404 && nextRes.Error == "unknown_instance"))
                        .Should().BeTrue($"nextTask won before erased_at committed (got {nextRes.StatusCode} {nextRes.Error})");
                }
                finally
                {
                    if (gateConn is not null)
                    {
                        try { await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_unlock({gateKey});"); } catch { }
                        await gateConn.DisposeAsync();
                    }
                    await RemoveHoldTriggerAsync(connStr, "WorkflowInstances");
                }

                // Case B (erase wins before claim): first claim attempted AFTER erased_at commits MUST fail with P0410.
                var lateClaimEx = await FluentActions.Awaiting(() => fenceB.AcquireAsync(unclaimedId, createIfMissing: true, default))
                    .Should().ThrowAsync<Exception>();
                SeatErasureErrors.IsInstanceErased(lateClaimEx.Which).Should().BeTrue();

                // Running-run endpoints AFTER delete return 404 unknown_instance.
                var wait = runRespond.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var respAfter = await bridge.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-live-resp",
                        Caller = caller,
                        ElsaInstanceId = runRespond.ElsaInstanceId,
                        BookmarkToken = runRespond.BookmarkToken,
                        WaitId = wait.WaitId,
                        Choice = "approve",
                        AnsweredBy = AnsweredBy.User,
                    }, default);
                    respAfter.StatusCode.Should().Be(404);
                    respAfter.Error.Should().Be("unknown_instance");

                    var contAfter = await bridge.ContinueAsync(new InternalCellContinueRequest
                    {
                        RunId = "run-live-cont",
                        Caller = caller,
                        ElsaInstanceId = runContinue.ElsaInstanceId,
                    }, default);
                    contAfter.StatusCode.Should().Be(404);
                    contAfter.Error.Should().Be("unknown_instance");
                }

                // After the FIRST erase, ZERO rows remain in any of the 7 tables.
                await AssertNoInstanceRowsByIdAsync(connStr,
                    unclaimedId, runNext.ElsaInstanceId, runRespond.ElsaInstanceId, runContinue.ElsaInstanceId);
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, "LiveClaimTitle", "LiveNextTitle", "LiveRespTitle", "LiveContTitle");

                // Sub-case 1b: Running-run endpoint when erased_at is ALREADY set but delete has NOT run yet -> MUST answer 404 unknown_instance.
                const string preDelTenant = "tenant-predel-1";
                const string preDelSeat = "seat-predel-1";
                var preDelCaller = SeatCaller(preDelTenant, preDelSeat);
                InternalCellDirectiveResponse runPreDelete;
                using (var scope = spA.CreateScope())
                {
                    runPreDelete = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-live-predel", preDelCaller, "PreDelTitle", "dev-predel-1"), default)).Value!;
                }
                await spB.GetRequiredService<ISeatErasureStore>()
                    .MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), preDelTenant, preDelSeat, TimeSpan.FromSeconds(5), default);
                using (var scope = spA.CreateScope())
                {
                    var preDelRes = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(
                        new InternalCellNextStepRequest
                        {
                            RunId = "run-live-predel",
                            Caller = preDelCaller,
                            ElsaInstanceId = runPreDelete.ElsaInstanceId,
                            BookmarkToken = runPreDelete.BookmarkToken,
                            StepSeq = 1,
                            StageId = "plan",
                            Receipt = BrainCellPostgresTests.ValidReceipt(),
                        }, default);
                    preDelRes.Ok.Should().BeFalse();
                    preDelRes.StatusCode.Should().Be(404, "save refused by trigger before delete must answer 404 unknown_instance");
                    preDelRes.Error.Should().Be("unknown_instance");
                }
                using (var scope = spB.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(preDelCaller, default)).Ok.Should().BeTrue();
                await AssertNoInstanceRowsByIdAsync(connStr, runPreDelete.ElsaInstanceId);

                // Sub-case 2: Synchronized DelayFor timer firing through SingleFireScheduler (no wall-clock sleep)
                // against an erased run -> treated as gone (no retry), 0 rows left in all 7 tables.
                const string timerTenant = "tenant-timer-1";
                const string timerSeat = "seat-timer-1";
                var timerCaller = SeatCaller(timerTenant, timerSeat);
                InternalCellDirectiveResponse timerWait;
                string delayBookmarkId;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var s = (await bridge.StartAsync(
                        StartReq("run-live-timer", timerCaller, "TimerRacePayload", "dev-timer-1", ["docs", "plan-approval", "wait-timeout:60"]), default)).Value!;
                    timerWait = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-live-timer",
                        Caller = timerCaller,
                        ElsaInstanceId = s.ElsaInstanceId,
                        BookmarkToken = s.BookmarkToken,
                        StepSeq = 1,
                        StageId = "plan",
                        Receipt = BrainCellPostgresTests.ValidReceipt(),
                    }, default)).Value!;
                    timerWait.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

                    var bms = (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                        .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = timerWait.ElsaInstanceId })).ToList();
                    delayBookmarkId = bms.Single(b => b.Id != timerWait.BookmarkToken).Id;
                }

                // Mark erased (BEFORE delete) so ResumeWorkflowTask hits P0410 inside SingleFireScheduler.
                await spB.GetRequiredService<ISeatErasureStore>()
                    .MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), timerTenant, timerSeat, TimeSpan.FromSeconds(5), default);

                var timerLog = new CapturingLogger<SingleFireScheduler>();
                var schedClock = new FakeTimeProvider(DateTimeOffset.UtcNow);
                using (var detScheduler = new SingleFireScheduler(
                    spA.GetRequiredService<IServiceScopeFactory>(),
                    spA.GetRequiredService<ICronParser>(),
                    schedClock,
                    timerLog) { RetryDelay = TimeSpan.FromSeconds(2) })
                {
                    var task = new ResumeWorkflowTask(new ScheduleExistingWorkflowInstanceRequest
                    {
                        WorkflowInstanceId = timerWait.ElsaInstanceId,
                        BookmarkId = delayBookmarkId,
                    });
                    await detScheduler.ScheduleAsync(
                        "tamma-test-erased-timer",
                        task,
                        new SpecificInstantSchedule(schedClock.GetUtcNow() + TimeSpan.FromSeconds(1)),
                        default);

                    schedClock.Advance(TimeSpan.FromSeconds(2));
                    var logDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
                    while (DateTimeOffset.UtcNow < logDeadline
                           && !timerLog.Entries.Any(e => e.Message.Contains("no longer exists")))
                    {
                        await Task.Delay(25);
                    }
                    timerLog.Entries.Should().ContainSingle(e => e.Message.Contains("no longer exists"),
                        "SingleFireScheduler must treat P0410 as gone, not retry");
                    timerLog.Entries.Should().NotContain(e => e.Level == LogLevel.Error);

                    // Advance past RetryDelay and confirm no retry fired.
                    schedClock.Advance(TimeSpan.FromSeconds(30));
                    await Task.Delay(50);
                    timerLog.Entries.Should().HaveCount(1);
                }

                // Finish full erase and verify overdue-timer backfill/sweep + parked-run sweep leave 0 rows and 0 errors.
                using (var scope = spB.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(timerCaller, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                }

                using (var overdue = new BrainCellOverdueTimerService(
                    spA.GetRequiredService<IServiceScopeFactory>(),
                    spA.GetRequiredService<BrainCellOptions>(),
                    TimeProvider.System,
                    NullLogger<BrainCellOverdueTimerService>.Instance,
                    spA.GetRequiredService<WorkflowSeedReadiness>()))
                {
                    (await overdue.BackfillAsync(default)).Should().Be(0);
                    (await overdue.SweepOnceAsync(default)).Should().Be(0);
                }

                using (var parked = new BrainCellParkedRunService(
                    spA.GetRequiredService<IServiceScopeFactory>(),
                    spA.GetRequiredService<BrainCellOptions>(),
                    TimeProvider.System,
                    NullLogger<BrainCellParkedRunService>.Instance))
                {
                    (await parked.SweepOnceAsync(default)).Should().Be(0);
                }

                await AssertNoInstanceRowsByIdAsync(connStr, timerWait.ElsaInstanceId);
                await AssertNothingInElsaSchemaAsync(connStr, timerTenant, timerSeat, "TimerRacePayload");
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── (1c) 24h retention, renewal, 2-cell restart, concurrent second pass, failed tx rollback, new start after 65m ──

    [Test]
    public async Task SecondPass_HandlesRenewalRestartConcurrencyAndRollback()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_24h_second_pass", async connStr =>
        {
            const string tenantId = "tenant-24h-1";
            const string seatId = "seat-24h-1";
            var caller = SeatCaller(tenantId, seatId);
            string erasedInstId;

            string bmTemplate;
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                bmTemplate = await SeedBookmarkTemplateJsonAsync(spA, connStr);
                using (var scope = spA.CreateScope())
                {
                    var s = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-24h-1", caller, "Retain24hPayload", "dev-24h-1"), default)).Value!;
                    erasedInstId = s.ElsaInstanceId;
                }

                using (var scope = spB.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    res.Ok.Should().BeTrue();
                }

                // Backdate erased_at to 23h59m ago: write is STILL refused and second pass does NOT remove owner row.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        UPDATE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        SET erased_at = NOW() - INTERVAL '23 hours 59 minutes'
                        WHERE instance_id = @id;
                        """, ("id", erasedInstId));
                }

                var maintA = new BrainCellSeatErasureMaintenanceService(
                    spA.GetRequiredService<IServiceScopeFactory>(),
                    spA.GetRequiredService<BrainCellOptions>(),
                    spA.GetRequiredService<ISeatErasureStore>(),
                    TimeProvider.System,
                    NullLogger<BrainCellSeatErasureMaintenanceService>.Instance);
                (await maintA.RunSecondPassOnceAsync(default)).Should().Be(0);

                // Write at 24h - 1m is still refused by database trigger.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var cmd = BuildCloneBookmarkCmd(conn, null, bmTemplate, "bm-2359", erasedInstId);
                    var ex = await FluentActions.Awaiting(() => cmd.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
                    ex.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState);
                }

                // Repeat erase moves erased_at forward to NOW (not preserved at 23h59m ago).
                using (var scope = spA.CreateScope())
                {
                    var repeat = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    repeat.Ok.Should().BeTrue();
                }

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    var ageSeconds = Convert.ToDouble(await BrainCellPostgresTests.ScalarAsync(conn, $"""
                        SELECT EXTRACT(EPOCH FROM (NOW() - erased_at))
                        FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        WHERE instance_id = @id;
                        """, ("id", erasedInstId)));
                    ageSeconds.Should().BeLessThan(60, "repeat erase must advance erased_at to NOW()");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }

            // Restart BOTH cells against the same DB: trigger still refuses writes after restart.
            var (spA2, hostedA2, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB2, hostedB2, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var cmd = BuildCloneBookmarkCmd(conn, null, bmTemplate, "bm-after-restart", erasedInstId);
                    var ex = await FluentActions.Awaiting(() => cmd.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
                    ex.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState);
                }

                // Backdate erased_at past 24h AND verify a failing cleanup transaction rolls back leaving owner row intact.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        UPDATE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        SET erased_at = NOW() - INTERVAL '25 hours'
                        WHERE instance_id = @id;
                        """, ("id", erasedInstId));

                    // Inject a temporary BEFORE DELETE trigger on tamma_brain_run_owners that fails the cleanup tx.
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        CREATE OR REPLACE FUNCTION "Elsa".tamma_test_fail_owner_delete() RETURNS trigger AS $$
                        BEGIN
                            RAISE EXCEPTION 'simulated_second_pass_failure';
                        END;
                        $$ LANGUAGE plpgsql;
                        CREATE TRIGGER trg_tamma_test_fail_owner_delete
                        BEFORE DELETE ON "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        FOR EACH ROW EXECUTE FUNCTION "Elsa".tamma_test_fail_owner_delete();
                        """);
                }

                var storeA2 = spA2.GetRequiredService<ISeatErasureStore>();
                var storeB2 = spB2.GetRequiredService<ISeatErasureStore>();
                try
                {
                    await FluentActions.Awaiting(() => storeA2.RunSecondPassBatchAsync(
                            CellPool.Desktop.ToWire(), DateTimeOffset.UtcNow - BrainCellSeatEraser.ErasedOwnerRetention, 100, default))
                        .Should().ThrowAsync<PostgresException>();

                    // Owner row must still be present after rolled-back second pass.
                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id""", ("id", erasedInstId)))
                        .Should().Be(1);
                }
                finally
                {
                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        DROP TRIGGER IF EXISTS trg_tamma_test_fail_owner_delete ON "Elsa"."{PostgresSeatErasureStore.OwnersTableName}";
                        DROP FUNCTION IF EXISTS "Elsa".tamma_test_fail_owner_delete();
                        """);
                }

                // Seed 20 more aged erased owners and run TWO concurrent second-pass workers across both cells.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        INSERT INTO "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                            (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at, erased_at)
                        SELECT 'aged-owner-' || g, 'aged-owner-' || g, 'desktop', NULL, NULL, 'hash-aged', NOW() - INTERVAL '30 hours', NOW() - INTERVAL '25 hours'
                        FROM generate_series(1, 20) g;
                        """);
                }

                var maintA2 = new BrainCellSeatErasureMaintenanceService(
                    spA2.GetRequiredService<IServiceScopeFactory>(),
                    spA2.GetRequiredService<BrainCellOptions>(),
                    storeA2,
                    TimeProvider.System,
                    NullLogger<BrainCellSeatErasureMaintenanceService>.Instance);
                var maintB2 = new BrainCellSeatErasureMaintenanceService(
                    spB2.GetRequiredService<IServiceScopeFactory>(),
                    spB2.GetRequiredService<BrainCellOptions>(),
                    storeB2,
                    TimeProvider.System,
                    NullLogger<BrainCellSeatErasureMaintenanceService>.Instance);

                var results = await Task.WhenAll(maintA2.RunSecondPassOnceAsync(default), maintB2.RunSecondPassOnceAsync(default));
                (results[0] + results[1]).Should().Be(21, "two concurrent workers using FOR UPDATE SKIP LOCKED process all 21 aged rows without overlap");

                // Also verify the second pass after restart through the hosted service's real ExecuteAsync loop.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        INSERT INTO "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                            (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at, erased_at)
                        VALUES ('aged-hosted-loop-1', 'aged-hosted-loop-1', 'desktop', NULL, NULL, 'hash-hosted', NOW() - INTERVAL '30 hours', NOW() - INTERVAL '25 hours');
                        """);
                }
                using (var hostedMaint = new BrainCellSeatErasureMaintenanceService(
                    spA2.GetRequiredService<IServiceScopeFactory>(),
                    spA2.GetRequiredService<BrainCellOptions>(),
                    storeA2,
                    TimeProvider.System,
                    NullLogger<BrainCellSeatErasureMaintenanceService>.Instance))
                {
                    await hostedMaint.StartAsync(CancellationToken.None);
                    try
                    {
                        var loopDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
                        while (DateTimeOffset.UtcNow < loopDeadline)
                        {
                            await using var obs = new NpgsqlConnection(connStr);
                            await obs.OpenAsync();
                            var left = Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs,
                                $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = 'aged-hosted-loop-1';"""));
                            if (left == 0) break;
                            await Task.Delay(50);
                        }
                    }
                    finally
                    {
                        await hostedMaint.StopAsync(CancellationToken.None);
                    }
                }

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE erased_at IS NOT NULL"""))
                        .Should().Be(0, "hosted maintenance loop must clean up aged erased owners after restart");

                    // Expire the 65-minute erasure mark so a new start for the seat succeeds.
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        UPDATE "Elsa"."{PostgresSeatErasureStore.ErasuresTableName}"
                        SET expires_at = NOW() - INTERVAL '1 minute';
                        """);
                }

                await maintA2.RunSecondPassOnceAsync(default);

                using (var scope = spA2.CreateScope())
                {
                    var newStart = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-after-65m", caller, "AfterMarkExpiry", "dev-24h-2"), default);
                    newStart.Ok.Should().BeTrue($"{newStart.StatusCode} {newStart.Error}");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB2, hostedB2);
                await BrainCellPostgresTests.StopPgHostAsync(spA2, hostedA2);
            }
        });
    }

    // ── (1d) Raw SQL, bulk upsert (SaveManyAsync), and COPY FROM STDIN on ALL 7 tables refused with P0410 ──

    [Test]
    public async Task Raw_sql_bulk_upsert_and_copy_into_all_seven_tables_refused_with_P0410()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_all_7_tables", async connStr =>
        {
            var (sp, hosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                const string tenantId = "tenant-7t-1";
                const string seatId = "seat-7t-1";
                var caller = SeatCaller(tenantId, seatId);

                InternalCellDirectiveResponse started;
                using (var scope = sp.CreateScope())
                {
                    started = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-7t-1", caller, "SevenTablesPayload", "dev-7t-1"), default)).Value!;
                }
                var instId = started.ElsaInstanceId;
                await fence.AcquireAsync(instId, createIfMissing: true, default);
                await InsertQueueAndInboxRowsAsync(connStr, instId, "QueueInbox7t");

                // Snapshot EF entities + 1 real TSV line from each of the 7 tables via COPY TO STDOUT before erasing.
                WorkflowInstance savedInst;
                StoredBookmark savedBm;
                ActivityExecutionRecord savedAct;
                WorkflowExecutionLogRecord savedLog;
                using (var scope = sp.CreateScope())
                {
                    savedInst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = instId }))!;
                    savedBm = (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                        .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instId })).First();
                    savedAct = (await scope.ServiceProvider.GetRequiredService<IActivityExecutionStore>()
                        .FindManyAsync(new ActivityExecutionRecordFilter { WorkflowInstanceId = instId })).First();
                    savedLog = (await scope.ServiceProvider.GetRequiredService<IWorkflowExecutionLogStore>()
                        .FindManyAsync(new WorkflowExecutionLogRecordFilter { WorkflowInstanceId = instId }, PageArgs.All)).Items.First();
                }

                var tableCols = new (string Table, string WhereCol)[]
                {
                    ("WorkflowInstances", "Id"),
                    ("Bookmarks", "WorkflowInstanceId"),
                    ("BookmarkQueueItems", "WorkflowInstanceId"),
                    ("WorkflowInboxMessages", "WorkflowInstanceId"),
                    ("ActivityExecutionRecords", "WorkflowInstanceId"),
                    ("WorkflowExecutionLogRecords", "WorkflowInstanceId"),
                    (PostgresRunClaimFence.TableName, "instance_id"),
                };
                var exportedTsv = new Dictionary<string, string>(StringComparer.Ordinal);
                var exportedJson = new Dictionary<string, string>(StringComparer.Ordinal);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    foreach (var (table, whereCol) in tableCols)
                    {
                        using (var reader = await conn.BeginTextExportAsync(
                            $"""COPY (SELECT * FROM "Elsa"."{table}" WHERE "{whereCol}" = '{instId}' LIMIT 1) TO STDOUT"""))
                        {
                            var line = await reader.ReadToEndAsync();
                            line.Should().NotBeNullOrWhiteSpace($"table {table} must have a row before erase");
                            exportedTsv[table] = line;
                        }

                        var rowJson = (string)(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT to_jsonb(t)::text FROM "Elsa"."{table}" t WHERE t."{whereCol}" = @id LIMIT 1;""", ("id", instId)))!;
                        exportedJson[table] = rowJson;
                    }
                }

                // Also verify BookmarkQueueItems bookmark-only guard BEFORE the Bookmark row is deleted:
                // mark owner erased in a transaction, try inserting a BookmarkQueueItems row with NULL WorkflowInstanceId
                // and matching BookmarkId -> refused with P0410, then roll back so full erase runs cleanly.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var tx = await conn.BeginTransactionAsync();
                    await using (var markCmd = new NpgsqlCommand(
                        $"""UPDATE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" SET erased_at = NOW() WHERE instance_id = @id;""", conn, tx))
                    {
                        markCmd.Parameters.AddWithValue("id", instId);
                        await markCmd.ExecuteNonQueryAsync();
                    }

                    await using var qCmd = new NpgsqlCommand("""
                        INSERT INTO "Elsa"."BookmarkQueueItems"
                            ("Id", "WorkflowInstanceId", "CorrelationId", "BookmarkId", "StimulusHash", "ActivityInstanceId", "ActivityTypeName", "CreatedAt")
                        VALUES ('q-bm-only-refused', NULL, NULL, @bmId, 'sh', 'ai', 'Test', NOW());
                        """, conn, tx);
                    qCmd.Parameters.AddWithValue("bmId", savedBm.Id);
                    var bmOnlyEx = await FluentActions.Awaiting(() => qCmd.ExecuteNonQueryAsync())
                        .Should().ThrowAsync<PostgresException>();
                    bmOnlyEx.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState,
                        "bookmark-only BookmarkQueueItems insert must be refused with P0410");
                    await tx.RollbackAsync();
                }

                // Erase the seat.
                using (var scope = sp.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                }

                // A bookmark-only queue item whose bookmark is already gone (or not yet saved) is let
                // through unchanged: no Brain path enqueues bookmark-only items, and Elsa's own
                // bookmark-queue purge removes unmatched items after about a minute. Stimulus-only
                // queue items are likewise let through unchanged.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, """
                        INSERT INTO "Elsa"."BookmarkQueueItems"
                            ("Id", "WorkflowInstanceId", "CorrelationId", "BookmarkId", "StimulusHash", "ActivityInstanceId", "ActivityTypeName", "CreatedAt")
                        VALUES ('q-bm-early', NULL, NULL, 'ordinary-bm-not-yet-saved', 'sh', 'ai', 'Test', NOW());
                        """);
                    (await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT "WorkflowInstanceId" FROM "Elsa"."BookmarkQueueItems" WHERE "Id" = 'q-bm-early';"""))
                        .Should().Be(DBNull.Value,
                            "bookmark-only queue item without a matching bookmark is let through (no Brain path creates one and Elsa purges unmatched items after about a minute)");
                    await BrainCellPostgresTests.ExecAsync(conn, """DELETE FROM "Elsa"."BookmarkQueueItems" WHERE "Id" = 'q-bm-early';""");

                    await BrainCellPostgresTests.ExecAsync(conn, """
                        INSERT INTO "Elsa"."BookmarkQueueItems"
                            ("Id", "WorkflowInstanceId", "CorrelationId", "BookmarkId", "StimulusHash", "ActivityInstanceId", "ActivityTypeName", "CreatedAt")
                        VALUES ('q-bm-already-used', NULL, NULL, @bmId, 'sh', 'ai', 'Test', NOW());
                        """, ("bmId", savedBm.Id));
                    (await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT "WorkflowInstanceId" FROM "Elsa"."BookmarkQueueItems" WHERE "Id" = 'q-bm-already-used';"""))
                        .Should().Be(DBNull.Value,
                            "bookmark-only queue item whose bookmark is already gone is let through (no Brain path creates one and Elsa purges unmatched items after about a minute)");
                    await BrainCellPostgresTests.ExecAsync(conn, """DELETE FROM "Elsa"."BookmarkQueueItems" WHERE "Id" = 'q-bm-already-used';""");

                    await BrainCellPostgresTests.ExecAsync(conn, """
                        INSERT INTO "Elsa"."BookmarkQueueItems"
                            ("Id", "WorkflowInstanceId", "CorrelationId", "BookmarkId", "StimulusHash", "ActivityInstanceId", "ActivityTypeName", "CreatedAt")
                        VALUES ('q-stimulus-only', NULL, NULL, NULL, 'sh-task', NULL, 'Elsa.RunTask', NOW());
                        DELETE FROM "Elsa"."BookmarkQueueItems" WHERE "Id" = 'q-stimulus-only';
                        """);
                }

                // 1) COPY FROM STDIN into EVERY ONE of the 7 tables is refused with P0410.
                foreach (var (table, _) in tableCols)
                {
                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    Func<Task> copyAct = async () =>
                    {
                        await using var writer = await conn.BeginTextImportAsync($"""COPY "Elsa"."{table}" FROM STDIN""");
                        await writer.WriteAsync(exportedTsv[table]);
                    };
                    var ex = await copyAct.Should().ThrowAsync<PostgresException>($"COPY into {table} must be refused");
                    ex.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState, $"COPY into {table}");
                }

                // 2) Raw SQL INSERT into EVERY ONE of the 7 tables (cloning each real row) is refused with P0410.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    foreach (var (table, _) in tableCols)
                    {
                        var sql = $"""
                            INSERT INTO "Elsa"."{table}"
                            SELECT (jsonb_populate_record(NULL::"Elsa"."{table}", @row::jsonb)).*;
                            """;
                        var ex = await FluentActions.Awaiting(() => BrainCellPostgresTests.ExecAsync(conn, sql, ("row", exportedJson[table])))
                            .Should().ThrowAsync<PostgresException>($"raw SQL INSERT into {table} must be refused");
                        ex.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState, $"raw SQL into {table}");
                    }
                }

                // 3) Bulk upserts (SaveManyAsync) through Elsa stores are refused with P0410.
                using (var scope = sp.CreateScope())
                {
                    var instEx = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveManyAsync(new[] { savedInst }, default).AsTask())
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(instEx.Which).Should().BeTrue("SaveManyAsync on WorkflowInstances");

                    var bmEx = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IBookmarkStore>().SaveManyAsync(new[] { savedBm }, default).AsTask())
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(bmEx.Which).Should().BeTrue("SaveManyAsync on Bookmarks");

                    var actEx = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IActivityExecutionStore>().SaveManyAsync(new[] { savedAct }, default))
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(actEx.Which).Should().BeTrue("SaveManyAsync on ActivityExecutionRecords");

                    var logEx = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IWorkflowExecutionLogStore>().AddManyAsync(new[] { savedLog }, default))
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(logEx.Which).Should().BeTrue("AddManyAsync on WorkflowExecutionLogRecords");
                }

                await AssertNoInstanceRowsByIdAsync(connStr, instId);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── (1e) Real OS SIGKILL after bookmarks & logs before WorkflowInstances, for root and child ──

    [Test]
    public async Task InterruptedRootAndChildCreation_CanBeErased()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_real_sigkill", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var markerRoot = Path.Combine(Path.GetTempPath(), $"tamma-se-kill-root-{Guid.NewGuid():N}.txt");
            var markerChild = Path.Combine(Path.GetTempPath(), $"tamma-se-kill-child-{Guid.NewGuid():N}.txt");
            try
            {
                const string tenantId = "tenant-sigkill-1";
                const string seatId = "seat-sigkill-1";
                var caller = SeatCaller(tenantId, seatId);

                // 1. Root run killed via SIGKILL after Bookmarks/logs committed and before WorkflowInstances saved.
                string killedRootId;
                using (var worker = BrainCellPostgresTests.StartWorkerProcess(
                    connStr, "seat-erase-kill-root", $"{tenantId}|{seatId}|run-kill-root|{markerRoot}"))
                {
                    try
                    {
                        await BrainCellPostgresTests.WaitForFileAsync(markerRoot, worker, TimeSpan.FromSeconds(45));
                        killedRootId = (await File.ReadAllTextAsync(markerRoot)).Trim();
                    }
                    finally
                    {
                        if (!worker.HasExited) worker.Kill(entireProcessTree: true);
                        await worker.WaitForExitAsync();
                    }
                }
                killedRootId.Should().NotBeNullOrWhiteSpace();

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", killedRootId)))
                        .Should().Be(0, "SIGKILL happened before WorkflowInstances row committed");
                    var partialRows =
                        Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id""", ("id", killedRootId)))
                        + Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowExecutionLogRecords" WHERE "WorkflowInstanceId" = @id""", ("id", killedRootId)))
                        + Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."ActivityExecutionRecords" WHERE "WorkflowInstanceId" = @id""", ("id", killedRootId)));
                    partialRows.Should().BeGreaterThan(0, "child process committed bookmarks/logs before SIGKILL");
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id""", ("id", killedRootId)))
                        .Should().Be(1, "owner row was committed before Elsa writes began");
                }

                // 2. Fan-out child killed via SIGKILL after Bookmarks/logs committed and before child WorkflowInstances saved.
                InternalCellDirectiveResponse parentStart;
                using (var scope = sp.CreateScope())
                {
                    parentStart = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-kill-child", caller, "ParentFanOutKill", "dev-kill-child", ["fanout:2"]), default)).Value!;
                }

                string killedChildId;
                using (var worker = BrainCellPostgresTests.StartWorkerProcess(
                    connStr, "seat-erase-kill-child",
                    $"{tenantId}|{seatId}|run-kill-child|{parentStart.ElsaInstanceId}|{parentStart.BookmarkToken}|{markerChild}"))
                {
                    try
                    {
                        await BrainCellPostgresTests.WaitForFileAsync(markerChild, worker, TimeSpan.FromSeconds(45));
                        killedChildId = (await File.ReadAllTextAsync(markerChild)).Trim();
                    }
                    finally
                    {
                        if (!worker.HasExited) worker.Kill(entireProcessTree: true);
                        await worker.WaitForExitAsync();
                    }
                }
                killedChildId.Should().NotBeNullOrWhiteSpace();

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", killedChildId)))
                        .Should().Be(0, "child SIGKILL happened before WorkflowInstances row committed");
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id""", ("id", killedChildId)))
                        .Should().Be(1, "child owner row was committed before child writes began");
                }

                // Erase the seat -> removes killed root, parent, and killed child across ALL 7 tables.
                using (var scope = sp.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    res.Value!.Erased.Should().BeTrue();
                }

                await AssertNoInstanceRowsByIdAsync(connStr, killedRootId, parentStart.ElsaInstanceId, killedChildId);
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, "KillRootHalfWrittenPayload", "ParentFanOutKill");
            }
            finally
            {
                try { if (File.Exists(markerRoot)) File.Delete(markerRoot); } catch { }
                try { if (File.Exists(markerChild)) File.Delete(markerChild); } catch { }
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── (1f) Other seat, other pool, non-Brain untouched; bookmark-only queue item deleted; child cleanup validated ──

    [Test]
    public async Task Other_seat_other_pool_non_brain_untouched_bookmark_only_queue_item_deleted_and_child_cleanup_validated()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_scope_isolation", async connStr =>
        {
            var (spDesktop, hostedDesktop, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spSaas, hostedSaas, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Saas);
            try
            {
                const string tenantId = "tenant-iso-1";
                const string victimSeat = "seat-iso-victim";
                const string otherSeat = "seat-iso-keep";

                var victimCaller = SeatCaller(tenantId, victimSeat, CellPool.Desktop);
                var otherSeatCaller = SeatCaller(tenantId, otherSeat, CellPool.Desktop);
                var saasSameSeatCaller = SeatCaller(tenantId, victimSeat, CellPool.Saas);

                InternalCellDirectiveResponse victimRun, keepSeatRun, saasRun;
                using (var scope = spDesktop.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    victimRun = (await bridge.StartAsync(StartReq("run-iso-v", victimCaller, "VictimIso", "dev-v"), default)).Value!;
                    keepSeatRun = (await bridge.StartAsync(StartReq("run-iso-k", otherSeatCaller, "KeepSeatIso", "dev-k"), default)).Value!;
                }
                using (var scope = spSaas.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    saasRun = (await bridge.StartAsync(StartReq("run-iso-s", saasSameSeatCaller, "SaasPoolIso", "dev-s"), default)).Value!;
                }

                // Non-Brain workflow ("create-issues").
                const string nonBrainId = "non-brain-create-issues-1";
                using (var scope = spDesktop.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = nonBrainId,
                        DefinitionId = "create-issues",
                        DefinitionVersionId = "create-issues:v1",
                        Version = 1,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = nonBrainId, DefinitionId = "create-issues" },
                    }, default);
                }

                // Insert a bookmark-only BookmarkQueueItems row (WorkflowInstanceId IS NULL, BookmarkId = victim's real bookmark).
                // The trigger resolves and stores WorkflowInstanceId on the row so even after the bookmark is consumed,
                // erase still finds and deletes the queue item by primary key.
                const string bmOnlyQueueId = "q-bm-only-victim-1";
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    var victimBmId = (string)(await BrainCellPostgresTests.ScalarAsync(conn,
                        """SELECT "Id" FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id LIMIT 1;""",
                        ("id", victimRun.ElsaInstanceId)))!;
                    await BrainCellPostgresTests.ExecAsync(conn, """
                        INSERT INTO "Elsa"."BookmarkQueueItems"
                            ("Id", "WorkflowInstanceId", "CorrelationId", "BookmarkId", "StimulusHash", "ActivityInstanceId", "ActivityTypeName", "CreatedAt", "SerializedOptions")
                        VALUES (@qid, NULL, NULL, @bmId, 'sh', 'ai', 'Test', NOW(), 'VictimBmOnlyQueue');
                        """, ("qid", bmOnlyQueueId), ("bmId", victimBmId));

                    var resolvedInstId = (string?)await BrainCellPostgresTests.ScalarAsync(conn,
                        """SELECT "WorkflowInstanceId" FROM "Elsa"."BookmarkQueueItems" WHERE "Id" = @qid;""",
                        ("qid", bmOnlyQueueId));
                    resolvedInstId.Should().Be(victimRun.ElsaInstanceId,
                        "trigger must store the resolved WorkflowInstanceId on bookmark-only queue items");

                    // Consume the bookmark BEFORE erase runs so deletion relies on the stored WorkflowInstanceId.
                    await BrainCellPostgresTests.ExecAsync(conn,
                        """DELETE FROM "Elsa"."Bookmarks" WHERE "Id" = @bmId;""",
                        ("bmId", victimBmId));
                }

                // Validate transactional half-started child cleanup and ancestor validation on real PostgreSQL.
                var seatStore = spDesktop.GetRequiredService<ISeatErasureStore>();
                var desktopFence = spDesktop.GetRequiredService<PostgresRunClaimFence>();

                // ReserveOwnerAsync for a child refuses when root/parent is missing or erased.
                await FluentActions.Awaiting(() => seatStore.ReserveOwnerAsync(
                        "child-no-root-pg", "missing-root-pg", CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default, parentId: "missing-root-pg"))
                    .Should().ThrowAsync<SeatOwnerConflictException>();

                const string halfChildId = "tbr-half-child-pg-1";
                await seatStore.ReserveOwnerAsync(halfChildId, keepSeatRun.ElsaInstanceId, CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default, parentId: keepSeatRun.ElsaInstanceId);
                using (var scope = spDesktop.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = halfChildId,
                        DefinitionId = "desktop-coding-cycle",
                        DefinitionVersionId = "v1",
                        ParentWorkflowInstanceId = keepSeatRun.ElsaInstanceId,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = halfChildId, DefinitionId = "desktop-coding-cycle" },
                    }, default);
                }

                // Stale claim lease must NOT delete the child.
                var staleParentClaim = (await desktopFence.AcquireAsync(keepSeatRun.ElsaInstanceId, createIfMissing: true, default))!;
                await desktopFence.AcquireAsync(keepSeatRun.ElsaInstanceId, createIfMissing: false, default);
                using (WorkflowRunClaimContext.Push(new RunClaimLease(keepSeatRun.ElsaInstanceId, staleParentClaim.Generation, CancellationToken.None, desktopFence)))
                {
                    await FluentActions.Awaiting(() => seatStore.CleanupHalfStartedChildAsync(
                            halfChildId, keepSeatRun.ElsaInstanceId, keepSeatRun.ElsaInstanceId, "desktop-coding-cycle",
                            CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default))
                        .Should().ThrowAsync<RunClaimLostException>();
                }
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", halfChildId)))
                        .Should().Be(1, "stale lease must leave child untouched");
                }

                // Child that already saved a directive is NOT half-started and must NOT be deleted.
                const string liveChildId = "tbr-live-child-pg-1";
                await seatStore.ReserveOwnerAsync(liveChildId, keepSeatRun.ElsaInstanceId, CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default, parentId: keepSeatRun.ElsaInstanceId);
                using (var scope = spDesktop.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = liveChildId,
                        DefinitionId = "desktop-coding-cycle",
                        DefinitionVersionId = "v1",
                        ParentWorkflowInstanceId = keepSeatRun.ElsaInstanceId,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState
                        {
                            Id = liveChildId,
                            DefinitionId = "desktop-coding-cycle",
                            Properties = new Dictionary<string, object>
                            {
                                [DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                                {
                                    Kind = DesktopDirectiveKinds.Execute,
                                    BookmarkId = "bm-live-child",
                                    StageId = "plan",
                                    StepJson = "{}",
                                }),
                            },
                        },
                    }, default);
                }
                await FluentActions.Awaiting(() => seatStore.CleanupHalfStartedChildAsync(
                        liveChildId, keepSeatRun.ElsaInstanceId, keepSeatRun.ElsaInstanceId, "desktop-coding-cycle",
                        CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default))
                    .Should().ThrowAsync<SeatOwnerConflictException>();

                // Wrong seat, wrong parent, wrong definition all refuse and keep the child row.
                await FluentActions.Awaiting(() => seatStore.CleanupHalfStartedChildAsync(
                        halfChildId, keepSeatRun.ElsaInstanceId, keepSeatRun.ElsaInstanceId, "desktop-coding-cycle",
                        CellPool.Desktop.ToWire(), tenantId, victimSeat, TimeSpan.FromSeconds(5), default))
                    .Should().ThrowAsync<SeatOwnerConflictException>();
                await FluentActions.Awaiting(() => seatStore.CleanupHalfStartedChildAsync(
                        halfChildId, "wrong-parent", keepSeatRun.ElsaInstanceId, "desktop-coding-cycle",
                        CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default))
                    .Should().ThrowAsync<SeatOwnerConflictException>();
                await FluentActions.Awaiting(() => seatStore.CleanupHalfStartedChildAsync(
                        halfChildId, keepSeatRun.ElsaInstanceId, keepSeatRun.ElsaInstanceId, "wrong-def",
                        CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default))
                    .Should().ThrowAsync<SeatOwnerConflictException>();

                // Exact match deletes the half-started child.
                await seatStore.CleanupHalfStartedChildAsync(
                    halfChildId, keepSeatRun.ElsaInstanceId, keepSeatRun.ElsaInstanceId, "desktop-coding-cycle",
                    CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default);
                await AssertNoInstanceRowsByIdAsync(connStr, halfChildId);

                // Retention racing with an erase leaves the erased owner row intact and late writes refused.
                var raceCaller = SeatCaller("tenant-ret-race", "seat-ret-race", CellPool.Desktop);
                InternalCellDirectiveResponse retRaceRun;
                using (var scope = spDesktop.CreateScope())
                {
                    retRaceRun = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-ret-race", raceCaller, "RetRace", "dev-rr"), default)).Value!;
                }
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, """
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "CreatedAt" = NOW() - INTERVAL '200 hours', "UpdatedAt" = NOW() - INTERVAL '200 hours'
                        WHERE "Id" = @id;
                        """, ("id", retRaceRun.ElsaInstanceId));
                }
                await seatStore.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), "tenant-ret-race", "seat-ret-race", TimeSpan.FromSeconds(5), default);
                var retention = new DesktopCellRetentionService(
                    spDesktop.GetRequiredService<IServiceScopeFactory>(),
                    spDesktop.GetRequiredService<BrainCellOptions>(),
                    TimeProvider.System,
                    new DesktopCellRetentionMetrics(),
                    NullLogger<DesktopCellRetentionService>.Instance);
                (await retention.SweepOnceAsync(default)).Should().Be(0, "retention must leave erased runs to the eraser");
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id AND erased_at IS NOT NULL""",
                            ("id", retRaceRun.ElsaInstanceId)))
                        .Should().Be(1, "erased owner row must survive retention sweep");
                }
                var bmTplRace = await SeedBookmarkTemplateJsonAsync(spDesktop, connStr, "tpl-bm-ret-race");
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await using var cmd = BuildCloneBookmarkCmd(conn, null, bmTplRace, "bm-late-ret-race", retRaceRun.ElsaInstanceId);
                    var lateEx = await FluentActions.Awaiting(() => cmd.ExecuteNonQueryAsync()).Should().ThrowAsync<PostgresException>();
                    lateEx.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState);
                }

                // Erase Desktop victim seat.
                using (var scope = spDesktop.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(victimCaller, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    res.Value!.Deleted.Should().Be(1);
                }

                await AssertNoInstanceRowsByIdAsync(connStr, victimRun.ElsaInstanceId);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."BookmarkQueueItems" WHERE "Id" = @id""", ("id", bmOnlyQueueId)))
                        .Should().Be(0, "bookmark-only BookmarkQueueItems row must be deleted by erase");
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", keepSeatRun.ElsaInstanceId)))
                        .Should().Be(1, "other seat in same pool stays untouched");
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", saasRun.ElsaInstanceId)))
                        .Should().Be(1, "same seat in other pool stays untouched");
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", nonBrainId)))
                        .Should().Be(1, "non-Brain workflow stays untouched");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spSaas, hostedSaas);
                await BrainCellPostgresTests.StopPgHostAsync(spDesktop, hostedDesktop);
            }
        });
    }

    // ── (1g) Missing or disabled trigger -> unhealthy (503) and erase refuses (503 seat_busy) ──

    [Test]
    public async Task Missing_or_disabled_trigger_marks_unhealthy_and_blocks_erase()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_trigger_health", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var store = sp.GetRequiredService<ISeatErasureStore>();
                var caller = SeatCaller("tenant-trg", "seat-trg");

                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();
                store.TriggersHealthy.Should().BeTrue();

                // Request-path call on an uninitialized store refuses with SeatBusyException without running DDL.
                var uninitStore = new PostgresSeatErasureStore(connStr);
                await FluentActions.Awaiting(() => uninitStore.IsSeatErasedAsync(CellPool.Desktop.ToWire(), "tenant-trg", "seat-trg", default))
                    .Should().ThrowAsync<SeatBusyException>();

                // Disable one trigger -> StartAsync refuses with 503 seat_busy (checked inside ReserveOwnerAsync tx),
                // BrainCellEndpoints.HealthAsync reports 503 live, and EraseAsync returns 503 seat_busy.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."Bookmarks" DISABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};
                        """);
                }

                // Live Brain cell health probe detects disabled trigger even before any erase runs.
                var readiness = sp.GetRequiredService<WorkflowSeedReadiness>();
                readiness.MarkReady();
                var healthWhileDisabled = (JsonHttpResult<Dictionary<string, object?>>)await BrainCellEndpoints.HealthAsync(
                    sp.GetRequiredService<BrainCellOptions>(),
                    sp.GetRequiredService<BrainFlowStoreState>(),
                    readiness,
                    store,
                    default);
                healthWhileDisabled.StatusCode.Should().Be(503);
                store.TriggersHealthy.Should().BeFalse();

                using (var scope = sp.CreateScope())
                {
                    var blockedStart = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-trg-disabled", caller, "DisabledTriggerStart", "dev-trg"), default);
                    blockedStart.StatusCode.Should().Be(503);
                    blockedStart.Error.Should().Be(BrainCellSeatEraser.BusyError);

                    var blocked = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    blocked.StatusCode.Should().Be(503);
                    blocked.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }

                // Startup EnsureSchemaAsync reports and re-enables the disabled trigger.
                var storeLog = new CapturingLogger<PostgresSeatErasureStore>();
                var rebootedStore = new PostgresSeatErasureStore(connStr, logger: storeLog);
                await rebootedStore.EnsureSchemaAsync();
                rebootedStore.TriggersHealthy.Should().BeTrue();
                storeLog.Entries.Should().Contain(e => e.Level == LogLevel.Warning && e.Message.Contains("Bookmarks"));

                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();
                using (var scope = sp.CreateScope())
                {
                    var ok = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    ok.Ok.Should().BeTrue($"{ok.StatusCode} {ok.Error}");
                }

                // Stale guard function body (missing version marker) is detected and reinstalled at startup.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        CREATE OR REPLACE FUNCTION "Elsa".{PostgresSeatErasureStore.GuardFunctionName}()
                        RETURNS trigger AS $$ BEGIN RETURN NEW; END; $$ LANGUAGE plpgsql;
                        """);
                }
                (await store.VerifyTriggersEnabledAsync()).Should().BeFalse("missing function version marker must fail health check");
                await store.EnsureSchemaAsync();
                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue("startup EnsureSchemaAsync must reinstall versioned function");

                // Trigger bound to a different function -> StartAsync and EraseAsync refuse immediately BEFORE next health check.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        CREATE OR REPLACE FUNCTION "Elsa".tamma_test_other_guard()
                        RETURNS trigger AS $$ BEGIN RETURN NEW; END; $$ LANGUAGE plpgsql;
                        DROP TRIGGER {PostgresSeatErasureStore.GuardTriggerName} ON "Elsa"."Bookmarks";
                        CREATE TRIGGER {PostgresSeatErasureStore.GuardTriggerName}
                        BEFORE INSERT OR UPDATE ON "Elsa"."Bookmarks"
                        FOR EACH ROW EXECUTE FUNCTION "Elsa".tamma_test_other_guard();
                        """);
                }
                try
                {
                    // Do NOT call VerifyTriggersEnabledAsync first: StartAsync and EraseAsync must refuse immediately.
                    using (var scope = sp.CreateScope())
                    {
                        var startWrongFn = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                            .StartAsync(StartReq("run-wrong-fn", caller, "WrongFnStart", "dev-trg"), default);
                        startWrongFn.StatusCode.Should().Be(503);
                        startWrongFn.Error.Should().Be(BrainCellSeatEraser.BusyError);

                        var eraseWrongFn = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                        eraseWrongFn.StatusCode.Should().Be(503);
                        eraseWrongFn.Error.Should().Be(BrainCellSeatEraser.BusyError);
                    }
                    (await store.VerifyTriggersEnabledAsync()).Should().BeFalse("trigger bound to another function must fail readiness");

                    // Startup EnsureSchemaAsync replaces the misbound trigger and restores health.
                    await store.EnsureSchemaAsync();
                    (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();
                }
                finally
                {
                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, """DROP FUNCTION IF EXISTS "Elsa".tamma_test_other_guard() CASCADE;""");
                }

                // INSERT-only trigger (missing UPDATE) -> StartAsync and EraseAsync refuse immediately BEFORE next health check.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        DROP TRIGGER {PostgresSeatErasureStore.GuardTriggerName} ON "Elsa"."Bookmarks";
                        CREATE TRIGGER {PostgresSeatErasureStore.GuardTriggerName}
                        BEFORE INSERT ON "Elsa"."Bookmarks"
                        FOR EACH ROW EXECUTE FUNCTION "Elsa".{PostgresSeatErasureStore.GuardFunctionName}();
                        """);
                }
                using (var scope = sp.CreateScope())
                {
                    var startInsertOnly = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-insert-only", caller, "InsertOnlyStart", "dev-trg"), default);
                    startInsertOnly.StatusCode.Should().Be(503);
                    startInsertOnly.Error.Should().Be(BrainCellSeatEraser.BusyError);

                    var eraseInsertOnly = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    eraseInsertOnly.StatusCode.Should().Be(503);
                    eraseInsertOnly.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }
                (await store.VerifyTriggersEnabledAsync()).Should().BeFalse("insert-only trigger must fail readiness");
                await store.EnsureSchemaAsync();
                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();

                // Trigger with a WHEN condition -> VerifyTriggersEnabledAsync and StartAsync both refuse.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        DROP TRIGGER {PostgresSeatErasureStore.GuardTriggerName} ON "Elsa"."WorkflowInstances";
                        CREATE TRIGGER {PostgresSeatErasureStore.GuardTriggerName}
                        BEFORE INSERT OR UPDATE ON "Elsa"."WorkflowInstances"
                        FOR EACH ROW WHEN (NEW."Id" IS NOT NULL)
                        EXECUTE FUNCTION "Elsa".{PostgresSeatErasureStore.GuardFunctionName}();
                        """);
                }
                using (var scope = sp.CreateScope())
                {
                    var startWhen = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-when-cond", caller, "WhenCondStart", "dev-trg"), default);
                    startWhen.StatusCode.Should().Be(503);
                    startWhen.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }
                (await store.VerifyTriggersEnabledAsync()).Should().BeFalse("trigger with WHEN condition must fail readiness");
                await store.EnsureSchemaAsync();
                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();

                // Trigger restricted to UPDATE OF single column -> VerifyTriggersEnabledAsync and StartAsync both refuse.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        DROP TRIGGER {PostgresSeatErasureStore.GuardTriggerName} ON "Elsa"."WorkflowInstances";
                        CREATE TRIGGER {PostgresSeatErasureStore.GuardTriggerName}
                        BEFORE INSERT OR UPDATE OF "Data" ON "Elsa"."WorkflowInstances"
                        FOR EACH ROW EXECUTE FUNCTION "Elsa".{PostgresSeatErasureStore.GuardFunctionName}();
                        """);
                }
                using (var scope = sp.CreateScope())
                {
                    var startUpdateOf = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-update-of", caller, "UpdateOfStart", "dev-trg"), default);
                    startUpdateOf.StatusCode.Should().Be(503);
                    startUpdateOf.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }
                (await store.VerifyTriggersEnabledAsync()).Should().BeFalse("UPDATE OF single-column trigger must fail readiness");
                await store.EnsureSchemaAsync();
                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();

                // Longer version string that only begins with our version marker (e.g. =40) must fail readiness.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        CREATE OR REPLACE FUNCTION "Elsa".{PostgresSeatErasureStore.GuardFunctionName}()
                        RETURNS trigger AS $$
                        -- {PostgresSeatErasureStore.GuardFunctionVersionMarker}0
                        BEGIN RETURN NEW; END;
                        $$ LANGUAGE plpgsql;
                        """);
                }
                using (var scope = sp.CreateScope())
                {
                    var startLongVer = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-long-ver", caller, "LongVerStart", "dev-trg"), default);
                    startLongVer.StatusCode.Should().Be(503);
                    startLongVer.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }
                (await store.VerifyTriggersEnabledAsync()).Should().BeFalse("longer version prefix must fail readiness");
                await store.EnsureSchemaAsync();
                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();

                // Drop one trigger -> unhealthy & erase returns 503 seat_busy.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        DROP TRIGGER {PostgresSeatErasureStore.GuardTriggerName} ON "Elsa"."{PostgresRunClaimFence.TableName}";
                        """);
                }
                (await store.VerifyTriggersEnabledAsync()).Should().BeFalse();
                store.TriggersHealthy.Should().BeFalse();
                using (var scope = sp.CreateScope())
                {
                    var blocked = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    blocked.StatusCode.Should().Be(503);
                    blocked.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }

                // Startup EnsureSchemaAsync reinstalls the dropped trigger and restores health.
                await store.EnsureSchemaAsync();
                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();
                store.TriggersHealthy.Should().BeTrue();
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Missing owner row refuses Brain writes, after second pass, and while owner is deleted ──

    [Test]
    public async Task Missing_owner_row_refuses_brain_writes_after_second_pass_and_while_owner_deleted()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_missing_owner", async connStr =>
        {
            var (sp, hosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                // 1. Inserting a Brain WorkflowInstance without an owner row fails with P0410 (never half-written).
                const string unownedBrainId = "tbr-unowned-brain-insert-1";
                using (var scope = sp.CreateScope())
                {
                    var ex = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                            {
                                Id = unownedBrainId,
                                DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                                DefinitionVersionId = "v1",
                                Version = 1,
                                WorkflowState = new Elsa.Workflows.State.WorkflowState
                                {
                                    Id = unownedBrainId,
                                    DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                                    Properties = new Dictionary<string, object> { [ElsaBrainCellBridgeService.PropPool] = CellPool.Desktop.ToWire() },
                                },
                            }, default).AsTask())
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(ex.Which).Should().BeTrue();
                }
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id""", ("id", unownedBrainId)))
                        .Should().Be(0);
                }

                // Non-Brain workflow without an owner row is still allowed.
                using (var scope = sp.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = "non-brain-allowed-1",
                        DefinitionId = "create-issues",
                        DefinitionVersionId = "create-issues:v1",
                        Version = 1,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = "non-brain-allowed-1", DefinitionId = "create-issues" },
                    }, default);
                }

                // 2. After the second pass removes the owner row, SQL, COPY, and Elsa stores are all refused across all 7 tables.
                var caller = SeatCaller("tenant-post2p", "seat-post2p");
                InternalCellDirectiveResponse run;
                using (var scope = sp.CreateScope())
                {
                    run = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-post2p", caller, "PostSecondPassTitle", "dev-post2p"), default)).Value!;
                }
                var instId = run.ElsaInstanceId;
                await fence.AcquireAsync(instId, createIfMissing: true, default);
                await InsertQueueAndInboxRowsAsync(connStr, instId, "Post2pMarker", run.BookmarkToken);

                WorkflowInstance savedInst;
                StoredBookmark savedBm;
                ActivityExecutionRecord savedAct;
                WorkflowExecutionLogRecord savedLog;
                using (var scope = sp.CreateScope())
                {
                    savedInst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = instId }))!;
                    savedBm = (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                        .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instId })).First();
                    savedAct = (await scope.ServiceProvider.GetRequiredService<IActivityExecutionStore>()
                        .FindManyAsync(new ActivityExecutionRecordFilter { WorkflowInstanceId = instId })).First();
                    savedLog = (await scope.ServiceProvider.GetRequiredService<IWorkflowExecutionLogStore>()
                        .FindManyAsync(new WorkflowExecutionLogRecordFilter { WorkflowInstanceId = instId }, PageArgs.All)).Items.First();
                }

                var tableCols = new (string Table, string WhereCol)[]
                {
                    ("WorkflowInstances", "Id"),
                    ("Bookmarks", "WorkflowInstanceId"),
                    ("BookmarkQueueItems", "WorkflowInstanceId"),
                    ("WorkflowInboxMessages", "WorkflowInstanceId"),
                    ("ActivityExecutionRecords", "WorkflowInstanceId"),
                    ("WorkflowExecutionLogRecords", "WorkflowInstanceId"),
                    (PostgresRunClaimFence.TableName, "instance_id"),
                };
                var exportedTsv = new Dictionary<string, string>(StringComparer.Ordinal);
                var exportedJson = new Dictionary<string, string>(StringComparer.Ordinal);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    foreach (var (table, whereCol) in tableCols)
                    {
                        using (var reader = await conn.BeginTextExportAsync(
                            $"""COPY (SELECT * FROM "Elsa"."{table}" WHERE "{whereCol}" = '{instId}' LIMIT 1) TO STDOUT"""))
                            exportedTsv[table] = await reader.ReadToEndAsync();
                        exportedJson[table] = (string)(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT to_jsonb(t)::text FROM "Elsa"."{table}" t WHERE t."{whereCol}" = @id LIMIT 1;""", ("id", instId)))!;
                    }
                }

                // Erase and run the second pass so the owner row is deleted too.
                using (var scope = sp.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default)).Ok.Should().BeTrue();
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        UPDATE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        SET erased_at = NOW() - INTERVAL '25 hours'
                        WHERE instance_id = @id;
                        """, ("id", instId));
                }
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                (await seatStore.RunSecondPassBatchAsync(
                    CellPool.Desktop.ToWire(), DateTimeOffset.UtcNow - BrainCellSeatEraser.ErasedOwnerRetention, 100, default)).Should().Be(1);

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id""", ("id", instId)))
                        .Should().Be(0, "owner row is removed by the second pass");

                    // Raw SQL INSERT refused across all 7 tables.
                    foreach (var (table, _) in tableCols)
                    {
                        var sql = $"""INSERT INTO "Elsa"."{table}" SELECT (jsonb_populate_record(NULL::"Elsa"."{table}", @row::jsonb)).*;""";
                        var ex = await FluentActions.Awaiting(() => BrainCellPostgresTests.ExecAsync(conn, sql, ("row", exportedJson[table])))
                            .Should().ThrowAsync<PostgresException>($"raw SQL into {table} after second pass must be refused");
                        ex.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState);
                    }
                }

                // COPY FROM STDIN refused across all 7 tables.
                foreach (var (table, _) in tableCols)
                {
                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    Func<Task> copyAct = async () =>
                    {
                        await using var writer = await conn.BeginTextImportAsync($"""COPY "Elsa"."{table}" FROM STDIN""");
                        await writer.WriteAsync(exportedTsv[table]);
                    };
                    var ex = await copyAct.Should().ThrowAsync<PostgresException>($"COPY into {table} after second pass must be refused");
                    ex.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState);
                }

                // Elsa stores refused after second pass.
                using (var scope = sp.CreateScope())
                {
                    var instEx = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveManyAsync(new[] { savedInst }, default).AsTask())
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(instEx.Which).Should().BeTrue();

                    var bmEx = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IBookmarkStore>().SaveManyAsync(new[] { savedBm }, default).AsTask())
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(bmEx.Which).Should().BeTrue();

                    var actEx = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IActivityExecutionStore>().SaveManyAsync(new[] { savedAct }, default))
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(actEx.Which).Should().BeTrue();

                    var logEx = await FluentActions.Awaiting(() =>
                            scope.ServiceProvider.GetRequiredService<IWorkflowExecutionLogStore>().AddManyAsync(new[] { savedLog }, default))
                        .Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(logEx.Which).Should().BeTrue();
                }

                // 3. A writer waiting on the owner row while that owner row is deleted wakes up and is refused with P0410.
                const string waitInstId = "tbr-wait-owner-del-1";
                var bmTpl = await SeedBookmarkTemplateJsonAsync(sp, connStr, "tpl-bm-wait-del");
                await seatStore.ReserveOwnerAsync(waitInstId, waitInstId, CellPool.Desktop.ToWire(), "tenant-wd", "seat-wd", TimeSpan.FromSeconds(5), default);

                await using var holderConn = new NpgsqlConnection(connStr);
                await holderConn.OpenAsync();
                var holderPid = holderConn.ProcessID;
                await using var holderTx = await holderConn.BeginTransactionAsync();
                await BrainCellPostgresTests.ExecAsync(holderConn,
                    $"""SELECT instance_id FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id FOR UPDATE;""",
                    holderTx, ("id", waitInstId));

                var writerTask = Task.Run(async () =>
                {
                    await using var wConn = new NpgsqlConnection(connStr);
                    await wConn.OpenAsync();
                    await using var cmd = BuildCloneBookmarkCmd(wConn, null, bmTpl, "bm-wait-owner-del", waitInstId);
                    await cmd.ExecuteNonQueryAsync();
                });

                var blocked = false;
                var blockDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
                while (DateTimeOffset.UtcNow < blockDeadline)
                {
                    await using var obs = new NpgsqlConnection(connStr);
                    await obs.OpenAsync();
                    blocked = Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs, """
                        SELECT COUNT(*) FROM pg_stat_activity a
                        WHERE a.pid <> @h AND @h = ANY(pg_blocking_pids(a.pid));
                        """, ("h", holderPid))) > 0;
                    if (blocked) break;
                    await Task.Delay(30);
                }
                blocked.Should().BeTrue("writer must block on the owner row lock");

                // Delete the owner row and commit -> waiting writer wakes up with NOT FOUND and is refused with P0410.
                await BrainCellPostgresTests.ExecAsync(holderConn,
                    $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id;""",
                    holderTx, ("id", waitInstId));
                await holderTx.CommitAsync();

                var waitEx = await FluentActions.Awaiting(() => writerTask).Should().ThrowAsync<PostgresException>();
                waitEx.Which.SqlState.Should().Be(SeatErasureErrors.ErasedSqlState);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Retention seat barrier and claim cleanup with erase ──

    [Test]
    public async Task Retention_seat_barrier_and_claim_cleanup_with_erase()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_ret_barrier", async connStr =>
        {
            var (sp, hosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                var retention = new DesktopCellRetentionService(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<BrainCellOptions>(),
                    TimeProvider.System,
                    new DesktopCellRetentionMetrics(),
                    NullLogger<DesktopCellRetentionService>.Instance);

                // Case A: Retention running between seat mark and collect sees active mark under seat barrier and backs off.
                var callerA = SeatCaller("tenant-rb-a", "seat-rb-a");
                InternalCellDirectiveResponse runA;
                using (var scope = sp.CreateScope())
                    runA = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-rb-a", callerA, "RetBarrierA", "dev-rb-a"), default)).Value!;
                await fence.AcquireAsync(runA.ElsaInstanceId, createIfMissing: true, default);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, """
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "CreatedAt" = NOW() - INTERVAL '200 hours', "UpdatedAt" = NOW() - INTERVAL '200 hours'
                        WHERE "Id" = @id;
                        """, ("id", runA.ElsaInstanceId));
                }

                await seatStore.MarkSeatErasedAsync(CellPool.Desktop.ToWire(), callerA.TenantId, callerA.SeatId, BrainCellSeatEraser.SeatEraseGrace, default);
                (await retention.SweepOnceAsync(default)).Should().Be(0, "retention must back off once seat mark is active");
                using (var scope = sp.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(callerA, default)).Ok.Should().BeTrue();
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", runA.ElsaInstanceId)))
                        .Should().Be(0);
                }

                // Case B: Retention already inside its seat-barrier delete when erase starts -> exclusive barrier waits,
                // retention deletes finished instance + claim + owner in one tx, erase completes cleanly with 0 claim rows.
                var callerB = SeatCaller("tenant-rb-b", "seat-rb-b");
                InternalCellDirectiveResponse runB;
                using (var scope = sp.CreateScope())
                    runB = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-rb-b", callerB, "RetBarrierB", "dev-rb-b"), default)).Value!;
                await fence.AcquireAsync(runB.ElsaInstanceId, createIfMissing: true, default);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, """
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Status" = 'Finished',
                            "SubStatus" = 'Finished',
                            "CreatedAt" = NOW() - INTERVAL '200 hours',
                            "UpdatedAt" = NOW() - INTERVAL '200 hours'
                        WHERE "Id" = @id;
                        """, ("id", runB.ElsaInstanceId));
                }

                const long retGate = 92000401L;
                await InstallHoldTriggerAsync(connStr, "WorkflowInstances", "DELETE", "Id", runB.ElsaInstanceId, retGate);
                NpgsqlConnection? gateConn = new(connStr);
                await gateConn.OpenAsync();
                await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_lock({retGate});");
                try
                {
                    var retTask = Task.Run(() => retention.SweepOnceAsync(default));
                    await WaitForAdvisoryLockWaiterPidAsync(connStr, retGate, TimeSpan.FromSeconds(15));

                    var eraseTask = Task.Run(async () =>
                    {
                        using var scope = sp.CreateScope();
                        return await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(callerB, default);
                    });

                    // Wait until erase blocks on the exclusive seat advisory lock held shared by retention.
                    var seatLockKey = SeatErasureKeys.ComputeAdvisoryLockKey(CellPool.Desktop.ToWire(), callerB.TenantId, callerB.SeatId);
                    await WaitForAdvisoryLockWaiterPidAsync(connStr, seatLockKey, TimeSpan.FromSeconds(15));

                    await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_unlock({retGate});");
                    await gateConn.DisposeAsync();
                    gateConn = null;

                    (await retTask).Should().Be(1);
                    var eraseB = await eraseTask;
                    eraseB.Ok.Should().BeTrue($"{eraseB.StatusCode} {eraseB.Error}");
                }
                finally
                {
                    if (gateConn is not null)
                    {
                        try { await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_unlock({retGate});"); } catch { }
                        await gateConn.DisposeAsync();
                    }
                    await RemoveHoldTriggerAsync(connStr, "WorkflowInstances");
                }

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", runB.ElsaInstanceId)))
                        .Should().Be(0, "zero claim rows remain when retention finishes during erase barrier");
                }

                // Case C: Retention finishes just before erase -> claim table directly has 0 rows.
                var callerC = SeatCaller("tenant-rb-c", "seat-rb-c");
                InternalCellDirectiveResponse runC;
                using (var scope = sp.CreateScope())
                    runC = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-rb-c", callerC, "RetBarrierC", "dev-rb-c"), default)).Value!;
                await fence.AcquireAsync(runC.ElsaInstanceId, createIfMissing: true, default);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, """
                        UPDATE "Elsa"."WorkflowInstances"
                        SET "Status" = 'Finished',
                            "SubStatus" = 'Finished',
                            "CreatedAt" = NOW() - INTERVAL '200 hours',
                            "UpdatedAt" = NOW() - INTERVAL '200 hours'
                        WHERE "Id" = @id;
                        """, ("id", runC.ElsaInstanceId));
                }

                (await retention.SweepOnceAsync(default)).Should().Be(1);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", runC.ElsaInstanceId)))
                        .Should().Be(0, "retention removes claim row immediately");
                }
                using (var scope = sp.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(callerC, default)).Ok.Should().BeTrue();
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", runC.ElsaInstanceId)))
                        .Should().Be(0);
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Database conflicts are classified as retryable ──

    [Test]
    public async Task Database_conflicts_are_classified_as_retryable()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_deadlock", async connStr =>
        {
            var (sp, hosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var caller = SeatCaller("tenant-dl", "seat-dl");
                InternalCellDirectiveResponse run1, run2;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    run1 = (await bridge.StartAsync(StartReq("run-dl-1", caller, "Deadlock1", "dev-dl"), default)).Value!;
                    run2 = (await bridge.StartAsync(StartReq("run-dl-2", caller, "Deadlock2", "dev-dl"), default)).Value!;
                }
                await fence.AcquireAsync(run1.ElsaInstanceId, createIfMissing: true, default);
                await fence.AcquireAsync(run2.ElsaInstanceId, createIfMissing: true, default);

                // Force a real 40P01 deadlock twice, swapping which connection closes the cycle
                // so PostgreSQL picks connA as victim in one round and connB in the other.
                var victimsSeen = new HashSet<string>(StringComparer.Ordinal);
                for (var round = 0; round < 2; round++)
                {
                    var firstA = round == 0 ? run1.ElsaInstanceId : run2.ElsaInstanceId;
                    var secondA = round == 0 ? run2.ElsaInstanceId : run1.ElsaInstanceId;

                    await using var connA = new NpgsqlConnection(connStr);
                    await using var connB = new NpgsqlConnection(connStr);
                    await connA.OpenAsync();
                    await connB.OpenAsync();
                    await using var txA = await connA.BeginTransactionAsync();
                    await using var txB = await connB.BeginTransactionAsync();

                    // Both connections take their first claim row lock cleanly.
                    await BrainCellPostgresTests.ExecAsync(connA,
                        """SELECT instance_id FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id FOR UPDATE;""",
                        txA, ("id", firstA));
                    await BrainCellPostgresTests.ExecAsync(connB,
                        """SELECT instance_id FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id FOR UPDATE;""",
                        txB, ("id", secondA));

                    // First waiter blocks on the other's row; once confirmed waiting, second waiter requests the cycle-closing lock.
                    var waitConn = round == 0 ? connB : connA;
                    var waitTx = round == 0 ? txB : txA;
                    var waitTarget = round == 0 ? firstA : secondA;
                    var waitSide = round == 0 ? "B" : "A";
                    var closerConn = round == 0 ? connA : connB;
                    var closerTx = round == 0 ? txA : txB;
                    var closerTarget = round == 0 ? secondA : firstA;
                    var closerSide = round == 0 ? "A" : "B";

                    // Give the intended victim (closerConn) a much shorter deadlock_timeout than waitConn
                    // so PostgreSQL deterministically aborts closerConn in each round (A in round 0, B in round 1).
                    await BrainCellPostgresTests.ExecAsync(waitConn, "SET LOCAL deadlock_timeout = '5s';", waitTx);
                    await BrainCellPostgresTests.ExecAsync(closerConn, "SET LOCAL deadlock_timeout = '50ms';", closerTx);

                    var waiterTask = Task.Run(async () =>
                    {
                        try
                        {
                            await BrainCellPostgresTests.ExecAsync(waitConn,
                                """SELECT instance_id FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id FOR UPDATE;""",
                                waitTx, ("id", waitTarget));
                            return (PostgresException?)null;
                        }
                        catch (PostgresException ex) { return ex; }
                    });

                    var waitPid = waitConn.ProcessID;
                    var waitDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(5);
                    while (DateTimeOffset.UtcNow < waitDeadline)
                    {
                        await using var obs = new NpgsqlConnection(connStr);
                        await obs.OpenAsync();
                        if (Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs,
                                "SELECT cardinality(pg_blocking_pids(@p));", ("p", waitPid))) > 0)
                            break;
                        await Task.Delay(20);
                    }

                    PostgresException? closerEx = null;
                    try
                    {
                        await BrainCellPostgresTests.ExecAsync(closerConn,
                            """SELECT instance_id FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id FOR UPDATE;""",
                            closerTx, ("id", closerTarget));
                    }
                    catch (PostgresException ex) { closerEx = ex; }

                    // Await waiterTask BEFORE rolling back waitTx (Npgsql forbids concurrent ops on one connection).
                    var waiterEx = await waiterTask;
                    if (closerEx is not null)
                    {
                        victimsSeen.Add(closerSide);
                        await waitTx.RollbackAsync();
                    }
                    else
                    {
                        if (waiterEx is not null) victimsSeen.Add(waitSide);
                        await closerTx.RollbackAsync();
                    }
                    var victim = closerEx ?? waiterEx;
                    victim.Should().NotBeNull($"round {round} must produce a PostgreSQL deadlock");
                    victim!.SqlState.Should().Be("40P01");
                    SeatErasureErrors.IsRetryableDbConflict(victim).Should().BeTrue();
                }
                victimsSeen.Should().BeEquivalentTo(new[] { "A", "B" },
                    "both connection A and connection B must be exercised as the deadlock victim");

                // Verify DeleteInstancesByIdsAsync and TryClaimBookmarkAsync both use claims -> instances -> bookmarks -> owners.
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                var acq1 = (await fence.AcquireAsync(run1.ElsaInstanceId, createIfMissing: false, default))!;
                var claimTask = Task.Run(async () =>
                {
                    try { await fence.TryClaimBookmarkAsync(run1.ElsaInstanceId, acq1.Generation, run1.BookmarkToken, "{}", false, null, default); }
                    catch (RunClaimLostException) { }
                    catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex) || SeatErasureErrors.IsRetryableDbConflict(ex)) { }
                });
                var delTask = Task.Run(async () =>
                {
                    try { await seatStore.DeleteInstancesByIdsAsync(new[] { run1.ElsaInstanceId }, deleteOwnerRows: false, default); }
                    catch (SeatBusyException) { }
                });
                await Task.WhenAll(claimTask, delTask);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Erased runs paused after mark are hidden from all run endpoints and lists on the other cell ──

    [Test]
    public async Task Erased_runs_paused_after_mark_hidden_from_all_endpoints_and_lists_on_other_cell()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_hidden_after_mark", async connStr =>
        {
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var caller = SeatCaller("tenant-hide", "seat-hide");
                InternalCellDirectiveResponse run;
                InternalCellDirectiveResponse waitRun;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    run = (await bridge.StartAsync(StartReq("run-hide-1", caller, "HideMe1", "dev-hide"), default)).Value!;
                    var waitStart = (await bridge.StartAsync(StartReq("run-hide-2", caller, "HideMe2", "dev-hide", ["docs", "plan-approval"]), default)).Value!;
                    waitRun = (await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-hide-2",
                        Caller = caller,
                        ElsaInstanceId = waitStart.ElsaInstanceId,
                        BookmarkToken = waitStart.BookmarkToken,
                        StepSeq = 1,
                        StageId = "plan",
                        Receipt = BrainCellPostgresTests.ValidReceipt(),
                    }, default)).Value!;
                }
                var wait = waitRun.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

                // Pause erase on Cell B right after marking owners erased (before deleting WorkflowInstances).
                var storeB = spB.GetRequiredService<ISeatErasureStore>();
                await storeB.MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), caller.TenantId, caller.SeatId, TimeSpan.FromSeconds(5), default);

                // Every run endpoint and list on Cell A (the other cell) must hide the erased runs.
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();

                    var active = await bridge.ActiveAsync(new InternalCellActiveRequest { Caller = caller }, default);
                    active.Ok.Should().BeTrue();
                    active.Value!.Runs.Should().BeEmpty();

                    var open = await bridge.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = caller }, default);
                    open.Ok.Should().BeTrue();
                    open.Value!.Runs.Should().BeEmpty();

                    var events = await bridge.EventsAsync(new InternalCellEventsRequest { RunId = "run-hide-1", Caller = caller, ElsaInstanceId = run.ElsaInstanceId }, default);
                    (events.StatusCode, events.Error).Should().Be((404, "unknown_instance"));

                    var eval = await bridge.EvaluateAsync(new InternalCellEvaluateRequest
                    {
                        RunId = "run-hide-1", Caller = caller, ElsaInstanceId = run.ElsaInstanceId, BookmarkToken = run.BookmarkToken,
                        Kind = EvaluateKind.Gate, Autonomy = AutonomyLevel.Guided, Receipt = BrainCellPostgresTests.ValidReceipt(),
                    }, default);
                    (eval.StatusCode, eval.Error).Should().Be((404, "unknown_instance"));

                    var orc = await bridge.OrcDecideAsync(new InternalCellOrcRequest
                    {
                        RunId = "run-hide-1", Caller = caller, ElsaInstanceId = run.ElsaInstanceId, BookmarkToken = run.BookmarkToken,
                        Providers = new(), Budget = new BudgetHint(),
                    }, default);
                    (orc.StatusCode, orc.Error).Should().Be((404, "unknown_instance"));

                    var next = await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = "run-hide-1", Caller = caller, ElsaInstanceId = run.ElsaInstanceId,
                        BookmarkToken = run.BookmarkToken, StepSeq = 1, StageId = "plan",
                        Receipt = BrainCellPostgresTests.ValidReceipt(),
                    }, default);
                    (next.StatusCode, next.Error).Should().Be((404, "unknown_instance"));

                    var cont = await bridge.ContinueAsync(new InternalCellContinueRequest { RunId = "run-hide-1", Caller = caller, ElsaInstanceId = run.ElsaInstanceId }, default);
                    (cont.StatusCode, cont.Error).Should().Be((404, "unknown_instance"));

                    var cancel = await bridge.CancelAsync(new InternalCellCancelRequest { RunId = "run-hide-1", Caller = caller, ElsaInstanceId = run.ElsaInstanceId }, default);
                    (cancel.StatusCode, cancel.Error).Should().Be((404, "unknown_instance"));

                    var intervene = await bridge.InterveneAsync(new InternalCellInterveneRequest
                    {
                        RunId = "run-hide-1", Caller = caller, ElsaInstanceId = run.ElsaInstanceId,
                        BookmarkToken = run.BookmarkToken, Kind = default, Instruction = "stop",
                    }, default);
                    (intervene.StatusCode, intervene.Error).Should().Be((404, "unknown_instance"));

                    // RespondAsync automatic-direction first-lock path must return 404 unknown_instance (no unhandled P0410).
                    var respond = await bridge.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = "run-hide-2",
                        Caller = caller,
                        ElsaInstanceId = waitRun.ElsaInstanceId,
                        BookmarkToken = waitRun.BookmarkToken,
                        WaitId = wait.WaitId,
                        Choice = "approve",
                        Answer = "auto direction",
                        AnsweredBy = AnsweredBy.Auto,
                        Capabilities = new List<string>(),
                    }, default);
                    (respond.StatusCode, respond.Error).Should().Be((404, "unknown_instance"));
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── Advisory lock timeout message and zero-timeout attempt ──

    [Test]
    public async Task Lock_timeout_message_is_generic()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_lock_msg", async connStr =>
        {
            var lockProvider = new PostgresAdvisoryDistributedLockProvider(connStr, maxPoolSize: 4);

            // Zero-timeout TryAcquireAsync makes one attempt: succeeds when free, returns null when held.
            var zeroLock = lockProvider.CreateLock("tamma:test:zero-timeout");
            await using (var acquired = await zeroLock.TryAcquireAsync(TimeSpan.Zero))
            {
                acquired.Should().NotBeNull("zero timeout makes one pg_try_advisory_lock attempt");
                var contested = await zeroLock.TryAcquireAsync(TimeSpan.Zero);
                contested.Should().BeNull("zero timeout returns null immediately when held");
            }

            const string lockName = "tamma:brain-cell:start:tenant-a:run-1";
            await using (var held = await lockProvider.AcquireLockAsync(lockName, TimeSpan.FromSeconds(5)))
            {
                var act = () => lockProvider.AcquireLockAsync(lockName, TimeSpan.FromMilliseconds(150)).AsTask();
                var ex = (await act.Should().ThrowAsync<TimeoutException>()).Which;
                ex.Message.Should().NotContain("tenant-a");
                ex.Message.Should().NotContain(lockName);
            }
        });
    }

    // ── Bulk erase of 10,000 instances in fixed batches ──

    [Test]
    public async Task Bulk_erase_10000_instances_completes_in_batches()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_bulk_10k", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, maxLockPoolSize: 4);
            try
            {
                const string tenantId = "tenant-bulk-victim";
                const string seatId = "seat-bulk-victim";
                const string otherTenantId = "tenant-concurrent-other";
                const string otherSeatId = "seat-concurrent-other";
                const int count = 10_000;
                var caller = SeatCaller(tenantId, seatId);
                var seatHash = SeatErasureKeys.ComputeSeatHash(CellPool.Desktop.ToWire(), tenantId, seatId);

                const string tplInstId = "tbr-tpl-10k-inst";
                const string tplBmId = "tpl-10k-bm";
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                await seatStore.ReserveOwnerAsync(tplInstId, tplInstId, CellPool.Desktop.ToWire(), tenantId, seatId, TimeSpan.FromSeconds(5), default);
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
                        INSERT INTO "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                            (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at)
                        SELECT 'tbr-10k-' || g, 'tbr-10k-' || g, 'desktop', @tenant, @seat, @hash, NOW()
                        FROM generate_series(1, {count}) g;

                        INSERT INTO "Elsa"."WorkflowInstances"
                        SELECT (jsonb_populate_record(
                            NULL::"Elsa"."WorkflowInstances",
                            to_jsonb(tpl) || jsonb_build_object('Id', 'tbr-10k-' || g)
                        )).*
                        FROM "Elsa"."WorkflowInstances" tpl, generate_series(1, {count}) g
                        WHERE tpl."Id" = @tplInst;

                        INSERT INTO "Elsa"."Bookmarks"
                        SELECT (jsonb_populate_record(
                            NULL::"Elsa"."Bookmarks",
                            to_jsonb(tpl) || jsonb_build_object('Id', 'bm-10k-' || g, 'WorkflowInstanceId', 'tbr-10k-' || g)
                        )).*
                        FROM "Elsa"."Bookmarks" tpl, generate_series(1, {count}) g
                        WHERE tpl."Id" = @tplBm;

                        INSERT INTO "Elsa"."{PostgresRunClaimFence.TableName}" (instance_id, generation, updated_at)
                        SELECT 'tbr-10k-' || g, 1, NOW() FROM generate_series(1, {count}) g;

                        DELETE FROM "Elsa"."Bookmarks" WHERE "Id" = @tplBm;
                        DELETE FROM "Elsa"."WorkflowInstances" WHERE "Id" = @tplInst;
                        DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @tplInst;
                        """, conn);
                    seed.Parameters.AddWithValue("tplInst", tplInstId);
                    seed.Parameters.AddWithValue("tplBm", tplBmId);
                    seed.Parameters.AddWithValue("tenant", tenantId);
                    seed.Parameters.AddWithValue("seat", seatId);
                    seed.Parameters.AddWithValue("hash", seatHash);
                    await seed.ExecuteNonQueryAsync();

                    // Measure CountUnownedBrainRowsAsync plan and elapsed time on 10,000 live rows against the 3 s budget.
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ANALYZE "Elsa"."WorkflowInstances";
                        ANALYZE "Elsa"."{PostgresRunClaimFence.TableName}";
                        ANALYZE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}";
                        """);
                    var planLines = new List<string>();
                    await using (var expCmd = new NpgsqlCommand($"""
                        EXPLAIN (ANALYZE, FORMAT TEXT)
                        SELECT
                            (SELECT COUNT(*) FROM (
                                SELECT 1
                                FROM "Elsa"."WorkflowInstances" w
                                WHERE w."Id" LIKE '{SeatErasureKeys.BrainInstanceIdPrefix}%'
                                  AND NOT EXISTS (SELECT 1 FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" o WHERE o.instance_id = w."Id")
                                LIMIT 500
                            ) wi)
                          + (SELECT COUNT(*) FROM (
                                SELECT 1
                                FROM "Elsa"."{PostgresRunClaimFence.TableName}" c
                                WHERE c.instance_id LIKE '{SeatErasureKeys.BrainInstanceIdPrefix}%'
                                  AND NOT EXISTS (SELECT 1 FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" o WHERE o.instance_id = c.instance_id)
                                LIMIT 500
                            ) ci);
                        """, conn))
                    await using (var pr = await expCmd.ExecuteReaderAsync())
                        while (await pr.ReadAsync()) planLines.Add(pr.GetString(0));
                    TestContext.Progress.WriteLine($"[unowned-scan-10k-plan]\n{string.Join('\n', planLines)}");
                }

                var unownedSw = Stopwatch.StartNew();
                var unownedCount = await seatStore.CountUnownedBrainRowsAsync(BrainCellSeatEraser.BatchSize, default, sp);
                unownedSw.Stop();
                unownedCount.Should().Be(0, "all 10,000 seeded rows have owner rows");
                unownedSw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3),
                    $"CountUnownedBrainRowsAsync on 10,000 clean rows must finish well inside the 3 s timeout (took {unownedSw.Elapsed.TotalMilliseconds:0.0}ms)");
                TestContext.Progress.WriteLine(
                    $"[unowned-scan-10k] elapsed_ms={unownedSw.Elapsed.TotalMilliseconds:0.00} count={unownedCount}");

                // Deterministic gates prove overlap: erase signals after batch 1 and waits for the other seat
                // to complete a live start+continue pair before batch 2 runs; the other seat keeps running across batches 2..20.
                var eraseEnteredBatches = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var otherCompletedMidErase = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                var gatedStore = new GatedBatchStore(seatStore, batchToGate: 2, eraseEnteredBatches, otherCompletedMidErase);
                var gatedEraser = new BrainCellSeatEraser(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<BrainCellOptions>(),
                    NullLogger<BrainCellSeatEraser>.Instance,
                    gatedStore);

                var otherCaller = SeatCaller(otherTenantId, otherSeatId);
                using var stopOther = new CancellationTokenSource();
                var otherOps = 0;
                var slowestOtherMs = 0.0;
                var otherCompletedDuringErase = false;
                var otherSeatTask = Task.Run(async () =>
                {
                    await eraseEnteredBatches.Task.WaitAsync(TimeSpan.FromSeconds(15));
                    var idx = 0;
                    while (!stopOther.IsCancellationRequested)
                    {
                        var opSw = Stopwatch.StartNew();
                        using var scope = sp.CreateScope();
                        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                        var started = await bridge.StartAsync(StartReq($"run-other-{++idx}", otherCaller, "OtherSeat", "dev-other"), default);
                        started.Ok.Should().BeTrue($"{started.StatusCode} {started.Error}");
                        opSw.Stop();
                        if (opSw.Elapsed.TotalMilliseconds > slowestOtherMs) slowestOtherMs = opSw.Elapsed.TotalMilliseconds;
                        Interlocked.Increment(ref otherOps);

                        if (stopOther.IsCancellationRequested) break;

                        opSw.Restart();
                        var cont = await bridge.ContinueAsync(new InternalCellContinueRequest
                        {
                            RunId = $"run-other-{idx}",
                            Caller = otherCaller,
                            ElsaInstanceId = started.Value!.ElsaInstanceId,
                        }, default);
                        cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
                        opSw.Stop();
                        if (opSw.Elapsed.TotalMilliseconds > slowestOtherMs) slowestOtherMs = opSw.Elapsed.TotalMilliseconds;
                        Interlocked.Increment(ref otherOps);
                        Volatile.Write(ref otherCompletedDuringErase, true);
                        otherCompletedMidErase.TrySetResult(true);
                    }
                });

                var sw = Stopwatch.StartNew();
                try
                {
                    var res = await gatedEraser.EraseAsync(caller, default);
                    sw.Stop();
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                    res.Value!.Erased.Should().BeTrue();
                    res.Value.Deleted.Should().Be(count);
                }
                finally
                {
                    eraseEnteredBatches.TrySetResult(true);
                    otherCompletedMidErase.TrySetResult(true);
                    stopOther.Cancel();
                    await otherSeatTask;
                }

                Volatile.Read(ref otherCompletedDuringErase).Should().BeTrue(
                    "second seat must complete start+continue while the 10k erase is mid-batch");
                otherOps.Should().BeGreaterOrEqualTo(2, "second seat must complete work while the 10k erase runs");
                slowestOtherMs.Should().BeLessThan(10_000,
                    $"other seat slowest answer ({slowestOtherMs:0.00}ms) must stay well below 10s during 10k bulk erase");
                gatedStore.BatchCount.Should().Be(count / BrainCellSeatEraser.BatchSize,
                    "10,000 instances must be deleted in 20 batches of 500");
                TestContext.Progress.WriteLine(
                    $"[bulk-10k-other-seat] erase_s={sw.Elapsed.TotalSeconds:0.00} batches={gatedStore.BatchCount} other_ops={otherOps} slowest_other_ms={slowestOtherMs:0.00}");

                sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(30),
                    $"erasing {count} instances took {sw.Elapsed.TotalSeconds:0.00}s");

                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Data" LIKE @p;""",
                            ("p", $"%{otherTenantId}%")))
                        .Should().BeGreaterThan(0, "concurrent other seat runs must remain untouched");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Non-Brain workflow through real decorated runtime across two cells, with bookmark, records, and timer ──

    [Test]
    public async Task Non_brain_workflow_runs_resumes_on_other_cell_fires_timer_and_finishes_even_with_pool_marker_in_data()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_non_brain_rt", async connStr =>
        {
            static void RegisterNonBrain(IModule elsa)
            {
                elsa.AddActivity<WaitSignalActivity>();
                elsa.AddWorkflow<OrdinaryNonBrainWorkflow>();
            }

            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, customizeElsa: RegisterNonBrain);
            var (spB, hostedB, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, customizeElsa: RegisterNonBrain);
            try
            {
                foreach (var markerValue in new[] { "ordinary-payload", $"contains {ElsaBrainCellBridgeService.PropPool} as value" })
                {
                    string instanceId;
                    string bookmarkId;
                    using (var scope = spA.CreateScope())
                    {
                        var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
                        var client = await runtime.CreateClientAsync(null, default);
                        await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                        {
                            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(OrdinaryNonBrainWorkflow.DefId, VersionOptions.Latest),
                            Input = new Dictionary<string, object> { ["Note"] = markerValue },
                        }, default);
                        var state = await client.ExportStateAsync(default);
                        instanceId = state.Id;
                        SeatErasureKeys.IsBrainInstanceId(instanceId).Should().BeFalse("ordinary workflow must not carry tbr- prefix");
                        state.Status.Should().Be(WorkflowStatus.Running);
                        state.SubStatus.Should().Be(WorkflowSubStatus.Suspended);

                        var bms = (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId }, default)).ToList();
                        bms.Should().ContainSingle();
                        bookmarkId = bms[0].Id;
                    }

                    // Verify bookmark & execution records exist in PostgreSQL with zero owner row.
                    await using (var conn = new NpgsqlConnection(connStr))
                    {
                        await conn.OpenAsync();
                        Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                                $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id;""", ("id", instanceId)))
                            .Should().Be(0);
                        Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                                """SELECT COUNT(*) FROM "Elsa"."ActivityExecutionRecords" WHERE "WorkflowInstanceId" = @id;""", ("id", instanceId)))
                            .Should().BeGreaterThan(0);
                    }

                    // Resume on Cell B -> enters Delay timer -> timer fires -> finishes cleanly.
                    using (var scope = spB.CreateScope())
                    {
                        var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
                        var client = await runtime.CreateClientAsync(instanceId, default);
                        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmarkId }, default);
                    }

                    var finished = false;
                    var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
                    while (DateTimeOffset.UtcNow < deadline)
                    {
                        using var scope = spB.CreateScope();
                        var inst = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }, default);
                        if (inst?.Status == WorkflowStatus.Finished)
                        {
                            finished = true;
                            break;
                        }
                        await Task.Delay(50);
                    }
                    finished.Should().BeTrue($"ordinary workflow ({markerValue}) must resume on Cell B, fire timer, and finish");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(spB, hostedB);
                await BrainCellPostgresTests.StopPgHostAsync(spA, hostedA);
            }
        });
    }

    // ── BookmarkQueueProcessor skips erased Brain run and delivers subsequent live item ──

    [Test]
    public async Task BookmarkQueueProcessor_skips_erased_brain_item_and_delivers_later_item()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_bmq_skip", async connStr =>
        {
            static void RegisterNonBrain(IModule elsa)
            {
                elsa.AddActivity<WaitSignalActivity>();
                elsa.AddWorkflow<OrdinaryNonBrainWorkflow>();
            }

            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, customizeElsa: RegisterNonBrain);
            try
            {
                var erasedCaller = SeatCaller("tenant-bmq", "seat-bmq-erased");
                InternalCellDirectiveResponse erasedRun;
                using (var scope = sp.CreateScope())
                {
                    erasedRun = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-bmq-erased", erasedCaller, "BmqErased", "dev-bmq"), default)).Value!;
                }

                // Start a live ordinary workflow with a bookmark that BookmarkQueueProcessor will resume.
                string liveInstId;
                string liveBmId;
                using (var scope = sp.CreateScope())
                {
                    var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
                    var client = await runtime.CreateClientAsync(null, default);
                    await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                    {
                        WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(OrdinaryNonBrainWorkflow.DefId, VersionOptions.Latest),
                        Input = new Dictionary<string, object> { ["Note"] = "live-item" },
                    }, default);
                    liveInstId = (await client.ExportStateAsync(default)).Id;
                    liveBmId = (await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
                        .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = liveInstId }, default)).Single().Id;
                }

                // Enqueue an unowned prefixed item, an erased Brain item, and a live ordinary item in order.
                const string unownedPrefixedId = "tbr-00000000000000000000000000000399";
                using (var scope = sp.CreateScope())
                {
                    var qStore = scope.ServiceProvider.GetRequiredService<IBookmarkQueueStore>();
                    await qStore.AddAsync(new BookmarkQueueItem
                    {
                        Id = "bmq-pg-1-erased",
                        WorkflowInstanceId = erasedRun.ElsaInstanceId,
                        BookmarkId = erasedRun.BookmarkToken,
                        CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-10),
                    }, default);
                    await qStore.AddAsync(new BookmarkQueueItem
                    {
                        Id = "bmq-pg-2-live",
                        WorkflowInstanceId = liveInstId,
                        BookmarkId = liveBmId,
                        CreatedAt = DateTimeOffset.UtcNow.AddSeconds(-5),
                    }, default);
                }

                // Mark owner erased (leaving erasedRun's bookmark in place so inner resume would hit P0410),
                // and also insert an unowned prefixed item via a disabled trigger momentarily to simulate
                // a stale/unowned prefixed queue item ahead of the live ordinary item.
                await sp.GetRequiredService<ISeatErasureStore>()
                    .MarkSeatOwnersErasedAndListIdsAsync(CellPool.Desktop.ToWire(), erasedCaller.TenantId, erasedCaller.SeatId, TimeSpan.FromSeconds(5), default);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."BookmarkQueueItems" DISABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};
                        """);
                    try
                    {
                        await BrainCellPostgresTests.ExecAsync(conn, """
                            INSERT INTO "Elsa"."BookmarkQueueItems"
                                ("Id", "WorkflowInstanceId", "CorrelationId", "BookmarkId", "StimulusHash", "ActivityInstanceId", "ActivityTypeName", "CreatedAt", "SerializedOptions", "TenantId")
                            VALUES ('bmq-pg-0-unowned', @inst, 'unowned', 'bm-unowned', 'sh', 'ai', 'Test', NOW() - INTERVAL '15 seconds', NULL, NULL);
                            """, ("inst", unownedPrefixedId));
                    }
                    finally
                    {
                        await BrainCellPostgresTests.ExecAsync(conn, $"""
                            ALTER TABLE "Elsa"."BookmarkQueueItems" ENABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};
                            """);
                    }
                }

                using (var scope = sp.CreateScope())
                {
                    var processor = scope.ServiceProvider.GetRequiredService<IBookmarkQueueProcessor>();
                    await processor.ProcessAsync(default);
                }

                // Second item was delivered: its bookmark was consumed and its queue entry removed.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."BookmarkQueueItems" WHERE "Id" = 'bmq-pg-2-live';"""))
                        .Should().Be(0, "second queued item must be delivered and removed from queue");
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "Id" = @bm;""", ("bm", liveBmId)))
                        .Should().Be(0, "second queued item must have consumed the live workflow's bookmark");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Live readiness on replay + fresh start, connection failure -> 503, recovery without health check or DDL ──

    [Test]
    public async Task Start_checks_readiness_live_for_replay_and_fresh_maps_connection_failure_and_recovers_without_ddl()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_live_ready", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var caller = SeatCaller("tenant-lr", "seat-lr");
                InternalCellDirectiveResponse first;
                using (var scope = sp.CreateScope())
                {
                    first = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-lr-1", caller, "LiveReady1", "dev-lr"), default)).Value!;
                }

                // Disable one trigger -> BOTH replayed start and fresh start refuse with 503 seat_busy.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."Bookmarks" DISABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};
                        """);
                }
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var replayBlocked = await bridge.StartAsync(StartReq("run-lr-1", caller, "LiveReady1", "dev-lr"), default);
                    (replayBlocked.Ok, replayBlocked.StatusCode, replayBlocked.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));

                    var freshBlocked = await bridge.StartAsync(StartReq("run-lr-2", caller, "LiveReady2", "dev-lr"), default);
                    (freshBlocked.Ok, freshBlocked.StatusCode, freshBlocked.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
                }

                // Re-enable trigger directly in PostgreSQL: NO health check, NO EnsureSchemaAsync, NO restart -> starts recover immediately.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."Bookmarks" ENABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};
                        """);
                }
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var replayRecovered = await bridge.StartAsync(StartReq("run-lr-1", caller, "LiveReady1", "dev-lr"), default);
                    replayRecovered.Ok.Should().BeTrue($"{replayRecovered.StatusCode} {replayRecovered.Error}");
                    replayRecovered.Value!.ElsaInstanceId.Should().Be(first.ElsaInstanceId);

                    var freshRecovered = await bridge.StartAsync(StartReq("run-lr-2", caller, "LiveReady2", "dev-lr"), default);
                    freshRecovered.Ok.Should().BeTrue($"{freshRecovered.StatusCode} {freshRecovered.Error}");
                }

                // Unreachable connection on an initialized store -> StartAsync really attempts TCP connect
                // and returns 503 seat_busy (for both fresh and follow-up starts), never an unhandled exception.
                var brokenStore = new PostgresSeatErasureStore("Host=127.0.0.1;Port=1;Database=none;Timeout=1");
                brokenStore.MarkInitializedForTesting();
                brokenStore.IsReady.Should().BeTrue();
                using (var scope = sp.CreateScope())
                {
                    var scopedSp = scope.ServiceProvider;
                    var brokenBridge = new ElsaBrainCellBridgeService(
                        scopedSp.GetRequiredService<IWorkflowRuntime>(),
                        scopedSp.GetRequiredService<IBookmarkStore>(),
                        scopedSp.GetRequiredService<IWorkflowInstanceStore>(),
                        scopedSp.GetRequiredService<IWorkflowDefinitionStore>(),
                        scopedSp.GetRequiredService<BrainFlowStoreState>(),
                        scopedSp.GetRequiredService<BrainCellOptions>(),
                        scopedSp.GetRequiredService<BrainCellInstanceLocks>(),
                        NullLogger<ElsaBrainCellBridgeService>.Instance,
                        seatErasureStore: brokenStore,
                        services: scopedSp);
                    var brokenRes = await brokenBridge.StartAsync(StartReq("run-lr-broken", caller, "Broken", "dev-lr"), default);
                    (brokenRes.Ok, brokenRes.StatusCode, brokenRes.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));

                    var followUpBroken = new InternalCellStartRequest
                    {
                        RunId = DesktopFileIssue.FollowUpRunId("run-lr-1", 7),
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = "BrokenFollowUp", Summary = "s", Labels = ["docs"], Language = "csharp" },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-lr", ThreadId = "th-fu", Origin = RunOrigin.Chat },
                        FollowUpOf = new FollowUpOf { RunId = "run-lr-1", IssueNumber = 7 },
                    };
                    var brokenFuRes = await brokenBridge.StartAsync(followUpBroken, default);
                    (brokenFuRes.Ok, brokenFuRes.StatusCode, brokenFuRes.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Owner delete refused while any of the 7 tables has a row; clean owner deletes ──

    [Test]
    public async Task Owner_delete_refused_while_any_of_seven_tables_has_row_and_clean_owner_deletes()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_owner_del_guard", async connStr =>
        {
            var (sp, hosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                var caller = SeatCaller("tenant-odg", "seat-odg");
                var pool = CellPool.Desktop.ToWire();

                // Seed a real run so we have valid template JSON for every Elsa table.
                InternalCellDirectiveResponse tplRun;
                using (var scope = sp.CreateScope())
                {
                    tplRun = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-odg-tpl", caller, "OwnerGuardTpl", "dev-odg"), default)).Value!;
                }
                await InsertQueueAndInboxRowsAsync(connStr, tplRun.ElsaInstanceId, "odg-marker");
                await fence.AcquireAsync(tplRun.ElsaInstanceId, createIfMissing: true, default);

                var tableCases = new (string Table, string Col)[]
                {
                    ("WorkflowInstances", "Id"),
                    ("Bookmarks", "WorkflowInstanceId"),
                    ("BookmarkQueueItems", "WorkflowInstanceId"),
                    ("WorkflowInboxMessages", "WorkflowInstanceId"),
                    ("ActivityExecutionRecords", "WorkflowInstanceId"),
                    ("WorkflowExecutionLogRecords", "WorkflowInstanceId"),
                    (PostgresRunClaimFence.TableName, "instance_id"),
                };

                var templates = new Dictionary<string, string>(StringComparer.Ordinal);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    foreach (var (table, col) in tableCases)
                    {
                        templates[table] = (string)(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT to_jsonb(t)::text FROM "Elsa"."{table}" t WHERE t."{col}" = @id LIMIT 1;""",
                            ("id", tplRun.ElsaInstanceId)))!;
                    }
                }

                // For each of the 7 tables individually: 1 left-over row refuses owner DELETE with P0411;
                // once that row is deleted, owner DELETE succeeds.
                var idx = 0;
                foreach (var (table, col) in tableCases)
                {
                    idx++;
                    var testId = $"tbr-0000000000000000000000000000010{idx}";
                    await seatStore.ReserveOwnerAsync(testId, testId, pool, "tenant-odg-case", $"seat-odg-{idx}", TimeSpan.FromSeconds(5), default);

                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    if (table == PostgresRunClaimFence.TableName)
                    {
                        await BrainCellPostgresTests.ExecAsync(conn,
                            $"""INSERT INTO "Elsa"."{table}" (instance_id, generation, updated_at) VALUES (@id, 1, NOW());""",
                            ("id", testId));
                    }
                    else if (table == "WorkflowInstances")
                    {
                        await BrainCellPostgresTests.ExecAsync(conn, $"""
                            INSERT INTO "Elsa"."{table}"
                            SELECT (jsonb_populate_record(NULL::"Elsa"."{table}", @tpl::jsonb || jsonb_build_object('Id', @id))).*;
                            """, ("tpl", templates[table]), ("id", testId));
                    }
                    else
                    {
                        await BrainCellPostgresTests.ExecAsync(conn, $"""
                            INSERT INTO "Elsa"."{table}"
                            SELECT (jsonb_populate_record(NULL::"Elsa"."{table}", @tpl::jsonb || jsonb_build_object('Id', @rowId, 'WorkflowInstanceId', @id))).*;
                            """, ("tpl", templates[table]), ("rowId", $"odg-row-{idx}"), ("id", testId));
                    }

                    var delEx = await FluentActions.Awaiting(() => BrainCellPostgresTests.ExecAsync(conn,
                            $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id;""",
                            ("id", testId)))
                        .Should().ThrowAsync<PostgresException>($"owner delete must be refused while {table} still holds a row");
                    SeatErasureErrors.IsOwnerHasRows(delEx.Which).Should().BeTrue();

                    // Also verify erase refuses to say "erased" while a row remains in any of the 7 tables.
                    (await seatStore.AnyInstanceRowsExistAsync(new[] { testId }, default)).Should().BeTrue(
                        $"AnyInstanceRowsExistAsync must detect left-over row in {table}");

                    // Remove the single left-over row -> clean owner can now be deleted.
                    await BrainCellPostgresTests.ExecAsync(conn,
                        $"""DELETE FROM "Elsa"."{table}" WHERE "{col}" = @id;""",
                        ("id", testId));
                    await BrainCellPostgresTests.ExecAsync(conn,
                        $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id;""",
                        ("id", testId));
                }

                // Readiness query also detects disabled/dropped owner-delete guard trigger and restores at startup.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        DISABLE TRIGGER {PostgresSeatErasureStore.OwnerDeleteGuardTriggerName};
                        """);
                }
                (await seatStore.VerifyTriggersEnabledAsync()).Should().BeFalse("disabled owner-delete guard must fail readiness");
                using (var scope = sp.CreateScope())
                {
                    var blocked = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-odg-blocked", caller, "Blocked", "dev-odg"), default);
                    (blocked.Ok, blocked.StatusCode, blocked.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
                }
                await seatStore.EnsureSchemaAsync();
                (await seatStore.VerifyTriggersEnabledAsync()).Should().BeTrue("EnsureSchemaAsync must restore owner-delete guard");
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Unknown owner (another seat's orphan + claim-only orphan) blocks pool erases and logs count only ──

    [Test]
    public async Task Erase_refuses_when_prefixed_instance_or_claim_has_no_owner_row()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_unowned_erase", async connStr =>
        {
            var (sp, hosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var callerA = SeatCaller("tenant-uo-a", "seat-uo-a");
                var callerB = SeatCaller("tenant-uo-b", "seat-uo-b");
                InternalCellDirectiveResponse runA, runB;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    runA = (await bridge.StartAsync(StartReq("run-uo-a", callerA, "SeatARun", "dev-uo-a"), default)).Value!;
                    runB = (await bridge.StartAsync(StartReq("run-uo-b", callerB, "SeatBOrphan", "dev-uo-b"), default)).Value!;
                }

                // Direct owner delete while runB still has rows is refused by trg_tamma_guard_owner_delete (P0411).
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    var refused = await FluentActions.Awaiting(() => BrainCellPostgresTests.ExecAsync(conn,
                            $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id;""",
                            ("id", runB.ElsaInstanceId)))
                        .Should().ThrowAsync<PostgresException>();
                    SeatErasureErrors.IsOwnerHasRows(refused.Which).Should().BeTrue();

                    // Temporarily bypass owner-delete guard to simulate an externally orphaned row for Seat B.
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        DISABLE TRIGGER {PostgresSeatErasureStore.OwnerDeleteGuardTriggerName};
                        """);
                    try
                    {
                        await BrainCellPostgresTests.ExecAsync(conn,
                            $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id;""",
                            ("id", runB.ElsaInstanceId));
                    }
                    finally
                    {
                        await BrainCellPostgresTests.ExecAsync(conn, $"""
                            ALTER TABLE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                            ENABLE TRIGGER {PostgresSeatErasureStore.OwnerDeleteGuardTriggerName};
                            """);
                    }
                }

                // Another seat's orphan (Seat B) blocks Seat A's erase across the pool and logs count only.
                var eraserLog = new CapturingLogger<BrainCellSeatEraser>();
                var eraser = new BrainCellSeatEraser(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<BrainCellOptions>(),
                    eraserLog,
                    sp.GetRequiredService<ISeatErasureStore>());

                var resA = await eraser.EraseAsync(callerA, default);
                resA.Ok.Should().BeFalse("another seat's unowned prefixed instance must block erase");
                resA.StatusCode.Should().Be(503);
                resA.Error.Should().Be(BrainCellSeatEraser.BusyError);

                eraserLog.Entries.Should().Contain(e => e.Level == LogLevel.Error && e.Message.Contains("2"));
                foreach (var entry in eraserLog.Entries)
                {
                    entry.Message.Should().NotContain(runB.ElsaInstanceId);
                    entry.Message.Should().NotContain(callerA.TenantId);
                    entry.Message.Should().NotContain(callerA.SeatId);
                    entry.Message.Should().NotContain(callerB.TenantId);
                    entry.Message.Should().NotContain(callerB.SeatId);
                }

                // Clear Seat B's orphaned instance, bookmarks, and claim, then test claim-only orphan on its own.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, """
                        DELETE FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id;
                        DELETE FROM "Elsa"."ActivityExecutionRecords" WHERE "WorkflowInstanceId" = @id;
                        DELETE FROM "Elsa"."WorkflowExecutionLogRecords" WHERE "WorkflowInstanceId" = @id;
                        DELETE FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id;
                        DELETE FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id;
                        """, ("id", runB.ElsaInstanceId));

                    const string claimOnlyId = "tbr-00000000000000000000000000000088";
                    await sp.GetRequiredService<ISeatErasureStore>().ReserveOwnerAsync(
                        claimOnlyId, claimOnlyId, CellPool.Desktop.ToWire(), "tenant-co", "seat-co", TimeSpan.FromSeconds(5), default);
                    await fence.AcquireAsync(claimOnlyId, createIfMissing: true, default);

                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                        DISABLE TRIGGER {PostgresSeatErasureStore.OwnerDeleteGuardTriggerName};
                        """);
                    try
                    {
                        await BrainCellPostgresTests.ExecAsync(conn,
                            $"""DELETE FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id;""",
                            ("id", claimOnlyId));
                    }
                    finally
                    {
                        await BrainCellPostgresTests.ExecAsync(conn, $"""
                            ALTER TABLE "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                            ENABLE TRIGGER {PostgresSeatErasureStore.OwnerDeleteGuardTriggerName};
                            """);
                    }
                }

                var resClaimOnly = await eraser.EraseAsync(SeatCaller("tenant-uo-c", "seat-uo-c"), default);
                (resClaimOnly.Ok, resClaimOnly.StatusCode, resClaimOnly.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Startup schema gate: due ordinary start and queued dispatch wait and each run once after release ──

    [Test]
    public async Task Startup_schema_gate_holds_due_ordinary_start_and_queued_dispatch_until_setup_completes()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_startup_gate", async connStr =>
        {
            var runCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var (sp, hosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr,
                CellPool.Desktop,
                installSeatSchema: false,
                installClaimSchema: false,
                customize: services => services.AddSingleton(runCounts),
                customizeElsa: elsa =>
                {
                    elsa.AddActivity<CountOrdinaryRunActivity>();
                    elsa.AddWorkflow<InstantOrdinaryWorkflow>();
                });
            try
            {
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                fence.IsReady.Should().BeFalse("claim fence setup is still held");
                seatStore.IsReady.Should().BeFalse("seat erasure setup is still held");

                // While setup is held, health endpoint is reachable and returns 503, and Brain starts answer 503.
                var readiness = sp.GetRequiredService<WorkflowSeedReadiness>();
                var health = (JsonHttpResult<Dictionary<string, object?>>)await BrainCellEndpoints.HealthAsync(
                    sp.GetRequiredService<BrainCellOptions>(),
                    sp.GetRequiredService<BrainFlowStoreState>(),
                    readiness,
                    seatStore,
                    default);
                health.StatusCode.Should().Be(503);
                using (var scope = sp.CreateScope())
                {
                    var blocked = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-gate-503", SeatCaller("t-gate", "s-gate"), "Gate503", "dev-g"), default);
                    (blocked.Ok, blocked.StatusCode, blocked.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
                }

                // Resolve the ordinary workflow definition version id for dispatch.
                string defVersionId;
                using (var scope = sp.CreateScope())
                {
                    var def = await scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionService>()
                        .FindWorkflowDefinitionAsync(InstantOrdinaryWorkflow.DefId, VersionOptions.Latest, default);
                    def.Should().NotBeNull();
                    defVersionId = def!.Id;
                }

                // Schedule a due ordinary start AND enqueue an ordinary dispatch while schema setup is held.
                var wfScheduler = sp.GetRequiredService<IWorkflowScheduler>();
                await wfScheduler.ScheduleAtAsync(
                    "h2-due-ordinary-start",
                    new ScheduleNewWorkflowInstanceRequest
                    {
                        WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(InstantOrdinaryWorkflow.DefId, VersionOptions.Latest),
                        Input = new Dictionary<string, object> { ["Tag"] = "scheduled" },
                    },
                    DateTimeOffset.UtcNow,
                    default);

                using (var scope = sp.CreateScope())
                {
                    var dispatcher = scope.ServiceProvider.GetRequiredService<IWorkflowDispatcher>();
                    await dispatcher.DispatchAsync(
                        new DispatchWorkflowDefinitionRequest(defVersionId)
                        {
                            Input = new Dictionary<string, object> { ["Tag"] = "dispatched" },
                        },
                        new DispatchWorkflowOptions(),
                        default);
                }

                await Task.Delay(300);
                runCounts.GetValueOrDefault("scheduled").Should().Be(0, "due ordinary start must wait until schema setup completes");
                runCounts.GetValueOrDefault("dispatched").Should().Be(0, "queued dispatch must wait until schema setup completes");

                // Release ONLY the claim fence: both waiters must remain held while seat store is still unready.
                await fence.EnsureSchemaAsync(default);
                fence.IsReady.Should().BeTrue();
                seatStore.IsReady.Should().BeFalse();
                await Task.Delay(300);
                runCounts.GetValueOrDefault("scheduled").Should().Be(0, "due ordinary start must stay held until seat store is also ready");
                runCounts.GetValueOrDefault("dispatched").Should().Be(0, "queued dispatch must stay held until seat store is also ready");

                // Release seat store setup -> now both run exactly once.
                await seatStore.EnsureSchemaAsync(default);

                var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(15);
                while (DateTimeOffset.UtcNow < deadline
                       && (runCounts.GetValueOrDefault("scheduled") < 1 || runCounts.GetValueOrDefault("dispatched") < 1))
                {
                    await Task.Delay(50);
                }
                await Task.Delay(250);

                runCounts.GetValueOrDefault("scheduled").Should().Be(1, "due ordinary start must run exactly once after release");
                runCounts.GetValueOrDefault("dispatched").Should().Be(1, "queued dispatch must run exactly once after release");
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── External prefixed id through normal Elsa dispatch, runtime, and store writes nothing ──

    [Test]
    public async Task Prefixed_id_through_elsa_dispatch_runtime_and_store_without_owner_writes_nothing()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_ext_prefix", async connStr =>
        {
            var runCounts = new ConcurrentDictionary<string, int>(StringComparer.Ordinal);
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(
                connStr,
                CellPool.Desktop,
                customize: services => services.AddSingleton(runCounts),
                customizeElsa: elsa =>
                {
                    elsa.AddActivity<CountOrdinaryRunActivity>();
                    elsa.AddWorkflow<InstantOrdinaryWorkflow>();
                });
            try
            {
                const string dispatchId = "tbr-00000000000000000000000000000201";
                const string runtimeId = "tbr-00000000000000000000000000000202";
                const string importId = "tbr-00000000000000000000000000000203";

                string defVersionId;
                using (var scope = sp.CreateScope())
                {
                    var def = await scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionService>()
                        .FindWorkflowDefinitionAsync(InstantOrdinaryWorkflow.DefId, VersionOptions.Latest, default);
                    defVersionId = def!.Id;
                }

                // 1. Normal Elsa dispatch with a prefixed id (no owner row) is refused by DB and writes nothing.
                using (var scope = sp.CreateScope())
                {
                    var dispatcher = scope.ServiceProvider.GetRequiredService<IWorkflowDispatcher>();
                    await dispatcher.DispatchAsync(
                        new DispatchWorkflowDefinitionRequest(defVersionId)
                        {
                            InstanceId = dispatchId,
                            Input = new Dictionary<string, object> { ["Tag"] = "ext-dispatch" },
                        },
                        new DispatchWorkflowOptions(),
                        default);
                }
                await Task.Delay(500);

                // 2. Direct Elsa runtime start with a prefixed id (no owner row) is refused with P0410.
                using (var scope = sp.CreateScope())
                {
                    var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
                    var client = await runtime.CreateClientAsync(runtimeId, default);
                    var ex = await FluentActions.Awaiting(() => client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
                    {
                        WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(InstantOrdinaryWorkflow.DefId, VersionOptions.Latest),
                    }, default)).Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(ex.Which).Should().BeTrue();
                }

                // 3. Direct Elsa store save/import with a prefixed id (no owner row) is refused with P0410.
                using (var scope = sp.CreateScope())
                {
                    var ex = await FluentActions.Awaiting(() => scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .SaveAsync(new WorkflowInstance
                        {
                            Id = importId,
                            DefinitionId = InstantOrdinaryWorkflow.DefId,
                            DefinitionVersionId = defVersionId,
                            WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = importId, DefinitionId = InstantOrdinaryWorkflow.DefId },
                        }, default).AsTask()).Should().ThrowAsync<Exception>();
                    SeatErasureErrors.IsInstanceErased(ex.Which).Should().BeTrue();
                }

                await AssertNoInstanceRowsByIdAsync(connStr, dispatchId, runtimeId, importId);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Fan-out 40P01/40001 retryable and same-request retry succeeds with one child set ──

    [TestCase("40P01")]
    [TestCase("40001")]
    public async Task FanOut_conflict_returns_503_and_same_request_retry_succeeds_with_one_child_set(string sqlState)
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_fanout_retry", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var caller = SeatCaller("tenant-fo", "seat-fo");
                var runId = "run-fo-" + sqlState.ToLowerInvariant();
                InternalCellDirectiveResponse root;
                using (var scope = sp.CreateScope())
                {
                    var reqStart = new InternalCellStartRequest
                    {
                        RunId = runId,
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext
                        {
                            Title = "Fanout PG retry",
                            Summary = "s",
                            Labels = new() { "fanout:2" },
                            Language = "csharp",
                        },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-fo", ThreadId = "th-fo", Origin = RunOrigin.Chat },
                    };
                    root = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(reqStart, default)).Value!;
                }

                var nextReq = new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = caller,
                    ElsaInstanceId = root.ElsaInstanceId,
                    BookmarkToken = root.BookmarkToken,
                    StepSeq = 1,
                    StageId = "plan",
                    Receipt = new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
                    },
                };

                using (var scope = sp.CreateScope())
                {
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.BeforeFanOutChildCreateForTesting = idx =>
                        idx == 1
                            ? throw new PostgresException("pg conflict", "ERROR", "ERROR", sqlState)
                            : Task.CompletedTask;
                    var failed = await bridge.NextStepAsync(nextReq, default);
                    (failed.Ok, failed.StatusCode, failed.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
                }

                // Confirm failure happened mid-fan-out: exactly 1 child exists in PostgreSQL.
                string firstChildId;
                DateTimeOffset firstChildCreatedAt;
                using (var scope = sp.CreateScope())
                {
                    var midChildren = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindManyAsync(new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { root.ElsaInstanceId } }, default)).ToList();
                    midChildren.Should().ContainSingle("conflict must occur after child 1 is created and before child 2");
                    firstChildId = midChildren[0].Id;
                    firstChildCreatedAt = midChildren[0].CreatedAt;
                }

                // Retrying the exact same request after mid-fan-out conflict reuses child 1 and creates child 2.
                InternalCellDirectiveResponse retryResp;
                using (var scope = sp.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .NextStepAsync(nextReq, default);
                    res.Ok.Should().BeTrue($"retry must succeed, got {res.StatusCode} {res.Error}");
                    retryResp = res.Value!;
                }
                var children = retryResp.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
                children.Should().HaveCount(2);
                children.Should().ContainSingle(c => c.ElsaInstanceId == firstChildId, "child 1 created before conflict must be reused");

                using (var scope = sp.CreateScope())
                {
                    var persistedFirst = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = firstChildId }, default))!;
                    persistedFirst.CreatedAt.Should().Be(firstChildCreatedAt, "reused child 1 must not be recreated");
                }

                await using var conn = new NpgsqlConnection(connStr);
                await conn.OpenAsync();
                Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                        """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "ParentWorkflowInstanceId" = @p;""",
                        ("p", root.ElsaInstanceId)))
                    .Should().Be(2, "PostgreSQL must hold exactly one set of fan-out children");
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Real lock order: claim upsert held after guard trigger vs cleanup, retention, and normal save ──

    [Test]
    public async Task Real_claim_upsert_held_after_trigger_does_not_deadlock_cleanup_retention_or_save()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_lock_order", async connStr =>
        {
            var (sp, hosted, fence) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                var caller = SeatCaller("tenant-lo", "seat-lo");
                var pool = CellPool.Desktop.ToWire();

                // Seed two real runs: one for retention + save tests, one as parent for an unstarted child.
                InternalCellDirectiveResponse runRet, runParent;
                using (var scope = sp.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    runRet = (await bridge.StartAsync(StartReq("run-lo-ret", caller, "LockOrderRet", "dev-lo"), default)).Value!;
                    runParent = (await bridge.StartAsync(StartReq("run-lo-par", caller, "LockOrderPar", "dev-lo"), default)).Value!;
                }

                // Ensure claim rows already exist before testing existing-claim upsert lock order.
                var initRetLease = (await fence.AcquireAsync(runRet.ElsaInstanceId, createIfMissing: true, default))!;

                // Create a genuine unstarted Pending child row + owner + existing claim row for cleanup test.
                var childId = $"tbr-00000000000000000000000000000501";
                await seatStore.ReserveOwnerAsync(
                    childId, runParent.ElsaInstanceId, pool, caller.TenantId, caller.SeatId,
                    TimeSpan.FromSeconds(5), default, parentId: runParent.ElsaInstanceId);
                await fence.AcquireAsync(childId, createIfMissing: true, default);
                using (var scope = sp.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = childId,
                        DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                        DefinitionVersionId = "v1",
                        ParentWorkflowInstanceId = runParent.ElsaInstanceId,
                        Status = WorkflowStatus.Running,
                        SubStatus = WorkflowSubStatus.Pending,
                        CreatedAt = DateTimeOffset.UtcNow,
                        UpdatedAt = DateTimeOffset.UtcNow,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState
                        {
                            Id = childId,
                            DefinitionId = DesktopCyclePolicy.ChildWorkflowId,
                            Status = WorkflowStatus.Running,
                            SubStatus = WorkflowSubStatus.Pending,
                            Properties = new Dictionary<string, object>
                            {
                                [ElsaBrainCellBridgeService.PropTenant] = caller.TenantId,
                                [ElsaBrainCellBridgeService.PropSeat] = caller.SeatId,
                                [ElsaBrainCellBridgeService.PropPool] = pool,
                                [ElsaBrainCellBridgeService.PropParentInstance] = runParent.ElsaInstanceId,
                            },
                        },
                    }, default);
                }

                // Helper: hold a real PostgresRunClaimFence.AcquireAsync AFTER trg_tamma_guard_erased_instance
                // via trg_tamma_z_test_hold_write (BEFORE INSERT OR UPDATE), prove real row-lock contention
                // via pg_blocking_pids on the contender, then release the gate and assert ZERO deadlocks (40P01).
                async Task RunUpsertVsContenderAsync(string targetId, bool createIfMissing, long gateKey, bool expectPreLock, Func<Task> contender)
                {
                    await InstallHoldTriggerAsync(connStr, PostgresRunClaimFence.TableName, "INSERT OR UPDATE", "instance_id", targetId, gateKey);
                    await using var gateConn = new NpgsqlConnection(connStr);
                    await gateConn.OpenAsync();
                    await using var gateTx = await gateConn.BeginTransactionAsync();
                    await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_xact_lock({gateKey});", gateTx);
                    try
                    {
                        var upsertTask = Task.Run(() => fence.AcquireAsync(targetId, createIfMissing: createIfMissing, default));
                        var waiterPid = await WaitForAdvisoryLockWaiterPidAsync(connStr, gateKey, TimeSpan.FromSeconds(10));

                        var contenderTask = Task.Run(contender);
                        if (expectPreLock)
                        {
                            var blockDeadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
                            long blockedContenders = 0;
                            await using var obsConn = new NpgsqlConnection(connStr);
                            await obsConn.OpenAsync();
                            while (DateTimeOffset.UtcNow < blockDeadline && blockedContenders == 0)
                            {
                                blockedContenders = Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obsConn, """
                                    SELECT COUNT(*)
                                    FROM pg_stat_activity
                                    WHERE datname = current_database()
                                      AND @blocker = ANY(pg_blocking_pids(pid));
                                    """, ("blocker", waiterPid)));
                                if (blockedContenders == 0)
                                    await Task.Delay(25);
                            }
                            blockedContenders.Should().BeGreaterThan(0,
                                "contender must actually block on AcquireAsync's pre-locked claim row in PostgreSQL");
                            contenderTask.IsCompleted.Should().BeFalse("contender must remain blocked until AcquireAsync releases");
                        }
                        else
                        {
                            await Task.Delay(150);
                        }

                        // Release the upsert held after its guard trigger.
                        await gateTx.CommitAsync();

                        var upsertResult = await upsertTask.WaitAsync(TimeSpan.FromSeconds(10));
                        upsertResult.Should().NotBeNull();
                        await contenderTask.WaitAsync(TimeSpan.FromSeconds(10));
                    }
                    finally
                    {
                        await RemoveHoldTriggerAsync(connStr, PostgresRunClaimFence.TableName);
                    }
                }

                // 1. Real upsert held after guard trigger vs real half-started child cleanup.
                await RunUpsertVsContenderAsync(childId, createIfMissing: true, 92000511, expectPreLock: true, async () =>
                {
                    await seatStore.CleanupHalfStartedChildAsync(
                        childId, runParent.ElsaInstanceId, runParent.ElsaInstanceId,
                        DesktopCyclePolicy.ChildWorkflowId, pool, caller.TenantId, caller.SeatId,
                        TimeSpan.FromSeconds(10), default, sp);
                });

                // 2. Real upsert held after guard trigger vs real normal save (fenced EF Core update).
                await RunUpsertVsContenderAsync(runRet.ElsaInstanceId, createIfMissing: true, 92000512, expectPreLock: true, async () =>
                {
                    await using var saveConn = new NpgsqlConnection(connStr);
                    await saveConn.OpenAsync();
                    await using var saveTx = await saveConn.BeginTransactionAsync();
                    try
                    {
                        await PostgresRunClaimFence.VerifyInTransactionAsync(
                            saveConn, saveTx,
                            new[] { new RunClaimLease(runRet.ElsaInstanceId, initRetLease.Generation, CancellationToken.None, fence) },
                            default);
                        await BrainCellPostgresTests.ExecAsync(saveConn,
                            """UPDATE "Elsa"."WorkflowInstances" SET "UpdatedAt" = NOW() WHERE "Id" = @id;""",
                            saveTx, ("id", runRet.ElsaInstanceId));
                        await saveTx.CommitAsync();
                    }
                    catch (RunClaimLostException)
                    {
                        // Expected: upsert bumped generation first cleanly with zero deadlock (40P01).
                        await saveTx.RollbackAsync();
                    }
                });

                // 3. Real upsert held after guard trigger vs real retention delete.
                await RunUpsertVsContenderAsync(runRet.ElsaInstanceId, createIfMissing: true, 92000513, expectPreLock: true, async () =>
                {
                    await seatStore.DeleteInstancesByIdsAsync(
                        new[] { runRet.ElsaInstanceId }, deleteOwnerRows: true, default, sp,
                        preserveErasedOwners: true, seatBarrier: (pool, caller.TenantId, caller.SeatId));
                });

                // 4. First-time INSERT path (existing WorkflowInstances row with NO claim row yet) held on INSERT vs delete.
                InternalCellDirectiveResponse runFreshInsert;
                using (var scope = sp.CreateScope())
                {
                    runFreshInsert = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-lo-ins", caller, "LockOrderInsert", "dev-lo"), default)).Value!;
                }
                await RunUpsertVsContenderAsync(runFreshInsert.ElsaInstanceId, createIfMissing: false, 92000514, expectPreLock: false, async () =>
                {
                    await seatStore.DeleteInstancesByIdsAsync(
                        new[] { runFreshInsert.ElsaInstanceId }, deleteOwnerRows: true, default, sp,
                        preserveErasedOwners: true, seatBarrier: (pool, caller.TenantId, caller.SeatId));
                });

                // 5. Deterministic lock order on concurrent owner identifier clears with forced overlap on lower id (idA).
                var idA = "tbr-00000000000000000000000000000521";
                var idB = "tbr-00000000000000000000000000000522";
                await seatStore.ReserveOwnerAsync(idA, idA, pool, "t-ord", "s-ord", TimeSpan.FromSeconds(5), default);
                await seatStore.ReserveOwnerAsync(idB, idB, pool, "t-ord", "s-ord", TimeSpan.FromSeconds(5), default);

                await using (var holdConn = new NpgsqlConnection(connStr))
                {
                    await holdConn.OpenAsync();
                    await using var holdTx = await holdConn.BeginTransactionAsync();
                    await BrainCellPostgresTests.ExecAsync(holdConn,
                        $"""SELECT 1 FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = @id FOR UPDATE;""",
                        holdTx, ("id", idA));

                    var t1 = Task.Run(() => seatStore.ClearErasedOwnerIdentifiersAsync(new[] { idB, idA }, default));
                    var t2 = Task.Run(() => seatStore.ClearErasedOwnerIdentifiersAsync(new[] { idA, idB }, default));

                    var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(10);
                    long waitingCount = 0;
                    await using (var obsConn = new NpgsqlConnection(connStr))
                    {
                        await obsConn.OpenAsync();
                        while (DateTimeOffset.UtcNow < deadline && waitingCount < 2)
                        {
                            waitingCount = Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obsConn, $"""
                                SELECT COUNT(*)
                                FROM pg_stat_activity
                                WHERE datname = current_database()
                                  AND wait_event_type = 'Lock'
                                  AND query LIKE '%{PostgresSeatErasureStore.OwnersTableName}%';
                                """));
                            if (waitingCount < 2) await Task.Delay(30);
                        }
                    }
                    waitingCount.Should().BeGreaterOrEqualTo(2, "both reversed-order ClearErasedOwnerIdentifiersAsync calls must block on idA simultaneously");
                    t1.IsCompleted.Should().BeFalse();
                    t2.IsCompleted.Should().BeFalse();

                    await holdTx.CommitAsync();
                    await Task.WhenAll(t1, t2).WaitAsync(TimeSpan.FromSeconds(10));
                }

                await using (var verifyConn = new NpgsqlConnection(connStr))
                {
                    await verifyConn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(verifyConn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE instance_id = ANY(@ids) AND (tenant_id IS NOT NULL OR seat_id IS NOT NULL);""",
                            ("ids", new[] { idA, idB })))
                        .Should().Be(0, "both owner rows must have identifiers cleared cleanly with zero deadlocks");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Half-started child cleanup leaves unreadable/corrupt or started child alone; cleans Pending child ──

    [Test]
    public async Task Half_started_child_cleanup_requires_positive_proof_and_leaves_unreadable_state_alone()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_child_proof", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                var caller = SeatCaller("tenant-cp", "seat-cp");
                var pool = CellPool.Desktop.ToWire();

                InternalCellDirectiveResponse parent;
                using (var scope = sp.CreateScope())
                {
                    parent = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq("run-cp-parent", caller, "ChildProofParent", "dev-cp"), default)).Value!;
                }

                // Corrupt/unreadable child row: CleanupHalfStartedChildAsync must refuse and leave it untouched.
                const string corruptChildId = "tbr-00000000000000000000000000000601";
                await seatStore.ReserveOwnerAsync(
                    corruptChildId, parent.ElsaInstanceId, pool, caller.TenantId, caller.SeatId,
                    TimeSpan.FromSeconds(5), default, parentId: parent.ElsaInstanceId);
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    var tpl = (string)(await BrainCellPostgresTests.ScalarAsync(conn,
                        """SELECT to_jsonb(t)::text FROM "Elsa"."WorkflowInstances" t WHERE t."Id" = @id LIMIT 1;""",
                        ("id", parent.ElsaInstanceId)))!;
                    await BrainCellPostgresTests.ExecAsync(conn, """
                        INSERT INTO "Elsa"."WorkflowInstances"
                        SELECT (jsonb_populate_record(NULL::"Elsa"."WorkflowInstances", @tpl::jsonb || jsonb_build_object(
                            'Id', @id,
                            'ParentWorkflowInstanceId', @parentId,
                            'DefinitionId', @defId,
                            'Status', 'Running',
                            'SubStatus', 'Pending',
                            'Data', '{corrupt-not-json',
                            'DataCompressionAlgorithm', NULL::text
                        ))).*;
                        """, ("tpl", tpl), ("id", corruptChildId), ("parentId", parent.ElsaInstanceId),
                        ("defId", DesktopCyclePolicy.ChildWorkflowId));
                }

                await FluentActions.Awaiting(() => seatStore.CleanupHalfStartedChildAsync(
                        corruptChildId, parent.ElsaInstanceId, parent.ElsaInstanceId,
                        DesktopCyclePolicy.ChildWorkflowId, pool, caller.TenantId, caller.SeatId,
                        TimeSpan.FromSeconds(5), default, sp))
                    .Should().ThrowAsync<SeatOwnerConflictException>("unreadable child state must be left alone");

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id;""", ("id", corruptChildId)))
                        .Should().Be(1, "corrupt/unreadable child row must remain untouched");
                }

                // Half-started child cleanup takes the child's own advisory lock (parent -> child order).
                var fanRunId = "run-cp-childlock";
                InternalCellDirectiveResponse fanRoot;
                using (var scope = sp.CreateScope())
                {
                    var reqStart = new InternalCellStartRequest
                    {
                        RunId = fanRunId,
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext
                        {
                            Title = "ChildLockProof",
                            Summary = "s",
                            Labels = new() { "fanout:2" },
                            Language = "csharp",
                        },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-cp", ThreadId = "th-cp-cl", Origin = RunOrigin.Chat },
                    };
                    fanRoot = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(reqStart, default)).Value!;
                }

                var fanNextReq = new InternalCellNextStepRequest
                {
                    RunId = fanRunId,
                    Caller = caller,
                    ElsaInstanceId = fanRoot.ElsaInstanceId,
                    BookmarkToken = fanRoot.BookmarkToken,
                    StepSeq = 1,
                    StageId = "plan",
                    Receipt = new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
                    },
                };

                // Park parent at SpawnRequest with 2 spawned children, then reset ONLY one child to unstarted Pending
                // and verify the sibling survives untouched.
                using (var scope = sp.CreateScope())
                {
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.BeforeFanOutResumeForTesting = () => throw new PostgresException("pause", "ERROR", "ERROR", "40P01");
                    var paused = await bridge.NextStepAsync(fanNextReq, default);
                    (paused.Ok, paused.StatusCode).Should().Be((false, 503));
                }

                string spawnedChildId;
                string siblingChildId;
                DateTimeOffset siblingCreatedAt;
                string siblingBookmarkBefore;
                using (var scope = sp.CreateScope())
                {
                    var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
                    var allSpawned = (await instStore.FindManyAsync(
                        new WorkflowInstanceFilter { ParentWorkflowInstanceIds = new[] { fanRoot.ElsaInstanceId } }, default))
                        .OrderBy(i => i.Id, StringComparer.Ordinal)
                        .ToList();
                    allSpawned.Should().HaveCount(2);
                    var existingChild = allSpawned[0];
                    var siblingChild = allSpawned[1];
                    spawnedChildId = existingChild.Id;
                    siblingChildId = siblingChild.Id;
                    siblingCreatedAt = siblingChild.CreatedAt;
                    siblingBookmarkBefore = (await bmStore.FindManyAsync(
                        new BookmarkFilter { WorkflowInstanceId = siblingChildId }, default)).Single().Id;

                    // Replace existingChild with a genuinely unstarted Pending child built through the REAL
                    // ChildRequestOf -> CreateInstanceAsync creation path (without filtering properties against
                    // InitialChildProperties, so any missing property in InitialChildProperties fails this test).
                    var parentInst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = fanRoot.ElsaInstanceId }, default))!;
                    var parentDir = DesktopStepMailbox.Read(
                        ElsaBrainCellBridgeService.PropString(parentInst.WorkflowState, DesktopStepMailbox.DirectiveProperty))!;
                    var childReq = parentDir.ChildRequests![0];
                    var childDefId = ElsaBrainCellBridgeService.ChildWorkflows[childReq.WorkflowId];
                    var bridgeForReq = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var realCreateAndRun = bridgeForReq.BuildChildRequestForTesting(parentInst.WorkflowState, childReq, childDefId);

                    await instStore.DeleteAsync(new WorkflowInstanceFilter { Id = spawnedChildId }, default);
                    await bmStore.DeleteAsync(new BookmarkFilter { WorkflowInstanceId = spawnedChildId }, default);

                    var runtime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
                    var childClient = await runtime.CreateClientAsync(spawnedChildId, default);
                    await childClient.CreateInstanceAsync(new CreateWorkflowInstanceRequest
                    {
                        WorkflowDefinitionHandle = realCreateAndRun.WorkflowDefinitionHandle,
                        ParentId = realCreateAndRun.ParentId,
                        CorrelationId = realCreateAndRun.CorrelationId,
                        Input = realCreateAndRun.Input,
                        Properties = realCreateAndRun.Properties,
                    }, default);
                }

                // Hold the child's own advisory lock on a separate connection: retry must NOT delete behind our back.
                var childLockKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(
                    WorkflowInstanceLock.KeyForInstance(spawnedChildId));
                await using (var holdConn = new NpgsqlConnection(connStr))
                {
                    await holdConn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(holdConn, "SELECT pg_advisory_lock(@k);", ("k", childLockKey));
                    try
                    {
                        using var scope = sp.CreateScope();
                        var scopedSp = scope.ServiceProvider;
                        var shortLockBridge = new ElsaBrainCellBridgeService(
                            scopedSp.GetRequiredService<IWorkflowRuntime>(),
                            scopedSp.GetRequiredService<IBookmarkStore>(),
                            scopedSp.GetRequiredService<IWorkflowInstanceStore>(),
                            scopedSp.GetRequiredService<IWorkflowDefinitionStore>(),
                            scopedSp.GetRequiredService<BrainFlowStoreState>(),
                            scopedSp.GetRequiredService<BrainCellOptions>(),
                            scopedSp.GetRequiredService<BrainCellInstanceLocks>(),
                            NullLogger<ElsaBrainCellBridgeService>.Instance,
                            distributedLocks: scopedSp.GetRequiredService<IDistributedLockProvider>(),
                            lockingOptions: Microsoft.Extensions.Options.Options.Create(
                                new Elsa.Common.DistributedHosting.DistributedLockingOptions { LockAcquisitionTimeout = TimeSpan.FromMilliseconds(300) }),
                            runClaimFence: scopedSp.GetRequiredService<IRunClaimFence>(),
                            seatErasureStore: seatStore,
                            services: scopedSp);
                        var busyRes = await shortLockBridge.NextStepAsync(fanNextReq, default);
                        (busyRes.Ok, busyRes.StatusCode, busyRes.Error).Should().Be((false, 503, "instance_unavailable"));

                        // Child row is still untouched because cleanup could not acquire the child's lock.
                        Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(holdConn,
                                """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id;""", ("id", spawnedChildId)))
                            .Should().Be(1);
                    }
                    finally
                    {
                        await BrainCellPostgresTests.ExecAsync(holdConn, "SELECT pg_advisory_unlock(@k);", ("k", childLockKey));
                    }
                }

                // Once the child's lock is released, the same retry acquires it, cleans the unstarted child,
                // recreates it, and keeps the sibling untouched.
                using (var scope = sp.CreateScope())
                {
                    var okRes = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .NextStepAsync(fanNextReq, default);
                    okRes.Ok.Should().BeTrue($"retry after child lock release must succeed, got {okRes.StatusCode} {okRes.Error}");
                    var returned = okRes.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
                        .Subject.Body.Children;
                    returned.Should().HaveCount(2);
                    returned.Should().ContainSingle(c => c.ElsaInstanceId == spawnedChildId);
                    var sibDto = returned.Should().ContainSingle(c => c.ElsaInstanceId == siblingChildId).Subject;
                    sibDto.BookmarkToken.Should().Be(siblingBookmarkBefore, "sibling child must keep its original bookmark");

                    var sibAfter = (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .FindAsync(new WorkflowInstanceFilter { Id = siblingChildId }, default))!;
                    sibAfter.CreatedAt.Should().Be(siblingCreatedAt, "sibling child must survive untouched");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── START fail-closed on disabled triggers + latency measurement with triggers on ──

    [Test]
    public async Task Start_refuses_when_triggers_disabled_and_measures_latency_with_triggers_on()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_start_latency", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var caller = SeatCaller("tenant-lat", "seat-lat");
                var seatStore = sp.GetRequiredService<ISeatErasureStore>();
                const int warmup = 5;
                const int samples = 25;

                async Task SetTriggersAsync(bool enable)
                {
                    var verb = enable ? "ENABLE" : "DISABLE";
                    await using var conn = new NpgsqlConnection(connStr);
                    await conn.OpenAsync();
                    foreach (var table in PostgresSeatErasureStore.GuardedTables)
                        await BrainCellPostgresTests.ExecAsync(conn,
                            $"""ALTER TABLE "Elsa"."{table}" {verb} TRIGGER {PostgresSeatErasureStore.GuardTriggerName};""");
                }

                try
                {
                    // Disabling triggers must cause StartAsync to fail closed with 503 seat_busy.
                    await SetTriggersAsync(enable: false);
                    using (var scope = sp.CreateScope())
                    {
                        var refused = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                            .StartAsync(StartReq("no-trg-refused", caller, "Disabled", "dev-lat"), default);
                        refused.Ok.Should().BeFalse();
                        refused.StatusCode.Should().Be(503);
                        refused.Error.Should().Be(BrainCellSeatEraser.BusyError);
                    }

                    // Re-enable triggers via startup EnsureSchemaAsync and measure latency with all 7 triggers active.
                    await seatStore.EnsureSchemaAsync();
                    (await seatStore.VerifyTriggersEnabledAsync()).Should().BeTrue();

                    for (var i = 0; i < warmup; i++)
                    {
                        using var scope = sp.CreateScope();
                        (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                            .StartAsync(StartReq($"with-trg-w-{i}", caller, "Warmup", "dev-lat"), default)).Ok.Should().BeTrue();
                    }

                    var times = new List<double>(samples);
                    for (var i = 0; i < samples; i++)
                    {
                        var sw = Stopwatch.StartNew();
                        using var scope = sp.CreateScope();
                        (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                            .StartAsync(StartReq($"with-trg-s-{i}", caller, "Sample", "dev-lat"), default)).Ok.Should().BeTrue();
                        sw.Stop();
                        times.Add(sw.Elapsed.TotalMilliseconds);
                    }
                    times.Sort();
                    var median = times[times.Count / 2];
                    var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];

                    TestContext.Progress.WriteLine(
                        $"[start-latency] samples={samples} with_triggers_median_ms={median:0.00} with_triggers_p95_ms={p95:0.00}");
                }
                finally
                {
                    await SetTriggersAsync(enable: true);
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Fresh root & fresh child without manual claims recover after bookmark delete and advance once ──

    [Test]
    public async Task Fresh_root_and_child_advance_once_after_interrupted_resume()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_fresh_claim", async connStr =>
        {
            var (sp1, hosted1, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, resumeUnclaimed: false);
            var (sp2, hosted2, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, resumeUnclaimed: false);
            try
            {
                var caller = SeatCaller("tenant-fc", "seat-fc");
                const string runId = "run-fresh-claim-1";

                InternalCellDirectiveResponse root;
                using (var scope = sp1.CreateScope())
                {
                    var startReq = new InternalCellStartRequest
                    {
                        RunId = runId,
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = "Fresh claim root & child", Summary = "s", Labels = new() { "tamma:chore", "fanout:2" }, Language = "csharp" },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-fc", ThreadId = "th-fc", Origin = RunOrigin.Chat },
                    };
                    root = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(startReq, default)).Value!;
                }

                // Fresh root acquires its durable claim row at start time with no pending claimed bookmark yet.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresRunClaimFence.TableName}" WHERE instance_id = @id AND claimed_bookmark_id IS NULL;""",
                            ("id", root.ElsaInstanceId)))
                        .Should().Be(1, "fresh root starts with its initial durable claim row and no pending receipt");
                }

                var rootNext = new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = caller,
                    ElsaInstanceId = root.ElsaInstanceId,
                    BookmarkToken = root.BookmarkToken,
                    StepSeq = 1,
                    StageId = "plan",
                    Receipt = new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded,
                        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
                    },
                };

                // First request stops immediately after taking the root's bookmark before saving state.
                using (var scope = sp1.CreateScope())
                {
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("simulated cell kill after root bookmark delete");
                    await FluentActions.Awaiting(() => bridge.NextStepAsync(rootNext, default))
                        .Should().ThrowAsync<InvalidOperationException>();
                }

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "Id" = @bm;""", ("bm", root.BookmarkToken)))
                        .Should().Be(0, "root bookmark was deleted before simulated kill");
                    var claimedBm = (string?)await BrainCellPostgresTests.ScalarAsync(conn,
                        $"""SELECT claimed_bookmark_id FROM "Elsa"."{PostgresRunClaimFence.TableName}" WHERE instance_id = @id;""",
                        ("id", root.ElsaInstanceId));
                    claimedBm.Should().Be(root.BookmarkToken, "AcquireAsync must create the claim row for an existing fresh root and record the claimed bookmark");
                }

                // Recovery request on second host recovers with ResumeUnclaimed=false and advances the fresh root exactly once to SpawnSubWorkflows.
                InternalCellDirectiveResponse spawned;
                using (var scope = sp2.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .NextStepAsync(rootNext, default);
                    res.Ok.Should().BeTrue($"recovery request must recover fresh root without bookmark_claimed, got {res.StatusCode} {res.Error}");
                    spawned = res.Value!;
                }
                var children = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
                children.Should().HaveCount(2);

                using (var scope = sp2.CreateScope())
                {
                    var dup = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .NextStepAsync(rootNext, default);
                    (dup.Ok, dup.StatusCode, dup.Error).Should().Be((false, 409, "stale_bookmark"));
                }

                // Fresh child also acquires its durable claim row at spawn time with no pending claimed bookmark yet.
                var child0 = children[0];
                child0.WorkflowId.Should().Be(DesktopCyclePolicy.ChildWorkflowId);
                child0.Step.StageId.Should().Be("implement");
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresRunClaimFence.TableName}" WHERE instance_id = @id AND claimed_bookmark_id IS NULL;""",
                            ("id", child0.ElsaInstanceId)))
                        .Should().Be(1, "fresh child starts with its initial durable claim row and no pending receipt");
                }

                var childNext = new InternalCellNextStepRequest
                {
                    RunId = runId,
                    Caller = caller,
                    ElsaInstanceId = child0.ElsaInstanceId,
                    BookmarkToken = child0.BookmarkToken,
                    StepSeq = 1,
                    StageId = "implement",
                    Receipt = rootNext.Receipt,
                };

                // First request stops immediately after taking the fresh child's bookmark before saving state.
                using (var scope = sp1.CreateScope())
                {
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("simulated cell kill after child bookmark delete");
                    await FluentActions.Awaiting(() => bridge.NextStepAsync(childNext, default))
                        .Should().ThrowAsync<InvalidOperationException>();
                }

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."Bookmarks" WHERE "Id" = @bm;""", ("bm", child0.BookmarkToken)))
                        .Should().Be(0, "child bookmark was deleted before simulated kill");
                    var claimedChildBm = (string?)await BrainCellPostgresTests.ScalarAsync(conn,
                        $"""SELECT claimed_bookmark_id FROM "Elsa"."{PostgresRunClaimFence.TableName}" WHERE instance_id = @id;""",
                        ("id", child0.ElsaInstanceId));
                    claimedChildBm.Should().Be(child0.BookmarkToken, "AcquireAsync must create the claim row for an existing fresh child and record the claimed bookmark");
                }

                // Recovery request on second host recovers the fresh child and advances it exactly once to verify.
                using (var scope = sp2.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .NextStepAsync(childNext, default);
                    res.Ok.Should().BeTrue($"recovery request must recover fresh child without bookmark_claimed, got {res.StatusCode} {res.Error}");
                    res.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                        .Subject.Step.StageId.Should().Be("verify");

                    var dupChild = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .NextStepAsync(childNext, default);
                    (dupChild.Ok, dupChild.StatusCode, dupChild.Error).Should().Be((false, 409, "stale_bookmark"));
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp2, hosted2);
                await BrainCellPostgresTests.StopPgHostAsync(sp1, hosted1);
            }
        });
    }

    // ── CountUnownedBrainRowsAsync statement timeout answers 503 seat_busy, never erased ──

    [Test]
    public async Task CountUnownedBrainRows_timeout_returns_503_seat_busy_and_never_erased()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_unowned_to", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var seatStore = (PostgresSeatErasureStore)sp.GetRequiredService<ISeatErasureStore>();
                var eraser = new BrainCellSeatEraser(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<BrainCellOptions>(),
                    NullLogger<BrainCellSeatEraser>.Instance,
                    seatStore);
                var caller = SeatCaller("tenant-to", "seat-to");

                // Hold an ACCESS EXCLUSIVE lock on WorkflowInstances so CountUnownedBrainRowsAsync
                // (for a seat with 0 runs, where steps (d)-(e) have no batches) hits statement_timeout (57014).
                seatStore.UnownedScanTimeout = TimeSpan.FromMilliseconds(50);
                try
                {
                    await using (var lockConn = new NpgsqlConnection(connStr))
                    {
                        await lockConn.OpenAsync();
                        await using var lockTx = await lockConn.BeginTransactionAsync();
                        await BrainCellPostgresTests.ExecAsync(lockConn,
                            """LOCK TABLE "Elsa"."WorkflowInstances" IN ACCESS EXCLUSIVE MODE;""", lockTx);

                        // Directly prove PostgreSQL's own statement_timeout (SQLSTATE 57014), not client cancellation.
                        var ex = (await FluentActions.Awaiting(() => seatStore.CountUnownedBrainRowsAsync(100, default))
                            .Should().ThrowAsync<SeatBusyException>()).Which;
                        var pgEx = ex.InnerException.Should().BeOfType<PostgresException>(
                            "CountUnownedBrainRowsAsync must hit PostgreSQL's own SET LOCAL statement_timeout").Subject;
                        pgEx.SqlState.Should().Be("57014", "SQLSTATE 57014 = query_canceled from PostgreSQL statement_timeout");

                        var timedOut = await eraser.EraseAsync(caller, default);
                        (timedOut.Ok, timedOut.StatusCode, timedOut.Error)
                            .Should().Be((false, 503, BrainCellSeatEraser.BusyError),
                                "hitting statement_timeout during unowned scan must answer 503 seat_busy, never erased");

                        await lockTx.RollbackAsync();
                    }
                }
                finally
                {
                    seatStore.UnownedScanTimeout = TimeSpan.FromSeconds(3);
                }

                // After lock release and normal timeout, repeat succeeds cleanly.
                var ok = await eraser.EraseAsync(caller, default);
                ok.Ok.Should().BeTrue($"{ok.StatusCode} {ok.Error}");
                ok.Value!.Erased.Should().BeTrue();
                ok.Value.Deleted.Should().Be(0);
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Interrupted SpawnRequest: stop before spawn & kill during first child bookmark save recover via /continue ──

    [Test]
    public async Task SpawnRequest_interrupted_before_spawn_or_during_first_child_bookmark_save_recovers_via_continue()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_spawn_rec", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop, resumeUnclaimed: false);
            try
            {
                var caller = SeatCaller("tenant-sr", "seat-sr");
                var docReceipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "ok" } },
                };

                // (a) Kill/stop between saving SpawnRequest and spawning children -> /continue produces one child set.
                const string runIdA = "run-sr-before-spawn";
                InternalCellDirectiveResponse rootA;
                using (var scope = sp.CreateScope())
                {
                    rootA = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
                    {
                        RunId = runIdA,
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = "Stop before spawn", Summary = "s", Labels = new() { "fanout:2" }, Language = "csharp" },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-sr", ThreadId = "th-sr-a", Origin = RunOrigin.Chat },
                    }, default)).Value!;
                }

                using (var scope = sp.CreateScope())
                {
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    bridge.BeforeFanOutChildCreateForTesting = idx =>
                        idx == 0
                            ? throw new PostgresException("stop before child 0", "ERROR", "ERROR", "40P01")
                            : Task.CompletedTask;
                    var stopped = await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = runIdA, Caller = caller, ElsaInstanceId = rootA.ElsaInstanceId,
                        BookmarkToken = rootA.BookmarkToken, StepSeq = 1, StageId = "plan", Receipt = docReceipt,
                    }, default);
                    (stopped.Ok, stopped.StatusCode, stopped.Error).Should().Be((false, 503, BrainCellSeatEraser.BusyError));
                }

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "ParentWorkflowInstanceId" = @p;""",
                            ("p", rootA.ElsaInstanceId)))
                        .Should().Be(0, "parent stopped after saving SpawnRequest and before any child was created");
                }

                InternalCellDirectiveResponse contA;
                using (var scope = sp.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(
                        new InternalCellContinueRequest { RunId = runIdA, Caller = caller, ElsaInstanceId = rootA.ElsaInstanceId }, default);
                    res.Ok.Should().BeTrue($"/continue must finish saved SpawnRequest, got {res.StatusCode} {res.Error}");
                    contA = res.Value!;
                }
                var childrenA = contA.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
                childrenA.Should().HaveCount(2);

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "ParentWorkflowInstanceId" = @p;""",
                            ("p", rootA.ElsaInstanceId)))
                        .Should().Be(2, "/continue must produce exactly one child set");
                }

                // (b) Kill during the first save of a child's bookmark -> parent recovers via /continue and goes on afterwards.
                const string runIdB = "run-sr-child-bm-kill";
                InternalCellDirectiveResponse rootB;
                using (var scope = sp.CreateScope())
                {
                    rootB = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
                    {
                        RunId = runIdB,
                        Caller = caller,
                        WorkflowId = DesktopCyclePolicy.RootWorkflowId,
                        Issue = new IssueContext { Title = "Kill during child bookmark save", Summary = "s", Labels = new() { "tamma:chore", "fanout:2" }, Language = "csharp" },
                        ProtocolVersion = "v2",
                        RunContext = new RunContext { DeviceId = "dev-sr", ThreadId = "th-sr-b", Origin = RunOrigin.Chat },
                    }, default)).Value!;
                }

                const long bmGateKey = 92000901;
                await using (var setupConn = new NpgsqlConnection(connStr))
                {
                    await setupConn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(setupConn, $"""
                        CREATE OR REPLACE FUNCTION "Elsa".tamma_test_hold_child_bm() RETURNS trigger AS $$
                        BEGIN
                            IF NEW."WorkflowInstanceId" <> '{rootB.ElsaInstanceId.Replace("'", "''")}'
                               AND NEW."WorkflowInstanceId" LIKE '{SeatErasureKeys.BrainInstanceIdPrefix}%' THEN
                                PERFORM pg_advisory_xact_lock({bmGateKey});
                            END IF;
                            RETURN NEW;
                        END;
                        $$ LANGUAGE plpgsql;

                        DROP TRIGGER IF EXISTS trg_tamma_z_test_hold_child_bm ON "Elsa"."Bookmarks";
                        CREATE TRIGGER trg_tamma_z_test_hold_child_bm
                        BEFORE INSERT ON "Elsa"."Bookmarks"
                        FOR EACH ROW EXECUTE FUNCTION "Elsa".tamma_test_hold_child_bm();
                        """);
                }

                try
                {
                    await using var gateConn = new NpgsqlConnection(connStr);
                    await gateConn.OpenAsync();
                    await using var gateTx = await gateConn.BeginTransactionAsync();
                    await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_xact_lock({bmGateKey});", gateTx);

                    var inflight = Task.Run(async () =>
                    {
                        using var scope = sp.CreateScope();
                        try
                        {
                            await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(
                                new InternalCellNextStepRequest
                                {
                                    RunId = runIdB, Caller = caller, ElsaInstanceId = rootB.ElsaInstanceId,
                                    BookmarkToken = rootB.BookmarkToken, StepSeq = 1, StageId = "plan", Receipt = docReceipt,
                                }, default);
                        }
                        catch
                        {
                            // Expected: terminated backend interrupts the in-flight bookmark save.
                        }
                    });

                    var waiterPid = await WaitForAdvisoryLockWaiterPidAsync(connStr, bmGateKey, TimeSpan.FromSeconds(15));
                    await using (var killConn = new NpgsqlConnection(connStr))
                    {
                        await killConn.OpenAsync();
                        await BrainCellPostgresTests.ExecAsync(killConn, "SELECT pg_terminate_backend(@pid);", ("pid", waiterPid));
                    }

                    await gateTx.RollbackAsync();
                    await inflight.WaitAsync(TimeSpan.FromSeconds(15));
                }
                finally
                {
                    await using var dropConn = new NpgsqlConnection(connStr);
                    await dropConn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(dropConn, """
                        DROP TRIGGER IF EXISTS trg_tamma_z_test_hold_child_bm ON "Elsa"."Bookmarks";
                        DROP FUNCTION IF EXISTS "Elsa".tamma_test_hold_child_bm();
                        """);
                }

                // Parent recovers cleanly via /continue, spawns 2 live children, and advances after both children finish.
                InternalCellDirectiveResponse contB;
                using (var scope = sp.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(
                        new InternalCellContinueRequest { RunId = runIdB, Caller = caller, ElsaInstanceId = rootB.ElsaInstanceId }, default);
                    res.Ok.Should().BeTrue($"/continue after child bookmark kill must succeed, got {res.StatusCode} {res.Error}");
                    contB = res.Value!;
                }
                var childrenB = contB.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
                childrenB.Should().HaveCount(2);

                // Verify PostgreSQL holds exactly 2 children (no leftover of the cut first child) and each child's
                // /continue stage & bookmark token matches its stored WorkflowState directive and Bookmarks row.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "ParentWorkflowInstanceId" = @p;""",
                            ("p", rootB.ElsaInstanceId)))
                        .Should().Be(2, "exactly two children must exist with no leftover from the interrupted bookmark save");
                }
                using (var scope = sp.CreateScope())
                {
                    var instStore = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                    var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
                    foreach (var ch in childrenB)
                    {
                        ch.WorkflowId.Should().Be(DesktopCyclePolicy.ChildWorkflowId);
                        ch.Step.StageId.Should().Be("implement");
                        var storedInst = (await instStore.FindAsync(new WorkflowInstanceFilter { Id = ch.ElsaInstanceId }, default))!;
                        storedInst.Should().NotBeNull();
                        var storedDir = DesktopStepMailbox.Read(ElsaBrainCellBridgeService.PropString(storedInst.WorkflowState, DesktopStepMailbox.DirectiveProperty))!;
                        storedDir.Kind.Should().Be(DesktopDirectiveKinds.Execute);
                        storedDir.StageId.Should().Be(ch.Step.StageId);
                        storedDir.BookmarkId.Should().Be(ch.BookmarkToken);

                        var storedBms = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = ch.ElsaInstanceId }, default)).ToList();
                        storedBms.Should().ContainSingle().Which.Id.Should().Be(ch.BookmarkToken);
                    }
                }

                var verifiedReceipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    Documents = docReceipt.Documents,
                    TestsPassed = true,
                    LintPassed = true,
                };
                var childResults = new List<InternalChildResult>();
                foreach (var ch in childrenB)
                {
                    using var scope = sp.CreateScope();
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var atVerify = await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = runIdB, Caller = caller, ElsaInstanceId = ch.ElsaInstanceId,
                        BookmarkToken = ch.BookmarkToken, StepSeq = 1, StageId = "implement", Receipt = docReceipt,
                    }, default);
                    atVerify.Ok.Should().BeTrue($"{atVerify.StatusCode} {atVerify.Error}");
                    var chDone = await bridge.NextStepAsync(new InternalCellNextStepRequest
                    {
                        RunId = runIdB, Caller = caller, ElsaInstanceId = ch.ElsaInstanceId,
                        BookmarkToken = atVerify.Value!.BookmarkToken, StepSeq = 2, StageId = "verify", Receipt = verifiedReceipt,
                    }, default);
                    chDone.Ok.Should().BeTrue($"{chDone.StatusCode} {chDone.Error}");
                    chDone.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
                    childResults.Add(new InternalChildResult { ElsaInstanceId = ch.ElsaInstanceId, Outcome = ChildOutcome.Completed });
                }

                using (var scope = sp.CreateScope())
                {
                    var afterFanIn = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(
                        new InternalCellNextStepRequest
                        {
                            RunId = runIdB, Caller = caller, ElsaInstanceId = rootB.ElsaInstanceId,
                            BookmarkToken = contB.BookmarkToken, StepSeq = 2, StageId = "implement",
                            Receipt = docReceipt, Children = childResults,
                        }, default);
                    afterFanIn.Ok.Should().BeTrue($"parent must advance after children finish, got {afterFanIn.StatusCode} {afterFanIn.Error}");
                    afterFanIn.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>()
                        .Subject.Step.StageId.Should().Be("verify");
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Interrupted child creation before WorkflowInstances save: /continue prunes leftover bookmark ──

    [Test]
    public async Task Interrupted_child_creation_before_instance_save_prunes_leftover_bookmark_on_continue()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_kill_child_cont", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            var markerChild = Path.Combine(Path.GetTempPath(), $"tamma-se-kill-child-cont-{Guid.NewGuid():N}.txt");
            try
            {
                const string tenantId = "tenant-kcc";
                const string seatId = "seat-kcc";
                const string runId = "run-kcc-1";
                var caller = SeatCaller(tenantId, seatId);

                InternalCellDirectiveResponse parentStart;
                using (var scope = sp.CreateScope())
                {
                    parentStart = (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                        .StartAsync(StartReq(runId, caller, "KillChildContinue", "dev-kcc", ["tamma:chore", "fanout:2"]), default)).Value!;
                }

                string killedChildId;
                using (var worker = BrainCellPostgresTests.StartWorkerProcess(
                    connStr, "seat-erase-kill-child",
                    $"{tenantId}|{seatId}|{runId}|{parentStart.ElsaInstanceId}|{parentStart.BookmarkToken}|{markerChild}"))
                {
                    try
                    {
                        await BrainCellPostgresTests.WaitForFileAsync(markerChild, worker, TimeSpan.FromSeconds(45));
                        killedChildId = (await File.ReadAllTextAsync(markerChild)).Trim();
                    }
                    finally
                    {
                        if (!worker.HasExited) worker.Kill(entireProcessTree: true);
                        await worker.WaitForExitAsync();
                    }
                }
                killedChildId.Should().NotBeNullOrWhiteSpace();

                string leftoverBmId;
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            """SELECT COUNT(*) FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id;""", ("id", killedChildId)))
                        .Should().Be(0, "child process was killed before WorkflowInstances saved");
                    leftoverBmId = (string)(await BrainCellPostgresTests.ScalarAsync(conn,
                        """SELECT "Id" FROM "Elsa"."Bookmarks" WHERE "WorkflowInstanceId" = @id;""", ("id", killedChildId)))!;
                    leftoverBmId.Should().NotBeNullOrWhiteSpace("Elsa committed the child's bookmark before SIGKILL");
                }

                // Recover via /continue instead of erase: child is recreated and leftover bookmark must be pruned BEFORE any child advances.
                InternalCellDirectiveResponse cont;
                using (var scope = sp.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().ContinueAsync(
                        new InternalCellContinueRequest { RunId = runId, Caller = caller, ElsaInstanceId = parentStart.ElsaInstanceId }, default);
                    res.Ok.Should().BeTrue($"/continue must recover interrupted child creation, got {res.StatusCode} {res.Error}");
                    cont = res.Value!;
                }

                var children = cont.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
                children.Should().HaveCount(2);
                children.Should().ContainSingle(c => c.ElsaInstanceId == killedChildId);

                using (var scope = sp.CreateScope())
                {
                    var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
                    foreach (var ch in children)
                    {
                        var bms = (await bmStore.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = ch.ElsaInstanceId }, default)).ToList();
                        bms.Should().ContainSingle($"child {ch.ElsaInstanceId} must have exactly one bookmark before advancing")
                            .Which.Id.Should().Be(ch.BookmarkToken, "child's sole bookmark must match its directive");
                        if (ch.ElsaInstanceId == killedChildId)
                            bms[0].Id.Should().NotBe(leftoverBmId, "leftover pre-kill bookmark must be removed");
                    }
                }
            }
            finally
            {
                try { if (File.Exists(markerChild)) File.Delete(markerChild); } catch { }
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    [Test]
    public async Task Trigger_probe_connection_error_keeps_healthy_and_maintenance_recovers_missing_guards_without_probe()
    {
        var adminConnStr = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConnStr, "se_trigger_probe", async connStr =>
        {
            var baseBuilder = new NpgsqlConnectionStringBuilder(connStr);
            await using var proxy = new ToggleableTcpProxy(baseBuilder.Host ?? "127.0.0.1", baseBuilder.Port);
            var proxyBuilder = new NpgsqlConnectionStringBuilder(connStr)
            {
                Host = "127.0.0.1",
                Port = proxy.Port,
                Pooling = false,
                Timeout = 2,
            };
            var proxyConnStr = proxyBuilder.ConnectionString;

            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var clock = new ManualMaintenanceTimeProvider(new DateTimeOffset(2026, 12, 26, 12, 0, 0, TimeSpan.Zero));
                var store = new PostgresSeatErasureStore(proxyConnStr, time: clock);

                // Before first positive verification, a connection error leaves the store not-ready.
                proxy.RejectConnections = true;
                (await store.VerifyTriggersEnabledAsync(default)).Should().BeFalse();
                store.IsReady.Should().BeFalse();
                store.TriggersHealthy.Should().BeFalse();

                // Normal startup verifies guards positively.
                proxy.RejectConnections = false;
                await store.EnsureSchemaAsync(default);
                store.IsReady.Should().BeTrue();
                store.TriggersHealthy.Should().BeTrue();

                // Part 1: healthy -> connection error during probe -> TriggersHealthy stays true and calls still work.
                proxy.RejectConnections = true;
                (await store.VerifyTriggersEnabledAsync(default)).Should().BeFalse("probe failed due to connection error");
                store.TriggersHealthy.Should().BeTrue(
                    "transient connection error during a trigger probe must leave _triggersHealthy true");

                proxy.RejectConnections = false;
                (await store.IsSeatErasedAsync(CellPool.Desktop.ToWire(), "tenant-n5", "seat-n5", default))
                    .Should().BeFalse("normal calls must still work without another probe after a connection blip");

                // Part 2: while healthy, disabling a guard trigger is noticed automatically within a minute
                // by the maintenance loop (no probe or start), calls fail with 503, and re-enabling recovers
                // automatically within the short unhealthy recheck interval.
                var maintenance = new BrainCellSeatErasureMaintenanceService(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<BrainCellOptions>(),
                    store,
                    clock,
                    NullLogger<BrainCellSeatErasureMaintenanceService>.Instance);
                await maintenance.StartAsync(default);
                try
                {
                    await using (var adminConn = new NpgsqlConnection(connStr))
                    {
                        await adminConn.OpenAsync();
                        await BrainCellPostgresTests.ExecAsync(adminConn,
                            $"""ALTER TABLE "Elsa"."Bookmarks" DISABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};""");
                    }

                    // Do NOT call VerifyTriggersEnabledAsync, /health, or /start: advance ~1 minute so
                    // the maintenance loop's healthy periodic check detects the disabled trigger itself.
                    // An advance is lost while the loop isn't waiting on the clock yet, so allow more than a
                    // minute, but stay below the 5-minute sweep interval; then only wait for the answer.
                    var detectDeadline = DateTime.UtcNow.AddSeconds(15);
                    for (var advanced = TimeSpan.Zero; store.TriggersHealthy && DateTime.UtcNow < detectDeadline;)
                    {
                        if (advanced < TimeSpan.FromMinutes(4))
                        {
                            clock.Advance(TimeSpan.FromSeconds(5));
                            advanced += TimeSpan.FromSeconds(5);
                        }
                        await Task.Delay(40);
                    }

                    store.TriggersHealthy.Should().BeFalse(
                        "maintenance loop must check triggers at least once a minute while healthy and notice a disabled trigger");
                    await FluentActions.Awaiting(() =>
                            store.IsSeatErasedAsync(CellPool.Desktop.ToWire(), "tenant-n5", "seat-n5", default))
                        .Should().ThrowAsync<SeatBusyException>("disabled trigger must cause calls to fail with 503 seat_busy");

                    await using (var adminConn = new NpgsqlConnection(connStr))
                    {
                        await adminConn.OpenAsync();
                        await BrainCellPostgresTests.ExecAsync(adminConn,
                            $"""ALTER TABLE "Elsa"."Bookmarks" ENABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};""");
                    }

                    // Advance time by a short interval (far less than the 5-minute sweep interval)
                    // without calling VerifyTriggersEnabledAsync, /health, or /start.
                    var deadline = DateTime.UtcNow.AddSeconds(5);
                    while (!store.TriggersHealthy && DateTime.UtcNow < deadline)
                    {
                        clock.Advance(TimeSpan.FromSeconds(6));
                        await Task.Delay(50);
                    }

                    store.TriggersHealthy.Should().BeTrue(
                        "maintenance loop must recheck guards on a short interval and recover automatically without a probe or start");
                    (await store.IsSeatErasedAsync(CellPool.Desktop.ToWire(), "tenant-n5", "seat-n5", default))
                        .Should().BeFalse("calls must succeed again after maintenance recovers trigger health");
                }
                finally
                {
                    await maintenance.StopAsync(default);
                    maintenance.Dispose();
                }
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    [Test]
    public async Task Non_brain_pool_claim_fence_lazy_init_succeeds_before_seeder_while_brain_pool_requires_startup_init()
    {
        var adminConnStr = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConnStr, "se_lazy_claim", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                // Brain cell pool (allowLazyInit = false): AcquireAsync before EnsureSchemaAsync must fail closed.
                var strictFence = new PostgresRunClaimFence(connStr, allowLazyInit: false);
                strictFence.IsReady.Should().BeFalse();
                await FluentActions.Awaiting(() => strictFence.AcquireAsync("ordinary-strict-1", createIfMissing: true, default))
                    .Should().ThrowAsync<InvalidOperationException>();

                // Non-Brain pool (allowLazyInit = true): starts not-ready for /health, initializes on first request,
                // succeeds without 500, and flips IsReady + WaitUntilReadyAsync for background work and /health.
                var lazyFence = new PostgresRunClaimFence(connStr, allowLazyInit: true);
                lazyFence.IsReady.Should().BeFalse("claim-fence health check stays unhealthy until schema is ready");
                var waiter = lazyFence.WaitUntilReadyAsync(default);
                waiter.IsCompleted.Should().BeFalse();

                var acq = await lazyFence.AcquireAsync("ordinary-lazy-1", createIfMissing: true, default);
                acq.Should().NotBeNull("first request on a non-Brain pool must initialize the claim fence lazily");
                lazyFence.IsReady.Should().BeTrue("lazy init must mark the claim fence ready for /health");
                await waiter.WaitAsync(TimeSpan.FromSeconds(2));
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    public sealed class WaitSignalActivity : Elsa.Workflows.Activity
    {
        protected override void Execute(ActivityExecutionContext context)
            => context.CreateBookmark(new CreateBookmarkArgs { BookmarkName = "ordinary-wait", Callback = OnResumeAsync });

        private static ValueTask OnResumeAsync(ActivityExecutionContext context)
            => context.CompleteActivityAsync();
    }

    public sealed class OrdinaryNonBrainWorkflow : WorkflowBase
    {
        public const string DefId = "ordinary-non-brain-test-workflow";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            var note = builder.WithVariable<string>("Note", string.Empty);
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetVariable<string>(note, ctx => ctx.GetInput<string>("Note") ?? string.Empty),
                    new WaitSignalActivity(),
                    new Delay(TimeSpan.FromMilliseconds(250)),
                },
            };
        }
    }

    public sealed class CountOrdinaryRunActivity : CodeActivity
    {
        protected override void Execute(ActivityExecutionContext context)
        {
            var tag = context.WorkflowInput.TryGetValue("Tag", out var raw) && raw is not null
                ? raw.ToString() ?? "default"
                : "default";
            var counts = context.GetRequiredService<ConcurrentDictionary<string, int>>();
            counts.AddOrUpdate(tag, 1, (_, c) => c + 1);
        }
    }

    public sealed class InstantOrdinaryWorkflow : WorkflowBase
    {
        public const string DefId = "instant-ordinary-test-workflow";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = DefId;
            builder.Root = new CountOrdinaryRunActivity();
        }
    }

    private sealed class GatedBatchStore(
        ISeatErasureStore inner,
        int batchToGate,
        TaskCompletionSource<bool> onBatchReached,
        TaskCompletionSource<bool> releaseGate) : ISeatErasureStore
    {
        private int _batchCount;
        public int BatchCount => Volatile.Read(ref _batchCount);
        public bool IsReady => inner.IsReady;
        public bool TriggersHealthy => inner.TriggersHealthy;
        public string? FailureReason => inner.FailureReason;
        public Task EnsureSchemaAsync(CancellationToken ct = default) => inner.EnsureSchemaAsync(ct);
        public Task WaitUntilReadyAsync(CancellationToken ct = default) => inner.WaitUntilReadyAsync(ct);
        public Task<bool> VerifyTriggersEnabledAsync(CancellationToken ct = default) => inner.VerifyTriggersEnabledAsync(ct);
        public Task ReserveOwnerAsync(string instanceId, string rootId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, string? parentId = null)
            => inner.ReserveOwnerAsync(instanceId, rootId, pool, tenantId, seatId, timeout, ct, parentId);
        public Task<string?> TryGetRootIdAsync(string instanceId, CancellationToken ct) => inner.TryGetRootIdAsync(instanceId, ct);
        public Task<bool> IsInstanceErasedAsync(string instanceId, CancellationToken ct) => inner.IsInstanceErasedAsync(instanceId, ct);
        public Task<IReadOnlySet<string>> GetErasedInstanceIdsAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.GetErasedInstanceIdsAsync(instanceIds, ct);
        public Task CleanupHalfStartedChildAsync(string childId, string parentId, string rootId, string expectedDefinitionId, string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct, IServiceProvider? services = null)
            => inner.CleanupHalfStartedChildAsync(childId, parentId, rootId, expectedDefinitionId, pool, tenantId, seatId, timeout, ct, services);
        public Task<bool> IsSeatErasedAsync(string pool, string tenantId, string seatId, CancellationToken ct) => inner.IsSeatErasedAsync(pool, tenantId, seatId, ct);
        public Task MarkSeatErasedAsync(string pool, string tenantId, string seatId, TimeSpan grace, CancellationToken ct) => inner.MarkSeatErasedAsync(pool, tenantId, seatId, grace, ct);
        public Task AcquireAndReleaseExclusiveSeatBarrierAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.AcquireAndReleaseExclusiveSeatBarrierAsync(pool, tenantId, seatId, timeout, ct);
        public Task<IReadOnlyList<string>> MarkSeatOwnersErasedAndListIdsAsync(string pool, string tenantId, string seatId, TimeSpan timeout, CancellationToken ct) => inner.MarkSeatOwnersErasedAndListIdsAsync(pool, tenantId, seatId, timeout, ct);
        public async Task<long> DeleteInstancesByIdsAsync(IReadOnlyCollection<string> instanceIds, bool deleteOwnerRows, CancellationToken ct, IServiceProvider? services = null, bool preserveErasedOwners = false, IList<string>? deletedBookmarkIds = null, (string Pool, string TenantId, string SeatId)? seatBarrier = null)
        {
            if (Interlocked.Increment(ref _batchCount) == batchToGate)
            {
                onBatchReached.TrySetResult(true);
                await releaseGate.Task.WaitAsync(TimeSpan.FromSeconds(15), ct).ConfigureAwait(false);
            }
            return await inner.DeleteInstancesByIdsAsync(instanceIds, deleteOwnerRows, ct, services, preserveErasedOwners, deletedBookmarkIds, seatBarrier).ConfigureAwait(false);
        }
        public Task<bool> AnyInstanceRowsExistAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct, IServiceProvider? services = null, IReadOnlyCollection<string>? bookmarkIds = null) => inner.AnyInstanceRowsExistAsync(instanceIds, ct, services, bookmarkIds);
        public Task<long> CountUnownedBrainRowsAsync(int limit, CancellationToken ct, IServiceProvider? services = null) => inner.CountUnownedBrainRowsAsync(limit, ct, services);
        public Task ClearErasedOwnerIdentifiersAsync(IReadOnlyCollection<string> instanceIds, CancellationToken ct) => inner.ClearErasedOwnerIdentifiersAsync(instanceIds, ct);
        public Task<int> RunSecondPassBatchAsync(string pool, DateTimeOffset erasedBefore, int limit, CancellationToken ct, IServiceProvider? services = null) => inner.RunSecondPassBatchAsync(pool, erasedBefore, limit, ct, services);
        public Task<int> PruneExpiredMarksAsync(CancellationToken ct) => inner.PruneExpiredMarksAsync(ct);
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

    private sealed class ToggleableTcpProxy : IAsyncDisposable
    {
        private readonly TcpListener _listener;
        private readonly string _targetHost;
        private readonly int _targetPort;
        private readonly CancellationTokenSource _cts = new();
        private readonly Task _acceptLoop;
        public volatile bool RejectConnections;
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public ToggleableTcpProxy(string targetHost, int targetPort)
        {
            _targetHost = targetHost;
            _targetPort = targetPort;
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            _acceptLoop = Task.Run(AcceptLoopAsync);
        }

        private async Task AcceptLoopAsync()
        {
            while (!_cts.IsCancellationRequested)
            {
                TcpClient? client = null;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) { break; }
                catch (SocketException) { break; }
                catch (ObjectDisposedException) { break; }

                if (RejectConnections)
                {
                    client.Close();
                    continue;
                }

                _ = Task.Run(() => ForwardAsync(client), _cts.Token);
            }
        }

        private async Task ForwardAsync(TcpClient client)
        {
            using (client)
            using (var upstream = new TcpClient())
            {
                try
                {
                    await upstream.ConnectAsync(_targetHost, _targetPort, _cts.Token).ConfigureAwait(false);
                    var cStream = client.GetStream();
                    var uStream = upstream.GetStream();
                    var t1 = cStream.CopyToAsync(uStream, _cts.Token);
                    var t2 = uStream.CopyToAsync(cStream, _cts.Token);
                    await Task.WhenAny(t1, t2).ConfigureAwait(false);
                }
                catch { }
            }
        }

        public async ValueTask DisposeAsync()
        {
            _cts.Cancel();
            _listener.Stop();
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
            _cts.Dispose();
        }
    }

    private sealed class ManualMaintenanceTimeProvider(DateTimeOffset start) : TimeProvider
    {
        private readonly object _gate = new();
        private DateTimeOffset _now = start;
        private readonly List<ManualTimer> _timers = new();

        public override DateTimeOffset GetUtcNow() { lock (_gate) return _now; }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            var t = new ManualTimer(this, callback, state, period);
            lock (_gate)
            {
                if (dueTime != Timeout.InfiniteTimeSpan)
                {
                    t.NextDue = _now + dueTime;
                    _timers.Add(t);
                }
            }
            return t;
        }

        public void Advance(TimeSpan delta)
        {
            List<ManualTimer> fire;
            lock (_gate)
            {
                _now += delta;
                fire = _timers.Where(t => t.NextDue <= _now).ToList();
                foreach (var t in fire)
                {
                    if (t.Period == Timeout.InfiniteTimeSpan || t.Period <= TimeSpan.Zero)
                        _timers.Remove(t);
                    else
                        t.NextDue = _now + t.Period;
                }
            }
            foreach (var t in fire) t.Invoke();
        }

        private sealed class ManualTimer(ManualMaintenanceTimeProvider owner, TimerCallback cb, object? state, TimeSpan period) : ITimer
        {
            public DateTimeOffset NextDue { get; set; }
            public TimeSpan Period { get; private set; } = period;
            public void Invoke() => cb(state);
            public void Dispose() { lock (owner._gate) owner._timers.Remove(this); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan newDueTime, TimeSpan newPeriod)
            {
                lock (owner._gate)
                {
                    Period = newPeriod;
                    owner._timers.Remove(this);
                    if (newDueTime != Timeout.InfiniteTimeSpan)
                    {
                        NextDue = owner._now + newDueTime;
                        owner._timers.Add(this);
                    }
                }
                return true;
            }
        }
    }
}
