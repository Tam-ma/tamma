using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>One value of a run: yes or no, a whole number, a word, or nothing yet. There is no way to hold anything else in it.</summary>
[JsonConverter(typeof(Converter))]
public readonly record struct BlockValue
{
    internal object? Value { get; private init; }

    internal static BlockValue Of(object? value) => value is null or bool or BigInteger or string
        ? new BlockValue { Value = value } : throw new InvalidOperationException("not a value of a run");

    private sealed class Converter : JsonConverter<BlockValue>
    {
        public override BlockValue Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            using var doc = JsonDocument.ParseValue(ref reader);
            return BlockStored.TryRead(doc.RootElement.GetRawText(), out var value) && value is null or bool or BigInteger or string ? Of(value) : throw new JsonException("not a value of a run");
        }

        public override void Write(Utf8JsonWriter writer, BlockValue value, JsonSerializerOptions options)
        {
            switch (value.Value)
            {
                case bool b: writer.WriteBooleanValue(b); break;
                case BigInteger n: writer.WriteRawValue(n.ToString(CultureInfo.InvariantCulture)); break;
                case string s: writer.WriteStringValue(s); break;
                default: writer.WriteNullValue(); break;
            }
        }
    }
}

/// <summary>A report that was taken: the same one again changes nothing, another one for that number is refused.</summary>
/// <param name="State">In the server's own writing.</param>
public sealed record TakenReport(string Block, string Result, string State);

/// <summary>Where a run in the form <c>blocks.v1</c> is. It holds no text of a person: every value was checked against the flow's own lists and limits.</summary>
public sealed record BlockRun
{
    public required ImmutableSortedDictionary<string, BlockValue> Inputs { get; init; }
    public required string Block { get; init; }
    public required int Number { get; init; }
    /// <summary>Null while the run is open.</summary>
    public required string? Ended { get; init; }
    /// <summary>How often each counter of the flow was used since it was last set back.</summary>
    public required ImmutableSortedDictionary<string, int> Loops { get; init; }
    public required ImmutableSortedDictionary<string, BlockValue> State { get; init; }
    /// <summary>In their order; the first one is number 1.</summary>
    public required ImmutableList<TakenReport> Taken { get; init; }
}
