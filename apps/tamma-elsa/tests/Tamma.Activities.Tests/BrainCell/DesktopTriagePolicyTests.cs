using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopTriagePolicy;

namespace Tamma.Activities.Tests.BrainCell;

[TestFixture]
public class DesktopTriagePolicyTests
{
    private const string Ok = WaitForDesktopStepActivity.OutcomeSucceeded;
    private const string Fail = WaitForDesktopStepActivity.OutcomeFailed;

    private static DesktopTriageState Start(string v = "v2", string labels = "[]")
        => P.Initial($$"""{"title":"Fix login","labels":{{labels}}}""", v);

    private static string Triage(string fields) => "{\"triage\":{" + fields + "}}";
    private const string Draft = "\"kind\":\"backend-bug\",\"priority\":\"p1\",\"automation\":\"auto\",\"split\":false";

    private static DesktopTriageState To(DesktopTriageState s, params (string Outcome, string? Receipt)[] steps)
    {
        foreach (var (o, r) in steps) s = P.Advance(s, o, r);
        return s;
    }

    private static DesktopTriageState Review(DesktopTriageState s, params bool[] votes)
    {
        foreach (var vote in votes)
            s = P.Advance(s, Ok, vote ? """{"review_approved":true}""" : """{"review_approved":false}""");
        return s;
    }

