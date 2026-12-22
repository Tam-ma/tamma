using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.Json.Serialization.Metadata;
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
    /// <summary>How many targets a stage reported or listed, by instance and stage, so that a later step over them reports as many.</summary>
    private readonly Dictionary<(string Instance, string Stage), int> _targets = new();

    public ClientReply? Reply(Directive directive)
    {
        var reply = Answer(directive);
        if (directive.Decision is InternalCellDecision.Execute { Step: var step } && reply is ClientReply.Receipt { Body: var receipt })
        {
            if (step.ForEach is null)
            {
                _targets.Remove((directive.ElsaInstanceId, step.StageId));
                if (receipt.Targets is { } listed) _targets[(directive.ElsaInstanceId, step.StageId)] = listed;
            }
            else if (receipt.Items is { Count: > 0 and var count })
                _targets[(directive.ElsaInstanceId, step.StageId)] = _targets[(directive.ElsaInstanceId, step.ForEach.FromStage)] = count;
        }
        return reply;
    }

    /// <summary>One, or the <c>targets</c> the stubs file gives that stage.</summary>
    public int? TargetsListedBy(string workflowId, string instanceId, string stageId)
    {
        var over = overrides.Next(workflowId, stageId, receipt: true);
        var count = StubOverrides.Merge(new JsonObject { ["targets"] = 1 }, over?.Receipt)["targets"]?.GetValue<int>();
        _targets.Remove((instanceId, stageId));
        if (count is { } listed) _targets[(instanceId, stageId)] = listed;
        return count;
    }

    private ClientReply? Answer(Directive directive)
    {
        var over = overrides.Next(directive.WorkflowId, directive.StageId, directive.Decision is InternalCellDecision.Execute);
        return directive.Decision switch
        {
            InternalCellDecision.Execute e => new ClientReply.Receipt(
                e.Step.StageId, StubOverrides.ToReceipt(e.Step.StageId, StubOverrides.Merge(PassingReceipt(directive), over?.Receipt))),
            InternalCellDecision.AwaitHuman h when over?.Expired == true => new ClientReply.Answer(
                h.Wait.StageId, h.Wait.WaitId, null, null, Expired: true),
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
        // The version the run is on: another version may prepare its steps with another policy.
        var flow = flows.FirstOrDefault(f => f.FlowId == directive.FlowId && f.Version.ToString() == directive.FlowVersion);
        var outputs = flow is null ? null : StageOutputs.For(flow, directive.StageId);
        if (outputs is null)
            sink.Emit("stub.undeclared", new JsonObject { ["workflow_id"] = directive.WorkflowId, ["stage_id"] = directive.StageId });
        foreach (var output in outputs ?? Array.Empty<StageOutput>())
        {
            var path = output.Field.Split('.');
            var at = receipt;
            foreach (var part in path[..^1]) at = (JsonObject)(at[part] ??= new JsonObject());
            at[path[^1]] = output.Passing.DeepClone();
        }
        if (directive.Decision is InternalCellDecision.Execute { Step.ForEach: { } each }
            && CountOf(directive.ElsaInstanceId, flow, each.FromStage) is { } count)
            receipt["items"] = new JsonArray(Enumerable.Range(0, count)
                .Select(n => (JsonNode)new JsonObject { ["id"] = $"target-{n}", ["status"] = CatalogTargets.Succeeded }).ToArray());
        return receipt;
    }

    /// <summary>The targets of a stage: as many as it reported, or as the stage it takes its own from. The children of a stage are no step of this client.</summary>
    private int? CountOf(string instance, BrainFlowFile? flow, string stage)
    {
        var stages = flow is null ? null : CatalogFlowPolicy.EffectiveSpecOf(flow)?.Stages;
        for (string? at = stage; at is not null; at = stages?.FirstOrDefault(s => s.StageId == at)?.ForEach?.FromStage)
            if (_targets.TryGetValue((instance, at), out var count)) return count;
        return null;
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
///     "approve": { "choice": "decline" },
///     "ask": { "expired": true },
///     "*": { "receipt": { "status": "failed" } }
///   }
/// }
/// </code>
/// A key is a stage id, or <c>workflow/stage</c> for that flow only (it wins), or <c>*</c>
/// for every step no other key names. <c>receipt</c> is
/// merged into the normal stub: objects merge, other values replace, null removes the field. A
/// list applies visit by visit; after its end the normal stub answers. A stage that hands out a
/// step and then asks the person counts the two apart: receipts for one, answers (and <c>expired</c>:
/// the wait's deadline passes) for the other. A list under <c>*</c> counts the visits of each step.
/// </remarks>
public sealed class StubOverrides
{
    public sealed record Step(JsonObject? Receipt, string? Choice, string? Answer, bool Expired);

    private sealed record Entry(IReadOnlyList<Step> Steps, bool EveryVisit)
    {
        private int _receipts, _answers;

        public bool Used => _receipts + _answers > 0;

        /// <summary>This visit's override; only entries that can speak to this kind of directive count it as a visit.</summary>
        public Step? Next(bool receipt)
        {
            if (!Steps.Any(s => receipt ? s.Receipt is not null : s.Choice is not null || s.Answer is not null || s.Expired)) return null;
            var visit = receipt ? _receipts++ : _answers++;
            return EveryVisit ? Steps[0] : Steps.ElementAtOrDefault(visit);
        }
    }

    private static readonly JsonSerializerOptions s_strict = new(BrainCellWire.Options)
    {
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
    };

    /// <summary>For the file itself: an override may be partial, the step's declared outputs fill in the rest.</summary>
    private static readonly JsonSerializerOptions s_partial = new(s_strict)
    {
        TypeInfoResolver = new DefaultJsonTypeInfoResolver().WithAddedModifier(type =>
        {
            foreach (var property in type.Properties) property.IsRequired = false;
        }),
    };

    private readonly Dictionary<string, Entry> _entries = new(StringComparer.Ordinal);

    private const string Default = "*";

    /// <summary>The <c>*</c> entry as each step met it: every step counts its own visits.</summary>
    private readonly Dictionary<string, Entry> _defaults = new(StringComparer.Ordinal);

    public static StubOverrides None { get; } = new();

    /// <summary>The steps named in the file that the run never reached; <c>*</c> names none.</summary>
    public IReadOnlyList<string> Unused => _entries.Where(e => e.Key != Default && !e.Value.Used).Select(e => e.Key).ToList();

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
        if (o.Select(p => p.Key).FirstOrDefault(k => k is not ("receipt" or "choice" or "answer" or "expired")) is { } unknown)
            throw new FormatException($"{key}: unknown field '{unknown}' (receipt, choice, answer or expired)");
        if (o.ContainsKey("receipt") && o["receipt"] is not JsonObject) throw new FormatException($"{key}: receipt is an object");
        var receipt = o["receipt"] as JsonObject;
        try
        {
            if (receipt is not null) Check(receipt);
            return new Step(receipt, o["choice"]?.GetValue<string>(), o["answer"]?.GetValue<string>(), ClientReply.ExpiredOf(o, key));
        }
        catch (Exception e) when (e is JsonException or InvalidOperationException)
        {
            throw new FormatException($"{key}: {e.Message}", e);
        }
    }

    /// <summary>Every field is a receipt field of the right type, and no list holds a null.</summary>
    private static void Check(JsonObject receipt)
    {
        CheckNames(receipt, typeof(StepReceipt));
        var set = Merge(new JsonObject(), receipt); // without the fields to remove
        if (HasNullEntry(set)) throw new JsonException("a list holds a null");
        set.Deserialize<StepReceipt>(s_partial);
    }

    private static void CheckNames(JsonObject o, Type type)
    {
        var info = s_partial.GetTypeInfo(type);
        if (info.Kind != JsonTypeInfoKind.Object) return;
        foreach (var (key, value) in o)
        {
            var property = info.Properties.FirstOrDefault(p => p.Name == key) ?? throw new JsonException($"unknown receipt field '{key}'");
            if (value is JsonObject child) CheckNames(child, property.PropertyType);
        }
    }

    private static bool HasNullEntry(JsonNode? node) => node switch
    {
        JsonArray a => a.Any(n => n is null || HasNullEntry(n)),
        JsonObject o => o.Any(p => HasNullEntry(p.Value)),
        _ => false,
    };

    /// <summary>The override for this visit of a step, or null for the normal stub.</summary>
    public Step? Next(string workflowId, string stageId, bool receipt)
    {
        var step = $"{workflowId}/{stageId}";
        if (_entries.TryGetValue(step, out var entry) || _entries.TryGetValue(stageId, out entry)) return entry.Next(receipt);
        if (!_entries.TryGetValue(Default, out var every)) return null;
        if (!_defaults.TryGetValue(step, out entry)) _defaults[step] = entry = new Entry(every.Steps, every.EveryVisit);
        return entry.Next(receipt);
    }

    /// <summary>The merged receipt; a <see cref="FormatException"/> when the overrides left it incomplete.</summary>
    internal static StepReceipt ToReceipt(string stageId, JsonObject receipt)
    {
        try { return receipt.Deserialize<StepReceipt>(s_strict)!; }
        catch (JsonException e) { throw new FormatException($"{stageId}: the receipt is not complete: {e.Message}", e); }
    }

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
///     { "kind": "answer", "stage_id": "approve", "choice": "approve" },
///     { "kind": "answer", "stage_id": "ask", "expired": true }
///   ]
/// }
/// </code>
/// A receipt is the bridge's <c>StepReceipt</c> wire shape. An answer's <c>wait_id</c> may be
/// left out: it is taken from the directive.
/// </remarks>
/// <param name="listed">Of a recording: how many targets each child flow listed, in order. Without it, one.</param>
public sealed class ScriptClient(IReadOnlyList<ClientReply> replies, EventSink sink, IReadOnlyList<ListedTargets>? listed = null) : IStepClient
{
    private int _next, _nextListed;

    public int? TargetsListedBy(string workflowId, string instanceId, string stageId)
        => listed?.ElementAtOrDefault(_nextListed) is { } next && next.StageId == stageId ? listed[_nextListed++].Count : 1;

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
