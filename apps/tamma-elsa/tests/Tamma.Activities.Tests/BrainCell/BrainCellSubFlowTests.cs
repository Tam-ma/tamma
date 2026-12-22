using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A stage that runs another flow (<c>sub_flow</c>, engine 6): what the checker takes, and where the run goes next.</summary>
[TestFixture]
public class BrainCellSubFlowTests
{
    private static IReadOnlyList<string> Problems(string top, params string[] stages) => CatalogFlowPolicy.ValidateSpec(Flow(top, stages));
    private static void Accepted(string top, params string[] stages) => Problems(top, stages).Should().BeEmpty();
    private static void Refused(string because, string top, params string[] stages) => Problems(top, stages).Should().Contain(e => e.Contains(because));

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void A_stage_may_name_a_flow_a_version_fixed_inputs_and_earlier_stages()
    {
        Accepted("", S("a"), Sub("run", "sample-child", version: "^1.2.0", inputs: """{"target": "docs"}""", more: """, "reads_stages": ["a"] """),
            S("b", """ "reads_stages": ["run"] """));
        Accepted("", Sub("run", "sample-child", Plain, version: "~1.2.0"));
    }

    [TestCase("Sample Child", "1.0.0", "{}", "workflow_id")]
    [TestCase("sample-child", "latest", "{}", "version")]
    [TestCase("sample-child", ">=1.0.0", "{}", "version")]
    [TestCase("sample-child", " 1.0.0", "{}", "version")]
    [TestCase("sample-child", "1.0.0", """{"target": "{{state.path}}"}""", "{ or }")]
    [TestCase("sample-child", "1.0.0", """{"target": "a}"}""", "{ or }")]
    [TestCase("sample-child", "1.0.0", """{"target": null}""", "fixed text")]
    [TestCase("sample-child", "1.0.0", """{"target": 3}""", "JSON is invalid")]
    [TestCase("sample-child", "1.0.0", """{"Target": "x"}""", "input name")]
    public void A_call_that_is_not_fixed_is_refused(string id, string version, string inputs, string because)
        => Refused(because, "", Sub("run", id, version: version, inputs: inputs));

    [Test]
    public void An_unknown_key_in_sub_flow_is_refused()
        => Refused("JSON is invalid", "", Sub("run", "sample-child", more: """, "for_each": "x" """));

    [TestCase("skill", "\"sample\"")]
    [TestCase("allowed_tools", "[\"read\"]")]
    [TestCase("recommended_tier", "\"fast\"")]
    [TestCase("brief", "\"Do it\"")]
    [TestCase("acceptance_checks", "[\"x\"]")]
    [TestCase("output_schema", "\"x\"")]
    [TestCase("proof_kind", "\"document\"")]
    [TestCase("action_key", "\"sample.apply\"")]
    [TestCase("human_approval_action", "\"sample.apply\"")]
    [TestCase("reads_stages", "[\"a\"]")]
    [TestCase("on_revise_stage", "\"a\"")]
    public void The_stage_has_no_turn_and_no_action_of_its_own(string field, string value)
        => Refused($"{field} cannot be used with sub_flow", "", S("a"), Sub("run", "sample-child", $"\"{field}\": {value}"));

    [Test]
    public void An_undo_a_finally_stage_a_gate_and_a_review_cannot_run_a_flow()
    {
        Refused("an only_on_fail stage cannot run another flow", "", S("a", """ "on_fail": {"goto": "u"} """), Sub("u", "sample-child", """ "only_on_fail": true """));
        Refused("a finally stage cannot run another flow", "", S("a"), Sub("t", "sample-child", """ "finally": true """));
        foreach (var kind in new[] { "gate", "review_vote" })
            Refused("kind must be work or bookkeeping", "",
                S("run", """ "sub_flow": {"workflow_id": "sample-child", "version": "1.0.0"} """, kind));
    }

    [Test]
    public void In_a_flow_with_routes_every_ending_needs_one()
    {
        Refused("no route for 'escalated'", "", Sub("run", "sample-child", """ "routes": {"completed": "next", "halted": "halt"} """));
        Refused("no route for 'completed'", "", S("a", """ "routes": {"pass": "next"} """), Sub("run", "sample-child"));
        Refused("routes.pass cannot fire", "", Sub("run", "sample-child", """ "routes": {"completed": "next", "escalated": "escalate", "halted": "halt", "pass": "next"} """));
        Accepted("", Sub("run", "sample-child", """ "routes": {"found": "next", "completed": "next", "escalated": "ask", "halted": "halt", "depth_limit": "ask", "failed": "escalate"} """));
    }

