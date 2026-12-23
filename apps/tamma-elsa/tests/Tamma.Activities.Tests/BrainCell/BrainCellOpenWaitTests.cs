using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Waits without a deadline (<c>timeout: "none"</c>) and loops without a cap, engine 8.</summary>
[TestFixture]
public class BrainCellOpenWaitTests
{
    private const string None = """ "timeout": "none" """;
    private const string Loops = """ "loops": {"free": {}, "l": {"max": 1}} """;
    private const string Back = """{"goto": "a", "loop": "free"}""";

    // ── timeout ─────────────────────────────────────────────────────────

    [Test]
    public void Only_a_gate_or_an_ask_waits_without_a_deadline()
    {
        Accepted("", S("a"), Gate("g", None));
        Accepted("", S("a", """ "routes": {"failed": {"ask": {"timeout": "none"}}, "blocked": {"ask": {"choices": {"again": "retry"}, "reason": "stuck", "timeout": "none"}}} """));
        Refused("timeout is only allowed on a gate", "", S("a", None));
        Refused("timeout is only allowed on a gate", "", S("a", None + """, "human_approval_action": "sample.apply" """));
        Refused("either timeout or timeout_seconds", "", Gate("g", None + """, "timeout_seconds": 60 """));
        Refused("timeout is none, or left out", "", Gate("g", """ "timeout": "1h" """));
        Refused("JSON is invalid", "", Gate("g", """ "timeout": 60 """));
        foreach (var timeout in new[] { "\"never\"", "60", "null" }) Refused("routes.failed", "", S("a", $"\"routes\": {{\"failed\": {{\"ask\": {{\"timeout\": {timeout}}}}}}}"));
        Refused("routes.timed_out cannot fire", "", Gate("g", None + """, "routes": {"timed_out": "halt"} """));
    }

    [Test]
    public void The_wait_has_no_deadline_and_an_ask_does_not_take_it_from_its_gate()
    {
        CatalogFlowPolicy.PendingApprovalOf(Begin(null, "", Gate("g", None)))!.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);
        CatalogFlowPolicy.PendingApprovalOf(Begin(null, "", Gate("g")))!.TimeoutSeconds.Should().Be(3600);

        var ask = Fail(Begin(null, "", S("a", """ "routes": {"failed": {"ask": {"timeout": "none"}}} """)));
        CatalogFlowPolicy.PendingApprovalOf(ask)!.TimeoutSeconds.Should().Be(WaitForHumanResponseActivity.NoTimeout);
        Answer(ask, "retry").PendingAsk.Should().BeNull();

