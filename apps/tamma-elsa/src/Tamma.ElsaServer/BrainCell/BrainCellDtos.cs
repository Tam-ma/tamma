using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell;

// ─────────────────────────────────────────────────────────────────────────────
// Wire DTOs for the tamma-brain gateway → Elsa cell hop (/internal/brain/v1/*).
//
// These mirror `tamma_brain_protocol::v1` and `tamma_brain_protocol::v1::internal`
// field for field: snake_case keys, snake_case enum values, declaration order equal
// to the Rust struct order (serde writes fields in that order), `Option` fields
// omitted when null, and the two tagged enums:
//   * InternalCellDecision — adjacently tagged {"kind": "...", "body": {...}};
//     the unit variant `complete` is written as {"kind":"complete"}.
//   * ExactCall           — internally tagged {"type": "...", ...fields}.
// The JSON Schemas in tamma-brain `schemas/v1/internal_cell_*.json` and Rust-produced
// fixtures pin this format in BrainCellWireFormatTests.
// ─────────────────────────────────────────────────────────────────────────────

/// <summary>A string enum converter that writes snake_case names (serde <c>rename_all = "snake_case"</c>).</summary>
public sealed class SnakeCaseEnumConverter<TEnum> : JsonStringEnumConverter<TEnum>
    where TEnum : struct, Enum
{
    public SnakeCaseEnumConverter() : base(JsonNamingPolicy.SnakeCaseLower, allowIntegerValues: false) { }
}

[JsonConverter(typeof(SnakeCaseEnumConverter<CellPool>))]
public enum CellPool { Desktop, Saas }

[JsonConverter(typeof(SnakeCaseEnumConverter<SeatTier>))]
public enum SeatTier { Free, Pro, Team, Enterprise }

[JsonConverter(typeof(SnakeCaseEnumConverter<BrainRole>))]
public enum BrainRole { Planner, Implementer, Tester, Repairer, Reviewer, Orchestrator }

[JsonConverter(typeof(SnakeCaseEnumConverter<ModelTier>))]
public enum ModelTier { Fast, Balanced, Frontier }

[JsonConverter(typeof(SnakeCaseEnumConverter<ReceiptStatus>))]
public enum ReceiptStatus { Succeeded, Failed, NeedsRevision, Blocked }

[JsonConverter(typeof(SnakeCaseEnumConverter<ActionOutcome>))]
public enum ActionOutcome { Done, NeedsApproval, Denied }

[JsonConverter(typeof(SnakeCaseEnumConverter<HumanWaitKind>))]
public enum HumanWaitKind { Question, PlanDecision, ActionApproval, Escalation }

[JsonConverter(typeof(SnakeCaseEnumConverter<AnsweredBy>))]
public enum AnsweredBy { Auto, User }

[JsonConverter(typeof(SnakeCaseEnumConverter<ResumeState>))]
public enum ResumeState { Suspended, Interrupted }

[JsonConverter(typeof(SnakeCaseEnumConverter<DocumentKind>))]
public enum DocumentKind { Plan, Patch, Review, TestReport, Summary, Other }

[JsonConverter(typeof(SnakeCaseEnumConverter<ChildOutcome>))]
public enum ChildOutcome { Completed, Escalated, Halted }

[JsonConverter(typeof(SnakeCaseEnumConverter<HaltCode>))]
public enum HaltCode { StepBudgetExhausted, RunExpired, PolicyViolation, WaitExpired }

[JsonConverter(typeof(SnakeCaseEnumConverter<EvaluateKind>))]
public enum EvaluateKind { Ambiguity, PlanCritique, Gate }

[JsonConverter(typeof(SnakeCaseEnumConverter<AutonomyLevel>))]
public enum AutonomyLevel { Supervised, Guided, Autonomous }

[JsonConverter(typeof(SnakeCaseEnumConverter<GateVerdict>))]
public enum GateVerdict { Pass, Revise, Escalate }

