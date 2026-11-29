using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// The per-instance step mailbox shared by <see cref="WaitForDesktopStepActivity"/> (writer)
/// and the cell bridge in <c>Tamma.ElsaServer.BrainCell</c> (reader).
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

    /// <summary>Resume input: the client's step receipt, wire JSON (snake_case).</summary>
    public const string InputReceipt = "brainCellReceipt";

    /// <summary>Resume input at fan-in: verified children, JSON array of <see cref="DesktopChildResult"/>.</summary>
    public const string InputChildren = "brainCellChildren";

    /// <summary>Resume input after fan-out: the started child instance ids, JSON string array.</summary>
    public const string InputSpawnedChildIds = "brainCellSpawnedChildIds";

    /// <summary>Workflow output on a finished instance: <c>completed</c> | <c>escalated</c> | <c>halted</c>.</summary>
    public const string OutcomeOutput = "brainOutcome";

    public static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static string Serialize(DesktopStepDirective directive) => JsonSerializer.Serialize(directive, Json);

    /// <summary>Reads the directive from a property value (a string, or a JSON element after a store round-trip).</summary>
    public static DesktopStepDirective? Read(object? value)
    {
        var json = value switch
        {
            null => null,
            string s => s,
            JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
            JsonElement e => e.GetRawText(),
            _ => value.ToString(),
        };
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<DesktopStepDirective>(json, Json); }
        catch (JsonException) { return null; }
    }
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

    public const string Complete = "complete";
    public const string Escalate = "escalate";
    public const string Halt = "halt";

    public static bool IsTerminal(string? kind) => kind is Complete or Escalate or Halt;
}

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

    /// <summary>Escalate / halt.</summary>
    public string? ReasonCode { get; init; }

    /// <summary>Escalate / halt.</summary>
    public string? Message { get; init; }
}

/// <summary>A child sub-workflow the parent asks the bridge to start at fan-out.</summary>
/// <param name="WorkflowId">Brain workflow id of the child (e.g. <c>desktop-subtask</c>).</param>
/// <param name="Role">Wire role (<c>implementer</c>, …).</param>
/// <param name="IssueJson">The child's wire <c>IssueContext</c> JSON.</param>
public sealed record DesktopChildRequest(string WorkflowId, string Role, string IssueJson);

/// <summary>A verified child completion delivered at fan-in.</summary>
/// <param name="InstanceId">Child Elsa instance id.</param>
/// <param name="Outcome">Wire <c>ChildOutcome</c>: <c>completed</c> | <c>escalated</c> | <c>halted</c>.</param>
public sealed record DesktopChildResult(string InstanceId, string Outcome);