    [TestCase("escalated")]
    [TestCase("halted")]
    [TestCase("depth_limit")]
    public void A_child_that_did_not_finish_never_completes_the_run_by_itself(string key)
    {
        string Routes(string route) => "\"routes\": {" + string.Join(",", new[] { "completed", "escalated", "halted", "depth_limit" }
            .Select(k => $"\"{k}\": {(k == key ? route : "\"escalate\"")}")) + "}";
        Refused("may complete the run", "", Sub("run", "sample-child", Routes("\"next\"")));
        Refused("may complete the run", "", Sub("run", "sample-child", Routes("\"complete\"")));
        Accepted("", Sub("run", "sample-child", Routes(""" {"ask": {"choices": {"go_on": "next", "stop": "halt"}}} """)));
        Accepted("", Sub("run", "sample-child", Routes(""" {"goto": "u"} """)), S("u", """ "only_on_fail": true """));
    }

    [Test]
    public void Reads_follow_the_rules_of_any_other_stage()
    {
        Refused("always runs later", "", Sub("run", "sample-child", more: """, "reads_stages": ["b"] """), S("b"));
        Refused("does not match any stage_id", "", Sub("run", "sample-child", more: """, "reads_stages": ["x"] """));
        // A child may change something, so what it reads must always be there.
        const string skip = """ "result": ["x", "y"], "routes": {"x": "next", "y": {"goto": "run"}} """;
        Refused("can be skipped on the way here", "", S("a", skip), S("b"), Sub("run", "sample-child", Plain, more: """, "reads_stages": ["b"] """));
        // At the depth limit the child never ran, so an undo that changes something cannot count on its output.
        Refused("can be skipped on the way here", "", Sub("run", "sample-child",
                """ "routes": {"completed": "next", "escalated": {"goto": "u"}, "halted": "halt", "depth_limit": {"goto": "u"}} """),
            S("u", """ "only_on_fail": true, "allowed_tools": ["bash"], "reads_stages": ["run"] """));
    }

    [Test]
    public void The_field_needs_engine_6()
    {
        CatalogFlowPolicy.RequiredEngine(Flow("", Sub("run", "sample-child"))).Should().Be(6);
        BrainEngine.ApiVersion.Should().Be(6);

        var file = SampleSubFlows.File("sample", Flow("", Sub("run", "sample-child")));
        file.RequiresEngine.Should().Be(6);
        file.Subflows["sample-child"].ToString().Should().Be("1.0.0");
        BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        BrainFlowValidator.Read(file.Json.Replace("\\u003E=6", ">=5"), file.Path, BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow, "an engine 5 cell would drop the field and run an empty stage");
    }

    // ── what the cell hands out ─────────────────────────────────────────

    private static CatalogFlowState Start(string top, int depth, params string[] stages) => CatalogFlowPolicy.Initial("sample", Flow(top, stages), depth: depth);
    private static CatalogFlowState Start(params string[] stages) => Start("", 1, stages);

    private static CatalogFlowState Stored(CatalogFlowState s) => CatalogFlowPolicy.Deserialize(CatalogFlowPolicy.Serialize(s));

    /// <summary>The child ended; <paramref name="result"/> is what the cell's own record says.</summary>
    private static CatalogFlowState Ended(CatalogFlowState s, string result, ReceiptStatus status = ReceiptStatus.Succeeded, string? outcome = null)
        => Stored(CatalogFlowPolicy.Advance(s, outcome ?? (result switch
            {
                "halted" => WaitForDesktopStepActivity.OutcomeBlocked,
                "escalated" => WaitForDesktopStepActivity.OutcomeFailed,
                _ => WaitForDesktopStepActivity.OutcomeSucceeded,
            }), BrainCellWire.Serialize(new StepReceipt { Status = status, Result = result })));

    [Test]
    public void The_step_is_a_request_for_one_child_and_no_turn()
    {
        var state = Stored(Start(Sub("run", "sample-child", inputs: """{"target": "docs"}""")));
        var child = WaitForDesktopStepActivity.SubFlowOf(CatalogFlowPolicy.StepJsonFor(state));
        (child!.WorkflowId, child.Role).Should().Be(("sample-child", "developer"));
        child.Inputs.Should().Equal(new Dictionary<string, string> { ["target"] = "docs" });
        WaitForDesktopStepActivity.SubFlowOf(CatalogFlowPolicy.StepJsonFor(Start(S("a")))).Should().BeNull();
    }

    // ── where the run goes ──────────────────────────────────────────────

    private const string Outcomes = """ "routes": {"found": {"goto": "b"}, "completed": "next", "escalated": "ask", "halted": "halt"} """;

    [Test]
    public void The_childs_outcome_picks_the_route()
    {
        CatalogFlowState At() => Start(Sub("run", "sample-child", Outcomes), S("a"), S("b"));
        Ended(At(), "found").CurrentStageId.Should().Be("b");
        Ended(At(), "completed").CurrentStageId.Should().Be("a");
        Ended(At(), "escalated").PendingAsk!.ReasonCode.Should().Be("child_escalated");
        var halted = Ended(At(), "halted");
        (halted.TerminalKind, halted.ReasonCode).Should().Be((DesktopDirectiveKinds.Halt, "halted_by_flow"));
    }

    [Test]
    public void Going_back_for_a_revision_never_passes_a_child()
    {
        Refused("cannot go back over a stage with sub_flow", "", S("a"), Sub("run", "sample-child"), S("check", """ "on_revise_stage": "a" """));
        Refused("cannot go back over a stage with sub_flow", "", Sub("run", "sample-child"), S("check", """ "on_revise_stage": "run" """));
        Accepted("", Sub("run", "sample-child"), S("a"), S("check", """ "on_revise_stage": "a" """));
    }

    [Test]
    public void An_outcome_without_a_route_counts_as_escalated()
        => Ended(Start(Sub("run", "sample-child", Outcomes), S("a"), S("b")), "other").PendingAsk!.ReasonCode.Should().Be("child_escalated");

    [Test]
    public void Without_routes_only_a_completed_child_passes_and_it_never_runs_again()
    {
        CatalogFlowState At() => Start(Sub("run", "sample-child", """ "max_retries": 5 """), S("b"));
        Ended(At(), "completed").CurrentStageId.Should().Be("b");
        foreach (var (result, reason) in new[] { ("escalated", "child_escalated"), ("halted", "child_halted") })
        {
            var end = Ended(At(), result);
            (end.TerminalKind, end.ReasonCode, end.Steps).Should().Be((DesktopDirectiveKinds.Escalate, reason, 1));
        }
    }

    [Test]
    public void Without_routes_a_child_that_did_not_finish_goes_to_the_undo()
        => Ended(Start(Sub("run", "sample-child", """ "on_fail": {"goto": "u"} """), S("u", """ "only_on_fail": true """)), "escalated")
            .CurrentStageId.Should().Be("u");

    [Test]
    public void A_lost_client_ends_the_run()
    {
        var end = Stored(CatalogFlowPolicy.Advance(Start(Sub("run", "sample-child", Outcomes), S("a"), S("b")), WaitForDesktopStepActivity.OutcomeExpired, null));
        (end.TerminalKind, end.ReasonCode).Should().Be((DesktopDirectiveKinds.Halt, "run_expired"));
    }

    [Test]
    public void A_child_costs_one_step_of_the_parents_cap()
    {
        var state = Start(""" "max_steps": 2 """, 1, Sub("run", "sample-child"), S("b"), S("c"));
        state = Ended(state, "completed");
        state.Steps.Should().Be(1);
        state = Stored(CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer })));
        state.ReasonCode.Should().Be("step_budget_exhausted");
    }

    [Test]
    public void A_later_stage_names_the_child_it_reads()
        => CatalogFlowPolicy.StepFor(Ended(Start(Sub("run", "sample-child"), S("b", """ "reads_stages": ["run"] """)), "completed"))
            .ReadsStages.Should().Equal("run");

    // ── depth ───────────────────────────────────────────────────────────

    [Test]
    public void At_the_third_level_a_child_is_not_started()
    {
        WaitForDesktopStepActivity.SubFlowOf(CatalogFlowPolicy.StepJsonFor(Start("", 2, Sub("run", "sample-child")))).Should().NotBeNull();
        foreach (var fields in new[] { "", Plain })
        {
            var end = Start("", 3, Sub("run", "sample-child", fields), S("b"));
            (end.TerminalKind, end.ReasonCode, end.Steps).Should().Be((DesktopDirectiveKinds.Halt, "depth_limit", 1));
        }
        // Also when the run gets there later.
        CatalogFlowPolicy.ApplyHumanResponse(Start("", 3, Gate("g"), Sub("run", "sample-child")), false, "approve").ReasonCode.Should().Be("depth_limit");
    }

    [Test]
    public void The_depth_limit_takes_its_route()
    {
        var state = Start("", 3, Sub("run", "sample-child", """ "routes": {"completed": "next", "escalated": "escalate", "halted": "halt", "depth_limit": {"goto": "b"}} """), S("a"), S("b"));
        (state.CurrentStageId, state.StagesWithResult.Count).Should().Be(("b", 0));
    }

    // ── the child's own ending ──────────────────────────────────────────

    [Test]
    public void The_ending_carries_the_declared_outcome()
    {
        CatalogFlowState End(string route, string more = "") => Stored(CatalogFlowPolicy.Advance(
            Start(""" "outcomes": {"found": "complete", "declined": "escalate"} """, 1, S("a", $"\"routes\": {{\"pass\": {route}}}{more}")),
            WaitForDesktopStepActivity.OutcomeSucceeded,
            BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer })));

        CatalogFlowPolicy.TerminalDirective(End(""" {"end": "found"} """)).FlowOutcome.Should().Be("found");
        CatalogFlowPolicy.TerminalDirective(End(""" {"end": "declined"} """)).FlowOutcome.Should().Be("declined");
        CatalogFlowPolicy.TerminalDirective(End("\"next\"")).FlowOutcome.Should().BeNull();
        CatalogFlowPolicy.TerminalDirective(End("\"halt\"")).FlowOutcome.Should().BeNull();
    }
}
