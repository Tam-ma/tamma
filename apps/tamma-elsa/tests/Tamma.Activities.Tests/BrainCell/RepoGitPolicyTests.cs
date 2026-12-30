using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.ElsaServer.BrainCell.RepoGitPolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Outcome routing of <c>git-commit-push</c> and <c>repo-hygiene</c> (contract v1).</summary>
[TestFixture]
public class RepoGitPolicyTests
{
    private static RepoGitState Run(string workflowId, params string[] stepOutcomes)
    {
        var s = Initial(workflowId);
        foreach (var o in stepOutcomes)
            s = Advance(s, new RepoGitReceipt(o));
        return s;
    }

    // ── git-commit-push ────────────────────────────────────────────────

    [Test]
    public void Git_happy_path_walks_every_step_and_ends_pushed()
    {
        var s = Initial(GitCommitPushId);
        var steps = new List<string>();
        foreach (var o in new[] { "staged", "clean", "approved", "committed", "pushed" })
        {
            steps.Add(s.Step);
            s = Advance(s, new RepoGitReceipt(o));
        }
        steps.Should().Equal(Stage, HygieneCheck, Approve, Commit, Push);
        s.Outcome.Should().Be(GitOutcomes.Pushed);
    }

    [TestCase(new[] { "staged", "clean", "approved", "committed", "not-requested" }, GitOutcomes.Committed)]
    [TestCase(new[] { "staged", "gaps-found", "approved", "committed", "pushed" }, GitOutcomes.Pushed)]
    [TestCase(new[] { "nothing-to-commit" }, GitOutcomes.NothingToCommit)]
    [TestCase(new[] { "staged", "secret-staged" }, GitOutcomes.BlockedSecret)]
    [TestCase(new[] { "staged", "secret-tracked" }, GitOutcomes.BlockedSecret)]
    [TestCase(new[] { "staged", "clean", "declined" }, GitOutcomes.Declined)]
    [TestCase(new[] { "staged", "clean", "approved", "committed", "blocked-secret" }, GitOutcomes.BlockedSecret)]
    [TestCase(new[] { "staged", "clean", "approved", "committed", "failed" }, GitOutcomes.Failed)]
    [TestCase(new[] { "staged", "clean", "approved", "failed" }, GitOutcomes.Failed)]
    [TestCase(new[] { "failed" }, GitOutcomes.Failed)]
    [TestCase(new[] { "something-new" }, GitOutcomes.Failed)]
    [TestCase(new[] { "staged", "failed" }, GitOutcomes.Failed)]
    public void Git_routes(string[] outcomes, string expected)
        => Run(GitCommitPushId, outcomes).Outcome.Should().Be(expected);

    [Test]
    public void Git_secret_count_blocks_even_when_the_check_says_clean()
    {
        var s = Advance(Initial(GitCommitPushId), new RepoGitReceipt("staged"));
        s = Advance(s, new RepoGitReceipt("clean", Secret: 1));
        s.Outcome.Should().Be(GitOutcomes.BlockedSecret);
        s.Step.Should().Be(HygieneCheck, "the run never reaches approve, so approval cannot override it");
    }

    [Test]
    public void Approval_only_an_explicit_approve_before_expiry_approves()
    {
        ApprovalOutcome("approve", timedOut: false).Should().Be("approved");
        ApprovalOutcome("approve", timedOut: true).Should().Be("declined");
        ApprovalOutcome("decline", timedOut: false).Should().Be("declined");
        ApprovalOutcome(null, timedOut: false).Should().Be("declined");
    }

    [TestCase(GitOutcomes.Pushed, "GIT.PUSH.SUCCESS")]
    [TestCase(GitOutcomes.Committed, "GIT.COMMIT.SUCCESS")]
    [TestCase(GitOutcomes.Declined, "GIT.COMMIT.DECLINED")]
    [TestCase(GitOutcomes.NothingToCommit, "GIT.COMMIT.SKIPPED")]
    public void Git_event_types(string outcome, string type)
        => EventType(new RepoGitState { WorkflowId = GitCommitPushId, Step = Push, Outcome = outcome }).Should().Be(type);