        var asked = Answer(Begin(null, "", Gate("g", None + """, "choices": {"x": "X"}, "routes": {"x": "ask"} """)), "x");
        CatalogFlowPolicy.PendingApprovalOf(asked)!.TimeoutSeconds.Should().Be(3600);
    }

    [TestCase(ActionOutcome.NeedsApproval, "approval_missing")]
    [TestCase(null, "blocked")]
    public void A_missing_approval_or_a_blocked_step_waits_for_the_person_unless_the_stage_sets_a_deadline(ActionOutcome? action, string reason)
    {
        CatalogApprovalWait Asked(string more) => CatalogFlowPolicy.PendingApprovalOf(
            BrainCellRoutesTests.Send(Begin(null, "", S("a", more)), WaitForDesktopStepActivity.OutcomeBlocked, ReceiptStatus.Blocked, action: action))!;
        Asked(""" "routes": {"pass": "next"} """).Should().Match<CatalogApprovalWait>(w => w.TimeoutSeconds == WaitForHumanResponseActivity.NoTimeout && w.ReasonCode == reason);
        Asked(""" "timeout_seconds": 120, "routes": {"pass": "next"} """).TimeoutSeconds.Should().Be(120);
    }

    [Test]
    public void Nothing_but_a_person_ends_the_wait()
    {
        CatalogFlowPolicy.PendingApprovalOf(Begin(null, "", Gate("g", None)))!.Answers.Should().Be(CatalogAnswerRules.PersonOnly);
        CatalogFlowPolicy.PendingApprovalOf(Begin(null, "", Gate("g", """ "routes": {"pass": "next"} """)))!.Answers
            .Should().Be(CatalogAnswerRules.PlainApproval, "a gate with a deadline still takes an automatic decline");
        CatalogAnswerRules.Allows(CatalogAnswerRules.PersonOnly, AnsweredBy.Auto, "decline").Should().BeFalse();
    }

    [Test]
    public void The_route_is_written_back_as_it_was_read()
    {
        foreach (var json in new[] { """{"ask":{"timeout":"none"}}""", """{"ask":{"choices":{"x":"retry"},"reason":"stuck","timeout":"none"}}""", "\"ask\"" })
            JsonSerializer.Serialize(JsonSerializer.Deserialize<CatalogRoute>(json)).Should().Be(json);
    }

    // ── loops ───────────────────────────────────────────────────────────

    private static string Asking(string key, string route) => S("b", $"\"routes\": {{\"{key}\": {{\"ask\": {{\"choices\": {{\"again\": {route}, \"stop\": \"escalate\"}}}}}}}}");

    [Test]
    public void A_loop_without_a_cap_is_only_for_a_persons_own_choice()
    {
        const string because = "a loop without max is only for a person's choice";
        Accepted(Loops, S("a"), Gate("g", $"\"choices\": {{\"again\": \"Again\", \"ok\": \"Fine\"}}, \"routes\": {{\"again\": {Back}, \"ok\": \"next\"}}"));
        Accepted(Loops, S("a"), Asking("failed", Back));

        foreach (var key in new[] { "pass", "failed", "revise", "blocked", "denied" }) Refused(because, Loops, S("a"), S("b", $"\"routes\": {{\"{key}\": {Back}}}"));
        Refused(because, Loops, S("a"), S("b", $"\"result\": [\"x\", \"y\"], \"routes\": {{\"x\": \"next\", \"y\": {Back}}}"));
        // An unanswered gate or an automatic decline is not a person's own choice.
        foreach (var key in new[] { "timed_out", "denied", "pass" }) Refused(because, Loops, S("a"), Gate("g", $"\"routes\": {{\"{key}\": {Back}}}"), S("c"));
        Refused(because, Loops, S("a"), S("b", $"\"routes\": {{\"failed\": {{\"goto\": \"a\", \"loop\": \"l\", \"else\": {Back}}}}}"));
        // One automatic way in is enough.
        Refused(because, Loops, S("a"), Asking("failed", Back), S("c", $"\"routes\": {{\"failed\": {Back}}}"));
    }

    [Test]
    public void It_never_runs_out_so_it_has_no_else_and_other_caps_stay_bounded()
    {
        Refused("so it has no else", Loops, S("a"), Asking("failed", """{"goto": "a", "loop": "free", "else": "halt"}"""));
        foreach (var max in new[] { "0", "11" }) Refused("max is 1 to 10", $"\"loops\": {{\"l\": {{\"max\": {max}}}}}", S("a"));
        Refused("JSON is invalid", """ "loops": {"l": {"maximum": 3}} """, S("a"));
    }

    [Test]
    public void A_person_can_go_round_as_often_as_the_step_budget_allows()
    {
        var state = Begin(null, Loops + """, "max_steps": 40 """, S("a", """ "on_fail": {"goto": "u"} """),
            Gate("g", $"\"choices\": {{\"again\": \"Again\", \"ok\": \"Fine\"}}, \"routes\": {{\"again\": {Back}, \"ok\": \"next\"}}"),
            S("u", """ "only_on_fail": true """), S("t", """ "finally": true """));
        for (var i = 0; i < 39; i++) state = Answer(Send(state), "again");
        state.CurrentStageId.Should().Be("a");
        state = Answer(Send(state), "again");
        state.CurrentStageId.Should().Be("t", "the budget is spent, and what the gate guards has no undo route of its own");
        Ended(Send(state), DesktopDirectiveKinds.Halt, "step_budget_exhausted");
    }

    [Test]
    public void The_engine_itself_does_not_let_anything_else_in()
    {
        // The checker refuses this flow, so the route is put into a run that is already there.
        var state = Begin(null, """ "loops": {"free": {"max": 1}} """, S("a", $"\"routes\": {{\"failed\": {Back}}}"));
        state = state with { Spec = state.Spec with { Loops = new() { ["free"] = new CatalogLoop() } } };
        Ended(Fail(state), DesktopDirectiveKinds.Escalate, CatalogFlowPolicy.ReasonLoopCap);
    }

    // ── retention ───────────────────────────────────────────────────────

    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly RetentionCutoffs Cutoffs = DesktopRunRetention.Cutoffs(Now, 47, 168);
    private static RetentionInstance Old(bool waits = false, double? answeredHoursAgo = null)
        => new("a", "a", Now.AddHours(-1000), Now.AddHours(-900), WaitsForPerson: waits, AnsweredAt: answeredHoursAgo is { } h ? Now.AddHours(-h) : null);

    [Test]
    public void Retention_waits_for_the_person_and_counts_again_from_the_answer()
    {
        DesktopRunRetention.IsExpired(new[] { Old() }, Cutoffs).Should().BeTrue();
        DesktopRunRetention.IsExpired(new[] { Old(waits: true) }, Cutoffs).Should().BeFalse();
        DesktopRunRetention.IsExpired(new[] { Old(), Old(waits: true) with { Id = "b" } }, Cutoffs).Should().BeFalse("a flow below it waits");
        DesktopRunRetention.IsExpired(new[] { Old(answeredHoursAgo: 40) }, Cutoffs).Should().BeFalse();
        DesktopRunRetention.IsExpired(new[] { Old(answeredHoursAgo: 48) }, Cutoffs).Should().BeTrue("nobody came back after the answer");
        DesktopRunRetention.IsExpired(new[] { Old(answeredHoursAgo: 169) with { LastUpdated = Now } }, Cutoffs).Should().BeTrue();
    }
}
