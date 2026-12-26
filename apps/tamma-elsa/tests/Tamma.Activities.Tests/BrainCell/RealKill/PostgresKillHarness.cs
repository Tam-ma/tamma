using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.EntityFrameworkCore.Extensions;
using Elsa.EntityFrameworkCore.Modules.Runtime;
using Elsa.Extensions;
using Elsa.KeyValues.Contracts;
using Elsa.KeyValues.Entities;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Shared real-PostgreSQL infrastructure for real-process kill tests:
/// - Bootstraps one template database via the real <c>Tamma.ElsaServer</c> binary (migrations + kept flow set + seeding)
/// - Clones an isolated per-test database in ~50 ms via <c>CREATE DATABASE ... TEMPLATE</c>
/// - Installs test-only PostgreSQL advisory-lock triggers and post-commit <c>LISTEN</c>/<c>NOTIFY</c> observers
/// - Triggers real PostgreSQL restarts (<c>TAMMA_PG_RESTART_CMD</c>) while the cell server keeps running
/// Never prints secrets, connection strings, or run content.
/// </summary>
internal sealed class PostgresKillHarness : IAsyncDisposable
{
    public const string ConnEnvVar = "TAMMA_PG_TEST_CONN";
    public const string RestartCmdEnvVar = "TAMMA_PG_RESTART_CMD";

    public const string CatalogBasicFlowId = "kill-catalog-basic";
    public const string CatalogFanOutFlowId = "kill-catalog-fanout";
    public const string CatalogChildFlowId = "sample-kill-child";
    public const string CatalogNestedRootFlowId = "kill-catalog-nested-root";
    public const string CatalogNestedMidFlowId = "sample-kill-mid";
    public const string CatalogNestedLeafFlowId = "sample-kill-leaf";

    private const int TriggerAdvisoryClassId = 71916;
    private static int s_nextTrapObjId = 1000;

    private readonly string _adminConnStr;
    private readonly string _templateDbName;
    private bool _disposed;

    private PostgresKillHarness(string adminConnStr, string templateDbName)
    {
        _adminConnStr = adminConnStr;
        _templateDbName = templateDbName;
    }

    public static string RequireAdminConnectionString()
    {
        var conn = Environment.GetEnvironmentVariable(ConnEnvVar);
        if (string.IsNullOrWhiteSpace(conn))
            Assert.Ignore($"{ConnEnvVar} is not set.");
        return conn!;
    }

