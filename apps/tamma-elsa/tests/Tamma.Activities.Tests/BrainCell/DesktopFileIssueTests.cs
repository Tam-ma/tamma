using System.Text.Json;
using System.Text.RegularExpressions;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using F = Tamma.ElsaServer.BrainCell.DesktopFileIssue;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using T = Tamma.Activities.Tests.BrainCell.DesktopReviewProgressTests;
using O = Tamma.Activities.Tests.BrainCell.DesktopReviewProgressOtherFlowsTests;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The <c>file_issue</c> directive: a deferral (known issue or tech debt) is filed as a tracker
/// issue by a v2 client that declared the capability; otherwise, or when denied, it stands as
/// "deferred, not filed", loudly. Fix next, filed, and done: a linked follow-up run.
/// </summary>
[TestFixture]
public class DesktopFileIssueTests
{
    private const string IssueUrl = "https://github.com/acme/app/issues/42";

    // ── desktop-coding ──────────────────────────────────────────────────

    [Test]
    public void A_known_issue_is_filed_by_a_client_with_the_capability_and_the_run_completes_with_its_number()
    {
        var s = CodingDeferred("known_issue", "backlog");
        s.Stage.Should().Be(P.FileIssue);
        s.Filing!.Status.Should().Be(F.Pending);

        var step = P.StepFor(s);
        step.StageId.Should().Be(F.Stage);
        var call = step.ExactCalls.Should().ContainSingle().Which.Should().BeOfType<ExactCall.FileIssue>().Subject;
        call.Kind.Should().Be(F.KnownIssueLabel);
        call.Labels.Should().Equal(F.KnownIssueLabel, "tamma:p3");
        call.When.Should().Be("backlog");
        call.FindingIds.Should().Equal("sum_order");
        call.DocLocationHint.Should().Be(F.DocLocationHint);
        call.Title.Should().StartWith("Known issue: self-review findings sum_order");
        call.Body.Should().Contain("## Findings").And.Contain("## Risk").And.Contain("## Decision");

        s = P.Advance(s, W.OutcomeSucceeded, FiledReceipt(P.ReceiptJsonFor, P.FileIssue));
        s.Stage.Should().Be(P.Complete);
        s.Filing!.Status.Should().Be(F.Filed);
        s.Filing.IssueNumber.Should().Be(42);
        s.Filing.DocLocation.Should().Be("dev_bugs");
        s.Message.Should().Contain("Deferred as a known issue #42 (backlog).");
        P.ResultOf(s).DeferredAs.Should().Be("known_issue");
    }

    [Test]
    public void Tech_debt_uses_the_tech_debt_label_and_its_priority()
    {
        var s = CodingDeferred("tech_debt", "fix_next");
        var call = (ExactCall.FileIssue)P.StepFor(s).ExactCalls.Single();
        call.Kind.Should().Be(F.TechDebtLabel);
        call.Labels.Should().Equal(F.TechDebtLabel, "tamma:p2");
        call.CodeComment.Prefix.Should().Be("TECH-DEBT");
        call.Body.Should().Contain("## Suggested fix").And.Contain("Share one accumulator");
        call.Title.Should().StartWith("Tech debt: ");
    }

    /// <summary>The question for the person does not name the Orchestrator's fix, whether it handed the choice over or a rule did.</summary>
    [TestCase("person")]
    [TestCase("tech_debt")]
    public void A_fix_nobody_was_shown_does_not_go_into_the_issue(string decision)
    {
        var s = O.DebugDecide(O.StuckDebug() with { FileIssueSupported = true }, decision, Assess("leak", "degraded", "rare", "minor"), when: null, fix: "Pool the handles.");
        s.PendingWait!.Kind.Should().Be("escalation");
        s.Settle!.DecidedBy.Should().Be(decision == "person" ? DesktopReviewSettle.ByOrchestrator : DesktopReviewSettle.ByRule);
        s.PendingWait.Question.Should().NotContain("Pool the handles");

        string BodyAfter(string? answer) => ((ExactCall.FileIssue)D.StepFor(D.ApplyHumanResponse(s, false, "tech_debt", answer)).ExactCalls.Single()).Body;
        BodyAfter(null).Should().NotContain("Pool the handles").And.NotContain("## Suggested fix");
        BodyAfter("Close them in finally.").Should().Contain("## Suggested fix").And.Contain("Close them in finally.");
    }

    /// <summary>
    /// Every way a finding can be put off: each flow, each choice the Orchestrator can make, each option of the question, each one
    /// who can answer. A proposed text is in the issue only when the question showed it or the person wrote it.
    /// </summary>
    [Test]
    public void A_proposed_text_is_in_the_issue_only_when_it_was_shown_or_the_person_wrote_it()
    {
        const string fix = "Pool the handles first.", direction = "Sort them before the export.", written = "Close them in the finally block.";
        FindingAssessmentReceipt Of(string id, string kind) => kind == "tech_debt" ? Assess(id, "degraded", "rare", "minor") : Assess(id, "cosmetic", "rare", "minor");
        var paths = new List<string>();

        void Walk<TState>(string flow, Func<string, string?, TState> decided, Func<TState, PendingHumanWait?> waitOf,
            Func<TState, string, string?, string, TState> answer, Func<TState, DesktopFiling?> filingOf)
        {
            foreach (var (decision, when) in new (string, string?)[]
                     { ("known_issue", "backlog"), ("known_issue", "fix_next"), ("tech_debt", "backlog"), ("tech_debt", "fix_next"), ("tech_debt", null), ("revise", null), ("replan", null), ("person", null) })
            {
                var s = decided(decision, when);
                var wait = waitOf(s);
                wait.Should().NotBeNull($"{flow} asks before {decision}");
                foreach (var option in wait!.Options!)
                foreach (var by in new[] { DesktopLoopSettle.ByPerson, DesktopLoopSettle.ByOrchestrator, DesktopLoopSettle.ByUnknown })
                foreach (var words in new[] { null, written })
                {
                    var path = $"{flow}/{decision}/{when}/{option.Id}/{by}/{(words is null ? "no words" : "words")}";
                    var after = answer(s, option.Id, words, by);
                    if (waitOf(after) is { HandedOver: true })
                    {
                        after = answer(after, option.Id, words, by);
                        path += "/after it was handed over";
                    }
                    if (filingOf(after) is not { } filing) continue;
                    paths.Add(path);
                    var ownWords = words is not null && option.Id != "approve" && by == DesktopLoopSettle.ByPerson;
                    filing.Body.Contains(fix, StringComparison.Ordinal).Should().Be(!ownWords && wait.Question.Contains(fix, StringComparison.Ordinal), path);
                    filing.Body.Contains(written, StringComparison.Ordinal).Should().Be(ownWords, path);
                    filing.Body.Should().NotContain(direction, path);
                    filing.Title.Should().NotContain(fix, path).And.NotContain(written, path).And.NotContain(direction, path);
                }
            }
        }

        Walk("coding", (d, w) => T.Decide(T.Stuck(category: "plan", severity: "medium") with { FileIssueSupported = true }, d, Of("sum_order", d), direction, w, fix),
            s => s.PendingWait, (s, c, a, by) => P.ApplyHumanResponse(s, false, c, a, by), s => s.Filing);
        Walk("debug", (d, w) => O.DebugDecide(O.StuckDebug() with { FileIssueSupported = true }, d, Of("leak", d), direction, w, fix),
            s => s.PendingWait, (s, c, a, by) => D.ApplyHumanResponse(s, false, c, a, by), s => s.Filing);
        Walk("cycle", (d, w) => O.CycleDecide(O.StuckCycle() with { FileIssueSupported = true }, d, Of("ac1", d), direction, w, fix),
            s => s.PendingWait, (s, c, a, by) => C.ApplyHumanResponse(s, false, c, a, by), s => s.Filing);

        foreach (var flow in new[] { "coding", "debug", "cycle" })
        foreach (var choice in new[] { "/known_issue/backlog/approve/person", "/tech_debt/backlog/approve/person", "/person//known_issue/person", "/person//tech_debt_fix_next/person" })
            paths.Should().Contain(p => p.StartsWith(flow + choice, StringComparison.Ordinal));
        paths.Should().Contain(p => p.EndsWith("/unknown/words/after it was handed over", StringComparison.Ordinal));
    }

