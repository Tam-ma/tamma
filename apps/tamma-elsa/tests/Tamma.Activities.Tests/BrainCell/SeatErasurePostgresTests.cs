using System.Collections.Concurrent;
using System.Diagnostics;
using Elsa.Common.Models;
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
        using (var scope = sp.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IBookmarkStore>().SaveAsync(new StoredBookmark
            {
                Id = templateId,
                Name = "Test",
                Hash = "h",
                WorkflowInstanceId = "tpl-inst",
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

                await RunReuseCaseAsync("after_commit", "inst-reuse-commit", "seat-reuse-1", rollbackFirst: false, reopenPooled: false);
                await RunReuseCaseAsync("after_rollback", "inst-reuse-rollback", "seat-reuse-2", rollbackFirst: true, reopenPooled: false);
                await RunReuseCaseAsync("pooled_reopen", "inst-reuse-reopen", "seat-reuse-3", rollbackFirst: false, reopenPooled: true);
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
            var (spA, hostedA, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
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

                InternalCellDirectiveResponse runUnclaimed, runNext, runRespond, runContinue;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    runUnclaimed = (await bridge.StartAsync(StartReq("run-live-claim", caller, "LiveClaimTitle", "dev-live-1"), default)).Value!;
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

                // Confirm runUnclaimed has NO claim row yet.
                await using (var obs = new NpgsqlConnection(connStr))
                {
                    await obs.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(obs,
                            """SELECT COUNT(*) FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id""", ("id", runUnclaimed.ElsaInstanceId)))
                        .Should().Be(0);
                }

                // Hold NextStep's UPDATE on runNext while Cell B runs Erase AND acquires first claim on runUnclaimed.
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

                    await WaitForAdvisoryLockWaiterPidAsync(connStr, gateKey, TimeSpan.FromSeconds(15));

                    // Start Erase on Cell B (blocks on runNext's FOR SHARE owner lock).
                    var eraseTask = Task.Run(async () =>
                    {
                        using var scope = spB.CreateScope();
                        return await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    });

                    // Simultaneously acquire first claim on runUnclaimed on Cell B while erase is in progress.
                    try { await fenceB.AcquireAsync(runUnclaimed.ElsaInstanceId, createIfMissing: true, default); }
                    catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex)) { }

                    // Release gate -> nextTask commits or fails cleanly -> eraseTask completes.
                    await BrainCellPostgresTests.ExecAsync(gateConn, $"SELECT pg_advisory_unlock({gateKey});");
                    await gateConn.DisposeAsync();
                    gateConn = null;

                    var erased = await eraseTask;
                    erased.Ok.Should().BeTrue($"{erased.StatusCode} {erased.Error}");
                    erased.Value!.Erased.Should().BeTrue();
                    try { await nextTask; } catch { }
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

                // First claim attempted AFTER erased_at is committed is refused with P0410.
                var lateClaimEx = await FluentActions.Awaiting(() => fenceB.AcquireAsync(runUnclaimed.ElsaInstanceId, createIfMissing: true, default))
                    .Should().ThrowAsync<Exception>();
                SeatErasureErrors.IsInstanceErased(lateClaimEx.Which).Should().BeTrue();

                // Running-run endpoints (Respond, Continue) after erase return 404 unknown_instance with no DB text.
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
                    runUnclaimed.ElsaInstanceId, runNext.ElsaInstanceId, runRespond.ElsaInstanceId, runContinue.ElsaInstanceId);
                await AssertNothingInElsaSchemaAsync(connStr, tenantId, seatId, "LiveClaimTitle", "LiveNextTitle", "LiveRespTitle", "LiveContTitle");

                // Sub-case 2: Real DelayFor timer (2-second timeout) + RepairMissingDelayBookmarks + BrainCellParkedRunService
                // racing with / running against an erased run -> 0 rows left, 0 errors.
                const string timerTenant = "tenant-timer-1";
                const string timerSeat = "seat-timer-1";
                var timerCaller = SeatCaller(timerTenant, timerSeat);
                InternalCellDirectiveResponse timerWait;
                using (var scope = spA.CreateScope())
                {
                    var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var s = (await bridge.StartAsync(
                        StartReq("run-live-timer", timerCaller, "TimerRacePayload", "dev-timer-1", ["docs", "plan-approval", "wait-timeout:2"]), default)).Value!;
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
                }

                // Erase right before the 2-second DelayFor timer fires, then wait past the timer's fire window.
                using (var scope = spB.CreateScope())
                {
                    var res = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(timerCaller, default);
                    res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
                }
                await Task.Delay(TimeSpan.FromSeconds(3));

                // Run delay-bookmark repair and parked-run sweep: both treat erased runs as gone cleanly.
                using (var scope = spA.CreateScope())
                {
                    var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                    var (_, repairFailed) = await bridge.RepairMissingDelayBookmarksWithStatusAsync(default);
                    repairFailed.Should().Be(0);
                    (await bridge.ExpireParkedRunAsync(timerWait.ElsaInstanceId, DateTimeOffset.UtcNow.AddDays(1), default)).Should().BeFalse();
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
    public async Task Erased_owner_24h_retention_renewal_two_cell_restart_concurrent_second_pass_and_failed_tx_rollback()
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

                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    Convert.ToInt64(await BrainCellPostgresTests.ScalarAsync(conn,
                            $"""SELECT COUNT(*) FROM "Elsa"."{PostgresSeatErasureStore.OwnersTableName}" WHERE erased_at IS NOT NULL"""))
                        .Should().Be(0);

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
    public async Task Real_SIGKILL_after_bookmarks_and_logs_before_instance_for_root_and_child_erased_cleanly()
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
                }

                // Validate transactional half-started child cleanup on real PostgreSQL before erasing.
                var seatStore = spDesktop.GetRequiredService<ISeatErasureStore>();
                const string halfChildId = "half-child-pg-1";
                await seatStore.ReserveOwnerAsync(halfChildId, keepSeatRun.ElsaInstanceId, CellPool.Desktop.ToWire(), tenantId, otherSeat, TimeSpan.FromSeconds(5), default);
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

                // Disable one trigger -> unhealthy & erase returns 503 seat_busy.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."Bookmarks" DISABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};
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

                // Re-enable -> healthy & erase succeeds.
                await using (var conn = new NpgsqlConnection(connStr))
                {
                    await conn.OpenAsync();
                    await BrainCellPostgresTests.ExecAsync(conn, $"""
                        ALTER TABLE "Elsa"."Bookmarks" ENABLE TRIGGER {PostgresSeatErasureStore.GuardTriggerName};
                        """);
                }
                (await store.VerifyTriggersEnabledAsync()).Should().BeTrue();
                using (var scope = sp.CreateScope())
                {
                    var ok = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    ok.Ok.Should().BeTrue($"{ok.StatusCode} {ok.Error}");
                }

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

                // EnsureSchemaAsync reinstalls the dropped trigger and restores health.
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

    // ── Startup check: unowned Brain run logs count and blocks erase; non-Brain ignored ──

    [Test]
    public async Task Startup_unowned_brain_run_logs_count_and_blocks_erase_non_brain_ignored()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_unowned_check", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var caller = SeatCaller("tenant-unowned", "seat-unowned");
                var log = new CapturingLogger<BrainCellSeatErasureMaintenanceService>();
                var maint = new BrainCellSeatErasureMaintenanceService(
                    sp.GetRequiredService<IServiceScopeFactory>(),
                    sp.GetRequiredService<BrainCellOptions>(),
                    sp.GetRequiredService<ISeatErasureStore>(),
                    TimeProvider.System,
                    log);

                // Non-Brain workflow without an owner row must NOT block erase.
                using (var scope = sp.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = "non-brain-unowned-1",
                        DefinitionId = "create-issues",
                        DefinitionVersionId = "create-issues:v1",
                        Version = 1,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState { Id = "non-brain-unowned-1", DefinitionId = "create-issues" },
                    }, default);
                }
                (await maint.CheckUnownedBrainInstancesAtStartupAsync(default)).Should().Be(0);
                using (var scope = sp.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default)).Ok.Should().BeTrue();

                // Brain workflow without an owner row logs one warning with ONLY the count and blocks erase with 503.
                const string unownedBrainId = "brain-unowned-secret-id";
                using (var scope = sp.CreateScope())
                {
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(new WorkflowInstance
                    {
                        Id = unownedBrainId,
                        DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                        DefinitionVersionId = "v1",
                        Version = 1,
                        WorkflowState = new Elsa.Workflows.State.WorkflowState
                        {
                            Id = unownedBrainId,
                            DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                        },
                    }, default);
                }

                (await maint.CheckUnownedBrainInstancesAtStartupAsync(default)).Should().Be(1);
                log.Entries.Where(e => e.Level == LogLevel.Warning).Should().ContainSingle(e =>
                    e.Message.Contains("1") && !e.Message.Contains(unownedBrainId));

                using (var scope = sp.CreateScope())
                {
                    var blocked = await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default);
                    blocked.StatusCode.Should().Be(503);
                    blocked.Error.Should().Be(BrainCellSeatEraser.BusyError);
                }

                // Removing the unowned Brain instance unblocks erase.
                using (var scope = sp.CreateScope())
                    await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                        .DeleteAsync(new WorkflowInstanceFilter { Id = unownedBrainId }, default);
                (await maint.CheckUnownedBrainInstancesAtStartupAsync(default)).Should().Be(0);
                using (var scope = sp.CreateScope())
                    (await scope.ServiceProvider.GetRequiredService<BrainCellSeatEraser>().EraseAsync(caller, default)).Ok.Should().BeTrue();
            }
            finally
            {
                await BrainCellPostgresTests.StopPgHostAsync(sp, hosted);
            }
        });
    }

    // ── Zero-timeout advisory lock, sensitive lock timeout message, and 10,000 instances < 5s ──

    [Test]
    public async Task Zero_timeout_lock_attempts_once_timeout_omits_ids_and_bulk_10k_erase_under_5s()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_bulk_10k", async connStr =>
        {
            var lockProvider = new PostgresAdvisoryDistributedLockProvider(connStr, maxPoolSize: 4);

            // Zero-timeout TryAcquireAsync makes one real attempt: succeeds when free, returns null when held.
            var zeroLock = lockProvider.CreateLock("tamma:test:zero-timeout");
            await using (var acquired = await zeroLock.TryAcquireAsync(TimeSpan.Zero))
            {
                acquired.Should().NotBeNull("zero timeout must make one real pg_try_advisory_lock attempt");
                var contested = await zeroLock.TryAcquireAsync(TimeSpan.Zero);
                contested.Should().BeNull("zero timeout returns null immediately when held");
            }

            // Lock timeout exception never includes tenant or lock name.
            var sensitiveLockName = "tamma:brain-cell:start:secret-tenant-xyz:run-1";
            await using (var held = await lockProvider.AcquireLockAsync(sensitiveLockName, TimeSpan.FromSeconds(5)))
            {
                var act = () => lockProvider.AcquireLockAsync(sensitiveLockName, TimeSpan.FromMilliseconds(150)).AsTask();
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

                        INSERT INTO "Elsa"."{PostgresRunClaimFence.TableName}" (instance_id, generation, updated_at)
                        SELECT 'inst-10k-' || g, 1, NOW() FROM generate_series(1, {count}) g;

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

    // ── START latency measurement: triggers disabled vs triggers enabled ──

    [Test]
    public async Task Start_latency_measurement_before_and_after_guard_triggers()
    {
        var adminConn = RequireConnStr();
        await BrainCellPostgresTests.WithIsolatedDatabaseAsync(adminConn, "se_start_latency", async connStr =>
        {
            var (sp, hosted, _) = await BrainCellPostgresTests.BuildPgHostAsync(connStr, CellPool.Desktop);
            try
            {
                var caller = SeatCaller("tenant-lat", "seat-lat");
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

                async Task<(double MedianMs, double P95Ms)> MeasureAsync(string prefix)
                {
                    for (var i = 0; i < warmup; i++)
                    {
                        using var scope = sp.CreateScope();
                        (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                            .StartAsync(StartReq($"{prefix}-w-{i}", caller, "Warmup", "dev-lat"), default)).Ok.Should().BeTrue();
                    }

                    var times = new List<double>(samples);
                    for (var i = 0; i < samples; i++)
                    {
                        var sw = Stopwatch.StartNew();
                        using var scope = sp.CreateScope();
                        (await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>()
                            .StartAsync(StartReq($"{prefix}-s-{i}", caller, "Sample", "dev-lat"), default)).Ok.Should().BeTrue();
                        sw.Stop();
                        times.Add(sw.Elapsed.TotalMilliseconds);
                    }
                    times.Sort();
                    var median = times[times.Count / 2];
                    var p95 = times[(int)Math.Ceiling(times.Count * 0.95) - 1];
                    return (median, p95);
                }

                try
                {
                    await SetTriggersAsync(enable: false);
                    var (withoutMed, withoutP95) = await MeasureAsync("no-trg");

                    await SetTriggersAsync(enable: true);
                    var (withMed, withP95) = await MeasureAsync("with-trg");

                    TestContext.Progress.WriteLine(
                        $"[start-latency] samples={samples} without_triggers_median_ms={withoutMed:0.00} without_triggers_p95_ms={withoutP95:0.00} "
                        + $"with_triggers_median_ms={withMed:0.00} with_triggers_p95_ms={withP95:0.00} delta_median_ms={withMed - withoutMed:+0.00;-0.00;0.00}");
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
