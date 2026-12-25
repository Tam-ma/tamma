using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using S = Tamma.ElsaServer.BrainCell.DesktopReviewSettle;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>What each wait is for (<c>purpose</c>) and the action each of its options stands for (<c>action_key</c>).</summary>
[TestFixture]
public class WaitPurposeTests
{
    /// <summary>The actions of the client's matrix that a wait may name.</summary>
    private static readonly string[] s_matrix =
    {
        "review.settle.revise", "review.settle.accept_minor", "review.settle.accept_major", "review.settle.accept_protected",
        "review.settle.diff.accept_minor", "review.settle.diff.accept_major", "review.settle.diff.accept_protected",
        "doc.accept.plan", "doc.accept.review", "doc.accept.diagnosis", "doc.accept.acceptance_criteria",
        "git.commit", "git.push", "git.merge.local", "forge.pr.create", "forge.pr.merge.default", "file_issue", "repo.commit", "repo.untrack",
    };

    private static string Keys(IEnumerable<DesktopWaitOption>? options)
        => string.Join(" ", options!.Select(o => o.ActionKey is null ? o.Id : $"{o.Id}={o.ActionKey}"));

    private static ReviewSettle Settle(string decision, string? trigger, string stage, params SettleIssue[]? issues) => new()
    {
        Seq = 1, ReviewStage = stage, Mode = S.Orchestrator, Trigger = trigger, Decision = decision, ReviseAllowed = true, Issues = issues,
        DecidedBy = S.ByOrchestrator, ActionKey = S.ActionFor(decision, issues), Loop = trigger is null ? null : new LoopDecision { Direction = "Go left." },
    };

    [Test]
    public void Every_real_wait_says_what_it_is_for_and_names_only_known_actions()
    {
        foreach (var (flow, wait, _) in AutomaticAnswersTests.RealWaits())
        {
            var because = $"{flow} {wait.Kind} {wait.ReasonCode}";
            WaitPurposes.IsKnown(wait.Purpose).Should().BeTrue(because);
            (wait.Purpose == WaitPurposes.Question).Should().Be(wait.Kind == "question", because);
            if (wait.Kind == "plan_decision") wait.Purpose.Should().Be(WaitPurposes.Approval, because);
            wait.Options.Select(o => o.ActionKey).OfType<string>().Should().BeSubsetOf(s_matrix, because);
            wait.Options.Where(o => o.Id is "abort" or "deny" or "decline" or "escalate").Select(o => o.ActionKey).OfType<string>().Should().BeEmpty(because);
            // A stop may offer to accept something, but it is never an approval.
            if (wait.ReasonCode is "blocked" or "step_failed" or "retries_exhausted" or "stuck" or "round_cap_reached" or "needs_debug" or "same_result_after_answer"
                or S.ReasonPerson or S.ReasonApproval)
                wait.Purpose.Should().Be(WaitPurposes.TechnicalStop, because);
        }
    }

