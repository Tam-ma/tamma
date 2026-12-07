using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Acceptance;

namespace Tamma.Core.Tests.Acceptance;

[TestFixture]
public class FinalAcceptanceTests
{
    private const string CriteriaDoc = """
        {"issueId":"o/r#1","criteria":[
          {"id":"AC-1","form":"checklist","statement":"Export button exists","verifiable":true},
          {"id":"AC-2","form":"given-when-then","given":"a report","when":"exported","then":"the file is UTF-8","verifiable":true}
        ]}
        """;

    private static IReadOnlyList<(string Id, string Text)> Criteria => FinalAcceptance.ReadCriteria(CriteriaDoc);

    private static IReadOnlyList<CriterionResult> Results(string ac1, string ac2) => new[]
    {
        new CriterionResult("AC-1", ac1, "e1"),
        new CriterionResult("AC-2", ac2, "e2"),
    };

    [Test]
    public void ReadCriteria_ReadsBothForms()
    {
        Criteria.Should().HaveCount(2);
        Criteria[0].Should().Be(("AC-1", "Export button exists"));
        Criteria[1].Text.Should().Be("Given a report, when exported, then the file is UTF-8");
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("{}")]
    [TestCase("not json")]
    [TestCase("{\"criteria\":[]}")]
    public void ReadCriteria_NoCriteria_IsEmpty(string? json)
        => FinalAcceptance.ReadCriteria(json).Should().BeEmpty();

    [Test]
    public void ReadVerification_EveryCriterionGetsOneResult_MissingIsUntested_ExtraIsDropped()
    {
        const string comments = """
            [{"File":"AC-1","Line":null,"Comment":"covered by ExportTests","Severity":"met"},
             {"file":"AC-9","comment":"invented","severity":"unmet"}]
            """;
        var results = FinalAcceptance.ReadVerification(Criteria, comments);

        results.Select(r => r.Id).Should().Equal("AC-1", "AC-2");
        results[0].Status.Should().Be(FinalAcceptance.Met);
        results[0].Evidence.Should().Be("covered by ExportTests");
        results[1].Status.Should().Be(FinalAcceptance.Untested, "the verifier said nothing about AC-2");
    }

    [TestCase("""[{"file":"AC-1","severity":"met","comment":"passes"},{"file":"AC-1","severity":"unmet","comment":"fails"}]""")]
    [TestCase("""[{"file":"AC-1","severity":"met"}]""")]
    [TestCase("""[{"file":"ac-1","severity":"met","comment":"passes"}]""")]
    public void ReadVerification_RequiresOneResultWithTheExactIdAndEvidence(string comments)
        => FinalAcceptance.ReadVerification(Criteria, comments)[0].Status.Should().Be(FinalAcceptance.Untested);

    [Test]
    public void ReadVerification_CaseDistinctCriteriaRequireSeparateResults()
    {
        var criteria = new[] { ("AC-1", "Export"), ("ac-1", "Import") };
        var results = FinalAcceptance.ReadVerification(criteria, """[{"File":"AC-1","Severity":"met","Comment":"Covered"}]""");
        results.Select(r => r.Status).Should().Equal(FinalAcceptance.Met, FinalAcceptance.Untested);
    }

    [Test]
    public void ReadCriteria_RejectsAPartialDocument()
        => FinalAcceptance.ReadCriteria("""{"criteria":[{"id":"AC-1","statement":"a"},{"id":"AC-2"}]}""").Should().BeEmpty();

    [Test]
    public void ReadVerification_UnknownStatus_IsUntested()
    {
        var results = FinalAcceptance.ReadVerification(Criteria,
            "[{\"file\":\"AC-1\",\"comment\":\"x\",\"severity\":\"major\"}]");
        results[0].Status.Should().Be(FinalAcceptance.Untested);
    }

    [Test]
    public void ReadDecision_ReadsTheLastJsonObject()
    {
        var po = FinalAcceptance.ReadDecision(
            "Thinking {not json}\n{\"decision\":\"Gaps\",\"gaps\":[{\"criterionId\":\"AC-2\",\"missing\":\"a test\"}],\"summary\":\"s\"}");
        po.Should().NotBeNull();
        po!.Decision.Should().Be(FinalAcceptance.Gaps);
        po.Gaps.Should().ContainSingle().Which.Should().Be(new AcceptanceGap("AC-2", "a test"));
    }

