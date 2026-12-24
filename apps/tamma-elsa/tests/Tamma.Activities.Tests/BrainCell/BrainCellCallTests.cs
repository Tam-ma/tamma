using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Types;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Calls the client runs without a model (<c>call</c>, <c>after</c>), engine 9.</summary>
[TestFixture]
public class BrainCellCallTests
{
    // ── small made-up stages ────────────────────────────────────────────

    /// <summary>A bookkeeping stage with a call; <paramref name="call"/> is the JSON of its fields.</summary>
    internal static string Call(string id, string call, string fields = "")
        => S(id, $"\"call\": {{{call}}}{(fields.Length > 0 ? "," + fields : "")}", "bookkeeping");

    internal static string Git(string id, string key, string fields = "") => Call(id, $"\"type\": \"git_action\", \"key\": \"{key}\"", fields);

    /// <summary>A work stage; <paramref name="after"/> is the JSON of the calls in its list.</summary>
    internal static string After(string id, string after, string fields = "") => S(id, $"\"after\": [{after}]{(fields.Length > 0 ? "," + fields : "")}");

    private const string Commit = """{"type": "git_action", "key": "commit"}""";
    private const string Push = """{"type": "git_action", "key": "push"}""";
    private const string Checks = """{"type": "verify_gate", "checks": ["tests", "lint"]}""";
    private const string Probe = """{"type": "project_probe", "key": "git_status"}""";
    private const string Undo = """ "only_on_fail": true """;

    private static CatalogFlowState Done(CatalogFlowState s, ActionOutcome? outcome = ActionOutcome.Done, ReceiptStatus status = ReceiptStatus.Succeeded)
        => Send(s, status, action: outcome, role: null);

