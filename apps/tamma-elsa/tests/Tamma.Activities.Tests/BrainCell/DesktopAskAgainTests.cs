using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using F = Tamma.ElsaServer.BrainCell.DesktopFileIssue;
using O = Tamma.Activities.Tests.BrainCell.DesktopReviewProgressOtherFlowsTests;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using S = Tamma.ElsaServer.BrainCell.DesktopReviewSettle;
using T = Tamma.Activities.Tests.BrainCell.DesktopReviewProgressTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A question that comes again, because an answer could not be used, stays with the one it belonged to.</summary>
[TestFixture]
public class DesktopAskAgainTests
{
    private const string Direction = "Sort them before the export.", Fix = "Pool the handles first.";
    private static readonly string TooLong = string.Concat(Enumerable.Repeat("fix ", 250)) + "x";
    private static readonly string[] Authors = { DesktopLoopSettle.ByPerson, DesktopLoopSettle.ByOrchestrator, DesktopLoopSettle.ByUnknown };

    /// <summary>
    /// Every flow, every kind of question that can come again, every option and one that is not there, with and without words, and
    /// each one who can answer, also after the question was handed over.
    /// </summary>
    [Test]
    public void A_question_that_comes_again_stays_the_persons_whoever_answers_next()
    {
        var paths = new List<string>();

        void Walk<TState>(string flow, TState start, Func<TState, PendingHumanWait?> waitOf, Func<TState, string> stageOf, Func<TState, string, string?, string, TState> answer)
        {
            waitOf(start).Should().NotBeNull(flow);
            foreach (var option in waitOf(start)!.Options.Select(o => o.Id).Append("nonsense"))
            foreach (var words in new[] { null, TooLong })
            foreach (var first in Authors)
            {
                var asked = start;
                if (waitOf(answer(asked, option, words, first)) is { HandedOver: true } && first != DesktopLoopSettle.ByPerson)
                    asked = answer(asked, option, words, first);
                foreach (var by in Authors)
                {
                    var before = waitOf(asked)!;
                    var after = answer(asked, option, words, by);
                    if (waitOf(after) is not { } again || stageOf(after) != stageOf(asked) || again.WaitId == before.WaitId) continue;
                    var path = $"{flow}/{option}/{(words is null ? "no words" : "words")}/{(before.HandedOver ? "handed over" : "open")}/{by}";
                    paths.Add(path);
                    var persons = by != DesktopLoopSettle.ByOrchestrator || before.PersonOnly || before.HandedOver;
                    again.PersonOnly.Should().Be(persons || again.PersonOnly, path);
                    if (by != DesktopLoopSettle.ByOrchestrator || before.HandedOver) again.HandedOver.Should().BeTrue(path);
                    if (!persons) continue;
                    again.AutomaticRound.Should().NotBe(true, path);
                    again.Options.Should().NotContain(o => o.Orchestrator || o.ActionKey != null, path);
                }
            }
        }

        FindingAssessmentReceipt Of(string id) => T.Assess(id, "degraded", "rare", "minor");
        PendingHumanWait Weaker(ReviewSettle settle, string stage) => S.WaitFor(settle, stage, 99, 60, "fix review") with { ActionKey = S.ActionAcceptMinor };
        var settled = S.Begin(2, "review", S.Team, new[] { new SettleIssue("i1", "major", "style") }, 1, extraRoundsUsed: 0, null) with { Decision = S.Accept, ActionKey = S.ActionAcceptMajor };

        foreach (var decision in new[] { "revise", "replan", "tech_debt", "known_issue", "person" })
        {
            Walk($"coding/{decision}", T.Decide(T.Stuck(category: "plan", severity: "medium") with { FileIssueSupported = true }, decision, Of("sum_order"), Direction, "backlog", Fix),
                s => s.PendingWait, s => s.Stage, (s, c, a, by) => P.ApplyHumanResponse(s, false, c, a, by));
            Walk($"debug/{decision}", O.DebugDecide(O.StuckDebug() with { FileIssueSupported = true }, decision, Of("leak"), Direction, "backlog", Fix),
                s => s.PendingWait, s => s.Stage, (s, c, a, by) => D.ApplyHumanResponse(s, false, c, a, by));
            Walk($"cycle/{decision}", O.CycleDecide(O.StuckCycle() with { FileIssueSupported = true }, decision, Of("ac1"), Direction, "backlog", Fix),
                s => s.PendingWait, s => s.Stage, (s, c, a, by) => C.ApplyHumanResponse(s, false, c, a, by));
        }
        // An approval of a weaker action than the findings need.
        Walk("coding/stricter", T.Stuck() with { Stage = S.TeamStage, Settle = settled, PendingWait = Weaker(settled, S.TeamStage) },
            s => s.PendingWait, s => s.Stage, (s, c, a, by) => P.ApplyHumanResponse(s, false, c, a, by));
        Walk("debug/stricter", O.StuckDebug() with { Stage = S.TeamStage, Settle = settled, PendingWait = Weaker(settled, S.TeamStage) },
            s => s.PendingWait, s => s.Stage, (s, c, a, by) => D.ApplyHumanResponse(s, false, c, a, by));
        // The question whether the issue is filed.
        var coding = P.ApplyHumanResponse(T.Decide(T.Stuck(category: "plan", severity: "medium") with { FileIssueSupported = true }, "tech_debt", Of("sum_order"), when: "backlog", fix: Fix), false, "approve", null);
        Walk("coding/filing", coding with { PendingWait = F.ApprovalWait(coding.Filing!, F.Stage, 9, 60) },
            s => s.PendingWait, s => s.Stage, (s, c, a, by) => P.ApplyHumanResponse(s, false, c, a, by));
        var debug = D.ApplyHumanResponse(O.DebugDecide(O.StuckDebug() with { FileIssueSupported = true }, "tech_debt", Of("leak"), when: "backlog", fix: Fix), false, "approve", null);
        Walk("debug/filing", debug with { PendingWait = F.ApprovalWait(debug.Filing!, F.Stage, 9, 60) },
            s => s.PendingWait, s => s.Stage, (s, c, a, by) => D.ApplyHumanResponse(s, false, c, a, by));
        var cycle = C.ApplyHumanResponse(O.CycleDecide(O.StuckCycle() with { FileIssueSupported = true }, "tech_debt", Of("ac1"), when: "backlog", fix: Fix), false, "approve", null);
        Walk("cycle/filing", cycle with { PendingWait = F.ApprovalWait(cycle.Filing!, F.Stage, 9, 60) },
            s => s.PendingWait, s => s.Stage, (s, c, a, by) => C.ApplyHumanResponse(s, false, c, a, by));

        // The walk took the ways it is for.
        foreach (var flow in new[] { "coding", "debug", "cycle" })
        {
            paths.Should().Contain($"{flow}/revise/tech_debt/words/open/person").And.Contain($"{flow}/revise/tech_debt/words/handed over/person");
            paths.Should().Contain($"{flow}/filing/nonsense/no words/open/person").And.Contain($"{flow}/filing/nonsense/no words/open/unknown");
        }
        paths.Should().Contain("coding/stricter/approve/no words/open/person").And.Contain("debug/stricter/approve/no words/open/person");
    }

