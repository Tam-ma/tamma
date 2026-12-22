using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// <c>reads_stages</c>: a stage names the stages whose output it needs, and the emitted step names
/// only those that have already returned a result.
/// </summary>
[TestFixture]
public class BrainCellReadsStagesTests
{
    private static CatalogStageSpec Stage(
        string id, string kind = CatalogStageKinds.Work, string role = "developer",
        string? onRevise = null, params string[] reads) => new()
    {
        StageId = id,
        Title = id,
        Role = role,
        Kind = kind,
        OnReviseStage = onRevise,
        ReadsStages = reads.Length == 0 ? null : reads.ToList(),
    };

    private static string Spec(params CatalogStageSpec[] stages)
        => JsonSerializer.Serialize(new CatalogFlowSpec { Stages = stages.ToList() });

    private static CatalogFlowState Pass(CatalogFlowState state)
        => CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeSucceeded, Receipt(state, ReceiptStatus.Succeeded, true));

    private static string Receipt(CatalogFlowState state, ReceiptStatus status, bool approved)
    {
        BrainCellFlowRegistry.TryParseCanonicalRole(state.CurrentStage!.Role, out var role).Should().BeTrue();
        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = status,
            ExecutedRole = role,
            ReviewApproved = state.CurrentStage.Kind == CatalogStageKinds.ReviewVote ? approved : null,
        });
    }

    [Test]
    public void Step_names_the_stages_it_reads()
    {
        var state = CatalogFlowPolicy.Initial("sample", Spec(
            Stage("research", role: "researcher"),
            Stage("plan", role: "architect"),
            Stage("apply", reads: new[] { "research", "plan" })));

        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().BeNull();
        state = Pass(Pass(state));

        var step = CatalogFlowPolicy.StepFor(state);
        step.ReadsStages.Should().Equal("research", "plan");
        BrainCellWire.Serialize(step).Should().Contain("\"reads_stages\":[\"research\",\"plan\"]");
    }

    [Test]
    public void Step_without_reads_leaves_the_field_off_the_wire()
        => BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(CatalogFlowPolicy.Initial("sample", Spec(Stage("only")))))
            .Should().NotContain("reads_stages");

    [Test]
    public void Rework_stage_reads_the_review_only_after_the_run_looped_back_from_it()
    {
        var state = CatalogFlowPolicy.Initial("sample", Spec(
            Stage("build", reads: new[] { "review" }),
            Stage("review", CatalogStageKinds.ReviewVote, "reviewer", onRevise: "build", "build")));

        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().BeNull();

        state = Pass(state);
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal("build");

        state = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeNeedsRevision,
            Receipt(state, ReceiptStatus.NeedsRevision, false));
        state.CurrentStageId.Should().Be("build");
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal("review");
    }

    [Test]
    public void State_keeps_what_ran_when_it_is_stored_and_read_back()
    {
        var state = Pass(CatalogFlowPolicy.Initial("sample", Spec(
            Stage("research", role: "researcher"), Stage("apply", reads: "research"))));

        var restored = JsonSerializer.Deserialize<CatalogFlowState>(
            JsonSerializer.Serialize(state, CatalogFlowPolicy.StateJson), CatalogFlowPolicy.StateJson)!;

        CatalogFlowPolicy.StepFor(restored).ReadsStages.Should().Equal("research");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void A_stage_the_run_jumped_over_is_still_named_so_the_client_sees_the_gap(bool stored)
    {
        // The review sends the run forward, past "extra".
        var state = CatalogFlowPolicy.Initial("sample", Spec(
            Stage("review", CatalogStageKinds.ReviewVote, "reviewer", onRevise: "fix"),
            Stage("extra"),
            Stage("ok", CatalogStageKinds.Gate),
            Stage("fix"),
            Stage("report", reads: new[] { "extra", "fix" })));

        state = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeNeedsRevision,
            Receipt(state, ReceiptStatus.NeedsRevision, false));
        if (stored)
            state = JsonSerializer.Deserialize<CatalogFlowState>(
                JsonSerializer.Serialize(state, CatalogFlowPolicy.StateJson), CatalogFlowPolicy.StateJson)!;
        state = Pass(state);

        state.CurrentStageId.Should().Be("report");
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().Equal("extra", "fix");
    }

    [Test]
    public void A_failed_try_is_not_a_result()
    {
        var state = CatalogFlowPolicy.Initial("sample", Spec(Stage("a"), Stage("b", reads: "a")));
        state = CatalogFlowPolicy.Advance(state, WaitForDesktopStepActivity.OutcomeFailed, Receipt(state, ReceiptStatus.Failed, true));

        state.CurrentStageId.Should().Be("a");
        state.StagesWithResult.Should().BeEmpty();
        CatalogFlowPolicy.StepFor(Pass(state)).ReadsStages.Should().Equal("a");
    }

    [Test]
    public void State_stored_before_the_field_existed_still_runs()
    {
        var node = JsonSerializer.SerializeToNode(
            CatalogFlowPolicy.Initial("sample", Spec(Stage("a"), Stage("b"))), CatalogFlowPolicy.StateJson)!.AsObject();
        node.Remove("stagesWithResult").Should().BeTrue();

        var state = Pass(node.Deserialize<CatalogFlowState>(CatalogFlowPolicy.StateJson)!);
        CatalogFlowPolicy.StepFor(state).ReadsStages.Should().BeNull();
    }

    [Test]
    public void Later_stage_may_be_read_when_two_revisions_lead_back()
    {
        var stages = new[]
        {
            Stage("a", reads: "c"),
            Stage("b", CatalogStageKinds.ReviewVote, "reviewer", onRevise: "a"),
            Stage("c", CatalogStageKinds.ReviewVote, "reviewer", onRevise: "b"),
        };
        CatalogFlowPolicy.ValidateSpec(Spec(stages)).Should().BeEmpty();
        CatalogFlowPolicy.ValidateSpec(JsonSerializer.Serialize(new CatalogFlowSpec { Stages = stages.ToList(), MaxReviseRounds = 1 }))
            .Should().ContainSingle(e => e.Contains("always runs later"));
    }

    [Test]
    public void Later_stage_is_refused_when_only_a_gate_names_the_way_back()
        => CatalogFlowPolicy.ValidateSpec(Spec(
                Stage("a", reads: "b"), Stage("b"), Stage("ok", CatalogStageKinds.Gate, onRevise: "a")))
            .Should().ContainSingle(e => e.Contains("always runs later"));

    /// <summary>The gateway takes no other ids, so a step of such a stage would never arrive.</summary>
    [Test]
    public void A_stage_id_is_ascii()
    {
        var longest = new string('a', 64);
        foreach (var id in new[] { "Draft.2_a-b:c", longest })
            CatalogFlowPolicy.ValidateSpec(Spec(Stage(id), Stage("b", reads: id))).Should().BeEmpty(id);
        foreach (var id in new[] { "café", "stage٣", "two words", " a", longest + "a" })
        {
            CatalogFlowPolicy.ValidateSpec(Spec(Stage(id))).Should().ContainSingle(id).Which.Should().StartWith("a stage_id has only ASCII letters");
            CatalogFlowPolicy.ValidateSpec(Spec(Stage(id), Stage("b", reads: id))).Should().Contain(e => e.Contains("reads_stages holds a value that is not a stage id"), id);
        }
    }

    [Test]
    public void A_name_that_is_not_an_id_is_refused_and_not_repeated()
    {
        const string text = "confidential notes";
        CatalogFlowPolicy.ValidateSpec(Spec(Stage(text), Stage("b", reads: text)))
            .Should().ContainSingle(e => e.Contains("not a stage id")).Which.Should().NotContain(text);
        CatalogFlowPolicy.ValidateSpec(Spec(Stage("a"), Stage("b", reads: new string[] { null! })))
            .Should().ContainSingle(e => e.Contains("not a stage id"));
    }

    [TestCase(true, 2, false)]
    [TestCase(true, 3, true)]
    [TestCase(false, 2, false)]
    [TestCase(false, 3, true)]
    public void A_definition_that_reads_stages_must_declare_engine_3(bool onWorkflow, int engine, bool accepted)
    {
        var plain = new CatalogFlowSpec { Stages = new List<CatalogStageSpec> { Stage("a"), Stage("b") } };
        var reading = Spec(Stage("a"), Stage("b", reads: "a"));
        var root = JsonNode.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson("plan", "Plan", new[] { "desktop" }, plain))!.AsObject();
        var props = root["customProperties"]!.AsObject();
        root["requires"]!["engine"] = $">={engine}";
        if (onWorkflow)
            props[BrainFlowKeys.CatalogSpec] = JsonNode.Parse(reading);
        else
            InitOf(root["root"])!["specJson"] = new JsonObject
            {
                ["typeName"] = "String",
                ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = reading },
            };

        var problems = BrainFlowValidator.Validate(BrainFlowCatalog.Parse(root.ToJsonString()), BrainFlowLoader.PrivateServices());

        if (accepted) problems.Should().BeEmpty();
        else problems.Should().ContainSingle().Which.Rule.Should().Be(BrainFlowValidator.EngineTooLow);
    }

    [Test]
    public void A_generated_definition_declares_the_engine_its_spec_needs()
        => BrainFlowCatalog.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson("plan", "Plan", new[] { "desktop" },
                new CatalogFlowSpec { Stages = new List<CatalogStageSpec> { Stage("a"), Stage("b", reads: "a") } }))
            .RequiresEngine.Should().Be(3);

    private static JsonObject? InitOf(JsonNode? node) => node switch
    {
        JsonObject o when o["type"]?.ToString() == CatalogFlowActivities.InitTypeName && o.ContainsKey("id") => o,
        JsonObject o => o.Select(p => InitOf(p.Value)).FirstOrDefault(f => f is not null),
        JsonArray a => a.Select(InitOf).FirstOrDefault(f => f is not null),
        _ => null,
    };

    [TestCase("missing", "does not match any stage_id")]
    [TestCase("apply", "must not name the stage itself")]
    [TestCase("ok", "is a gate, which has no output")]
    [TestCase("report", "always runs later")]
    public void Spec_refuses_a_read_that_can_never_have_output(string read, string expected)
        => CatalogFlowPolicy.ValidateSpec(Spec(
                Stage("ok", CatalogStageKinds.Gate), Stage("apply", reads: read), Stage("report")))
            .Should().ContainSingle(e => e.Contains(expected));

    [Test]
    public void Spec_refuses_repeats_too_many_reads_and_reads_on_a_gate()
    {
        CatalogFlowPolicy.ValidateSpec(Spec(Stage("a"), Stage("b", reads: new[] { "a", "a" })))
            .Should().ContainSingle(e => e.Contains("repeats 'a'"));

        var sources = Enumerable.Range(0, CatalogFlowPolicy.MaxReadsStages + 1).Select(i => $"s{i}").ToArray();
        CatalogFlowPolicy.ValidateSpec(Spec(sources.Select(s => Stage(s)).Append(Stage("last", reads: sources)).ToArray()))
            .Should().ContainSingle(e => e.Contains("more than 8 stages"));

        CatalogFlowPolicy.ValidateSpec(Spec(Stage("a"), Stage("ok", CatalogStageKinds.Gate, reads: "a")))
            .Should().ContainSingle(e => e.Contains("only allowed on work and review_vote"));
    }
}