    [Test]
    public void Git_failure_event_names_the_failing_step()
    {
        EventType(Run(GitCommitPushId, "staged", "clean", "approved", "committed", "failed")).Should().Be("GIT.PUSH.FAILED");
        EventType(Run(GitCommitPushId, "staged", "clean", "approved", "failed")).Should().Be("GIT.COMMIT.FAILED");
    }

    /// <summary>Found at the push, the commit was made; before that, it was not.</summary>
    [Test]
    public void A_secret_blocks_the_push_or_the_commit_and_the_event_says_which()
    {
        EventType(Run(GitCommitPushId, "staged", "clean", "approved", "committed", "blocked-secret")).Should().Be("GIT.PUSH.BLOCKED");
        EventType(Run(GitCommitPushId, "staged", "secret-staged")).Should().Be("GIT.COMMIT.BLOCKED");
        var committing = Run(GitCommitPushId, "staged", "clean", "approved");
        EventType(Advance(committing, new RepoGitReceipt("committed") { Secret = 1 })).Should().Be("GIT.PUSH.BLOCKED");
        EventType(Advance(committing, new RepoGitReceipt("failed") { Secret = 1 })).Should().Be("GIT.COMMIT.BLOCKED");
    }

    [Test]
    public void Hygiene_is_declined_only_by_somebody_who_was_asked()
    {
        EventType(Run(RepoHygieneId, "gaps-found", "nothing-to-propose")).Should().Be("REPO.HYGIENE.NEEDS_YOU");
        EventType(Run(RepoHygieneId, "gaps-found", "proposed", "approved", "skipped")).Should().Be("REPO.HYGIENE.NEEDS_YOU");
        EventType(Run(RepoHygieneId, "gaps-found", "proposed", "declined")).Should().Be("REPO.HYGIENE.DECLINED");
    }

    // ── repo-hygiene ───────────────────────────────────────────────────

    [TestCase(new[] { "clean" }, HygieneOutcomes.Clean)]
    [TestCase(new[] { "gaps-found", "proposed", "approved", "applied" }, HygieneOutcomes.Fixed)]
    [TestCase(new[] { "gaps-found", "nothing-to-propose" }, HygieneOutcomes.NeedsYou)]
    [TestCase(new[] { "gaps-found", "proposed", "declined" }, HygieneOutcomes.NeedsYou)]
    [TestCase(new[] { "gaps-found", "proposed", "approved", "skipped" }, HygieneOutcomes.NeedsYou)]
    [TestCase(new[] { "secret-tracked", "proposed", "approved", "applied" }, HygieneOutcomes.SecretTrackedRotate)]
    [TestCase(new[] { "secret-tracked", "nothing-to-propose" }, HygieneOutcomes.SecretTrackedRotate)]
    [TestCase(new[] { "secret-tracked", "proposed", "declined" }, HygieneOutcomes.SecretTrackedRotate)]
    [TestCase(new[] { "secret-tracked", "proposed", "approved", "skipped" }, HygieneOutcomes.SecretTrackedRotate)]
    [TestCase(new[] { "secret-staged", "nothing-to-propose" }, HygieneOutcomes.NeedsYou)]
    [TestCase(new[] { "secret-staged", "proposed", "approved", "applied" }, HygieneOutcomes.Fixed)]
    [TestCase(new[] { "gaps-found", "proposed", "approved", "failed" }, HygieneOutcomes.Failed)]
    [TestCase(new[] { "failed" }, HygieneOutcomes.Failed)]
    [TestCase(new[] { "bogus" }, HygieneOutcomes.Failed)]
    public void Hygiene_routes(string[] outcomes, string expected)
        => Run(RepoHygieneId, outcomes).Outcome.Should().Be(expected);

    // ── a secret that is already tracked ────────────────────────────────

    private const string ReplaceIt = "A secret was found in the repository and has to be replaced.";