    /// <summary>
    /// Creates and initializes a template database using the real <c>Tamma.ElsaServer</c> binary so
    /// every test database starts with real Elsa migrations, claim-fence schema, and real seeded flows.
    /// </summary>
    public static async Task<PostgresKillHarness> CreateTemplateAsync()
    {
        var adminConnStr = RequireAdminConnectionString();
        var templateDbName = $"tamma_rk_tpl_{Guid.NewGuid():N}"[..24];
        var tplConnStr = WithDatabase(adminConnStr, templateDbName);

        await using (var admin = new NpgsqlConnection(adminConnStr))
        {
            await admin.OpenAsync().ConfigureAwait(false);
            await ExecAsync(admin, $"CREATE DATABASE \"{templateDbName}\";").ConfigureAwait(false);
        }

        try
        {
            var key = RealCellServerProcess.CreateTestCellKey();

            // Step 1: Boot real Tamma.ElsaServer once so Elsa EF Core migrations and claim-fence schema are created by the real server.
            await using (var bootServer = RealCellServerProcess.Start(tplConnStr, key, resumeUnclaimed: true, cellId: "rk-tpl-boot"))
            {
                await bootServer.WaitBasicHealthAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
                await WaitForElsaTablesAsync(tplConnStr, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                await bootServer.SigTermAsync().ConfigureAwait(false);
            }

            // Step 2: Populate kept flows in Elsa's KeyValuePairs store (exact format BrainFlowStoreReader.LoadKeptAsync reads).
            await WriteKeptFlowsAsync(tplConnStr, BuildAllTestFlows()).ConfigureAwait(false);

            // Step 3: Boot real Tamma.ElsaServer once more until /internal/brain/v1/health returns 200 OK
            // (proves WorkflowSeeder validated and published every flow from the kept set).
            await using (var seedServer = RealCellServerProcess.Start(tplConnStr, key, resumeUnclaimed: true, cellId: "rk-tpl-seed"))
            {
                await seedServer.WaitReadyAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
                await seedServer.SigTermAsync().ConfigureAwait(false);
            }

            await TerminateAllConnectionsToDatabaseAsync(adminConnStr, templateDbName).ConfigureAwait(false);
            return new PostgresKillHarness(adminConnStr, templateDbName);
        }
        catch
        {
            await DropDatabaseQuietlyAsync(adminConnStr, templateDbName).ConfigureAwait(false);
            throw;
        }
    }

    public async Task<IsolatedTestDatabase> CreateTestDbAsync(string label)
    {
        var safeLabel = new string(label.ToLowerInvariant().Where(char.IsLetterOrDigit).ToArray());
        if (safeLabel.Length > 10) safeLabel = safeLabel[..10];
        var dbName = $"tamma_rk_{safeLabel}_{Guid.NewGuid():N}"[..32];

        await TerminateAllConnectionsToDatabaseAsync(_adminConnStr, _templateDbName).ConfigureAwait(false);
        await using (var admin = new NpgsqlConnection(_adminConnStr))
        {
            await admin.OpenAsync().ConfigureAwait(false);
            await ExecAsync(admin, $"CREATE DATABASE \"{dbName}\" TEMPLATE \"{_templateDbName}\";").ConfigureAwait(false);
        }

        return new IsolatedTestDatabase(_adminConnStr, dbName, WithDatabase(_adminConnStr, dbName));
    }

    public static BrainFlowFile[] BuildAllTestFlows()
    {
        var list = new List<BrainFlowFile>();
        // SampleFlows wires Init.waitTimeoutSeconds to a Variable expression because PrepareStep outputs
        // waitTimeoutSeconds; BrainFlowValidator.FloorProblems requires safety-bounded inputs to be literals
        // (or omitted so the policy uses its default). Strip non-literal waitTimeoutSeconds on Init so every
        // sample coded flow passes the real server's BrainFlowValidator.
        foreach (var sample in SampleFlowCell.Flows)
            list.Add(SanitizeInitSafetyInputs(sample));

        // Plain catalog flow: work -> human gate (no timeout) -> work -> complete
        var basicSpec = """
        {
          "stages": [
            { "stage_id": "first", "title": "First", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "ask", "title": "Ask", "role": "developer", "kind": "gate", "max_retries": 0, "timeout": "none" },
            { "stage_id": "last", "title": "Last", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogBasicFlowId, basicSpec));

        // Child flow for for_each / sub_flow catalog flow
        var childSpec = """
        {
          "stages": [
            {
              "stage_id": "look",
              "title": "Look",
              "role": "developer",
              "kind": "work",
              "max_retries": 0,
              "result": ["fine", "gave_up"],
              "routes": { "fine": "complete", "gave_up": "escalate" }
            }
          ]
        }
        """;
        var childContract = """
        {
          "inputs": [
            { "name": "index", "meaning": "Target index.", "required": true },
            { "name": "count", "meaning": "Target count.", "required": false }
          ],
          "outputs": [
            { "name": "status", "meaning": "Result.", "codes": ["done"] }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogChildFlowId, childSpec, subflowContract: childContract));

        // Parent catalog flow with for_each parallel sub_flow children + human gate + final step
        var fanoutSpec = $$"""
        {
          "stages": [
            { "stage_id": "list", "title": "List", "role": "developer", "kind": "work", "max_retries": 0 },
            {
              "stage_id": "parts",
              "title": "Parts",
              "role": "developer",
              "kind": "work",
              "max_retries": 0,
              "for_each": { "from_stage": "list", "max": 8, "mode": "parallel", "on_error": "stop" },
              "sub_flow": { "workflow_id": "{{CatalogChildFlowId}}", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            },
            { "stage_id": "approve", "title": "Approve", "role": "developer", "kind": "gate", "max_retries": 0, "timeout": "none" },
            { "stage_id": "after", "title": "After", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        var fanoutFlow = MakeCatalogFlow(CatalogFanOutFlowId, fanoutSpec);
        list.Add(fanoutFlow with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [CatalogChildFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        // Nested catalog sub-flows two levels down (started run -> child -> grandchild asking a question).
        const string noInputsContract = """
        {
          "inputs": [],
          "outputs": [
            { "name": "status", "meaning": "Result.", "codes": ["done"] }
          ]
        }
        """;
        var leafSpec = """
        {
          "stages": [
            { "stage_id": "leaf_work", "title": "Leaf work", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "leaf_ask", "title": "Leaf ask", "role": "developer", "kind": "gate", "max_retries": 0, "timeout": "none" },
            { "stage_id": "leaf_done", "title": "Leaf done", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogNestedLeafFlowId, leafSpec, subflowContract: noInputsContract));

        var midSpec = $$"""
        {
          "stages": [
            { "stage_id": "mid_start", "title": "Mid start", "role": "developer", "kind": "work", "max_retries": 0 },
            {
              "stage_id": "call_leaf",
              "title": "Call leaf",
              "role": "developer",
              "kind": "work",
              "max_retries": 0,
              "sub_flow": { "workflow_id": "{{CatalogNestedLeafFlowId}}", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            },
            { "stage_id": "mid_done", "title": "Mid done", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogNestedMidFlowId, midSpec, subflowContract: noInputsContract) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [CatalogNestedLeafFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        var nestedRootSpec = $$"""
        {
          "stages": [
            { "stage_id": "root_start", "title": "Root start", "role": "developer", "kind": "work", "max_retries": 0 },
            {
              "stage_id": "call_mid",
              "title": "Call mid",
              "role": "developer",
              "kind": "work",
              "max_retries": 0,
              "sub_flow": { "workflow_id": "{{CatalogNestedMidFlowId}}", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            },
            { "stage_id": "root_done", "title": "Root done", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogNestedRootFlowId, nestedRootSpec) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [CatalogNestedMidFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        return SampleSubFlows.WithEngines(list);
    }

    private static BrainFlowFile SanitizeInitSafetyInputs(BrainFlowFile file)
    {
        var root = JsonNode.Parse(file.Json)!.AsObject();
        var activities = root["root"]?["activities"] as JsonArray;
        var changed = false;
        if (activities is not null)
        {
            foreach (var node in activities.OfType<JsonObject>())
            {
                if (node["id"]?.GetValue<string>() != "Init") continue;
                if (node["waitTimeoutSeconds"] is JsonObject wt
                    && wt["expression"]?["type"]?.GetValue<string>() != "Literal")
                {
                    node.Remove("waitTimeoutSeconds");
                    changed = true;
                }
            }
        }
        return changed ? BrainFlowCatalog.Parse(root.ToJsonString()) with { Calls = file.Calls } : file;
    }

    private static BrainFlowFile MakeCatalogFlow(string id, string specJson, string? subflowContract = null)
    {
        var spec = JsonSerializer.Deserialize<CatalogFlowSpec>(specJson)
            ?? throw new InvalidOperationException($"Invalid spec for {id}");
        var json = JsonNode.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson(
            id, id, new[] { "desktop", "saas" }, spec, "1.0.0"))!.AsObject();
        if (subflowContract is not null)
            json["customProperties"]!["tamma:subflow"] = JsonNode.Parse(subflowContract);
        return BrainFlowCatalog.Parse(json.ToJsonString());
    }

    private static async Task WriteKeptFlowsAsync(string connStr, IReadOnlyList<BrainFlowFile> files)
    {
        var flowsObj = new JsonObject();
        foreach (var group in files.GroupBy(f => f.FlowId, StringComparer.Ordinal))
        {
            var versionsObj = new JsonObject();
            FlowSemVer? active = null;
            foreach (var file in group.OrderBy(f => f.Version))
            {
                active = file.Version;
                var bytes = Encoding.UTF8.GetBytes(file.Json);
                var sha = StoreText.Sha256Of(bytes);
                var entryObj = new JsonObject
                {
                    ["path"] = $"{file.FlowId}/{file.Version}.json",
                    ["sha256"] = sha,
                    ["size"] = bytes.Length,
                    ["requires"] = new JsonObject { ["engine"] = $">={file.RequiresEngine}" },
                };
                if (file.Calls.Count > 0)
                {
                    var callsObj = new JsonObject();
                    foreach (var (cid, cver) in file.Calls)
                        callsObj[cid] = cver.ToString();
                    entryObj["calls"] = callsObj;
                }
                versionsObj[file.Version.ToString()] = entryObj;
            }
            flowsObj[group.Key] = new JsonObject
            {
                ["active"] = active!.Value.ToString(),
                ["versions"] = versionsObj,
            };
        }

        var payloadObj = new JsonObject
        {
            ["schema"] = BrainFlowIndex.PayloadSchema,
            ["target"] = BrainFlowIndex.Target,
            ["channel"] = BrainFlowStoreOptions.DefaultChannel,
            ["seq"] = 1,
            ["commit"] = "real-kill-tests",
            ["flows"] = flowsObj,
        };
        var payloadBytes = Encoding.UTF8.GetBytes(payloadObj.ToJsonString());
        var envelopeObj = new JsonObject
        {
            ["schema"] = BrainFlowIndex.EnvelopeSchema,
            ["payload"] = RealCellServerProcess.EncodeBase64Url(payloadBytes),
            ["signatures"] = new JsonArray(),
        };

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa => elsa.UseWorkflowRuntime(r => r.UseEntityFrameworkCore(ef =>
        {
            ef.UsePostgreSql(connStr);
            ef.RunMigrations = false;
        })));
        await using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var kv = scope.ServiceProvider.GetRequiredService<IKeyValueStore>();

        const string prefix = "tamma:brain-flows:" + BrainFlowStoreOptions.DefaultChannel + ":";
        foreach (var file in files)
        {
            var sha = StoreText.Sha256Of(Encoding.UTF8.GetBytes(file.Json));
            await kv.SaveAsync(new SerializedKeyValuePair { Key = $"{prefix}file:{sha}", SerializedValue = file.Json }, CancellationToken.None).ConfigureAwait(false);
        }
        await kv.SaveAsync(new SerializedKeyValuePair { Key = $"{prefix}index", SerializedValue = envelopeObj.ToJsonString() }, CancellationToken.None).ConfigureAwait(false);
    }

    // ── PostgreSQL advisory-lock trigger traps (zero product hooks) ─────

    /// <summary>
    /// Installs a <c>BEFORE DELETE</c> trigger on <c>"Elsa"."Bookmarks"</c> that blocks on a
    /// PostgreSQL advisory lock when <paramref name="bookmarkId"/> is about to be deleted by
    /// <c>TryClaimBookmarkAsync</c> (before anything of the step is committed).
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeBookmarkDeleteTrapAsync(string connStr, string instanceId, string bookmarkId)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_bm_del_{suffix}";
        var trig = $"trg_rk_bm_del_{suffix}";
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF OLD."WorkflowInstanceId" = '{EscapeLiteral(instanceId)}'
                   AND OLD."Id" = '{EscapeLiteral(bookmarkId)}' THEN
                    PERFORM pg_advisory_xact_lock({TriggerAdvisoryClassId}, {objId});
                END IF;
                RETURN OLD;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER "{trig}"
                BEFORE DELETE ON "Elsa"."Bookmarks"
                FOR EACH ROW EXECUTE FUNCTION "Elsa"."{fn}"();
            """;
        var dropSql = $"""
            DROP TRIGGER IF EXISTS "{trig}" ON "Elsa"."Bookmarks";
            DROP FUNCTION IF EXISTS "Elsa"."{fn}"();
            """;
        return TriggerTrap.InstallAsync(connStr, TriggerAdvisoryClassId, objId, createSql, dropSql);
    }

    /// <summary>
    /// Installs a <c>BEFORE UPDATE</c> trigger on <c>"Elsa"."WorkflowInstances"</c> that blocks on a
    /// PostgreSQL advisory lock mid-transaction during the state save (after bookmark claim + stored
    /// input committed and after orphan new bookmarks were written).
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeInstanceUpdateTrapAsync(string connStr, string instanceId)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_wi_upd_{suffix}";
        var trig = $"trg_rk_wi_upd_{suffix}";
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW."Id" = '{EscapeLiteral(instanceId)}' THEN
                    PERFORM pg_advisory_xact_lock({TriggerAdvisoryClassId}, {objId});
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER "{trig}"
                BEFORE UPDATE ON "Elsa"."WorkflowInstances"
                FOR EACH ROW EXECUTE FUNCTION "Elsa"."{fn}"();
            """;
        var dropSql = $"""
            DROP TRIGGER IF EXISTS "{trig}" ON "Elsa"."WorkflowInstances";
            DROP FUNCTION IF EXISTS "Elsa"."{fn}"();
            """;
        return TriggerTrap.InstallAsync(connStr, TriggerAdvisoryClassId, objId, createSql, dropSql);
    }

    /// <summary>
    /// Installs a <c>BEFORE UPDATE</c> trigger on <c>"Elsa"."WorkflowInstances"</c> that blocks
    /// <paramref name="parentId"/>'s row save only once at least one child row already exists under
    /// it — hitting the exact save where a sub-flow child was created and committed, while the
    /// parent's state update recording that child is still mid-transaction.
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeInstanceUpdateWhenChildExistsTrapAsync(string connStr, string parentId)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_wi_upd_ch_{suffix}";
        var trig = $"trg_rk_wi_upd_ch_{suffix}";
        var escaped = EscapeLiteral(parentId);
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW."Id" = '{escaped}'
                   AND EXISTS (
                       SELECT 1 FROM "Elsa"."WorkflowInstances"
                       WHERE "ParentWorkflowInstanceId" = '{escaped}'
                   ) THEN
                    PERFORM pg_advisory_xact_lock({TriggerAdvisoryClassId}, {objId});
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER "{trig}"
                BEFORE UPDATE ON "Elsa"."WorkflowInstances"
                FOR EACH ROW EXECUTE FUNCTION "Elsa"."{fn}"();
            """;
        var dropSql = $"""
            DROP TRIGGER IF EXISTS "{trig}" ON "Elsa"."WorkflowInstances";
            DROP FUNCTION IF EXISTS "Elsa"."{fn}"();
            """;
        return TriggerTrap.InstallAsync(connStr, TriggerAdvisoryClassId, objId, createSql, dropSql);
    }

    /// <summary>
    /// Installs a <c>BEFORE INSERT</c> trigger on <c>"Elsa"."WorkflowInstances"</c> that lets the
    /// first <paramref name="allowCommittedChildren"/> children of <paramref name="parentId"/> commit,
    /// then blocks the next child's insert on a PostgreSQL advisory lock ("some children started").
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeNthChildInsertTrapAsync(string connStr, string parentId, int allowCommittedChildren = 1)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_child_ins_{suffix}";
        var trig = $"trg_rk_child_ins_{suffix}";
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            DECLARE
                existing_count integer;
            BEGIN
                IF NEW."ParentWorkflowInstanceId" = '{EscapeLiteral(parentId)}' THEN
                    SELECT COUNT(*) INTO existing_count
                    FROM "Elsa"."WorkflowInstances"
                    WHERE "ParentWorkflowInstanceId" = '{EscapeLiteral(parentId)}';
                    IF existing_count >= {allowCommittedChildren} THEN
                        PERFORM pg_advisory_xact_lock({TriggerAdvisoryClassId}, {objId});
                    END IF;
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER "{trig}"
                BEFORE INSERT ON "Elsa"."WorkflowInstances"
                FOR EACH ROW EXECUTE FUNCTION "Elsa"."{fn}"();
            """;
        var dropSql = $"""
            DROP TRIGGER IF EXISTS "{trig}" ON "Elsa"."WorkflowInstances";
            DROP FUNCTION IF EXISTS "Elsa"."{fn}"();
            """;
        return TriggerTrap.InstallAsync(connStr, TriggerAdvisoryClassId, objId, createSql, dropSql);
    }

    /// <summary>
    /// Installs a post-commit <c>LISTEN</c>/<c>NOTIFY</c> observer on <c>"Elsa"."WorkflowInstances"</c>.
    /// PostgreSQL delivers the notification strictly AFTER the updating transaction commits.
    /// </summary>
    public static Task<PostCommitNotifyTrap> InstallAfterInstanceUpdateNotifyAsync(string connStr, string instanceId)
        => PostCommitNotifyTrap.InstallAsync(connStr, instanceId);

    // ── Direct PostgreSQL state verification (metadata only, zero content logged) ──

    public static async Task<(long? Generation, string? ClaimedBookmarkId, bool HasClaimedInput)> GetClaimRowAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT generation, claimed_bookmark_id, claimed_input_json IS NOT NULL
            FROM "Elsa"."tamma_brain_run_claims"
            WHERE instance_id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await r.ReadAsync().ConfigureAwait(false))
            return (null, null, false);
        return (r.GetInt64(0), r.IsDBNull(1) ? null : r.GetString(1), r.GetBoolean(2));
    }

