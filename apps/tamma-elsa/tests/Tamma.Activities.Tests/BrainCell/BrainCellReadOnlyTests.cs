using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellForEachTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A stage whose model turn may only read (<c>read_only</c>), engine 17.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellReadOnlyTests
{
    private const string ReadOnly = """ "read_only": true """;
    private const string Shell = """ "allowed_tools": ["read", "bash"] """;
    private const string Looks = ReadOnly + "," + Shell;
    private const string Push = """{"type": "git_action", "key": "push"}""";

    // ── the checker ─────────────────────────────────────────────────────

    [Test]
    public void A_stage_with_a_model_turn_may_be_read_only()
    {
        Accepted("", S("a", ReadOnly));
        Accepted("", S("a", Looks));
        Accepted("", S("a", Looks, "review_vote"));
        Accepted("", S("a", ReadOnly + """, "brief": "Look.", "prompt": {"role": "devops", "action": "look"} """));
        Accepted("", S("list"), Each("each", "list", Looks));
        Accepted("", BrainCellCallTests.After("a", Push, Looks));
    }

    [Test]
    public void A_stage_without_one_may_not()
    {
        foreach (var kind in new[] { "gate", "bookkeeping" })
            Refused("read_only is only allowed on work and review_vote stages", "", S("a", ReadOnly, kind));
        Refused("read_only is only allowed on", "", S("a", $"{ReadOnly}, \"call\": {Push}", "bookkeeping"));
        Refused("read_only cannot be used with sub_flow", "", S("a"), Sub("b", "sample-child", $"{ReadOnly}, {Plain}"));
    }

    [Test]
    public void It_is_true_or_left_out()
    {
        foreach (var value in new[] { "false", "null" }) Refused("read_only is true or left out", "", S("a", $"\"read_only\": {value}"));
        foreach (var value in new[] { "\"true\"", "1", "{}", "[]" }) Refused("catalog spec JSON is invalid", "", S("a", $"\"read_only\": {value}"));
    }

    [TestCase("write")]
    [TestCase("edit")]
    [TestCase("Edit")]
    [TestCase("something-new")]
    [TestCase("Read")]
    [TestCase(" bash")]
    [TestCase("git_write")]
    [TestCase("forge_write")]
    public void Only_tools_known_to_read_and_the_shell_go_with_it(string tool)
        => Refused("with read_only, allowed_tools has only read, grep, glob, bash, git_read, forge_read, tracker_read", "", S("a", $"{ReadOnly}, \"allowed_tools\": [\"read\", \"{tool}\"]"));

    [Test]
    public void A_step_that_only_reads_has_no_action_to_prove_or_approve()
    {
        Accepted("", S("a", """ "read_only": true, "allowed_tools": ["read", "grep", "glob", "bash", "git_read", "forge_read", "tracker_read"] """));
        Refused("read_only cannot be used with proof_kind action_done", "", S("a", $"{Looks}, \"proof_kind\": \"action_done\""));
        Refused("read_only cannot be used with human_approval_action", "", S("a", $"{Looks}, \"human_approval_action\": \"prod.deploy\""));
        Refused("read_only cannot be used with action_key", "", S("a", $"{Looks}, \"action_key\": \"close\""));
        foreach (var proof in new[] { "tests_passed", "lint_passed", "tests_and_lint" }) Accepted("", S("a", $"{Looks}, \"proof_kind\": \"{proof}\""));
    }

    [Test]
    public void A_shell_that_may_only_read_can_be_repeated()
    {
        string Loop(string fields) => Flow("", S("list"), Each("each", "list", fields), S("check", """ "on_revise_stage": "each" """));
        CatalogFlowPolicy.ValidateSpec(Loop(Shell)).Should().Contain(e => e.Contains("for_each that changes something"));
        CatalogFlowPolicy.ValidateSpec(Loop(Looks)).Should().BeEmpty();
    }

    [Test]
    public void The_calls_after_it_still_count_as_changes()
    {
        static bool Outside(string stage) => CatalogFlowPolicy.ReachesOutside(CatalogFlowPolicy.ParseSpec(Flow("", stage)).Stages[0]);
        Outside(S("a", Shell)).Should().BeTrue();
        Outside(S("a", Looks)).Should().BeFalse();
        Outside(S("a", ReadOnly + """, "allowed_tools": ["git_read", "forge_read", "tracker_read"] """)).Should().BeFalse();
        Outside(BrainCellCallTests.After("a", Push, Looks)).Should().BeTrue();
    }

    [Test]
    public void Only_a_flow_with_it_needs_engine_17()
    {
        var spec = Flow("", S("a", ReadOnly));
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(17);
        CatalogFlowPolicy.RequiredEngine(Flow("", S("a", Shell))).Should().Be(1);
        BrainEngine.ApiVersion.Should().BeGreaterThanOrEqualTo(17);

        var file = SampleSubFlows.File("sample", spec);
        BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems.Should().BeEmpty();
        BrainFlowValidator.Read(file.Json.Replace("\\u003E=17", ">=16"), file.Path, BrainFlowLoader.PrivateServices()).Problems
            .Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
    }

    // ── the step ────────────────────────────────────────────────────────

    private static JsonObject Step(CatalogFlowState s) => JsonNode.Parse(CatalogFlowPolicy.StepJsonFor(s)!)!.AsObject();

    [Test]
    public void The_step_says_so_on_every_attempt_and_the_next_one_does_not()
    {
        var s = Begin(null, "", S("a", Looks + """, "max_retries": 1 """), S("b", Shell));
        Step(s)["read_only"]!.ToJsonString().Should().Be("true");
        s = Fail(s);
        Step(s)["read_only"]!.ToJsonString().Should().Be("true");
        Step(Send(s)).ContainsKey("read_only").Should().BeFalse();
    }

    [Test]
    public void A_revise_round_an_undo_a_finally_stage_and_a_step_per_target_say_so()
    {
        static void Marked(CatalogFlowState s, string stage)
            => ((string?)Step(s)["stage_id"], Step(s)["read_only"]?.ToJsonString()).Should().Be((stage, "true"));

        Marked(Send(Send(Begin(null, "", S("a", Looks), S("check", """ "on_revise_stage": "a" """))), ReceiptStatus.NeedsRevision), "a");
        Marked(Send(Begin(null, "", S("list"), Each("each", "list", Looks))), "each");

        var s = Fail(Begin(null, "", S("a", """ "on_fail": {"goto": "undo"} """), S("undo", Looks + """, "only_on_fail": true """), S("last", Looks + """, "finally": true """)));
        Marked(s, "undo");
        Marked(Send(s), "last");
    }

    [Test]
    public void A_step_and_a_spec_without_it_are_what_they_were()
    {
        var s = Begin(null, "", S("a", Shell));
        CatalogFlowPolicy.StepJsonFor(s).Should().Be(
            """{"stage_id":"a","role":"developer","recommended_tier":"balanced","brief":"a","acceptance_checks":[],"exact_calls":[{"type":"provider_turn","role":"developer","tier":"balanced","allowed_tools":["read","bash"]}],"max_retries":0}""");
        System.Text.Json.JsonSerializer.Serialize(s).Should().NotContain("read_only", "a run saved by engine 16 goes on unchanged");
    }

    // ── the start ───────────────────────────────────────────────────────

    private const string RunId = "run-catalog";
    private const string PerTarget = """
        "for_each": {"from_stage": "first", "max": 2, "mode": "parallel"}, "routes": {"completed": "next", "escalated": "escalate", "halted": "halt"}
        """;

    /// <summary>The same run each time, so a second start is a replay.</summary>
    private static Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(TestCell cell, params string[] capabilities)
    {
        var r = StartRequest("plan", CellPool.Saas);
        return cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = RunId, Caller = r.Caller, WorkflowId = r.WorkflowId, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = capabilities.Prepend(BrainCellCapabilities.FullV3).ToList(), RunContext = r.RunContext,
        }, default));
    }

    private static BrainFlowFile Looking(string id) => SampleSubFlows.File(id, Flow("", S("look", Looks)));

    /// <summary>A <c>plan</c> whose only read_only stage is in the place <paramref name="where"/> says.</summary>
    private static BrainFlowFile[] Flows(string where) => where switch
    {
        "itself" => new[] { Looking("plan") },
        "child" => new[] { SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child", Plain))), Looking("sample-child") },
        "grandchild" => new[]
        {
            SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-middle", Plain))),
            SampleSubFlows.File("sample-middle", Flow("", S("first"), Sub("run", "sample-child", Plain))), Looking("sample-child"),
        },
        "child per target" => new[] { SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child", PerTarget))), Looking("sample-child") },
        _ => throw new ArgumentOutOfRangeException(nameof(where)),
    };

    [Test]
    public async Task A_client_that_does_not_know_it_starts_no_run([Values("itself", "child", "grandchild", "child per target")] string where)
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, Flows(where));
        static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));

        NeedsUpdate(await StartAsync(cell, "for_each_flows"));
        var started = await StartAsync(cell, "for_each_flows", "read_only_steps");
        started.Ok.Should().BeTrue(started.Error);
        NeedsUpdate(await StartAsync(cell, "for_each_flows"));
        (await StartAsync(cell, "for_each_flows", "read_only_steps")).Ok.Should().BeTrue();
    }

    [Test]
    public async Task A_childs_step_says_so([Values("child", "child per target")] string where)
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, Flows(where));
        var started = (await StartAsync(cell, "for_each_flows", "read_only_steps")).Value!;
        ((InternalCellDecision.Execute)started.Decision).Step.ReadOnly.Should().BeNull();

        var spawned = await cell.NextAsync(started, "first", new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = where == "child" ? null : 2,
        });
        var children = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(where == "child" ? 1 : 2).And.OnlyContain(c => c.Step.StageId == "look" && c.Step.ReadOnly == true);
    }

    [Test]
    public async Task A_run_saved_before_the_property_existed_can_be_started_again()
    {
        await using var cell = await BuildCellAsync(CellPool.Saas, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("first", Shell), Sub("run", "sample-child", Plain))), Leaf(),
        });
        var started = (await StartAsync(cell)).Value!;

        // A run without the field is saved as an engine 16 cell saved it.
        var saved = (await cell.ExportStateAsync(started.ElsaInstanceId)).Properties;
        saved.Should().NotContainKey(ElsaBrainCellBridgeService.PropReadOnlySteps);
        saved[ElsaBrainCellBridgeService.PropSubflows].ToString().Should().Contain("sample-child").And.NotContain("read_only");

        var again = await StartAsync(cell);
        again.Ok.Should().BeTrue(again.Error);
        (again.Value!.ElsaInstanceId, again.Value.BookmarkToken).Should().Be((started.ElsaInstanceId, started.BookmarkToken));
        ((InternalCellDecision.Execute)again.Value.Decision).Step.ReadOnly.Should().BeNull();
    }
}