    /// <summary>Every end a run can reach after the check named a tracked secret. A failed run stays failed, and what was found is told beside it.</summary>
    [TestCase("nothing-to-propose", HygieneOutcomes.SecretTrackedRotate, Propose, "REPO.HYGIENE.SECRET_TRACKED")]
    [TestCase("failed", HygieneOutcomes.Failed, Propose, "REPO.HYGIENE.FAILED")]
    [TestCase("a-new-word", HygieneOutcomes.Failed, Propose, "REPO.HYGIENE.FAILED")]
    [TestCase("proposed declined", HygieneOutcomes.SecretTrackedRotate, Approve, "REPO.HYGIENE.SECRET_TRACKED")]
    [TestCase("proposed a-new-word", HygieneOutcomes.Failed, Approve, "REPO.HYGIENE.FAILED")]
    [TestCase("proposed approved applied", HygieneOutcomes.SecretTrackedRotate, Apply, "REPO.HYGIENE.SECRET_TRACKED")]
    [TestCase("proposed approved skipped", HygieneOutcomes.SecretTrackedRotate, Apply, "REPO.HYGIENE.SECRET_TRACKED")]
    [TestCase("proposed approved failed", HygieneOutcomes.Failed, Apply, "REPO.HYGIENE.FAILED")]
    [TestCase("proposed approved a-new-word", HygieneOutcomes.Failed, Apply, "REPO.HYGIENE.FAILED")]
    [TestCase("proposed approved proposal-changed nothing-to-propose", HygieneOutcomes.SecretTrackedRotate, Propose, "REPO.HYGIENE.SECRET_TRACKED")]
    [TestCase("proposed approved proposal-changed failed", HygieneOutcomes.Failed, Propose, "REPO.HYGIENE.FAILED")]
    [TestCase("proposed approved proposal-changed proposed declined", HygieneOutcomes.SecretTrackedRotate, Approve, "REPO.HYGIENE.SECRET_TRACKED")]
    [TestCase("proposed approved proposal-changed proposed approved applied", HygieneOutcomes.SecretTrackedRotate, Apply, "REPO.HYGIENE.SECRET_TRACKED")]
    [TestCase("proposed approved proposal-changed proposed approved failed", HygieneOutcomes.Failed, Apply, "REPO.HYGIENE.FAILED")]
    public void Every_end_after_a_tracked_secret_says_that_it_has_to_be_replaced(string path, string outcome, string endedAt, string eventType)
    {
        var s = Run(RepoHygieneId, path.Split(' ').Prepend("secret-tracked").ToArray());
        (s.Outcome, s.EndedAtStep, EventType(s)).Should().Be((outcome, endedAt, eventType));
        var end = TerminalDirective(s);
        (end.Kind, end.StageId, end.ReasonCode).Should().Be((DesktopDirectiveKinds.Escalate, endedAt, outcome));
        end.Message.Should().Be($"{outcome}. {ReplaceIt}");
    }

    /// <summary>All words at all steps, so that an end that is added later is held to the same rule.</summary>
    [Test]
    public void No_way_through_the_flow_loses_a_tracked_secret()
    {
        string[] words =
        {
            "clean", "gaps-found", "secret-staged", "secret-tracked", "proposed", "nothing-to-propose", "approved", "declined",
            "applied", "skipped", "proposal-changed", "failed", "a-new-word",
        };
        var ends = 0;
        void Walk(RepoGitState s, string path, int left)
        {
            if (s.IsTerminal)
            {
                ends++;
                var end = TerminalDirective(s);
                end.Kind.Should().Be(DesktopDirectiveKinds.Escalate, path);
                end.Message.Should().EndWith(ReplaceIt, path);
                return;
            }
            if (left == 0) return;
            foreach (var word in words) Walk(Advance(s, new RepoGitReceipt(word)), $"{path} {word}", left - 1);
        }
        Walk(Run(RepoHygieneId, "secret-tracked"), "secret-tracked", 6);
        ends.Should().BeGreaterThan(50);
    }

    [TestCase("secret-staged")]
    [TestCase("secret-tracked")]
    public void A_check_that_does_not_count_says_it_too(string outcome)
    {
        var end = TerminalDirective(Advance(Initial(RepoHygieneId), new RepoGitReceipt(outcome) { CheckCounts = false }));
        (end.Kind, end.ReasonCode, end.Message).Should()
            .Be((DesktopDirectiveKinds.Escalate, HygieneOutcomes.SecretTrackedRotate, $"{HygieneOutcomes.SecretTrackedRotate}. {ReplaceIt}"));
    }

