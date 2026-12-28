using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>The Desktop <c>accept</c> stage (final acceptance) in <see cref="DesktopCyclePolicy"/>.</summary>
[TestFixture]
public class DesktopAcceptStageTests
{
    private const string AllMet = "{\"status\":\"succeeded\",\"acceptance\":{\"criteria\":2,\"met\":2,\"unmet\":0,\"untested\":0}}";

    private static DesktopCycleState At(
        string stage, string protocol = "v2", string issueJson = "{\"title\":\"t\"}", bool acceptanceSupported = true)
        => DesktopCyclePolicy.Initial(issueJson, isChild: false, protocolVersion: protocol, acceptanceSupported: acceptanceSupported) with { Stage = stage };

    private const string ChoreIssue = "{\"title\":\"t\",\"labels\":[\"tamma:chore\"]}";
    private const string CodeIssue = "{\"title\":\"t\",\"labels\":[\"tamma:feature\"]}";
    private const string PersonAnswer = "Keep the CSV header row and put the export button on the toolbar.";

    // ── A client that cannot report acceptance (today's Desktop and gateway) ──

    [TestCase("v2", DesktopCyclePolicy.Push)]
    [TestCase("v1", DesktopCyclePolicy.Complete)]
    public void WithoutAcceptanceSupport_ReviewGoesStraightToDelivery_WithoutAPause(string protocol, string next)
    {
        var review = At(DesktopCyclePolicy.Review, protocol, acceptanceSupported: false);
        var s = DesktopCyclePolicy.Advance(review, WaitForDesktopStepActivity.OutcomeSucceeded, null);
        s.Stage.Should().Be(next, "a client that cannot judge acceptance is never handed the accept step");
        s.PendingWait.Should().BeNull();
        DesktopCyclePolicy.SkippedAcceptance(review, s).Should().BeTrue("the skip is recorded as acceptance.not_judged");
    }

    // ── What run.finished carries: a judged success vs an unjudged one ──

