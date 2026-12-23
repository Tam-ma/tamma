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
    public void A_tool_that_edits_files_contradicts_it(string tool)
        => Refused("read_only cannot be used with write or edit", "", S("a", $"{ReadOnly}, \"allowed_tools\": [\"read\", \"{tool}\"]"));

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
    public void A_step_and_a_spec_without_it_are_what_they_were()
    {
        var s = Begin(null, "", S("a", Shell));
        CatalogFlowPolicy.StepJsonFor(s).Should().Be(
            """{"stage_id":"a","role":"developer","recommended_tier":"balanced","brief":"a","acceptance_checks":[],"exact_calls":[{"type":"provider_turn","role":"developer","tier":"balanced","allowed_tools":["read","bash"]}],"max_retries":0}""");
        System.Text.Json.JsonSerializer.Serialize(s).Should().NotContain("read_only", "a run saved by engine 16 goes on unchanged");
    }

    // ── the start ───────────────────────────────────────────────────────

    [Test]
    public async Task A_client_that_does_not_know_it_starts_no_run([Values] bool inChild)
    {
        var looks = Flow("", S("look", Looks));
        await using var cell = await BuildCellAsync(CellPool.Saas, inChild
            ? new[] { SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-child"))), SampleSubFlows.File("sample-child", looks) }
            : new[] { SampleSubFlows.File("plan", looks) });

        var request = StartRequest("plan", CellPool.Saas);
        Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(params string[] capabilities)
        {
            // One run id: the last start is the same run, sent again.
            request.Capabilities!.Clear();
            request.Capabilities.AddRange(capabilities.Prepend(BrainCellCapabilities.FullV3));
            return cell.Bridge(b => b.StartAsync(request, default));
        }
        static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));

        NeedsUpdate(await StartAsync());
        var started = await StartAsync("read_only_steps");
        started.Ok.Should().BeTrue(started.Error);
        if (!inChild) ((InternalCellDecision.Execute)started.Value!.Decision).Step.ReadOnly.Should().BeTrue();
        NeedsUpdate(await StartAsync());
    }
}
