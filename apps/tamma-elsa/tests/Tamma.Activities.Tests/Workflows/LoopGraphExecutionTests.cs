using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Models;
using Elsa.Workflows.Options;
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
/// with a scripted outcome per step. For each edge in a loop it takes the shortest round through
/// that edge, once and three times, and also mixes neighbouring rounds, then leaves by each exit.
/// That is every edge and exit, not every possible mix of rounds. Every step whose branch arrived
/// must run, and no step may run without an arrival.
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
        await using var provider = Provider();

        var failures = new List<string>();
        foreach (var route in Routes(Edges(original), StartOf(original)))
            if (await WalkAsync(provider, original, route) is { } failure)
                failures.Add(failure);

        failures.Distinct().Should().BeEmpty();
    }

    /// <summary>
    /// The same with each step that waits really waiting: the state is saved, read back and resumed
    /// on a newly built workflow, as after a restart. At most 40 routes per flowchart, spread evenly.
    ///
    /// <para>Elsa does not save that a step was entered through a loop's backward connection. A step
    /// that waits, is the target of one loop and is also reached forward from an outer loop is
    /// skipped after a resume. If this fails, let the backward connection go to a step that does not wait.</para>
    /// </summary>
    [TestCaseSource(nameof(FlowchartsWithALoop))]
    public async Task AfterAnyLoop_EveryStepRuns_WhenTheRunIsSavedAndResumedAtEachWait(Type workflow, string flowchartId)
    {
        var original = Flowcharts(workflow).Single(f => f.Id == flowchartId);
        await using var provider = Provider();

        var failures = new List<string>();
        var routes = Routes(Edges(original), StartOf(original)).ToList();
        foreach (var route in routes.Where((_, i) => i % (routes.Count / 40 + 1) == 0))
            if (await WalkAsync(provider, original, route, suspend: true) is { } failure)
                failures.Add(failure);

        failures.Distinct().Should().BeEmpty();
    }

    /// <summary>
    /// <see cref="AnyBranchJoin"/> reads two private entries of Elsa's flowchart by name. If an Elsa
    /// upgrade renames them, it falls back to Elsa's own rule and steps after a loop are skipped again.
    /// </summary>
    [Test]
    public async Task ElsaStillKeepsItsVisitCountsWhereAnyBranchJoinReadsThem()
    {
        object? scope = null, graph = null;
        var second = new Scripted { Id = "Second", Next = _ => null };
        second.Look = context =>
        {
            var flowchart = context.ParentActivityExecutionContext!;
            flowchart.Properties.TryGetValue(AnyBranchJoin.ScopeProperty, out scope);
            flowchart.TransientProperties.TryGetValue(AnyBranchJoin.GraphProperty, out graph);
        };
        var first = new Scripted { Id = "First", Next = _ => null };
        await using var provider = Provider();
        await provider.GetRequiredService<IWorkflowRunner>().RunAsync(
            new Flowchart { Id = "Names", Start = first, Activities = { first, second }, Connections = { new Connection(first, second) } });

        const string why = "Elsa renamed or moved its private '{0}' entry: update the name in AnyBranchJoin, "
            + "or steps after a retry loop are skipped again (issue #734)";
        scope.Should().BeOfType<FlowScope>(string.Format(why, AnyBranchJoin.ScopeProperty));
        graph.Should().BeOfType<FlowGraph>(string.Format(why, AnyBranchJoin.GraphProperty));
    }

    /// <summary>
    /// In Elsa 3.11+ token-based mode, <c>ActivityExtensions.GetMergeModeAsync</c> checks
    /// <c>activity.Type == "Elsa.FlowJoin"</c>. Because <see cref="AnyBranchJoin"/> has type
    /// <c>Tamma.Flow.AnyBranchJoin</c>, it must set <see cref="MergeMode.Race"/> explicitly so a
    /// racing branch immediately fires the join and cancels the losing branch.
    /// </summary>
    [Test]
    public async Task AnyBranchJoin_GetsRaceBehavior_InTokenBasedMode()
    {
        var fork = new FlowFork { Id = "Fork", Branches = new(["A", "B"]) };
        var waitA = new Scripted { Id = "WaitA", Suspend = true, Next = _ => null };
        var waitB = new Scripted { Id = "WaitB", Suspend = true, Next = _ => null };
        var join = new AnyBranchJoin { Id = "Join" };
        var after = new Scripted { Id = "AfterWait", Suspend = true, Next = _ => null };
        var flowchart = new Flowchart
        {
            Id = "TokenRace",
            Start = fork,
            Activities = { fork, waitA, waitB, join, after },
            Connections =
            {
                new Connection(new Endpoint(fork, "A"), new Endpoint(waitA)),
                new Connection(new Endpoint(fork, "B"), new Endpoint(waitB)),
                new Connection(waitA, join),
                new Connection(waitB, join),
                new Connection(join, after),
            },
        };

        var workflow = Workflow.FromActivity(flowchart);
        await using var provider = Provider();
        var runner = provider.GetRequiredService<IWorkflowRunner>();
        var first = await runner.RunAsync(workflow, new RunWorkflowOptions
        {
            Properties = new Dictionary<string, object> { [Flowchart.ExecutionModePropertyKey] = "TokenBased" },
        });
        var bmA = first.WorkflowState.Bookmarks.Single(b => b.ActivityId == "WaitA").Id;
        var second = await runner.RunAsync(workflow, first.WorkflowState, new RunWorkflowOptions { BookmarkId = bmA });

        second.WorkflowState.Bookmarks.Select(b => b.ActivityId).Should().Equal("AfterWait");
    }

    /// <summary>A step that dispatches a child, holds other steps, or creates a bookmark.</summary>
    private static bool Waits(IActivity activity) =>
        activity is Elsa.Workflows.Runtime.Activities.DispatchWorkflow or Container || BookmarkCreators.Value.Contains(activity.GetType().Name);

    /// <summary>The classes in the source files that create a bookmark, so a new waiting step is known by itself.</summary>
    private static readonly Lazy<HashSet<string>> BookmarkCreators = new(() =>
    {
        var root = new DirectoryInfo(AppContext.BaseDirectory);
        while (!Directory.Exists(System.IO.Path.Combine(root.FullName, "src", "Tamma.Activities"))) root = root.Parent!;
        return Directory.EnumerateFiles(System.IO.Path.Combine(root.FullName, "src"), "*.cs", SearchOption.AllDirectories)
            .Select(File.ReadAllText).Where(code => code.Contains("CreateBookmark("))
            .SelectMany(code => System.Text.RegularExpressions.Regex.Matches(code, @"\bclass (\w+)").Select(m => m.Groups[1].Value))
            .ToHashSet();
    });

    [Test]
    public void TheStepsThatWaitAreFound() =>
        BookmarkCreators.Value.Should().Contain(["MonitorReviewActivity", "WaitForAgentRunActivity", "WaitForDeploymentApprovalActivity"]);

    private static ServiceProvider Provider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(e => e.AddActivity<Scripted>().AddActivity<AnyBranchJoin>());
        return services.BuildServiceProvider();
    }

    [Test]
    public void TheLoopsAreFound() => FlowchartsWithALoop().Select(c => c.Arguments[0]).Distinct().Count().Should().BeGreaterThanOrEqualTo(23);

    /// <summary>Runs the graph along <paramref name="route"/>, then the shortest way to an end. Null when each step ran once per arrival.</summary>
    private static async Task<string?> WalkAsync(IServiceProvider provider, Flowchart original, IReadOnlyList<Edge> route, bool suspend = false)
    {
        var edges = Edges(original);
        var from = edges.ToLookup(e => e.From);
        var plan = route.GroupBy(e => e.From).ToDictionary(g => g.Key, g => new Queue<string>(g.Select(e => e.Port)));
        var toEnd = StepsToEnd(edges);
        var joins = original.Activities.OfType<FlowJoin>().Select(j => j.Id!).ToHashSet();
        var arrived = new HashSet<string> { StartOf(original) };
        var unasked = new List<string>();
        var path = new List<string>();

        string? Next(string id)
        {
            if (!arrived.Remove(id)) unasked.Add(id);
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

        Flowchart Copy()
        {
            var copies = original.Activities.ToDictionary(a => a.Id!, a => (IActivity)(a switch
            {
                AnyBranchJoin => new AnyBranchJoin { Id = a.Id },
                FlowJoin join => new FlowJoin { Id = a.Id, Mode = join.Mode },
                _ => new Scripted { Id = a.Id, Next = Next, Suspend = suspend && Waits(a) },
            }));
            var copy = new Flowchart { Id = "Copy", Start = copies[StartOf(original)] };
            foreach (var activity in copies.Values) copy.Activities.Add(activity);
            foreach (var c in original.Connections)
                copy.Connections.Add(new Connection(
                    new Endpoint(copies[c.Source.Activity.Id!], c.Source.Port), new Endpoint(copies[c.Target.Activity.Id!], c.Target.Port)));
            return copy;
        }

        // A bare flowchart gets a new id per run; a resumed one must be the same workflow.
        Workflow NewWorkflow() => new() { Id = "Walk", Identity = new WorkflowIdentity("walk", 1, "walk:1"), Root = Copy() };
        using var scope = provider.CreateScope();
        var state = (await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(NewWorkflow())).WorkflowState;
        while (state.Bookmarks.FirstOrDefault() is { } bookmark && state.Incidents.Count == 0)
        {
            using var restarted = provider.CreateScope();
            var serializer = restarted.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();
            state = (await restarted.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(
                NewWorkflow(), serializer.Deserialize(serializer.Serialize(state)), new RunWorkflowOptions { BookmarkId = bookmark.Id })).WorkflowState;
        }
        if (state.Incidents.FirstOrDefault() is { } incident) return $"after {path.Last()}: {incident.Message}";

        if (unasked.Count > 0) return $"after {path.Last()}, ran without an arrival: {string.Join(", ", unasked)}";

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
                .DistinctBy(round => string.Join(">", round)).ToList();
            // Once, three times, and mixed with the next round: A, B, A.
            var laps = rounds.SelectMany((round, i) => new[] { new[] { round }, [round, round, round], [round, rounds[(i + 1) % rounds.Count], round] })
                .DistinctBy(l => string.Join("|", l.Select(r => string.Join(">", r)))).ToList();
            var exits = edges.Where(e => loop.Contains(e.From) && !loop.Contains(e.To)).ToList();
            foreach (var lap in laps)
                foreach (var exit in exits)
                    yield return into.Concat(lap.SelectMany(r => r)).Concat(Path(inside, entry, exit.From)!).Append(exit).ToList();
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

    /// <summary>A step that answers what the walk tells it to, at once or after a wait.</summary>
    public sealed class Scripted : Activity
    {
        [System.Text.Json.Serialization.JsonIgnore] public Func<string, string?>? Next { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public Action<ActivityExecutionContext>? Look { get; set; }
        [System.Text.Json.Serialization.JsonIgnore] public bool Suspend { get; set; }

        protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
        {
            Look?.Invoke(context);
            if (Suspend) context.CreateBookmark(new CreateBookmarkArgs { BookmarkName = "step", Callback = AnswerAsync });
            else await AnswerAsync(context);
        }

        private async ValueTask AnswerAsync(ActivityExecutionContext context)
        {
            var outcome = Next!(Id!);
            if (outcome is null or "Done") await context.CompleteActivityAsync();
            else await context.CompleteActivityWithOutcomesAsync(outcome);
        }
    }
}