    /// <summary>The walk above looks at questions with a new id. These keep theirs.</summary>
    [Test]
    public void A_question_that_is_handed_over_as_it_is_becomes_the_persons_in_requirements_and_triage()
    {
        void IsThePersons(PendingHumanWait before, PendingHumanWait? after, string path)
        {
            after.Should().NotBeNull(path);
            (after!.WaitId, after.ReasonCode, after.PersonOnly, after.HandedOver, after.AutomaticRound).Should().Be((before.WaitId, before.ReasonCode, true, true, false), path);
            after.Options.Should().OnlyContain(o => o.ActionKey == null && !o.Orchestrator, path);
        }
        PendingHumanWait Persons(string stage) => new PendingHumanWait
        {
            WaitId = $"wait-{stage}-1", Kind = "escalation", Purpose = WaitPurposes.TechnicalStop, ReasonCode = "blocked", OriginalReasonCode = "blocked", Question = "The step is blocked. Continue, or stop?",
            Options = new[] { new DesktopWaitOption("retry", "Continue"), new DesktopWaitOption("abort", "Stop") },
        }.ForThePerson();

        var requirements = DesktopRequirementsPolicy.Initial();
        requirements = requirements with { PendingWait = Persons(requirements.Stage) };
        var triage = DesktopTriagePolicy.Initial("""{"title":"t"}""", protocolVersion: "v2");
        triage = triage with { PendingWait = Persons(triage.Stage) };
        foreach (var (choice, by) in new[] { ("retry", DesktopLoopSettle.ByOrchestrator), ("abort", DesktopLoopSettle.ByOrchestrator), ("retry", DesktopLoopSettle.ByUnknown) })
        {
            var askedRequirements = DesktopRequirementsPolicy.ApplyHumanResponse(requirements, false, choice, by);
            IsThePersons(requirements.PendingWait!, askedRequirements.PendingWait, $"requirements/{choice}/{by}");
            DesktopRequirementsPolicy.ApplyHumanResponse(askedRequirements, false, "retry").PendingWait.Should().BeNull();
            var askedTriage = DesktopTriagePolicy.ApplyHumanResponse(triage, false, choice, by);
            IsThePersons(triage.PendingWait!, askedTriage.PendingWait, $"triage/{choice}/{by}");
            DesktopTriagePolicy.ApplyHumanResponse(askedTriage, false, "retry").PendingWait.Should().BeNull();
        }
    }

