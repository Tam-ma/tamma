using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows;
using Endpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Elsa can skip a step after a loop although its branch arrived: the run then finishes without
/// that step and everything behind it, e.g. outputs or the failure event (issue #734).
///
/// <para>This runs the graph of every flowchart with a loop in the coded workflows, nested ones included, on the real Elsa engine,
/// with a scripted outcome per step: each way round each loop, once and three times, then out
/// of each exit. Every step whose branch arrived must run.
/// <see cref="RetryLoopExecutionTests"/> runs the same workflows with their real decisions.</para>
///
/// <para>A new workflow with a loop is covered without a change here. If it fails: give the named
/// step a <see cref="FlowJoins.WaitAny"/> join.</para>
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class LoopGraphExecutionTests
{
    private sealed record Edge(string From, string Port, string To);

    public static IEnumerable<TestCaseData> FlowchartsWithALoop() => typeof(FlowJoins).Assembly.GetTypes()
        .Where(t => !t.IsAbstract && typeof(WorkflowBase).IsAssignableFrom(t))
        .OrderBy(t => t.Name)
        .SelectMany(t => Flowcharts(t).Where(f => Loops(Edges(f)).Count > 0)
            .Select(f => new TestCaseData(t, f.Id).SetArgDisplayNames(t.Name, f.Id!)));

    [TestCaseSource(nameof(FlowchartsWithALoop))]
    public async Task AfterAnyLoop_EveryStepWhoseBranchArrived_Runs(Type workflow, string flowchartId)
    {
        var original = Flowcharts(workflow).Single(f => f.Id == flowchartId);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(e => e.AddActivity<Scripted>().AddActivity<AnyBranchJoin>());
        await using var provider = services.BuildServiceProvider();

        var failures = new List<string>();
        foreach (var route in Routes(Edges(original), StartOf(original)))
            if (await WalkAsync(provider, original, route) is { } failure)
                failures.Add(failure);

        failures.Distinct().Should().BeEmpty();
    }

    [Test]
    public void TheLoopsAreFound() => FlowchartsWithALoop().Select(c => c.Arguments[0]).Distinct().Count().Should().BeGreaterThanOrEqualTo(24);

    /// <summary>Runs the graph along <paramref name="route"/>, then the shortest way to an end. Null when nothing was skipped.</summary>
    private static async Task<string?> WalkAsync(IServiceProvider provider, Flowchart original, IReadOnlyList<Edge> route)
    {
        var edges = Edges(original);
        var from = edges.ToLookup(e => e.From);
        var plan = route.GroupBy(e => e.From).ToDictionary(g => g.Key, g => new Queue<string>(g.Select(e => e.Port)));
        var toEnd = StepsToEnd(edges);
        var joins = original.Activities.OfType<FlowJoin>().Select(j => j.Id!).ToHashSet();
        var arrived = new HashSet<string>();
        var path = new List<string>();

        string? Next(string id)
        {
            arrived.Remove(id);
            path.Add(id);
            if (!from.Contains(id)) return null;
            var port = plan.TryGetValue(id, out var planned) && planned.Count > 0
                ? planned.Dequeue()
                : from[id].MinBy(e => toEnd.GetValueOrDefault(e.To, int.MaxValue))!.Port;
            foreach (var edge in from[id].Where(e => e.Port == port)) Arrive(edge.To);
            return port;
        }

        void Arrive(string id)
        {
            if (!joins.Contains(id)) arrived.Add(id);
            else foreach (var edge in from[id]) Arrive(edge.To);
        }

        var copies = original.Activities.ToDictionary(a => a.Id!, a => (IActivity)(a switch
        {
            AnyBranchJoin => new AnyBranchJoin { Id = a.Id },
            FlowJoin join => new FlowJoin { Id = a.Id, Mode = join.Mode },
            _ => new Scripted { Id = a.Id, Next = Next },
        }));
        var copy = new Flowchart { Id = "Copy", Start = copies[StartOf(original)] };
        foreach (var activity in copies.Values) copy.Activities.Add(activity);
        foreach (var c in original.Connections)
            copy.Connections.Add(new Connection(
                new Endpoint(copies[c.Source.Activity.Id!], c.Source.Port), new Endpoint(copies[c.Target.Activity.Id!], c.Target.Port)));

        using var scope = provider.CreateScope();
        var state = (await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(copy)).WorkflowState;
        if (state.Incidents.FirstOrDefault() is { } incident) return $"after {path.Last()}: {incident.Message}";

        // Finish only ends the run, and the run did end.
        var skipped = arrived.Where(id => original.Activities.Single(a => a.Id == id) is not Finish).ToList();
        return skipped.Count == 0 ? null : $"after {path.Last()}, never ran: {string.Join(", ", skipped)}";
    }

    /// <summary>From the start into a loop, round it through each of its edges, and out of each exit.</summary>
    private static IEnumerable<List<Edge>> Routes(IReadOnlyList<Edge> edges, string start)
    {
        foreach (var loop in Loops(edges))
        {
            var into = loop.Select(step => Path(edges, start, step)).Where(p => p is not null).MinBy(p => p!.Count)!;
            var entry = into.Count == 0 ? start : into[^1].To;
            var inside = edges.Where(e => loop.Contains(e.From) && loop.Contains(e.To)).ToList();
            var rounds = inside
                .Select(e => Path(inside, entry, e.From)!.Append(e).Concat(Path(inside, e.To, entry)!).ToList())
                .DistinctBy(round => string.Join(">", round));
            var exits = edges.Where(e => loop.Contains(e.From) && !loop.Contains(e.To)).ToList();
            foreach (var round in rounds)
                foreach (var exit in exits)
                    foreach (var laps in new[] { 1, 3 })
                        yield return into.Concat(Enumerable.Repeat(round, laps).SelectMany(r => r))
                            .Concat(Path(inside, entry, exit.From)!).Append(exit).ToList();
        }
    }

    /// <summary>The groups of steps that can all reach each other.</summary>
    private static List<HashSet<string>> Loops(IReadOnlyList<Edge> edges)
    {
        var steps = edges.SelectMany(e => new[] { e.From, e.To }).Distinct().ToList();
        var from = edges.ToLookup(e => e.From, e => e.To);
        var reach = steps.ToDictionary(s => s, s =>
        {
            var seen = new HashSet<string>();
            var open = new Stack<string>(from[s]);
            while (open.TryPop(out var step)) if (seen.Add(step)) foreach (var next in from[step]) open.Push(next);
            return seen;
        });
        return steps.Where(s => reach[s].Contains(s))
            .Select(s => reach[s].Where(o => reach[o].Contains(s)).Order().ToHashSet())
            .DistinctBy(loop => string.Join(",", loop)).ToList();
    }

    private static List<Edge>? Path(IReadOnlyList<Edge> edges, string start, string end)
    {
        var from = edges.ToLookup(e => e.From);
        var paths = new Dictionary<string, List<Edge>> { [start] = new() };
        var open = new Queue<string>([start]);
        while (!paths.ContainsKey(end) && open.TryDequeue(out var step))
            foreach (var edge in from[step])
                if (paths.TryAdd(edge.To, paths[step].Append(edge).ToList())) open.Enqueue(edge.To);
        return paths.GetValueOrDefault(end);
    }

    private static Dictionary<string, int> StepsToEnd(IReadOnlyList<Edge> edges)
    {
        var sources = edges.Select(e => e.From).ToHashSet();
        var into = edges.ToLookup(e => e.To, e => e.From);
        var distance = edges.Select(e => e.To).Where(t => !sources.Contains(t)).Distinct().ToDictionary(t => t, _ => 0);
        var open = new Queue<string>(distance.Keys);
        while (open.TryDequeue(out var step))
            foreach (var previous in into[step])
                if (distance.TryAdd(previous, distance[step] + 1)) open.Enqueue(previous);
        return distance;
    }

    private static List<Edge> Edges(Flowchart flowchart) => flowchart.Connections
        .Select(c => new Edge(c.Source.Activity.Id!, c.Source.Port ?? "Done", c.Target.Activity.Id!)).Distinct().ToList();

    private static string StartOf(Flowchart flowchart) => (flowchart.Start ?? flowchart.Activities.First()).Id!;

    private static List<Flowchart> Flowcharts(Type type)
    {
        var parameters = type.GetConstructors().OrderBy(c => c.GetParameters().Length).First().GetParameters();
        var workflow = (WorkflowBase)Activator.CreateInstance(type, new object?[parameters.Length])!;
        var found = new List<Flowchart>();
        Collect(WorkflowTestHelper.BuildWorkflow(workflow).Object.Root);
        return found;

        void Collect(IActivity? activity)
        {
            if (activity is null) return;
            if (activity is Flowchart flowchart) found.Add(flowchart);
            foreach (var property in activity.GetType().GetProperties().Where(p => p.GetIndexParameters().Length == 0))
            {
                if (typeof(IActivity).IsAssignableFrom(property.PropertyType)) Collect((IActivity?)property.GetValue(activity));
                else if (typeof(IEnumerable<IActivity>).IsAssignableFrom(property.PropertyType))
                    foreach (var child in (IEnumerable<IActivity>?)property.GetValue(activity) ?? []) Collect(child);
            }
        }
    }

    /// <summary>A step that answers what the walk tells it to.</summary>
    public sealed class Scripted : Activity
    {
        [System.Text.Json.Serialization.JsonIgnore] public Func<string, string?>? Next { get; set; }

        protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
        {
            var outcome = Next!(Id!);
            if (outcome is null or "Done") await context.CompleteActivityAsync();
            else await context.CompleteActivityWithOutcomesAsync(outcome);
        }
    }
}