[JsonConverter(typeof(SnakeCaseEnumConverter<BudgetHint>))]
public enum BudgetHint { Economy, Standard, Premium }

/// <summary>Wire spellings of <see cref="CellPool"/> (header + config values).</summary>
public static class CellPoolNames
{
    public const string Desktop = "desktop";
    public const string Saas = "saas";

    public static string ToWire(this CellPool pool) => pool == CellPool.Saas ? Saas : Desktop;

    public static bool TryParse(string? raw, out CellPool pool)
    {
        switch (raw)
        {
            case Desktop: pool = CellPool.Desktop; return true;
            case Saas: pool = CellPool.Saas; return true;
            default: pool = default; return false;
        }
    }
}

public sealed class IssueContext
{
    [JsonPropertyName("title")] public required string Title { get; init; }
    [JsonPropertyName("summary")] public string Summary { get; init; } = string.Empty;
    [JsonPropertyName("labels")] public List<string> Labels { get; init; } = new();

    [JsonPropertyName("language")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; init; }
}

public sealed class InternalCaller
{
    [JsonPropertyName("tenant_id")] public required string TenantId { get; init; }
    [JsonPropertyName("seat_id")] public required string SeatId { get; init; }
    [JsonPropertyName("seat_tier")] public required SeatTier SeatTier { get; init; }
    [JsonPropertyName("pool")] public required CellPool Pool { get; init; }
}

public sealed class DocumentSummary
{
    [JsonPropertyName("kind")] public required DocumentKind Kind { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
    [JsonPropertyName("byte_len")] public required ulong ByteLen { get; init; }
    [JsonPropertyName("summary")] public string Summary { get; init; } = string.Empty;
}

public sealed class ChildRunSummary
{
    [JsonPropertyName("child_run_id")] public required string ChildRunId { get; init; }
    [JsonPropertyName("outcome")] public required ChildOutcome Outcome { get; init; }
    [JsonPropertyName("completion_proof")] public required string CompletionProof { get; init; }
}

public sealed class StepReceipt
{
    [JsonPropertyName("status")] public required ReceiptStatus Status { get; init; }
    [JsonPropertyName("documents")] public List<DocumentSummary> Documents { get; init; } = new();