    /// <summary>The model's turn succeeded unless told otherwise, and the calls after it ended like this.</summary>
    private static CatalogFlowState Ran(CatalogFlowState s, string[]? calls, ReceiptStatus status = ReceiptStatus.Succeeded, bool? tests = null, bool? lint = null, ActionOutcome? action = null)
    {
        var receipt = CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt
        {
            Status = status, ExecutedRole = BrainRole.Developer, TestsPassed = tests, LintPassed = lint, ActionOutcome = action,
            Calls = calls?.Select((c, i) => new StepReceiptCall { Id = $"call-{i}", Status = c }).ToList(),
        });
        return Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeForReceipt(receipt), receipt));
    }

    private static string[] Offered(CatalogFlowState s)
        => JsonNode.Parse(CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson)!.AsArray().Select(o => o!["id"]!.GetValue<string>()).ToArray();

    // ── the closed list ─────────────────────────────────────────────────

    [TestCase("git_action", "commit")]
    [TestCase("git_action", "push")]
    [TestCase("git_action", "open_pull_request")]
    [TestCase("git_action", "merge")]
    [TestCase("git_action", "stage")]
    [TestCase("git_action", "hygiene-check")]
    [TestCase("git_action", "propose")]
    [TestCase("git_action", "apply")]
    [TestCase("git_action", "git-commit-push.commit")]
    [TestCase("git_action", "git-commit-push.push")]
    [TestCase("tracker_action", "triage.mark")]
    [TestCase("tracker_action", "split.create")]
    [TestCase("tracker_action", "triage.unmark")]
    [TestCase("hygiene_action", "scan")]
    [TestCase("hygiene_action", "propose")]
    [TestCase("hygiene_action", "apply")]
    [TestCase("project_probe", "git_status")]
    [TestCase("project_probe", "git_remote")]
    [TestCase("project_probe", "project_type")]
    [TestCase("project_probe", "agent_instructions")]
    [TestCase("project_probe", "check_discovery")]
    [TestCase("project_probe", "hygiene_scan")]
    public void Every_key_of_the_closed_list_becomes_the_call_the_client_knows(string type, string key)
    {
        var stage = Call("a", $"\"type\": \"{type}\", \"key\": \"{key}\"");
        Accepted("", stage);
        var step = CatalogFlowPolicy.StepFor(Begin(null, "", stage));
        ExactCall expected = type switch
        {
            "git_action" => new ExactCall.GitAction(key),
            "tracker_action" => new ExactCall.TrackerAction(key),
            "hygiene_action" => new ExactCall.HygieneAction(JsonSerializer.Deserialize<HygieneOp>($"\"{key}\"")),
            _ => new ExactCall.ProjectProbe(new[] { JsonSerializer.Deserialize<ProjectProbeKind>($"\"{key}\"") }),
        };
        ExactCall.SameAs(step.ExactCalls.Should().ContainSingle().Subject, expected).Should().BeTrue();
        step.AfterCalls.Should().BeNull();
        Ended(Done(Begin(null, "", stage)), DesktopDirectiveKinds.Complete, null);
    }

    [Test]
    public void The_list_covers_every_git_action_a_coded_flow_sends()
    {
        var sent = new[] { "commit", "push", "open_pull_request", "merge", "stage", "hygiene-check", "propose", "apply", "git-commit-push.commit", "git-commit-push.push" };
        // Only a catalog flow merges on the code host or deletes branches.
        CatalogCalls.KeysOf("git_action").Should().BeEquivalentTo(sent.Concat(new[] { "merge_pull_request", "git.branch.delete.local" }));
        CatalogCalls.KeysOf("forge_action").Should().BeEquivalentTo("forge.pr.comment", "forge.pr.review.comment");
        CatalogCalls.KeysOf("tracker_action").Should().BeEquivalentTo("triage.mark", "labels.write", "split.create", "triage.unmark", "file_issue",
            "tracker.issue.create", "tracker.issue.comment", "tracker.issue.label", "tracker.doc.publish", "forge.pr.comment", "forge.pr.review.comment",
            "git.branch.delete.local", "git.release.publish", "forge.pr.checks.wait", "preview.teardown", "local_flow.run", "worktree.create", "worktree.remove.clean");
        CatalogCalls.KeysOf("git_action").Where(k => new CatalogCall { Type = "git_action", Key = k }.Delivers)
            .Should().BeEquivalentTo("push", "open_pull_request", "merge", "merge_pull_request", "git-commit-push.push");
    }

    [TestCase(""" "type": "shell", "key": "run" """, "is not a call type")]
    [TestCase(""" "type": "provider_turn", "key": "x" """, "is not a call type")]
    [TestCase(""" "type": "git_action", "key": "force_push" """, "is not in the activity catalog")]
    [TestCase(""" "type": "git_action", "key": "labels.write" """, "is not in the activity catalog")]
    [TestCase(""" "type": "git_action" """, "is not in the activity catalog")]
    [TestCase(""" "type": "git_action", "key": "commit", "checks": ["tests"] """, "checks is only for verify_gate")]
    [TestCase(""" "type": "verify_gate", "key": "tests", "checks": ["tests"] """, "verify_gate has checks, not a key")]
    [TestCase(""" "type": "verify_gate" """, "checks lists")]
    [TestCase(""" "type": "verify_gate", "checks": [] """, "checks lists")]
    [TestCase(""" "type": "verify_gate", "checks": ["tests", "tests"] """, "checks lists")]
    [TestCase(""" "type": "verify_gate", "checks": ["mood"] """, "checks lists")]
    [TestCase(""" "type": "git_action", "key": "commit", "message": "x" """, "JSON is invalid")]
    [TestCase(""" "type": "git_action", "key": "commit", "params": {"base_ref": "main"} """, "has no param")]
    [TestCase(""" "type": "git_action", "key": "open_pull_request", "params": {"title": "x"} """, "has no param")]
    [TestCase(""" "type": "git_action", "key": "open_pull_request", "params": {"base_ref": 1} """, "param 'base_ref'")]
    [TestCase(""" "type": "git_action", "key": "open_pull_request", "params": {"base_ref": "--force"} """, "param 'base_ref'")]
    [TestCase(""" "type": "git_action", "key": "open_pull_request", "params": {"base_ref": "a..b"} """, "param 'base_ref'")]
    [TestCase(""" "type": "git_action", "key": "open_pull_request", "params": {"base_ref": {"fill": "{input.mode}"}} """, "takes no fill")]
    [TestCase(""" "type": "git_action", "key": "open_pull_request", "params": {"allow_detached": "yes"} """, "param 'allow_detached'")]
    [TestCase(""" "type": "tracker_action", "key": "labels.write" """, "needs param 'labels'")]
    [TestCase(""" "type": "tracker_action", "key": "labels.write", "params": {"labels": []} """, "param 'labels'")]
    [TestCase(""" "type": "tracker_action", "key": "labels.write", "params": {"labels": ["wip"]} """, "param 'labels'")]
    [TestCase(""" "type": "tracker_action", "key": "labels.write", "params": {"labels": "tamma:auto"} """, "param 'labels'")]
    [TestCase(""" "type": "tracker_action", "key": "labels.write", "params": {"labels": ["tamma:triaging"]} """, "param 'labels'")]
    public void A_call_outside_the_list_or_its_schema_is_refused(string call, string because)
        => Refused(because, """ "inputs": {"mode": ["short", "full"]} """, Call("a", call));

    [Test]
    public void Params_reach_the_client_in_the_field_it_knows()
    {
        ExactCall Sent(string call) => CatalogFlowPolicy.StepFor(Begin(null, "", Call("a", call))).ExactCalls.Single();
        Sent(""" "type": "git_action", "key": "open_pull_request", "params": {"base_ref": "main", "allow_detached": true} """)
            .Should().Be(new ExactCall.GitAction("open_pull_request", "main", true));
        BrainCellWire.Serialize(Sent(""" "type": "tracker_action", "key": "labels.write", "params": {"labels": ["tamma:auto", "tamma:bug"]} """.Replace("tamma:bug", TriageLabels.Split)))
            .Should().Be($$$"""{"type":"tracker_action","action":"labels.write","params":{"labels":["tamma:auto","{{{TriageLabels.Split}}}"]}}""");
        BrainCellWire.Serialize(Sent(""" "type": "verify_gate", "checks": ["tests", "build"] """))
            .Should().Be("""{"type":"verify_gate","gate_id":"a","required_checks":["tests","build"]}""");
    }

    [Test]
    public void Only_a_bookkeeping_stage_has_a_call_and_only_a_work_stage_has_after()
    {
        var call = $"\"call\": {Commit}";
        Refused("call is only allowed on a bookkeeping stage", "", S("a", call));
        Refused("call is only allowed on a bookkeeping stage", "", Gate("a", call));
        Refused("either call or action_key", "", S("a", call + """, "action_key": "close" """, "bookkeeping"));
        foreach (var kind in new[] { "bookkeeping", "gate", "review_vote" }) Refused("after is only allowed on a work stage", "", S("a", $"\"after\": [{Commit}]", kind));
        Refused("after has 1 to 4 calls", "", After("a", ""));
        Refused("after has 1 to 4 calls", "", After("a", string.Join(",", Enumerable.Repeat(Probe, 5))));
        Accepted("", After("a", $"{Checks},{Commit},{Probe},{Push}"));
        Refused("after cannot be used with for_each", "", S("l"), BrainCellForEachTests.Each("e", "l", $"\"after\": [{Commit}]"));
        Refused("cannot be used with sub_flow", "", SampleSubFlows.Sub("a", "sample-child", $"{call}, {SampleSubFlows.Plain}"));
        Refused("cannot be used with sub_flow", "", SampleSubFlows.Sub("a", "sample-child", $"\"after\": [{Commit}], {SampleSubFlows.Plain}"));
    }

    // ── call: how it ends ───────────────────────────────────────────────

    [Test]
    public void Only_done_counts_and_a_call_that_may_have_happened_never_runs_again_by_itself()
    {
        CatalogFlowState At() => Begin(null, "", Git("a", "commit", """ "max_retries": 3 """), S("b"));
        CatalogFlowPolicy.StepFor(At()).MaxRetries.Should().Be(0, "the client must not repeat it either");
        Done(At()).CurrentStageId.Should().Be("b");
        Ended(Done(At(), null), DesktopDirectiveKinds.Escalate, "missing_action_done");
        Ended(Done(At(), null, ReceiptStatus.Failed), DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(Done(At(), ActionOutcome.Done, ReceiptStatus.Failed), DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(Stored(CatalogFlowPolicy.Advance(At(), WaitForDesktopStepActivity.OutcomeSucceeded, "not json")), DesktopDirectiveKinds.Escalate, "invalid_receipt");
        Ended(Done(At(), null, ReceiptStatus.NeedsRevision), DesktopDirectiveKinds.Escalate, "missing_action_done");
        Ended(Done(At(), ActionOutcome.Denied), DesktopDirectiveKinds.Escalate, "blocked");
    }

    [Test]
    public void A_call_that_only_reads_may_be_retried()
    {
        var s = Begin(null, "", Call("a", """ "type": "project_probe", "key": "git_status" """, """ "max_retries": 1 """));
        CatalogFlowPolicy.StepFor(s).MaxRetries.Should().Be(1);
        s = Done(s, null, ReceiptStatus.Failed);
        s.IsTerminal.Should().BeFalse();
        Ended(Done(s, null), DesktopDirectiveKinds.Escalate, "missing_action_done");
    }

    [Test]
    public void A_call_that_needs_approval_asks_and_then_runs_once_more()
    {
        var asked = Done(Begin(null, "", Git("a", "commit"), S("b")), ActionOutcome.NeedsApproval);
        CatalogFlowPolicy.PendingApprovalOf(asked)!.ActionKey.Should().Be("commit");
        Offered(asked).Should().Equal("approve", "deny");
        var again = Answer(asked, "approve");
        again.CurrentStageId.Should().Be("a");
        Done(again).CurrentStageId.Should().Be("b");
        Ended(Answer(asked, "deny"), DesktopDirectiveKinds.NotDelivered, "approval_declined");
    }

    [Test]
    public void A_check_that_did_not_pass_is_a_revision()
    {
        var s = Begin(null, "", Call("a", """ "type": "verify_gate", "checks": ["tests"] """, """ "routes": {"revise": {"goto": "c"}} """), S("b"), S("c"));
        CatalogFlowState Checked(bool? tests, ActionOutcome? done) => Stored(CatalogFlowPolicy.Advance(s, WaitForDesktopStepActivity.OutcomeSucceeded,
            CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = tests, ActionOutcome = done })));
        Checked(true, ActionOutcome.Done).CurrentStageId.Should().Be("b");
        Checked(false, ActionOutcome.Done).CurrentStageId.Should().Be("c");
        Checked(false, null).CurrentStageId.Should().Be("c");
        Ended(Checked(null, ActionOutcome.Done), DesktopDirectiveKinds.Escalate, "missing_tests_passed");
        Ended(Checked(true, null), DesktopDirectiveKinds.Escalate, "missing_action_done");
    }

    [Test]
    public void A_call_that_asks_for_revision_did_nothing_and_takes_its_revise_route()
    {
        CatalogFlowState At() => Begin(null, "", Git("a", "push", """ "routes": {"revise": {"goto": "c"}, "failed": {"goto": "d"}} """), S("b"), S("c"), S("d"));
        Done(At(), null, ReceiptStatus.NeedsRevision).CurrentStageId.Should().Be("c");
        Done(At(), null).CurrentStageId.Should().Be("d", "it did not say that it was done");
        Done(At(), null, ReceiptStatus.Failed).CurrentStageId.Should().Be("d");
        Ended(Done(At(), ActionOutcome.Denied, ReceiptStatus.NeedsRevision), DesktopDirectiveKinds.NotDelivered, "approval_declined");
    }

    // ── a refused push, pull request or merge ───────────────────────────

    [TestCase("push")]
    [TestCase("open_pull_request")]
    [TestCase("merge")]
    [TestCase("merge_pull_request")]
    [TestCase("git-commit-push.push")]
    public void A_refused_delivery_ends_as_not_delivered(string key)
    {
        var s = Begin(null, "", Git("a", key), S("local"));
        Ended(Done(s, ActionOutcome.Denied), DesktopDirectiveKinds.NotDelivered, "approval_declined");
        Ended(Answer(Done(s, ActionOutcome.NeedsApproval), "deny"), DesktopDirectiveKinds.NotDelivered, "approval_declined");

        var guarded = Begin(null, "", Git("a", key, """ "human_approval_action": "ship" """), S("local"));
        Ended(Answer(guarded, "decline"), DesktopDirectiveKinds.NotDelivered, "approval_declined");
    }

    [Test]
    public void After_its_undo_a_refused_delivery_is_still_not_delivered()
    {
        CatalogFlowState Refuse(string key, string routes) => Done(Begin(null, "", Git("a", key, routes), S("u", Undo)), ActionOutcome.Denied);
        var undoing = Refuse("push", """ "routes": {"denied": {"goto": "u"}} """);
        undoing.CurrentStageId.Should().Be("u");
        Ended(Send(undoing), DesktopDirectiveKinds.NotDelivered, "approval_declined");
        Ended(Fail(undoing), DesktopDirectiveKinds.NotDelivered, CatalogFlowPolicy.ReasonUndoFailed);
        Ended(Send(Refuse("commit", """ "routes": {"denied": {"goto": "u"}} """)), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonFailedAndUndone);
    }

    [Test]
    public void A_refused_delivery_never_leads_to_another_step()
    {
        const string because = "may only go to an only_on_fail stage";
        foreach (var route in new[] { "\"next\"", """{"goto": "local"}""", "\"ask\"", "\"escalate\"", "\"halt\"", """{"end": "kept"}""" })
        {
            Refused(because, """ "outcomes": {"kept": "escalate"} """, Git("a", "push", $"\"routes\": {{\"denied\": {route}}}"), Git("local", "merge"));
            Refused(because, """ "outcomes": {"kept": "escalate"} """, After("a", Push, $"\"routes\": {{\"denied\": {route}}}"), Git("local", "merge"));
        }
        const string onward = "must not lead to another step";
        Refused(onward, "", Git("a", "push", """ "routes": {"needs_approval": {"goto": "local"}} """), Git("local", "merge"));
        Refused(onward, "", Git("a", "push", """ "routes": {"needs_approval": {"ask": {"choices": {"yes": "retry", "no": {"goto": "local"}}}}} """), Git("local", "merge"));
        Refused(onward, "", Git("a", "push", """ "human_approval_action": "ship", "routes": {"timed_out": {"goto": "local"}} """), Git("local", "merge"));
        Accepted("", Git("a", "push", """ "routes": {"needs_approval": {"ask": {"choices": {"yes": "retry", "no": "escalate"}}}} """), Git("b", "merge"));
        Accepted("", Git("a", "commit", """ "routes": {"denied": {"goto": "b"}} """), S("b"));
    }

    [Test]
    public void A_delivery_is_not_part_of_an_undo_or_a_finally_stage()
    {
        const string because = "cannot be on an only_on_fail or finally stage";
        Refused(because, "", S("a", """ "on_fail": {"goto": "u"} """), Git("u", "merge", Undo));
        Refused(because, "", S("a"), Git("f", "push", """ "finally": true """));
        Refused(because, "", S("a"), After("f", Push, """ "finally": true """));
        Accepted("", S("a", """ "on_fail": {"goto": "u"} """), Git("u", "commit", Undo));
    }

    // ── after ───────────────────────────────────────────────────────────

    [Test]
    public void The_calls_come_after_the_turn_and_all_must_be_done()
    {
        var s = Begin(null, "", After("a", $"{Checks},{Commit}", """ "max_retries": 2 """), S("b"));
        var step = CatalogFlowPolicy.StepFor(s);
        step.ExactCalls.Select(c => c.GetType()).Should().Equal(typeof(ExactCall.ProviderTurn), typeof(ExactCall.VerifyGate), typeof(ExactCall.GitAction));
        (step.AfterCalls, step.MaxRetries).Should().Be((2, (byte)0));
        Ran(s, new[] { "done", "done" }, tests: true, lint: true).CurrentStageId.Should().Be("b");
        Ended(Ran(s, new[] { "done", "done" }), DesktopDirectiveKinds.Escalate, "missing_tests_passed");
        CatalogFlowPolicy.StepFor(Begin(null, "", After("a", Checks, """ "max_retries": 2 """))).MaxRetries.Should().Be(2);
    }

    [TestCase("failed")]
    [TestCase("skipped")]
    [TestCase("unknown")]
    [TestCase("needs_approval")]
    [TestCase("denied")]
    public void One_call_that_is_not_done_means_the_stage_did_not_succeed_and_a_done_one_is_not_repeated(string second)
    {
        var s = Begin(null, "", After("a", $"{Commit},{{\"type\": \"git_action\", \"key\": \"apply\"}}", """ "max_retries": 3, "routes": {"failed": {"goto": "u"}} """), S("b"), S("u", Undo));
        var after = Ran(s, new[] { "done", second });
        after.CurrentStageId.Should().Be("u");
        after.FailedReasonCode.Should().Be(CatalogFlowPolicy.ReasonCallsIncomplete);
        after.CalledStages.Should().Equal("a");
    }

    [Test]
    public void A_stage_whose_calls_changed_nothing_may_be_retried()
    {
        var s = Begin(null, "", After("a", $"{Checks},{Commit}", """ "max_retries": 1 """), S("b"));
        foreach (var again in new[]
                 {
                     Ran(s, new[] { "skipped", "skipped" }, ReceiptStatus.Failed),
                     Ran(s, new[] { "failed", "skipped" }, tests: false, lint: true),
                     Ran(s, new[] { "done", "failed" }, tests: true, lint: true),
                 })
        {
            (again.CurrentStageId, again.IsTerminal, again.CalledStages).Should().Be(("a", false, null));
        }
        Ended(Ran(s, new[] { "done", "unknown" }, tests: true, lint: true), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonCallsIncomplete);
    }

    [Test]
    public void A_failed_check_before_any_change_is_a_revision()
    {
        var s = Begin(null, "", After("a", $"{Checks},{Commit}", """ "routes": {"revise": {"goto": "c"}} """), S("b"), S("c"));
        Ran(s, new[] { "failed", "skipped" }, tests: false, lint: true).CurrentStageId.Should().Be("c");
        Ran(s, new[] { "failed", "skipped" }).CurrentStageId.Should().Be("c");
        Ended(Ran(s, new[] { "failed", "done" }, tests: false, lint: true), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonCallsIncomplete);
    }

    [Test]
    public void A_receipt_without_its_calls_never_succeeds_and_may_have_changed_something()
    {
        var s = Begin(null, "", After("a", Commit, """ "max_retries": 3 """));
        var missing = Ran(s, null);
        Ended(missing, DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonCallsMissing);
        missing.CalledStages.Should().Equal("a");
        Ended(Ran(s, null, ReceiptStatus.Failed), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonCallsMissing);
        var probe = Begin(null, "", After("a", Probe, """ "max_retries": 1 """));
        Ran(probe, null).IsTerminal.Should().BeFalse("nothing in it changes anything");
    }

    [Test]
    public void Once_a_call_happened_only_a_person_starts_another_attempt()
    {
        var s = Begin(null, "", After("a", Commit, """ "max_retries": 3, "routes": {"failed": "ask"} """), S("b"));
        var asked = Ran(s, new[] { "unknown" });
        Offered(asked).Should().Equal("retry", "abort");
        var again = Answer(asked, "retry");
        again.CurrentStageId.Should().Be("a");
        Offered(Ran(again, new[] { "failed" })).Should().Equal("retry", "abort");
        Ran(again, new[] { "done" }).CurrentStageId.Should().Be("b");
    }

    [Test]
    public void A_refused_call_after_the_turn()
    {
        var s = Begin(null, "", After("a", $"{Commit},{Push}", """ "routes": {"failed": {"goto": "u"}} """), S("b"), S("u", Undo));
        Ended(Ran(s, new[] { "done", "denied" }), DesktopDirectiveKinds.NotDelivered, "approval_declined");
        Ended(Ran(s, null, action: ActionOutcome.Denied), DesktopDirectiveKinds.NotDelivered, "approval_declined");

        var commit = Begin(null, "", After("a", Commit), S("b"));
        Ended(Ran(commit, new[] { "denied" }), DesktopDirectiveKinds.Escalate, "blocked");
        var asked = Ran(commit, new[] { "needs_approval" });
        Offered(asked).Should().Equal("approve", "deny");
        Answer(asked, "approve").CurrentStageId.Should().Be("a");
        Ended(Ran(Begin(null, "", After("a", $"{Commit},{Push}")), new[] { "done", "needs_approval" }), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonCallsIncomplete);
    }

    // ── no repeat ───────────────────────────────────────────────────────

    [Test]
    public void No_loop_or_revision_comes_back_to_a_stage_that_changes_something()
    {
        const string loops = """ "loops": {"again": {"max": 2}} """;
        const string because = "only a person's choice may run a stage again whose call or after changes something";
        const string back = """ "result": ["ok", "no"], "routes": {"ok": "next", "no": {"goto": "a", "loop": "again"}} """;
        Refused(because, loops, Git("a", "commit"), S("b", back));
        Refused(because, loops, After("a", Commit), S("b", back));
        Refused(because, loops, After("a", Commit, """ "routes": {"revise": {"goto": "a", "loop": "again"}} """));
        Refused(because, loops, S("a"), Git("m", "commit"), S("b", back));
        Accepted(loops, After("a", Checks), S("b", back), Git("m", "commit"));
        Accepted(loops, Git("a", "commit"), Gate("b", """ "choices": {"ok": "Fine", "no": "Again"}, "routes": {"ok": "next", "no": {"goto": "a", "loop": "again"}} """));
        Refused("cannot be used with routes", "", S("a"), Git("b", "commit", """ "on_revise_stage": "a" """));
    }

    [Test]
    public void A_caller_does_not_run_a_flow_with_such_a_call_again_by_itself()
    {
        var child = SampleSubFlows.File("sample-child", Flow("", S("look"), Git("save", "commit")), SampleSubFlows.NoInputs);
        BrainFlowFile Caller(string routes) => SampleSubFlows.File("plan", Flow(""" "loops": {"again": {"max": 1}} """, S("first"), SampleSubFlows.Sub("run", "sample-child", routes)));
        const string rest = """ "escalated": "escalate", "halted": "halt" """;
        BrainFlowSubflows.Check(SampleSubFlows.WithEngines(new[] { child, Caller($"\"routes\": {{\"completed\": \"next\", {rest}}}") })).Refused.Should().BeEmpty();
        BrainFlowSubflows.Check(SampleSubFlows.WithEngines(new[] { child, Caller("""
            "routes": {"completed": "next", "escalated": {"goto": "run", "loop": "again"}, "halted": "halt"}
            """) })).Refused.Single().Problems.Should().Contain(p => p.Detail.Contains("only a person's choice may run sample-child@1.0.0 again"));
    }

    // ── versions, state and dry runs ────────────────────────────────────

    [Test]
    public void The_new_fields_need_engine_9_and_old_flows_do_not()
    {
        CatalogFlowPolicy.RequiredEngine(Flow("", Git("a", "commit"))).Should().Be(9);
        CatalogFlowPolicy.RequiredEngine(Flow("", After("a", Commit))).Should().Be(9);
        CatalogFlowPolicy.RequiredEngine(Flow("", S("a", """ "action_key": "close" """, "bookkeeping"))).Should().Be(1);
        BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(9);
    }

    [Test]
    public void A_stage_with_action_key_works_as_before()
    {
        var s = Begin(null, "", S("a", """ "action_key": "anything.goes", "max_retries": 2 """, "bookkeeping"));
        var step = CatalogFlowPolicy.StepFor(s);
        (step.ExactCalls.Single(), step.MaxRetries).Should().Be((new ExactCall.TrackerAction("anything.goes"), (byte)2));
        BrainCellWire.Serialize(step.ExactCalls.Single()).Should().Be("""{"type":"tracker_action","action":"anything.goes"}""");
        Ended(Done(s, null), DesktopDirectiveKinds.Complete, null);
    }

    [Test]
    public void State_an_engine_8_cell_saved_reads_back_the_same()
    {
        const string saved = """
            {"workflowId":"sample","spec":{"workflow_id":"sample","max_steps":60,"stages":[{"stage_id":"a","title":"a","role":"developer","kind":"gate","human_approval_question":"Go on?","routes":{"pass":"next"},"max_retries":0,"brief":"Look {here}"},{"stage_id":"b","title":"b","role":"developer","kind":"work","max_retries":0,"brief":"Do it"}]},"protocolVersion":"v3","depth":1,"stageIndex":0,"steps":0,"reviseRounds":0,"waitSeq":0,"currentStageApproved":false,"stagesWithResult":[],"attempts":{}}
            """;
        var state = CatalogFlowPolicy.Deserialize(saved);
        CatalogFlowPolicy.Serialize(state).Should().Be(saved.Trim());
        CatalogFlowPolicy.PendingApprovalOf(state)!.Question.Should().Be("Go on?");
        CatalogFlowPolicy.StepFor(Answer(state, "approve")).Brief.Should().Be("Do it");
    }

    [Test]
    public void A_dry_run_has_a_passing_answer_for_every_call()
    {
        var flow = SampleSubFlows.File("sample", Flow("", After("a", $"{Checks},{Commit}"), Git("b", "push")));
        JsonObject Passing(string stage) => new(CatalogFlowPolicy.OutputsOf(flow, stage)!.Select(o => KeyValuePair.Create(o.Field, (JsonNode?)o.Passing.DeepClone())));
        var a = Passing("a");
        a["calls"]!.ToJsonString().Should().Be("""[{"id":"call-0","status":"done"},{"id":"call-1","status":"done"}]""");
        (a["tests_passed"]!.GetValue<bool>(), a["lint_passed"]!.GetValue<bool>()).Should().Be((true, true));
        Passing("b")["action_outcome"]!.GetValue<string>().Should().Be("done");
    }

    // ── the wire ────────────────────────────────────────────────────────

    [Test]
    public void Wire_fields_are_left_out_when_not_set()
    {
        BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(Begin(null, "", S("a")))).Should().NotContain("after_calls").And.NotContain("brief_fill");
        BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded }).Should().NotContain("calls").And.NotContain("reason_code");
        BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(Begin(null, "", After("a", Commit)))).Should().Contain("\"after_calls\":1");
        const string call = """{"type":"tracker_action","action":"labels.write","params":{"labels":["tamma:auto",{"fill":"tamma:{draft.kind}"}]}}""";
        var read = BrainCellWire.Deserialize<ExactCall>(call);
        BrainCellWire.Serialize(read).Should().Be(call);
        ExactCall.SameAs(read, BrainCellWire.Deserialize<ExactCall>(call)).Should().BeTrue();
        ExactCall.SameAs(read, new ExactCall.TrackerAction("labels.write")).Should().BeFalse();
    }

    [Test]
    public void Only_a_full_list_of_known_statuses_is_valid()
    {
        static List<StepReceiptCall> List(params (string Id, string Status)[] calls) => calls.Select(c => new StepReceiptCall { Id = c.Id, Status = c.Status }).ToList();
        CatalogCalls.AreValid(List(("call-1", "skipped"), ("call-0", "failed")), 2).Should().BeTrue();
        CatalogCalls.AreValid(List(("call-0", "done")), 2).Should().BeFalse();
        CatalogCalls.AreValid(List(("call-0", "done"), ("call-0", "done")), 2).Should().BeFalse();
        CatalogCalls.AreValid(List(("call-0", "done"), ("call-2", "done")), 2).Should().BeFalse();
        CatalogCalls.AreValid(List(("call-0", "Some free text")), 1).Should().BeFalse();
        CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Succeeded, Calls = List(("call-0", "Some free text")) }).Should().NotContain("free text");
        CatalogFlowPolicy.ReceiptJsonFor(new StepReceipt { Status = ReceiptStatus.Failed, ReasonCode = "Some free text" }).Should().NotContain("free text");
    }

    [Test]
    public void A_loop_that_runs_out_does_not_turn_a_refused_delivery_into_another_one()
    {
        const string loops = """ "loops": {"l": {"max": 1}} """;
        const string denied = "may only go to an only_on_fail stage";
        const string onward = "must not lead to another step";
        string[] Stages(string routes) => new[] { Git("a", "push", $"\"routes\": {{{routes}}}"), Git("local", "merge"), S("u", Undo) };
        Refused(denied, loops, Stages(""" "denied": {"goto": "u", "loop": "l"}, "failed": {"goto": "local"} """));
        Refused(denied, loops, Stages(""" "denied": {"goto": "u", "loop": "l", "else": {"goto": "local"}} """));
        Refused(denied, loops, Stages(""" "denied": {"goto": "u", "loop": "l", "else": "escalate"} """));
        // A used-up loop without an else takes the failed route, also after an approval that never came.
        Refused(onward, loops, Git("a", "push", """ "human_approval_action": "ship", "routes": {"timed_out": {"goto": "u", "loop": "l"}, "failed": {"goto": "local"}} """), Git("local", "merge"), S("u", Undo));
        Accepted("", Stages(""" "denied": {"goto": "u"}, "failed": {"goto": "local"} """));
    }

    [Test]
    public void A_persons_own_choice_against_a_delivery_is_a_refusal_too()
    {
        var asked = Done(Begin(null, "", Git("a", "push", """ "routes": {"needs_approval": {"ask": {"choices": {"yes": "retry", "no": "escalate", "stop": "halt"}}}} """)), ActionOutcome.NeedsApproval);
        Ended(Answer(asked, "no"), DesktopDirectiveKinds.NotDelivered, "approval_declined");
        Ended(Answer(asked, "stop"), DesktopDirectiveKinds.NotDelivered, "approval_declined");
        Answer(asked, "yes").CurrentStageId.Should().Be("a");
    }

    [Test]
    public void A_failed_undo_after_a_refusal_is_not_delivered_and_says_that_the_undo_failed()
    {
        CatalogFlowState Refuse(string undo, params string[] more)
            => Done(Begin(null, "", new[] { Git("a", "push", """ "routes": {"denied": {"goto": "u"}} """), S("u", undo) }.Concat(more).ToArray()), ActionOutcome.Denied);
        foreach (var undo in new[] { Undo, Undo + """, "routes": {"failed": "halt"} """, Undo + """, "routes": {"failed": "escalate"} """ })
            Ended(Fail(Refuse(undo)), DesktopDirectiveKinds.NotDelivered, "undo_failed");
        // A later undo stage and the finally stages still run, and change nothing about it.
        var later = Fail(Refuse(Undo + """, "routes": {"failed": "next"} """, S("v", Undo), S("f", """ "finally": true """)));
        later.CurrentStageId.Should().Be("v");
        later = Send(later);
        later.CurrentStageId.Should().Be("f");
        Ended(Send(later), DesktopDirectiveKinds.NotDelivered, "undo_failed");
        // The client is gone halfway through the undo: nobody can say that it is done.
        Ended(Stored(CatalogFlowPolicy.Advance(Refuse(Undo), WaitForDesktopStepActivity.OutcomeExpired, null)), DesktopDirectiveKinds.NotDelivered, "undo_failed");
    }
}
