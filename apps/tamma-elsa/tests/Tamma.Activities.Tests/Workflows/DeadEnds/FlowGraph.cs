using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Activities;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// Small read-only view over a built flowchart for the dead-end tests: edges, ports, and
/// reachability. Explicit <see cref="FlowJoin"/> nodes are looked through, so an edge into
/// a WaitAny join counts as an edge to the join's single successor.
/// </summary>
internal sealed class FlowGraph
{
    private readonly Flowchart _flowchart;

    public FlowGraph(WorkflowBase workflow)
    {
        var builder = WorkflowTestHelper.BuildWorkflow(workflow);
        _flowchart = WorkflowTestHelper.GetFlowchart(builder);
    }

    public Flowchart Flowchart => _flowchart;

    public T Activity<T>(string id) where T : class, IActivity
        => _flowchart.Activities.OfType<T>().Single(a => a.Id == id);

    public bool Has(string id) => _flowchart.Activities.Any(a => a.Id == id);

    public bool HasEdge(string sourceId, string targetId, string? port = null)
        => _flowchart.Connections.Any(c =>
            c.Source.Activity.Id == sourceId
            && (port == null || c.Source.Port == port)
            && WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == targetId);

    public IReadOnlyList<string> Ports(string sourceId)
        => _flowchart.Connections.Where(c => c.Source.Activity.Id == sourceId)
            .Select(c => c.Source.Port ?? "").ToList();

    public IReadOnlyList<string> Targets(string sourceId, string? port = null)
        => _flowchart.Connections
            .Where(c => c.Source.Activity.Id == sourceId && (port == null || c.Source.Port == port))
            .Select(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c) ?? "")
            .ToList();

    public IReadOnlyList<string> Sources(string targetId)
        => _flowchart.Connections
            .Where(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c) == targetId)
            .Select(c => c.Source.Activity.Id)
            .ToList();

    /// <summary>Every node reachable from <paramref name="sourceId"/> (optionally from one port only).</summary>
    public HashSet<string> Reachable(string sourceId, string? port = null)
    {
        var seen = new HashSet<string>();
        var queue = new Queue<string>();
        foreach (var t in Targets(sourceId, port))
            if (seen.Add(t)) queue.Enqueue(t);
        while (queue.Count > 0)
        {
            var id = queue.Dequeue();
            foreach (var t in Targets(id))
                if (seen.Add(t)) queue.Enqueue(t);
        }
        return seen;
    }
}
