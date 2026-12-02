using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.ElsaServer.Workflows.Helpers;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// <c>triage-split</c> — breaks a triaged issue into child issues when the triage decision
/// says to split it.
///
/// <list type="number">
///   <item><c>issue-decomposition</c> (senior_developer / decompose-issue, panel-reviewed),
///     with its own context scan turned off: it reads the findings triage already
///     gathered.</item>
///   <item>Fewer than 2 or more than 8 pieces, or no accepted decomposition → <c>not-split</c>:
///     the parent stays one issue.</item>
///   <item><c>create-issues</c> creates the children in dependency order. Each child inherits
///     the parent's <c>tamma:</c> labels (so it is already triaged and is never triaged or
///     split again), links to the parent, and is blocked by the children it depends on.</item>
///   <item>Each child gets its own context scan (<c>triage-context-gathering</c> on the child
///     issue), so the cycle that later works the child reads its findings instead of
///     gathering context again.</item>
/// </list>
/// Outcomes: <c>split</c> | <c>not-split</c> | <c>partial</c> (some children failed to be
/// created; the parent is marked <c>tamma:error</c> by triage).
/// </summary>
public class TriageSplitWorkflow : WorkflowBase
{
    public const string WorkflowDefinitionId = "triage-split";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Triage Split";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Split a triaged issue into linked child issues that inherit its labels; children are never triaged again";
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var itemJson = builder.WithVariable<string>("ItemJson", "").Persisted();
        var issueId = builder.WithVariable<string>("IssueId", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        // MUST be literally "TenantId" (EventPersistenceMiddleware reads it).
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var contextJson = builder.WithVariable<string>("ContextJson", "").Persisted();
        var labels = builder.WithVariable<string[]>("Labels", Array.Empty<string>()).Persisted();

        var decompositionJson = builder.WithVariable<string>("DecompositionJson", "").Persisted();
        var draftsJson = builder.WithVariable<string>("DraftsJson", "[]").Persisted();
        var createdItemsJson = builder.WithVariable<string>("CreatedItemsJson", "[]").Persisted();
        var childItems = builder.WithVariable<List<string>>("ChildItems", new List<string>()).Persisted();
        var currentChild = builder.WithVariable<string>("CurrentChild", "").Persisted();
        var outcome = builder.WithVariable<string>("Outcome", TriageFlowHelper.SplitSkipped).Persisted();
        var subResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                var item = ctx.GetInput<string>("itemJson") ?? "";
                itemJson.Set(ctx, item);
                issueId.Set(ctx, ctx.GetInput<string>("issueId") ?? "");
                issueNumber.Set(ctx, TriageBindingHelper.ParseItemNumber(item));
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                contextJson.Set(ctx, ctx.GetInput<string>("contextJson") ?? "");
                labels.Set(ctx, ReadLabels(ctx.GetInput<object>("labels")));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        readInputs.SetDisplayText("Read Inputs");

        var decompose = new DispatchWorkflow
        {
            Id = "Decompose", Name = "Decompose Issue",
            WorkflowDefinitionId = new("issue-decomposition"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["issueId"] = issueId.Get(ctx) ?? "",
                ["repository"] = repository.Get(ctx) ?? "",
                ["issueNumber"] = issueNumber.Get(ctx),
                ["workItemJson"] = itemJson.Get(ctx) ?? "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                // Triage already gathered context: no second scan.
                ["skipContextGathering"] = true,
                ["findings"] = contextJson.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        decompose.SetDisplayText("Decompose Issue");

        var buildDrafts = new SetVariable
        {
            Id = "BuildDrafts", Name = "Build Child Drafts",
            Variable = draftsJson,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                var accepted = result != null && result.TryGetValue("status", out var st) && st?.ToString() == "completed";
                var doc = accepted && result!.TryGetValue("decomposition", out var d) ? d?.ToString() ?? "" : "";
                decompositionJson.Set(ctx, doc);
                return (object)TriageFlowHelper.BuildChildDrafts(doc, issueNumber.Get(ctx), labels.Get(ctx) ?? Array.Empty<string>());
            }),
        };
        buildDrafts.SetDisplayText("Build Child Drafts");

        var worthSplitting = new FlowDecision(ctx => draftsJson.Get(ctx) is { Length: > 2 })
        { Id = "WorthSplitting", Name = "2 to 8 Pieces?" };
        worthSplitting.SetDisplayText("2 to 8 Pieces?");

        var createChildren = new DispatchWorkflow
        {
            Id = "CreateChildren", Name = "Create Child Issues",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx) ?? "",
                ["issuesJson"] = draftsJson.Get(ctx) ?? "[]",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        createChildren.SetDisplayText("Create Child Issues");

        var readChildren = new SetVariable
        {
            Id = "ReadChildren", Name = "Read Child Issues",
            Variable = createdItemsJson,
            Value = new Input<object?>(ctx =>
            {
                var result = subResult.Get(ctx);
                var success = result != null && result.TryGetValue("success", out var s) && IsTrue(s);
                var created = result != null && result.TryGetValue("itemsJson", out var i) ? i?.ToString() ?? "[]" : "[]";
                var children = TriageFlowHelper.ChildItems(created, draftsJson.Get(ctx), repository.Get(ctx) ?? "");
                childItems.Set(ctx, children.ToList());
                var expected = TriageFlowHelper.CountSubtasks(decompositionJson.Get(ctx));
                outcome.Set(ctx, success && children.Count == expected
                    ? TriageFlowHelper.SplitDone
                    : TriageFlowHelper.SplitPartial);
                return (object)created;
            }),
        };
        readChildren.SetDisplayText("Read Child Issues");

        // One context scan per child, scoped to the child issue. Fire and forget: the
        // findings land in the document store under the child's issue id, where the
        // child's cycle reads them (and gathers context itself only if they are missing).
        var scanChildren = new ForEach<string>
        {
            Id = "ScanChildren", Name = "Scan Each Child",
            Items = new(ctx => (ICollection<string>)(childItems.Get(ctx) ?? new List<string>())),
            CurrentValue = new(currentChild),
            Body = WithLabel(new DispatchWorkflow
            {
                Id = "ScanChild", Name = "Child Context Scan",
                WorkflowDefinitionId = new("triage-context-gathering"),
                Input = new(ctx => new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx) ?? "",
                    ["itemJson"] = currentChild.Get(ctx) ?? "",
                    ["parentFindings"] = contextJson.Get(ctx) ?? "{}",
                    ["tenantId"] = tenantId.Get(ctx) ?? "",
                    ["issueId"] = TriageItemCycleHelper.DeriveItemKey(repository.Get(ctx), currentChild.Get(ctx)),
                }),
                WaitForCompletion = new(false),
            }, "Child Context Scan"),
        };
        scanChildren.SetDisplayText("Scan Each Child");

        var notSplit = new SetVariable
        {
            Id = "NotSplit", Name = "Keep As One Issue",
            Variable = outcome,
            Value = new Input<object?>(_ => (object)TriageFlowHelper.SplitSkipped),
        };
        notSplit.SetDisplayText("Keep As One Issue");

        var setOutputs = new Sequence
        {
            Id = "SetOutputs", Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(outcome.Get(ctx) ?? TriageFlowHelper.SplitSkipped)) }, "Output outcome"),
                WithLabel(new SetOutput { Id = "OutChildren", OutputName = new("childrenJson"), OutputValue = new(ctx => (object)(createdItemsJson.Get(ctx) ?? "[]")) }, "Output childrenJson"),
                WithLabel(new SetOutput { Id = "OutComment", OutputName = new("comment"), OutputValue = new(ctx => (object)TriageFlowHelper.SplitComment(createdItemsJson.Get(ctx))) }, "Output comment"),
            },
        };
        setOutputs.SetDisplayText("Set Outputs");

        var flowchart = new Flowchart
        {
            Id = "TriageSplitFlowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, decompose, buildDrafts, worthSplitting, createChildren, readChildren,
                scanChildren, notSplit, setOutputs,
            },
            Connections =
            {
                new FlowConnection(readInputs, decompose),
                new FlowConnection(decompose, buildDrafts),
                new FlowConnection(buildDrafts, worthSplitting),
                new FlowConnection(new FlowEndpoint(worthSplitting, "True"), new FlowEndpoint(createChildren)),
                new FlowConnection(createChildren, readChildren),
                new FlowConnection(readChildren, scanChildren),
                new FlowConnection(scanChildren, setOutputs),
                new FlowConnection(new FlowEndpoint(worthSplitting, "False"), new FlowEndpoint(notSplit)),
                new FlowConnection(notSplit, setOutputs),
            },
        };
        FlowJoins.WaitAny(flowchart, setOutputs);
        builder.Root = flowchart;
    }

    private static string[] ReadLabels(object? raw) => raw switch
    {
        string[] a => a,
        IEnumerable<string> e => e.ToArray(),
        string s when s.TrimStart().StartsWith('[') => JsonSerializer.Deserialize<string[]>(s) ?? Array.Empty<string>(),
        JsonElement { ValueKind: JsonValueKind.Array } el => el.EnumerateArray()
            .Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToArray(),
        System.Collections.IEnumerable list => list.Cast<object?>().Select(o => o?.ToString() ?? "").Where(x => x.Length > 0).ToArray(),
        _ => Array.Empty<string>(),
    };

    private static bool IsTrue(object? v) => v switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.True } => true,
        _ => string.Equals(v?.ToString(), "true", StringComparison.OrdinalIgnoreCase),
    };
}
