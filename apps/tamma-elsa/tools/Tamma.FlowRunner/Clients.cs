using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.FlowRunner;

/// <summary>
/// The dry-run client: every AI turn and every Desktop action is stubbed. An <c>execute</c>
/// directive gets a succeeded receipt with the outputs its step declares
/// (<see cref="StageOutputs"/>); an <c>await_human</c> directive gets its first option, or a short
/// answer when it has none. <paramref name="overrides"/> change either. Nothing leaves the process.
/// </summary>
/// <param name="flows">The flow and the sub-flow versions it may start.</param>
public sealed class StubClient(IReadOnlyList<BrainFlowFile> flows, StubOverrides overrides, EventSink sink) : IStepClient
{
    public ClientReply? Reply(Directive directive)
    {
        var over = overrides.Next(directive.WorkflowId, directive.StageId);
        return directive.Decision switch
        {
            InternalCellDecision.Execute e => new ClientReply.Receipt(
                e.Step.StageId, StubOverrides.ToReceipt(StubOverrides.Merge(PassingReceipt(directive), over?.Receipt))),
            InternalCellDecision.AwaitHuman h => new ClientReply.Answer(
                h.Wait.StageId, h.Wait.WaitId,
                over?.Choice ?? ChoiceFor(h.Wait),
                over?.Answer ?? (h.Wait.Options.Count > 0 ? null : "Proceed with the defaults.")),
            _ => null,
        };
    }

    /// <summary>Options that end the run when an escalation offers them.</summary>
    private static readonly string[] StopChoices = { "abort", "stop", "cancel", "decline" };

    /// <summary>
    /// The first option, except at an escalation: the same stub would lead there again, so a retry
    /// would loop. There the stub stops the run (the stop option, else the last one).
    /// </summary>
    private static string? ChoiceFor(InternalAwaitHuman wait)
    {
        if (wait.Options.Count == 0) return null;
        if (wait.Kind != HumanWaitKind.Escalation) return wait.Options[0].Id;
        return wait.Options.FirstOrDefault(o => StopChoices.Contains(o.Id, StringComparer.Ordinal))?.Id ?? wait.Options[^1].Id;
    }

    /// <summary>A succeeded receipt with every output the step declares, at its passing value.</summary>
    private JsonObject PassingReceipt(Directive directive)
    {
        var receipt = new JsonObject { ["status"] = "succeeded" };
        var outputs = flows.Where(f => f.FlowId == directive.WorkflowId)
            .Select(f => StageOutputs.For(f, directive.StageId)).FirstOrDefault(o => o is not null);
        if (outputs is null)
            sink.Emit("stub.undeclared", new JsonObject { ["workflow_id"] = directive.WorkflowId, ["stage_id"] = directive.StageId });
        foreach (var output in outputs ?? Array.Empty<StageOutput>())
        {
            var path = output.Field.Split('.');
            var at = receipt;
            foreach (var part in path[..^1]) at = (JsonObject)(at[part] ??= new JsonObject());
            at[path[^1]] = output.Passing.DeepClone();
        }
        return receipt;
    }
}

/// <summary>
/// The <c>--stubs</c> file: what a dry run answers instead of the normal stub, per step.
/// </summary>
/// <remarks>
/// <code>
/// {
///   "steps": {
///     "green": { "receipt": { "tests_passed": false } },
///     "desktop-debug/verify": [ { "receipt": { "status": "failed" } }, {} ],
///     "approve": { "choice": "decline" }
///   }
/// }
/// </code>
/// A key is a stage id, or <c>workflow/stage</c> for that flow only (it wins). <c>receipt</c> is
/// merged into the normal stub: objects merge, other values replace, null removes the field. A
/// list applies visit by visit; after its end the normal stub answers.
/// </remarks>
public sealed class StubOverrides
{
    public sealed record Step(JsonObject? Receipt, string? Choice, string? Answer);

    private sealed record Entry(IReadOnlyList<Step> Steps, bool EveryVisit)
    {
        public int Visits { get; set; }
    }