    public static async Task<List<string>> GetBookmarkIdsAsync(string connStr, string instanceId)
    {
        var ids = new List<string>();
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT "Id" FROM "Elsa"."Bookmarks"
            WHERE "WorkflowInstanceId" = @id
            ORDER BY "Id";
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await r.ReadAsync().ConfigureAwait(false))
            ids.Add(r.GetString(0));
        return ids;
    }

    public static async Task<List<string>> GetChildInstanceIdsAsync(string connStr, string parentId)
    {
        var ids = new List<string>();
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT "Id" FROM "Elsa"."WorkflowInstances"
            WHERE "ParentWorkflowInstanceId" = @id
            ORDER BY "Id";
            """, conn);
        cmd.Parameters.AddWithValue("id", parentId);
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await r.ReadAsync().ConfigureAwait(false))
            ids.Add(r.GetString(0));
        return ids;
    }

    public static async Task<string?> GetInstanceStatusAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""SELECT "Status" FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id;""", conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        return (await cmd.ExecuteScalarAsync().ConfigureAwait(false)) as string;
    }

    /// <summary>
    /// Simulates a run left stuck before claim fencing existed: adds an orphan bookmark row, deletes
    /// the live bookmark row, and deletes the claim row so no stored fenced claim exists.
    /// </summary>
    public static async Task SimulateUnclaimedMissingBookmarkAsync(string connStr, string instanceId, string bookmarkId, string orphanId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            INSERT INTO "Elsa"."Bookmarks"
            SELECT * FROM jsonb_populate_record(
                NULL::"Elsa"."Bookmarks",
                (SELECT to_jsonb(b) || jsonb_build_object('Id', @orphan::text, 'Hash', 'orphan-rk-hash'::text)
                 FROM "Elsa"."Bookmarks" AS b WHERE b."Id" = @bm LIMIT 1)
            );
            DELETE FROM "Elsa"."Bookmarks" WHERE "Id" = @bm AND "WorkflowInstanceId" = @id;
            DELETE FROM "Elsa"."tamma_brain_run_claims" WHERE instance_id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("bm", bookmarkId);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("orphan", orphanId);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Restarts the real PostgreSQL server via <c>TAMMA_PG_RESTART_CMD</c> (configured in CI to
    /// restart the Postgres 16 service postmaster) and waits until fresh connections succeed again.
    /// </summary>
    public static async Task RestartPostgresAsync(string connStr)
    {
        var restartCmd = Environment.GetEnvironmentVariable(RestartCmdEnvVar);
        if (string.IsNullOrWhiteSpace(restartCmd))
            throw new InvalidOperationException($"{RestartCmdEnvVar} must be set to restart PostgreSQL.");

        var psi = new ProcessStartInfo("/bin/bash")
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        psi.ArgumentList.Add("-c");
        psi.ArgumentList.Add(restartCmd);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start PostgreSQL restart command.");
        await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(60)).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"PostgreSQL restart command exited with code {proc.ExitCode}.");

        NpgsqlConnection.ClearAllPools();
        var deadline = DateTimeOffset.UtcNow + TimeSpan.FromSeconds(45);
        while (DateTimeOffset.UtcNow < deadline)
        {
            try
            {
                await using var probe = new NpgsqlConnection(connStr);
                await probe.OpenAsync().ConfigureAwait(false);
                await using var cmd = new NpgsqlCommand("SELECT 1;", probe);
                if (Convert.ToInt32(await cmd.ExecuteScalarAsync().ConfigureAwait(false)) == 1)
                    return;
            }
            catch
            {
                // Postgres is still starting up.
            }
            await Task.Delay(100).ConfigureAwait(false);
        }

        throw new TimeoutException("PostgreSQL did not come back online after restart.");
    }

    public static void AssertCleanLedger(
        RunEventsResponse events,
        IEnumerable<string> expectedStagesInOrder,
        int expectedHumanResumedCount,
        string expectedFinishedOutcome = "completed")
    {
        events.Events.Count(e => e.Kind == DesktopRunEventKinds.RunStarted).Should().Be(1, "run must start once");
        events.Events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished).Should().Be(1, "run must finish once");
        events.Events.Last(e => e.Kind == DesktopRunEventKinds.RunFinished).Outcome.Should().Be(expectedFinishedOutcome);
        events.Events.Count(e => e.Kind == DesktopRunEventKinds.Resumed).Should().Be(expectedHumanResumedCount, "human answers must be recorded once each");

        var stages = events.Events
            .Where(e => e.Kind == DesktopRunEventKinds.StageChanged)
            .Select(e => e.ToStage)
            .ToList();
        stages.Should().Equal(expectedStagesInOrder, "no step hand-out may be duplicated or skipped");
    }

    internal static string WithDatabase(string connStr, string database)
        => new NpgsqlConnectionStringBuilder(connStr) { Database = database }.ConnectionString;

    internal static async Task ExecAsync(NpgsqlConnection conn, string sql)
    {
        await using var cmd = new NpgsqlCommand(sql, conn);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    internal static async Task TerminateAllConnectionsToDatabaseAsync(string adminConnStr, string dbName)
    {
        NpgsqlConnection.ClearAllPools();
        await using var admin = new NpgsqlConnection(adminConnStr);
        await admin.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT pg_terminate_backend(pid)
            FROM pg_stat_activity
            WHERE datname = @db AND pid <> pg_backend_pid();
            """, admin);
        cmd.Parameters.AddWithValue("db", dbName);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    internal static async Task DropDatabaseQuietlyAsync(string adminConnStr, string dbName)
    {
        try
        {
            NpgsqlConnection.ClearAllPools();
            await using var admin = new NpgsqlConnection(adminConnStr);
            await admin.OpenAsync().ConfigureAwait(false);
            await ExecAsync(admin, $"DROP DATABASE IF EXISTS \"{dbName}\" WITH (FORCE);").ConfigureAwait(false);
        }
        catch
        {
            // Best-effort teardown.
        }
    }

    private static async Task WaitForElsaTablesAsync(string connStr, TimeSpan timeout)
    {
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("""
                SELECT COUNT(*)
                FROM information_schema.tables
                WHERE table_schema = 'Elsa'
                  AND table_name IN ('WorkflowDefinitions', 'WorkflowInstances', 'Bookmarks', 'KeyValuePairs', 'tamma_brain_run_claims');
                """, conn);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync().ConfigureAwait(false)) == 5)
                return;
            await Task.Delay(100).ConfigureAwait(false);
        }
        throw new TimeoutException("Timed out waiting for Elsa PostgreSQL tables to be migrated by Tamma.ElsaServer.");
    }

    private static string EscapeLiteral(string value) => value.Replace("'", "''");

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DropDatabaseQuietlyAsync(_adminConnStr, _templateDbName).ConfigureAwait(false);
    }
}

internal sealed class IsolatedTestDatabase : IAsyncDisposable
{
    private readonly string _adminConnStr;
    public string Name { get; }
    public string ConnectionString { get; }

    public IsolatedTestDatabase(string adminConnStr, string name, string connectionString)
    {
        _adminConnStr = adminConnStr;
        Name = name;
        ConnectionString = connectionString;
    }

    public ValueTask DisposeAsync()
        => new(PostgresKillHarness.DropDatabaseQuietlyAsync(_adminConnStr, Name));
}

/// <summary>
/// Holds a PostgreSQL session advisory lock and installs a test-only trigger that blocks on the
/// same advisory lock key inside the target SQL statement. Allows exact, zero-sleep detection via
/// <c>pg_locks</c> before sending <c>SIGKILL</c> or <c>SIGTERM</c>.
/// </summary>
internal sealed class TriggerTrap : IAsyncDisposable
{
    private readonly string _connStr;
    private readonly NpgsqlConnection _lockHolder;
    private readonly int _classId;
    private readonly int _objId;
    private readonly string _dropSql;
    private bool _released;
    private bool _dropped;

    private TriggerTrap(string connStr, NpgsqlConnection lockHolder, int classId, int objId, string dropSql)
    {
        _connStr = connStr;
        _lockHolder = lockHolder;
        _classId = classId;
        _objId = objId;
        _dropSql = dropSql;
    }

    public static async Task<TriggerTrap> InstallAsync(string connStr, int classId, int objId, string createSql, string dropSql)
    {
        var holder = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString);
        await holder.OpenAsync().ConfigureAwait(false);
        try
        {
            await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(@c, @o);", holder))
            {
                lockCmd.Parameters.AddWithValue("c", classId);
                lockCmd.Parameters.AddWithValue("o", objId);
                await lockCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            await PostgresKillHarness.ExecAsync(holder, createSql).ConfigureAwait(false);
            return new TriggerTrap(connStr, holder, classId, objId, dropSql);
        }
        catch
        {
            await holder.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Waits until <c>pg_locks</c> shows a server backend waiting on this trap's advisory lock.</summary>
    public async Task WaitUntilBlockedAsync(RealCellServerProcess server, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        await using var observer = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_connStr) { Pooling = false }.ConnectionString);
        await observer.OpenAsync().ConfigureAwait(false);

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (server.HasExited)
                throw new InvalidOperationException(
                    $"Server exited early while waiting for trigger trap (diagnostics: {server.GetSafeDiagnostics()}).");

            await using var cmd = new NpgsqlCommand("""
                SELECT COUNT(*)
                FROM pg_locks
                WHERE locktype = 'advisory'
                  AND objsubid = 2
                  AND classid = @c::oid
                  AND objid = @o::oid
                  AND granted = FALSE;
                """, observer);
            cmd.Parameters.AddWithValue("c", _classId);
            cmd.Parameters.AddWithValue("o", _objId);
            if (Convert.ToInt64(await cmd.ExecuteScalarAsync().ConfigureAwait(false)) >= 1)
                return;

            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for cell server to hit PostgreSQL trigger trap ({_classId},{_objId}).");
    }

    /// <summary>Releases the advisory lock (letting a still-running transaction proceed, e.g. graceful deploy).</summary>
    public async Task ReleaseLockAsync()
    {
        if (_released) return;
        _released = true;
        try
        {
            await using var cmd = new NpgsqlCommand("SELECT pg_advisory_unlock(@c, @o);", _lockHolder);
            cmd.Parameters.AddWithValue("c", _classId);
            cmd.Parameters.AddWithValue("o", _objId);
            await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        catch
        {
            // Closing connection also releases session advisory locks.
        }
    }

    /// <summary>Drops the trigger and releases the advisory lock so restarted servers run freely.</summary>
    public async Task ReleaseAndDropAsync()
    {
        await ReleaseLockAsync().ConfigureAwait(false);
        if (_dropped) return;
        _dropped = true;
        try
        {
            await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_connStr) { Pooling = false }.ConnectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await PostgresKillHarness.ExecAsync(conn, _dropSql).ConfigureAwait(false);
        }
        catch
        {
            // DB may be restarting or being dropped.
        }
    }

    public async ValueTask DisposeAsync()
    {
        await ReleaseAndDropAsync().ConfigureAwait(false);
        await _lockHolder.DisposeAsync().ConfigureAwait(false);
    }
}

/// <summary>
/// Event-driven post-commit observer using PostgreSQL <c>LISTEN</c>/<c>NOTIFY</c>.
/// </summary>
internal sealed class PostCommitNotifyTrap : IAsyncDisposable
{
    private readonly string _connStr;
    private readonly NpgsqlConnection _listener;
    private readonly string _dropSql;
    private readonly TaskCompletionSource<string> _notified = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private bool _dropped;

    private PostCommitNotifyTrap(string connStr, NpgsqlConnection listener, string dropSql)
    {
        _connStr = connStr;
        _listener = listener;
        _dropSql = dropSql;
        _listener.Notification += (_, e) => _notified.TrySetResult(e.Payload);
    }

    public static async Task<PostCommitNotifyTrap> InstallAsync(string connStr, string instanceId)
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var channel = $"tamma_rk_saved_{suffix}";
        var fn = $"tamma_rk_notify_{suffix}";
        var trig = $"trg_rk_notify_{suffix}";
        var escapedId = instanceId.Replace("'", "''");
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW."Id" = '{escapedId}' THEN
                    PERFORM pg_notify('{channel}', NEW."Id");
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER "{trig}"
                AFTER UPDATE ON "Elsa"."WorkflowInstances"
                FOR EACH ROW EXECUTE FUNCTION "Elsa"."{fn}"();
            """;
        var dropSql = $"""
            DROP TRIGGER IF EXISTS "{trig}" ON "Elsa"."WorkflowInstances";
            DROP FUNCTION IF EXISTS "Elsa"."{fn}"();
            """;

        var listener = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString);
        await listener.OpenAsync().ConfigureAwait(false);
        try
        {
            await PostgresKillHarness.ExecAsync(listener, createSql).ConfigureAwait(false);
            await PostgresKillHarness.ExecAsync(listener, $"LISTEN {channel};").ConfigureAwait(false);
            return new PostCommitNotifyTrap(connStr, listener, dropSql);
        }
        catch
        {
            await listener.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public async Task WaitForCommitAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
        while (!_notified.Task.IsCompleted)
            await _listener.WaitAsync(cts.Token).ConfigureAwait(false);
        await _notified.Task.ConfigureAwait(false);
    }

    public async Task DropAsync()
    {
        if (_dropped) return;
        _dropped = true;
        try
        {
            await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(_connStr) { Pooling = false }.ConnectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await PostgresKillHarness.ExecAsync(conn, _dropSql).ConfigureAwait(false);
        }
        catch { }
    }

    public async ValueTask DisposeAsync()
    {
        await DropAsync().ConfigureAwait(false);
        await _listener.DisposeAsync().ConfigureAwait(false);
    }
}
