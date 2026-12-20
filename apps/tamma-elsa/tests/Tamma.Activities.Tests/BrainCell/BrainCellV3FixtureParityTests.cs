using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// D14-1.AC1: the protocol v3 wire fixtures shared with Desktop (<c>tamma-brain-client</c>), and
/// to be shared with TammaBrain (<c>tamma-brain-protocol</c>, no parity test there yet), parse here and serialize back to the same JSON, and
/// every body in <c>invalid/</c> is refused. The files in <c>Fixtures/protocol_v3</c> are copied
/// unchanged from Desktop's <c>crates/tamma-brain-client/tests/fixtures/protocol_v3</c>.
/// </summary>
[TestFixture]
public class BrainCellV3FixtureParityTests
{
    private static string Dir => Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "protocol_v3");

    /// <summary>Bodies only the gateway's public API carries (Elsa sees their internal forms).</summary>
    private static readonly string[] GatewayOnly =
    {
        "start_run_request_v3.json",
        "start_run_response_v3_execute.json",
        "start_run_response_v3_preflight_wait.json",
        "next_step_response_v3.json",
        "cancel_run_request_v3.json",
        // The public decision carries the gateway's step_seq; Elsa returns the internal one.
        "intervene_response.json",
    };

    private static readonly (string File, Type Type)[] Shared =
    {
        ("client_start_facts.json", typeof(ClientStartFacts)),
        ("step_receipt_v3_facts.json", typeof(StepReceipt)),
        ("step_receipt_v3_hygiene.json", typeof(StepReceipt)),
        ("fire_trigger_request_repo_pulled.json", typeof(FireTriggerRequest)),
        ("fire_trigger_request_queued_work.json", typeof(FireTriggerRequest)),
        ("trigger_decision_attach_existing.json", typeof(InternalCellTriggerDecision)),
        ("trigger_decision_queued.json", typeof(InternalCellTriggerDecision)),
        ("trigger_decision_deferred.json", typeof(InternalCellTriggerDecision)),
        ("trigger_decision_no_op.json", typeof(InternalCellTriggerDecision)),
        ("pending_triggers_request.json", typeof(PendingTriggersRequest)),
        ("pending_triggers_response.json", typeof(PendingTriggersResponse)),
        ("intervene_request.json", typeof(InterveneRequest)),
        ("exact_calls_v3.json", typeof(List<ExactCall>)),
    };

    private static IEnumerable<TestCaseData> SharedCases()
        => Shared.Select(s => new TestCaseData(s.File, s.Type).SetName($"Round_trips_{s.File}"));

    [TestCaseSource(nameof(SharedCases))]
    public void Shared_fixture_round_trips_unchanged(string file, Type type)
    {
        var text = File.ReadAllText(Path.Combine(Dir, file));
        var parsed = JsonSerializer.Deserialize(text, type, BrainCellWire.Options);
        parsed.Should().NotBeNull();
        var back = DropEmptyDocuments(JsonNode.Parse(JsonSerializer.Serialize(parsed, type, BrainCellWire.Options)));
        JsonNode.DeepEquals(back, JsonNode.Parse(text)).Should().BeTrue(
            $"{file} must serialize back to itself, got {back!.ToJsonString()}");
    }

    /// <summary>
    /// The gateway and Elsa always write a receipt's <c>documents</c> (an empty list included);
    /// Desktop leaves an empty one out. Both read either form the same, so it is not a difference.
    /// </summary>
    private static JsonNode? DropEmptyDocuments(JsonNode? node)
    {
        if (node is JsonObject o && o["documents"] is JsonArray { Count: 0 })
        {
            o.Remove("documents");
        }
        return node;
    }

    /// <summary>
    /// <c>cancel_run_request_v3</c> is the gateway's public body (it carries the run token), so it
    /// is gateway-only; its v3 field <c>stopped_hygiene_seq</c> reaches Elsa on the internal
    /// cancel. That body keeps the fixture's value and writes it back unchanged.
    /// </summary>
    [Test]
    public void Cancel_carries_the_fixtures_stopped_hygiene_seq_through_the_internal_body()
    {
        var pub = JsonNode.Parse(File.ReadAllText(Path.Combine(Dir, "cancel_run_request_v3.json")))!.AsObject();
        var seq = pub["stopped_hygiene_seq"]!.GetValue<ulong>();
        var caller = new InternalCaller { TenantId = "t1", SeatId = "s1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
        var body = new JsonObject
        {
            ["run_id"] = "wf-run-1",
            ["caller"] = JsonSerializer.SerializeToNode(caller, BrainCellWire.Options),
            ["elsa_instance_id"] = "elsa-1",
            ["stopped_hygiene_seq"] = seq,
        };
        var parsed = BrainCellWire.Deserialize<InternalCellCancelRequest>(body.ToJsonString());
        parsed!.StoppedHygieneSeq.Should().Be(seq);
        var back = JsonNode.Parse(JsonSerializer.Serialize(parsed, BrainCellWire.Options));
        JsonNode.DeepEquals(back, body).Should().BeTrue($"the cancel must serialize back to itself, got {back!.ToJsonString()}");

        // Absent stays absent.
        body.Remove("stopped_hygiene_seq");
        var plain = BrainCellWire.Deserialize<InternalCellCancelRequest>(body.ToJsonString());
        plain!.StoppedHygieneSeq.Should().BeNull();
        JsonNode.Parse(JsonSerializer.Serialize(plain, BrainCellWire.Options))!.AsObject()
            .ContainsKey("stopped_hygiene_seq").Should().BeFalse();
    }

    [Test]
    public void Every_fixture_is_either_shared_or_gateway_only()
    {
        var known = Shared.Select(s => s.File).Concat(GatewayOnly).ToHashSet();
        foreach (var path in Directory.GetFiles(Dir, "*.json"))
        {
            known.Should().Contain(Path.GetFileName(path));
        }
    }

    private static readonly (string File, Func<string, bool> Accepted)[] Invalid =
    {
        ("client_start_facts_dial_101.json", Parses<ClientStartFacts>),
        ("client_start_facts_dial_255.json", Parses<ClientStartFacts>),
        ("client_start_facts_unknown_field.json", Parses<ClientStartFacts>),
        ("step_receipt_dial_101.json", Parses<StepReceipt>),
        ("step_receipt_dial_255.json", Parses<StepReceipt>),
        ("fire_trigger_repo_pulled_without_pull_facts.json", FireAccepted),
        ("fire_trigger_project_added_with_pull_facts.json", FireAccepted),
        ("fire_trigger_empty_client_request_id.json", FireAccepted),
        ("fire_trigger_missing_client_request_id.json", FireAccepted),
        ("fire_trigger_dial_101.json", FireAccepted),
        ("pull_facts_unknown_field.json", FireAccepted),
        ("pull_facts_missing_source.json", FireAccepted),
    };

    private static IEnumerable<TestCaseData> InvalidCases()
        => Invalid.Select(i => new TestCaseData(i.File).SetName($"Refuses_{i.File}"));

    [TestCaseSource(nameof(InvalidCases))]
    public void Invalid_fixture_is_refused(string file)
    {
        var text = File.ReadAllText(Path.Combine(Dir, "invalid", file));
        Invalid.Single(i => i.File == file).Accepted(text).Should().BeFalse($"{file} must be refused");
    }

    [Test]
    public void Every_invalid_fixture_is_checked()
    {
        var known = Invalid.Select(i => i.File).ToHashSet();
        foreach (var path in Directory.GetFiles(Path.Combine(Dir, "invalid"), "*.json"))
        {
            known.Should().Contain(Path.GetFileName(path));
        }
    }

    private static bool Parses<T>(string text)
    {
        try
        {
            return BrainCellWire.Deserialize<T>(text) is not null;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool FireAccepted(string text)
    {
        try
        {
            var fire = BrainCellWire.Deserialize<FireTriggerRequest>(text);
            return fire is not null && BrainCellValidation.ValidateFireTrigger(fire) is null;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}
