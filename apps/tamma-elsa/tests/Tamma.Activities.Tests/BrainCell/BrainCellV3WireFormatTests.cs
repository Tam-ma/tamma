using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>D14-1 / D15-1: protocol v3 wire shapes, strict validation and the 15 canonical roles.</summary>
[TestFixture]
public class BrainCellV3WireFormatTests
{
    private const string Ctx = "\"run_context\":{\"device_id\":\"dev-1\",\"thread_id\":\"th-1\",\"origin\":\"chat\"}";

    [Test]
    public void Capability_constants_match_the_rust_spelling()
    {
        new[]
        {
            BrainCellCapabilities.FullV3, BrainCellCapabilities.Narration, BrainCellCapabilities.Intervene,
            BrainCellCapabilities.DoneFacts, BrainCellCapabilities.ProjectProbe, BrainCellCapabilities.NewProject,
        }.Should().Equal("full_v3", "narration", "intervene", "done_facts", "project_probe", "new_project");
    }

    [TestCase(BrainRole.Orchestrator, "orchestrator")]
    [TestCase(BrainRole.ProductOwner, "product_owner")]
    [TestCase(BrainRole.Developer, "developer")]
    [TestCase(BrainRole.Devops, "devops")]
    [TestCase(BrainRole.Sre, "sre")]
    [TestCase(BrainRole.Tester, "tester")]
    [TestCase(BrainRole.Architect, "architect")]
    [TestCase(BrainRole.Reviewer, "reviewer")]
    [TestCase(BrainRole.Pentester, "pentester")]
    [TestCase(BrainRole.TechWriter, "tech_writer")]
    [TestCase(BrainRole.UxDesigner, "ux_designer")]
    [TestCase(BrainRole.Researcher, "researcher")]
    [TestCase(BrainRole.Dba, "dba")]
    [TestCase(BrainRole.ScrumMaster, "scrum_master")]
    [TestCase(BrainRole.Support, "support")]
    public void Canonical_role_round_trips(BrainRole role, string wire)
    {
        BrainCellWire.Serialize(role).Should().Be($"\"{wire}\"");
        BrainCellWire.Deserialize<BrainRole>($"\"{wire}\"").Should().Be(role);
        BrainRoles.Canonical.Should().Contain(role);
    }

    [Test]
    public void There_are_fifteen_canonical_roles()
        => BrainRoles.Canonical.Should().HaveCount(15).And.OnlyHaveUniqueItems();

    [TestCase("planner", BrainRole.Planner)]
    [TestCase("implementer", BrainRole.Implementer)]
    [TestCase("repairer", BrainRole.Repairer)]
    public void Legacy_roles_still_parse_for_v1_v2(string wire, BrainRole role)
        => BrainCellWire.Deserialize<BrainRole>($"\"{wire}\"").Should().Be(role);

    [TestCase("triager")]
    [TestCase("wizard")]
    public void Triager_and_unknown_roles_are_rejected(string wire)
    {
        var act = () => BrainCellWire.Deserialize<BrainRole>($"\"{wire}\"");
        act.Should().Throw<JsonException>();
        BrainRoles.TryParseWire(wire, out _).Should().BeFalse();
    }

    [TestCase(0)]
    [TestCase(50)]
    [TestCase(100)]
    public void Autonomy_dial_in_range_is_kept_exactly(int dial)
    {
        var facts = BrainCellWire.Deserialize<ClientStartFacts>($"{{\"autonomy_dial\":{dial}}}");
        facts.AutonomyDial.Should().Be((byte)dial);
        BrainCellWire.Serialize(facts).Should().Be($"{{\"autonomy_dial\":{dial}}}");
    }

    [TestCase(101)]
    [TestCase(255)]
    [TestCase(256)]
    [TestCase(-1)]
    public void Autonomy_dial_out_of_range_is_rejected_never_clamped(int dial)
    {
        var facts = () => BrainCellWire.Deserialize<ClientStartFacts>($"{{\"autonomy_dial\":{dial}}}");
        facts.Should().Throw<JsonException>();
        var receipt = () => BrainCellWire.Deserialize<StepReceipt>($"{{\"status\":\"succeeded\",\"autonomy_dial\":{dial}}}");
        receipt.Should().Throw<JsonException>();
    }

