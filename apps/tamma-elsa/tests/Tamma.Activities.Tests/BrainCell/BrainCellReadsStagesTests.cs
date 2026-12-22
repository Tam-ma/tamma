using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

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
