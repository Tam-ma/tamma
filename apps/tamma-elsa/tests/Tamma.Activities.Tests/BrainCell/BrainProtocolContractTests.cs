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
        var sent = typeof(ExactCall).Assembly.GetTypes().Where(t => !t.IsAbstract && t.IsSubclassOf(typeof(ExactCall)));
        var agreed = Values().OfType<ExactCall>().Select(c => c.GetType()).Distinct();
        sent.Should().BeEquivalentTo(agreed);
    }

    /// <summary>
    /// Every field of every object in a message, nested ones included, is set by some example. A field
    /// counts as set when it differs from its type's default, so one that is never written cannot pass.
    /// </summary>
    [Test]
    public void Every_field_this_cell_can_send_is_in_the_contract()
    {
        var examples = Values().ToLookup(v => v.GetType());
        var missing = examples
            .SelectMany(type => WireFields(type.Key)
                .Where(field => type.All(v => IsDefault(field, v)))
                .Select(field => $"{type.Key.Name}.{field.Name}"));
        missing.Should().BeEmpty("each needs an example in the contract file");
        examples.Select(t => t.Key).Should().Contain(new[]
        {
            typeof(NarrationCue), typeof(StepRetryPolicy), typeof(StepApprovalPolicy), typeof(CheckSpec),
            typeof(FileIssueCodeComment), typeof(EscalationDirective),
        });
    }

    private static bool IsDefault(PropertyInfo field, object owner)
    {
        var value = field.GetValue(owner);
        return value is null
            || (field.PropertyType.IsValueType && Nullable.GetUnderlyingType(field.PropertyType) is null
                && value.Equals(Activator.CreateInstance(field.PropertyType)));
    }

    private static IEnumerable<PropertyInfo> WireFields(Type type)
        => type.GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(p => p.GetIndexParameters().Length == 0);

    /// <summary>Every object in the parsed examples, nested ones included.</summary>
    private static List<object> Values()
    {
        var found = new List<object>();
        foreach (var example in Examples())
            Collect(JsonSerializer.Deserialize((string)example.Arguments[0]!, (Type)example.Arguments[1]!, BrainCellWire.Options));
        return found;

        void Collect(object? value)
        {
            if (value is null or string) return;
            if (value is System.Collections.IEnumerable items)
            {
                foreach (var item in items) Collect(item);
            }
            else if (value.GetType() is { IsClass: true } type && type.Assembly == typeof(ExactCall).Assembly)
            {
                found.Add(value);
                foreach (var field in WireFields(type)) Collect(field.GetValue(value));
            }
        }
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
