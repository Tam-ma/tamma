using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.Core.Requirements;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Ask for requirements before planning. After the pre-route the cycle scores ambiguity; when
/// the request is unclear it asks clarifying questions on the issue and waits. Answers continue
/// to planning with the clarified requirement; no answer hands the issue to a person; every
/// awaited child result is checked and failures go to the loud sink.
/// </summary>
[TestFixture]
public class SingleIssueCycleClarificationGateTests
{
    private static FlowGraph Cycle() => new(new SingleIssueCycleWorkflow());

    private static bool WaitsForCompletion(DispatchWorkflow d) => d.WaitForCompletion?.Expression?.Value switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var r) && r,
        _ => false,
    };

    private static string? Target(DispatchWorkflow d) => d.WorkflowDefinitionId?.Expression?.Value?.ToString();

    [Test]
    public void Ambiguity_is_scored_after_the_pre_route_and_before_context_gathering()
    {
        var g = Cycle();
        var score = g.Activity<DispatchWorkflow>("ScoreAmbiguity");
        Target(score).Should().Be("ambiguity-scoring");
        WaitsForCompletion(score).Should().BeTrue("the score decides whether to ask; it must be awaited");

        g.HasEdge("EmitCycleStarted", "TriagedAlready").Should().BeTrue();
        g.HasEdge("TriagedAlready", "ScoreAmbiguity", "False").Should().BeTrue("an issue triage has not seen is scored first");
        g.HasEdge("EmitCycleStarted", "GatherContext").Should().BeFalse("planning never starts before the clarity check");
        g.Reachable("IssuePreRoute", "Plan").Should().Contain("ScoreAmbiguity");
        g.Reachable("IssuePreRoute", "Question").Should().NotContain("ScoreAmbiguity");
    }

    [Test]
    public void An_unusable_ambiguity_result_fails_the_cycle_loud()
    {
        var g = Cycle();
        g.HasEdge("ScoreAmbiguity", "ExtractAmbiguity").Should().BeTrue();
        g.HasEdge("ExtractAmbiguity", "AmbiguityOk").Should().BeTrue();
        g.HasEdge("AmbiguityOk", "EmitStepFailed", "False").Should().BeTrue();
        g.Reachable("AmbiguityOk", "False").Should().NotContain("GatherContext");
    }

    [Test]
    public void The_verdict_is_recorded_at_intake_and_after_clarification_and_nothing_branches_on_it()
    {
        var g = Cycle();
        g.HasEdge("AmbiguityOk", "RecordVerdictAtIntake", "True").Should().BeTrue();
        g.HasEdge("RecordVerdictAtIntake", "NeedsClarification").Should().BeTrue();
        g.Ports("RecordVerdictAtIntake").Should().OnlyContain(p => p == "" || p == "Done",
            "the verdict is advisory — the workflow must not branch on it");
        g.Has("RecordVerdictAfterClarification").Should().BeTrue();
        g.Ports("RecordVerdictAfterClarification").Should().OnlyContain(p => p == "" || p == "Done");

        var fixedGates = g.Activity<RecordAutomationVerdictActivity>("RecordVerdictAtIntake").FixedCheckpoints;
        fixedGates.Should().NotBeNull("the cycle's human merge gate is always a checkpoint");
    }

    [Test]
    public void A_clear_request_goes_straight_to_context_gathering()
    {
        var g = Cycle();
        g.HasEdge("NeedsClarification", "GatherContext", "False").Should().BeTrue();
        g.Reachable("NeedsClarification", "False").Should().NotContain("AskClarifyingQuestions");
    }

    [Test]
    public void An_unclear_request_asks_and_awaits_the_answers()
    {
        var g = Cycle();
        g.HasEdge("NeedsClarification", "AskClarifyingQuestions", "True").Should().BeTrue();
        var ask = g.Activity<DispatchWorkflow>("AskClarifyingQuestions");
        Target(ask).Should().Be("clarifying-questions");
        WaitsForCompletion(ask).Should().BeTrue("planning must wait for the answers");

        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(SingleIssueCycleWorkflow), "AskClarifyingQuestions");
        input.Should().NotBeNull();
        input!.Keys.Should().Contain(new[] { "repository", "issueNumber", "issueId", "requirement", "tenantId", "sessionId" },
            "the questions are posted on this issue and the wait is tenant-scoped");
    }

    [Test]
    public void Answers_continue_to_planning_with_the_clarified_requirement()
    {
        var g = Cycle();
        g.HasEdge("AskClarifyingQuestions", "ExtractClarification").Should().BeTrue();
        g.HasEdge("ExtractClarification", "ClarificationOutcome").Should().BeTrue();
        g.HasEdge("ClarificationOutcome", "ApplyClarification", "Clarified").Should().BeTrue();
        g.HasEdge("ApplyClarification", "RecordVerdictAfterClarification").Should().BeTrue();
        g.HasEdge("RecordVerdictAfterClarification", "GatherContext").Should().BeTrue();
    }

    [Test]
    public void No_answer_hands_off_to_a_person_honestly_and_never_plans()
    {
        var g = Cycle();
        g.HasEdge("ClarificationOutcome", "HandOffClarification", "HandOff").Should().BeTrue();
        var handOff = g.Activity<DispatchWorkflow>("HandOffClarification");
        Target(handOff).Should().Be("update-issue-status");
        WaitsForCompletion(handOff).Should().BeTrue("the label and comment are the hand-off; they must be confirmed");

        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(SingleIssueCycleWorkflow), "HandOffClarification");
        ((IEnumerable<string>)input!["addLabels"]).Should().Contain("needs-human");

        g.HasEdge("HandOffClarification", "ClarificationHandOffPosted").Should().BeTrue();
        g.HasEdge("ClarificationHandOffPosted", "EmitStepFailed", "False").Should().BeTrue("a failed hand-off post is loud");
        var after = g.Reachable("ClarificationHandOffPosted", "True");
        after.Should().Contain("EmitClarificationHandedOff").And.Contain("ReportClarificationNeedsHuman").And.Contain("Finish");
        after.Should().NotContain("GatherContext").And.NotContain("ReportSuccess").And.NotContain("EmitCycleCompleted");
        g.Activity<ReportCycleResultActivity>("ReportClarificationNeedsHuman").Reason.Expression!.Value.Should().Be("needsHuman");
    }

    [Test]
    public void A_failed_clarification_run_goes_to_the_loud_sink()
    {
        var g = Cycle();
        g.HasEdge("ClarificationOutcome", "ClarificationFailed", "Failed").Should().BeTrue();
        g.HasEdge("ClarificationFailed", "EmitStepFailed", "False").Should().BeTrue();
        g.Reachable("ClarificationFailed").Should().NotContain("GatherContext");
    }

    // ── pure helpers ─────────────────────────────────────────────────

    [TestCase("clarify", true)]
    [TestCase("proceed", true)]
    [TestCase("", false)]
    [TestCase(null, false)]
    [TestCase("something", false)]
    public void Only_a_clarify_or_proceed_decision_is_usable(string? decision, bool ok)
        => SingleIssueCycleWorkflow.IsAmbiguityDecisionUsable(decision).Should().Be(ok);

    [TestCase("clarified", true, SingleIssueCycleWorkflow.ClarifyRouteClarified)]
    [TestCase("clarified", false, SingleIssueCycleWorkflow.ClarifyRouteHandOff)]
    [TestCase("timed_out", false, SingleIssueCycleWorkflow.ClarifyRouteHandOff)]
    [TestCase("delivery_failed", false, SingleIssueCycleWorkflow.ClarifyRouteHandOff)]
    [TestCase("failed", false, SingleIssueCycleWorkflow.ClarifyRouteFailed)]
    [TestCase("", false, SingleIssueCycleWorkflow.ClarifyRouteFailed)]
    [TestCase(null, false, SingleIssueCycleWorkflow.ClarifyRouteFailed)]
    public void Clarification_results_route_honestly(string? status, bool resolved, string route)
    {
        var result = status is null ? null : new Dictionary<string, object> { ["status"] = status, ["resolved"] = resolved };
        SingleIssueCycleWorkflow.RouteClarification(result).Should().Be(route);
    }

    [Test]
    public void Each_hand_off_reason_gets_its_own_honest_comment()
    {
        SingleIssueCycleWorkflow.ClarificationHandOffMessage("delivery_failed").Should().Contain("could not post");
        SingleIssueCycleWorkflow.ClarificationHandOffMessage("timed_out").Should().Contain("no answer");
        SingleIssueCycleWorkflow.ClarificationHandOffMessage("clarified").Should().Contain("still not clear");
    }

    [Test]
    public void Only_the_still_unclear_hand_off_starts_a_new_round()
    {
        // A new round (the anchor) means "replies before this were already used". That is true
        // only after answers were incorporated. After a timeout no answers were taken, so the
        // replies since the questions — including any posted during the wait — must still count.
        TammaCommentMarker.IsClarifyAnchor(SingleIssueCycleWorkflow.ClarificationHandOffMessage("clarified"))
            .Should().BeTrue();
        TammaCommentMarker.IsClarifyAnchor(SingleIssueCycleWorkflow.ClarificationHandOffMessage("timed_out"))
            .Should().BeFalse("replies posted during the wait must still be read on re-queue");
        TammaCommentMarker.IsClarifyAnchor(SingleIssueCycleWorkflow.ClarificationHandOffMessage("delivery_failed"))
            .Should().BeFalse("no questions were posted, so there is no round to mark");
    }

    [Test]
    public void The_clarified_requirement_is_merged_into_the_work_item_for_planning()
    {
        var resolution = "{\"phase\":\"resolution\",\"clarifiedRequirement\":\"web app with OAuth2\",\"resolved\":true}";
        var enriched = SingleIssueCycleWorkflow.EnrichWorkItem("{\"number\":42,\"title\":\"widgets\"}", resolution);

        using var doc = System.Text.Json.JsonDocument.Parse(enriched);
        doc.RootElement.GetProperty("title").GetString().Should().Be("widgets", "the original work item is kept");
        doc.RootElement.GetProperty("clarifiedRequirement").GetString().Should().Be("web app with OAuth2");
        doc.RootElement.GetProperty("clarification").GetProperty("resolved").GetBoolean().Should().BeTrue();
    }

    [Test]
    public void Enrichment_tolerates_a_non_json_work_item()
    {
        var enriched = SingleIssueCycleWorkflow.EnrichWorkItem("plain text", "{\"clarifiedRequirement\":\"x\"}");
        using var doc = System.Text.Json.JsonDocument.Parse(enriched);
        doc.RootElement.GetProperty("original").GetString().Should().Be("plain text");
        doc.RootElement.GetProperty("clarifiedRequirement").GetString().Should().Be("x");
    }

    [Test]
    public void The_cycle_previews_the_same_actions_the_verdict_knows_about()
        => AutomationVerdict.CycleDeliveryActions.Should().Contain("effect:git.merge.main");

    [Test]
    public void A_triaged_issue_reuses_the_triage_findings_instead_of_gathering_context_again()
    {
        var g = Cycle();
        g.HasEdge("TriagedAlready", "ReadTriageFindings", "True").Should().BeTrue();
        g.HasEdge("TriageFindingsUsable", "ContextOk", "True").Should().BeTrue();
        g.HasEdge("TriageFindingsUsable", "GatherContext", "False").Should().BeTrue("missing findings fall back to a normal scan");
    }
}
