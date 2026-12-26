using System.Runtime.CompilerServices;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Extensions;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// A <see cref="FlowJoinMode.WaitAny"/> join that runs whenever one of its branches arrives,
/// also after a loop.
///
/// <para><b>Why:</b> Elsa 3.5 runs a WaitAny join only when the inbound connection with the MOST
/// visits was followed on its last visit. A decision in a loop also "visits" its untaken
/// branch, on every lap. After a few laps an untaken branch has more visits than the one the run
/// really takes, so Elsa skips the join, finds nothing else to do and completes the run without
/// its last steps: no failure event, no outputs (issue #734).</para>
///
/// <para>Elsa reads <see cref="FlowJoin.Mode"/> right before it decides. That is where this join
/// raises the visits of the branch that arrived above the others. Running the join uses the
/// arrival up, so a later untaken branch cannot start it again.</para>
/// </summary>
[Activity("Tamma.Flow", "Flow", "Runs when any one of its branches arrives, also after a loop.", DisplayName = "Any Branch Join")]
public sealed class AnyBranchJoin : FlowJoin
{
    // Where Elsa's Flowchart keeps its visit counts and its graph (private constants there).
    internal const string ScopeProperty = "FlowScope";
    internal const string GraphProperty = "FlowGraph";

    public AnyBranchJoin([CallerFilePath] string? source = null, [CallerLineNumber] int? line = null) : base(source, line)
    {
        // Token-based mode inspects activity.Type == "Elsa.FlowJoin" before reading FlowJoin.Mode;
        // set MergeMode.Race explicitly so this subclass also gets Race semantics in token mode.
        this.SetMergeMode(MergeMode.Race);
        Mode = new Input<FlowJoinMode>(ctx =>
        {
            if (ctx.TryGetWorkflowExecutionContext(out var workflow)) CountArrival(workflow);
            return FlowJoinMode.WaitAny;
        });
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        if (Find(context.WorkflowExecutionContext) is var (scope, graph))
            foreach (var arrived in Arrived(scope, graph))
                scope.RegisterConnectionVisit(arrived, followed: false);
        await base.ExecuteAsync(context);
    }

    // The loop always ends: each pass adds one visit to the arrived connection and marks it followed,
    // while the join's own visits and those of the other connections stay as they are. Once the
    // arrived one has the most visits, both conditions are false.
    private void CountArrival(WorkflowExecutionContext workflow)
    {
        if (Find(workflow) is not var (scope, graph)) return;
        foreach (var arrived in Arrived(scope, graph))
            while (scope.ShouldIgnoreConnection(arrived, this) || !scope.AnyInboundConnectionsFollowed(graph, this))
                scope.RegisterConnectionVisit(arrived, followed: true);
    }

    private List<Connection> Arrived(FlowScope scope, FlowGraph graph) =>
        graph.GetForwardInboundConnections(this).Where(scope.GetConnectionLastVisitFollowed).ToList();

    private (FlowScope Scope, FlowGraph Graph)? Find(WorkflowExecutionContext workflow)
    {
        var owner = workflow.ActivityExecutionContexts.LastOrDefault(
            c => c.Status == ActivityStatus.Running && c.Activity is Flowchart f && f.Activities.Contains(this));
        return owner?.GetProperty<FlowScope>(ScopeProperty) is { } scope
               && owner.TransientProperties.TryGetValue(GraphProperty, out var cached) && cached is FlowGraph graph
            ? (scope, graph)
            : null;
    }
}
