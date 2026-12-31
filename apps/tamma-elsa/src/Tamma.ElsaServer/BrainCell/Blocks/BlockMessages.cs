using System.Numerics;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell.Blocks;

/// <summary>
/// What every message about a run in the form <c>blocks.v1</c> has. Every field is needed and no other is allowed. What the app sent
/// wrong is noted as <see cref="Refused"/> with the code of the form and nothing of it is kept; what the gateway adds (<c>caller</c>,
/// <c>paid</c>, <c>may_begin</c>) is no message of the app, so without it the request can't be read at all.
/// </summary>
public abstract record BlockMessage
{
    public required InternalCaller Caller { get; init; }
    public string RunId { get; init; } = "";
    /// <summary>Why the message is no good, before anybody looks for the run.</summary>
    public string? Refused { get; init; }

    private protected static T Read<T>(ref Utf8JsonReader reader, JsonSerializerOptions options, Func<Sent, T> make) where T : BlockMessage
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        if (doc.RootElement.ValueKind != JsonValueKind.Object) throw new JsonException("no message");
        var sent = new Sent(doc.RootElement, options).Open();
        var message = make(sent);
        return sent.Refused is { } code ? message with { Refused = code } : message;
    }

    /// <summary>The fields as they arrived. Each is asked for once; then what nobody asked for is unknown.</summary>
    private protected sealed class Sent(JsonElement body, JsonSerializerOptions options)
    {
        private readonly Dictionary<string, JsonElement> _left = new(StringComparer.Ordinal);
        private bool _wrong;

        /// <summary>A name twice is wrong, and one that is no text is unknown.</summary>
        public Sent Open()
        {
            foreach (var p in body.EnumerateObject())
            {
                string name;
                try { name = p.Name; }
                catch (InvalidOperationException) { name = "\ufffd"; }
                if (!_left.TryAdd(name, p.Value)) _wrong = true;
            }
            return this;
        }

        public string? Refused => _left.Count > 0 ? BlockRefusals.UnknownField : _wrong ? BlockRefusals.InvalidState : null;

        public InternalCaller Caller() => _left.Remove("caller", out var v) && v.Deserialize<InternalCaller>(options) is { } caller ? caller : throw new JsonException("no caller");
        /// <summary>One that the gateway adds.</summary>
        public bool Added(string name) => _left.Remove(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : throw new JsonException($"nobody says {name}");
        public string Text(string name)
        {
            if (!_left.Remove(name, out var v) || v.ValueKind != JsonValueKind.String) return Wrong("");
            try { return v.GetString()!; }
            catch (InvalidOperationException) { return Wrong(""); } // Half a character is no text.
        }
        public string Id(string name) => Text(name) is var id && BlockWords.IsId(id) ? id : Wrong("");
        /// <summary>As plain values, so that nothing that arrived can stop what reads it later. A name twice is wrong.</summary>
        public Dictionary<string, object?> Object(string name)
        {
            if (!_left.Remove(name, out var v) || v.ValueKind != JsonValueKind.Object) return Wrong<Dictionary<string, object?>>([]);
            return BlockStored.ObjectIn(v.GetRawText()) ?? Wrong<Dictionary<string, object?>>([]);
        }

        public int Number(string name)
            => _left.Remove(name, out var v) && v.ValueKind == JsonValueKind.Number && BlockJson.Number(v.GetRawText()) is BigInteger n && n >= int.MinValue && n <= int.MaxValue ? (int)n : Wrong(0);

        private T Wrong<T>(T instead) { _wrong = true; return instead; }
    }

    private protected abstract class Reader<T> : JsonConverter<T>
    {
        public override void Write(Utf8JsonWriter writer, T value, JsonSerializerOptions options) => throw new NotSupportedException();
    }
}

/// <summary><c>POST /runs/start</c>.</summary>
[JsonConverter(typeof(Converter))]
public sealed record BlockStartRequest : BlockMessage
{
    /// <summary>The id the app made for its installation. It binds the run to its computer and is never a permission.</summary>
    public string Computer { get; init; } = "";
    /// <summary>Whether the subscription runs. It is asked for at its place among the refusals, so the gateway can't answer it alone.</summary>
    public bool Paid { get; init; }
    /// <summary>Whether a run may begin at all. If not, this only asks for the one that is there.</summary>
    public bool MayBegin { get; init; }
    public string Flow { get; init; } = "";
    public Dictionary<string, object?> Inputs { get; init; } = [];