    /// <summary>Without it the wait would go out with no purpose, or with the one of an earlier wait.</summary>
    [Test]
    public void Every_activity_that_opens_a_wait_says_what_it_is_for()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "BrainCell"))) dir = dir.Parent;
        var opening = Directory.EnumerateFiles(Path.Combine(dir!.FullName, "src", "Tamma.ElsaServer", "BrainCell"), "*Activities.cs")
            .Where(f => File.ReadAllText(f) is var text && (text.Contains("PendingWait") || text.Contains("ApprovalActionKey.Set"))).ToList();
        opening.Should().HaveCountGreaterThan(5);
        opening.Should().OnlyContain(f => File.ReadAllText(f).Contains("WaitPurposes.SetOnWait("));
    }

    [TestCase("desktop-issue-cycle", "push", "approve=git.push skip=git.merge.local deny")]
    [TestCase("desktop-issue-cycle", "open_pull_request", "approve=forge.pr.create skip=git.merge.local deny")]
    [TestCase("desktop-issue-cycle", "merge", "approve=forge.pr.merge.default deny")]
    [TestCase("desktop-issue-cycle", "commit", "approve=git.commit deny")]
    [TestCase("desktop-issue-cycle", null, "approve=doc.accept.plan revise abort")]
    [TestCase("desktop-requirements", "doc.accept.acceptance_criteria", "approve=doc.accept.acceptance_criteria change")]
    [TestCase("desktop-coding", "file_issue", "approve=file_issue skip")]
    // The person's rules said no, so only the person can say it was wrong.
    [TestCase("desktop-coding", "commit", "approve retry abort")]
    public void An_approval_names_the_action_of_each_way_to_answer(string flow, string? key, string options)
        => AutomaticAnswersTests.RealWaits()
            .Where(w => w.Flow == flow && w.Wait.ActionKey == key && w.Wait.Kind is "action_approval" or "plan_decision")
            .Should().NotBeEmpty().And.OnlyContain(w => w.Wait.Purpose == WaitPurposes.Approval && Keys(w.Wait.Options) == options);

    [TestCase("action_needs_approval", "approval", "retry=git.commit abort")]
    [TestCase("red_tests_edited", "approval", "restore_red_tests approve_red_edit abort")]
    [TestCase("blocked", "technical_stop", "retry abort")]
    [TestCase("same_result_after_answer", "technical_stop", "retry abort")]
    public void A_coding_run_marks_its_questions(string reason, string purpose, string options)
        => AutomaticAnswersTests.RealWaits().Where(w => w.Flow == "desktop-coding" && w.Wait.ReasonCode == reason)
            .Should().NotBeEmpty().And.OnlyContain(w => w.Wait.Purpose == purpose && Keys(w.Wait.Options) == options);

    // ── reviews that got stuck or ran out of rounds ─────────────────────

    [TestCase("minor", "minor")]
    [TestCase("major", "major")]
    [TestCase(null, "protected")]
    public void Ending_a_stuck_review_accepts_the_change_with_its_open_findings(string? severity, string level)
    {
        var issues = severity is null ? null : new[] { new SettleIssue("f1", severity, "performance") };
        var accept = "review.settle.diff.accept_" + level;
        var person = $"retry=review.settle.revise tech_debt={accept} tech_debt_fix_next={accept} known_issue={accept} known_issue_fix_next={accept} abort";
        string Of(string decision) => string.Join(" ", Keys(DesktopLoopSettle.WaitFor(
            Settle(decision, DesktopReviewProgress.StuckReason, "review", issues), "settle", 1, 60, "Stuck.", null, "").Options).Split(' ').Order(StringComparer.Ordinal));
        string Sorted(string keys) => string.Join(" ", keys.Split(' ').Order(StringComparer.Ordinal));

        Of(S.Person).Should().Be(Sorted(person));
        Of(S.Revise).Should().Be(Sorted("approve=review.settle.revise " + person));
        Of(S.Accept).Should().Be(Sorted($"approve={accept} {person}"));
    }

    [TestCase("review", "minor", "review.settle.diff.accept_minor")]
    [TestCase("review", "major", "review.settle.diff.accept_major")]
    [TestCase("review", null, "review.settle.diff.accept_protected")]
    [TestCase(DesktopDebugPolicy.RootCauseReview, "minor", "review.settle.accept_minor")]
    [TestCase(DesktopDebugPolicy.RootCauseReview, "major", "review.settle.accept_major")]
    [TestCase(DesktopDebugPolicy.RootCauseReview, "", "doc.accept.diagnosis")]
    [TestCase(DesktopDebugPolicy.RootCauseReview, null, "review.settle.accept_protected")]
    public void Out_of_rounds_accepts_a_document_or_a_change(string stage, string? severity, string accept)
    {
        var issues = severity switch { null => null, "" => Array.Empty<SettleIssue>(), _ => new[] { new SettleIssue("f1", severity, "performance") } };
        PendingHumanWait Of(string decision) => S.WaitFor(Settle(decision, null, stage, issues), "settle", 1, 60, "review");

        Keys(Of(S.Person).Options).Should().Be($"accept={accept} revise=review.settle.revise escalate");
        Keys(Of(S.Accept).Options).Should().Be($"approve={accept} revise=review.settle.revise escalate");
        Keys(Of(S.Revise).Options).Should().Be("approve=review.settle.revise escalate");
        // What the cell accepts as an answer to the wait itself stays the four keys it had.
        Of(S.Accept).ActionKey.Should().NotContain(".diff.");
    }

    /// <summary>A critical or security finding: the review's words, or the Orchestrator's own rating, whatever the category.</summary>
    [TestCase("critical", "performance", S.ByOrchestrator)]
    [TestCase("major", "security", S.ByOrchestrator)]
    [TestCase("minor", "style", S.ByRiskGuard)]
    public void What_only_the_person_may_accept_names_no_action(string severity, string category, string by)
    {
        var issues = new[] { new SettleIssue("f1", severity, category) };
        foreach (var stage in new[] { "review", DesktopDebugPolicy.RootCauseReview })
        {
            var rounds = S.WaitFor(Settle(S.Person, null, stage, issues) with { DecidedBy = by }, "settle", 1, 60, "review");
            Keys(rounds.Options).Should().Be("accept revise=review.settle.revise escalate");
        }

        var stuck = DesktopLoopSettle.WaitFor(Settle(S.Person, DesktopReviewProgress.StuckReason, "review", issues) with { DecidedBy = by }, "settle", 1, 60, "Stuck.", null, "");
        stuck.Options.Where(o => o.ActionKey is not null).Select(o => o.Id).Should().Equal("retry");
    }

    [Test]
    public void A_wait_that_is_only_for_the_person_names_no_action()
    {
        foreach (var decision in new[] { S.Person, S.Revise, S.Accept })
        {
            var settle = Settle(decision, DesktopReviewProgress.StuckReason, "review", new SettleIssue("f1", "minor", "performance"))
                with { EmptyAnswers = DesktopLoopSettle.MaxEmptyAnswers };
            var wait = DesktopLoopSettle.WaitFor(settle, "settle", 1, 60, "Stuck.", null, "");
            wait.PersonOnly.Should().BeTrue();
            wait.Options.Select(o => o.ActionKey).OfType<string>().Should().BeEmpty(decision);
        }
    }

    /// <summary>The Orchestrator gives one direction. Its own choice can still be approved at the level of that choice.</summary>
    [TestCase(DesktopReviewProgress.RoundCapReason, true)]
    [TestCase(DesktopReviewProgress.StuckReason, false)]
    public void A_direction_past_the_automatic_round_is_the_persons(string trigger, bool reviseAllowed)
    {
        var settle = Settle(S.Revise, trigger, "review", new SettleIssue("f1", "minor", "performance")) with { ReviseAllowed = reviseAllowed };
        var options = DesktopLoopSettle.WaitFor(settle, "settle", 1, 60, "Stuck.", null, "").Options;
        options.Single(o => o.Id == "retry").ActionKey.Should().BeNull();
        options.Single(o => o.Id == "approve").ActionKey.Should().Be("review.settle.revise");
    }

    [Test]
    public void Approving_another_action_than_the_stages_own_is_the_persons()
    {
        var s = DesktopCyclePolicy.Initial("""{"title":"t","labels":["tamma:docs"]}""", isChild: false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Implement };
        string Asked(string receipt) => Keys(DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeNeedsApproval, receipt).PendingWait!.Options);
        Asked("""{"status":"blocked","action_key":"commit"}""").Should().Be("approve=git.commit deny");
        Asked("""{"status":"blocked","action_key":"merge"}""").Should().Be("approve deny");
    }

    [Test]
    public void Accepting_the_finished_work_is_an_approval()
    {
        var s = DesktopCyclePolicy.Initial("""{"title":"t"}""", isChild: false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Accept };
        (string?, string) Asked(string receipt)
        {
            var wait = DesktopCyclePolicy.Advance(s, WaitForDesktopStepActivity.OutcomeBlocked, receipt).PendingWait!;
            return (wait.Purpose, Keys(wait.Options));
        }

        Asked("""{"status":"blocked","acceptance":{"criteria":2,"met":2,"unmet":0,"untested":0}}""")
            .Should().Be((WaitPurposes.Approval, "accept=doc.accept.review revise abort"));
        // Nothing was judged, so there is nothing to accept.
        Asked("""{"status":"blocked"}""").Should().Be((WaitPurposes.TechnicalStop, "revise abort"));
    }

    // ── a wait from before the fields ───────────────────────────────────

    [Test]
    public void A_stored_wait_without_a_purpose_still_loads_and_can_be_answered()
    {
        var s = DesktopCyclePolicy.Advance(
            DesktopCyclePolicy.Initial("""{"title":"t"}""", isChild: false, protocolVersion: "v2") with { Stage = DesktopCyclePolicy.Push },
            WaitForDesktopStepActivity.OutcomeNeedsApproval, """{"status":"blocked"}""");
        var stored = JsonSerializer.SerializeToNode(s, DesktopStepMailbox.Json)!;
        var wait = stored.AsObject().Single(p => p.Key.Replace("_", "").Equals("pendingwait", StringComparison.OrdinalIgnoreCase)).Value!.AsObject();
        wait.Remove(wait.Single(p => p.Key.Equals("purpose", StringComparison.OrdinalIgnoreCase)).Key).Should().BeTrue();
        foreach (var option in wait.Single(p => p.Key.Equals("options", StringComparison.OrdinalIgnoreCase)).Value!.AsArray()) option!.AsObject().Remove("action_key");

        var old = stored.Deserialize<DesktopCycleState>(DesktopStepMailbox.Json)!;
        old.PendingWait!.Purpose.Should().BeNull();
        old.PendingWait.Should().BeEquivalentTo(s.PendingWait! with { Purpose = null }, o => o.Excluding(w => w.Options));
        Keys(old.PendingWait.Options).Should().Be("approve skip deny");
        DesktopCyclePolicy.ApplyHumanResponse(old, false, "approve", null).Stage.Should().Be(DesktopCyclePolicy.Push);
    }

    [TestCase("repo.commit", "approve=repo.commit decline")]
    [TestCase("repo.untrack", "approve=repo.untrack decline")]
    [TestCase("git-commit-push", "approve decline")]
    public void The_approval_of_a_repository_flow_names_its_action_and_an_old_one_names_none(string waitKey, string options)
        => Keys(WaitApprovals.Mark(new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "approve", WaitKind = "action_approval", ActionKey = waitKey,
            Options = new[] { new DesktopWaitOption("approve", "Approve"), new DesktopWaitOption("decline", "Decline") },
        })).Should().Be(options);

    // ── flows from the catalog ──────────────────────────────────────────

    private const string Action = """ "human_approval_action": "sample.post" """;

    private static (string Purpose, string Options) Asked(CatalogFlowState s)
    {
        var wait = CatalogFlowPolicy.PendingApprovalOf(s)!;
        return (wait.Purpose, Keys(JsonSerializer.Deserialize<List<DesktopWaitOption>>(wait.OptionsJson, DesktopStepMailbox.Json)));
    }

    [Test]
    public void A_catalog_gate_puts_its_action_on_the_choice_that_approves()
    {
        Asked(Begin(null, "", Gate("ask", Action + """
            , "choices": {"post": "Post it", "skip": "Go on without"}, "routes": {"post": "next", "skip": {"goto": "b"}}
            """), S_("a"), S_("b"))).Should().Be(("approval", "post=sample.post skip"));
        Asked(Begin(null, "", Gate("ask", Action), S_("a"))).Should().Be(("approval", "approve=sample.post decline"));
        Asked(Begin(null, "", Gate("ask_person", """ "choices": {"answer": "Send it", "leave": "Leave it"}, "routes": {"answer": "next", "leave": {"goto": "b"}} """), S_("a"), S_("b")))
            .Should().Be(("question", "answer leave"));
    }

    [Test]
    public void A_catalog_step_that_failed_asks_as_a_stop_and_a_missing_approval_as_one()
    {
        var failed = Asked(Fail(Begin(null, "", S_("a", """ "routes": {"failed": {"ask": {"choices": {"again": "retry", "stop": "escalate"}}}} """), S_("b"))));
        failed.Should().Be(("technical_stop", "again stop"));
        var stage = S_("a", Action + """ , "routes": {"needs_approval": {"ask": {"choices": {"approve": "retry", "stop": "escalate"}}}} """);
        Asked(Send(Answer(Begin(null, "", stage, S_("b")), "approve"), action: ActionOutcome.NeedsApproval))
            .Should().Be(("approval", "approve=sample.post stop"));
    }

    private static string S_(string id, string more = "") => BrainCellRoutesTests.S(id, more);

    // ── on the wire ─────────────────────────────────────────────────────

    [Test]
    public void The_client_gets_both_fields_and_never_an_empty_one()
    {
        InternalAwaitHuman Wait(string? purpose, string? key) => new()
        {
            WaitId = "w1", StageId = "merge", Kind = HumanWaitKind.ActionApproval, ReasonCode = "r", Question = "?", Purpose = purpose, ExpiresAtMs = 0,
            Options = new() { new WaitOption { Id = "approve", Label = "Approve", ActionKey = key }, new WaitOption { Id = "deny", Label = "Deny" } },
        };
        var wire = JsonNode.Parse(BrainCellWire.Serialize(Wait(WaitPurposes.Approval, WaitActions.Merge)))!;
        wire["purpose"]!.GetValue<string>().Should().Be("approval");
        wire["options"]![0]!["action_key"]!.GetValue<string>().Should().Be("forge.pr.merge.default");
        wire["options"]![1]!.AsObject().Should().NotContainKey("action_key");
        BrainCellWire.Serialize(Wait(null, null)).Should().NotContain("purpose").And.NotContain("\"action_key\":\"");
    }
}