    [Test]
    public void An_empty_retry_without_a_name_leaves_the_debugging_question_with_the_person()
    {
        var s = P.Initial("""{"title":"t","labels":["tamma:feature"]}""", false, "v2") with { Stage = P.Green, RedTestsSha256 = new string('a', 64) };
        for (var i = 0; i < 20 && s.PendingWait is null; i++)
            s = P.Advance(s with { Stage = P.Green }, Tamma.Activities.BrainCell.WaitForDesktopStepActivity.OutcomeFailed, """{"status":"failed","tests_passed":false,"notes":"2 tests fail"}""");
        s.PendingWait!.ReasonCode.Should().Be("needs_debug");
        var again = P.ApplyHumanResponse(s, false, "retry", null, DesktopLoopSettle.ByUnknown);
        (again.Stage, again.DebugRounds).Should().Be((P.Green, 0));
        (again.PendingWait!.PersonOnly, again.PendingWait.HandedOver).Should().Be((true, true));
        P.ApplyHumanResponse(again, false, "retry", null, DesktopLoopSettle.ByUnknown).PendingWait!.PersonOnly.Should().BeTrue();
        P.ApplyHumanResponse(again, false, "retry", "The cache key is wrong.").PendingWait.Should().BeNull();
    }

    /// <summary>One door for every answer in each flow: a new flow, or a new place that asks again, can't forget the rule.</summary>
    [Test]
    public void Every_flow_takes_its_answers_through_the_one_rule()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "BrainCell"))) dir = dir.Parent;
        foreach (var file in Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "Tamma.ElsaServer", "BrainCell"), "Desktop*Policy*.cs"))
        {
            var code = File.ReadAllText(file);
            Regex.Matches(code, @"public static Desktop\w+State ApplyHumanResponse\(").Count.Should().Be(Regex.Matches(code, @"AutomaticAnswers\.StaysWith\(").Count, Path.GetFileName(file));
        }
    }
}
