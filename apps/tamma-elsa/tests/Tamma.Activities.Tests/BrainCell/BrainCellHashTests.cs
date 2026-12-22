using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Hash locks (<c>hashes</c>, <c>hash</c>, <c>binds</c>), engine 8.</summary>
[TestFixture]
public class BrainCellHashTests
{
    private const string Names = """ "hashes": ["plan", "tests"] """;
    private const string Lock = """ "hash": {"lock": "plan"} """;
    private const string Match = """ "hash": {"match": "plan"} """;
    private const string Binds = """ "binds": "plan" """;

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void Names_and_places_are_closed()
    {
        Accepted(Names, S("a", Lock), Gate("g", Binds), S("b", Match));
        Refused("1 to 4 names", """ "hashes": [] """, S("a"));
        Refused("1 to 4 names", """ "hashes": ["a", "b", "c", "d", "e"] """, S("a"));
        foreach (var names in new[] { "[\"Some text\"]", "[\"a\", \"a\"]", "[null]" }) Refused("each once", $"\"hashes\": {names}", S("a"));

        Refused("hash names a hash the flow does not declare", Names, S("a", """ "hash": {"lock": "other"} """));
        Refused("hash names a hash the flow does not declare", "", S("a", Lock));
        foreach (var hash in new[] { "{}", "{\"lock\": \"plan\", \"match\": \"plan\"}" }) Refused("either lock or match", Names, S("a", $"\"hash\": {hash}"));
        Refused("JSON is invalid", Names, S("a", """ "hash": {"locks": "plan"} """));
        Refused("hash is not allowed on a gate", Names, Gate("a", Lock));
        Refused("hash is not allowed on a gate", Names, S("a"), S("t", Lock + """, "finally": true """));
        Refused("hash is not allowed on a gate", Names, S("a", """ "on_fail": {"goto": "u"} """), S("u", Lock + """, "only_on_fail": true """));
        Refused("hash cannot be used with sub_flow", Names, SampleSubFlows.Sub("a", "sample-child", $"{Lock}, {SampleSubFlows.Plain}"));
        Refused("binds names a hash the flow does not declare", Names, Gate("a", """ "binds": "other" """));
        Refused("binds is only allowed on a gate", Names, S("a", Lock), S("b", Binds));
    }

    [Test]
    public void The_hash_is_locked_whichever_way_the_run_came()
    {
        const string because = "hash 'plan' may not be locked yet";
        Refused(because, Names, S("a"), S("b", Match));
        Refused(because, Names, Gate("g", Binds), S("a", Lock));
        Refused(because, Names, S("a", Lock + """, "routes": {"failed": {"goto": "b"}} """), S("b", Match));
        Refused(because, Names, S("s", """ "result": ["x", "y"], "routes": {"x": "next", "y": {"goto": "b"}} """), S("a", Lock), S("b", Match));
        Refused(because, Names + """, "inputs": {"mode": ["short", "full"]} """, S("a", Lock + """, "when": [{"input": "mode", "in": ["full"]}] """), S("b", Match));
        Accepted(Names, S("a", Lock + """, "result": ["x", "y"], "routes": {"x": "next", "y": {"goto": "b"}} """), S("c"), S("b", Match));
        // A used-up loop after a result still comes after the lock.
        Accepted(Names + """, "loops": {"l": {"max": 1}} """, S("a", Lock + """, "result": ["ok", "more"], "routes": {"ok": "next", "more": {"goto": "a", "loop": "l", "else": {"goto": "b"}}} """), S("b", Match));
    }

    [Test]
    public void Only_a_match_can_find_a_changed_hash()
    {
        const string back = """ "routes": {"hash_changed": {"goto": "a", "loop": "l"}} """;
        const string loops = Names + """, "loops": {"l": {"max": 1}} """;
        Accepted(loops, S("a", Lock), S("b", $"{Match}, {back}"));
        Refused("routes.hash_changed cannot fire", loops, S("a", $"{Lock}, {back}"));
        Refused("routes.hash_changed cannot fire", loops, S("a", back));
        Refused("may complete the run", Names, S("a", Lock), S("b", Match + """, "routes": {"hash_changed": "complete"} """));
    }