    [Test]
    public void Step_receipt_carries_executed_role_hygiene_and_dial()
    {
        var json = "{\"status\":\"succeeded\",\"executed_role\":\"pentester\",\"autonomy_dial\":40,"
                   + "\"hygiene\":{\"outcome\":\"applied\",\"rules_added\":2}}";
        var r = BrainCellWire.Deserialize<StepReceipt>(json);
        r.ExecutedRole.Should().Be(BrainRole.Pentester);
        r.AutonomyDial.Should().Be(40);
        r.Hygiene!.Outcome.Should().Be("applied");
        r.Hygiene.RulesAdded.Should().Be(2u);
        var back = BrainCellWire.Serialize(r);
        back.Should().Contain("\"executed_role\":\"pentester\"").And.Contain("\"autonomy_dial\":40").And.Contain("\"rules_added\":2");
    }

    [Test]
    public void Receipt_without_executed_role_omits_it()
        => BrainCellWire.Serialize(new StepReceipt { Status = ReceiptStatus.Succeeded })
            .Should().NotContain("executed_role");

    [Test]
    public void Step_review_vote_output_schema_and_labels_are_on_the_wire_only_when_set()
    {
        var step = DesktopTriagePolicy.StepFor(DesktopTriagePolicy.Initial("""{"title":"x","labels":[]}""", "v3"));
        var plain = BrainCellWire.Serialize(step);
        plain.Should().NotContain("review_vote").And.NotContain("output_schema").And.NotContain("\"labels\"");

        var withLabels = new InternalStep
        {
            StageId = DesktopTriagePolicy.WriteLabels,
            Role = BrainRole.Orchestrator,
            RecommendedTier = ModelTier.Fast,
            Brief = "write labels",
            Labels = ["tamma:backend-bug", "tamma:p1", "tamma:auto"],
        };
        var wire = BrainCellWire.Serialize(withLabels);
        wire.Should().Contain("\"labels\":[\"tamma:backend-bug\",\"tamma:p1\",\"tamma:auto\"]");
        var back = BrainCellWire.Deserialize<InternalStep>(wire);
        back.Labels.Should().Equal("tamma:backend-bug", "tamma:p1", "tamma:auto");
    }

    [Test]
    public void Fire_trigger_needs_a_client_request_id()
    {
        Validate("\"trigger\":\"project_opened\"," + Ctx + ",\"client_request_id\":\"  \"").Should().Be("invalid_client_request_id");
        Validate("\"trigger\":\"project_opened\"," + Ctx + ",\"client_request_id\":\"req-1\"").Should().BeNull();
    }

    [Test]
    public void Fire_trigger_needs_pull_facts_iff_repo_pulled()
    {
        const string pull = ",\"pull_facts\":{\"source\":\"live_pull\",\"commits_received\":1,\"files_changed\":1,"
                            + "\"ignore_files_changed\":true,\"hygiene_relevant_files_changed\":false,\"tracked_files_added\":false,\"hygiene_seq\":1}";
        Validate("\"trigger\":\"repo_pulled\"," + Ctx + ",\"client_request_id\":\"r\"").Should().Be("pull_facts_required");
        Validate("\"trigger\":\"repo_pulled\"," + Ctx + ",\"client_request_id\":\"r\"" + pull).Should().BeNull();
        Validate("\"trigger\":\"project_opened\"," + Ctx + ",\"client_request_id\":\"r\"" + pull).Should().Be("pull_facts_forbidden");
    }

    [Test]
    public void Fire_trigger_missing_client_request_id_is_a_bad_body()
    {
        var act = () => BrainCellWire.Deserialize<FireTriggerRequest>("{\"trigger\":\"project_opened\"," + Ctx + "}");
        act.Should().Throw<JsonException>();
    }

    private static string? Validate(string body)
        => BrainCellValidation.ValidateFireTrigger(BrainCellWire.Deserialize<FireTriggerRequest>("{" + body + "}"));
}