    // Port check of tamma-desktop #505: a reply wrapped in a ```json fence must be read.
    [TestCase("```json\n{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"ok\"}\n```")]
    [TestCase("All criteria hold.\n\n```json\n{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"ok\"}\n```\n")]
    [TestCase("```json\n{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"ok\"}\n```\nThat is my decision.")]
    [TestCase("```\n{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"ok\"}\n```")]
    [TestCase("```json\n{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"ok\"}\n```\nSee {criteria} above.")]
    [TestCase("```json\n{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"a ``` and a } in text\"}\n```\nDone.")]
    public void ReadDecision_ReadsAFencedReply(string text)
        => FinalAcceptance.ReadDecision(text)!.Decision.Should().Be(FinalAcceptance.Accept);

    [Test]
    public void ReadDecision_ReadsAFencedGapsReply_FollowedByASentence()
    {
        var po = FinalAcceptance.ReadDecision(
            "```json\n{\"decision\":\"gaps\",\"gaps\":[{\"criterionId\":\"AC-2\",\"missing\":\"a test\"}],\"summary\":\"s\"}\n```\nPlease add the test.");
        po!.Decision.Should().Be(FinalAcceptance.Gaps);
        po.Gaps.Should().ContainSingle().Which.Should().Be(new AcceptanceGap("AC-2", "a test"));
    }

    // Text after a stray closing fence (one that opens no block) is never skipped: the reply
    // does not end with the answer, so it is unreadable and a person decides.
    [TestCase("{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"ok\"}\n```\nOn reflection AC-2 is not done, so the decision is gaps.")]
    [TestCase("{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"ok\"}\n```text\nIgnore this\n")]
    [TestCase("{\"decision\":\"accept\",\"gaps\":[],\"summary\":\"ok\"}\nThat is my decision.")]
    public void ReadDecision_TextAfterTheAnswerOutsideAFence_IsUnreadable(string text)
        => FinalAcceptance.ReadDecision(text).Should().BeNull();

    [TestCase(null)]
    [TestCase("no json here")]
    [TestCase("{\"decision\":\"maybe\"}")]
    [TestCase("""{"decision":"maybe","example":{"decision":"accept"}}""")]
    public void ReadDecision_Unreadable_IsNull(string? text)
        => FinalAcceptance.ReadDecision(text).Should().BeNull();

    [Test]
    public void Decide_Accepts_OnlyWhenAllMet_AndPoAccepts()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Accept, Array.Empty<AcceptanceGap>(), "");
        FinalAcceptance.Decide(Results("met", "met"), po, canRevise: true).Decision.Should().Be(FinalAcceptance.Accept);
    }

