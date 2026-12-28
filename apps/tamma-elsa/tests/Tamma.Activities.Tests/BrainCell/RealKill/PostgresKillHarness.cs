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
    public const string CatalogTimedGateFlowId = "kill-catalog-timed";
    public const string CatalogDeliverRootFlowId = "kill-catalog-deliver-root";
    public const string CatalogDeliverParentFlowId = "kill-catalog-deliver-parent";
    public const string CatalogDeliverChildFlowId = "sample-kill-deliver-child";
    public const string CatalogDeliverFanOutFlowId = "kill-catalog-deliver-fanout";
    public const string CatalogDeliverLeafPushFlowId = "sample-kill-deliver-push";
    public const string CatalogDeliverLeafPrFlowId = "sample-kill-deliver-pr";
    public const string CatalogDeliverLeafMergeFlowId = "sample-kill-deliver-merge";
    public const string CatalogDeliverParentPrFlowId = "kill-catalog-deliver-parent-pr";
    public const string CatalogDeliverParentMergeFlowId = "kill-catalog-deliver-parent-merge";
    public const string CatalogDeliverPushThenPrFlowId = "kill-catalog-push-then-pr";
    public const string CatalogDeliverPrThenMergeFlowId = "kill-catalog-pr-then-merge";
    public const string CatalogDeliverChildPushThenPrFlowId = "sample-kill-push-then-pr";
    public const string CatalogDeliverParentPushThenPrFlowId = "kill-catalog-parent-push-then-pr";
    public const string SampleMainFlowId = "sample-main";
    public const string SamplePartFlowId = "sample-part";
    public const string SampleTurnFlowId = "sample-turn";
    public const string SampleTaskFlowId = "sample-task";
    public const string SampleTaskInnerFlowId = "sample-task-inner";
    public const string SampleOuterFlowId = "sample-outer";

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

    /// <summary>
    /// Creates a template database seeded through the real signed flow relay path
    /// (<see cref="LocalSignedFlowRelay"/>), so the real <c>Tamma.ElsaServer</c> binary verifies,
    /// seeds, and persists the initial signed flow list itself.
    /// </summary>
    public static async Task<PostgresKillHarness> CreateTestStoreTemplateAsync(
        LocalSignedFlowRelay relay, string testStoreServerDllPath, long expectedInitialSeq = 1)
    {
        var adminConnStr = RequireAdminConnectionString();
        var templateDbName = $"tamma_rk_st_{Guid.NewGuid():N}"[..24];
        var tplConnStr = WithDatabase(adminConnStr, templateDbName);

        await using (var admin = new NpgsqlConnection(adminConnStr))
        {
            await admin.OpenAsync().ConfigureAwait(false);
            await ExecAsync(admin, $"CREATE DATABASE \"{templateDbName}\";").ConfigureAwait(false);
        }

        try
        {
            var key = RealCellServerProcess.CreateTestCellKey();
            var storeConfig = relay.CreateConfig(testStoreServerDllPath);

            await using (var seedServer = RealCellServerProcess.Start(
                tplConnStr, key, resumeUnclaimed: true, cellId: "rk-tpl-store", flowStore: storeConfig))
            {
                await seedServer.WaitBasicHealthAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
                await WaitForElsaTablesAsync(tplConnStr, TimeSpan.FromSeconds(60)).ConfigureAwait(false);
                await seedServer.WaitReadyAsync(TimeSpan.FromSeconds(90)).ConfigureAwait(false);
                using var client = new SignedBridgeHttpClient(seedServer);
                var health = await client.GetHealthAsync().ConfigureAwait(false);
                health.FlowsSeq.Should().Be(expectedInitialSeq, "template server should seed the initial signed flow list");
                health.FlowsLastFailure.Should().BeNull();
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
        // Normalizes sample coded flow inputs for BrainFlowValidator.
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

        // Timed human gate catalog flow (60s deadline so the claim commits well before timeout; tests then advance the stored deadline under their own control).
        const string timedGateSpec = """
        {
          "stages": [
            { "stage_id": "first", "title": "First", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "ask", "title": "Ask", "role": "developer", "kind": "gate", "max_retries": 0, "timeout_seconds": 3600 },
            { "stage_id": "last", "title": "Last", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogTimedGateFlowId, timedGateSpec));

        // Delivery root flow (prep -> push -> after) for external-action and cancel-after-receipt proofs.
        const string deliverRootSpec = """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "push_step", "title": "Push", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "push" } },
            { "stage_id": "after", "title": "After", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogDeliverRootFlowId, deliverRootSpec));

        // Child flow with push followed by another stage (for cancel-after-child-receipt).
        const string deliverChildSpec = """
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "push_step", "title": "Push", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "push" } },
            { "stage_id": "after_child", "title": "After child", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogDeliverChildFlowId, deliverChildSpec, subflowContract: noInputsContract));

        var deliverParentSpec = $$"""
        {
          "stages": [
            { "stage_id": "start", "title": "Start", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "ok", "title": "Approve", "role": "developer", "kind": "gate", "max_retries": 0, "timeout": "none" },
            {
              "stage_id": "deliver",
              "title": "Deliver",
              "role": "developer",
              "kind": "work",
              "max_retries": 0,
              "sub_flow": { "workflow_id": "{{CatalogDeliverChildFlowId}}", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            },
            { "stage_id": "after", "title": "After", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogDeliverParentFlowId, deliverParentSpec) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [CatalogDeliverChildFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        // Child flows whose LAST step is push / open_pull_request / merge (and a 2-child for_each fan-out).
        static string LeafDeliverySpec(string actionKey) => $$"""
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "act", "title": "Deliver", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "{{actionKey}}" } }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogDeliverLeafPushFlowId, LeafDeliverySpec("push"), subflowContract: childContract));
        list.Add(MakeCatalogFlow(CatalogDeliverLeafPrFlowId, LeafDeliverySpec("open_pull_request"), subflowContract: noInputsContract));
        list.Add(MakeCatalogFlow(CatalogDeliverLeafMergeFlowId, LeafDeliverySpec("merge"), subflowContract: noInputsContract));

        var deliverFanOutSpec = $$"""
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
              "sub_flow": { "workflow_id": "{{CatalogDeliverLeafPushFlowId}}", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            },
            { "stage_id": "after", "title": "After", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogDeliverFanOutFlowId, deliverFanOutSpec) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [CatalogDeliverLeafPushFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        string MakeSingleParentSpec(string childId) => $$"""
        {
          "stages": [
            { "stage_id": "start", "title": "Start", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "ok", "title": "Approve", "role": "developer", "kind": "gate", "max_retries": 0, "timeout": "none" },
            {
              "stage_id": "deliver",
              "title": "Deliver",
              "role": "developer",
              "kind": "work",
              "max_retries": 0,
              "sub_flow": { "workflow_id": "{{childId}}", "version": "1.0.0", "inputs": {} },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            },
            { "stage_id": "after", "title": "After", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogDeliverParentPrFlowId, MakeSingleParentSpec(CatalogDeliverLeafPrFlowId)) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [CatalogDeliverLeafPrFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });
        list.Add(MakeCatalogFlow(CatalogDeliverParentMergeFlowId, MakeSingleParentSpec(CatalogDeliverLeafMergeFlowId)) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [CatalogDeliverLeafMergeFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        // Multi-step delivery chains (push -> open_pull_request, open_pull_request -> merge) for cancel tests.
        static string ChainedDeliverySpec(string firstAction, string secondAction) => $$"""
        {
          "stages": [
            { "stage_id": "prep", "title": "Prep", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "first_act", "title": "First deliver", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "{{firstAction}}" } },
            { "stage_id": "second_act", "title": "Second deliver", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "{{secondAction}}" } },
            { "stage_id": "after", "title": "After", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(CatalogDeliverPushThenPrFlowId, ChainedDeliverySpec("push", "open_pull_request")));
        list.Add(MakeCatalogFlow(CatalogDeliverPrThenMergeFlowId, ChainedDeliverySpec("open_pull_request", "merge")));
        list.Add(MakeCatalogFlow(CatalogDeliverChildPushThenPrFlowId, ChainedDeliverySpec("push", "open_pull_request"), subflowContract: noInputsContract));
        list.Add(MakeCatalogFlow(CatalogDeliverParentPushThenPrFlowId, MakeSingleParentSpec(CatalogDeliverChildPushThenPrFlowId)) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [CatalogDeliverChildPushThenPrFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        // Three-level nested catalog flow fixtures (sample-main -> sample-part -> sample-turn).
        var nestedScriptsDir = Path.Combine(AppContext.BaseDirectory, "BrainCell", "Fixtures", "nested-scripts");
        var sampleTurnSpec = File.ReadAllText(Path.Combine(nestedScriptsDir, "sample-turn.spec.json"));
        var sampleTurnContract = File.ReadAllText(Path.Combine(nestedScriptsDir, "sample-turn.contract.json"));
        var samplePartSpec = File.ReadAllText(Path.Combine(nestedScriptsDir, "sample-part.spec.json"));
        var samplePartContract = File.ReadAllText(Path.Combine(nestedScriptsDir, "sample-part.contract.json"));
        var sampleMainSpec = File.ReadAllText(Path.Combine(nestedScriptsDir, "sample-main.spec.json"));

        list.Add(MakeCatalogFlow(SampleTurnFlowId, sampleTurnSpec, subflowContract: sampleTurnContract));
        list.Add(MakeCatalogFlow(SamplePartFlowId, samplePartSpec, subflowContract: samplePartContract) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [SampleTurnFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });
        list.Add(MakeCatalogFlow(SampleMainFlowId, sampleMainSpec) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [SamplePartFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        // Neutral sample flows for nested flow-list tests: sample-task (client-startable),
        // sample-task-inner (same steps, subflow-only), and sample-outer (first step -> inner -> last step).
        const string sampleTaskSpec = """
        {
          "stages": [
            { "stage_id": "task_first", "title": "First task step", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "task_second", "title": "Second task step", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(SampleTaskFlowId, sampleTaskSpec));
        list.Add(MakeCatalogFlow(SampleTaskInnerFlowId, sampleTaskSpec, subflowContract: noInputsContract, flowVersion: "1.0.0", elsaVersion: 1));

        var sampleOuterSpec = $$"""
        {
          "stages": [
            { "stage_id": "outer_first", "title": "Outer first", "role": "developer", "kind": "work", "max_retries": 0 },
            {
              "stage_id": "run_inner",
              "title": "Run inner",
              "role": "developer",
              "kind": "work",
              "max_retries": 0,
              "sub_flow": { "workflow_id": "{{SampleTaskInnerFlowId}}", "version": "^1.0.0", "inputs": {} },
              "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" }
            },
            { "stage_id": "outer_last", "title": "Outer last", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        list.Add(MakeCatalogFlow(SampleOuterFlowId, sampleOuterSpec) with
        {
            Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
            {
                [SampleTaskInnerFlowId] = FlowSemVer.Parse("1.0.0"),
            },
        });

        return SampleSubFlows.WithEngines(list);
    }

    /// <summary>
    /// Builds <c>sample-task-inner@1.1.0</c> with a distinct step sequence (<c>task_v2_first</c> -&gt;
    /// <c>task_v2_extra</c> -&gt; <c>task_v2_last</c>) and SHA-256 alongside <c>1.0.0</c>.
    /// </summary>
    public static BrainFlowFile BuildSampleTaskInnerV110()
    {
        const string noInputsContract = """
        {
          "inputs": [],
          "outputs": [
            { "name": "status", "meaning": "Result.", "codes": ["done"] }
          ]
        }
        """;
        const string v110Spec = """
        {
          "stages": [
            { "stage_id": "task_v2_first", "title": "First task step v2", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "task_v2_extra", "title": "Extra task step v2", "role": "developer", "kind": "work", "max_retries": 0 },
            { "stage_id": "task_v2_last", "title": "Last task step v2", "role": "developer", "kind": "work", "max_retries": 0 }
          ]
        }
        """;
        return MakeCatalogFlow(SampleTaskInnerFlowId, v110Spec, subflowContract: noInputsContract, flowVersion: "1.1.0", elsaVersion: 2);
    }

    /// <summary>
    /// Returns a flow list containing both <c>sample-task-inner@1.0.0</c> and <c>sample-task-inner@1.1.0</c>
    /// (making <c>1.1.0</c> active) and updating <c>sample-outer@1.0.0</c>'s index <c>calls</c> pin for
    /// its <c>^1.0.0</c> range to <c>1.1.0</c>, while keeping <c>sample-outer@1.0.0</c>'s file bytes unchanged.
    /// </summary>
    public static BrainFlowFile[] BuildFlowListWithInnerV110(IReadOnlyList<BrainFlowFile> baseFlows)
    {
        var updated = new List<BrainFlowFile>(baseFlows.Count + 1);
        foreach (var file in baseFlows)
        {
            if (file.FlowId == SampleOuterFlowId)
            {
                updated.Add(file with
                {
                    Calls = new Dictionary<string, FlowSemVer>(StringComparer.Ordinal)
                    {
                        [SampleTaskInnerFlowId] = FlowSemVer.Parse("1.1.0"),
                    },
                });
            }
            else
            {
                updated.Add(file);
            }
        }
        updated.Add(BuildSampleTaskInnerV110());
        return SampleSubFlows.WithEngines(updated);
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

    private static BrainFlowFile MakeCatalogFlow(
        string id,
        string specJson,
        string? subflowContract = null,
        string flowVersion = "1.0.0",
        int elsaVersion = 1)
    {
        var spec = JsonSerializer.Deserialize<CatalogFlowSpec>(specJson)
            ?? throw new InvalidOperationException($"Invalid spec for {id}");
        var json = JsonNode.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson(
            id, id, new[] { "desktop", "saas" }, spec, flowVersion, elsaVersion))!.AsObject();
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
    /// Installs a <c>BEFORE UPDATE</c> trigger on <c>"Elsa"."tamma_brain_run_claims"</c> that blocks
    /// on a PostgreSQL advisory lock right before <c>TryClaimBookmarkAsync</c> writes
    /// <c>claimed_input_json</c> (before the claim transaction commits).
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeClaimInputUpdateTrapAsync(string connStr, string instanceId)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_clm_upd_{suffix}";
        var trig = $"trg_rk_clm_upd_{suffix}";
        var escaped = EscapeLiteral(instanceId);
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW.instance_id = '{escaped}'
                   AND NEW.claimed_input_json IS NOT NULL THEN
                    PERFORM pg_advisory_xact_lock({TriggerAdvisoryClassId}, {objId});
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER "{trig}"
                BEFORE UPDATE ON "Elsa"."tamma_brain_run_claims"
                FOR EACH ROW EXECUTE FUNCTION "Elsa"."{fn}"();
            """;
        var dropSql = $"""
            DROP TRIGGER IF EXISTS "{trig}" ON "Elsa"."tamma_brain_run_claims";
            DROP FUNCTION IF EXISTS "Elsa"."{fn}"();
            """;
        return TriggerTrap.InstallAsync(connStr, TriggerAdvisoryClassId, objId, createSql, dropSql);
    }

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
    /// Installs a <c>BEFORE INSERT</c> trigger on <c>"Elsa"."WorkflowInstances"</c> that blocks root
    /// instance creation mid-transaction (before the first root row commits).
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeRootInsertTrapAsync(string connStr)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_root_ins_{suffix}";
        var trig = $"trg_rk_root_ins_{suffix}";
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW."ParentWorkflowInstanceId" IS NULL THEN
                    PERFORM pg_advisory_xact_lock({TriggerAdvisoryClassId}, {objId});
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
    /// Installs a <c>BEFORE UPDATE</c> trigger on <c>"Elsa"."WorkflowInstances"</c> that blocks only
    /// when <paramref name="instanceId"/> transitions to <c>Status = 'Finished'</c>. Useful for
    /// interrupting cancel after a reconciled action receipt commits on a <c>Running</c> row and
    /// before the terminal cancel update commits.
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeInstanceFinishedUpdateTrapAsync(string connStr, string instanceId)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_wi_fin_{suffix}";
        var trig = $"trg_rk_wi_fin_{suffix}";
        var escaped = EscapeLiteral(instanceId);
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW."Id" = '{escaped}' AND NEW."Status" = 'Finished' THEN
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
    /// <paramref name="rootId"/> transitioning to <c>Status = 'Finished'</c> only AFTER at least one
    /// direct child of <paramref name="rootId"/> has already committed <c>Status = 'Finished'</c>
    /// (kill between descendant cancellation and root cancellation).
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeRootCancelAfterChildrenFinishedTrapAsync(string connStr, string rootId)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_root_can_{suffix}";
        var trig = $"trg_rk_root_can_{suffix}";
        var escaped = EscapeLiteral(rootId);
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW."Id" = '{escaped}'
                   AND NEW."Status" = 'Finished'
                   AND EXISTS (
                       SELECT 1 FROM "Elsa"."WorkflowInstances"
                       WHERE "ParentWorkflowInstanceId" = '{escaped}'
                         AND "Status" = 'Finished'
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
    /// Installs a post-commit <c>LISTEN</c>/<c>NOTIFY</c> observer on <c>"Elsa"."WorkflowInstances"</c>.
    /// PostgreSQL delivers the notification strictly AFTER the updating transaction commits.
    /// </summary>
    public static Task<PostCommitNotifyTrap> InstallAfterInstanceUpdateNotifyAsync(string connStr, string instanceId)
        => PostCommitNotifyTrap.InstallAsync(connStr, instanceId);

    /// <summary>
    /// Installs a post-commit <c>LISTEN</c>/<c>NOTIFY</c> observer firing after the first root
    /// instance row commits its initial suspended state (after the first <c>UPDATE</c> on a root row).
    /// </summary>
    public static Task<PostCommitNotifyTrap> InstallAfterFirstRootCommitNotifyAsync(string connStr)
        => PostCommitNotifyTrap.InstallForRootCommitAsync(connStr);

    // ── Direct PostgreSQL state verification (metadata only, zero content logged) ──

    public sealed record InstanceRowSnapshot(
        string Id,
        string Status,
        string SubStatus,
        DateTimeOffset CreatedAt,
        DesktopStepDirective? Directive);

    public sealed record PinnedSubflowSnapshot(
        string? Version,
        string DefinitionVersionId,
        string? Sha256);

    public sealed record InstanceFlowMetadata(
        string Id,
        string DefinitionId,
        string DefinitionVersionId,
        string? ParentInstanceId,
        string? FlowVersion,
        string? FlowSha256,
        IReadOnlyDictionary<string, PinnedSubflowSnapshot> PinnedSubflows);

    public static async Task<InstanceFlowMetadata?> GetInstanceFlowMetadataAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT "DefinitionId", "DefinitionVersionId", "ParentWorkflowInstanceId", "Data"
            FROM "Elsa"."WorkflowInstances"
            WHERE "Id" = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await r.ReadAsync().ConfigureAwait(false))
            return null;

        var defId = r.GetString(0);
        var defVerId = r.GetString(1);
        var parentId = r.IsDBNull(2) ? null : r.GetString(2);
        var data = r.IsDBNull(3) ? null : r.GetString(3);

        string? flowVersion = null;
        string? flowSha256 = null;
        var pinned = new Dictionary<string, PinnedSubflowSnapshot>(StringComparer.Ordinal);

        if (!string.IsNullOrWhiteSpace(data))
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.TryGetProperty("properties", out var props) && props.ValueKind == JsonValueKind.Object)
            {
                if (props.TryGetProperty(DesktopStepMailbox.FlowVersionProperty, out var fvEl))
                    flowVersion = ExtractJsonString(fvEl);
                if (props.TryGetProperty(ElsaBrainCellBridgeService.PropFlowSha256, out var shaEl))
                    flowSha256 = ExtractJsonString(shaEl);
                if (props.TryGetProperty(ElsaBrainCellBridgeService.PropSubflows, out var subEl)
                    && ExtractJsonString(subEl) is { Length: > 0 } subJson)
                {
                    using var subDoc = JsonDocument.Parse(subJson);
                    if (subDoc.RootElement.ValueKind == JsonValueKind.Object)
                    {
                        foreach (var entry in subDoc.RootElement.EnumerateObject())
                        {
                            if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                            var ver = entry.Value.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                            var dvi = entry.Value.TryGetProperty("definition_version_id", out var d) && d.ValueKind == JsonValueKind.String ? d.GetString()! : string.Empty;
                            var sha = entry.Value.TryGetProperty("sha256", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
                            pinned[entry.Name] = new PinnedSubflowSnapshot(ver, dvi, sha);
                        }
                    }
                }
            }
        }

        return new InstanceFlowMetadata(instanceId, defId, defVerId, parentId, flowVersion, flowSha256, pinned);

        static string? ExtractJsonString(JsonElement el)
            => el.ValueKind == JsonValueKind.String ? el.GetString()
                : el.ValueKind == JsonValueKind.Object && el.TryGetProperty("_value", out var inner) && inner.ValueKind == JsonValueKind.String ? inner.GetString()
                : el.ValueKind == JsonValueKind.Object && el.TryGetProperty("value", out var inner2) && inner2.ValueKind == JsonValueKind.String ? inner2.GetString()
                : null;
    }

    public static async Task<InstanceRowSnapshot?> GetInstanceSnapshotAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT "Status", "SubStatus", "CreatedAt", "Data"
            FROM "Elsa"."WorkflowInstances"
            WHERE "Id" = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await r.ReadAsync().ConfigureAwait(false))
            return null;
        var status = r.GetString(0);
        var subStatus = r.IsDBNull(1) ? string.Empty : r.GetString(1);
        var createdAt = r.GetFieldValue<DateTimeOffset>(2);
        var data = r.IsDBNull(3) ? null : r.GetString(3);
        DesktopStepDirective? directive = null;
        if (!string.IsNullOrWhiteSpace(data))
        {
            using var doc = JsonDocument.Parse(data);
            if (doc.RootElement.TryGetProperty("properties", out var props)
                && props.TryGetProperty(DesktopStepMailbox.DirectiveProperty, out var dirProp))
            {
                var raw = dirProp.ValueKind == JsonValueKind.String ? dirProp.GetString() : dirProp.GetRawText();
                directive = DesktopStepMailbox.Read(raw);
            }
        }
        return new InstanceRowSnapshot(instanceId, status, subStatus, createdAt, directive);
    }

    public static async Task<List<string>> GetAllInstanceIdsAsync(string connStr)
    {
        var ids = new List<string>();
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT "Id" FROM "Elsa"."WorkflowInstances"
            ORDER BY "Id";
            """, conn);
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        while (await r.ReadAsync().ConfigureAwait(false))
            ids.Add(r.GetString(0));
        return ids;
    }

    public static async Task<bool> ClaimInputContainsAsync(string connStr, string instanceId, string needle)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT claimed_input_json IS NOT NULL AND position(@needle in claimed_input_json) > 0
            FROM "Elsa"."tamma_brain_run_claims"
            WHERE instance_id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("needle", needle);
        var res = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        return res is bool b && b;
    }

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

    public static async Task<long?> GetClaimAcceptedAtMsAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT claimed_input_json
            FROM "Elsa"."tamma_brain_run_claims"
            WHERE instance_id = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        var raw = await cmd.ExecuteScalarAsync().ConfigureAwait(false) as string;
        if (string.IsNullOrWhiteSpace(raw))
            return null;
        using var doc = JsonDocument.Parse(raw);
        if (!doc.RootElement.TryGetProperty(DesktopStepMailbox.InputHumanAcceptedAtMs, out var prop))
            return null;
        return prop.ValueKind == JsonValueKind.String
            && long.TryParse(prop.GetString(), System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? parsed
            : prop.ValueKind == JsonValueKind.Number && prop.TryGetInt64(out var n)
                ? n
                : null;
    }

    /// <summary>
    /// Rewrites every stored deadline copy for a parked human wait (activity property
    /// <c>Tamma:BrainCell:WaitExpiresAtMs</c>, directive <c>expires_at_ms</c>, and any
    /// <c>Elsa.Delay</c> bookmark <c>resumeAt</c>) to <paramref name="newExpiresAtMs"/> so a test
    /// can make the claim durable well ahead of a long timeout and then move the deadline under
    /// deterministic test control.
    /// </summary>
    internal static (string UpdatedStateJson, string? UpdatedDelayPayloadJson) RewriteTimedWaitDeadlineJson(
        string stateJson, string? delayPayloadJson, long newExpiresAtMs)
    {
        var newResumeAt = DateTimeOffset.FromUnixTimeMilliseconds(newExpiresAtMs).ToString("O");
        var root = JsonNode.Parse(stateJson)!.AsObject();

        // 1. Update WorkflowState.Properties["Tamma:BrainCell:Directive"].ExpiresAtMs using the exact mailbox codec
        if (TryGetPropertyIgnoreCase(root, "properties", out var propsNode) && propsNode is JsonObject propsObj
            && propsObj.TryGetPropertyValue(DesktopStepMailbox.DirectiveProperty, out var dirNode) && dirNode is not null)
        {
            var dirJson = dirNode is JsonValue dv && dv.TryGetValue<string>(out var rawStr)
                ? rawStr
                : dirNode.ToJsonString();
            var parsed = DesktopStepMailbox.Read(dirJson)
                ?? throw new InvalidOperationException("Directive could not be parsed while rewriting timed wait deadline.");
            propsObj[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(parsed with { ExpiresAtMs = newExpiresAtMs });
        }

        // 2. Recursively rewrite every "Tamma:BrainCell:WaitExpiresAtMs" property (e.g. inside ActivityExecutionContexts)
        var rewroteWaitExpires = RewriteWaitExpiresAtMsRecursive(root, newExpiresAtMs);
        if (!rewroteWaitExpires)
            throw new InvalidOperationException("Tamma:BrainCell:WaitExpiresAtMs property was not found in WorkflowState JSON.");

        // 3. Recursively rewrite every "resumeAt" field inside Elsa.Delay bookmarks in WorkflowState
        var rewroteStateDelay = RewriteDelayBookmarkResumeAtRecursive(root, newResumeAt);
        if (!rewroteStateDelay)
            throw new InvalidOperationException("Elsa.Delay bookmark resumeAt was not found in WorkflowState JSON.");

        string? updatedDelay = null;
        if (!string.IsNullOrWhiteSpace(delayPayloadJson))
        {
            var delayObj = JsonNode.Parse(delayPayloadJson)!;
            if (!RewriteResumeAtRecursive(delayObj, newResumeAt))
                throw new InvalidOperationException("resumeAt was not found in Elsa.Delay SerializedPayload JSON.");
            updatedDelay = delayObj.ToJsonString();
        }

        return (root.ToJsonString(), updatedDelay);

        static bool TryGetPropertyIgnoreCase(JsonObject obj, string name, out JsonNode? value)
        {
            foreach (var kv in obj)
            {
                if (string.Equals(kv.Key, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = kv.Value;
                    return true;
                }
            }
            value = null;
            return false;
        }

        static void SetExistingOrCamelCase(JsonObject obj, string camelName, string newValue)
        {
            foreach (var kv in obj.ToList())
            {
                if (string.Equals(kv.Key, camelName, StringComparison.OrdinalIgnoreCase))
                {
                    obj[kv.Key] = newValue;
                    return;
                }
            }
            obj[camelName] = newValue;
        }

        static bool RewriteDelayBookmarkResumeAtRecursive(JsonNode? node, string newResumeAtValue)
        {
            var found = false;
            if (node is JsonObject obj)
            {
                if (TryGetPropertyIgnoreCase(obj, "name", out var nameNode)
                    && nameNode is JsonValue nv
                    && nv.TryGetValue<string>(out var nameStr)
                    && string.Equals(nameStr, "Elsa.Delay", StringComparison.Ordinal))
                {
                    if (RewriteResumeAtRecursive(obj, newResumeAtValue))
                        found = true;
                }
                else
                {
                    foreach (var kv in obj.ToList())
                    {
                        if (RewriteDelayBookmarkResumeAtRecursive(kv.Value, newResumeAtValue))
                            found = true;
                    }
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (RewriteDelayBookmarkResumeAtRecursive(item, newResumeAtValue))
                        found = true;
                }
            }
            return found;
        }

        static bool RewriteResumeAtRecursive(JsonNode? node, string newResumeAtValue)
        {
            var found = false;
            if (node is JsonObject obj)
            {
                foreach (var kv in obj.ToList())
                {
                    if (string.Equals(kv.Key, "resumeAt", StringComparison.OrdinalIgnoreCase))
                    {
                        obj[kv.Key] = newResumeAtValue;
                        found = true;
                    }
                    else if (RewriteResumeAtRecursive(kv.Value, newResumeAtValue))
                    {
                        found = true;
                    }
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (RewriteResumeAtRecursive(item, newResumeAtValue))
                        found = true;
                }
            }
            return found;
        }

        static bool RewriteWaitExpiresAtMsRecursive(JsonNode? node, long value)
        {
            var found = false;
            if (node is JsonObject obj)
            {
                foreach (var kv in obj.ToList())
                {
                    if (string.Equals(kv.Key, "Tamma:BrainCell:WaitExpiresAtMs", StringComparison.Ordinal))
                    {
                        if (kv.Value is JsonObject wrapped)
                        {
                            var updatedInner = false;
                            foreach (var inner in wrapped.ToList())
                            {
                                if (string.Equals(inner.Key, "value", StringComparison.OrdinalIgnoreCase)
                                    || string.Equals(inner.Key, "_value", StringComparison.OrdinalIgnoreCase))
                                {
                                    wrapped[inner.Key] = value;
                                    updatedInner = true;
                                }
                            }
                            if (!updatedInner) obj[kv.Key] = value;
                        }
                        else if (kv.Value is JsonValue jv && jv.TryGetValue<string>(out _))
                        {
                            obj[kv.Key] = value.ToString(System.Globalization.CultureInfo.InvariantCulture);
                        }
                        else
                        {
                            obj[kv.Key] = value;
                        }
                        found = true;
                    }
                    else
                    {
                        if (RewriteWaitExpiresAtMsRecursive(kv.Value, value))
                            found = true;
                    }
                }
            }
            else if (node is JsonArray arr)
            {
                foreach (var item in arr)
                {
                    if (RewriteWaitExpiresAtMsRecursive(item, value))
                        found = true;
                }
            }
            return found;
        }
    }

    public static async Task ShortenTimedWaitDeadlineAfterClaimAsync(string connStr, string instanceId, long newExpiresAtMs)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var tx = await conn.BeginTransactionAsync().ConfigureAwait(false);

        string data;
        await using (var sel = new NpgsqlCommand("""
            SELECT "Data" FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id;
            """, conn, tx))
        {
            sel.Parameters.AddWithValue("id", instanceId);
            data = (await sel.ExecuteScalarAsync().ConfigureAwait(false) as string)
                ?? throw new InvalidOperationException($"Instance '{instanceId}' has no Data.");
        }

        string? delayBmId = null;
        string? delayPayload = null;
        await using (var selBm = new NpgsqlCommand("""
            SELECT "Id", "SerializedPayload" FROM "Elsa"."Bookmarks"
            WHERE "WorkflowInstanceId" = @id AND "Name" = 'Elsa.Delay'
            LIMIT 1;
            """, conn, tx))
        {
            selBm.Parameters.AddWithValue("id", instanceId);
            await using var r = await selBm.ExecuteReaderAsync().ConfigureAwait(false);
            if (await r.ReadAsync().ConfigureAwait(false))
            {
                delayBmId = r.GetString(0);
                delayPayload = r.IsDBNull(1) ? null : r.GetString(1);
            }
        }

        var (updatedData, updatedDelayPayload) = RewriteTimedWaitDeadlineJson(data, delayPayload, newExpiresAtMs);

        await using (var upd = new NpgsqlCommand("""
            UPDATE "Elsa"."WorkflowInstances"
            SET "Data" = @data, "DataCompressionAlgorithm" = NULL
            WHERE "Id" = @id;
            """, conn, tx))
        {
            upd.Parameters.AddWithValue("id", instanceId);
            upd.Parameters.AddWithValue("data", updatedData);
            await upd.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        if (delayBmId is not null && updatedDelayPayload is not null)
        {
            await using var updBm = new NpgsqlCommand("""
                UPDATE "Elsa"."Bookmarks"
                SET "SerializedPayload" = @payload
                WHERE "Id" = @bmId;
                """, conn, tx);
            updBm.Parameters.AddWithValue("bmId", delayBmId);
            updBm.Parameters.AddWithValue("payload", updatedDelayPayload);
            await updBm.ExecuteNonQueryAsync().ConfigureAwait(false);
        }

        await tx.CommitAsync().ConfigureAwait(false);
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

    public static async Task<string?> GetDelayBookmarkIdAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT "Id" FROM "Elsa"."Bookmarks"
            WHERE "WorkflowInstanceId" = @id AND "Name" = 'Elsa.Delay'
            LIMIT 1;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        return (await cmd.ExecuteScalarAsync().ConfigureAwait(false)) as string;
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

    public static async Task CorruptInstanceDataAsync(string connStr, string instanceId, string rawData)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""UPDATE "Elsa"."WorkflowInstances" SET "Data" = @data, "DataCompressionAlgorithm" = NULL WHERE "Id" = @id;""", conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        cmd.Parameters.AddWithValue("data", rawData);
        await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Installs a <c>BEFORE UPDATE</c> trigger on <c>"Elsa"."WorkflowInstances"</c> that lets Elsa's
    /// <c>client.CancelAsync</c> commit (<c>Status = 'Finished'</c>, no <c>run.cancelled</c> event yet)
    /// and blocks the bridge's subsequent <c>EndAndMarkAsync</c> update containing <c>run.cancelled</c>.
    /// </summary>
    public static Task<TriggerTrap> InstallBeforeBridgeCancelEndUpdateTrapAsync(string connStr, string instanceId)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_br_can_{suffix}";
        var trig = $"trg_rk_br_can_{suffix}";
        var escaped = EscapeLiteral(instanceId);
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW."Id" = '{escaped}'
                   AND NEW."Status" = 'Finished'
                   AND position('run.cancelled' in COALESCE(NEW."Data", '')) > 0 THEN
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
    /// Writes <see cref="ElsaBrainCellBridgeService.PropCancelRequested"/> directly onto a stored
    /// workflow instance's JSON properties (used to plant a canary cancel run before booting an observer cell).
    /// </summary>
    public static async Task SetCancelRequestedMarkAsync(string connStr, string instanceId, string reason = "cancelled")
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        string? data;
        await using (var sel = new NpgsqlCommand("""SELECT "Data" FROM "Elsa"."WorkflowInstances" WHERE "Id" = @id;""", conn))
        {
            sel.Parameters.AddWithValue("id", instanceId);
            data = (await sel.ExecuteScalarAsync().ConfigureAwait(false)) as string;
        }
        var root = JsonNode.Parse(data ?? throw new InvalidOperationException($"Missing Data for {instanceId}"))!.AsObject();
        var props = root["properties"]?.AsObject() ?? new JsonObject();
        root["properties"] = props;
        props[ElsaBrainCellBridgeService.PropCancelRequested] = reason;
        await using var upd = new NpgsqlCommand("""UPDATE "Elsa"."WorkflowInstances" SET "Data" = @data, "DataCompressionAlgorithm" = NULL WHERE "Id" = @id;""", conn);
        upd.Parameters.AddWithValue("id", instanceId);
        upd.Parameters.AddWithValue("data", root.ToJsonString());
        await upd.ExecuteNonQueryAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Waits deterministically until <paramref name="instanceId"/> reaches the expected Status,
    /// optional SubStatus, and optional Directive ReasonCode in the same persisted snapshot.
    /// </summary>
    public static async Task WaitUntilInstanceStatusAsync(
        string connStr,
        string instanceId,
        string expectedStatus,
        string? expectedSubStatus = null,
        TimeSpan? timeout = null,
        string? expectedDirectiveReasonCode = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snap = await GetInstanceSnapshotAsync(connStr, instanceId).ConfigureAwait(false);
            if (snap is not null
                && string.Equals(snap.Status, expectedStatus, StringComparison.Ordinal)
                && (expectedSubStatus is null || string.Equals(snap.SubStatus, expectedSubStatus, StringComparison.Ordinal))
                && (expectedDirectiveReasonCode is null
                    || string.Equals(snap.Directive?.ReasonCode, expectedDirectiveReasonCode, StringComparison.Ordinal)))
                return;
            await Task.Delay(25).ConfigureAwait(false);
        }
        throw new TimeoutException(
            $"Timed out waiting for instance '{instanceId}' to reach Status='{expectedStatus}', SubStatus='{expectedSubStatus ?? "*"}', ReasonCode='{expectedDirectiveReasonCode ?? "*"}'.");
    }

    /// <summary>Elsa writes no algorithm or the name <c>None</c> for data that is not compressed.</summary>
    private static bool IsUncompressed(string? algorithm)
        => string.IsNullOrEmpty(algorithm) || string.Equals(algorithm, "None", StringComparison.OrdinalIgnoreCase);

    /// <summary>Read the sample workflow state for comparison.</summary>
    public static async Task<CatalogFlowState> GetCatalogFlowStateAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            SELECT "Data", "DataCompressionAlgorithm"
            FROM "Elsa"."WorkflowInstances"
            WHERE "Id" = @id;
            """, conn);
        cmd.Parameters.AddWithValue("id", instanceId);
        await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
        if (!await r.ReadAsync().ConfigureAwait(false))
            throw new InvalidOperationException($"Workflow instance '{instanceId}' was not found in \"Elsa\".\"WorkflowInstances\".");
        var data = r.IsDBNull(0) ? null : r.GetString(0);
        var compression = r.IsDBNull(1) ? null : r.GetString(1);
        if (!IsUncompressed(compression))
            throw new InvalidOperationException($"Workflow instance '{instanceId}' Data is compressed ('{compression}'); harness expects uncompressed JSON.");
        if (string.IsNullOrWhiteSpace(data))
            throw new InvalidOperationException($"Workflow instance '{instanceId}' Data column is empty.");

        using var doc = JsonDocument.Parse(data);
        return ExtractCatalogFlowState(doc.RootElement);
    }

    internal static CatalogFlowState ExtractCatalogFlowState(JsonElement root, string variableId = "state")
    {
        const string varsKey = Elsa.Workflows.WorkflowInstanceStorageDriver.VariablesDictionaryStateKey;
        if (root.ValueKind != JsonValueKind.Object
            || !TryGetPropertyIgnoreCase(root, "activityExecutionContexts", out var aecsRaw))
            throw new InvalidOperationException("WorkflowState JSON is missing 'activityExecutionContexts'.");

        JsonElement aecsArray;
        if (aecsRaw.ValueKind == JsonValueKind.Array)
            aecsArray = aecsRaw;
        else if (aecsRaw.ValueKind == JsonValueKind.Object
            && TryGetPropertyIgnoreCase(aecsRaw, "$values", out var valuesEl)
            && valuesEl.ValueKind == JsonValueKind.Array)
            aecsArray = valuesEl;
        else
            throw new InvalidOperationException($"WorkflowState 'activityExecutionContexts' must be an array or $values wrapper, got {aecsRaw.ValueKind}.");

        var rootContexts = new List<JsonElement>();
        foreach (var ctx in aecsArray.EnumerateArray())
        {
            if (ctx.ValueKind != JsonValueKind.Object)
                continue;
            if (!TryGetPropertyIgnoreCase(ctx, "parentContextId", out var parentId)
                || parentId.ValueKind == JsonValueKind.Null)
                rootContexts.Add(ctx);
        }

        if (rootContexts.Count == 0)
            throw new InvalidOperationException("WorkflowState JSON has no root activity execution context (parentContextId == null).");
        if (rootContexts.Count > 1)
            throw new InvalidOperationException($"WorkflowState JSON has {rootContexts.Count} root activity execution contexts; expected exactly 1.");

        var rootCtx = rootContexts[0];
        if (!TryGetPropertyIgnoreCase(rootCtx, "properties", out var props)
            || props.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException("Root activity execution context is missing the 'properties' object.");

        if (!TryGetPropertyIgnoreCase(props, varsKey, out var varsRaw))
            throw new InvalidOperationException($"Root activity execution context properties is missing the '{varsKey}' dictionary.");

        if (varsRaw.ValueKind != JsonValueKind.Object)
            throw new InvalidOperationException($"Root activity execution context properties['{varsKey}'] must be an object, got {varsRaw.ValueKind}.");

        var matches = new List<(string Key, JsonElement Value)>();
        foreach (var entry in varsRaw.EnumerateObject())
        {
            if (string.Equals(entry.Name, variableId, StringComparison.Ordinal))
                matches.Add((entry.Name, entry.Value));
        }

        if (matches.Count == 0)
            throw new InvalidOperationException($"Workflow variable '{variableId}' was not found in root activity execution context properties['{varsKey}'].");
        if (matches.Count > 1)
            throw new InvalidOperationException(
                $"Workflow variable '{variableId}' is ambiguous in root activity execution context properties['{varsKey}'] ({matches.Count} entries).");

        var rawVal = UnwrapValueObject(matches[0].Value);
        if (rawVal.ValueKind != JsonValueKind.String)
            throw new InvalidOperationException($"Workflow variable '{matches[0].Key}' must be a JSON string, got {rawVal.ValueKind}.");

        return CatalogFlowPolicy.Deserialize(rawVal.GetString());

        static bool TryGetPropertyIgnoreCase(JsonElement obj, string name, out JsonElement value)
        {
            foreach (var prop in obj.EnumerateObject())
            {
                if (string.Equals(prop.Name, name, StringComparison.OrdinalIgnoreCase))
                {
                    value = prop.Value;
                    return true;
                }
            }
            value = default;
            return false;
        }

        static JsonElement UnwrapValueObject(JsonElement el)
        {
            if (el.ValueKind != JsonValueKind.Object)
                return el;
            foreach (var prop in el.EnumerateObject())
            {
                if (string.Equals(prop.Name, "_value", StringComparison.OrdinalIgnoreCase)
                    || string.Equals(prop.Name, "value", StringComparison.OrdinalIgnoreCase))
                    return prop.Value;
            }
            return el;
        }
    }

    internal static readonly (string Table, string Column, string[] AllowedDataTypes)[] RequiredSchemaColumns =
    {
        ("WorkflowInstances", "Id", new[] { "text", "character varying" }),
        ("WorkflowInstances", "ParentWorkflowInstanceId", new[] { "text", "character varying" }),
        ("WorkflowInstances", "Status", new[] { "text", "character varying" }),
        ("WorkflowInstances", "SubStatus", new[] { "text", "character varying" }),
        ("WorkflowInstances", "CreatedAt", new[] { "timestamp with time zone" }),
        ("WorkflowInstances", "UpdatedAt", new[] { "timestamp with time zone" }),
        ("WorkflowInstances", "Data", new[] { "text", "character varying" }),
        ("WorkflowInstances", "DataCompressionAlgorithm", new[] { "text", "character varying" }),
        ("Bookmarks", "Id", new[] { "text", "character varying" }),
        ("Bookmarks", "WorkflowInstanceId", new[] { "text", "character varying" }),
        ("tamma_brain_run_claims", "instance_id", new[] { "text" }),
        ("tamma_brain_run_claims", "generation", new[] { "bigint" }),
        ("tamma_brain_run_claims", "claimed_bookmark_id", new[] { "text" }),
        ("tamma_brain_run_claims", "claimed_input_json", new[] { "text" }),
    };

    internal static void ValidateRequiredSchemaColumns(IReadOnlyDictionary<(string Table, string Column), string> existingColumns)
    {
        var missing = RequiredSchemaColumns
            .Where(c => !existingColumns.ContainsKey((c.Table, c.Column)))
            .ToList();
        if (missing.Count > 0)
            throw new InvalidOperationException(
                "Harness compatibility check failed — harness does not fit this engine version: missing required column(s): "
                + string.Join(", ", missing.Select(m => $"\"Elsa\".\"{m.Table}\".\"{m.Column}\"")));

        var wrongTypes = new List<string>();
        foreach (var (table, column, allowedTypes) in RequiredSchemaColumns)
        {
            var actualType = existingColumns[(table, column)];
            if (!allowedTypes.Contains(actualType, StringComparer.OrdinalIgnoreCase))
            {
                wrongTypes.Add(
                    $"\"Elsa\".\"{table}\".\"{column}\" (expected {string.Join(" or ", allowedTypes)}, got '{actualType}')");
            }
        }
        if (wrongTypes.Count > 0)
            throw new InvalidOperationException(
                "Harness compatibility check failed — harness does not fit this engine version: incompatible column type(s): "
                + string.Join(", ", wrongTypes));
    }

    /// <summary>Check the harness against a newly started sample workflow.</summary>
    public static async Task VerifyHarnessCompatibilityAsync(
        string connStr,
        string startedInstanceId,
        string expectedBookmarkId,
        string expectedWorkflowId,
        string expectedStageId)
    {
        static Exception Mismatch(string detail, Exception? inner = null)
            => new InvalidOperationException(
                $"Harness compatibility check failed — harness does not fit this engine version: {detail}", inner);

        try
        {
            await using var conn = new NpgsqlConnection(connStr);
            await conn.OpenAsync().ConfigureAwait(false);

            var existingColumns = new Dictionary<(string Table, string Column), string>();
            await using (var colCmd = new NpgsqlCommand("""
                SELECT table_name, column_name, data_type
                FROM information_schema.columns
                WHERE table_schema = 'Elsa';
                """, conn))
            await using (var r = await colCmd.ExecuteReaderAsync().ConfigureAwait(false))
            {
                while (await r.ReadAsync().ConfigureAwait(false))
                    existingColumns[(r.GetString(0), r.GetString(1))] = r.GetString(2);
            }

            ValidateRequiredSchemaColumns(existingColumns);

            // Exercise every harness reader on the newly started probe run.
            var snapshot = await GetInstanceSnapshotAsync(connStr, startedInstanceId).ConfigureAwait(false);
            if (snapshot is null)
                throw Mismatch($"GetInstanceSnapshotAsync returned null for freshly started instance '{startedInstanceId}'.");
            if (!string.Equals(snapshot.Status, "Running", StringComparison.Ordinal))
                throw Mismatch($"expected probe instance Status='Running', got '{snapshot.Status}'.");
            if (snapshot.Directive is null
                || snapshot.Directive.Kind != DesktopDirectiveKinds.Execute
                || snapshot.Directive.StageId != expectedStageId
                || snapshot.Directive.BookmarkId != expectedBookmarkId)
                throw Mismatch($"GetInstanceSnapshotAsync directive did not match expected execute step '{expectedStageId}'.");

            var (claimGen, claimedBookmarkId, hasClaimedInput) = await GetClaimRowAsync(connStr, startedInstanceId).ConfigureAwait(false);
            if (!claimGen.HasValue)
                throw Mismatch($"GetClaimRowAsync found no claim row for freshly started instance '{startedInstanceId}'.");
            if (claimedBookmarkId is not null || hasClaimedInput)
                throw Mismatch($"GetClaimRowAsync found unexpected pending claim state on freshly started instance '{startedInstanceId}'.");

            var flowState = await GetCatalogFlowStateAsync(connStr, startedInstanceId).ConfigureAwait(false);
            if (!string.Equals(flowState.WorkflowId, expectedWorkflowId, StringComparison.Ordinal)
                || !string.Equals(flowState.CurrentStageId, expectedStageId, StringComparison.Ordinal))
                throw Mismatch($"GetCatalogFlowStateAsync returned '{flowState.WorkflowId}' at '{flowState.CurrentStageId}' instead of '{expectedWorkflowId}' at '{expectedStageId}'.");

            var bookmarks = await GetBookmarkIdsAsync(connStr, startedInstanceId).ConfigureAwait(false);
            if (!bookmarks.Contains(expectedBookmarkId, StringComparer.Ordinal))
                throw Mismatch($"expected bookmark '{expectedBookmarkId}' was not found in \"Elsa\".\"Bookmarks\".");
        }
        catch (InvalidOperationException ex) when (ex.Message.StartsWith("Harness compatibility check failed", StringComparison.Ordinal))
        {
            throw;
        }
        catch (Exception ex) when (ex is PostgresException or JsonException or InvalidOperationException or FormatException or InvalidCastException)
        {
            throw Mismatch($"{ex.GetType().Name}: {ex.Message}", ex);
        }
    }

    /// <summary>Backdate the selected test instances.</summary>
    public static async Task BackdateInstanceTimestampsAsync(
        string connStr, IReadOnlyCollection<string> instanceIds, TimeSpan age)
    {
        if (instanceIds.Count == 0) return;
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("""
            UPDATE "Elsa"."WorkflowInstances"
            SET "CreatedAt" = NOW() - @age,
                "UpdatedAt" = NOW() - @age
            WHERE "Id" = ANY(@ids);
            """, conn);
        cmd.Parameters.AddWithValue("age", age);
        cmd.Parameters.AddWithValue("ids", instanceIds.ToArray());
        var updated = await cmd.ExecuteNonQueryAsync().ConfigureAwait(false);
        updated.Should().Be(instanceIds.Count, "every target workflow instance row must exist when backdating timestamps");
    }

    /// <summary>Mark a workflow instance as having an interrupted cancel request so the cancel-recovery sweep finishes it.</summary>
    public static async Task MarkInterruptedCancelAsync(string connStr, string instanceId)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);
        string data;
        await using (var select = new NpgsqlCommand("""
            SELECT "Data", "DataCompressionAlgorithm"
            FROM "Elsa"."WorkflowInstances"
            WHERE "Id" = @id;
            """, conn))
        {
            select.Parameters.AddWithValue("id", instanceId);
            await using var r = await select.ExecuteReaderAsync().ConfigureAwait(false);
            if (!await r.ReadAsync().ConfigureAwait(false))
                throw new InvalidOperationException($"Workflow instance '{instanceId}' was not found.");
            var compression = r.IsDBNull(1) ? null : r.GetString(1);
            if (!IsUncompressed(compression))
                throw new InvalidOperationException($"Expected uncompressed Data for '{instanceId}', got '{compression}'.");
            data = r.GetString(0);
        }

        var root = System.Text.Json.Nodes.JsonNode.Parse(data)?.AsObject()
            ?? throw new InvalidOperationException($"Workflow instance '{instanceId}' Data is not a JSON object.");
        var propsKey = root.ContainsKey("properties") ? "properties" : "Properties";
        var props = root[propsKey]?.AsObject() ?? new System.Text.Json.Nodes.JsonObject();
        props[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
        root[propsKey] = props;

        await using var update = new NpgsqlCommand("""
            UPDATE "Elsa"."WorkflowInstances"
            SET "Data" = @data
            WHERE "Id" = @id;
            """, conn);
        update.Parameters.AddWithValue("data", root.ToJsonString());
        update.Parameters.AddWithValue("id", instanceId);
        var updated = await update.ExecuteNonQueryAsync().ConfigureAwait(false);
        updated.Should().Be(1);
    }

    /// <summary>Wait for the selected test instance to disappear.</summary>
    public static async Task WaitUntilInstanceDeletedAsync(
        string connStr, string instanceId, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        while (DateTimeOffset.UtcNow < deadline)
        {
            var snap = await GetInstanceSnapshotAsync(connStr, instanceId).ConfigureAwait(false);
            if (snap is null)
                return;
            await Task.Delay(25).ConfigureAwait(false);
        }
        throw new TimeoutException($"Timed out waiting for instance '{instanceId}' to be deleted from PostgreSQL.");
    }

    /// <summary>
    /// Clones <paramref name="templateInstanceId"/> into <paramref name="count"/> running filler rows
    /// with IDs <c>{idPrefix}000</c> .. <c>{idPrefix}{count-1:D3}</c> belonging to an unrelated tenant
    /// so <c>ReadRunningSnapshotAsync</c> (batch size 200) must read across multiple batches.
    /// Copies every column (including <c>IncidentCount</c>) from the template row via
    /// <c>jsonb_populate_record</c>.
    /// </summary>
    public static async Task InsertRunningFillerInstancesAsync(
        string connStr, string templateInstanceId, string idPrefix, int count)
    {
        await using var conn = new NpgsqlConnection(connStr);
        await conn.OpenAsync().ConfigureAwait(false);

        string data;
        await using (var sel = new NpgsqlCommand("""
            SELECT "Data"
            FROM "Elsa"."WorkflowInstances"
            WHERE "Id" = @id;
            """, conn))
        {
            sel.Parameters.AddWithValue("id", templateInstanceId);
            data = (await sel.ExecuteScalarAsync().ConfigureAwait(false) as string)
                ?? throw new InvalidOperationException($"Template instance '{templateInstanceId}' not found.");
        }

        var baseJson = JsonNode.Parse(data)!.AsObject();
        var baseProps = baseJson["properties"]!.AsObject();
        const string fillerTenant = "00000000-0000-0000-0000-00000000f111";
        const string fillerSeat = "seat-rk-filler";
        var fillerPool = baseProps[ElsaBrainCellBridgeService.PropPool]?.GetValue<string>() ?? CellPool.Desktop.ToWire();
        var fillerSeatHash = SeatErasureKeys.ComputeSeatHash(fillerPool, fillerTenant, fillerSeat);
        baseProps[ElsaBrainCellBridgeService.PropTenant] = fillerTenant;
        baseProps[ElsaBrainCellBridgeService.PropSeat] = fillerSeat;

        await using var tx = await conn.BeginTransactionAsync().ConfigureAwait(false);
        await using var insOwner = new NpgsqlCommand($"""
            INSERT INTO "Elsa"."{PostgresSeatErasureStore.OwnersTableName}"
                (instance_id, root_id, pool, tenant_id, seat_id, seat_hash, created_at)
            VALUES (@id, @id, @pool, @tenant, @seat, @hash, NOW())
            ON CONFLICT (instance_id) DO NOTHING;
            """, conn, tx);
        var pOwnerId = insOwner.Parameters.Add("id", NpgsqlTypes.NpgsqlDbType.Text);
        insOwner.Parameters.AddWithValue("pool", fillerPool);
        insOwner.Parameters.AddWithValue("tenant", fillerTenant);
        insOwner.Parameters.AddWithValue("seat", fillerSeat);
        insOwner.Parameters.AddWithValue("hash", fillerSeatHash);

        await using var ins = new NpgsqlCommand("""
            INSERT INTO "Elsa"."WorkflowInstances"
            SELECT * FROM jsonb_populate_record(
                NULL::"Elsa"."WorkflowInstances",
                (SELECT to_jsonb(t) || jsonb_build_object(
                    'Id', @id::text,
                    'Status', 'Running'::text,
                    'SubStatus', 'Suspended'::text,
                    'CorrelationId', @corr::text,
                    'Data', @data::text,
                    'DataCompressionAlgorithm', NULL::text)
                 FROM "Elsa"."WorkflowInstances" AS t
                 WHERE t."Id" = @templateId
                 LIMIT 1)
            );
            """, conn, tx);
        ins.Parameters.AddWithValue("templateId", templateInstanceId);
        var pId = ins.Parameters.Add("id", NpgsqlTypes.NpgsqlDbType.Text);
        var pCorr = ins.Parameters.Add("corr", NpgsqlTypes.NpgsqlDbType.Text);
        var pData = ins.Parameters.Add("data", NpgsqlTypes.NpgsqlDbType.Text);

        for (var i = 0; i < count; i++)
        {
            var fid = $"{idPrefix}{i:D3}";
            if (SeatErasureKeys.IsBrainInstanceId(fid))
            {
                pOwnerId.Value = fid;
                await insOwner.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            baseJson["id"] = fid;
            pId.Value = fid;
            pCorr.Value = $"rk-filler-{i:D3}";
            pData.Value = baseJson.ToJsonString();
            await ins.ExecuteNonQueryAsync().ConfigureAwait(false);
        }
        await tx.CommitAsync().ConfigureAwait(false);
    }

    /// <summary>
    /// Creates a temporary <c>NOBYPASSRLS</c> PostgreSQL login role granted full access on the test
    /// database's <c>"Elsa"</c> schema so a reader cell can be paused by a test-only RLS policy while
    /// the superuser writer cell bypasses RLS cleanly.
    /// </summary>
    public static async Task<NonBypassRlsRole> CreateReaderRoleAsync(string connStr, string dbName)
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var roleName = $"tamma_rk_rdr_{suffix}";
        const string password = "tamma_rk_reader_pw";
        await using (var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString))
        {
            await conn.OpenAsync().ConfigureAwait(false);
            await ExecAsync(conn, $"""
                CREATE ROLE "{roleName}" LOGIN PASSWORD '{password}' NOBYPASSRLS;
                ALTER ROLE "{roleName}" SET enable_seqscan = off;
                GRANT CONNECT ON DATABASE "{dbName}" TO "{roleName}";
                GRANT USAGE, CREATE ON SCHEMA "Elsa" TO "{roleName}";
                GRANT SELECT, INSERT, UPDATE, DELETE ON ALL TABLES IN SCHEMA "Elsa" TO "{roleName}";
                GRANT USAGE, SELECT ON ALL SEQUENCES IN SCHEMA "Elsa" TO "{roleName}";
                """).ConfigureAwait(false);
        }
        var roleConnStr = new NpgsqlConnectionStringBuilder(connStr)
        {
            Username = roleName,
            Password = password,
        }.ConnectionString;
        return new NonBypassRlsRole(connStr, dbName, roleName, roleConnStr);
    }

    /// <summary>
    /// Installs a test-only <c>RESTRICTIVE</c> RLS <c>SELECT</c> policy on <c>"Elsa"."WorkflowInstances"</c>
    /// for <paramref name="readerRoleName"/> that pauses on a PostgreSQL advisory lock when a
    /// <c>READ ONLY</c> snapshot transaction reaches <paramref name="barrierInstanceId"/> (e.g. in batch 2).
    /// </summary>
    public static Task<TriggerTrap> InstallReadOnlySnapshotRowBarrierAsync(
        string connStr, string readerRoleName, string barrierInstanceId)
    {
        var objId = Interlocked.Increment(ref s_nextTrapObjId);
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var fn = $"tamma_rk_rls_{suffix}";
        var allowPol = $"pol_rk_allow_{suffix}";
        var barrierPol = $"pol_rk_bar_{suffix}";
        var escapedId = EscapeLiteral(barrierInstanceId);
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"(_id text) RETURNS boolean AS $$
            BEGIN
                IF _id = '{escapedId}' AND current_setting('transaction_read_only') = 'on' THEN
                    PERFORM pg_advisory_xact_lock({TriggerAdvisoryClassId}, {objId});
                END IF;
                RETURN TRUE;
            END;
            $$ LANGUAGE plpgsql VOLATILE COST 1000;
            ALTER TABLE "Elsa"."WorkflowInstances" ENABLE ROW LEVEL SECURITY;
            CREATE POLICY "{allowPol}" ON "Elsa"."WorkflowInstances"
                FOR ALL TO "{readerRoleName}" USING (TRUE) WITH CHECK (TRUE);
            CREATE POLICY "{barrierPol}" ON "Elsa"."WorkflowInstances"
                AS RESTRICTIVE FOR SELECT TO "{readerRoleName}"
                USING ("Elsa"."{fn}"("Id"));
            """;
        var dropSql = $"""
            DROP POLICY IF EXISTS "{barrierPol}" ON "Elsa"."WorkflowInstances";
            DROP POLICY IF EXISTS "{allowPol}" ON "Elsa"."WorkflowInstances";
            ALTER TABLE "Elsa"."WorkflowInstances" DISABLE ROW LEVEL SECURITY;
            DROP FUNCTION IF EXISTS "Elsa"."{fn}"(text);
            """;
        return TriggerTrap.InstallAsync(connStr, TriggerAdvisoryClassId, objId, createSql, dropSql);
    }

    /// <summary>
    /// Prepares an unclaimed-recovery fixture: adds an orphan bookmark row and removes the live
    /// bookmark and claim rows.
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
        string expectedFinishedOutcome = "completed",
        (string WaitId, string Choice, AnsweredBy By)? expectedResume = null,
        IEnumerable<string>? expectedDoneActions = null,
        IReadOnlyList<(string WaitId, string Choice, AnsweredBy By)>? expectedResumes = null,
        IReadOnlyList<(string ActionKey, string ActionOutcome)>? expectedActionOutcomes = null)
    {
        events.HistoryIncomplete.Should().NotBe(true, "event ledger must be complete");
        events.Events.Count(e => e.Kind == DesktopRunEventKinds.RunStarted).Should().Be(1, "run must start once");
        events.Events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished).Should().Be(1, "run must finish once");
        events.Events.Last(e => e.Kind == DesktopRunEventKinds.RunFinished).Outcome.Should().Be(expectedFinishedOutcome);
        var resumed = events.Events.Where(e => e.Kind == DesktopRunEventKinds.Resumed).ToList();
        resumed.Should().HaveCount(expectedHumanResumedCount, "human answers must be recorded once each");

        // Every human resume event MUST carry an explicit AnsweredBy (null is a failure); works for 0 resumes too.
        resumed.Should().NotContain(e => !e.AnsweredBy.HasValue, "every human resume event must record AnsweredBy");

        var actualResumes = resumed
            .Select(e => (WaitId: e.WaitId ?? string.Empty, Choice: (e.Choice ?? string.Empty).ToLowerInvariant(), By: e.AnsweredBy!.Value))
            .ToList();
        if (expectedResumes is not null)
        {
            actualResumes.Should().Equal(
                expectedResumes.Select(x => (x.WaitId, x.Choice.ToLowerInvariant(), x.By)),
                "the complete ordered list of human answers must match without drops, duplicates, or missing authors");
        }
        else if (expectedResume is { } exp)
        {
            if (expectedHumanResumedCount == 1)
            {
                actualResumes.Should().Equal(
                    new[] { (exp.WaitId, exp.Choice.ToLowerInvariant(), exp.By) },
                    "the complete ordered list of human answers must match");
            }
            else
            {
                actualResumes.Should().ContainSingle(
                    x => x.WaitId == exp.WaitId && x.Choice == exp.Choice.ToLowerInvariant() && x.By == exp.By,
                    "accepted wait_id, choice, and author must be preserved in the ledger");
            }
        }

        var actualActions = events.Events
            .Where(e => e.Kind == DesktopRunEventKinds.ActionOutcome)
            .Select(e => (ActionKey: e.ActionKey ?? string.Empty, ActionOutcome: e.ActionOutcome ?? string.Empty))
            .ToList();
        if (expectedActionOutcomes is not null)
        {
            actualActions.Should().Equal(
                expectedActionOutcomes,
                "the complete ordered list of action outcomes must match without duplicates or missing records");
        }
        else if (expectedDoneActions is not null)
        {
            actualActions.Should().Equal(
                expectedDoneActions.Select(a => (a, "done")),
                "the complete ordered list of completed actions must match");
        }
        else
        {
            actualActions.Should().BeEmpty("no unexpected action outcomes may be recorded");
        }

        var stages = events.Events
            .Where(e => e.Kind == DesktopRunEventKinds.StageChanged)
            .Select(e => e.ToStage)
            .ToList();
        stages.Should().Equal(expectedStagesInOrder, "no step hand-out may be duplicated or skipped");
    }

    public static async Task TerminateBackendAsync(string connStr, int backendPid)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT pg_terminate_backend(@pid);", conn);
        cmd.Parameters.AddWithValue("pid", backendPid);
        await cmd.ExecuteScalarAsync().ConfigureAwait(false);
    }

    public static async Task WaitUntilBackendGoneAsync(string connStr, int backendPid, TimeSpan? timeout = null)
    {
        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);

        while (DateTimeOffset.UtcNow < deadline)
        {
            await using var cmd = new NpgsqlCommand("SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE pid = @pid);", conn);
            cmd.Parameters.AddWithValue("pid", backendPid);
            if (await cmd.ExecuteScalarAsync().ConfigureAwait(false) is false)
                return;
            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TimeoutException($"Timed out waiting for PostgreSQL backend PID {backendPid} to exit.");
    }

    public static async Task<DateTimeOffset> GetServerNowAsync(string connStr)
    {
        await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString);
        await conn.OpenAsync().ConfigureAwait(false);
        await using var cmd = new NpgsqlCommand("SELECT clock_timestamp();", conn);
        var val = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
        return val is DateTimeOffset dto ? dto : new DateTimeOffset((DateTime)val!, TimeSpan.Zero);
    }

    /// <summary>
    /// Proves genuine lock overlap in PostgreSQL for <paramref name="targetInstanceId"/>: observes
    /// <paramref name="holderServer"/> holding <paramref name="targetInstanceId"/>'s advisory lock
    /// on its own lock connection (<c>application_name</c>), optionally a distinct backend holding
    /// <paramref name="parentInstanceId"/>'s advisory lock, and a fresh <c>pg_try_advisory_lock</c>
    /// attempt by <paramref name="waiterServer"/>'s lock connection for that exact lock key with
    /// <c>query_start &gt;= sinceUtc</c>.
    /// </summary>
    public static async Task WaitUntilCompetingLockAttemptObservedAsync(
        string connStr,
        RealCellServerProcess holderServer,
        RealCellServerProcess waiterServer,
        string targetInstanceId,
        DateTimeOffset sinceUtc,
        string? parentInstanceId = null,
        TimeSpan? timeout = null)
    {
        var targetKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(WorkflowInstanceLock.KeyForInstance(targetInstanceId));
        var targetHi = (long)unchecked((uint)(targetKey >> 32));
        var targetLo = (long)unchecked((uint)targetKey);
        var keyPattern = $"%pg_try_advisory_lock(% /* key:{targetKey.ToString(System.Globalization.CultureInfo.InvariantCulture)} */";

        long? parentHi = null;
        long? parentLo = null;
        if (!string.IsNullOrEmpty(parentInstanceId))
        {
            var parentKey = PostgresAdvisoryDistributedLockProvider.ComputeAdvisoryKey(WorkflowInstanceLock.KeyForInstance(parentInstanceId));
            parentHi = (long)unchecked((uint)(parentKey >> 32));
            parentLo = (long)unchecked((uint)parentKey);
        }

        var deadline = DateTimeOffset.UtcNow + (timeout ?? TimeSpan.FromSeconds(30));
        await using var observer = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString);
        await observer.OpenAsync().ConfigureAwait(false);

        while (DateTimeOffset.UtcNow < deadline)
        {
            if (holderServer.HasExited)
                throw new InvalidOperationException(
                    $"Holder server ({holderServer.CellId}) exited early while observing lock overlap (diagnostics: {holderServer.GetSafeDiagnostics()}).");
            if (waiterServer.HasExited)
                throw new InvalidOperationException(
                    $"Waiter server ({waiterServer.CellId}) exited early while observing lock overlap (diagnostics: {waiterServer.GetSafeDiagnostics()}).");

            var sql = parentHi.HasValue
                ? """
                  WITH db AS (SELECT oid FROM pg_database WHERE datname = current_database()),
                  target_holder AS (
                      SELECT l.pid
                      FROM pg_locks l, db, pg_stat_activity ha
                      WHERE l.locktype = 'advisory'
                        AND l.database = db.oid
                        AND l.objsubid = 1
                        AND l.classid = @targetHi::bigint::oid
                        AND l.objid = @targetLo::bigint::oid
                        AND l.granted = TRUE
                        AND ha.pid = l.pid
                        AND ha.application_name = @holderApp
                  ),
                  parent_holder AS (
                      SELECT l.pid
                      FROM pg_locks l, db, pg_stat_activity pa
                      WHERE l.locktype = 'advisory'
                        AND l.database = db.oid
                        AND l.objsubid = 1
                        AND l.classid = @parentHi::bigint::oid
                        AND l.objid = @parentLo::bigint::oid
                        AND l.granted = TRUE
                        AND pa.pid = l.pid
                        AND pa.application_name = @waiterApp
                  )
                  SELECT EXISTS (
                      SELECT 1
                      FROM target_holder th, parent_holder ph, pg_stat_activity a
                      WHERE th.pid <> ph.pid
                        AND a.datname = current_database()
                        AND a.pid <> th.pid
                        AND a.pid <> ph.pid
                        AND a.application_name = @waiterApp
                        AND a.query LIKE @keyPattern
                        AND a.query_start >= @since
                        AND NOT EXISTS (
                            SELECT 1 FROM pg_locks gl, db
                            WHERE gl.locktype = 'advisory'
                              AND gl.database = db.oid
                              AND gl.pid = a.pid
                              AND gl.granted = TRUE
                        )
                  );
                  """
                : """
                  WITH db AS (SELECT oid FROM pg_database WHERE datname = current_database()),
                  target_holder AS (
                      SELECT l.pid
                      FROM pg_locks l, db, pg_stat_activity ha
                      WHERE l.locktype = 'advisory'
                        AND l.database = db.oid
                        AND l.objsubid = 1
                        AND l.classid = @targetHi::bigint::oid
                        AND l.objid = @targetLo::bigint::oid
                        AND l.granted = TRUE
                        AND ha.pid = l.pid
                        AND ha.application_name = @holderApp
                  )
                  SELECT EXISTS (
                      SELECT 1
                      FROM target_holder th, pg_stat_activity a
                      WHERE a.datname = current_database()
                        AND a.pid <> th.pid
                        AND a.application_name = @waiterApp
                        AND a.query LIKE @keyPattern
                        AND a.query_start >= @since
                        AND NOT EXISTS (
                            SELECT 1 FROM pg_locks gl, db
                            WHERE gl.locktype = 'advisory'
                              AND gl.database = db.oid
                              AND gl.pid = a.pid
                              AND gl.granted = TRUE
                        )
                  );
                  """;

            await using var cmd = new NpgsqlCommand(sql, observer);
            cmd.Parameters.AddWithValue("targetHi", targetHi);
            cmd.Parameters.AddWithValue("targetLo", targetLo);
            cmd.Parameters.AddWithValue("holderApp", holderServer.LockApplicationName);
            cmd.Parameters.AddWithValue("waiterApp", waiterServer.LockApplicationName);
            cmd.Parameters.AddWithValue("keyPattern", keyPattern);
            cmd.Parameters.AddWithValue("since", sinceUtc);
            if (parentHi.HasValue)
            {
                cmd.Parameters.AddWithValue("parentHi", parentHi.Value);
                cmd.Parameters.AddWithValue("parentLo", parentLo!.Value);
            }
            if (await cmd.ExecuteScalarAsync().ConfigureAwait(false) is true)
                return;

            await Task.Delay(25).ConfigureAwait(false);
        }

        throw new TimeoutException(
            $"Timed out waiting to observe competing lock attempt by '{waiterServer.LockApplicationName}' for instance '{targetInstanceId}' while '{holderServer.LockApplicationName}' held it.");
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
        var requiredTables = new[]
        {
            "WorkflowDefinitions",
            "WorkflowInstances",
            "Bookmarks",
            "KeyValuePairs",
            "tamma_brain_run_claims",
        };
        var found = new HashSet<string>(StringComparer.Ordinal);
        var deadline = DateTimeOffset.UtcNow + timeout;
        while (DateTimeOffset.UtcNow < deadline)
        {
            found.Clear();
            await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(connStr) { Pooling = false }.ConnectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await using var cmd = new NpgsqlCommand("""
                SELECT table_name
                FROM information_schema.tables
                WHERE table_schema = 'Elsa'
                  AND table_name = ANY(@tables);
                """, conn);
            cmd.Parameters.AddWithValue("tables", requiredTables);
            await using var r = await cmd.ExecuteReaderAsync().ConfigureAwait(false);
            while (await r.ReadAsync().ConfigureAwait(false))
                found.Add(r.GetString(0));
            if (found.Count == requiredTables.Length)
                return;
            await Task.Delay(100).ConfigureAwait(false);
        }
        var missing = requiredTables.Where(t => !found.Contains(t)).Select(t => $"\"Elsa\".\"{t}\"");
        throw new InvalidOperationException(
            $"Harness compatibility check failed — harness does not fit this engine version: timed out waiting for required table(s): {string.Join(", ", missing)}.");
    }

    private static string EscapeLiteral(string value) => value.Replace("'", "''");

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        await DropDatabaseQuietlyAsync(_adminConnStr, _templateDbName).ConfigureAwait(false);
    }
}

internal sealed class NonBypassRlsRole(
    string adminConnStr, string dbName, string roleName, string connectionString) : IAsyncDisposable
{
    public string RoleName { get; } = roleName;
    public string ConnectionString { get; } = connectionString;

    public async ValueTask DisposeAsync()
    {
        try
        {
            NpgsqlConnection.ClearAllPools();
            await using var conn = new NpgsqlConnection(new NpgsqlConnectionStringBuilder(adminConnStr) { Pooling = false }.ConnectionString);
            await conn.OpenAsync().ConfigureAwait(false);
            await PostgresKillHarness.ExecAsync(conn, $"""
                REVOKE ALL PRIVILEGES ON ALL SEQUENCES IN SCHEMA "Elsa" FROM "{RoleName}";
                REVOKE ALL PRIVILEGES ON ALL TABLES IN SCHEMA "Elsa" FROM "{RoleName}";
                REVOKE ALL PRIVILEGES ON SCHEMA "Elsa" FROM "{RoleName}";
                REVOKE ALL PRIVILEGES ON DATABASE "{dbName}" FROM "{RoleName}";
                DROP ROLE IF EXISTS "{RoleName}";
                """).ConfigureAwait(false);
        }
        catch
        {
            // Best-effort cleanup of test role.
        }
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
    private readonly int _holderPid;
    private readonly int _classId;
    private readonly int _objId;
    private readonly string _dropSql;
    private bool _released;
    private bool _dropped;

    private TriggerTrap(string connStr, NpgsqlConnection lockHolder, int holderPid, int classId, int objId, string dropSql)
    {
        _connStr = connStr;
        _lockHolder = lockHolder;
        _holderPid = holderPid;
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
            int holderPid;
            await using (var pidCmd = new NpgsqlCommand("SELECT pg_backend_pid();", holder))
                holderPid = Convert.ToInt32(await pidCmd.ExecuteScalarAsync().ConfigureAwait(false));

            await using (var lockCmd = new NpgsqlCommand("SELECT pg_advisory_lock(@c, @o);", holder))
            {
                lockCmd.Parameters.AddWithValue("c", classId);
                lockCmd.Parameters.AddWithValue("o", objId);
                await lockCmd.ExecuteNonQueryAsync().ConfigureAwait(false);
            }
            await PostgresKillHarness.ExecAsync(holder, createSql).ConfigureAwait(false);
            return new TriggerTrap(connStr, holder, holderPid, classId, objId, dropSql);
        }
        catch
        {
            await holder.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Waits until <c>pg_locks</c> shows a backend in the current database blocked on this trap's
    /// advisory lock while our holder connection holds the granted lock.
    /// </summary>
    public async Task WaitUntilBlockedAsync(RealCellServerProcess server, TimeSpan? timeout = null)
        => _ = await WaitUntilBlockedAndGetPidAsync(server, timeout).ConfigureAwait(false);

    /// <summary>
    /// Same as <see cref="WaitUntilBlockedAsync"/> and returns the PostgreSQL backend PID blocked
    /// on this trap's advisory lock.
    /// </summary>
    public async Task<int> WaitUntilBlockedAndGetPidAsync(RealCellServerProcess server, TimeSpan? timeout = null)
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
                SELECT w.pid
                FROM pg_locks w
                WHERE w.locktype = 'advisory'
                  AND w.database = (SELECT oid FROM pg_database WHERE datname = current_database())
                  AND w.objsubid = 2
                  AND w.classid = @c::oid
                  AND w.objid = @o::oid
                  AND w.pid <> @holderPid
                  AND w.granted = FALSE
                  AND EXISTS (
                      SELECT 1
                      FROM pg_locks h
                      WHERE h.locktype = 'advisory'
                        AND h.database = w.database
                        AND h.objsubid = 2
                        AND h.classid = w.classid
                        AND h.objid = w.objid
                        AND h.pid = @holderPid
                        AND h.granted = TRUE
                  )
                LIMIT 1;
                """, observer);
            cmd.Parameters.AddWithValue("c", _classId);
            cmd.Parameters.AddWithValue("o", _objId);
            cmd.Parameters.AddWithValue("holderPid", _holderPid);
            var pid = await cmd.ExecuteScalarAsync().ConfigureAwait(false);
            if (pid is not null and not DBNull)
                return Convert.ToInt32(pid);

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

    public static async Task<PostCommitNotifyTrap> InstallForRootCommitAsync(string connStr)
    {
        var suffix = Guid.NewGuid().ToString("N")[..10];
        var channel = $"tamma_rk_root_{suffix}";
        var fn = $"tamma_rk_notify_root_{suffix}";
        var trig = $"trg_rk_notify_root_{suffix}";
        var createSql = $"""
            CREATE FUNCTION "Elsa"."{fn}"() RETURNS trigger AS $$
            BEGIN
                IF NEW."ParentWorkflowInstanceId" IS NULL AND NEW."SubStatus" = 'Suspended' THEN
                    PERFORM pg_notify('{channel}', NEW."Id");
                END IF;
                RETURN NEW;
            END;
            $$ LANGUAGE plpgsql;
            CREATE TRIGGER "{trig}"
                AFTER INSERT OR UPDATE ON "Elsa"."WorkflowInstances"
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

    public async Task<string> WaitForCommitAsync(TimeSpan? timeout = null)
    {
        using var cts = new CancellationTokenSource(timeout ?? TimeSpan.FromSeconds(30));
        while (!_notified.Task.IsCompleted)
            await _listener.WaitAsync(cts.Token).ConfigureAwait(false);
        return await _notified.Task.ConfigureAwait(false);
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
