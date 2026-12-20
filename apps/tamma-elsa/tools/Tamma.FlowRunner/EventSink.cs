using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.FlowRunner;

/// <summary>
/// Writes the runner's events as JSON lines. Every line is one object with the envelope
/// <c>{schema, seq, flow_id, flow_version, engine, type, …}</c>; the rest of the fields
/// depend on <c>type</c>. Lines are written whole and flushed, so a reader can act on each.
/// </summary>
public sealed class EventSink
{
    /// <summary>The schema id every line carries. A breaking change to any event's fields bumps it.</summary>
    public const string Schema = "tamma.flow-runner.event/v1";

    private static readonly JsonSerializerOptions s_json = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        WriteIndented = false,
    };

    private readonly TextWriter _out;
    private readonly object _gate = new();
    private long _seq;

    public EventSink(TextWriter output, string flowId, string flowVersion, int engine, string? run = null)
    {
        _out = output;
        FlowId = flowId;
        FlowVersion = flowVersion;
        Engine = engine;
        Run = run;
    }

    public string FlowId { get; }
    public string FlowVersion { get; }
    public int Engine { get; }

    /// <summary>A label on every line (<c>"a"</c>/<c>"b"</c> when one replay runs two versions); omitted when null.</summary>
    public string? Run { get; }

    /// <summary>Every event written, in order (replay compares runs with them).</summary>
    public List<JsonObject> Written { get; } = new();

    public void Emit(string type, JsonObject? fields = null)
    {
        var line = new JsonObject
        {
            ["schema"] = Schema,
            ["seq"] = Interlocked.Increment(ref _seq),
            ["flow_id"] = FlowId,
            ["flow_version"] = FlowVersion,
            ["engine"] = Engine,
            ["type"] = type,
        };
        if (Run is not null) line["run"] = Run;
        if (fields is not null)
            foreach (var (key, value) in fields.ToList())
            {
                fields.Remove(key);
                line[key] = value;
            }
        lock (_gate)
        {
            Written.Add(line);
            _out.WriteLine(line.ToJsonString(s_json));
            _out.Flush();
        }
    }

    /// <summary>A value as JSON (null stays null; strings that hold JSON stay strings).</summary>
    public static JsonNode? ToNode(object? value)
    {
        if (value is null) return null;
        if (value is JsonNode node) return node.DeepClone();
        try
        {
            return JsonSerializer.SerializeToNode(value, value.GetType(), s_json);
        }
        catch (Exception e) when (e is NotSupportedException or InvalidOperationException or JsonException)
        {
            return JsonValue.Create(value.ToString());
        }
    }
}