    [TestCase("unmet")]
    [TestCase("untested")]
    public void Decide_PoAccept_WithAnyUnmetOrUntested_IsGaps(string status)
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Accept, Array.Empty<AcceptanceGap>(), "");
        var outcome = FinalAcceptance.Decide(Results("met", status), po, canRevise: true);
        outcome.Decision.Should().Be(FinalAcceptance.Gaps);
        outcome.Gaps.Should().ContainSingle().Which.CriterionId.Should().Be("AC-2");
    }

    [Test]
    public void Decide_Gaps_WithoutBudget_IsNeedsHuman_AndKeepsTheGaps()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, new[] { new AcceptanceGap("AC-2", "a UTF-8 test") }, "");
        var outcome = FinalAcceptance.Decide(Results("met", "untested"), po, canRevise: false);
        outcome.Decision.Should().Be(FinalAcceptance.NeedsHuman);
        outcome.Gaps.Should().ContainSingle().Which.Missing.Should().Be("a UTF-8 test");
    }

    [Test]
    public void Decide_GapsForCriteriaTriageNeverWrote_AreDropped()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps,
            new[] { new AcceptanceGap("AC-9", "an invented criterion") }, "");
        var outcome = FinalAcceptance.Decide(Results("met", "met"), po, canRevise: true);
        outcome.Decision.Should().Be(FinalAcceptance.NeedsHuman);
        outcome.Gaps.Should().BeEmpty();
    }

    [Test]
    public void Decide_PoGapOnAMetCriterion_IsAGap()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, new[] { new AcceptanceGap("AC-1", "wrong label") }, "");
        var outcome = FinalAcceptance.Decide(Results("met", "met"), po, canRevise: true);
        outcome.Decision.Should().Be(FinalAcceptance.Gaps);
        outcome.Gaps.Should().ContainSingle().Which.CriterionId.Should().Be("AC-1");
    }

    [Test]
    public void Decide_Unsure_OrUnreadable_IsNeedsHuman()
    {
        var unsure = new ProductOwnerDecision(FinalAcceptance.Unsure, Array.Empty<AcceptanceGap>(), "");
        FinalAcceptance.Decide(Results("met", "met"), unsure, canRevise: true).Decision.Should().Be(FinalAcceptance.NeedsHuman);
        FinalAcceptance.Decide(Results("met", "met"), null, canRevise: true).Decision.Should().Be(FinalAcceptance.NeedsHuman);
    }

    [TestCase("/tamma accept", true)]
    [TestCase("  /Tamma Accept\r\n", true)]
    [TestCase("Please do not use /tamma accept", false)]
    [TestCase("> /tamma accept", false)]
    [TestCase("accept", false)]
    [TestCase("please don't /tamma acept", false)]
    [TestCase(null, false)]
    public void IsAuthorAccept(string? reply, bool expected)
        => FinalAcceptance.IsAuthorAccept(reply).Should().Be(expected);

    [Test]
    public void Labels_OneAddedAndTheOthersRemoved()
    {
        FinalAcceptance.LabelFor(FinalAcceptance.Accept).Should().Be("tamma:accepted");
        FinalAcceptance.LabelFor(FinalAcceptance.Gaps).Should().Be("tamma:acceptance-gaps");
        FinalAcceptance.LabelFor(FinalAcceptance.NeedsHuman).Should().Be("tamma:needs-human");
        FinalAcceptance.LabelsToRemove(FinalAcceptance.Accept).Should().BeEquivalentTo("tamma:acceptance-gaps", "tamma:needs-human");
    }

    [Test]
    public void Comment_HasTheTable_AndTheReplyHint_OnlyWhenUnsure()
    {
        var outcome = new AcceptanceOutcome(FinalAcceptance.NeedsHuman, Array.Empty<AcceptanceGap>(), "unsure");
        var withHint = FinalAcceptance.BuildComment(outcome, Results("met", "untested"), unsure: true);
        withHint.Should().Contain("| AC-2 | untested | e2 |").And.Contain("/tamma accept");
        FinalAcceptance.BuildComment(outcome, Results("met", "untested"), unsure: false).Should().NotContain("/tamma accept");
    }

    // ── port of Desktop #505: a repair round that leaves the same work open is held ──

    [Test]
    public void TheSameGapsAfterARepairRound_GoToAPerson_NotAnotherRound()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), "");
        var previous = FinalAcceptance.SerializeGaps(new[] { new AcceptanceGap("AC-2", "earlier wording") });

        var outcome = FinalAcceptance.Decide(Results("met", "unmet"), po, canRevise: true, Criteria,
            FinalAcceptance.ReadGapIds(previous));

        outcome.Decision.Should().Be(FinalAcceptance.NeedsHuman);
        outcome.Detail.Should().Contain("AC-2").And.Contain(FinalAcceptance.SameWorkStillOpen);
        outcome.Gaps.Should().ContainSingle().Which.CriterionId.Should().Be("AC-2", "the gaps still name the open work");
    }

    [TestCase("[]")]
    [TestCase("")]
    [TestCase("not json")]
    public void TheFirstRound_SendsGapsBackAsBefore(string previous)
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), "");
        FinalAcceptance.Decide(Results("met", "unmet"), po, canRevise: true, Criteria, FinalAcceptance.ReadGapIds(previous))
            .Decision.Should().Be(FinalAcceptance.Gaps);
    }

    [Test]
    public void ARoundThatChangedWhatIsOpen_GetsAnotherRound()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), "");
        // AC-1 fixed, AC-2 broken: different work is open.
        var previous = FinalAcceptance.SerializeGaps(new[] { new AcceptanceGap("AC-1", "x") });
        FinalAcceptance.Decide(Results("met", "unmet"), po, canRevise: true, Criteria, FinalAcceptance.ReadGapIds(previous))
            .Decision.Should().Be(FinalAcceptance.Gaps);

        // AC-1 still open and AC-2 newly open: not the same work either.
        FinalAcceptance.Decide(Results("unmet", "unmet"), po, canRevise: true, Criteria, FinalAcceptance.ReadGapIds(previous))
            .Decision.Should().Be(FinalAcceptance.Gaps);
    }

    [Test]
    public void ARoundThatClosedSomeOfTheWork_GetsAnotherRound()
    {
        // Review of #676: progress (a strict subset still open) is not the same work.
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), "");
        var previous = FinalAcceptance.ReadGapIds(FinalAcceptance.SerializeGaps(
            new[] { new AcceptanceGap("AC-1", "x"), new AcceptanceGap("AC-2", "y") }));
        FinalAcceptance.Decide(Results("met", "unmet"), po, canRevise: true, Criteria, previous)
            .Decision.Should().Be(FinalAcceptance.Gaps);
    }

    [Test]
    public void TheSameSetInAnotherOrder_IsTheSameWork()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), "");
        var previous = FinalAcceptance.ReadGapIds(FinalAcceptance.SerializeGaps(
            new[] { new AcceptanceGap("AC-2", "y"), new AcceptanceGap("AC-1", "x") }));
        FinalAcceptance.Decide(Results("unmet", "untested"), po, canRevise: true, Criteria, previous)
            .Decision.Should().Be(FinalAcceptance.NeedsHuman);
    }

    [Test]
    public void AnAskedItemStillOpen_IsTheSameWork()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), "");
        var results = new[] { new CriterionResult("AC-1", "met", "e1"), new CriterionResult("ASK-1", "unmet", "e") };
        var checkList = new List<(string Id, string Text)> { ("AC-1", "Export button exists"), ("ASK-1", "PATCH is in scope") };
        var previous = FinalAcceptance.ReadGapIds(FinalAcceptance.SerializeGaps(new[] { new AcceptanceGap("ASK-1", "x") }));

        var outcome = FinalAcceptance.Decide(results, po, canRevise: true, checkList, previous);

        outcome.Decision.Should().Be(FinalAcceptance.NeedsHuman);
        outcome.Gaps.Single().Missing.Should().Contain("PATCH is in scope", "the person's words stay on the gap");
    }

    [Test]
    public void AnAcceptWhileTheVerifierStillSeesTheSameGap_IsHeld()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Accept, Array.Empty<AcceptanceGap>(), "");
        var previous = FinalAcceptance.ReadGapIds(FinalAcceptance.SerializeGaps(new[] { new AcceptanceGap("AC-2", "x") }));
        var outcome = FinalAcceptance.Decide(Results("met", "untested"), po, canRevise: true, Criteria, previous);
        outcome.Decision.Should().Be(FinalAcceptance.NeedsHuman);
        outcome.Detail.Should().Contain(FinalAcceptance.SameWorkStillOpen);
    }

    [Test]
    public void AnUnsureAfterARepairRound_KeepsTheUnsureReason()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Unsure, Array.Empty<AcceptanceGap>(), "");
        var previous = FinalAcceptance.ReadGapIds(FinalAcceptance.SerializeGaps(new[] { new AcceptanceGap("AC-2", "x") }));
        FinalAcceptance.Decide(Results("met", "unmet"), po, canRevise: true, Criteria, previous)
            .Detail.Should().Contain("unsure").And.NotContain(FinalAcceptance.SameWorkStillOpen);
    }

    [Test]
    public void AHeldOutcome_CommentsTheGaps_WithoutTheAcceptHint()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), "");
        var previous = FinalAcceptance.ReadGapIds(FinalAcceptance.SerializeGaps(new[] { new AcceptanceGap("AC-2", "x") }));
        var outcome = FinalAcceptance.Decide(Results("met", "unmet"), po, canRevise: true, Criteria, previous);
        FinalAcceptance.BuildComment(outcome, Results("met", "unmet"), unsure: false)
            .Should().Contain("### Gaps").And.Contain(FinalAcceptance.SameWorkStillOpen).And.NotContain("/tamma accept");
    }

    [TestCase(null)]
    [TestCase("{}")]
    [TestCase("[1, \"AC-1\", {\"missing\":\"x\"}, {\"criterionId\":\"  \"}]")]
    public void ReadGapIds_SkipsWhatIsNotAGap(string? json)
        => FinalAcceptance.ReadGapIds(json).Should().BeEmpty();

    [Test]
    public void WithNoBudgetLeft_TheSpentBudgetIsTheReason()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Gaps, Array.Empty<AcceptanceGap>(), "");
        var previous = FinalAcceptance.ReadGapIds(FinalAcceptance.SerializeGaps(new[] { new AcceptanceGap("AC-2", "x") }));
        FinalAcceptance.Decide(Results("met", "unmet"), po, canRevise: false, Criteria, previous)
            .Detail.Should().Contain("revision budget is spent");
    }

    [Test]
    public void AnAcceptAfterARepairRound_IsAnAccept()
    {
        var po = new ProductOwnerDecision(FinalAcceptance.Accept, Array.Empty<AcceptanceGap>(), "");
        var previous = FinalAcceptance.ReadGapIds(FinalAcceptance.SerializeGaps(new[] { new AcceptanceGap("AC-2", "x") }));
        FinalAcceptance.Decide(Results("met", "met"), po, canRevise: true, Criteria, previous)
            .Decision.Should().Be(FinalAcceptance.Accept);
    }
}
