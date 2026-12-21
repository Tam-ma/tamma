using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Issue Triage — fetches untriaged items and dispatches a
/// triage-item-cycle for each one (fire & forget).
///
/// Dependabot alerts are not triaged: they go to <c>dependency-updates</c> (mode
/// <c>security</c>, fire &amp; forget). Each critical alert gets its own run and pull
/// request; the other alerts go together into one run that adds to the open dependency
/// pull request (<see cref="Tamma.Core.Dependencies.DependencyAlerts.SplitTriageItems"/>).
/// CodeQL alerts stay in triage: they are code findings.
///
/// The per-item processing (context → panel → PO → labels) is handled by
/// TriageItemCycleWorkflow. Each dispatch is independent (NOT a singleton — a
/// SingletonStrategy would REJECT, not queue, concurrent dispatches and silently drop
/// items from this per-item fan-out; see the cycle's header). tenantId is threaded from
/// this workflow's input into each dispatch so the cycle's TRIAGE.ISSUE.* events are
/// tenant-scoped.
///
/// Flow:
///   Fetch Untriaged Items → Split Dependabot Alerts → Loop: Dispatch dependency-updates
///   → Has Items? → Loop:
///     Extract Item → Dispatch Triage Item Cycle (fire & forget)
///     → Next Item → More Items? → loop / Report Complete → Finish
///
/// Triggered by:
///   - ADL Orchestrator (NeedsTriage outcome)
///   - GitHub webhook (issues.opened)
///   - Manual dispatch
/// </summary>
public class IssueTriageWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Issue Triage";
        builder.DefinitionId = "issue-triage";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Fetch untriaged items and dispatch singleton triage cycles";

        // ================================================================
        // Variables
        // ================================================================
        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        // Tenant id threaded from this workflow's input through to each cycle dispatch so
        // a SaaS caller's per-item TRIAGE.ISSUE.* events carry the tenant tag (the cycle
        // forwards it onward to its context/panel/PO sub-workflows). Empty in single-user
        // mode → platform-scope events (honest default — no fabricated tenant).
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var itemsJson = builder.WithVariable<string>("ItemsJson", "[]").Persisted();
        var currentItemIndex = builder.WithVariable<int>("CurrentItemIndex", 0).Persisted();
        var totalItems = builder.WithVariable<int>("TotalItems", 0).Persisted();
        var currentItemJson = builder.WithVariable<string>("CurrentItemJson", "").Persisted();
        var depsRunsJson = builder.WithVariable<string>("DepsRunsJson", "[]").Persisted();
        var depsRunIndex = builder.WithVariable<int>("DepsRunIndex", 0).Persisted();
        var depsRunCount = builder.WithVariable<int>("DepsRunCount", 0).Persisted();

        // ================================================================
        // 1. Fetch Untriaged Items
        // ================================================================
        var fetchItems = new FetchUntriagedItemsActivity
        {
            Id = "FetchItems",
            Name = "Fetch Untriaged Items",
            Repository = new Input<string>(ctx =>
            {
                var repo = ctx.GetInput<string>("repository") ?? "";
                repository.Set(ctx, repo);
                return repo;
            }),
            TenantId = new(ctx =>
            {
                var tenant = ctx.GetInput<string>("tenantId") ?? "";
                tenantId.Set(ctx, tenant);
                return tenant;
            }),
            ItemsJson = new Output<string>(itemsJson),
            TotalCount = new Output<int>(totalItems),
        };
        fetchItems.SetDisplayText("Fetch Untriaged Items");

        // ================================================================
        // 1b. Dependabot alerts leave triage and become dependency-updates runs
        // ================================================================
        var splitAlerts = new SetVariable
        {
            Id = "SplitDependabotAlerts",
            Name = "Split Dependabot Alerts",
            Variable = itemsJson,
            Value = new Input<object?>(ctx =>
            {
                var (kept, count, runs) = Tamma.Core.Dependencies.DependencyAlerts.SplitTriageItems(itemsJson.Get(ctx));
                totalItems.Set(ctx, count);
                depsRunsJson.Set(ctx, System.Text.Json.JsonSerializer.Serialize(runs));
                depsRunCount.Set(ctx, runs.Count);
                depsRunIndex.Set(ctx, 0);
                return (object)kept;
            }),
        };
        splitAlerts.SetDisplayText("Split Dependabot Alerts");

        var hasDepsRuns = new FlowDecision(ctx => depsRunCount.Get(ctx) > 0) { Id = "HasDepsRuns", Name = "Dependabot Alerts?" };
        hasDepsRuns.SetDisplayText("Dependabot Alerts?");

        var dispatchDeps = new DispatchWorkflow
        {
            Id = "DispatchDependencyUpdates",
            Name = "Dispatch Dependency Updates",
            WorkflowDefinitionId = new(DependencyUpdatesWorkflow.DefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["mode"] = Tamma.Core.Dependencies.DependencyUpdateModes.Security,
                ["alertsJson"] = ReadRun(depsRunsJson.Get(ctx), depsRunIndex.Get(ctx)),
            }),
            // Fire & forget: a dependency run waits on agent runs and a person.
            WaitForCompletion = new(false),
        };
        dispatchDeps.SetDisplayText("Dispatch Dependency Updates");

        var nextDepsRun = new SetVariable
        {
            Id = "NextDepsRun",
            Name = "Next Dependency Run",
            Variable = depsRunIndex,
            Value = new Input<object?>(ctx => (object)(depsRunIndex.Get(ctx) + 1)),
        };
        nextDepsRun.SetDisplayText("Next Dependency Run");

        var moreDepsRuns = new FlowDecision(ctx => depsRunIndex.Get(ctx) < depsRunCount.Get(ctx)) { Id = "MoreDepsRuns", Name = "More Dependency Runs?" };
        moreDepsRuns.SetDisplayText("More Dependency Runs?");

        // ================================================================
        // 2. Has Items?
        // ================================================================
        var hasItems = new FlowDecision(ctx => totalItems.Get(ctx) > 0)
        {
            Id = "HasItems",
            Name = "Has Items?"
        };
        hasItems.SetDisplayText("Has Items?");

        // ================================================================
        // 3. Extract Current Item
        // ================================================================
        var extractItem = new SetVariable
        {
            Id = "ExtractItem",
            Name = "Extract Current Item",
            Variable = currentItemJson,
            Value = new Input<object?>(ctx =>
            {
                try
                {
                    var items = System.Text.Json.JsonSerializer.Deserialize<System.Text.Json.JsonElement>(itemsJson.Get(ctx));
                    var idx = currentItemIndex.Get(ctx);
                    return (object)items[idx].GetRawText();
                }
                catch { return (object)"{}"; }
            })
        };
        extractItem.SetDisplayText("Extract Current Item");

        // ================================================================
        // 4. Dispatch Triage Item Cycle (fire & forget)
        // ================================================================
        var dispatchCycle = new DispatchWorkflow
        {
            Id = "DispatchTriageCycle",
            Name = "Dispatch Triage Cycle",
            WorkflowDefinitionId = new("triage-item-cycle"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["itemJson"] = currentItemJson.Get(ctx),
                // Thread tenantId so the cycle's TRIAGE.ISSUE.* events (and its
                // context/panel/PO sub-workflows) are tenant-scoped.
                ["tenantId"] = tenantId.Get(ctx),
            }),
            // Fire & forget: each cycle runs independently (NOT a singleton — the child's
            // header explains why a SingletonStrategy would silently DROP fan-out items).
            WaitForCompletion = new(false),
        };
        dispatchCycle.SetDisplayText("Dispatch Triage Cycle");

        // ================================================================
        // 5. Next Item
        // ================================================================
        var incrementIndex = new SetVariable
        {
            Id = "IncrIndex",
            Name = "Next Item",
            Variable = currentItemIndex,
            Value = new Input<object?>(ctx => (object)(currentItemIndex.Get(ctx) + 1))
        };
        incrementIndex.SetDisplayText("Next Item");

        var hasMoreItems = new FlowDecision(ctx => currentItemIndex.Get(ctx) < totalItems.Get(ctx))
        {
            Id = "HasMoreItems",
            Name = "More Items?"
        };
        hasMoreItems.SetDisplayText("More Items?");

        // ================================================================
        // 6. Report Complete
        // ================================================================
        var reportComplete = new ReportCycleResultActivity
        {
            Id = "ReportTriageComplete",
            Name = "Report Triage Complete",
            Reason = new("triageComplete"),
        };
        reportComplete.SetDisplayText("Report Triage Complete");

        var finish = new Finish { Id = "Finish", Name = "Complete" };
        finish.SetDisplayText("Complete");

        // ================================================================
        // Flowchart
        // ================================================================
        var flowchart = new Flowchart
        {
            Id = "IssueTriageFlowchart",
            Start = fetchItems,
            Activities =
            {
                fetchItems, splitAlerts, hasDepsRuns, dispatchDeps, nextDepsRun, moreDepsRuns, hasItems,
                extractItem, dispatchCycle,
                incrementIndex, hasMoreItems,
                reportComplete, finish,
            },
            Connections =
            {
                // Fetch → split Dependabot alerts → one dependency-updates run each (f&f)
                Connect(fetchItems, splitAlerts),
                Connect(splitAlerts, hasDepsRuns),
                ConnectOutcome(hasDepsRuns, "True", dispatchDeps),
                Connect(dispatchDeps, nextDepsRun),
                Connect(nextDepsRun, moreDepsRuns),
                ConnectOutcome(moreDepsRuns, "True", dispatchDeps),
                ConnectOutcome(moreDepsRuns, "False", hasItems),
                ConnectOutcome(hasDepsRuns, "False", hasItems),

                // No items → report → finish
                ConnectOutcome(hasItems, "False", reportComplete),
                Connect(reportComplete, finish),

                // Has items → extract → dispatch (f&f) → next → loop
                ConnectOutcome(hasItems, "True", extractItem),
                Connect(extractItem, dispatchCycle),
                Connect(dispatchCycle, incrementIndex),
                Connect(incrementIndex, hasMoreItems),

                // More items → loop back
                ConnectOutcome(hasMoreItems, "True", extractItem),

                // Done → report → finish
                ConnectOutcome(hasMoreItems, "False", reportComplete),
            }
        };
        FlowJoins.WaitAny(flowchart, hasItems, reportComplete);
        builder.Root = flowchart;
    }

    /// <summary>The alerts JSON of dependency run <paramref name="index"/>; "[]" when out of range.</summary>
    public static string ReadRun(string? runsJson, int index)
    {
        try
        {
            var runs = System.Text.Json.JsonSerializer.Deserialize<List<string>>(runsJson ?? "[]") ?? new();
            return index >= 0 && index < runs.Count ? runs[index] : "[]";
        }
        catch (System.Text.Json.JsonException)
        {
            return "[]";
        }
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
