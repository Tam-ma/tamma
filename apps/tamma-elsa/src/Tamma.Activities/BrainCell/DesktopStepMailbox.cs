using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Workflows;
using Elsa.Workflows.State;
using Tamma.Activities.Core;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// The per-instance step mailbox shared by <see cref="WaitForDesktopStepActivity"/>,
/// <see cref="WaitForHumanResponseActivity"/> (writers) and the cell bridge in
/// <c>Tamma.ElsaServer.BrainCell</c> (reader).
///
/// <para>Before suspending, the activity writes ONE <see cref="DesktopStepDirective"/> as a
/// JSON string into the workflow instance's <see cref="DirectiveProperty"/> property. The
/// property is part of the persisted <c>WorkflowState</c>, so the bridge reads it back from the
/// instance store after the run commits — no in-memory hand-off, no open thread. The terminal
/// directive (complete / escalate / halt) is written the same way by the workflow's last step.</para>
///
/// <para>The bridge resumes the bookmark named in the directive with the resume-input keys
/// below. Values are JSON strings so they survive any workflow-state serializer unchanged.</para>
/// </summary>
public static class DesktopStepMailbox
{
    /// <summary>Workflow-instance property holding the current directive (JSON string).</summary>
    public const string DirectiveProperty = "Tamma:BrainCell:Directive";

    /// <summary>Workflow-instance property holding the persisted run/stage event ledger (JSON array).</summary>
    public const string EventsProperty = "Tamma:BrainCell:Events";

    /// <summary>Resume input: the client's step receipt, wire JSON (snake_case).</summary>
    public const string InputReceipt = "brainCellReceipt";

    /// <summary>Resume input: <c>"true"</c> when a suspended step exceeded its bounded resume window.</summary>
    public const string InputStepExpired = "brainCellStepExpired";

    /// <summary>Resume input at fan-in: verified children, JSON array of <see cref="DesktopChildResult"/>.</summary>
    public const string InputChildren = "brainCellChildren";

    /// <summary>Resume input after fan-out: the started child instance ids, JSON string array.</summary>
    public const string InputSpawnedChildIds = "brainCellSpawnedChildIds";

    /// <summary>Resume input for human wait: selected option id.</summary>
    public const string InputHumanChoice = "brainCellHumanChoice";

    /// <summary>Resume input for human wait: optional short user answer/note.</summary>
    public const string InputHumanAnswer = "brainCellHumanAnswer";

    /// <summary>Resume input for human wait: wait id echoed by caller.</summary>
    public const string InputHumanWaitId = "brainCellHumanWaitId";

    /// <summary>Resume input for human wait: audit-only attribution ("auto" | "user").</summary>
    public const string InputHumanAnsweredBy = "brainCellHumanAnsweredBy";

    /// <summary>Workflow output on a finished instance: <c>completed</c> | <c>escalated</c> | <c>halted</c>.</summary>
    public const string OutcomeOutput = "brainOutcome";

    public const int MaxEventsPerRun = 256;

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(DesktopStepDirective directive) => JsonSerializer.Serialize(directive, Json);

    /// <summary>Reads the directive from a property value (a string, or a JSON element after a store round-trip).</summary>
    public static DesktopStepDirective? Read(object? value)
    {
        var json = ExtractString(value);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<DesktopStepDirective>(json, Json); }
        catch (JsonException) { return null; }
    }

    public static string? ExtractString(object? value) => value switch
    {
        null => null,
        string s => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement e => e.GetRawText(),
        _ => value.ToString(),
    };
}

/// <summary>Kinds of <see cref="DesktopStepDirective"/>.</summary>
public static class DesktopDirectiveKinds
{
    /// <summary>Suspended on a step bookmark; the client must execute <see cref="DesktopStepDirective.StepJson"/>.</summary>
    public const string Execute = "execute";

    /// <summary>Suspended asking the bridge to start <see cref="DesktopStepDirective.ChildRequests"/>.</summary>
    public const string SpawnRequest = "spawn_request";

