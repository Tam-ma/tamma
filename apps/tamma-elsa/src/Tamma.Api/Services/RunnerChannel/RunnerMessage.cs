using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// One channel message, either way: <c>{"v":1,"id":"…","type":"…","replyTo":"…","data":{…}}</c>.
/// <c>id</c> is the sender's, unique per session; a reply names the message it answers in
/// <c>replyTo</c>. A runner that lost its socket resends an unanswered message with the same id
/// and gets the same reply.
/// </summary>
public sealed record RunnerMessage(string Id, string Type, string? ReplyTo, JsonObject Data)
{
    public const int Version = 1;

    public static RunnerMessage Reply(RunnerMessage to, string type, object? data = null)
        => new(NewId(), type, to.Id, ToObject(data));

    public static RunnerMessage Push(string type, object? data = null) => new(NewId(), type, null, ToObject(data));

    public static RunnerMessage Error(RunnerMessage? to, string code, string detail)
        => new(NewId(), "error", to?.Id, ToObject(new { code, detail }));

    /// <summary>The message in <paramref name="text"/>, or null with the reason.</summary>
    public static RunnerMessage? TryParse(string text, out string? problem)
    {
        problem = null;
        JsonNode? node;
        try { node = JsonNode.Parse(text); }
        catch (JsonException) { problem = "not JSON"; return null; }
        if (node is not JsonObject obj) { problem = "not a JSON object"; return null; }
        if (obj["v"] is not JsonValue version || !version.TryGetValue<int>(out var v) || v != Version)
        { problem = $"v must be {Version}"; return null; }
        var id = Text(obj["id"]);
        var type = Text(obj["type"]);
        if (string.IsNullOrWhiteSpace(id) || id.Length > 64) { problem = "id is required (at most 64 characters)"; return null; }
        if (string.IsNullOrWhiteSpace(type) || type.Length > 64) { problem = "type is required (at most 64 characters)"; return null; }
        var replyTo = Text(obj["replyTo"]);
        var data = obj["data"] switch
        {
            null => new JsonObject(),
            JsonObject d => (JsonObject)d.DeepClone(),
            _ => null,
        };
        if (data is null) { problem = "data must be an object"; return null; }
        return new RunnerMessage(id, type, replyTo, data);
    }

    public string ToJson() => new JsonObject
    {
        ["v"] = Version,
        ["id"] = Id,
        ["type"] = Type,
        ["replyTo"] = ReplyTo,
        ["data"] = Data.DeepClone(),
    }.ToJsonString();

    private static string? Text(JsonNode? node)
        => node is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;

    private static JsonObject ToObject(object? data)
        => data is null ? new JsonObject() : JsonSerializer.SerializeToNode(data) as JsonObject ?? new JsonObject();

    private static string NewId() => Guid.NewGuid().ToString("N");
}

/// <summary>Answers one message type. The reply goes back to the runner, and
/// <see cref="RunnerHandled.Record"/> (no secrets) is added to the received event.</summary>
public interface IRunnerMessageHandler
{
    string Type { get; }

    Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct);
}

public sealed record RunnerHandled(RunnerMessage Reply, object? Record = null)
{
    /// <summary>The handler failed: the answer is not kept, so a resend tries again.</summary>
    public bool Failed { get; init; }

    /// <summary>
    /// A clear allow (by the tenant's rules, or a grant for the run): the host sends the reply
    /// first and writes the received event after it, so the answer never waits on storage. While
    /// the tenant's records cannot be saved, the host refuses its tool approvals before any
    /// handler runs (<see cref="IRunnerRecordGatedHandler"/>).
    /// </summary>
    public bool RecordAfterReply { get; init; }

    /// <summary>
    /// An allow that is not clear (a remembered answer, break glass, the judge): the host sends it
    /// only once its received event is saved, and refuses the call (<c>record_failed</c>) when it
    /// cannot be.
    /// </summary>
    public bool RequiresRecord { get; init; }

    /// <summary>The handler's own records, written by the host once the received event is saved
    /// (after the reply for a clear allow). A failure is logged and retried with the tenant's
    /// other waiting records.</summary>
    public Func<Task>? AfterReply { get; init; }
}

/// <summary>
/// A handler whose answer can let a call run (a tool approval). While its tenant's records cannot
/// be saved (<see cref="RunnerRecordHealth"/>), the host does not run it: the message is refused
/// at once with <c>record_failed</c>.
/// </summary>
public interface IRunnerRecordGatedHandler : IRunnerMessageHandler;

/// <summary><c>ping</c> → <c>pong</c>: the runner checks the channel answers.</summary>
public sealed class RunnerPingHandler : IRunnerMessageHandler
{
    public string Type => "ping";

    public Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
        => Task.FromResult(new RunnerHandled(RunnerMessage.Reply(message, "pong")));
}

/// <summary>
/// <c>run.progress</c> → <c>ack</c>: the runner reports a stage of its run (started, agent
/// turn, finished). The stage is recorded in the received event.
/// </summary>
public sealed class RunnerProgressHandler : IRunnerMessageHandler
{
    private static readonly HashSet<string> Stages = new(StringComparer.Ordinal)
    {
        "started", "agent_turn_started", "agent_turn_finished", "finished",
    };

    public string Type => "run.progress";

    public Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
    {
        var stage = message.Data["stage"] is JsonValue v && v.GetValueKind() == JsonValueKind.String ? v.GetValue<string>() : null;
        if (stage is null || !Stages.Contains(stage))
            return Task.FromResult(new RunnerHandled(RunnerMessage.Error(message, "bad_stage",
                $"stage must be one of {string.Join(", ", Stages)}")));
        return Task.FromResult(new RunnerHandled(RunnerMessage.Reply(message, "ack"), new { stage }));
    }
}
