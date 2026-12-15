using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.TechDebt;

namespace Tamma.Activities.Tests.TechDebt;

/// <summary>
/// A waiting run counts as live while a run it waits on, down the chain, is live
/// (<see cref="MarkingRunHold.LiveRunsAsync"/>). The chain is walked level by level: one store
/// read per level for every waiting run at that level, not one per run.
/// </summary>
[TestFixture]
public class LiveRunWalkTests
{
    private static readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
    private static readonly TimeSpan Limit = TimeSpan.FromHours(26);

    private static WorkflowInstance Run(string id, string? parent, double hoursOld, WorkflowSubStatus sub = WorkflowSubStatus.Suspended) => new()
    {
        Id = id, DefinitionId = "d", DefinitionVersionId = "v", ParentWorkflowInstanceId = parent,
        Status = WorkflowStatus.Running, SubStatus = sub, UpdatedAt = Now.AddHours(-hoursOld), CreatedAt = Now.AddHours(-hoursOld),
        WorkflowState = new() { Id = id, DefinitionId = "d", DefinitionVersionId = "v" },
    };

    /// <summary>A store holding <paramref name="runs"/>; counts its child lookups.</summary>
    private static (Mock<IWorkflowInstanceStore> Store, List<int> Lookups) Store(IEnumerable<WorkflowInstance> runs)
    {
        var all = runs.ToList();
        var lookups = new List<int>();
        var store = new Mock<IWorkflowInstanceStore>(MockBehavior.Strict);
        store.Setup(s => s.FindManyAsync(It.IsAny<WorkflowInstanceFilter>(), It.IsAny<CancellationToken>()))
            .Returns((WorkflowInstanceFilter f, CancellationToken _) =>
            {
                var parents = f.ParentWorkflowInstanceIds!.ToHashSet();
                lookups.Add(parents.Count);
                return new(all.Where(r => r.ParentWorkflowInstanceId is { } p && parents.Contains(p)
                                          && (f.WorkflowStatus is null || r.Status == f.WorkflowStatus)).ToList());
            });
        return (store, lookups);
    }

    /// <summary>A chain of <paramref name="links"/> waiting runs under <paramref name="root"/>; the last one is <paramref name="lastHoursOld"/>.</summary>
    private static IEnumerable<WorkflowInstance> Chain(string root, int links, double lastHoursOld)
    {
        var parent = root;
        for (var i = 1; i <= links; i++)
        {
            var id = $"{root}-{i}";
            yield return Run(id, parent, i == links ? lastHoursOld : 40);
            parent = id;
        }
    }

    private static MarkingRunHold.RunState State(WorkflowInstance r) => new(r.Id, r.Status, r.SubStatus, r.UpdatedAt);

    [Test]
    public async Task A_live_run_seven_links_down_keeps_its_root_live()
    {
        // triage-item-cycle → AC authoring → document-lifecycle → document-review → review-panel
        // → review-single-reviewer → llm-call is six links; a split can be deeper.
        var roots = new[] { Run("a", null, 40), Run("b", null, 40), Run("c", null, 40) };
        var (store, lookups) = Store(Chain("a", 7, 1).Concat(Chain("b", 7, 40)));

        var live = await MarkingRunHold.LiveRunsAsync(store.Object, roots.Select(State), Now, Limit, CancellationToken.None);

        live.Should().BeEquivalentTo(new[] { "a" }, "only a's chain ends in a live run");
        lookups.Count.Should().BeLessThanOrEqualTo(8, "one lookup per level, not per run");
        lookups[0].Should().Be(3, "the first level reads the children of all three waiting roots at once");
    }

    [Test]
    public async Task A_run_that_is_live_itself_needs_no_lookup()
    {
        var (store, lookups) = Store(Array.Empty<WorkflowInstance>());

        var live = await MarkingRunHold.LiveRunsAsync(store.Object, new[] { State(Run("a", null, 1)) }, Now, Limit, CancellationToken.None);

        live.Should().Equal("a");
        lookups.Should().BeEmpty();
    }

    [Test]
    public async Task A_chain_that_loops_back_ends()
    {
        // A store that answers a child pointing back to an earlier run must not walk for ever.
        var roots = new[] { Run("a", null, 40) };
        var (store, lookups) = Store(new[] { Run("a-1", "a", 40), Run("a", "a-1", 40) });

        var live = await MarkingRunHold.LiveRunsAsync(store.Object, roots.Select(State), Now, Limit, CancellationToken.None);

        live.Should().BeEmpty();
        lookups.Count.Should().BeLessThanOrEqualTo(2);
    }

    [Test]
    public async Task A_starting_run_that_is_also_a_child_passes_its_liveness_up()
    {
        // b is checked as a run of its own and is also a's child; b is live only through c.
        var a = Run("a", null, 40);
        var b = Run("b", "a", 40);
        var (store, _) = Store(new[] { b, Run("c", "b", 1) });

        var live = await MarkingRunHold.LiveRunsAsync(store.Object, new[] { State(a), State(b) }, Now, Limit, CancellationToken.None);

        live.Should().BeEquivalentTo(new[] { "a", "b" });
    }

    [Test]
    public async Task A_starting_run_listed_after_its_parent_still_counts_for_it()
    {
        var a = Run("a", null, 40);
        var b = Run("b", "a", 1);
        var (store, _) = Store(new[] { b });

        var live = await MarkingRunHold.LiveRunsAsync(store.Object, new[] { State(a), State(b) }, Now, Limit, CancellationToken.None);

        live.Should().BeEquivalentTo(new[] { "a", "b" });
    }

    [Test]
    public async Task A_child_listed_before_its_parent_passes_its_liveness_up()
    {
        // The child-first order of the two tests above: b, live only through c, is listed before a.
        var a = Run("a", null, 40);
        var b = Run("b", "a", 40);
        var (store, _) = Store(new[] { b, Run("c", "b", 1) });

        var live = await MarkingRunHold.LiveRunsAsync(store.Object, new[] { State(b), State(a) }, Now, Limit, CancellationToken.None);

        live.Should().BeEquivalentTo(new[] { "a", "b" });
    }

    [Test]
    public async Task A_live_child_listed_before_its_parent_still_counts_for_it()
    {
        var a = Run("a", null, 40);
        var b = Run("b", "a", 1);
        var (store, _) = Store(new[] { b });

        var live = await MarkingRunHold.LiveRunsAsync(store.Object, new[] { State(b), State(a) }, Now, Limit, CancellationToken.None);

        live.Should().BeEquivalentTo(new[] { "a", "b" });
    }

    [Test]
    public void The_depth_limit_is_only_a_runaway_guard()
        => MarkingRunHold.MaxChildDepth.Should().BeGreaterThanOrEqualTo(16);
}
