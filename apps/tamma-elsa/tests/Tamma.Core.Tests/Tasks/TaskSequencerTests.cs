using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Tasks;

namespace Tamma.Core.Tests.Tasks;

[TestFixture]
public class TaskSequencerTests
{
    private static IEnumerable<string> Ids(string json)
        => JsonDocument.Parse(json).RootElement.EnumerateArray().Select(e => e.GetProperty("id").GetString()!);

    [Test]
    public void Puts_prerequisites_first_and_keeps_task_bodies()
    {
        var s = TaskSequencer.Sequence("""
            [{"id":"T3","dependsOn":["T1","T2"],"files":["c"]},
             {"id":"T2","dependsOn":["T1"],"files":["b"]},
             {"id":"T1","files":["a"],"kind":"code"}]
            """);

        s.IsValid.Should().BeTrue();
        s.Order.Should().Equal("T1", "T2", "T3");
        Ids(s.TasksJson).Should().Equal("T1", "T2", "T3");
        JsonDocument.Parse(s.TasksJson).RootElement[0].GetProperty("kind").GetString().Should().Be("code");
    }

    [Test]
    public void An_ordered_list_comes_back_byte_for_byte()
    {
        const string json = """[{"id":"A"}, {"id":"B","dependsOn":["A"]}]""";
        TaskSequencer.Sequence(json).TasksJson.Should().Be(json);
    }

    [Test]
    public void Is_deterministic()
    {
        const string json = """[{"id":"C","dependsOn":["A"]},{"id":"B"},{"id":"A"}]""";
        TaskSequencer.Sequence(json).TasksJson.Should().Be(TaskSequencer.Sequence(json).TasksJson);
        TaskSequencer.Sequence(json).Order.Should().Equal("B", "A", "C");
    }

    [Test]
    public void Tasks_without_ids_keep_their_place()
    {
        var s = TaskSequencer.Sequence("""[{"description":"x"},{"id":"B"}]""");
        s.IsValid.Should().BeTrue();
        s.Order.Should().Equal("#0", "B");
    }

    [Test]
    public void A_dependsOn_can_never_reach_an_id_less_task()
    {
        TaskSequencer.Sequence("""[{"description":"prep"},{"id":"T1","dependsOn":["#0"]}]""")
            .IsValid.Should().BeFalse();
        var s = TaskSequencer.Sequence("""[{"description":"prep"},{"id":"#0"}]""");
        s.IsValid.Should().BeTrue();
        s.Order.Should().Equal("#0", "#0");
    }

    [TestCase("""[{"id":"A"},{"id":"A"}]""")]
    [TestCase("""[{"id":"A","dependsOn":["A"]}]""")]
    [TestCase("""[{"id":"A"},{"id":"B","dependsOn":["A",null]}]""")]
    public void Duplicates_self_dependencies_and_bad_items_are_rejected(string json)
        => TaskSequencer.Sequence(json).IsValid.Should().BeFalse();

    [Test]
    public void Padded_ids_and_dependencies_match()
    {
        var s = TaskSequencer.Sequence("""[{"id":" B ","dependsOn":[" A"]},{"id":"A "}]""");
        s.IsValid.Should().BeTrue();
        s.Order.Should().Equal("A", "B");
    }

    [Test]
    public void A_cycle_is_rejected_with_its_path()
    {
        var s = TaskSequencer.Sequence("""[{"id":"A","dependsOn":["B"]},{"id":"B","dependsOn":["A"]}]""");
        s.IsValid.Should().BeFalse();
        s.Error.Should().Be("Cyclic dependsOn: A -> B -> A");
    }

    [Test]
    public void Unknown_dependency_and_bad_json_are_rejected()
    {
        TaskSequencer.Sequence("""[{"id":"A","dependsOn":["Z"]}]""").IsValid.Should().BeFalse();
        TaskSequencer.Sequence("{x").IsValid.Should().BeFalse();
        TaskSequencer.Sequence("""[{"id":"A"},{"id":"B","dependsOn":"A"}]""").IsValid.Should().BeFalse();
        TaskSequencer.Sequence("""{"tasks":[]}""").IsValid.Should().BeFalse();
    }

    [Test]
    public void Empty_list_is_valid()
    {
        TaskSequencer.Sequence("[]").IsValid.Should().BeTrue();
        TaskSequencer.Sequence("").IsValid.Should().BeTrue();
    }
}