    [JsonPropertyName("tests_passed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TestsPassed { get; init; }

    [JsonPropertyName("lint_passed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LintPassed { get; init; }

    [JsonPropertyName("review_approved")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReviewApproved { get; init; }

    [JsonPropertyName("notes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Notes { get; init; }

    /// <summary>Rust: <c>skip_serializing_if = "Vec::is_empty"</c> — keep <c>null</c> for "empty".</summary>
    [JsonPropertyName("child_summaries")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChildRunSummary>? ChildSummaries { get; init; }

    [JsonPropertyName("action_outcome")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ActionOutcome? ActionOutcome { get; init; }

    [JsonPropertyName("action_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKey { get; init; }

    /// <summary>Sync stage: true when the branch got new commits from its base (verify runs again).</summary>
    [JsonPropertyName("changed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Changed { get; init; }

    /// <summary>Repo-hygiene contract v1: the step outcome (e.g. <c>staged</c>, <c>secret-staged</c>).</summary>
    [JsonPropertyName("outcome")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }

    /// <summary>Repo-hygiene contract v1: counts by category (<c>secret</c>, <c>generated</c>, <c>local</c>). Never paths.</summary>
    [JsonPropertyName("counts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, int>? Counts { get; init; }

    [JsonPropertyName("rules_added")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RulesAdded { get; init; }

    [JsonPropertyName("files_untracked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FilesUntracked { get; init; }

    /// <summary>The <c>accept</c> stage's counts. Never criterion text.</summary>
    [JsonPropertyName("acceptance")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AcceptanceCounts? Acceptance { get; init; }

    /// <summary>Triage stages only: the fixed label values the step decided (never issue text).</summary>
    [JsonPropertyName("triage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public TriageReceipt? Triage { get; init; }
}

/// <summary>Final acceptance counts on an <c>accept</c> receipt.</summary>
public sealed class AcceptanceCounts
{
    [JsonPropertyName("criteria")] public required int Criteria { get; init; }
    [JsonPropertyName("met")] public required int Met { get; init; }
    [JsonPropertyName("unmet")] public required int Unmet { get; init; }
    [JsonPropertyName("untested")] public required int Untested { get; init; }
}

/// <summary>
/// What a <c>desktop-triage</c> step reports back. Closed values only — the cell sees
/// labels, never the issue text. Every field is optional; each stage reads the ones it needs.
/// </summary>
public sealed class TriageReceipt
{
    /// <summary><c>ambiguity.score</c>: <c>clear</c> | <c>ambiguous</c>.</summary>
    [JsonPropertyName("clarity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Clarity { get; init; }

    /// <summary><c>decision.draft</c>: a triage kind (<c>ui-bug</c> .. <c>question</c>).</summary>
    [JsonPropertyName("kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Kind { get; init; }

    /// <summary><c>decision.draft</c>: <c>p0</c> .. <c>p3</c>.</summary>
    [JsonPropertyName("priority")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Priority { get; init; }

    /// <summary><c>decision.draft</c>: <c>auto</c> | <c>assist</c> | <c>needs-human</c>.</summary>
    [JsonPropertyName("automation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Automation { get; init; }

    /// <summary><c>decision.draft</c>: split the issue into child issues.</summary>
    [JsonPropertyName("split")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Split { get; init; }

    /// <summary><c>split.decompose</c> / <c>split.create</c>: how many child issues.</summary>
    [JsonPropertyName("child_count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? ChildCount { get; init; }
}

public sealed class InternalCellStartRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }
    [JsonPropertyName("issue")] public required IssueContext Issue { get; init; }

    [JsonPropertyName("protocol_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProtocolVersion { get; init; }

    [JsonPropertyName("trigger")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Trigger { get; init; }
}

public sealed class InternalChildResult
{
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("outcome")] public required ChildOutcome Outcome { get; init; }
}

public sealed class InternalCellNextStepRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }
    [JsonPropertyName("step_seq")] public required uint StepSeq { get; init; }
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("receipt")] public required StepReceipt Receipt { get; init; }

    /// <summary>Rust: <c>skip_serializing_if = "Vec::is_empty"</c> — keep <c>null</c> for "empty".</summary>
    [JsonPropertyName("children")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<InternalChildResult>? Children { get; init; }
}

public sealed class InternalCellRespondRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }

    [JsonPropertyName("wait_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WaitId { get; init; }

    [JsonPropertyName("choice")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Choice { get; init; }

    [JsonPropertyName("answer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Answer { get; init; }

    [JsonPropertyName("answered_by")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnsweredBy? AnsweredBy { get; init; }

    [JsonPropertyName("resume_state")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResumeState? ResumeState { get; init; }

    [JsonPropertyName("expired")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Expired { get; init; }
}

public sealed class InternalCellEventsRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("after_seq")] public uint AfterSeq { get; init; }
}

public sealed class RunEventDto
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
    public AnsweredBy? AnsweredBy { get; init; }

    [JsonPropertyName("outcome")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Outcome { get; init; }

    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }
}

public sealed class RunEventsResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }
    [JsonPropertyName("events")] public List<RunEventDto> Events { get; init; } = new();
}

public sealed class InternalCellEvaluateRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }
    [JsonPropertyName("kind")] public required EvaluateKind Kind { get; init; }
    [JsonPropertyName("autonomy")] public required AutonomyLevel Autonomy { get; init; }

    [JsonPropertyName("issue")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IssueContext? Issue { get; init; }

    [JsonPropertyName("receipt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StepReceipt? Receipt { get; init; }
}

public sealed class ModelOffer
{
    [JsonPropertyName("model_id")] public required string ModelId { get; init; }
    [JsonPropertyName("tier")] public required ModelTier Tier { get; init; }

    [JsonPropertyName("cost_weight")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public float? CostWeight { get; init; }
}

public sealed class ProviderOffer
{
    [JsonPropertyName("provider")] public required string Provider { get; init; }

    /// <summary>Rust: <c>#[serde(default = "default_true")]</c>.</summary>
    [JsonPropertyName("healthy")] public bool Healthy { get; init; } = true;

    [JsonPropertyName("models")] public required List<ModelOffer> Models { get; init; }
}

public sealed class InternalCellOrcRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }
    [JsonPropertyName("providers")] public List<ProviderOffer> Providers { get; init; } = new();

    [JsonPropertyName("budget")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BudgetHint? Budget { get; init; }

    [JsonPropertyName("previous_provider")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? PreviousProvider { get; init; }
}

// ─── ExactCall (internally tagged by "type") ────────────────────────────────

[JsonConverter(typeof(ExactCallConverter))]
public abstract record ExactCall
{
    public sealed record ProviderTurn(BrainRole Role, ModelTier Tier, IReadOnlyList<string> AllowedTools, ushort MaxTurns) : ExactCall;
    public sealed record VerifyGate(string GateId, IReadOnlyList<string> RequiredChecks) : ExactCall;
    public sealed record GitAction(string ActionKey) : ExactCall;
    public sealed record McpTool(string Server, string Tool, string ArgsSchemaRef) : ExactCall;

    /// <summary>Structural equality over the list fields (records compare lists by reference).</summary>
    public static bool SameAs(ExactCall a, ExactCall b) => (a, b) switch
    {
        (ProviderTurn x, ProviderTurn y) => x.Role == y.Role && x.Tier == y.Tier && x.MaxTurns == y.MaxTurns
                                            && x.AllowedTools.SequenceEqual(y.AllowedTools),
        (VerifyGate x, VerifyGate y) => x.GateId == y.GateId && x.RequiredChecks.SequenceEqual(y.RequiredChecks),
        _ => a.Equals(b),
    };
}

/// <summary>
/// serde <c>#[serde(tag = "type", rename_all = "snake_case", deny_unknown_fields)]</c>:
/// the discriminator is written first, and unknown fields are rejected on read.
/// </summary>
public sealed class ExactCallConverter : JsonConverter<ExactCall>
{
    public override ExactCall Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var o = doc.RootElement;
        if (o.ValueKind != JsonValueKind.Object) throw new JsonException("exact_call must be an object");
        var type = Str(o, "type");

        ExactCall call;
        string[] allowed;
        switch (type)
        {
            case "provider_turn":
                allowed = new[] { "type", "role", "tier", "allowed_tools", "max_turns" };
                call = new ExactCall.ProviderTurn(
                    Enum<BrainRole>(o, "role", options),
                    Enum<ModelTier>(o, "tier", options),
                    StrList(o, "allowed_tools"),
                    Req(o, "max_turns").GetUInt16());
                break;
            case "verify_gate":
                allowed = new[] { "type", "gate_id", "required_checks" };
                call = new ExactCall.VerifyGate(Str(o, "gate_id"), StrList(o, "required_checks"));
                break;
            case "git_action":
                allowed = new[] { "type", "action_key" };
                call = new ExactCall.GitAction(Str(o, "action_key"));
                break;
            case "mcp_tool":
                allowed = new[] { "type", "server", "tool", "args_schema_ref" };
                call = new ExactCall.McpTool(Str(o, "server"), Str(o, "tool"), Str(o, "args_schema_ref"));
                break;
            default:
                throw new JsonException("unknown exact_call type");
        }

        foreach (var p in o.EnumerateObject())
            if (Array.IndexOf(allowed, p.Name) < 0)
                throw new JsonException($"unknown field '{p.Name}' in exact_call");
        return call;
    }

    public override void Write(Utf8JsonWriter writer, ExactCall value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        switch (value)
        {
            case ExactCall.ProviderTurn p:
                writer.WriteString("type", "provider_turn");
                writer.WritePropertyName("role");
                JsonSerializer.Serialize(writer, p.Role, options);
                writer.WritePropertyName("tier");
                JsonSerializer.Serialize(writer, p.Tier, options);
                WriteList(writer, "allowed_tools", p.AllowedTools);
                writer.WriteNumber("max_turns", p.MaxTurns);
                break;
            case ExactCall.VerifyGate g:
                writer.WriteString("type", "verify_gate");
                writer.WriteString("gate_id", g.GateId);
                WriteList(writer, "required_checks", g.RequiredChecks);
                break;
            case ExactCall.GitAction a:
                writer.WriteString("type", "git_action");
                writer.WriteString("action_key", a.ActionKey);
                break;
            case ExactCall.McpTool m:
                writer.WriteString("type", "mcp_tool");
                writer.WriteString("server", m.Server);
                writer.WriteString("tool", m.Tool);
                writer.WriteString("args_schema_ref", m.ArgsSchemaRef);
                break;
            default:
                throw new JsonException("unknown exact_call variant");
        }
        writer.WriteEndObject();
    }

    private static void WriteList(Utf8JsonWriter w, string name, IEnumerable<string> items)
    {
        w.WriteStartArray(name);
        foreach (var i in items) w.WriteStringValue(i);
        w.WriteEndArray();
    }

    private static JsonElement Req(JsonElement o, string name)
        => o.TryGetProperty(name, out var v) ? v : throw new JsonException($"missing field '{name}'");

    private static string Str(JsonElement o, string name)
    {
        var v = Req(o, name);
        return v.ValueKind == JsonValueKind.String ? v.GetString()! : throw new JsonException($"'{name}' must be a string");
    }

    private static List<string> StrList(JsonElement o, string name)
    {
        var v = Req(o, name);
        if (v.ValueKind != JsonValueKind.Array) throw new JsonException($"'{name}' must be an array");
        return v.EnumerateArray().Select(e => e.ValueKind == JsonValueKind.String
            ? e.GetString()!
            : throw new JsonException($"'{name}' must hold strings")).ToList();
    }

    private static T Enum<T>(JsonElement o, string name, JsonSerializerOptions options) where T : struct, System.Enum
        => Req(o, name).Deserialize<T>(options);
}

public sealed class InternalStep
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("role")] public required BrainRole Role { get; init; }
    [JsonPropertyName("recommended_tier")] public required ModelTier RecommendedTier { get; init; }
    [JsonPropertyName("brief")] public required string Brief { get; init; }
    [JsonPropertyName("acceptance_checks")] public List<string> AcceptanceChecks { get; init; } = new();
    [JsonPropertyName("exact_calls")] public List<ExactCall> ExactCalls { get; init; } = new();
    [JsonPropertyName("max_retries")] public byte MaxRetries { get; init; }
}

public sealed class InternalChildSpawn
{
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }
    [JsonPropertyName("role")] public required BrainRole Role { get; init; }
    [JsonPropertyName("step")] public required InternalStep Step { get; init; }
}

public sealed class EscalationDirective
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("reason_code")] public required string ReasonCode { get; init; }
    [JsonPropertyName("message")] public required string Message { get; init; }
}

public sealed class HaltReason
{
    [JsonPropertyName("code")] public required HaltCode Code { get; init; }
    [JsonPropertyName("message")] public required string Message { get; init; }
}

public sealed class SpawnSubWorkflowsBody
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("await_all")] public required bool AwaitAll { get; init; }
    [JsonPropertyName("children")] public required List<InternalChildSpawn> Children { get; init; }
}

public sealed class WaitOption
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("label")] public required string Label { get; init; }
}

public sealed class InternalAwaitHuman
{
    [JsonPropertyName("wait_id")] public required string WaitId { get; init; }
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("kind")] public required HumanWaitKind Kind { get; init; }

    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }

    [JsonPropertyName("question")] public required string Question { get; init; }
    [JsonPropertyName("options")] public List<WaitOption> Options { get; init; } = new();

    [JsonPropertyName("action_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKey { get; init; }

    [JsonPropertyName("expires_at_ms")] public required long ExpiresAtMs { get; init; }
}

// ─── InternalCellDecision (adjacently tagged: kind + body) ──────────────────

[JsonConverter(typeof(InternalCellDecisionConverter))]
public abstract record InternalCellDecision
{
    public const string KindExecute = "execute";
    public const string KindComplete = "complete";
    public const string KindNotDelivered = "not_delivered";
    public const string KindEscalate = "escalate";
    public const string KindHalt = "halt";
    public const string KindSpawnSubWorkflows = "spawn_sub_workflows";
    public const string KindAwaitHuman = "await_human";

    [JsonIgnore] public abstract string Kind { get; }

    public sealed record Execute(InternalStep Step) : InternalCellDecision
    {
        public override string Kind => KindExecute;
    }

    public sealed record Complete : InternalCellDecision
    {
        public override string Kind => KindComplete;
    }

    public sealed record NotDelivered : InternalCellDecision
    {
        public override string Kind => KindNotDelivered;
    }

    public sealed record Escalate(EscalationDirective Directive) : InternalCellDecision
    {
        public override string Kind => KindEscalate;
    }

    public sealed record Halt(HaltReason Reason) : InternalCellDecision
    {
        public override string Kind => KindHalt;
    }

    public sealed record SpawnSubWorkflows(SpawnSubWorkflowsBody Body) : InternalCellDecision
    {
        public override string Kind => KindSpawnSubWorkflows;
    }

    public sealed record AwaitHuman(InternalAwaitHuman Wait) : InternalCellDecision
    {
        public override string Kind => KindAwaitHuman;
    }
}

/// <summary>serde <c>#[serde(tag = "kind", content = "body", rename_all = "snake_case")]</c>.</summary>
public sealed class InternalCellDecisionConverter : JsonConverter<InternalCellDecision>
{
    public override InternalCellDecision Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var o = doc.RootElement;
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("kind", out var k) || k.ValueKind != JsonValueKind.String)
            throw new JsonException("decision must be an object with a string 'kind'");

        var kind = k.GetString();
        o.TryGetProperty("body", out var body);
        T Body<T>() => body.ValueKind == JsonValueKind.Object
            ? body.Deserialize<T>(options) ?? throw new JsonException("decision body is null")
            : throw new JsonException($"decision '{kind}' requires a body");

        return kind switch
        {
            InternalCellDecision.KindExecute => new InternalCellDecision.Execute(Body<InternalStep>()),
            InternalCellDecision.KindComplete => new InternalCellDecision.Complete(),
            InternalCellDecision.KindNotDelivered => new InternalCellDecision.NotDelivered(),
            InternalCellDecision.KindEscalate => new InternalCellDecision.Escalate(Body<EscalationDirective>()),
            InternalCellDecision.KindHalt => new InternalCellDecision.Halt(Body<HaltReason>()),
            InternalCellDecision.KindSpawnSubWorkflows => new InternalCellDecision.SpawnSubWorkflows(Body<SpawnSubWorkflowsBody>()),
            InternalCellDecision.KindAwaitHuman => new InternalCellDecision.AwaitHuman(Body<InternalAwaitHuman>()),
            _ => throw new JsonException("unknown decision kind"),
        };
    }

    public override void Write(Utf8JsonWriter writer, InternalCellDecision value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", value.Kind);
        switch (value)
        {
            case InternalCellDecision.Execute e:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, e.Step, options);
                break;
            case InternalCellDecision.Escalate e:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, e.Directive, options);
                break;
            case InternalCellDecision.Halt h:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, h.Reason, options);
                break;
            case InternalCellDecision.SpawnSubWorkflows s:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, s.Body, options);
                break;
            case InternalCellDecision.AwaitHuman w:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, w.Wait, options);
                break;
            case InternalCellDecision.Complete:
            case InternalCellDecision.NotDelivered:
                break; // unit variants: {"kind":"complete"} / {"kind":"not_delivered"}
        }
        writer.WriteEndObject();
    }
}

public sealed class InternalCellDirectiveResponse
{
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }
    [JsonPropertyName("pack_version")] public required string PackVersion { get; init; }
    [JsonPropertyName("decision")] public required InternalCellDecision Decision { get; init; }
}

public sealed class Finding
{
    [JsonPropertyName("code")] public required string Code { get; init; }
    [JsonPropertyName("message")] public required string Message { get; init; }
}

public sealed class EvaluateResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;
    [JsonPropertyName("kind")] public required EvaluateKind Kind { get; init; }
    [JsonPropertyName("verdict")] public required GateVerdict Verdict { get; init; }
    [JsonPropertyName("score")] public required float Score { get; init; }
    [JsonPropertyName("proceed_autonomously")] public required bool ProceedAutonomously { get; init; }
    [JsonPropertyName("findings")] public List<Finding> Findings { get; init; } = new();
}

public sealed class ProviderSelection
{
    [JsonPropertyName("provider")] public required string Provider { get; init; }
    [JsonPropertyName("model_id")] public required string ModelId { get; init; }
    [JsonPropertyName("tier")] public required ModelTier Tier { get; init; }
}

public sealed class OrcDecideResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("role")] public required BrainRole Role { get; init; }
    [JsonPropertyName("tier")] public required ModelTier Tier { get; init; }

    [JsonPropertyName("selection")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProviderSelection? Selection { get; init; }

    [JsonPropertyName("fallbacks")] public List<ProviderSelection> Fallbacks { get; init; } = new();
    [JsonPropertyName("rationale_code")] public required string RationaleCode { get; init; }
}

/// <summary>Constants + the one serializer configuration used on the wire.</summary>
public static class BrainCellWire
{
    public const string ProtocolVersion = "v1";

    public const string PathPrefix = "/internal/brain/v1";
    public const string PathStart = "/internal/brain/v1/workflows/start";
    public const string PathNextStep = "/internal/brain/v1/workflows/next-step";
    public const string PathRespond = "/internal/brain/v1/workflows/respond";
    public const string PathEvents = "/internal/brain/v1/workflows/events";
    public const string PathEvaluate = "/internal/brain/v1/workflows/evaluate";
    public const string PathOrcDecide = "/internal/brain/v1/orc/decide";
    public const string PathHealth = "/internal/brain/v1/health";

    public const string HeaderSig = "X-Tamma-Brain-Sig";
    public const string HeaderTs = "X-Tamma-Brain-Ts";
    public const string HeaderPool = "X-Tamma-Pool";
    public const string HeaderCellId = "X-Tamma-Cell-Id";
    public const string HeaderTenantId = "X-Tamma-Tenant-Id";

    /// <summary><c>tamma_brain_protocol::limits::MAX_BODY_BYTES</c>.</summary>
    public const int MaxBodyBytes = 256 * 1024;

    /// <summary>
    /// Compact, no naming policy (every name is explicit), relaxed escaping off so the
    /// output matches serde_json byte-for-byte for ASCII content.
    /// </summary>
    public static JsonSerializerOptions Options { get; } = new()
    {
        PropertyNamingPolicy = null,
        WriteIndented = false,
        Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        NumberHandling = JsonNumberHandling.Strict,
    };

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);

    public static T Deserialize<T>(string json)
        => JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("null payload");

    public static T Deserialize<T>(ReadOnlySpan<byte> json)
        => JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("null payload");
}