    /// <summary>The Orchestrator's reason and its risk notes follow the same rule: in the issue is what the question showed whole.</summary>
    [TestCase(1, 40)]
    [TestCase(2, 200)]
    [TestCase(12, 200)]
    public void Reasons_are_in_the_issue_only_when_the_question_showed_them_whole(int findings, int length)
    {
        string Text(string name) => name + " " + string.Concat(Enumerable.Repeat("word ", length / 5)) + name + "-end";
        var ids = Enumerable.Range(0, findings).Select(i => $"finding-{i:00}").ToList();
        var settle = new ReviewSettle
        {
            Seq = 1, ReviewStage = P.SelfReview, Mode = "orchestrator", ReviseAllowed = true, Trigger = DesktopReviewProgress.StuckReason, Level = 60,
            Issues = ids.Select(i => new SettleIssue(i, "major", "acceptance")).ToList(),
            Loop = new LoopDecision
            {
                DoneKind = "tech_debt", When = "backlog", SuggestedFix = "Pool the handles.", Rationale = Text("rationale"),
                Assessment = ids.Select(i => new FindingAssessment(i, "degraded", "rare", "minor", null, null, null, false, Text(i + "-impact"), Text(i + "-probability"), Text(i + "-severity"))).ToList(),
            },
        };
        var cut = 0;
        foreach (var decision in new[] { DesktopReviewSettle.Accept, DesktopReviewSettle.Person })
        foreach (var choice in new[] { "approve", "tech_debt", "known_issue" })
        foreach (var by in new[] { DesktopLoopSettle.ByPerson, DesktopLoopSettle.ByOrchestrator })
        {
            var asks = settle with { Decision = decision, ActionKey = decision == DesktopReviewSettle.Accept ? DesktopReviewSettle.ActionAcceptProtected : null };
            var wait = DesktopLoopSettle.WaitFor(asks, P.SettleOrchestrator, 1, 60, "The self-review loop is stuck.", null, string.Empty);
            if (wait.Options.All(o => o.Id != choice) || DesktopLoopSettle.Answer(asks, wait, choice, null, by) is not LoopAnswer.Defer d) continue;
            var body = F.Plan(P.WorkflowId, "self-review", d.Settle, d.Shown, d.Kind, d.When, d.By, d.SuggestedFix, null, null, null).Body;
            foreach (var text in ids.SelectMany(i => new[] { Text(i + "-impact"), Text(i + "-probability"), Text(i + "-severity") }).Append(Text("rationale")))
            {
                var shown = wait.Question.Contains(text, StringComparison.Ordinal);
                if (!shown) cut++;
                var name = text[..text.IndexOf(' ')];
                if (!shown) body.Should().NotContain(name + " word", $"{decision}/{choice}/{by}");
            }
            foreach (var id in ids.Take(F.MaxRiskEntries)) body.Should().Contain($"{id}: impact degraded").And.Contain("severity minor");
            if (findings == 1) body.Should().Contain("rationale word").And.Contain("finding-00-impact word");
        }
        (cut > 0).Should().Be(findings > 1);
    }

    [TestCase("  Add CSV export  ", "in \"Add CSV export\"")]
    [TestCase("Add a CSV export of every order of the year", "in \"Add a CSV export of every order of the year\"")]
    [TestCase("<b></b>", null)]
    public void The_title_of_the_issue_names_the_work_whole_or_not_at_all(string subject, string? expected)
    {
        ReviewSettle Of(int findings) => new() { Seq = 1, ReviewStage = "review", Mode = "orchestrator", Issues = Enumerable.Range(0, findings).Select(i => new SettleIssue($"finding-{i:00}-long-name", "major", "acceptance")).ToList() };
        string TitleOf(int findings) => F.Plan(C.RootWorkflowId, "review", Of(findings), Of(findings).Issues!, "tech_debt", "backlog", "person", null, subject, null, "abcdefghij").Title;
        if (expected is null) TitleOf(1).Should().NotContain(" in ");
        else TitleOf(1).Should().EndWith(expected);
        TitleOf(1).Contains("(run abcdefghij)").Should().Be(expected is null, "the name of the work tells it apart already");
        TitleOf(8).Length.Should().BeLessThanOrEqualTo(F.MaxTitleChars);
        TitleOf(12).Should().StartWith("Tech debt: review findings finding-00-long-name, ").And.MatchRegex(@" and \d+ more \(run abcdefghij\)$").And.NotContain(" in ");
        TitleOf(8).Count(c => c == '"').Should().BeOneOf(0, 2);
        TitleOf(7).Count(c => c == '"').Should().BeOneOf(0, 2);
    }

    /// <summary>The title decides whether an issue is used again: different work must not share one, the same filing must.</summary>
    [Test]
    public void Two_runs_with_the_same_finding_file_two_issues_and_a_repeat_files_the_same()
    {
        string Title(string flow, string mark)
        {
            var step = flow switch
            {
                "coding" => P.StepFor(P.ApplyHumanResponse(Asked(T.Stuck(category: "plan", severity: "medium") with { FileIssueSupported = true, IssueJson = """{"labels":["tamma:feature"]}""" }) with { RunMark = mark }, false, "known_issue", null)),
                "debug" => D.StepFor(D.ApplyHumanResponse(O.DebugDecide(O.StuckDebug() with { FileIssueSupported = true }, "person", Assess("leak", "degraded", "rare", "minor")) with { RunMark = mark }, false, "known_issue")),
                _ => C.StepFor(C.ApplyHumanResponse(O.CycleDecide(O.StuckCycle() with { FileIssueSupported = true, IssueJson = """{"labels":["tamma:docs"]}""" }, "person", Assess("ac1", "degraded", "rare", "minor")) with { RunMark = mark }, false, "known_issue", null)),
            };
            return ((ExactCall.FileIssue)step.ExactCalls.Single()).Title;
        }
        static DesktopCodingState Asked(DesktopCodingState s) => T.Decide(s, "person", Assess("sum_order", "degraded", "rare", "minor"));

        var (one, two) = (F.RunMarkOf("instance-1"), F.RunMarkOf("instance-2"));
        one.Should().MatchRegex("^[a-p]{10}$").And.NotBe(two).And.Be(F.RunMarkOf("instance-1"));
        foreach (var flow in new[] { "coding", "debug", "cycle" })
        {
            Title(flow, one).Should().EndWith($" (run {one})").And.NotBe(Title(flow, two)).And.Be(Title(flow, one));
        }
    }