    [TestCase(RepoHygieneId, "failed", DesktopDirectiveKinds.Escalate, "failed")]
    [TestCase(RepoHygieneId, "clean", DesktopDirectiveKinds.Complete, null)]
    [TestCase(RepoHygieneId, "gaps-found failed", DesktopDirectiveKinds.Escalate, "failed")]
    [TestCase(RepoHygieneId, "gaps-found proposed declined", DesktopDirectiveKinds.NotDelivered, "needs-you")]
    [TestCase(RepoHygieneId, "gaps-found proposed approved applied", DesktopDirectiveKinds.Complete, null)]
    [TestCase(RepoHygieneId, "secret-staged proposed approved failed", DesktopDirectiveKinds.Escalate, "failed")]
    [TestCase(GitCommitPushId, "staged secret-tracked", DesktopDirectiveKinds.Escalate, "blocked-secret")]
    [TestCase(GitCommitPushId, "staged failed", DesktopDirectiveKinds.Escalate, "failed")]
    public void An_end_without_a_tracked_secret_reads_as_before(string flow, string path, string kind, string? message)
    {
        var end = TerminalDirective(Run(flow, path.Split(' ')));
        (end.Kind, end.Message).Should().Be((kind, message));
    }

    /// <summary>A run saved by an earlier build: the same fields, the same routes.</summary>
    [TestCase(true, "approved applied", HygieneOutcomes.SecretTrackedRotate)]
    [TestCase(true, "approved failed", HygieneOutcomes.Failed)]
    [TestCase(false, "approved applied", HygieneOutcomes.Fixed)]
    [TestCase(false, "declined", HygieneOutcomes.NeedsYou)]
    public void A_saved_run_goes_on(bool tracked, string path, string outcome)
    {
        var s = Deserialize($$"""
            {"WorkflowId":"repo-hygiene","Step":"approve","ProtocolVersion":"v2","Outcome":null,"EndedAtStep":null,"PushOnly":false,
             "SecretTracked":{{(tracked ? "true" : "false")}},"Secret":1,"Generated":0,"Local":0,"RulesAdded":0,"FilesUntracked":0,"IsTerminal":false}
            """);
        foreach (var word in path.Split(' ')) s = Advance(s, new RepoGitReceipt(word));
        s.Outcome.Should().Be(outcome);
        (TerminalDirective(s).Message?.EndsWith(ReplaceIt, StringComparison.Ordinal) ?? false).Should().Be(tracked);
    }

    [TestCase(HygieneOutcomes.Fixed, "REPO.HYGIENE.APPLIED")]
    [TestCase(HygieneOutcomes.Clean, "REPO.HYGIENE.CLEAN")]
    [TestCase(HygieneOutcomes.SecretTrackedRotate, "REPO.HYGIENE.SECRET_TRACKED")]
    public void Hygiene_event_types(string outcome, string type)
        => EventType(new RepoGitState { WorkflowId = RepoHygieneId, Step = Apply, Outcome = outcome }).Should().Be(type);

    // ── receipts, directives, events ───────────────────────────────────

    [Test]
    public void ReadReceipt_reads_outcome_and_counts_and_fails_closed()
    {
        var r = ReadReceipt("{\"status\":\"blocked\",\"outcome\":\"secret-staged\",\"counts\":{\"secret\":1,\"generated\":0,\"local\":2},\"rules_added\":3,\"files_untracked\":4}");
        r.Should().Be(new RepoGitReceipt("secret-staged", 1, 0, 2, 3, 4));

        ReadReceipt(null).Outcome.Should().Be("failed");
        ReadReceipt("not json").Outcome.Should().Be("failed");
        ReadReceipt("{\"status\":\"succeeded\"}").Outcome.Should().Be("failed");
        ReadReceipt("{\"status\":\"failed\",\"outcome\":\"staged\"}").Outcome.Should().Be("failed");
    }

    [TestCase(ReceiptStatus.Blocked)]
    [TestCase(ReceiptStatus.NeedsRevision)]
    public void Unsuccessful_hygiene_receipt_cannot_request_approval(ReceiptStatus status)
    {
        var check = Advance(Initial(GitCommitPushId), new RepoGitReceipt("staged"));
        var json = ReceiptJsonFor(HygieneCheck, new StepReceipt { Status = status, Outcome = "clean" });

        Advance(check, ReadReceipt(json)).Outcome.Should().Be(GitOutcomes.Failed);
    }