    [TestCase("v2")]
    [TestCase("v1")]
    public void WithoutAcceptanceSupport_TheRunIsMarkedNotJudged_AndKeepsItToTheEnd(string protocol)
    {
        var s = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Review, protocol, acceptanceSupported: false),
            WaitForDesktopStepActivity.OutcomeSucceeded, null);
        s.Acceptance.Should().Be(DesktopCyclePolicy.AcceptanceNotJudged);
        DesktopCyclePolicy.Deserialize(DesktopCyclePolicy.Serialize(s)).Acceptance
            .Should().Be(DesktopCyclePolicy.AcceptanceNotJudged, "the mark survives the state round trip to run.finished");
    }

    [Test]
    public void APassedAccept_IsMarkedJudged()
        => DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept), WaitForDesktopStepActivity.OutcomeSucceeded, AllMet)
            .Acceptance.Should().Be(DesktopCyclePolicy.AcceptanceJudged);

    [Test]
    public void APersonAcceptingAtTheGapsQuestion_IsMarkedAcceptedByPerson()
    {
        var paused = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept), WaitForDesktopStepActivity.OutcomeBlocked, AllMet);
        DesktopCyclePolicy.ApplyHumanResponse(paused, false, "accept", null).Acceptance
            .Should().Be(DesktopCyclePolicy.AcceptanceAcceptedByPerson);
        DesktopCyclePolicy.ApplyHumanResponse(paused, false, "revise", null).Acceptance.Should().BeNull();
    }

    [Test]
    public void AcceptWithGaps_OrAReviewWithAcceptanceSupport_IsNotMarked()
    {
        DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept), WaitForDesktopStepActivity.OutcomeSucceeded,
                "{\"status\":\"succeeded\",\"acceptance\":{\"criteria\":2,\"met\":1,\"unmet\":1,\"untested\":0}}")
            .Acceptance.Should().BeNull();
        DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Review), WaitForDesktopStepActivity.OutcomeSucceeded, null)
            .Acceptance.Should().BeNull("accept still has to run");
    }

    [Test]
    public void WithAcceptanceSupport_ReviewStillGoesToAccept_AndIsNotASkip()
    {
        var review = At(DesktopCyclePolicy.Review);
        var s = DesktopCyclePolicy.Advance(review, WaitForDesktopStepActivity.OutcomeSucceeded, null);
        s.Stage.Should().Be(DesktopCyclePolicy.Accept);
        DesktopCyclePolicy.SkippedAcceptance(review, s).Should().BeFalse();
    }

    [Test]
    public void ReviewRevision_WithoutAcceptanceSupport_IsNotASkip()
    {
        var review = At(DesktopCyclePolicy.Review, acceptanceSupported: false);
        var s = DesktopCyclePolicy.Advance(review, WaitForDesktopStepActivity.OutcomeNeedsRevision, null);
        s.Stage.Should().Be(DesktopCyclePolicy.Implement);
        DesktopCyclePolicy.SkippedAcceptance(review, s).Should().BeFalse();
    }

    [Test]
    public void GapsAnsweredRevise_KeepTheAnswerAndTheGapFilePointer()
    {
        var s = At(DesktopCyclePolicy.Accept) with
        {
            Attempts = new Dictionary<string, int> { [DesktopCyclePolicy.Accept] = 2 },
            Replanned = true,
        };
        s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision, null);
        s.PendingWait.Should().NotBeNull();
        var revised = DesktopCyclePolicy.ApplyHumanResponse(s, false, "revise", PersonAnswer);
        revised.Stage.Should().Be(DesktopCyclePolicy.Implement);
        revised.LastNotes.Should().StartWith(PersonAnswer).And.EndWith(DesktopCyclePolicy.AcceptGapNote);
    }

    [Test]
    public void BlockedAccept_AnsweredRevise_CarriesThePersonsAnswerIntoTheImplementBrief()
    {
        var s = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept, issueJson: ChoreIssue),
            WaitForDesktopStepActivity.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        s.PendingWait!.Options.Select(o => o.Id).Should().Contain("revise");

        var revised = DesktopCyclePolicy.ApplyHumanResponse(s, false, "revise", PersonAnswer);
        revised.Stage.Should().Be(DesktopCyclePolicy.Implement);
        revised.LastNotes.Should().Be(PersonAnswer);
        DesktopCyclePolicy.StepFor(revised).Brief.Should().Contain(PersonAnswer)
            .And.NotContain("acceptance.json", "nothing was judged, so there is no gap file to point at");
    }

    [Test]
    public void BlockedAccept_AnsweredRevise_ForACodeTask_SendsTheAnswerToTheCodingChild()
    {
        var s = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept, issueJson: CodeIssue),
            WaitForDesktopStepActivity.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        var revised = DesktopCyclePolicy.ApplyHumanResponse(s, false, "revise", PersonAnswer);
        revised.Stage.Should().Be(DesktopCyclePolicy.Implement);
        DesktopCyclePolicy.FanOutJsonFor(revised).Should().Contain(PersonAnswer).And.NotContain("acceptance.json");
    }

    [Test]
    public void AcceptWithoutCounts_SetsNoGapFilePointer()
    {
        var s = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept), WaitForDesktopStepActivity.OutcomeSucceeded, "{\"status\":\"succeeded\"}");
        s.LastNotes.Should().NotBe(DesktopCyclePolicy.AcceptGapNote);
        s.PendingWait!.Question.Should().NotContain("acceptance.json");

        var revisedWithoutAnswer = DesktopCyclePolicy.ApplyHumanResponse(s, false, "revise", null);
        revisedWithoutAnswer.LastNotes.Should().NotBe(DesktopCyclePolicy.AcceptGapNote);
        DesktopCyclePolicy.StepFor(revisedWithoutAnswer).Brief.Should().NotContain("acceptance.json");
    }

    [Test]
    public void CountsWithUnmet_StillGoBackToImplement_WithTheGapFilePointer()
    {
        var receipt = "{\"status\":\"succeeded\",\"acceptance\":{\"criteria\":3,\"met\":2,\"unmet\":1,\"untested\":0}}";
        var s = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept, issueJson: ChoreIssue), WaitForDesktopStepActivity.OutcomeSucceeded, receipt);
        s.Stage.Should().Be(DesktopCyclePolicy.Implement);
        s.PendingWait.Should().BeNull();
        s.IsRevision.Should().BeTrue();
        s.LastNotes.Should().Be(DesktopCyclePolicy.AcceptGapNote);
        DesktopCyclePolicy.StepFor(s).Brief.Should().Contain("acceptance.json");
    }

    [TestCase("v1", DesktopCyclePolicy.Complete)]
    [TestCase("v2", DesktopCyclePolicy.Push)]
    public void Review_GoesToAccept_ThenDelivery(string protocol, string afterAccept)
    {
        var s = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Review, protocol), WaitForDesktopStepActivity.OutcomeSucceeded, null);
        s.Stage.Should().Be(DesktopCyclePolicy.Accept);
        s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded, AllMet);
        s.Stage.Should().Be(afterAccept);
    }

    [Test]
    public void Gaps_GoBackToImplement_OnTheirOwnBudget_AndTheCellKeepsNoGapText()
    {
        var s = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept), WaitForDesktopStepActivity.OutcomeNeedsRevision,
            "{\"status\":\"needs_revision\",\"notes\":\"AC-2 secret gap text\"}");
        s.Stage.Should().Be(DesktopCyclePolicy.Implement);
        s.IsRevision.Should().BeTrue();
        s.Attempts.Should().ContainKey(DesktopCyclePolicy.Accept).WhoseValue.Should().Be(1);
        s.LastNotes.Should().Be(DesktopCyclePolicy.AcceptGapNote);
        DesktopCyclePolicy.StepFor(s).Brief.Should().Contain("acceptance.json").And.NotContain("secret gap text");
    }

    [Test]
    public void AcceptRework_HasItsOwnBudget_WhichAPassingReviewDoesNotGiveBack()
    {
        var s = At(DesktopCyclePolicy.Accept);
        s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision, null); // acceptance rework 1
        s = DesktopCyclePolicy.Advance(s with { Stage = DesktopCyclePolicy.Review }, WaitForDesktopStepActivity.OutcomeSucceeded, null);
        s.Stage.Should().Be(DesktopCyclePolicy.Accept);
        s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision, null); // acceptance rework 2
        s.Stage.Should().Be(DesktopCyclePolicy.Implement);
        s = s with { Stage = DesktopCyclePolicy.Accept };
        s = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsRevision, null); // 3 > 2: spent
        s.Stage.Should().Be(DesktopCyclePolicy.Plan, "out of attempts goes back to plan first");
        s.Replanned.Should().BeTrue();
        s = s with { Stage = DesktopCyclePolicy.Accept };
        for (var i = 0; i < 3; i++)
            s = DesktopCyclePolicy.Advance(s with { Stage = DesktopCyclePolicy.Accept }, WaitForDesktopStepActivity.OutcomeNeedsRevision, null);
        s.PendingWait.Should().NotBeNull("out of attempts again after the re-plan asks the person");
        s.PendingWait!.Options.Select(o => o.Id).Should().Equal("revise", "abort");
    }

    [TestCase("{\"status\":\"succeeded\"}")]
    [TestCase("{\"status\":\"succeeded\",\"acceptance\":{\"criteria\":0,\"met\":0,\"unmet\":0,\"untested\":0}}")]
    public void Succeeded_WithoutCriteriaOrCounts_IsNotAnAccept(string receipt)
    {
        var v1 = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept, "v1"), WaitForDesktopStepActivity.OutcomeSucceeded, receipt);
        v1.Stage.Should().Be(DesktopCyclePolicy.Escalate);
        v1.ReasonCode.Should().Be("blocked");

        var v2 = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept), WaitForDesktopStepActivity.OutcomeSucceeded, receipt);
        v2.Stage.Should().Be(DesktopCyclePolicy.Accept);
        v2.PendingWait.Should().NotBeNull();
        DesktopCyclePolicy.ApplyHumanResponse(v2, false, "accept", null).Stage.Should().Be(DesktopCyclePolicy.Escalate);
    }

    [TestCase(1, 0)]
    [TestCase(0, 1)]
    public void Succeeded_WithUnmetOrUntested_IsAGap(int unmet, int untested)
    {
        var receipt = $"{{\"status\":\"succeeded\",\"acceptance\":{{\"criteria\":2,\"met\":{2 - unmet - untested},\"unmet\":{unmet},\"untested\":{untested}}}}}";
        DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept), WaitForDesktopStepActivity.OutcomeSucceeded, receipt)
            .Stage.Should().Be(DesktopCyclePolicy.Implement);
    }

    [Test]
    public void Unsure_V2_PausesWithAcceptReviseAbort()
    {
        var s = DesktopCyclePolicy.Advance(At(DesktopCyclePolicy.Accept), WaitForDesktopStepActivity.OutcomeBlocked, AllMet);
        s.PendingWait!.Kind.Should().Be("escalation");
        s.PendingWait.Options.Select(o => o.Id).Should().Equal("accept", "revise", "abort");

        DesktopCyclePolicy.ApplyHumanResponse(s, false, "accept", null).Stage.Should().Be(DesktopCyclePolicy.Push);
        var revised = DesktopCyclePolicy.ApplyHumanResponse(s, false, "revise", null);
        revised.Stage.Should().Be(DesktopCyclePolicy.Implement);
        revised.IsRevision.Should().BeTrue();
        // The check met everything, so there are no gaps to tell of; what the person says is all there is.
        DesktopCyclePolicy.StepFor(revised).Brief.Should().NotContain("acceptance.json");
        var said = DesktopCyclePolicy.ApplyHumanResponse(s, false, "revise", "Sort by date.");
        DesktopCyclePolicy.StepFor(said).Brief.Should().Contain("> Sort by date.").And.NotContain("acceptance.json");
        DesktopCyclePolicy.ApplyHumanResponse(s, false, "abort", null).Stage.Should().Be(DesktopCyclePolicy.Escalate);
    }

    [TestCase(2, 0, 0)]
    [TestCase(0, 1, 0)]
    [TestCase(0, 0, 1)]
    public void InvalidOrIncompleteCounts_CannotBeApproved(int met, int unmet, int untested)
    {
        var receipt = BrainCellWire.Serialize(new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Acceptance = new AcceptanceCounts { Criteria = 1, Met = met, Unmet = unmet, Untested = untested },
        });
        var state = At(DesktopCyclePolicy.Accept) with
        {
            Attempts = new Dictionary<string, int> { [DesktopCyclePolicy.Accept] = 2 },
            Replanned = true,
        };
        state = DesktopCyclePolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded, receipt);

        state.PendingWait!.Options.Select(o => o.Id).Should().Equal("revise", "abort");
        DesktopCyclePolicy.ApplyHumanResponse(state, false, "accept", null).Stage.Should().Be(DesktopCyclePolicy.Escalate);
    }

    [Test]
    public void AcceptanceReceiptProjection_AllowsOnlyStatusAndCounts()
    {
        var receipt = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Acceptance = new AcceptanceCounts { Criteria = 2, Met = 2, Unmet = 0, Untested = 0 },
            Notes = "private criterion",
            Outcome = "private evidence",
            ActionKey = "private action",
            ActionOutcome = ActionOutcome.Denied,
            TestsPassed = false,
            Counts = new() { ["private count key"] = 1 },
        };
        DesktopCyclePolicy.AcceptanceReceiptJson(receipt).Should().Be(AllMet);
    }

    [Test]
    public void AcceptStep_UsesTesterThenReviewer_ReadOnly()
    {
        var step = DesktopCyclePolicy.StepFor(At(DesktopCyclePolicy.Accept));
        step.StageId.Should().Be("accept");
        step.ExactCalls.OfType<ExactCall.ProviderTurn>().Select(c => c.Role)
            .Should().Equal(BrainRole.Tester, BrainRole.Reviewer);
        step.Brief.Should().Contain("Never add, split or reword criteria");
    }

    [Test]
    public void ReceiptCounts_RequireExplicitUnmetAndUntestedCounts()
    {
        var parse = () => BrainCellWire.Deserialize<StepReceipt>(
            """{"status":"succeeded","acceptance":{"criteria":2,"met":2}}""");
        parse.Should().Throw<System.Text.Json.JsonException>();
    }

    [Test]
    public void ReceiptCounts_RoundTripOnTheWire()
    {
        var receipt = BrainCellWire.Deserialize<StepReceipt>(AllMet);
        receipt.Acceptance!.Criteria.Should().Be(2);
        BrainCellWire.Serialize(receipt).Should().Contain("\"acceptance\":{\"criteria\":2,\"met\":2,\"unmet\":0,\"untested\":0}");
        DesktopCyclePolicy.AcceptanceCountsOf(AllMet)!.Met.Should().Be(2);
    }
}