    [Test]
    public void Every_activity_that_moves_a_run_on_gives_it_its_mark()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "BrainCell"))) dir = dir.Parent;
        foreach (var flow in new[] { "Coding", "Debug", "Cycle" })
        {
            var code = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Tamma.ElsaServer", "BrainCell", $"Desktop{flow}Activities.cs"));
            var loads = Regex.Matches(code, @"var current = .*StateJson\.Get\(context\).*;");
            loads.Should().HaveCount(2, "a result and an answer").And.OnlyContain(m => m.Value.Contains("with { RunMark = DesktopFileIssue.RunMarkOf(context) }"));
        }
    }

    /// <summary>A long list of findings is cut in the question. The issue names the ones that were there and counts the others.</summary>
    [TestCase(3, 100, 3, 3)]
    [TestCase(40, 100, 1, 39)]
    [TestCase(40, 940, 0, 0)]
    public void Only_findings_the_question_named_are_filed(int findings, int fix, int least, int most)
    {
        var issues = Enumerable.Range(0, findings).Select(i => new SettleIssue($"finding-{i:00}", "major", "acceptance")).ToList();
        var settle = new ReviewSettle
        {
            Seq = 1, ReviewStage = P.SelfReview, Mode = "orchestrator", Trigger = DesktopReviewProgress.StuckReason, Level = 60, Issues = issues,
            Decision = DesktopReviewSettle.Accept, ActionKey = DesktopReviewSettle.ActionAcceptProtected,
            Loop = new LoopDecision
            {
                DoneKind = "tech_debt", When = "backlog", SuggestedFix = new string('f', fix),
                Assessment = issues.Select(i => new FindingAssessment(i.Id, "degraded", "rare", "minor", null, null, null, false, string.Empty, string.Empty, string.Empty)).ToList(),
            },
        };
        foreach (var by in new[] { DesktopLoopSettle.ByPerson, DesktopLoopSettle.ByOrchestrator })
        {
            var wait = DesktopLoopSettle.WaitFor(settle, P.SettleOrchestrator, 1, 60, "Stuck.", null, string.Empty);
            // The longest proposal that can still be approved leaves room for the number only.
            for (var length = fix; wait.Kind != "action_approval"; length--)
            {
                settle = settle with { Loop = settle.Loop! with { SuggestedFix = new string('f', length) } };
                wait = DesktopLoopSettle.WaitFor(settle, P.SettleOrchestrator, 1, 60, "Stuck.", null, string.Empty);
            }
            var d = DesktopLoopSettle.Answer(settle, wait, "approve", null, by).Should().BeOfType<LoopAnswer.Defer>().Subject;
            var named = issues.Where(i => Regex.IsMatch(wait.Question, $@"[ ]{i.Id} \(")).ToList();
            named.Count.Should().BeInRange(least, most);
            d.Shown.Should().Equal(named);
            d.Settle.Issues.Should().HaveCount(findings, "the run itself forgets none");

            var f = F.Plan(P.WorkflowId, "self-review", d.Settle, d.Shown, d.Kind, d.When, d.By, d.SuggestedFix, null, null, "abcdefghij");
            f.FindingIds.Should().Equal(named.Select(i => i.Id));
            foreach (var hidden in issues.Except(named)) (f.Title + f.Body).Should().NotContain(hidden.Id);
            f.Body.Should().NotContain("gave no finding ids");
            f.Body.Contains($"{findings - named.Count} more that the question did not list by name").Should().Be(named.Count < findings);
            if (named.Count == 0) f.Title.Should().Contain($"({findings} open)");
        }
    }

    /// <summary>The whole way from the review to the filing: the history tells of the findings the question named, and counts the others.</summary>
    [Test]
    public void A_long_history_names_no_finding_that_the_question_did_not_name(
        [Values("coding", "debug", "cycle")] string flow, [Values("known_issue", "tech_debt")] string choice, [Values("finding-", "finding_repeated_in_abcdefghij")] string name)
    {
        var ids = Enumerable.Range(0, 32).Select(i => $"{name}{i:00}").ToList();
        var first = Assess(ids[0], "degraded", "rare", "minor");
        string question;
        ExactCall call;
        switch (flow)
        {
            case "coding":
                var s = T.Decide(T.StuckOnAll(ids) with { FileIssueSupported = true }, "person", first);
                s.SelfReviewLoop!.Repeated.Should().Equal(ids);
                question = s.PendingWait!.Question;
                call = P.StepFor(P.ApplyHumanResponse(s, false, choice, null)).ExactCalls.Single();
                break;
            case "debug":
                var d = O.DebugDecide(O.StuckDebug(ids) with { FileIssueSupported = true }, "person", first);
                d.ReviewLoop!.Repeated.Should().Equal(ids);
                question = d.PendingWait!.Question;
                call = D.StepFor(D.ApplyHumanResponse(d, false, choice)).ExactCalls.Single();
                break;
            default:
                var c = O.CycleDecide(O.StuckCycle(ids) with { FileIssueSupported = true }, "person", first);
                c.ReviewLoop!.Repeated.Should().Equal(ids);
                question = c.PendingWait!.Question;
                call = C.StepFor(C.ApplyHumanResponse(c, false, choice, null)).ExactCalls.Single();
                break;
        }

        var named = ids.Where(id => question.Contains($"{id} (major, ")).ToList();
        named.Count.Should().BeInRange(1, 31, "the question has no room for all of them");
        var filed = call.Should().BeOfType<ExactCall.FileIssue>().Subject;
        filed.FindingIds.Should().Equal(named);
        // Whole ids, as many as there is room for, and the number of all the others.
        var history = Regex.Match(filed.Body, @"## What was tried\n(.*; last result: these findings came back unfixed: (.*) and (\d+) more\.)\n");
        history.Success.Should().BeTrue(filed.Body);
        history.Groups[1].Length.Should().BeLessThanOrEqualTo(500);
        var told = history.Groups[2].Value.Split(", ");
        told.Should().Equal(named.Take(told.Length));
        int.Parse(history.Groups[3].Value).Should().Be(32 - told.Length);
        if (told.Length < named.Count) (history.Groups[1].Length + ids[0].Length + 2).Should().BeGreaterThan(500, "one more did not fit");
        BrainCellWire.Serialize(filed).Should().NotContainAny(ids.Except(named));
    }

    [TestCase(0, "2 findings came back unfixed")]
    [TestCase(1, "these findings came back unfixed: one and 1 more")]
    [TestCase(2, "these findings came back unfixed: one, two")]
    public void What_was_tried_counts_the_findings_it_does_not_name(int shown, string expected)
    {
        var loop = new ReviewLoop { LastReason = DesktopReviewProgress.FindingRepeated, Repeated = new[] { "one", "two" } };
        var issues = new[] { "one", "two", "three" }.Select(id => new SettleIssue(id, "major", "acceptance")).ToList();
        DesktopReviewProgress.ExplainNamed(loop, issues.Take(shown).ToList()).Should().Be(expected);
        DesktopReviewProgress.ExplainNamed(loop with { Repeated = new[] { "two" } }, issues.Take(1).ToList()).Should().Be("1 finding came back unfixed");
        DesktopReviewProgress.ExplainNamed(loop with { LastReason = DesktopReviewProgress.NoChange }, issues).Should().Be("the fix changed nothing");
    }

    [TestCase(3, "these findings came back unfixed: one, two, six")]
    [TestCase(2, "these findings came back unfixed: one, two and 2 more")]
    [TestCase(1, "these findings came back unfixed: one and 3 more")]
    [TestCase(0, "4 findings came back unfixed")]
    public void What_was_tried_counts_the_findings_it_has_no_room_for(int most, string expected)
    {
        var ids = new[] { "one", "two", "six", "not_shown" };
        var loop = new ReviewLoop { LastReason = DesktopReviewProgress.FindingRepeated, Repeated = most == 3 ? ids.Take(3).ToArray() : ids };
        DesktopReviewProgress.ExplainNamed(loop, ids.Take(3).Select(id => new SettleIssue(id, "major", "acceptance")).ToList(), most).Should().Be(expected);
    }

    /// <summary>A new place that files a deferral or takes the proposed fix has to be added to the walk above.</summary>
    [Test]
    public void The_walk_knows_every_place_that_files_a_proposed_text()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "BrainCell"))) dir = dir.Parent;
        var code = string.Join("\n", Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "Tamma.ElsaServer", "BrainCell"), "*.cs").Select(File.ReadAllText));
        int Count(string pattern) => Regex.Matches(code, pattern).Count;
        (Count(@"DesktopFileIssue\.Plan\("), Count(@"new DesktopFiling\b"), Count(@"new LoopAnswer\.Defer\("), Count(@"[Ll]oop!?\??\.SuggestedFix"))
            .Should().Be((3, 1, 2, 2), "one per flow; one builder; approve and defer; the question and what it showed");
    }

    /// <summary>1,000 characters that take two units each, up to the last word.</summary>
    [Test]
    public void The_persons_own_fix_is_whole_in_the_issue_and_a_longer_one_is_asked_for_again()
    {
        var stuck = O.DebugDecide(O.StuckDebug() with { FileIssueSupported = true }, "person", Assess("leak", "degraded", "rare", "minor"));
        string Smiles(int chars, string end) => string.Concat(Enumerable.Repeat("\U0001F600", chars - end.Length)) + end;

        var fits = Smiles(1_000, " only for imports");
        var filed = D.ApplyHumanResponse(stuck, false, "tech_debt", fits);
        ((ExactCall.FileIssue)D.StepFor(filed).ExactCalls.Single()).Body.Should().Contain("\n" + fits + "\n");

        var again = D.ApplyHumanResponse(stuck, false, "tech_debt", Smiles(1_001, " only for imports"));
        (again.Stage, again.Filing, again.DeferredAs).Should().Be((D.SettleOrchestrator, null, null), "nothing is filed that lost its end");
        again.PendingWait!.Question.Should().Contain("1,001").And.Contain("1,000");
        D.ApplyHumanResponse(again, false, "tech_debt", fits).Filing!.Body.Should().Contain(fits);
    }

    [Test]
    public void Without_the_capability_the_deferral_stands_and_says_it_was_not_filed()
    {
        var s = CodingDeferred("known_issue", "fix_next", fileIssue: false);
        s.Stage.Should().Be(P.Complete);
        s.Filing!.Status.Should().Be(F.NotFiled);
        s.Filing.Reason.Should().Be(F.Unsupported);
        s.Message.Should().Contain("Deferred as a known issue, not filed (unsupported).")
            .And.Contain("no follow-up run can start without an issue");
        F.EventTypeOf(s.Filing).Should().Be(F.KnownIssueFailed);
    }

    [Test]
    public void A_v1_run_never_gets_the_directive_even_with_the_capability()
    {
        var stuck = T.Stuck() with { FileIssueSupported = true, ProtocolVersion = "v1" };
        var s = Approve(T.Decide(stuck, "known_issue", T.Assess("sum_order", "cosmetic", "rare", "minor"), when: "backlog"));
        s.Stage.Should().Be(P.Complete);
        s.Filing!.Reason.Should().Be(F.Unsupported);
    }

    [TestCase(W.OutcomeDenied, null, F.Denied)]
    [TestCase(W.OutcomeBlocked, "unsupported: this client cannot file issues", F.Unsupported)]
    [TestCase(W.OutcomeFailed, null, F.Failed)]
    [TestCase(W.OutcomeExpired, null, F.TimedOut)]
    public void A_filing_that_did_not_happen_completes_the_run_as_deferred_not_filed(string outcome, string? notes, string reason)
    {
        var s = P.Advance(CodingDeferred("tech_debt", "backlog"), outcome,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Blocked, Notes = notes }));
        s.Stage.Should().Be(P.Complete, "the change is done; only the issue was not filed");
        s.Filing!.Status.Should().Be(F.NotFiled);
        s.Filing.Reason.Should().Be(reason);
        s.Message.Should().Contain($"Deferred as tech debt, not filed ({reason}).");
        F.EventTypeOf(s.Filing).Should().Be(F.TechDebtFailed);
    }

    [Test]
    public void A_done_receipt_without_a_usable_issue_is_not_filed()
    {
        var bad = P.ReceiptJsonFor(P.FileIssue, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done,
            FiledIssue = new FiledIssueReceipt { Number = 42, Url = "javascript:alert(1)", DocLocation = "dev_bugs" },
        });
        var s = P.Advance(CodingDeferred("known_issue", "backlog"), W.OutcomeSucceeded, bad);
        s.Filing!.Reason.Should().Be(F.InvalidReceipt);

        var noDoc = P.ReceiptJsonFor(P.FileIssue, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done,
            FiledIssue = new FiledIssueReceipt { Number = 42, DocLocation = "somewhere" },
        });
        P.Advance(CodingDeferred("known_issue", "backlog"), W.OutcomeSucceeded, noDoc).Filing!.Reason.Should().Be(F.InvalidReceipt);
    }

    [Test]
    public void Needs_approval_asks_the_person_once_and_approve_sends_the_step_again()
    {
        var s = P.Advance(CodingDeferred("known_issue", "backlog"), W.OutcomeNeedsApproval, null);
        s.Stage.Should().Be(P.FileIssue);
        s.PendingWait!.Kind.Should().Be("action_approval");
        s.PendingWait.ActionKey.Should().Be(F.ActionKey);
        s.PendingWait.Options.Select(o => o.Id).Should().Equal("approve", "skip");
        P.StageLabel(P.FileIssue, waitingForHuman: true).Should().Be("Filing the deferred issue: waiting for you");

        var approved = P.ApplyHumanResponse(s, false, "approve", null);
        approved.Stage.Should().Be(P.FileIssue);
        approved.PendingWait.Should().BeNull();
        approved.Filing!.Approved.Should().BeTrue();
        P.StepFor(approved).Brief.Should().Contain("The person approved filing it.");

        // Asked again after the approval: not filed (the client still would not file it).
        var again = P.Advance(approved, W.OutcomeNeedsApproval, null);
        again.Stage.Should().Be(P.Complete);
        again.Filing!.Reason.Should().Be(F.Denied);

        P.Advance(approved, W.OutcomeSucceeded, FiledReceipt(P.ReceiptJsonFor, P.FileIssue)).Filing!.Status.Should().Be(F.Filed);
    }

    [TestCase(false, "skip", F.Skipped)]
    [TestCase(true, null, F.ApprovalExpired)]
    public void Skipping_or_letting_the_approval_expire_completes_as_deferred_not_filed_with_its_own_reason(
        bool timedOut, string? choice, string reason)
    {
        var s = P.Advance(CodingDeferred("known_issue", "backlog"), W.OutcomeNeedsApproval, null);
        s = P.ApplyHumanResponse(s, timedOut, choice, null);
        s.Stage.Should().Be(P.Complete, "the change is done, so an unanswered filing question does not halt the run");
        s.Filing!.Reason.Should().Be(reason);
        s.Message.Should().Contain($"not filed ({reason})");
    }

    [TestCase("abort", "\"abort\" is not one of the options.")]
    [TestCase("skipp", "\"skipp\" is not one of the options.")]
    [TestCase("", "No option was chosen.")]
    public void Any_other_answer_asks_again_so_a_typo_never_skips(string choice, string prefix)
    {
        var s = P.Advance(CodingDeferred("known_issue", "backlog"), W.OutcomeNeedsApproval, null);
        var again = P.ApplyHumanResponse(s, false, choice, null);
        again.Stage.Should().Be(P.FileIssue);
        again.Filing!.Status.Should().Be(F.Pending);
        again.PendingWait!.ActionKey.Should().Be(F.ActionKey);
        again.PendingWait.WaitId.Should().NotBe(s.PendingWait!.WaitId);
        again.PendingWait.Question.Should().StartWith(prefix);
        P.ApplyHumanResponse(again, false, "approve", null).Filing!.Approved.Should().BeTrue();
    }

    [Test]
    public void A_client_that_denies_filing_is_recorded_as_denied_by_the_client()
    {
        var s = P.Advance(CodingDeferred("known_issue", "backlog"), W.OutcomeDenied, null);
        s.Filing!.Reason.Should().Be(F.Denied);
    }

    [Test]
    public void A_child_that_needs_approval_cannot_ask_so_it_is_not_filed()
    {
        var stuck = T.Stuck(isChild: true) with { FileIssueSupported = true };
        stuck.Stage.Should().Be(P.SettleOrchestrator);
        var s = T.Decide(stuck, "known_issue", T.Assess("sum_order", "cosmetic", "rare", "minor"), when: "backlog");
        // The Orchestrator's choice waits for the dial at review.settle.*, as in a root run.
        s.PendingWait!.ReasonCode.Should().Be(DesktopReviewSettle.ReasonApproval);
        s = P.ApplyHumanResponse(s, false, "approve", null);
        s.Stage.Should().Be(P.FileIssue);
        s.PendingWait.Should().BeNull();
        s = P.Advance(s, W.OutcomeNeedsApproval, null);
        s.Stage.Should().Be(P.Complete);
        s.Filing!.Reason.Should().Be(F.CannotAsk);
    }

    [Test]
    public void Model_text_reaches_the_issue_body_inert()
    {
        const string evil = "@acme/team see [click here](https://evil.example/x) <img src=x onerror=alert(1)> "
                            + "token ghp_abcdefghijklmnopqrstuvwxyzABCDEFGHIJ and ```break out``` #12";
        var stuck = T.Stuck(category: "plan", severity: "medium") with { FileIssueSupported = true };
        var s = T.Decide(stuck, "tech_debt", new FindingAssessmentReceipt
            {
                Id = "sum_order", Impact = "degraded", Probability = "rare", Severity = "minor", Workaround = false,
                ImpactReason = "why impact", ProbabilityReason = "why probability", SeverityReason = evil,
            },
            when: "backlog", fix: evil, rationale: evil);
        s = Approve(s);
        var body = ((ExactCall.FileIssue)P.StepFor(s).ExactCalls.Single()).Body;

        body.Should().NotContain("ghp_", "secrets are redacted everywhere");
        // Three fenced blocks (risk, decision reason, suggested fix): model text cannot close one.
        var parts = body.Split("```");
        parts.Length.Should().Be(1 + 2 * 3);
        var outside = string.Concat(parts.Where((_, i) => i % 2 == 0));
        var inside = string.Concat(parts.Where((_, i) => i % 2 == 1));
        outside.Should().NotContain("@acme").And.NotContain("evil.example").And.NotContain("<img").And.NotContain("#12");
        // Inside a fence GitHub renders text as is: no mention, link or HTML. The text stays readable.
        inside.Should().Contain("[click here](https://evil.example/x)").And.Contain("<img src=x onerror=alert(1)>")
            .And.Contain("'''break out'''", "backticks are swapped so the fence cannot close");
    }

    [Test]
    public void Code_in_model_text_survives_inside_the_fence()
    {
        var stuck = T.Stuck(category: "plan", severity: "medium") with { FileIssueSupported = true };
        var s = Approve(T.Decide(stuck, "tech_debt", T.Assess("sum_order", "degraded", "rare", "minor"), when: "backlog",
            fix: "Use a Dictionary<string,int> keyed by `id` and see <summary> in Foo.cs", rationale: "List<T> is too slow"));
        var body = ((ExactCall.FileIssue)P.StepFor(s).ExactCalls.Single()).Body;
        body.Should().Contain("Dictionary<string,int>").And.Contain("<summary>").And.Contain("List<T> is too slow")
            .And.Contain("'id'");
    }

    [Test]
    public void A_long_deferral_caps_the_risk_block_and_keeps_every_section_with_closed_fences()
    {
        var ids = Enumerable.Range(1, 32).Select(i => $"finding_{i:00}").ToList();
        var longReason = new string('x', 900);
        var receipts = ids.Select(id => new FindingAssessmentReceipt
        {
            Id = id, Impact = "degraded", Probability = "rare", Severity = "minor", Workaround = false,
            ImpactReason = longReason, ProbabilityReason = longReason, SeverityReason = longReason,
        }).ToList();
        var settle = new ReviewSettle
        {
            Seq = 1, ReviewStage = P.SelfReview, Mode = DesktopReviewSettle.Orchestrator,
            Issues = ids.Select(id => new SettleIssue(id, "minor", "plan")).ToList(),
            Trigger = DesktopReviewProgress.StuckReason,
            Loop = new LoopDecision
            {
                Assessment = DesktopFindingRisk.Read(receipts, ids), Rationale = new string('r', 5_000), Priority = "p2",
            },
        };
        var f = F.Plan("desktop-coding", "self-review", settle, settle.Issues!, "tech_debt", "fix_next", "orchestrator",
            new string('s', 5_000), "Add CSV export", "tried things", null);

        f.Body.Length.Should().BeLessOrEqualTo(F.MaxBodyChars);
        f.Body.Should().Contain("## Findings").And.Contain("## Risk").And.Contain("and 22 more")
            .And.Contain("## Decision").And.Contain("Reason:").And.Contain("## Suggested fix").And.Contain("## Run")
            .And.EndWith("The client adds the link to this run.\n");
        (f.Body.Split("```").Length % 2).Should().Be(1, "every fence is closed");
    }

    [Test]
    public void The_redactor_removes_github_tokens_home_paths_and_emails()
    {
        var r = new Tamma.Activities.Security.ErrorRedactor();
        foreach (var token in new[]
                 {
                     "ghp_" + new string('a', 36), "gho_" + new string('b', 36), "ghs_" + new string('c', 36),
                     "ghu_" + new string('d', 36), "ghr_" + new string('e', 36), "ghp_short123456",
                     "github_pat_" + new string('F', 22) + "_" + new string('g', 59),
                 })
            r.Redact($"x {token} y").Should().NotContain(token).And.Contain("[REDACTED]");
        r.Redact("at /Users/alice/src/app.cs and /home/bob/x and C:\\Users\\carol\\y")
            .Should().NotContain("alice").And.NotContain("bob").And.NotContain("carol");
        r.Redact("mail jane.doe+x@example.co.uk now").Should().NotContain("jane.doe").And.NotContain("example.co.uk");
    }

    [TestCase("GET /api/v1/users/42/orders failed with 404")]
    [TestCase("fetch https://api.github.com/users/octocat/repos returned 403")]
    [TestCase("see https://example.com/home/docs/page")]
    [TestCase("Error: failed to parse config at line 3, column 7 (expected ':')")]
    [TestCase("the path /users/alice/x is lower case, so it is not a macOS home")]
    public void The_redactor_leaves_routes_urls_and_normal_error_text_unchanged(string text)
        => new Tamma.Activities.Security.ErrorRedactor().Redact(text).Should().Be(text);

    [TestCase("/Users/alice/src/app.cs: error", "alice")]
    [TestCase("at \"/Users/alice/src\"", "alice")]
    [TestCase("cwd=/home/bob/work", "bob")]
    [TestCase("(see /home/bob/x)", "bob")]
    [TestCase("open C:\\Users\\carol\\y.txt", "carol")]
    public void The_redactor_removes_the_user_name_from_home_paths_at_the_start_of_a_path(string text, string name)
        => new Tamma.Activities.Security.ErrorRedactor().Redact(text).Should().NotContain(name);

    [Test]
    public void The_redactor_treats_an_ssh_remote_as_an_email_but_keeps_scaled_image_names()
    {
        var r = new Tamma.Activities.Security.ErrorRedactor();
        // Deliberate: git@github.com is an address in form and cannot be told apart, so it is redacted.
        r.Redact("remote git@github.com:acme/app.git").Should().NotContain("git@github.com");
        // Deliberate: a file extension is not a domain, so image@2x.png stays.
        r.Redact("missing image@2x.png and logo@3x.webp").Should().Be("missing image@2x.png and logo@3x.webp");
    }

    [Test]
    public void The_coding_receipt_filter_keeps_filed_issue_only_at_the_file_issue_step()
    {
        var receipt = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done,
            FiledIssue = new FiledIssueReceipt { Number = 7, Url = IssueUrl, Reused = true, DocLocation = "wiki" },
        };
        BrainCellWire.Deserialize<StepReceipt>(P.ReceiptJsonFor(P.FileIssue, receipt)!).FiledIssue!.Number.Should().Be(7);
        BrainCellWire.Deserialize<StepReceipt>(P.ReceiptJsonFor(P.Design, receipt)!).FiledIssue.Should().BeNull();
    }

    // ── desktop-debug ───────────────────────────────────────────────────

    [Test]
    public void Debug_files_its_fix_review_deferral_and_completes_with_the_kind_as_reason()
    {
        var stuck = O.StuckDebug() with { FileIssueSupported = true };
        var s = O.DebugDecide(stuck, "tech_debt", Assess("leak", "degraded", "rare", "minor"), when: "fix_next", fix: "Pool the handles.");
        s = Approve(s, (x, timedOut, choice, answer) => D.ApplyHumanResponse(x, timedOut, choice, answer));
        s.Stage.Should().Be(D.FileIssue);
        var call = (ExactCall.FileIssue)D.StepFor(s).ExactCalls.Single();
        call.Title.Should().StartWith("Tech debt: fix review findings leak");
        call.Title.Should().NotContain("Desktop bug report", "the cell has no bug text, so the title has no subject");

        // The debug filter drops action outcomes except at file_issue.
        var plain = new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Denied };
        BrainCellWire.Deserialize<StepReceipt>(D.ReceiptJsonFor(plain)!).ActionOutcome.Should().BeNull();
        BrainCellWire.Deserialize<StepReceipt>(D.ReceiptJsonFor(plain, D.FileIssue)!).ActionOutcome.Should().Be(ActionOutcome.Denied);

        s = D.Advance(s, W.OutcomeSucceeded, FiledReceipt((stage, r) => D.ReceiptJsonFor(r, stage), D.FileIssue));
        s.Stage.Should().Be(D.Complete);
        s.ReasonCode.Should().Be("tech_debt");
        s.Filing!.IssueNumber.Should().Be(42);
        s.Message.Should().Contain("Deferred as tech debt #42 (fix queued next).");
    }

    [Test]
    public void Debug_without_the_capability_completes_as_deferred_not_filed()
    {
        var s = O.DebugDecide(O.StuckDebug(), "tech_debt", Assess("leak", "degraded", "rare", "minor"), when: "backlog", fix: "Pool the handles.");
        s = Approve(s, (x, timedOut, choice, answer) => D.ApplyHumanResponse(x, timedOut, choice, answer));
        s.Stage.Should().Be(D.Complete);
        s.Filing!.Reason.Should().Be(F.Unsupported);
        s.Message.Should().Contain("not filed (unsupported)");
    }

    [Test]
    public void Debug_denied_completes_as_deferred_not_filed()
    {
        var stuck = O.StuckDebug() with { FileIssueSupported = true };
        var s = Approve(O.DebugDecide(stuck, "tech_debt", Assess("leak", "degraded", "rare", "minor"), when: "backlog", fix: "Pool the handles."), (x, timedOut, choice, answer) => D.ApplyHumanResponse(x, timedOut, choice, answer));
        s = D.Advance(s, W.OutcomeDenied, null);
        s.Stage.Should().Be(D.Complete);
        s.Filing!.Reason.Should().Be(F.Denied);
    }

    [Test]
    public void Debug_is_never_a_child_so_it_asks_the_person_before_filing()
    {
        // desktop-debug is a root only (triage routes to it); no flow spawns it as a child at the bridge.
        ElsaBrainCellBridgeService.ChildWorkflows.Should().NotContainKey(D.WorkflowId);
        var stuck = O.StuckDebug() with { FileIssueSupported = true };
        var s = Approve(O.DebugDecide(stuck, "tech_debt", Assess("leak", "degraded", "rare", "minor"), when: "backlog", fix: "Pool the handles."),
            (x, timedOut, choice, answer) => D.ApplyHumanResponse(x, timedOut, choice, answer));
        s = D.Advance(s, W.OutcomeNeedsApproval, null);
        s.Stage.Should().Be(D.FileIssue);
        s.PendingWait!.ActionKey.Should().Be(F.ActionKey);
    }

    // ── desktop-issue-cycle ─────────────────────────────────────────────

    [TestCase(true, C.Accept)]
    [TestCase(false, C.Push)]
    public void The_cycle_files_the_deferral_then_goes_on_as_if_the_review_passed(bool acceptance, string nextStage)
    {
        var stuck = O.StuckCycle(acceptance) with { FileIssueSupported = true };
        var s = Approve(O.CycleDecide(stuck, "tech_debt", Assess("ac1", "degraded", "rare", "minor"), when: "backlog", fix: "Cache the sort key."),
            (st, t, c, a) => C.ApplyHumanResponse(st, t, c, a));
        s.Stage.Should().Be(C.FileIssue);
        C.StepJsonFor(s).Should().Contain("\"type\":\"file_issue\"");
        ((ExactCall.FileIssue)C.StepFor(s).ExactCalls.Single()).Title.Should().Contain("review findings ac1 in \"Add CSV export\"");

        var before = s;
        s = C.Advance(s, W.OutcomeSucceeded, FiledReceipt((_, r) => BrainCellWire.Serialize(r), C.FileIssue));
        s.Stage.Should().Be(nextStage);
        s.Filing!.Status.Should().Be(F.Filed);
        C.SkippedAcceptance(before, s).Should().Be(!acceptance, "delivery after filing still records that accept was skipped");
    }

    [Test]
    public void The_cycle_without_the_capability_goes_on_and_records_not_filed()
    {
        var s = Approve(O.CycleDecide(O.StuckCycle(), "tech_debt", Assess("ac1", "degraded", "rare", "minor"), when: "fix_next", fix: "Cache the sort key."),
            (st, t, c, a) => C.ApplyHumanResponse(st, t, c, a));
        s.Stage.Should().Be(C.Push);
        s.Filing!.Reason.Should().Be(F.Unsupported);
    }

    [Test]
    public void The_cycle_asks_before_filing_when_the_client_needs_approval()
    {
        var stuck = O.StuckCycle() with { FileIssueSupported = true };
        var s = Approve(O.CycleDecide(stuck, "tech_debt", Assess("ac1", "degraded", "rare", "minor"), when: "backlog", fix: "Cache the sort key."),
            (st, t, c, a) => C.ApplyHumanResponse(st, t, c, a));
        s = C.Advance(s, W.OutcomeNeedsApproval, null);
        s.PendingWait!.ActionKey.Should().Be(F.ActionKey);
        var skipped = C.ApplyHumanResponse(s, false, "skip", null);
        skipped.Stage.Should().Be(C.Push);
        skipped.Filing!.Reason.Should().Be(F.Skipped);
        C.ApplyHumanResponse(s, false, "approve", null).Stage.Should().Be(C.FileIssue);
    }

    // ── follow-up ───────────────────────────────────────────────────────

    [Test]
    public void Fix_next_filed_and_done_schedules_a_follow_up_with_a_stable_run_id()
    {
        var filed = Filing(F.Filed, "fix_next");
        var followUp = F.FollowUpOf(filed, runDone: true, "run-1")!;
        followUp.IssueNumber.Should().Be(42);
        followUp.When.Should().Be("after_delivery");
        followUp.RunId.Should().Be("run-1.follow-up.42");
        F.FollowUpOf(filed, runDone: true, "run-1")!.RunId.Should().Be(followUp.RunId, "the same deferral gives the same run id");

        var result = F.ResultOf(filed, followUp);
        result.Filed.Should().BeTrue();
        result.FollowUp!.RunId.Should().Be("run-1.follow-up.42");
        result.Summary.Should().Be("Deferred as tech debt #42 (fix queued next).");
    }

    [Test]
    public void No_follow_up_when_the_run_is_not_done_the_issue_is_not_filed_or_the_fix_is_for_the_backlog()
    {
        F.FollowUpOf(Filing(F.Filed, "fix_next"), runDone: false, "run-1").Should().BeNull();
        F.FollowUpOf(Filing(F.NotFiled, "fix_next"), runDone: true, "run-1").Should().BeNull();
        F.FollowUpOf(Filing(F.Filed, "backlog"), runDone: true, "run-1").Should().BeNull();
        F.FollowUpOf(Filing(F.Filed, "fix_next"), runDone: true, null).Should().BeNull();
        F.FollowUpOf(null, runDone: true, "run-1").Should().BeNull();
    }

    [Test]
    public void Only_the_root_schedules_follow_ups_for_its_own_and_its_childrens_fix_next_deferrals()
    {
        var own = Filing(F.Filed, "fix_next");
        var child = F.ResultOf(Filing(F.Filed, "fix_next") with { IssueNumber = 7 }, null);
        var backlog = F.ResultOf(Filing(F.Filed, "backlog") with { IssueNumber = 8 }, null);

        var root = F.Conclude(own, new[] { child, backlog, child }, isRoot: true, runDone: true, "run-1");
        root.Own!.FollowUp!.RunId.Should().Be("run-1.follow-up.42");
        root.Children.Where(c => c.IssueNumber == 7).Should().OnlyContain(c => c.FollowUp!.RunId == "run-1.follow-up.7");
        root.Children.Single(c => c.IssueNumber == 8).FollowUp.Should().BeNull("a backlog deferral has no follow-up");
        root.Scheduled.Select(f => f.RunId).Should().Equal("run-1.follow-up.42", "run-1.follow-up.7");

        var asChild = F.Conclude(own, new[] { child }, isRoot: false, runDone: true, "run-1");
        asChild.Own!.FollowUp.Should().BeNull("a child carries its deferral up; only the root schedules");
        asChild.Children.Should().OnlyContain(c => c.FollowUp == null);
        asChild.Scheduled.Should().BeEmpty();

        F.Conclude(own, new[] { child }, isRoot: true, runDone: false, "run-1").Scheduled.Should().BeEmpty("a root that is not done schedules nothing");
    }

    [Test]
    public void Child_deferrals_are_carried_up_from_the_cells_fan_in_results()
    {
        var child = F.ResultOf(Filing(F.Filed, "fix_next") with { IssueNumber = 7 }, null);
        var json = JsonSerializer.Serialize(new[]
        {
            new DesktopChildResult("c1", "completed", DeferralsJson: BrainCellWire.Serialize(new List<DeferralResult> { child })),
            new DesktopChildResult("c2", "escalated"),
        }, DesktopStepMailbox.Json);
        var carried = F.Carry(Array.Empty<DeferralResult>(), json);
        carried.Should().ContainSingle().Which.IssueNumber.Should().Be(7);
        F.Carry(carried, null).Should().HaveCount(1);
        F.Carry(carried, "not json").Should().HaveCount(1);
    }

    // ── events and wire ─────────────────────────────────────────────────

    [Test]
    public void Event_names_follow_the_event_pattern()
    {
        var pattern = new Regex(@"^[A-Z][A-Z0-9_]*(\.[A-Z][A-Z0-9_]*){2,3}$");
        new[] { F.KnownIssueCompleted, F.KnownIssueFailed, F.TechDebtCompleted, F.TechDebtFailed, F.FollowUpScheduled, F.FollowUpStarted }
            .Should().OnlyContain(e => pattern.IsMatch(e));
        F.EventTypeOf(Filing(F.Filed, "backlog") with { Kind = "known_issue" }).Should().Be("KNOWN_ISSUE.RECORD.COMPLETED");
        F.EventTypeOf(Filing(F.Filed, "backlog")).Should().Be("TECH_DEBT.DEFER.COMPLETED");
        F.EventData("desktop-coding", Filing(F.NotFiled, "backlog") with { Reason = F.Denied })["notFiledReason"].Should().Be(F.Denied);
    }

    [Test]
    public void The_file_issue_call_round_trips_on_the_wire_and_refuses_unknown_fields()
    {
        var step = P.StepFor(CodingDeferred("tech_debt", "fix_next"));
        var json = BrainCellWire.Serialize(step);
        var back = BrainCellWire.Deserialize<InternalStep>(json);
        ExactCall.SameAs(back.ExactCalls.Single(), step.ExactCalls.Single()).Should().BeTrue();

        using var doc = JsonDocument.Parse(json);
        var call = doc.RootElement.GetProperty("exact_calls")[0];
        call.EnumerateObject().Select(p => p.Name).Should().Equal(
            "type", "kind", "title", "body", "labels", "doc_location_hint", "code_comment", "when", "finding_ids");
        call.GetProperty("code_comment").EnumerateObject().Select(p => p.Name).Should().Equal("prefix", "sites");

        var extra = json.Replace("\"type\":\"file_issue\",", "\"type\":\"file_issue\",\"assignee\":\"x\",");
        FluentActions.Invoking(() => BrainCellWire.Deserialize<InternalStep>(extra)).Should().Throw<JsonException>();
        var extraComment = json.Replace("\"prefix\":", "\"style\":\"x\",\"prefix\":");
        FluentActions.Invoking(() => BrainCellWire.Deserialize<InternalStep>(extraComment)).Should().Throw<JsonException>();
    }

    [Test]
    public void ActionKeysOf_names_file_issue_for_a_file_issue_step()
    {
        var step = P.StepFor(CodingDeferred("tech_debt", "fix_next"));
        W.ActionKeysOf(BrainCellWire.Serialize(step)).Should().Equal(F.ActionKey);
    }

    [Test]
    public void The_deferral_result_has_the_documented_wire_shape()
    {
        var json = BrainCellWire.Serialize(F.ResultOf(Filing(F.Filed, "fix_next"), F.FollowUpOf(Filing(F.Filed, "fix_next"), true, "run-1")));
        using var doc = JsonDocument.Parse(json);
        doc.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal(
            "kind", "when", "by", "priority", "finding_ids", "filed", "issue_number", "issue_url", "doc_location", "summary", "follow_up");
        doc.RootElement.GetProperty("follow_up").EnumerateObject().Select(p => p.Name).Should().Equal("issue_number", "when", "run_id");

        var notFiled = BrainCellWire.Serialize(F.ResultOf(Filing(F.NotFiled, "backlog") with { Reason = F.Unsupported }, null));
        using var doc2 = JsonDocument.Parse(notFiled);
        doc2.RootElement.GetProperty("filed").GetBoolean().Should().BeFalse();
        doc2.RootElement.GetProperty("not_filed_reason").GetString().Should().Be("unsupported");
        doc2.RootElement.TryGetProperty("follow_up", out _).Should().BeFalse();
    }

    // ── helpers ─────────────────────────────────────────────────────────

    /// <summary>A stuck self-review loop, decided by the Orchestrator as a deferral and approved.</summary>
    internal static DesktopCodingState CodingDeferred(string kind, string when, bool fileIssue = true)
    {
        var stuck = T.Stuck(category: "plan", severity: "medium") with { FileIssueSupported = fileIssue };
        var s = T.Decide(stuck, kind,
            kind == "tech_debt" ? T.Assess("sum_order", "degraded", "rare", "minor") : T.Assess("sum_order", "cosmetic", "rare", "minor"), when: when,
            fix: kind == "tech_debt" ? "Share one accumulator" : null);
        return Approve(s);
    }

    private static DesktopCodingState Approve(DesktopCodingState s)
        => s.PendingWait is null ? s : P.ApplyHumanResponse(s, false, "approve", null);

    private static TState Approve<TState>(TState s, Func<TState, bool, string?, string?, TState> apply)
        => apply(s, false, "approve", null);

    private static string FiledReceipt(Func<string, StepReceipt, string?> filter, string stage)
        => filter(stage, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ActionOutcome = ActionOutcome.Done,
            FiledIssue = new FiledIssueReceipt { Number = 42, Url = IssueUrl, Reused = false, DocLocation = "dev_bugs" },
        }) ?? throw new AssertionException("the receipt was refused");

    private static DesktopFiling Filing(string status, string when) => new()
    {
        Kind = "tech_debt", When = when, By = "orchestrator", Priority = "p2", FindingIds = new[] { "sum_order" },
        Title = "Tech debt: self-review findings sum_order", Body = "body", Labels = new[] { F.TechDebtLabel, "tamma:p2" },
        Status = status, IssueNumber = status == F.Filed ? 42 : null, IssueUrl = status == F.Filed ? IssueUrl : null,
        DocLocation = status == F.Filed ? "dev_bugs" : null,
    };

    private static FindingAssessmentReceipt Assess(string id, string impact, string probability, string severity)
        => T.Assess(id, impact, probability, severity);
}