    // ── a run ───────────────────────────────────────────────────────────

    private static CatalogFlowState Locked(string matching = "", string? hash = null)
        => Send(Begin(null, Names + """, "loops": {"l": {"max": 1}} """, S("a", Lock), S("b", Match + """, "max_retries": 2 """ + matching), S("c")), hashes: Map(("plan", hash ?? HashA)));

    [Test]
    public void A_match_goes_on_only_with_the_locked_hash()
    {
        var state = Locked();
        CatalogFlowPolicy.StepFor(state).Hash.Should().BeEquivalentTo(new { Lock = (string?)null, Match = "plan", Sha256 = HashA });
        Send(state, hashes: Map(("plan", HashA))).CurrentStageId.Should().Be("c");
        Ended(Send(state, hashes: Map(("plan", HashB))), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashChanged);
    }

    [TestCase(ReceiptStatus.Failed)]
    [TestCase(ReceiptStatus.NeedsRevision)]
    [TestCase(ReceiptStatus.Succeeded)]
    public void A_changed_hash_takes_its_route_at_once_and_a_new_lock_replaces_the_old_one(ReceiptStatus status)
    {
        var state = Send(Locked(""", "routes": {"hash_changed": {"goto": "a", "loop": "l"}} """), status, hashes: Map(("plan", HashB)));
        state.CurrentStageId.Should().Be("a");
        state = Send(state, hashes: Map(("plan", HashB)));
        CatalogFlowPolicy.StepFor(state).Hash!.Sha256.Should().Be(HashB);
        Send(state, hashes: Map(("plan", HashB))).CurrentStageId.Should().Be("c");
    }

    [Test]
    public void A_changed_hash_leads_to_the_undo_of_failed_and_never_hides_a_refusal()
    {
        var state = Send(Begin(null, Names, S("a", Lock), S("b", Match + """, "routes": {"failed": {"goto": "u"}} """), S("u", """ "only_on_fail": true """)), hashes: Map(("plan", HashA)));
        var undoing = Send(state, hashes: Map(("plan", HashB)));
        (undoing.CurrentStageId, undoing.FailedReasonCode).Should().Be(("u", CatalogFlowPolicy.ReasonHashChanged));
        Ended(Send(state, hashes: Map(("plan", HashB)), action: ActionOutcome.Denied), DesktopDirectiveKinds.Escalate, "blocked");
        Send(state, hashes: Map(("plan", HashA)), action: ActionOutcome.NeedsApproval).PendingAsk!.Approval.Should().BeTrue();
    }

    [Test]
    public void A_missing_or_undeclared_hash_is_a_failed_attempt()
    {
        var match = Locked();
        var again = Send(match);
        (again.CurrentStageId, again.IsTerminal).Should().Be(("b", false));
        Ended(Send(Send(again)), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashMissing);

        var first = Begin(null, Names, S("a", Lock), S("b"));
        Ended(Send(first), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashMissing);
        Ended(Send(first, hashes: Map(("tests", HashA))), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashMissing);
        Ended(Send(first, hashes: Map(("plan", HashA), ("tests", HashA))), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashNotDeclared);
        Send(first, hashes: Map(("plan", HashA.ToUpperInvariant()))).IsTerminal.Should().BeTrue();
    }

    [Test]
    public void A_failed_lock_locks_nothing()
        => Send(Begin(null, Names, S("a", Lock + """, "max_retries": 1 """), S("b")), ReceiptStatus.Failed, hashes: Map(("plan", HashA))).Hashes.Should().BeNull();

    // ── binds ───────────────────────────────────────────────────────────