    [Test]
    public void Clear_issue_runs_mark_context_score_criteria_draft_review_labels()
    {
        var s = To(Start(),
            (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(Draft)));
        s = Review(s, true, true, false, true);
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:backend-bug", "tamma:p1", "tamma:auto");
        P.StepFor(s).Brief.Should().Contain("tamma:auto").And.NotContain("Fix login");

        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Unmark);
        P.StepFor(s).Brief.Should().Contain("tamma:triaging");
        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Complete);
        P.RunOutcomeOf(s).Should().Be("completed");
    }

    [Test]
    public void Ambiguous_issue_waits_with_no_deadline()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"ambiguous\"")));
        s.Stage.Should().Be(P.Ask);
        s = P.Advance(s, Ok, null);
        s.PendingWait.Should().NotBeNull();
        s.PendingWait!.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);
        P.StepJsonFor(s).Should().BeNull();

        P.ApplyHumanResponse(s, false, "answer").Stage.Should().Be(P.Fold);
        var skipped = P.ApplyHumanResponse(s, false, "skip");
        skipped.Stage.Should().Be(P.Criteria);
        skipped.Assumed.Should().BeTrue();
        var human = P.ApplyHumanResponse(s, false, "needs-human");
        human.Stage.Should().Be(P.WriteLabels);
        human.Labels.Should().Equal("tamma:needs-human");
    }

    [Test]
    public void V1_client_carries_on_as_written()
    {
        var s = To(Start("v1"), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"ambiguous\"")));
        s.Stage.Should().Be(P.Criteria);
        s.Assumed.Should().BeTrue();
    }

    [Test]
    public void Out_of_vocab_draft_is_revised()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null));
        s = P.Advance(s, Ok, Triage("\"kind\":\"enhancement\",\"priority\":\"p1\",\"automation\":\"auto\""));
        s.Stage.Should().Be(P.Draft);
        s.IsRevision.Should().BeTrue();
    }

    [Test]
    public void Rejected_review_revises_twice_then_needs_human()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null), (Ok, Triage(Draft)));
        for (var i = 0; i < P.MaxReviewRounds; i++)
        {
            s = Review(s, true, false, true, false);
            s.Stage.Should().Be(P.Draft);
            s = P.Advance(s, Ok, Triage(Draft));
        }
        s = Review(s, true, false, true, false);
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:needs-human");
    }

    [Test]
    public void Split_creates_children_with_parent_labels()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(Draft.Replace("\"split\":false", "\"split\":true"))));
        s = Review(s, true, true, true, false);
        s.Stage.Should().Be(P.Decompose);
        s = P.Advance(s, Ok, Triage("\"child_count\":3"));
        s.Stage.Should().Be(P.CreateChildren);
        P.StepFor(s).Brief.Should().Contain("tamma:backend-bug, tamma:p1, tamma:auto");
        s = P.Advance(s, Ok, Triage("\"child_count\":3"));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Contain("tamma:split");
    }

    [Test]
    public void Too_few_pieces_keeps_the_issue_whole()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(Draft.Replace("\"split\":false", "\"split\":true"))));
        s = Review(s, true, true, true, false);
        s = P.Advance(s, Ok, Triage("\"child_count\":1"));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().NotContain("tamma:split");
    }

    [Test]
    public void Failing_step_asks_the_person_and_carries_on_or_stops_with_the_error_label()
    {
        var asked = To(Start(), (Ok, null), (Fail, null), (Fail, null), (Fail, null));
        asked.Stage.Should().Be(P.Context);
        asked.PendingWait!.ReasonCode.Should().Be("step_failed");
        asked.PendingWait.Options.Select(o => o.Id).Should().Equal("retry", "abort");
        asked.PendingWait.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);

        var carried = P.ApplyHumanResponse(asked, false, "retry");
        carried.Stage.Should().Be(P.Context);
        carried.Attempts.Should().BeEmpty();
        P.StepJsonFor(carried).Should().NotBeNull();

        var stopped = P.ApplyHumanResponse(asked, false, "abort");
        stopped.Stage.Should().Be(P.WriteLabels);
        stopped.Labels.Should().Equal("tamma:error");
    }

    [Test]
    public void Failing_cleanup_steps_ask_the_person_too()
    {
        var labels = To(Start() with { Stage = P.WriteLabels }, (Fail, null), (Fail, null), (Fail, null));
        labels.IsTerminal.Should().BeFalse();
        labels.PendingWait!.ReasonCode.Should().Be("step_failed");
        P.ApplyHumanResponse(labels, false, "retry").Stage.Should().Be(P.WriteLabels);
        var gaveUp = P.ApplyHumanResponse(labels, false, "abort");
        gaveUp.Stage.Should().Be(P.Unmark);
        gaveUp.ReasonCode.Should().Be("labels_not_written");

        var unmark = To(Start() with { Stage = P.Unmark }, (Fail, null), (Fail, null), (Fail, null));
        unmark.IsTerminal.Should().BeFalse();
        P.ApplyHumanResponse(unmark, false, "retry").Stage.Should().Be(P.Unmark);
        P.ApplyHumanResponse(unmark, false, "abort").ReasonCode.Should().Be("marker_not_removed");
    }

    [Test]
    public void V1_failing_step_ends_with_error_label_and_failing_label_write_escalates()
    {
        var s = To(Start("v1"), (Ok, null), (Fail, null), (Fail, null), (Fail, null));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:error");

        s = To(s, (Fail, null), (Fail, null), (Fail, null));
        s.Stage.Should().Be(P.Unmark);
        s = P.Advance(s, Ok, null);
        s.Stage.Should().Be(P.Escalate);
    }

    [Test]
    public void Already_triaged_child_is_not_triaged_again()
    {
        var s = Start(labels: """["tamma:feature","tamma:assist"]""");
        s.Stage.Should().Be(P.Complete);
        s.ReasonCode.Should().Be("already_triaged");
    }

    [Test]
    public void Expired_or_over_budget_run_still_gets_marker_cleanup()
    {
        var s = P.Advance(Start() with { Stage = P.Context }, WaitForDesktopStepActivity.OutcomeExpired, null);
        s.Stage.Should().Be(P.Unmark);
        P.Advance(s, Ok, null).Stage.Should().Be(P.Halt);

        // The step cap is for v1 clients only.
        s = P.Advance(Start("v1") with { Stage = P.Context, Steps = P.MaxSteps }, Ok, null);
        s.Stage.Should().Be(P.WriteLabels);
        P.Advance(s, Ok, null).Stage.Should().Be(P.Unmark);
        P.Advance(Start() with { Stage = P.Context, Steps = P.MaxSteps * 10 }, Ok, null).Stage.Should().Be(P.Score);
    }

    [Test]
    public void Cell_input_only_contains_closed_triage_fields()
    {
        var issue = P.SafeIssueJson(new IssueContext
        {
            Title = "private title",
            Summary = "private summary",
            Labels = ["private label", "tamma:feature", "tamma:auto"]
        });
        issue.Should().NotContain("private");
        P.Initial(issue).ReasonCode.Should().Be("already_triaged");

        var receipt = P.ReceiptJsonFor(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Notes = "private notes",
            ActionKey = "private key",
            Triage = new TriageReceipt { Kind = "private kind", Priority = "HIGH", Automation = "tamma-auto", Split = true }
        });
        receipt.Should().NotContain("private").And.Contain("\"priority\":\"p1\"").And.Contain("\"automation\":\"auto\"");
    }

    [Test]
    public void State_round_trips()
    {
        var s = To(Start(), (Ok, null));
        P.Deserialize(P.Serialize(s)).Should().BeEquivalentTo(s);
    }
}
