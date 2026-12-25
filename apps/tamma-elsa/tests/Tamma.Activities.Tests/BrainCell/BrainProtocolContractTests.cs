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
    private const string PinnedSha256 = "7bd39d6c9fe74911e37317c852e8a7d30e5ee1b011c3a3b4c69bd891e969308f";

    private static readonly string FilePath = Path.Combine(
        AppContext.BaseDirectory, "BrainCell", "Fixtures", "contract", "brain-protocol-contract.v1.json");

    private static JsonObject Contract() => JsonNode.Parse(File.ReadAllText(FilePath))!.AsObject();

    /// <summary>The parts of a step, whose every field needs an example.</summary>
    private static readonly (string, Type)[] StepSections =
    {
        ("exact_calls", typeof(ExactCall)),
        ("steps", typeof(InternalStep)),
        ("escalations", typeof(EscalationDirective)),
    };

    /// <summary>Everything the cell sends or receives; not every field of these has an example.</summary>
    private static readonly (string, Type)[] AllSections = StepSections.Concat(new[]
    {
        ("decisions", typeof(InternalCellDecision)),
        ("receipts", typeof(StepReceipt)),
        ("run_contexts", typeof(RunContext)),
    }).ToArray();

    private static IEnumerable<TestCaseData> Examples() => ExamplesIn(AllSections);

    private static IEnumerable<TestCaseData> ExamplesIn((string, Type)[] sections)
    {
        foreach (var (section, type) in sections)
        {
            var items = Contract()[section]!.AsArray();
            for (var i = 0; i < items.Count; i++)
            {
                yield return new TestCaseData(items[i]!.ToJsonString(), type).SetName($"Contract_{section}_{i}_round_trips");
            }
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
    public void Waits_and_their_answers_round_trip_unchanged()
    {
        var waits = Contract()["waits"]!;
        Example_round_trips_unchanged(waits["await_human"]!.ToJsonString(), typeof(InternalAwaitHuman));
        foreach (var kind in waits["kinds"]!.AsArray())
        {
            // The file leaves out the expiry here; this cell always sends one.
            var wait = kind!.DeepClone();
            wait["expires_at_ms"] = 1800000000000;
            Example_round_trips_unchanged(wait.ToJsonString(), typeof(InternalAwaitHuman));
        }
        foreach (var name in new[] { "answer", "answer_without_answered_by", "answer_by_orchestrator" })
        {
            var answer = waits[name]!.DeepClone();
            answer["run_id"] = "run-sample";
            answer["elsa_instance_id"] = "inst-sample";
            answer["bookmark_token"] = "bm-sample";
            answer["caller"] = JsonSerializer.SerializeToNode(new InternalCaller
            {
                TenantId = "tenant-sample", SeatId = "seat-sample", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
            }, BrainCellWire.Options);
            Example_round_trips_unchanged(answer.ToJsonString(), typeof(InternalCellRespondRequest));
        }
    }

    [TestCase("cell_catalog_request", typeof(InternalCellCatalogRequest))]
    [TestCase("cell_catalog_response", typeof(WorkflowCatalogResponse))]
    [TestCase("cell_start_response", typeof(InternalCellDirectiveResponse))]
    [TestCase("cell_ended_response", typeof(InternalCellDirectiveResponse))]
    public void The_catalog_and_the_start_answer_round_trip_unchanged(string name, Type type)
        => Example_round_trips_unchanged(Contract()["full"]![name]!.ToJsonString(), type);

    [Test]
    public void The_start_requests_round_trip_unchanged()
    {
        foreach (var start in Contract()["start_requests"]!.AsArray().Select(s => s!.DeepClone()))
        {
            start["run_id"] = "run-sample";
            start["caller"] = JsonSerializer.SerializeToNode(new InternalCaller
            {
                TenantId = "tenant-sample", SeatId = "seat-sample", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
            }, BrainCellWire.Options);
            Example_round_trips_unchanged(start.ToJsonString(), typeof(InternalCellStartRequest));
        }
    }

    [Test]
    public void A_malformed_result_is_not_an_id_and_the_agreed_ones_are()
    {
        Contract()["malformed_receipt_results"]!.AsArray().Select(r => (string)r!).Should().NotBeEmpty()
            .And.OnlyContain(r => !CatalogIds.IsValid(r));
        Contract()["receipts"]!.AsArray().Select(r => (string?)r!["result"]).OfType<string>().Should().NotBeEmpty()
            .And.OnlyContain(r => CatalogIds.IsValid(r));
    }

    /// <summary>Every value of every enum in a message this cell sends has an example, so the other side is known to read it.</summary>
    [Test]
    public void Every_enum_value_this_cell_can_send_is_in_the_contract()
    {
        var sent = new HashSet<Type>();
        foreach (var type in new[] { typeof(InternalCellDecision), typeof(InternalStep), typeof(InternalAwaitHuman) }) Reach(type);
        var enums = sent.Where(t => t.IsEnum).ToList();
        enums.Should().Contain(new[] { typeof(BrainRole), typeof(ModelTier), typeof(HumanWaitKind), typeof(HaltCode), typeof(StepKind) });

        var agreed = Values(AllSections.Where(s => s.Item1 is not ("receipts" or "run_contexts")).ToArray())
            .SelectMany(v => WireFields(v.GetType()).SelectMany(f => f.GetValue(v) switch
            {
                Enum value => new[] { value },
                System.Collections.IEnumerable items and not string => items.OfType<Enum>(),
                _ => Enumerable.Empty<Enum>(),
            }))
            .Concat(Contract()["waits"]!["kinds"]!.AsArray().Select(k => (Enum)k!["kind"].Deserialize<HumanWaitKind>(BrainCellWire.Options)))
            .ToHashSet();
        enums.SelectMany(e => Enum.GetValues(e).Cast<Enum>()).Where(v => !agreed.Contains(v))
            .Select(v => $"{v.GetType().Name}.{v}").Should().BeEmpty("each needs an example in the contract file");

        void Reach(Type type)
        {
            type = Nullable.GetUnderlyingType(type) ?? type;
            if (type.IsGenericType)
            {
                foreach (var part in type.GetGenericArguments()) Reach(part);
                return;
            }
            if (type.Assembly != typeof(ExactCall).Assembly || !sent.Add(type) || type.IsEnum) return;
            foreach (var field in WireFields(type)) Reach(field.PropertyType);
            foreach (var derived in type.Assembly.GetTypes().Where(t => t.IsSubclassOf(type))) Reach(derived);
        }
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
        var agreed = Values(StepSections).OfType<ExactCall>().Select(c => c.GetType()).Distinct();
        sent.Should().BeEquivalentTo(agreed);
    }

    /// <summary>
    /// Every field of every object in a message, nested ones included, is set by some example. A field
    /// counts as set when it differs from its type's default, so one that is never written cannot pass.
    /// </summary>
    [Test]
    public void Every_field_this_cell_can_send_is_in_the_contract()
    {
        var examples = Values(StepSections).ToLookup(v => v.GetType());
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
    private static List<object> Values((string, Type)[] sections)
    {
        var found = new List<object>();
        foreach (var example in ExamplesIn(sections))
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

    /// <summary>As the cell sends it: the last part of a prompt is the step's own brief.</summary>
    [Test]
    public void In_every_example_with_a_prompt_the_step_part_is_the_brief()
    {
        var steps = With(Contract()).ToList();
        steps.Should().NotBeEmpty();
        foreach (var step in steps)
        {
            var last = step["prompt"]!["parts"]!.AsArray()[^1]!;
            ((string?)last["source"], (string?)last["text"]).Should().Be(("step", (string?)step["brief"]), step["stage_id"]?.ToString());
        }

        static IEnumerable<JsonObject> With(JsonNode? node) => node switch
        {
            JsonObject o => (o["prompt"] is JsonObject ? new[] { o } : Array.Empty<JsonObject>()).Concat(o.SelectMany(f => With(f.Value))),
            JsonArray a => a.SelectMany(With),
            _ => Enumerable.Empty<JsonObject>(),
        };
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
