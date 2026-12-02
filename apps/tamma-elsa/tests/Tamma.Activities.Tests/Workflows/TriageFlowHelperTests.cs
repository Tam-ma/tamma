using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

[TestFixture]
public class TriageFlowHelperTests
{
    private const string ThreeTasks = """
    { "summary": "s", "subtasks": [
      { "id": "b", "title": "B", "description": "do b", "acceptanceCriteria": "b works", "dependsOn": ["a"] },
      { "id": "a", "title": "A", "description": "do a", "dependsOn": [] },
      { "id": "c", "title": "C", "description": "do c", "dependsOn": ["a", "b"] }
    ] }
    """;

    [Test]
    public void Ambiguity_routes()
    {
        TriageFlowHelper.RouteAmbiguity(SingleIssueCycleWorkflow.AmbiguityDecisionProceed, null).Should().Be(TriageFlowHelper.AmbiguityClear);
        TriageFlowHelper.RouteAmbiguity(SingleIssueCycleWorkflow.AmbiguityDecisionClarify, SingleIssueCycleWorkflow.ClarifyRouteClarified).Should().Be(TriageFlowHelper.AmbiguityClarified);
        TriageFlowHelper.RouteAmbiguity(SingleIssueCycleWorkflow.AmbiguityDecisionClarify, SingleIssueCycleWorkflow.ClarifyRouteHandOff).Should().Be(TriageFlowHelper.AmbiguityAssumed);
        TriageFlowHelper.RouteAmbiguity("", null).Should().Be(TriageFlowHelper.AmbiguityFailed);
    }

    [Test]
    public void Acceptance_criteria_detection()
    {
        TriageFlowHelper.HasAcceptanceCriteria("""{"body":"## Acceptance criteria\n- works"}""").Should().BeTrue();
        TriageFlowHelper.HasAcceptanceCriteria("""{"body":"please fix"}""").Should().BeFalse();
        TriageFlowHelper.HasAcceptanceCriteria(TriageFlowHelper.WithAcceptanceCriteria("""{"body":"x"}""", """["it works"]""")).Should().BeTrue();
    }

    [Test]
    public void Final_labels()
    {
        var d = new TriageItemCycleHelper.CycleDecision("ok", "p1", "bug", "simple", "auto", Array.Empty<string>(), "", Kind: "ui-bug");
        TriageFlowHelper.FinalLabels(true, d, TriageFlowHelper.SplitDone).Should().Equal("tamma:ui-bug", "tamma:p1", "tamma:auto", "tamma:split");
        TriageFlowHelper.FinalLabels(true, d, TriageFlowHelper.SplitPartial).Should().Contain("tamma:error");
        TriageFlowHelper.FinalLabels(false, d, null).Should().Equal("tamma:needs-human");
    }

    [Test]
    public void Only_issues_that_are_not_needs_human_split()
    {
        var d = new TriageItemCycleHelper.CycleDecision("ok", "p1", "feature", "complex", "assist", Array.Empty<string>(), "", Kind: "feature", Split: true);
        TriageFlowHelper.ShouldSplit(d, 5).Should().BeTrue();
        TriageFlowHelper.ShouldSplit(d, 0).Should().BeFalse();
        TriageFlowHelper.ShouldSplit(d with { Automation = "needs-human" }, 5).Should().BeFalse();
    }

    [Test]
    public void Child_drafts_are_ordered_linked_and_inherit_tamma_labels()
    {
        var json = TriageFlowHelper.BuildChildDrafts(ThreeTasks, 7, new[] { "tamma:feature", "tamma:assist", "tamma:split", "needs-design" });
        var drafts = JsonDocument.Parse(json).RootElement.EnumerateArray().ToList();
        drafts.Select(d => d.GetProperty("key").GetString()).Should().Equal("a", "b", "c");
        drafts[1].GetProperty("dependsOn").EnumerateArray().Select(x => x.GetString()).Should().Equal("a");
        drafts[1].GetProperty("body").GetString().Should().Contain("## Acceptance criteria");
        drafts[0].GetProperty("parentNumber").GetInt32().Should().Be(7);
        drafts[0].GetProperty("labels").EnumerateArray().Select(x => x.GetString()).Should().Equal("tamma:feature", "tamma:assist");
        TriageFlowHelper.CountSubtasks(ThreeTasks).Should().Be(3);
    }

    [Test]
    public void One_piece_is_not_a_split()
        => TriageFlowHelper.BuildChildDrafts("""{"subtasks":[{"id":"a","title":"A"}]}""", 7, Array.Empty<string>()).Should().Be("[]");

    [Test]
    public void Child_items_and_comment_come_from_created_issues()
    {
        var drafts = TriageFlowHelper.BuildChildDrafts(ThreeTasks, 7, new[] { "tamma:feature", "tamma:auto" });
        const string created = """[{"key":"a","title":"A","number":10,"created":true},{"key":"b","title":"B","number":0,"created":false}]""";
        var items = TriageFlowHelper.ChildItems(created, drafts, "o/r");
        items.Should().HaveCount(1);
        JsonDocument.Parse(items[0]).RootElement.GetProperty("number").GetInt32().Should().Be(10);
        TriageFlowHelper.SplitComment(created).Should().Contain("#10 A").And.NotContain("#0");
    }
}
