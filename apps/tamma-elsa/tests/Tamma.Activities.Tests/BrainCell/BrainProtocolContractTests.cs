using System.Reflection;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The contract file shared with the gateway (tamma-brain) and Desktop: every example in it is
/// read here and written back unchanged, and every step field and call type this cell can send
/// has an example. A field added on one side only fails that side's CI, instead of being dropped
/// on the way to the client. See <c>Fixtures/contract/README.md</c> for how to change the file.
/// </summary>
[TestFixture]
public class BrainProtocolContractTests
{
    /// <summary>SHA-256 of the file at the tamma-brain commit named in the README.</summary>
    private const string PinnedSha256 = "638b81a19588d48050b6ddfb37fc4014d247ff204ac1e177ee460af563489cfc";

    private static readonly string FilePath = Path.Combine(
        AppContext.BaseDirectory, "BrainCell", "Fixtures", "contract", "brain-protocol-contract.v1.json");

    private static JsonObject Contract() => JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();

    private static IEnumerable<TestCaseData> Examples()
    {
        foreach (var (section, type) in new[]
                 {
                     ("exact_calls", typeof(ExactCall)),
                     ("steps", typeof(InternalStep)),
                     ("escalations", typeof(EscalationDirective)),
                 })
        {
            var items = Contract()[section]!.AsArray();
            for (var i = 0; i < items.Count; i++)
                yield return new TestCaseData(items[i]!.ToJsonString(), type).SetName($"Contract_{section}_{i}_round_trips");
        }
    }

    [TestCaseSource(nameof(Examples))]
    public void Example_round_trips_unchanged(string json, Type type)
    {
        var parsed = JsonSerializer.Deserialize(json, type, BrainCellWire.Options);
        var back = JsonNode.Parse(JsonSerializer.Serialize(parsed, type, BrainCellWire.Options));
        JsonNode.DeepEquals(back, JsonNode.Parse(json)).Should().BeTrue($"{json} came back as {back!.ToJsonString()}");
    }

    [Test]
    public void Every_step_field_this_cell_can_send_is_in_the_contract()
    {
        var sent = typeof(InternalStep).GetProperties()
            .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name ?? p.Name);
        var agreed = Contract()["steps"]!.AsArray().SelectMany(s => s!.AsObject().Select(f => f.Key)).Distinct();
        sent.Should().BeEquivalentTo(agreed);
    }

    [Test]
    public void Every_call_type_this_cell_can_send_is_in_the_contract()
    {
        var sent = typeof(ExactCall).GetNestedTypes().Where(t => t.IsSubclassOf(typeof(ExactCall)));
        var agreed = Contract()["exact_calls"]!.AsArray()
            .Select(c => JsonSerializer.Deserialize<ExactCall>(c!.ToJsonString(), BrainCellWire.Options)!.GetType())
            .Distinct();
        sent.Should().BeEquivalentTo(agreed);
    }

    /// <summary>Each optional field of a call has an example that sets it.</summary>
    [Test]
    public void Every_call_field_this_cell_can_send_is_in_the_contract()
    {
        var calls = Contract()["exact_calls"]!.AsArray()
            .Select(c => JsonSerializer.Deserialize<ExactCall>(c!.ToJsonString(), BrainCellWire.Options)!)
            .ToLookup(c => c.GetType());
        foreach (var type in typeof(ExactCall).GetNestedTypes().Where(t => t.IsSubclassOf(typeof(ExactCall))))
        foreach (var field in type.GetProperties(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly))
            calls[type].Any(c => field.GetValue(c) is not null).Should().BeTrue($"no example sets {type.Name}.{field.Name}");
    }

    [Test]
    public void The_unknown_call_type_is_refused()
    {
        var call = Contract()["unknown_exact_call"]!["call"]!.ToJsonString();
        var read = () => JsonSerializer.Deserialize<ExactCall>(call, BrainCellWire.Options);
        read.Should().Throw<JsonException>();
    }

    [Test]
    public void The_file_is_the_pinned_copy()
        => Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(FilePath))).ToLowerInvariant()
            .Should().Be(PinnedSha256, "the file is changed in tamma-brain first, then copied here");
}