    private static readonly JsonSerializerOptions s_strict = new(BrainCellWire.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    public static StubOverrides None { get; } = new();

    /// <summary>The steps named in the file that the run never reached.</summary>
    public IReadOnlyList<string> Unused => _entries.Where(e => e.Value.Visits == 0).Select(e => e.Key).ToList();

    /// <summary>Reads the file; anything malformed, an unknown field included, is a <see cref="FormatException"/>.</summary>
    public static StubOverrides Load(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject;
        if (root is not { Count: 1 } || root["steps"] is not JsonObject steps)
            throw new FormatException("a stubs file is an object with a steps object");
        var overrides = new StubOverrides();
        foreach (var (key, node) in steps)
        {
            var list = node as JsonArray;
            if (list is { Count: 0 }) throw new FormatException($"{key}: an empty list overrides nothing");
            overrides._entries[key] = new Entry((list ?? new JsonArray(node?.DeepClone())).Select(n => Read(key, n)).ToList(), list is null);
        }
        return overrides;
    }

    private static Step Read(string key, JsonNode? node)
    {
        if (node is not JsonObject o) throw new FormatException($"{key}: an override is an object");
        if (o.Select(p => p.Key).FirstOrDefault(k => k is not ("receipt" or "choice" or "answer")) is { } unknown)
            throw new FormatException($"{key}: unknown field '{unknown}' (receipt, choice or answer)");
        if (o.ContainsKey("receipt") && o["receipt"] is not JsonObject) throw new FormatException($"{key}: receipt is an object");
        var receipt = o["receipt"] as JsonObject;
        try
        {
            ToReceipt(Merge(new JsonObject { ["status"] = "succeeded" }, receipt));
            return new Step(receipt, o["choice"]?.GetValue<string>(), o["answer"]?.GetValue<string>());
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new FormatException($"{key}: {e.Message}", e);
        }
    }

    /// <summary>The override for this visit of a step, or null for the normal stub.</summary>
    public Step? Next(string workflowId, string stageId)
    {
        if (!_entries.TryGetValue($"{workflowId}/{stageId}", out var entry) && !_entries.TryGetValue(stageId, out entry)) return null;
        var visit = entry.Visits++;
        return entry.EveryVisit ? entry.Steps[0] : entry.Steps.ElementAtOrDefault(visit);
    }

    internal static StepReceipt ToReceipt(JsonObject receipt) => receipt.Deserialize<StepReceipt>(s_strict)!;

    internal static JsonObject Merge(JsonObject into, JsonObject? patch)
    {
        foreach (var (key, value) in patch ?? new JsonObject())
        {
            if (value is null) into.Remove(key);
            else if (value is JsonObject child) into[key] = Merge((into[key] as JsonObject)?.DeepClone().AsObject() ?? new JsonObject(), child);
            else into[key] = value.DeepClone();
        }
        return into;
    }
}

/// <summary>
/// The sandbox client: replies come from a script file, in order. Each reply names the stage it
/// is for; a reply for another stage than the directive's stops the run (<c>script.mismatch</c>),
/// and so does running out of replies.
/// </summary>
/// <remarks>
/// Script file (JSON):
/// <code>
/// {
///   "start": { "title": "…", "labels": ["fanout:2"], "protocol_version": "v3", "capabilities": [], "trigger": null },
///   "replies": [
///     { "kind": "receipt", "stage_id": "plan", "receipt": { "status": "succeeded", … } },
///     { "kind": "answer", "stage_id": "approve", "choice": "approve" }
///   ]
/// }
/// </code>
/// A receipt is the bridge's <c>StepReceipt</c> wire shape. An answer's <c>wait_id</c> may be
/// left out: it is taken from the directive.
/// </remarks>
public sealed class ScriptClient(IReadOnlyList<ClientReply> replies, EventSink sink) : IStepClient
{
    private int _next;

    public static (StartSpec Start, List<ClientReply> Replies) Load(string json)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new FormatException("a script is a JSON object");
        var replies = (root["replies"] as JsonArray ?? throw new FormatException("a script needs a replies array"))
            .Select(n => ClientReply.FromJson(n as JsonObject ?? throw new FormatException("each reply is an object")))
            .ToList();
        return (StartSpec.FromJson(root["start"] as JsonObject), replies);
    }

    public ClientReply? Reply(Directive directive)
    {
        if (_next >= replies.Count) return null;
        var reply = replies[_next];
        var matches = reply switch
        {
            ClientReply.Receipt r => directive.Decision is InternalCellDecision.Execute && r.StageId == directive.StageId,
            ClientReply.Answer a => directive.Decision is InternalCellDecision.AwaitHuman && a.StageId == directive.StageId,
            _ => false,
        };
        if (!matches)
        {
            sink.Emit("script.mismatch", new JsonObject
            {
                ["reply_index"] = _next,
                ["expected_stage"] = directive.StageId,
                ["expected_kind"] = directive.Decision is InternalCellDecision.Execute ? "receipt" : "answer",
                ["script"] = reply.ToJson(),
            });
            return null;
        }
        _next++;
        // A recorded wait id belongs to the recorded run: answer this run's wait.
        return reply is ClientReply.Answer answer && directive.Decision is InternalCellDecision.AwaitHuman h
            ? answer with { WaitId = h.Wait.WaitId }
            : reply;
    }
}