    private sealed class Converter : Reader<BlockStartRequest>
    {
        public override BlockStartRequest Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => BlockMessage.Read(ref reader, options, sent => new BlockStartRequest
        {
            Caller = sent.Caller(), Paid = sent.Added("paid"), MayBegin = sent.Added("may_begin"), RunId = sent.Id("run_id"), Computer = sent.Id("computer"), Flow = sent.Text("flow"), Inputs = sent.Object("inputs"),
        });
    }
}

/// <summary><c>POST /runs/report</c>.</summary>
[JsonConverter(typeof(Converter))]
public sealed record BlockReportRequest : BlockMessage
{
    public bool Paid { get; init; }
    public BlockReport Report { get; init; } = new("", "", "", "", 0, "", []);

    private sealed class Converter : Reader<BlockReportRequest>
    {
        public override BlockReportRequest Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options) => BlockMessage.Read(ref reader, options, sent => new BlockReportRequest
        {
            Caller = sent.Caller(), Paid = sent.Added("paid"), RunId = sent.Id("run_id"),
            Report = new(sent.Id("computer"), sent.Text("flow"), sent.Text("version"), sent.Text("block"), sent.Number("number"), sent.Text("result"), sent.Object("state")),
        });
    }
}

/// <summary>What the app says about the block it worked on.</summary>
public sealed record BlockReport(string Computer, string Flow, string Version, string Block, int Number, string Result, Dictionary<string, object?> State);

/// <summary><c>POST /runs/where</c> and <c>POST /runs/end</c>.</summary>
[JsonConverter(typeof(Converter))]
public sealed record BlockRunRequest : BlockMessage
{
    private sealed class Converter : Reader<BlockRunRequest>
    {
        public override BlockRunRequest Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
            => BlockMessage.Read(ref reader, options, sent => new BlockRunRequest { Caller = sent.Caller(), RunId = sent.Id("run_id") });
    }
}

/// <summary>Where a run is: a block with all the app needs to work on it, or how the run ended. After <c>end</c> only the id and the end.</summary>
public sealed record BlockRunResponse
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("flow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Flow { get; init; }
    [JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Version { get; init; }
    [JsonPropertyName("number"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Number { get; init; }
    [JsonPropertyName("state"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyDictionary<string, BlockValue>? State { get; init; }

    [JsonPropertyName("ended"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Ended { get; init; }

    // Only while the run is open, and then all of them, also the empty ones.
    [JsonPropertyName("block"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Block { get; init; }
    [JsonPropertyName("form_version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? FormVersion { get; init; }
    [JsonPropertyName("piece"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public int? Piece { get; init; }
    [JsonPropertyName("definition"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Definition { get; init; }
    [JsonPropertyName("app_parts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyDictionary<string, string>? AppParts { get; init; }
    [JsonPropertyName("ends_as_done"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? EndsAsDone { get; init; }
    [JsonPropertyName("parts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Parts { get; init; }
    [JsonPropertyName("settings"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Settings { get; init; }
    [JsonPropertyName("texts"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public JsonElement? Texts { get; init; }
    [JsonPropertyName("at_limit"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public IReadOnlyList<string>? AtLimit { get; init; }
}

/// <summary>A version of a flow in the list. Only the one a start takes now is <see cref="Available"/>.</summary>
public sealed record BlockFlowEntry
{
    [JsonPropertyName("flow")] public required string Flow { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
    [JsonPropertyName("form_version")] public required string FormVersion { get; init; }
    [JsonPropertyName("piece")] public required int Piece { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("delivers_changes")] public required bool DeliversChanges { get; init; }
    [JsonPropertyName("roles")] public required IReadOnlyList<string> Roles { get; init; }
    [JsonPropertyName("available")] public required bool Available { get; init; }
}

/// <summary>A version of a flow that nobody starts any more. A run that began with it goes on.</summary>
public sealed record WithdrawnFlowVersion([property: JsonPropertyName("flow")] string Flow, [property: JsonPropertyName("version")] string Version);

/// <summary>An open run in the list. What can't be read of it is left out; the run itself never is.</summary>
public sealed record OpenBlockRun
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("flow"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Flow { get; init; }
    [JsonPropertyName("version"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Version { get; init; }
    [JsonPropertyName("block"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public string? Block { get; init; }
    [JsonPropertyName("on_this_computer"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public bool? OnThisComputer { get; init; }
}