    [Test]
    public void An_approval_is_kept_with_the_hash_it_was_given_for()
    {
        var gate = Send(Begin(null, Names + """, "loops": {"l": {"max": 2}} """, S("a", Lock),
            Gate("g", Binds + """, "choices": {"yes": "Go", "edit": "Change"}, "routes": {"yes": "next", "edit": {"goto": "a", "loop": "l"}} """), S("c")), hashes: Map(("plan", HashA)));
        CatalogFlowPolicy.PendingApprovalOf(gate)!.Binds.Should().Be(new HashBinding { Name = "plan", Sha256 = HashA });

        var edited = Answer(gate, "edit");
        edited.BoundAnswers.Should().Equal(new CatalogBoundAnswer("g", "plan", HashA, "edit"));
        gate = Send(edited, hashes: Map(("plan", HashB)));
        gate.BoundAnswers.Should().BeNull("the answer was for what is no longer locked");
        CatalogFlowPolicy.PendingApprovalOf(gate)!.Binds!.Sha256.Should().Be(HashB);
        Answer(gate, "other").BoundAnswers.Should().BeNull("that was not offered");
        Answer(gate, "yes").BoundAnswers.Should().Equal(new CatalogBoundAnswer("g", "plan", HashB, "yes"));
    }

    [Test]
    public void Without_a_locked_hash_nothing_can_be_approved()
    {
        var gate = Send(Begin(null, Names, S("a", Lock), Gate("g", Binds), S("c")), hashes: Map(("plan", HashA))) with { Hashes = null };
        Ended(Answer(gate, "approve"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashMissing);
        Ended(Answer(gate, "decline"), DesktopDirectiveKinds.NotDelivered, "approval_declined");
    }

    private const string Again = """ "loops": {"l": {"max": 5}} """;

    /// <summary>The gate comes up only when "a" reports ask.</summary>
    private static CatalogFlowState Bound(string gate = "", string match = "", string more = "") => Begin(null, $"{Names}, {Again}",
        S("a", Lock + """, "result": ["ask", "skip"], "routes": {"ask": "next", "skip": "next"} """),
        Gate("g", Binds + """, "when": [{"stage": "a", "in": ["ask"]}] """ + gate),
        S("b", Match + """, "result": ["ok", "again"], "routes": {"ok": "next", "again": {"goto": "a", "loop": "l"}""" + match + "}"), S("c"));

    private static CatalogFlowState LockAs(CatalogFlowState s, string result, string hash) => Send(s, result: result, hashes: Map(("plan", hash)));

    [Test]
    public void A_new_hash_does_not_run_under_an_old_approval()
    {
        var approved = Answer(LockAs(Bound(), "ask", HashA), "approve");
        approved.CurrentStageId.Should().Be("b");
        var again = LockAs(approved, "again", HashA);

        var changed = LockAs(again, "skip", HashB);
        Ended(changed, DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashChanged);
        changed.TerminalStageId.Should().Be("b");
        changed.BoundAnswers.Should().BeNull();
        changed.Steps.Should().Be(3, "the step never started");

        LockAs(again, "skip", HashA).CurrentStageId.Should().Be("b", "the same thing is still approved");
        LockAs(again, "ask", HashB).CurrentStageId.Should().Be("g");
    }

    [Test]
    public void The_Orchestrator_does_not_start_a_step_whose_hash_has_no_approval()
    {
        const string ask = """, "hash_changed": {"ask": {"answers": "orchestrator", "choices": {"try": "retry", "lock": {"goto": "a", "loop": "l", "else": "ask"}}}}""";
        static string Options(CatalogFlowState s) => CatalogFlowPolicy.PendingApprovalOf(s)!.OptionsJson;

        // The gate was skipped: nobody approved what is locked.
        Options(LockAs(Bound(match: ask), "skip", HashA)).Should().Be("""[{"id":"try","label":"Try"},{"id":"lock","label":"Lock","orchestrator":true}]""");

        // Approved, and the step reported another hash: a retry still has to match the approved one.
        var approved = Answer(LockAs(Bound(match: ask), "ask", HashA), "approve");
        Options(Send(approved, result: "ok", hashes: Map(("plan", HashB)))).Should().Contain("""{"id":"try","label":"Try","orchestrator":true}""");
    }

    [Test]
    public void Going_back_to_the_old_hash_does_not_bring_its_approval_back()
    {
        var state = Bound(match: """, "hash_changed": {"goto": "a", "loop": "l"}""");
        state = LockAs(Answer(LockAs(state, "ask", HashA), "approve"), "again", HashA);
        state = LockAs(state, "skip", HashB);
        state.CurrentStageId.Should().Be("a", "the route of hash_changed is taken before the step starts");
        LockAs(state, "skip", HashA).CurrentStageId.Should().Be("a");
    }

    [Test]
    public void Only_an_answer_that_lets_the_run_go_on_is_an_approval()
    {
        const string choices = """, "choices": {"yes": "Go", "edit": "Change"}, "routes": {"yes": "next", "edit": {"goto": "a", "loop": "l"}} """;
        var gate = LockAs(Bound(choices), "ask", HashA);
        Answer(gate, "yes").CurrentStageId.Should().Be("b");
        Ended(LockAs(Answer(gate, "edit"), "skip", HashA), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashChanged);
        Ended(LockAs(Bound(), "skip", HashA), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashChanged);
    }

    [Test]
    public void The_checker_wants_the_approval_before_the_match()
    {
        const string because = "hash 'plan' may not be approved yet";
        Refused(because, Names, S("a", Lock), S("b", Match), Gate("g", Binds), S("c"));
        Refused(because, Names, S("a", Lock), Gate("g", Binds + """, "routes": {"denied": "next"} """), S("b", Match));
        Accepted(Names, S("a", Lock), Gate("g", Binds), S("b", Match), S("c", Match));
        Accepted(Names, S("a", Lock), Gate("g", Binds + """, "routes": {"denied": {"goto": "d"}} """), S("b", Match), S("d"));
    }

    [Test]
    public void An_unstarted_step_has_nothing_to_undo_and_no_output()
    {
        var stages = new[]
        {
            S("a", Lock + """, "result": ["ask", "skip"], "routes": {"ask": "next", "skip": "next"} """),
            Gate("g", Binds + """, "when": [{"stage": "a", "in": ["ask"]}] """),
            S("b", Match + """, "allowed_tools": ["bash"], "routes": {"failed": {"goto": "u"}} """),
            S("u", """ "only_on_fail": true, "allowed_tools": ["bash"], "reads_stages": ["b"] """),
        };
        Ended(LockAs(Begin(null, Names, stages), "skip", HashA), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashChanged);
        var running = Answer(LockAs(Begin(null, Names, stages), "ask", HashA), "approve");
        Send(running, hashes: Map(("plan", HashB))).CurrentStageId.Should().Be("u");

        // A stage that changes something may not read a step that may never have started.
        stages[2] = S("b", Match + """, "routes": {"hash_changed": {"goto": "d"}} """);
        stages[3] = S("d", """ "allowed_tools": ["bash"], "reads_stages": ["b"] """);
        Refused("reads_stages 'b' can be skipped", Names, stages);
    }

    [Test]
    public void A_new_attempt_at_a_lock_forgets_what_that_stage_locked()
    {
        var state = Begin(null, $"{Names}, {Again}", S("a", Lock),
            S("a2", Lock + """, "human_approval_action": "sample.apply", "routes": {"denied": "next"} """),
            S("b", Match + """, "result": ["ok", "again"], "routes": {"ok": "next", "again": {"goto": "a2", "loop": "l"}} """), S("c"));
        state = Send(Answer(Send(state, hashes: Map(("plan", HashA))), "approve"), hashes: Map(("plan", HashB)));
        state = LockAs(state, "again", HashB);
        state.CurrentStageId.Should().Be("a2");
        Ended(Answer(state, "decline"), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonHashChanged);
    }
}
