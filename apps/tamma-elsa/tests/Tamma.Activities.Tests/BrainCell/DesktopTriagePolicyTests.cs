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

    [Test]
    public void Clear_issue_runs_mark_context_score_criteria_draft_review_labels()
    {
        var s = To(Start(),
            (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(Draft)), (Ok, """{"review_approved":true}"""));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:backend-bug", "tamma:p1", "tamma:auto");
        P.StepFor(s).Brief.Should().Contain("tamma:triaging").And.Contain("tamma:auto").And.NotContain("Fix login");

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

        P.ApplyHumanResponse(s, false, "answer", "x").Stage.Should().Be(P.Fold);
        var skipped = P.ApplyHumanResponse(s, false, "skip", null);
        skipped.Stage.Should().Be(P.Criteria);
        skipped.Assumed.Should().BeTrue();
        var human = P.ApplyHumanResponse(s, false, "needs-human", null);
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
            s = P.Advance(s, Ok, """{"review_approved":false}""");
            s.Stage.Should().Be(P.Draft);
            s = P.Advance(s, Ok, Triage(Draft));
        }
        s = P.Advance(s, Ok, """{"review_approved":false}""");
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:needs-human");
    }

    [Test]
    public void Split_creates_children_with_parent_labels()
    {
        var s = To(Start(), (Ok, null), (Ok, null), (Ok, Triage("\"clarity\":\"clear\"")), (Ok, null),
            (Ok, Triage(Draft.Replace("\"split\":false", "\"split\":true"))), (Ok, """{"review_approved":true}"""));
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
            (Ok, Triage(Draft.Replace("\"split\":false", "\"split\":true"))), (Ok, """{"review_approved":true}"""),
            (Ok, Triage("\"child_count\":1")));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().NotContain("tamma:split");
    }

    [Test]
    public void Failing_step_ends_with_error_label_and_failing_label_write_escalates()
    {
        var s = To(Start(), (Ok, null), (Fail, null), (Fail, null), (Fail, null));
        s.Stage.Should().Be(P.WriteLabels);
        s.Labels.Should().Equal("tamma:error");

        s = To(s, (Fail, null), (Fail, null), (Fail, null));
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
    public void State_round_trips()
    {
        var s = To(Start(), (Ok, null));
        P.Deserialize(P.Serialize(s)).Should().BeEquivalentTo(s);
    }
}