    /// <summary>Suspended on the fan-in bookmark, awaiting <see cref="DesktopStepDirective.ChildInstanceIds"/>.</summary>
    public const string AwaitChildren = "await_children";

    /// <summary>Suspended on a durable human-wait bookmark awaiting <c>/internal/brain/v1/workflows/respond</c>.</summary>
    public const string AwaitHuman = "await_human";

    public const string Complete = "complete";
    public const string NotDelivered = "not_delivered";
    public const string Escalate = "escalate";
    public const string Halt = "halt";

    public static bool IsTerminal(string? kind) => kind is Complete or NotDelivered or Escalate or Halt;
}

/// <summary>One selectable choice offered by an <c>await_human</c> wait.</summary>
public sealed record DesktopWaitOption(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label);

/// <summary>One mailbox entry. Only the fields of its <see cref="Kind"/> are set.</summary>
public sealed record DesktopStepDirective
{
    public required string Kind { get; init; }
    public required string StageId { get; init; }

    /// <summary>The Elsa bookmark id the bridge must resume (the opaque <c>bookmark_token</c>).</summary>
    public string? BookmarkId { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.Execute"/>: the wire <c>InternalStep</c> JSON.</summary>
    public string? StepJson { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.SpawnRequest"/>: the children to start.</summary>
    public IReadOnlyList<DesktopChildRequest>? ChildRequests { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.AwaitChildren"/>: the children the fan-in waits for.</summary>
    public IReadOnlyList<string>? ChildInstanceIds { get; init; }

    public bool AwaitAll { get; init; } = true;

    /// <summary><see cref="DesktopDirectiveKinds.AwaitHuman"/> fields.</summary>
    public string? WaitId { get; init; }
    public string? WaitKind { get; init; }
    public string? WaitReasonCode { get; init; }
    public string? Question { get; init; }
    public IReadOnlyList<DesktopWaitOption>? Options { get; init; }
    public string? ActionKey { get; init; }
    public long? ExpiresAtMs { get; init; }

    /// <summary>Escalate / halt.</summary>
    public string? ReasonCode { get; init; }

    /// <summary>Escalate / halt.</summary>
    public string? Message { get; init; }
}

/// <summary>A child sub-workflow the parent asks the bridge to start at fan-out.</summary>
public sealed record DesktopChildRequest(string WorkflowId, string Role, string IssueJson);

/// <summary>A verified child completion delivered at fan-in.</summary>
public sealed record DesktopChildResult(string InstanceId, string Outcome);

/// <summary>
/// One lifecycle or stage event persisted inside the cell's workflow instance state
/// (and mirrored into <c>tamma:events</c> for DCB drain where enabled).
/// Contains fixed codes and identifiers only — never source code or secrets.
/// </summary>
public sealed record DesktopRunEvent
{
    [JsonPropertyName("seq")] public uint Seq { get; init; }
    [JsonPropertyName("at_ms")] public long AtMs { get; init; }
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    [JsonPropertyName("stage_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? StageId { get; init; }

    [JsonPropertyName("from_stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FromStage { get; init; }

    [JsonPropertyName("to_stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ToStage { get; init; }

    [JsonPropertyName("action_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKey { get; init; }

    [JsonPropertyName("action_outcome")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionOutcome { get; init; }

    [JsonPropertyName("wait_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WaitId { get; init; }

    [JsonPropertyName("choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Choice { get; init; }

    [JsonPropertyName("answered_by")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnsweredBy { get; init; }

    [JsonPropertyName("outcome")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }

    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }
}

/// <summary>Canonical event kind codes for Desktop Brain runs.</summary>
public static class DesktopRunEventKinds
{
    public const string RunStarted = "run.started";
    public const string StageChanged = "stage.changed";
    public const string ActionOutcome = "action.outcome";
    public const string AwaitingHuman = "run.awaiting_human";
    public const string Resumed = "run.resumed";
    public const string HumanWaitExpired = "run.human_wait_expired";
    public const string RunFinished = "run.finished";
}

/// <summary>
/// Persists run/stage events in the Elsa workflow instance's persisted properties
/// (<see cref="DesktopStepMailbox.EventsProperty"/>) AND emits matching <see cref="TammaEvent"/>
/// records into <c>tamma:events</c> so SaaS cells also drain them to DCB.
/// </summary>
public static class DesktopEventLedger
{
    private static readonly JsonSerializerOptions WireJson = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static void Append(
        ActivityExecutionContext context,
        string kind,
        string? stageId = null,
        string? fromStage = null,
        string? toStage = null,
        string? actionKey = null,
        string? actionOutcome = null,
        string? waitId = null,
        string? choice = null,
        string? answeredBy = null,
        string? outcome = null,
        string? reasonCode = null)
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var now = time.GetUtcNow();
        var props = context.WorkflowExecutionContext.Properties;

        var list = ReadFromProperty(props.TryGetValue(DesktopStepMailbox.EventsProperty, out var raw) ? raw : null);
        var nextSeq = list.Count == 0 ? 1u : list[^1].Seq + 1u;

        var ev = new DesktopRunEvent
        {
            Seq = nextSeq,
            AtMs = now.ToUnixTimeMilliseconds(),
            Kind = kind,
            StageId = stageId,
            FromStage = fromStage,
            ToStage = toStage,
            ActionKey = actionKey,
            ActionOutcome = actionOutcome,
            WaitId = waitId,
            Choice = choice,
            AnsweredBy = answeredBy,
            Outcome = outcome,
            ReasonCode = reasonCode,
        };

        if (list.Count >= DesktopStepMailbox.MaxEventsPerRun)
            list.RemoveAt(0);
        list.Add(ev);

        props[DesktopStepMailbox.EventsProperty] = JsonSerializer.Serialize(list, WireJson);

        // Mirror into tamma:events so SaaS cells also drain to DCB via EventPersistenceMiddleware.
        var data = new Dictionary<string, object?> { ["seq"] = nextSeq, ["kind"] = kind };
        if (stageId is not null) data["stageId"] = stageId;
        if (fromStage is not null) data["fromStage"] = fromStage;
        if (toStage is not null) data["toStage"] = toStage;
        if (actionKey is not null) data["actionKey"] = actionKey;
        if (actionOutcome is not null) data["actionOutcome"] = actionOutcome;
        if (waitId is not null) data["waitId"] = waitId;
        if (choice is not null) data["choice"] = choice;
        if (answeredBy is not null) data["answeredBy"] = answeredBy;
        if (outcome is not null) data["outcome"] = outcome;
        if (reasonCode is not null) data["reasonCode"] = reasonCode;

        var tammaEvent = new TammaEvent
        {
            EventType = $"BRAIN.{kind.ToUpperInvariant()}",
            Status = outcome is "escalated" or "halted" ? "warning" : "info",
            Timestamp = now.UtcDateTime,
            ActivityId = context.Activity.Id,
            ActivityName = context.Activity.Name ?? context.Activity.Type,
            WorkflowInstanceId = context.WorkflowExecutionContext.Id,
            Data = data,
            Tags = new Dictionary<string, object?>
            {
                ["component"] = "brain-cell",
                ["stage"] = stageId ?? toStage ?? string.Empty,
            },
        };

        var transient = context.WorkflowExecutionContext.TransientProperties;
        if (!transient.TryGetValue(EventDrain.EventsKey, out var existing) || existing is not List<TammaEvent> events)
        {
            events = new List<TammaEvent>();
            transient[EventDrain.EventsKey] = events;
        }
        events.Add(tammaEvent);
    }

    public static List<DesktopRunEvent> ReadEvents(WorkflowState state, uint afterSeq = 0)
    {
        var raw = state.Properties.TryGetValue(DesktopStepMailbox.EventsProperty, out var v) ? v : null;
        var all = ReadFromProperty(raw);
        return afterSeq == 0 ? all : all.Where(e => e.Seq > afterSeq).ToList();
    }

    private static List<DesktopRunEvent> ReadFromProperty(object? value)
    {
        var json = DesktopStepMailbox.ExtractString(value);
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<List<DesktopRunEvent>>(json, WireJson) ?? new(); }
        catch (JsonException) { return new(); }
    }
}
