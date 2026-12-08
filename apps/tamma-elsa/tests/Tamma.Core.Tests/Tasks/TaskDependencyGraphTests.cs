using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Tasks;

namespace Tamma.Core.Tests.Tasks;

[TestFixture]
public class TaskDependencyGraphTests
{
    private static TaskGraphInput T(string id, params string[] deps) => new(id, deps);

    [Test]
    public void Orders_tasks_after_their_prerequisites_keeping_list_order_for_ties()
    {
        var g = TaskDependencyGraph.Build([T("C", "A"), T("B"), T("A"), T("D", "B", "C")]);

        g.IsValid.Should().BeTrue();
        g.Order.Should().Equal("B", "A", "C", "D");
        g.Levels.Should().HaveCount(3);
        g.Levels[0].Should().Equal("B", "A");
        g.Levels[1].Should().Equal("C");
        g.Levels[2].Should().Equal("D");
    }

    [Test]
    public void Rejects_a_cycle_and_names_its_members()
    {
        var g = TaskDependencyGraph.Build([T("A", "C"), T("B", "A"), T("C", "B")]);

        g.IsValid.Should().BeFalse();
        g.Order.Should().BeEmpty();
        g.Violations.Should().Contain(v => v.Code == TaskDependencyGraph.Cycle && v.Message.Contains("A -> C -> B -> A"));
        g.Violations.Should().Contain(v => v.Code == TaskDependencyGraph.NoOrder);
        TaskDependencyGraph.Describe(g).Should().Contain("Cyclic");
    }

    [Test]
    public void Rejects_unknown_self_duplicate_and_missing_ids()
    {
        var g = TaskDependencyGraph.Build([T("A", "Z"), T("B", "B"), T("C"), T("C"), T(" ")]);

        g.IsValid.Should().BeFalse();
        g.Violations.Select(v => v.Code).Should().Contain([
            TaskDependencyGraph.UnknownDependency,
            TaskDependencyGraph.SelfDependency,
            TaskDependencyGraph.DuplicateId,
            TaskDependencyGraph.MissingId,
        ]);
    }

    [Test]
    public void Critical_path_is_the_longest_chain_and_has_no_slack()
    {
        // A -> B -> D is length 3; A -> C -> D is too, but B comes first. E is independent.
        var g = TaskDependencyGraph.Build([T("A"), T("B", "A"), T("C", "A"), T("D", "B", "C"), T("E")]);

        g.CriticalPath.Should().Equal("A", "B", "D");
        g.CriticalPathLength.Should().Be(3);
        var e = g.Nodes.Single(n => n.Id == "E");
        e.Critical.Should().BeFalse();
        e.Slack.Should().Be(2);
        g.Nodes.Single(n => n.Id == "A").Slack.Should().Be(0);
        // C ties with B, so it has no slack and is critical too.
        g.Nodes.Single(n => n.Id == "C").Should().Match<TaskGraphNode>(n => n.Slack == 0 && n.Critical);
    }

    [Test]
    public void Fractional_estimates_add_up_exactly()
    {
        var g = TaskDependencyGraph.BuildFromJson("""
            [{"id":"C","estimate":0.3},{"id":"A","estimate":0.1},{"id":"B","dependsOn":["A"],"estimate":0.2}]
            """);

        g.CriticalPathLength.Should().Be(0.3m);
        g.CriticalPath.Should().Equal("C");
        g.Nodes.Should().OnlyContain(n => n.Slack == 0 && n.Critical);
    }

    [Test]
    public void Huge_or_non_positive_estimates_are_bounded()
    {
        var g = TaskDependencyGraph.BuildFromJson("""
            [{"id":"A","estimate":1e300},{"id":"B","dependsOn":["A"],"estimate":-4}]
            """);

        g.IsValid.Should().BeTrue();
        g.Nodes.Single(n => n.Id == "A").Weight.Should().Be(TaskDependencyGraph.MaxWeight);
        g.Nodes.Single(n => n.Id == "B").Weight.Should().Be(1);
        g.CriticalPathLength.Should().Be(TaskDependencyGraph.MaxWeight + 1);
    }

    [TestCase("""[{"id":"A"},{"id":"B","dependsOn":"A"}]""")]
    [TestCase("""[{"id":"A"},{"id":"B","dependsOn":[1]}]""")]
    public void A_malformed_dependsOn_is_rejected_not_dropped(string json)
    {
        var g = TaskDependencyGraph.BuildFromJson(json);
        g.IsValid.Should().BeFalse();
        g.Violations.Single().Code.Should().Be(TaskDependencyGraph.Unreadable);
    }

    [Test]
    public void Estimates_weight_the_critical_path()
    {
        var g = TaskDependencyGraph.BuildFromJson("""
            {"tasks":[
              {"id":"A","estimate":1},
              {"id":"B","dependsOn":["A"],"estimate":1},
              {"id":"C","dependsOn":["A"],"estimate":5},
              {"id":"D","dependsOn":["B","C"]}
            ]}
            """);

        g.IsValid.Should().BeTrue();
        g.CriticalPath.Should().Equal("A", "C", "D");
        g.CriticalPathLength.Should().Be(7);
        g.Nodes.Single(n => n.Id == "B").Slack.Should().Be(4);
    }

    [Test]
    public void Downstream_lists_every_task_a_delay_would_reach()
    {
        var g = TaskDependencyGraph.Build([T("A"), T("B", "A"), T("C", "B"), T("D")]);

        g.Nodes.Single(n => n.Id == "A").Downstream.Should().Equal("B", "C");
        g.Nodes.Single(n => n.Id == "A").Dependents.Should().Equal("B");
        g.Nodes.Single(n => n.Id == "D").Downstream.Should().BeEmpty();
        g.Edges.Should().BeEquivalentTo([new TaskGraphEdge("A", "B"), new TaskGraphEdge("B", "C")]);
    }

    [Test]
    public void Parses_a_bare_array_and_reports_bad_json()
    {
        TaskDependencyGraph.BuildFromJson("""[{"id":"x","description":"d","kind":"code"}]""")
            .Nodes.Single().Should().Match<TaskGraphNode>(n => n.Description == "d" && n.Kind == "code" && n.Weight == 1);

        var bad = TaskDependencyGraph.BuildFromJson("{nope");
        bad.IsValid.Should().BeFalse();
        bad.Violations.Single().Code.Should().Be(TaskDependencyGraph.Unreadable);

        TaskDependencyGraph.BuildFromJson("""{"x":1}""").IsValid.Should().BeFalse();
    }

    [Test]
    public void Empty_list_is_a_valid_empty_graph()
    {
        var g = TaskDependencyGraph.Build([]);
        g.IsValid.Should().BeTrue();
        g.CriticalPath.Should().BeEmpty();
    }
}