    [Test]
    public void Repo_receipt_forwards_only_step_outcomes_and_allowlisted_counts()
    {
        const string path = "workspace/.env";
        var json = ReceiptJsonFor(HygieneCheck, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Outcome = path,
            ActionKey = path,
            Notes = path,
            Counts = new() { [path] = 1, ["secret"] = 1, ["local"] = -1 },
            Documents = new() { new() { Kind = default, Summary = path, Sha256 = path, ByteLen = 1 } },
        });

        json.Should().NotContain(path);
        ReadReceipt(json).Should().Be(new RepoGitReceipt("failed", Secret: 1));
    }

    /// <summary>A success whose fixed words say otherwise is none here either. A step may name its own outcome, where the contract has it.</summary>
    [TestCase(Stage, "staged", "step.failed", "failed")]
    [TestCase(Stage, "staged", "nothing-to-commit; failed", "failed")]
    [TestCase(HygieneCheck, "clean", "secret-tracked", "failed")]
    [TestCase(HygieneCheck, "clean", "gaps-found", "failed")]
    [TestCase(Propose, "proposed", "hygiene_action.unsupported", "failed")]
    [TestCase(Apply, "applied", "skipped", "failed")]
    [TestCase(Apply, "skipped", "skipped; step.failed", "failed")]
    [TestCase(Commit, "committed", "cancelled", "failed")]
    [TestCase(Push, "pushed", "git_action.a_new_word", "failed")]
    [TestCase(Push, "pushed", "governance.denied", "failed")]
    [TestCase(HygieneCheck, "gaps-found", "gaps-found", "gaps-found")]
    [TestCase(Apply, "skipped", "skipped", "skipped")]
    [TestCase(HygieneCheck, "secret-staged", "secret-staged", "secret-staged")]
    [TestCase(Push, "blocked-secret", "blocked-secret", "blocked-secret")]
    [TestCase(Push, "pushed", "pushed", "pushed")]
    [TestCase(Stage, "nothing-to-commit", "nothing-to-commit", "nothing-to-commit")]
    [TestCase(Commit, "committed", "All of it is in.", "committed")]
    public void A_success_that_its_own_words_deny_is_none(string step, string outcome, string notes, string expected)
        => ReadReceipt(ReceiptJsonFor(step, new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = outcome, Notes = notes })).Outcome.Should().Be(expected);

    private const string OwnOutcome = "its own outcome";

    /// <summary>What the check found and whether the check counts are two facts. Without the second, repo-hygiene proposes nothing and says what was found.</summary>
    [TestCase(ReceiptStatus.Succeeded, null, null, true)]
    [TestCase(ReceiptStatus.Blocked, null, null, true)]
    [TestCase(ReceiptStatus.Succeeded, OwnOutcome, null, true)]
    [TestCase(ReceiptStatus.Blocked, OwnOutcome, ActionOutcome.Done, true)]
    [TestCase(ReceiptStatus.Succeeded, "step.failed", null, false)]
    [TestCase(ReceiptStatus.Blocked, "step.failed", null, false)]
    [TestCase(ReceiptStatus.Succeeded, OwnOutcome + "; step.failed", null, false)]
    [TestCase(ReceiptStatus.Succeeded, "hygiene_action.a_new_word", null, false)]
    [TestCase(ReceiptStatus.Succeeded, null, ActionOutcome.Denied, false)]
    [TestCase(ReceiptStatus.Blocked, null, ActionOutcome.NeedsApproval, false)]
    [TestCase(ReceiptStatus.Failed, null, null, false)]
    [TestCase(ReceiptStatus.NeedsRevision, null, null, false)]
    public void A_secret_and_whether_the_check_counts_are_two_facts(ReceiptStatus status, string? notes, ActionOutcome? action, bool counts)
    {
        foreach (var outcome in new[] { "secret-staged", "secret-tracked" })
        {
            var receipt = ReadReceipt(ReceiptJsonFor(HygieneCheck, new StepReceipt
            {
                Status = status, Outcome = outcome, Notes = notes?.Replace(OwnOutcome, outcome), ActionOutcome = action, Counts = new() { ["secret"] = 1 },
            }));
            receipt.Should().Be(new RepoGitReceipt(outcome, Secret: 1) { CheckCounts = counts });

            Advance(Run(GitCommitPushId, "staged"), receipt).Outcome.Should().Be(GitOutcomes.BlockedSecret, "nothing is delivered either way");

            var hygiene = Advance(Initial(RepoHygieneId), receipt);
            (hygiene.Step, hygiene.Outcome).Should().Be(counts ? (Propose, null) : (HygieneCheck, HygieneOutcomes.SecretTrackedRotate));
            hygiene.Secret.Should().Be(1);
            if (counts) continue;
            (TerminalDirective(hygiene).Kind, EventType(hygiene)).Should().Be((DesktopDirectiveKinds.Escalate, "REPO.HYGIENE.SECRET_TRACKED"));
        }
    }

    /// <summary>Only what a step may report as its outcome can be allowed for it, and each has its reason.</summary>
    [Test]
    public void The_words_a_step_may_name_beside_a_success_are_its_own_outcomes()
    {
        DesktopResultWords.AllowedInStep.Keys.Should().BeEquivalentTo(new[] { (HygieneCheck, "gaps-found"), (Apply, "skipped") });
        foreach (var ((step, word), reason) in DesktopResultWords.AllowedInStep)
        {
            reason.Should().NotBeNullOrWhiteSpace();
            DesktopResultWords.DenySuccess(word).Should().BeTrue("elsewhere it refuses the success");
            ReadReceipt(ReceiptJsonFor(step, new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = word })).Outcome.Should().Be(word);
        }
    }

    [TestCase(Commit, "failed")]
    [TestCase(Push, "pushed")]
    public void Checkout_secret_report_blocks_after_approval(string step, string outcome)
    {
        var state = Run(GitCommitPushId, "staged", "clean", "approved");
        if (step == Push)
            state = Advance(state, new RepoGitReceipt("committed"));

        var json = ReceiptJsonFor(step, new StepReceipt
        {
            Status = step == Commit ? ReceiptStatus.Failed : ReceiptStatus.Succeeded,
            Outcome = outcome,
            Counts = new() { ["secret"] = 1 },
        });

        Advance(state, ReadReceipt(json)).Outcome.Should().Be(GitOutcomes.BlockedSecret);
    }

    [TestCase(GitOutcomes.Pushed, DesktopDirectiveKinds.Complete)]
    [TestCase(GitOutcomes.NothingToCommit, DesktopDirectiveKinds.Complete)]
    [TestCase(GitOutcomes.Declined, DesktopDirectiveKinds.NotDelivered)]
    [TestCase(GitOutcomes.BlockedSecret, DesktopDirectiveKinds.Escalate)]
    [TestCase(GitOutcomes.Failed, DesktopDirectiveKinds.Escalate)]
    [TestCase(HygieneOutcomes.Fixed, DesktopDirectiveKinds.Complete)]
    [TestCase(HygieneOutcomes.NeedsYou, DesktopDirectiveKinds.NotDelivered)]
    [TestCase(HygieneOutcomes.SecretTrackedRotate, DesktopDirectiveKinds.Escalate)]
    public void Terminal_directive_kind(string outcome, string kind)
        => TerminalDirective(new RepoGitState { WorkflowId = GitCommitPushId, Step = Push, Outcome = outcome })
            .Kind.Should().Be(kind);

    [Test]
    public void Steps_are_git_actions_and_approve_is_not_a_client_step()
    {
        var s = Initial(GitCommitPushId);
        StepFor(s).ExactCalls.Should().ContainSingle().Which.Should().Be(new ExactCall.GitAction(Stage));
        StepJsonFor(s with { Step = Approve }).Should().BeNull();
    }

    [Test]
    public void Event_data_holds_ids_outcome_and_counts_only()
    {
        var s = Run(GitCommitPushId, "staged") with { Secret = 1, Local = 2 };
        s = Advance(s, new RepoGitReceipt("secret-staged"));
        EventData(s, "run-1").Keys.Should().BeEquivalentTo(
            "workflowId", "runId", "outcome", "stepId", "counts", "rulesAdded", "filesUntracked");
    }
}
