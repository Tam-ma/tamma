using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;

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

[JsonConverter(typeof(BrainRoleJsonConverter))]
public enum BrainRole
{
    // 15 canonical roles (Story D15-1)
    Orchestrator,
    ProductOwner,
    Developer,
    Devops,
    Sre,
    Tester,
    Architect,
    Reviewer,
    Pentester,
    TechWriter,
    UxDesigner,
    Researcher,
    Dba,
    ScrumMaster,
    Support,

    // Legacy v1/v2 wire roles kept for backward compatibility with existing v1/v2 workflows & fixtures
    Planner,
    Implementer,
    Repairer,
}

/// <summary>
/// Serializes and deserializes <see cref="BrainRole"/> as canonical snake_case wire strings.
/// Supports the 15 canonical roles plus the 3 legacy v1/v2 wire roles (<c>planner</c>,
/// <c>implementer</c>, <c>repairer</c>), and explicitly rejects <c>"triager"</c> and unknown values.
/// </summary>
public sealed class BrainRoleJsonConverter : JsonConverter<BrainRole>
{
    public override BrainRole Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType != JsonTokenType.String)
            throw new JsonException("role must be a string");
        var raw = reader.GetString();
        if (BrainRoles.TryParseWire(raw, out var role))
            return role;
        throw new JsonException($"invalid or unsupported role '{raw}'");
    }

    public override void Write(Utf8JsonWriter writer, BrainRole value, JsonSerializerOptions options)
        => writer.WriteStringValue(value.ToWire());
}

/// <summary>Canonical 15-role catalog and wire names for <see cref="BrainRole"/> (D15-1).</summary>
public static class BrainRoles
{
    /// <summary>The 15 canonical roles in specification order.</summary>
    public static readonly IReadOnlyList<BrainRole> Canonical = new[]
    {
        BrainRole.Orchestrator,
        BrainRole.ProductOwner,
        BrainRole.Developer,
        BrainRole.Devops,
        BrainRole.Sre,
        BrainRole.Tester,
        BrainRole.Architect,
        BrainRole.Reviewer,
        BrainRole.Pentester,
        BrainRole.TechWriter,
        BrainRole.UxDesigner,
        BrainRole.Researcher,
        BrainRole.Dba,
        BrainRole.ScrumMaster,
        BrainRole.Support,
    };

    public static string ToWire(this BrainRole role) => role switch
    {
        BrainRole.Orchestrator => "orchestrator",
        BrainRole.ProductOwner => "product_owner",
        BrainRole.Developer => "developer",
        BrainRole.Devops => "devops",
        BrainRole.Sre => "sre",
        BrainRole.Tester => "tester",
        BrainRole.Architect => "architect",
        BrainRole.Reviewer => "reviewer",
        BrainRole.Pentester => "pentester",
        BrainRole.TechWriter => "tech_writer",
        BrainRole.UxDesigner => "ux_designer",
        BrainRole.Researcher => "researcher",
        BrainRole.Dba => "dba",
        BrainRole.ScrumMaster => "scrum_master",
        BrainRole.Support => "support",
        BrainRole.Planner => "planner",
        BrainRole.Implementer => "implementer",
        BrainRole.Repairer => "repairer",
        _ => throw new ArgumentOutOfRangeException(nameof(role), role, "Unknown BrainRole"),
    };

    /// <summary>
    /// Parses an active wire role string (canonical 15 roles + legacy v1/v2 wire roles
    /// <c>planner</c>, <c>implementer</c>, <c>repairer</c>). Explicitly rejects <c>"triager"</c>
    /// and any unknown role string.
    /// </summary>
    public static bool TryParseWire(string? raw, out BrainRole role)
    {
        switch (raw?.Trim())
        {
            case "orchestrator": role = BrainRole.Orchestrator; return true;
            case "product_owner": role = BrainRole.ProductOwner; return true;
            case "developer": role = BrainRole.Developer; return true;
            case "devops": role = BrainRole.Devops; return true;
            case "sre": role = BrainRole.Sre; return true;
            case "tester": role = BrainRole.Tester; return true;
            case "architect": role = BrainRole.Architect; return true;
            case "reviewer": role = BrainRole.Reviewer; return true;
            case "pentester": role = BrainRole.Pentester; return true;
            case "tech_writer": role = BrainRole.TechWriter; return true;
            case "ux_designer": role = BrainRole.UxDesigner; return true;
            case "researcher": role = BrainRole.Researcher; return true;
            case "dba": role = BrainRole.Dba; return true;
            case "scrum_master": role = BrainRole.ScrumMaster; return true;
            case "support": role = BrainRole.Support; return true;
            // Legacy v1/v2 wire roles:
            case "planner": role = BrainRole.Planner; return true;
            case "implementer": role = BrainRole.Implementer; return true;
            case "repairer": role = BrainRole.Repairer; return true;
            default:
                role = default;
                return false;
        }
    }
}

[JsonConverter(typeof(SnakeCaseEnumConverter<ModelTier>))]
public enum ModelTier { Fast, Balanced, Frontier }

[JsonConverter(typeof(SnakeCaseEnumConverter<ReceiptStatus>))]
public enum ReceiptStatus { Succeeded, Failed, NeedsRevision, Blocked }

[JsonConverter(typeof(SnakeCaseEnumConverter<ActionOutcome>))]
public enum ActionOutcome { Done, NeedsApproval, Denied, NothingToDo }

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
public enum HaltCode { StepBudgetExhausted, RunExpired, PolicyViolation, WaitExpired, Cancelled }

[JsonConverter(typeof(SnakeCaseEnumConverter<EvaluateKind>))]
public enum EvaluateKind { Ambiguity, PlanCritique, Gate }

[JsonConverter(typeof(SnakeCaseEnumConverter<AutonomyLevel>))]
public enum AutonomyLevel { Supervised, Guided, Autonomous }

[JsonConverter(typeof(SnakeCaseEnumConverter<GateVerdict>))]
public enum GateVerdict { Pass, Revise, Escalate }

[JsonConverter(typeof(SnakeCaseEnumConverter<BudgetHint>))]
public enum BudgetHint { Economy, Standard, Premium }

/// <summary>Where a Desktop run's work request came from.</summary>
[JsonConverter(typeof(SnakeCaseEnumConverter<RunOrigin>))]
public enum RunOrigin { Chat, Issue, Connector }

// ─── Protocol v3 Enums (D14-1) ──────────────────────────────────────────────

[JsonConverter(typeof(SnakeCaseEnumConverter<TriggerKind>))]
public enum TriggerKind
{
    ProjectAdded,
    ProjectOpened,
    ProjectRemoved,
    RepoPulled,
    IssueQueued,
    ManualProjectCheck,
    QueuedWorkReady,
}

[JsonConverter(typeof(SnakeCaseEnumConverter<PullSource>))]
public enum PullSource { LivePull, OnProjectOpen }

[JsonConverter(typeof(SnakeCaseEnumConverter<PendingTriggerKind>))]
public enum PendingTriggerKind { QueuedWork, PullHygieneFollowUp }

[JsonConverter(typeof(SnakeCaseEnumConverter<CallerKind>))]
public enum CallerKind { Person, Agent, Unattended }

[JsonConverter(typeof(SnakeCaseEnumConverter<StepKind>))]
public enum StepKind
{
    ProviderTurn,
    VerifyGate,
    GitAction,
    McpTool,
    ProjectProbe,
    HygieneAction,
    DoneFacts,
    TrackerAction,
    ComposeInstructions,
}

[JsonConverter(typeof(SnakeCaseEnumConverter<ImportanceLevel>))]
public enum ImportanceLevel { Normal, Important, Critical }

[JsonConverter(typeof(SnakeCaseEnumConverter<StepApprovalMode>))]
public enum StepApprovalMode { Auto, AlwaysAsk }

[JsonConverter(typeof(SnakeCaseEnumConverter<CheckSource>))]
public enum CheckSource { Confirmed, ManifestDiscovered, Declared }

[JsonConverter(typeof(SnakeCaseEnumConverter<ProjectProbeKind>))]
public enum ProjectProbeKind
{
    GitStatus,
    GitRemote,
    ProjectType,
    AgentInstructions,
    CheckDiscovery,
    HygieneScan,
}

[JsonConverter(typeof(SnakeCaseEnumConverter<HygieneOp>))]
public enum HygieneOp { Scan, Propose, Apply }

[JsonConverter(typeof(SnakeCaseEnumConverter<InterventionKind>))]
public enum InterventionKind { Steer, SkipStep, Replan, SwitchFlow }

[JsonConverter(typeof(SnakeCaseEnumConverter<ProjectType>))]
public enum ProjectType
{
    CodeSingle,
    CodeMonorepo,
    DocsOnly,
    ConfigOnly,
    Empty,
    Unknown,
}

[JsonConverter(typeof(SnakeCaseEnumConverter<ReviewVerdict>))]
public enum ReviewVerdict { Approved, ChangesRequested, NeedsDiscussion, Rejected, Unclear }

[JsonConverter(typeof(SnakeCaseEnumConverter<CheckOutcomeStatus>))]
public enum CheckOutcomeStatus { Passed, Failed, TimedOut, Skipped, Missing }

[JsonConverter(typeof(SnakeCaseEnumConverter<DoneGateStatus>))]
public enum DoneGateStatus { Passed, Failed, Skipped, NotApplicable }

/// <summary>
/// Strict JSON converter for <c>autonomy_dial</c> (<c>0..=100</c>). Rejects <c>101..=255</c>
/// (and negative or out-of-range integers) with <see cref="JsonException"/> — NEVER clamps.
/// </summary>
public sealed class AutonomyDialJsonConverter : JsonConverter<byte?>
{
    public override byte? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        if (reader.TokenType != JsonTokenType.Number || !reader.TryGetInt32(out var raw))
            throw new JsonException("autonomy_dial must be an integer in 0..=100");
        if (raw is < 0 or > BrainCellValidation.MaxAutonomyDial)
            throw new JsonException($"autonomy_dial must be in 0..={BrainCellValidation.MaxAutonomyDial}, got {raw}");
        return (byte)raw;
    }

    public override void Write(Utf8JsonWriter writer, byte? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        if (value.Value > BrainCellValidation.MaxAutonomyDial)
            throw new JsonException($"autonomy_dial must be in 0..={BrainCellValidation.MaxAutonomyDial}, got {value.Value}");
        writer.WriteNumberValue(value.Value);
    }
}

/// <summary>
/// Reads <see cref="StepReceipt.ChecksAbsent"/> so wrong JSON shapes (<c>"lint"</c>, <c>{}</c>,
/// <c>[1]</c>, <c>[null]</c>, <c>[{"lint":null}]</c>) return <see cref="DesktopChecksAbsent.InvalidSentinel"/>
/// instead of throwing <see cref="JsonException"/>, allowing the bridge to answer <c>400 invalid_checks_absent</c>.
/// A <c>null</c> for the whole field counts as absent.
/// </summary>
public sealed class ChecksAbsentListConverter : JsonConverter<List<string>?>
{
    public override List<string>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null)
            return null;
        if (reader.TokenType != JsonTokenType.StartArray)
        {
            reader.Skip();
            return DesktopChecksAbsent.InvalidSentinel;
        }
        var list = new List<string>();
        var invalid = false;
        while (reader.Read() && reader.TokenType != JsonTokenType.EndArray)
        {
            if (reader.TokenType == JsonTokenType.String && !invalid && list.Count < DesktopChecksAbsent.MaxItems)
            {
                list.Add(reader.GetString()!);
            }
            else
            {
                invalid = true;
                reader.Skip();
            }
        }
        return invalid ? DesktopChecksAbsent.InvalidSentinel : list;
    }

    public override void Write(Utf8JsonWriter writer, List<string>? value, JsonSerializerOptions options)
    {
        if (value is null)
        {
            writer.WriteNullValue();
            return;
        }
        writer.WriteStartArray();
        foreach (var item in value)
            writer.WriteStringValue(item);
        writer.WriteEndArray();
    }
}

/// <summary>Shared strict validators for v3 wire requests and facts (never clamping).</summary>
public static class BrainCellValidation
{
    public const byte MaxAutonomyDial = 100;
    public const uint MaxHygieneCount = 100_000;
    public const int MaxClientRequestIdLength = 128;
    /// <summary>Most project ids one <c>/triggers/pending</c> poll may name (the gateway's and Desktop's limit).</summary>
    public const int MaxProjectIds = 128;

    public static bool IsValidAutonomyDial(byte? dial) => dial is null or <= MaxAutonomyDial;

    /// <summary>
    /// A client request id as Desktop and the gateway check it: not blank, at most
    /// <see cref="MaxClientRequestIdLength"/> UTF-8 bytes, and no control character.
    /// </summary>
    public static bool IsValidClientRequestId(string? id)
        => !string.IsNullOrWhiteSpace(id)
           && System.Text.Encoding.UTF8.GetByteCount(id) <= MaxClientRequestIdLength
           && !id.Any(char.IsControl);

    /// <summary>Validates a <see cref="FireTriggerRequest"/> or returns a log-safe error code.</summary>
    public static string? ValidateFireTrigger(TriggerKind trigger, string? clientRequestId, PullFacts? pullFacts, ClientStartFacts? clientFacts)
    {
        if (!IsValidClientRequestId(clientRequestId))
            return "invalid_client_request_id";
        if (trigger == TriggerKind.RepoPulled && pullFacts is null)
            return "pull_facts_required";
        if (trigger != TriggerKind.RepoPulled && pullFacts is not null)
            return "pull_facts_forbidden";
        if (!IsValidAutonomyDial(clientFacts?.AutonomyDial))
            return "invalid_autonomy_dial";
        return null;
    }

    public static string? ValidateFireTrigger(FireTriggerRequest request)
        => ValidateFireTrigger(request.Trigger, request.ClientRequestId, request.PullFacts, request.ClientFacts);

    public static string? ValidateFireTrigger(InternalCellFireTriggerRequest request)
        => ValidateFireTrigger(request.Trigger, request.ClientRequestId, request.PullFacts, request.ClientFacts);

    public static string? ValidateHygieneCounts(HygieneReceiptDto? hygiene)
    {
        if (hygiene is null) return null;
        if (hygiene.Counts is { } c && (c.Secret > MaxHygieneCount || c.Generated > MaxHygieneCount || c.Local > MaxHygieneCount))
            return "hygiene_count_out_of_range";
        if (hygiene.RulesAdded is > MaxHygieneCount || hygiene.FilesUntracked is > MaxHygieneCount)
            return "hygiene_count_out_of_range";
        return null;
    }
}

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
    /// <summary>Empty when the client keeps the request on the computer: then no brief, question or part title names it (<see cref="DesktopRequest"/>).</summary>
    [JsonPropertyName("title")] public string Title { get; init; } = string.Empty;
    [JsonPropertyName("summary")] public string Summary { get; init; } = string.Empty;
    [JsonPropertyName("labels")] public List<string> Labels { get; init; } = new();

    [JsonPropertyName("language")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Language { get; init; }

    /// <summary>What Tamma chose where nobody stated a preference (<see cref="DesktopAssumptions"/>). Never the person's answers.</summary>
    [JsonPropertyName("assumptions")]
    [JsonConverter(typeof(AssumptionListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Assumption>? Assumptions { get; init; }

    /// <summary>Set by the cell on a child run whose instructions left no room for the request; one a client sends is dropped.</summary>
    [JsonPropertyName("original_request")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OriginalRequest { get; init; }

    /// <summary>Set by the cell on a child run that follows a person's answer: their words, whole, the newest last. One a client sends is dropped.</summary>
    [JsonPropertyName("person_said")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? PersonSaid { get; init; }

    /// <summary>Set by the cell on a child run: the person sent the commit back and has not approved one since. One a client sends is dropped.</summary>
    [JsonPropertyName("commit_sent_back")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CommitSentBack { get; init; }
}

public sealed class InternalCaller
{
    [JsonPropertyName("tenant_id")] public required string TenantId { get; init; }
    [JsonPropertyName("seat_id")] public required string SeatId { get; init; }
    [JsonPropertyName("seat_tier")] public required SeatTier SeatTier { get; init; }
    [JsonPropertyName("pool")] public required CellPool Pool { get; init; }
}

/// <summary>
/// Where a Desktop run lives on the user's side: the device, the thread and the request that
/// started it. Ownership stays tenant + seat; these ids are for lookup and display only.
/// Validated by <see cref="RunContextRules"/> (fail closed). <c>project_id</c> is opaque and
/// never a local path.
/// </summary>
public sealed class RunContext
{
    /// <summary>The Desktop device's public id (from its device.json; never its key).</summary>
    [JsonPropertyName("device_id")] public required string DeviceId { get; init; }

    /// <summary>The Desktop thread the run belongs to.</summary>
    [JsonPropertyName("thread_id")] public required string ThreadId { get; init; }

    [JsonPropertyName("project_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectId { get; init; }

    /// <summary>The chat message or issue that started the run.</summary>
    [JsonPropertyName("request_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RequestId { get; init; }

    [JsonPropertyName("origin")] public required RunOrigin Origin { get; init; }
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

    /// <summary>A random id under which the client keeps what the child wrote; that text never leaves the computer.</summary>
    [JsonPropertyName("summary_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SummaryId { get; init; }
}

/// <summary>
/// How one target of a <c>for_each</c> step ended. Closed values only (<see cref="CatalogTargets"/>): the
/// target's name stays on the client's computer. Nullable, so a wrong list is answered with its own code.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class StepReceiptItem
{
    /// <summary><c>target-0</c>, <c>target-1</c>, …</summary>
    [JsonPropertyName("id")] public string? Id { get; init; }

    /// <summary><c>succeeded</c> | <c>failed</c> | <c>skipped</c> | <c>unknown</c>.</summary>
    [JsonPropertyName("status")] public string? Status { get; init; }

    /// <summary>Why it did not succeed; left out on <c>succeeded</c>. <c>merge_conflict</c> is only for a child flow that completed.</summary>
    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }

}

public sealed class StepReceipt
{
    [JsonPropertyName("status")] public required ReceiptStatus Status { get; init; }

    /// <summary>
    /// With <c>failed</c>, on a step with a text to fill or a prompt: why the client did not start it
    /// (<see cref="CatalogFillReasons"/>, <see cref="CatalogFlowPolicy.ReasonPromptInvalid"/>), or with
    /// <see cref="BrainCellCapabilities.TemporaryErrorRetry"/> a closed error reason code (<see cref="StepErrorClassifier"/>).
    /// </summary>
    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }


    /// <summary>Optional wait requested by the upstream service (milliseconds) on a temporary failure (<c>temporary_error_retry</c>).</summary>
    [JsonPropertyName("retry_after_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RetryAfterMs { get; init; }
    /// <summary><c>desktop-coding</c>, with refusal disputes: a refusal the client made itself.</summary>
    [JsonPropertyName("refusal")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RefusalReport? Refusal { get; init; }

    /// <summary>The same: the agent disputes the refusal the step answers. The receipt's notes and assumptions are then dropped.</summary>
    [JsonPropertyName("dispute")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RefusalDispute? Dispute { get; init; }

    /// <summary>The same: what the client measured about the disputed refusal.</summary>
    [JsonPropertyName("verification")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RefusalVerification? Verification { get; init; }

    [JsonPropertyName("documents")] public List<DocumentSummary> Documents { get; init; } = new();

    /// <summary>
    /// What Tamma chose in this step where nobody stated a preference. Coded Desktop flows only. In
    /// <c>desktop-requirements</c> it is the full list; in every other flow it is added to the run's list.
    /// </summary>
    [JsonPropertyName("assumptions")]
    [JsonConverter(typeof(AssumptionListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Assumption>? Assumptions { get; init; }

    [JsonPropertyName("tests_passed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TestsPassed { get; init; }

    [JsonPropertyName("lint_passed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? LintPassed { get; init; }

    /// <summary>
    /// Checks among <c>build</c>, <c>lint</c>, <c>typecheck</c>, each a check the project does not define
    /// (duplicates ignored). A check that is defined but whose command is missing or cannot run is failed,
    /// or a missing tool; it is not absent.
    /// </summary>
    [JsonPropertyName("checks_absent")]
    [JsonConverter(typeof(ChecksAbsentListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ChecksAbsent { get; init; }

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

    /// <summary>
    /// Sync stage: true when the branch got new commits from its base (verify runs again). On a step with <c>rework</c>: false
    /// when the work came back as it was, so the person is told and asked again.
    /// </summary>
    [JsonPropertyName("changed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Changed { get; init; }

    /// <summary>Catalog flows: which of the stage's declared results this step reports. A closed id, never text.</summary>
    [JsonPropertyName("result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Result { get; init; }

    /// <summary>Of a <c>for_each</c> stage, and only there: how each target ended. An empty list is sent as <c>[]</c>; left out means not reported.</summary>
    [JsonPropertyName("items")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StepReceiptItem>? Items { get; init; }

    /// <summary>
    /// Of a step or child with <c>count_targets</c>, and only there: how many targets its output lists. The cell
    /// needs the number before it can start a flow for each of them.
    /// </summary>
    [JsonPropertyName("targets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? Targets { get; init; }

    /// <summary>Of a step with <c>after_calls</c>, and only there: how each of those calls ended.</summary>
    [JsonPropertyName("calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StepReceiptCall>? Calls { get; init; }

    /// <summary>Of a step with <c>seats</c>, and only there: how many seats approved, rejected or did not decide.</summary>
    [JsonPropertyName("votes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StepVotes? Votes { get; init; }

    /// <summary>
    /// Of a stage with <c>output</c>, and only there: the values it declares. Each is an id from a declared
    /// list, a count, a bool or a sha256. Never free text.
    /// </summary>
    [JsonPropertyName("report")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Report { get; init; }

    /// <summary>Of a stage with <c>hash</c>, and only there: the name of the hash and its sha256 in lower-case hex.</summary>
    [JsonPropertyName("hashes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Hashes { get; init; }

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

    /// <summary><c>desktop-requirements</c> stages only: the verdict, the questions, or the follow-up flag.</summary>
    [JsonPropertyName("requirements")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RequirementsReceipt? Requirements { get; init; }

    /// <summary><c>desktop-coding</c> stages only: the checklist with evidence, and the red-test facts.</summary>
    [JsonPropertyName("coding")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodingReceipt? Coding { get; init; }

    /// <summary><c>file_issue</c> stage only: the issue the client filed (or reused) for deferred review findings.</summary>
    [JsonPropertyName("filed_issue")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FiledIssueReceipt? FiledIssue { get; init; }

    /// <summary><c>desktop-debug</c> stages only: closed values and ids (never symptom, hypothesis or log text).</summary>
    [JsonPropertyName("debug")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DebugReceipt? Debug { get; init; }

    /// <summary>Review stages: the issues the review left open (ids and closed values, never text). Read when the review hits its cap.</summary>
    [JsonPropertyName("review_issues")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewIssueRef>? ReviewIssues { get; init; }

    /// <summary><c>settle</c> / <c>settle_orchestrator</c> stages: the team's votes or the Orchestrator's decision.</summary>
    [JsonPropertyName("settle")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public SettleReceipt? Settle { get; init; }

    /// <summary>D15-1/D15-2: canonical role admitted on the real AI turn dispatch path; omitted (<c>null</c>) on bookkeeping steps.</summary>
    [JsonPropertyName("executed_role")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public BrainRole? ExecutedRole { get; init; }

    // ─── Protocol v3 fact-reporting extensions (D14-1) ──────────────────

    [JsonPropertyName("project_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectFacts? ProjectFacts { get; init; }

    [JsonPropertyName("check_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectCheckFacts? CheckFacts { get; init; }

    [JsonPropertyName("check_results")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CheckResultFact>? CheckResults { get; init; }

    [JsonPropertyName("done_checks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DoneCheckFact>? DoneChecks { get; init; }

    [JsonPropertyName("premerge_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PreMergeFacts? PreMergeFacts { get; init; }

    /// <summary>Nested hygiene receipt for <c>new-project</c> hygiene stages.</summary>
    [JsonPropertyName("hygiene")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HygieneReceiptDto? Hygiene { get; init; }

    [JsonPropertyName("review_verdict")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ReviewVerdict? ReviewVerdict { get; init; }

    [JsonPropertyName("unsupported_tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? UnsupportedTools { get; init; }

    [JsonPropertyName("interrupted")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Interrupted { get; init; }

    [JsonPropertyName("timed_out")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TimedOut { get; init; }

    [JsonPropertyName("attempts_used")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte? AttemptsUsed { get; init; }

    /// <summary>Current user autonomy dial (<c>0..=100</c>), strictly validated and never clamped.</summary>
    [JsonPropertyName("autonomy_dial")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(AutonomyDialJsonConverter))]
    public byte? AutonomyDial { get; init; }
}

/// <summary>
/// What a <c>desktop-debug</c> step reports back. Each stage reads the fields it needs:
/// <c>intake</c> → <c>verdict</c>, <c>environment</c>, <c>questions</c>; <c>reproduce</c> → <c>reproduced</c>;
/// <c>hypothesize</c> → <c>hypotheses</c>; <c>experiment</c> → <c>results</c>;
/// <c>fix</c> and <c>verify</c> → <c>repro_passed</c> (plus <c>tests_passed</c>);
/// <c>verify</c> → <c>masking</c> and <c>matches_root_cause</c>. The text (the symptom, the
/// hypotheses, the command and its output) stays on the computer in the reported documents.
/// </summary>
public sealed class DebugReceipt
{
    /// <summary><c>ready</c> | <c>clarify</c>.</summary>
    [JsonPropertyName("verdict")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Verdict { get; init; }

    /// <summary>Where the bug shows: <c>local</c> | <c>target_runtime</c> | <c>staging</c> | <c>prod</c>.</summary>
    [JsonPropertyName("environment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Environment { get; init; }

    /// <summary>1 to 5 plain questions when the report is too thin (same shape as <c>desktop-requirements</c>).</summary>
    [JsonPropertyName("questions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WaitQuestion>? Questions { get; init; }

    /// <summary>True only when the reproduction ran in the stated runtime and failed for the reported reason.</summary>
    [JsonPropertyName("reproduced")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Reproduced { get; init; }

    /// <summary>The ranked hypotheses of this round, by id (their text stays on the computer).</summary>
    [JsonPropertyName("hypotheses")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DebugHypothesisRef>? Hypotheses { get; init; }

    /// <summary>One result per hypothesis tested this round.</summary>
    [JsonPropertyName("results")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DebugExperimentResult>? Results { get; init; }

    /// <summary>The reproduction now passes in the target runtime.</summary>
    [JsonPropertyName("repro_passed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReproPassed { get; init; }

    /// <summary>Ways the fix hides the symptom instead of removing the cause (closed codes). Empty when none.</summary>
    [JsonPropertyName("masking")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Masking { get; init; }

    /// <summary>The diff changes what the root-cause document names.</summary>
    [JsonPropertyName("matches_root_cause")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? MatchesRootCause { get; init; }

    /// <summary>The checks this step ran (logs, data, config, …), each with its status and how many commands ran.
    /// The commands and their summarized output are in the step's evidence document on the computer.</summary>
    [JsonPropertyName("checks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DebugCheck>? Checks { get; init; }

    /// <summary><c>gather</c>: <c>enough</c> | <c>thin</c> (thin → add instrumentation first).</summary>
    [JsonPropertyName("evidence")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Evidence { get; init; }

    /// <summary><c>instrument</c> / <c>experiment</c>: temporary traces or log lines were added for the hunt.</summary>
    [JsonPropertyName("instrumentation_added")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? InstrumentationAdded { get; init; }

    /// <summary><c>fix</c>: what happened to the hunt's instrumentation: <c>removed</c> | <c>kept</c> (the why is in the evidence document).</summary>
    [JsonPropertyName("instrumentation")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Instrumentation { get; init; }

    /// <summary><c>root_cause</c>: the sections the document has (closed codes).</summary>
    [JsonPropertyName("sections")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Sections { get; init; }
}

/// <summary>One check a <c>desktop-debug</c> step ran: a closed code, its status and the number of commands run.</summary>
public sealed class DebugCheck
{
    /// <summary>e.g. <c>logs</c>, <c>data</c>, <c>config</c>, <c>changes</c>, <c>traces</c>, <c>repro</c>, <c>error_handling</c>.</summary>
    [JsonPropertyName("check")] public required string Check { get; init; }

    /// <summary><c>done</c> (ran, fine) | <c>failed</c> (ran, found a problem) | <c>unavailable</c> | <c>not_applicable</c>.</summary>
    [JsonPropertyName("status")] public required string Status { get; init; }

    /// <summary>Commands run for this check (at least 1 when it ran).</summary>
    [JsonPropertyName("commands")] public int Commands { get; init; }
}

/// <summary>One hypothesis of a <c>desktop-debug</c> round: an id and its rank (1 = most likely).</summary>
public sealed class DebugHypothesisRef
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("rank")] public required int Rank { get; init; }
}

/// <summary>An experiment's result for one hypothesis: <c>confirmed</c> | <c>ruled_out</c> | <c>inconclusive</c>.</summary>
public sealed class DebugExperimentResult
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("result")] public required string Result { get; init; }

    /// <summary>The prediction was written down before the experiment ran.</summary>
    [JsonPropertyName("predicted")] public bool Predicted { get; init; }

    /// <summary>How many variables the experiment changed (must be 1).</summary>
    [JsonPropertyName("variables")] public int Variables { get; init; }
}

/// <summary>
/// What a <c>desktop-coding</c> step reports back. Every stage reports <c>checks</c>: one entry
/// per checklist item of the stage, each with its evidence (the commands run and a summary of
/// their output). <c>red</c> also reports the counts from the real test run and the hash of the
/// red tests; <c>green</c> and <c>refactor</c> report that hash again, so the cell can tell
/// whether the red tests were edited.
/// </summary>
public sealed class CodingReceipt
{
    [JsonPropertyName("checks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CodingCheck>? Checks { get; init; }

    /// <summary><c>red</c>: the new or changed test cases written for the task.</summary>
    [JsonPropertyName("tests_written")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TestsWritten { get; init; }

    /// <summary><c>red</c>: how many of those tests failed, read from the test run's output (never the count written).</summary>
    [JsonPropertyName("tests_failed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TestsFailed { get; init; }

    /// <summary><c>red</c>: why the tests fail: <c>assertion</c> | <c>missing_code</c> (right) or <c>test_error</c> | <c>environment</c> (wrong).</summary>
    [JsonPropertyName("fail_reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FailReason { get; init; }

    /// <summary>sha256 over the red test files as they are now (sorted by path, path + content).</summary>
    [JsonPropertyName("red_tests_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RedTestsSha256 { get; init; }

    /// <summary><c>green</c>: why the red tests had to change. Without it a changed hash is rejected.</summary>
    [JsonPropertyName("red_change_reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RedChangeReason { get; init; }

    /// <summary><c>red_review</c> only: the refused change is one the client had already refused and put back,
    /// offered again with a reason that names an acceptance criterion. The one value is <c>criterion_backed</c>.</summary>
    [JsonPropertyName("red_change_repeat")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RedChangeRepeat { get; init; }

    /// <summary>Optional: how many tests passed in the full run this step made. Lets a review→fix
    /// round see whether the tests shrank. Not checked when it is missing.</summary>
    [JsonPropertyName("tests_total")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TestsTotal { get; init; }

    /// <summary>Optional: sha256 over the whole change (<c>git diff base...HEAD</c>) after this step.
    /// Lets a review→fix round see whether the fix changed anything. Not checked when it is missing.</summary>
    [JsonPropertyName("change_sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ChangeSha256 { get; init; }

    /// <summary>Optional: the number of the client's own measurement behind <c>tests_passed</c>. A later one is higher.</summary>
    [JsonPropertyName("measured_seq")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? MeasuredSeq { get; init; }
}

/// <summary>One checklist item of a <c>desktop-coding</c> stage, with its evidence.</summary>
public sealed class CodingCheck
{
    [JsonPropertyName("id")] public required string Id { get; init; }

    /// <summary><c>done</c> | <c>n/a</c> | <c>failed</c>. <c>n/a</c> still needs evidence: the reason.</summary>
    [JsonPropertyName("status")] public required string Status { get; init; }

    /// <summary>The commands run and a short summary of their output.</summary>
    [JsonPropertyName("evidence")] public string Evidence { get; init; } = string.Empty;
}

/// <summary>The result a finished <c>desktop-coding</c> run carries on its <c>complete</c> directive.</summary>
public sealed class CodingResult
{
    [JsonPropertyName("tests_written")] public int TestsWritten { get; init; }
    [JsonPropertyName("red_tests_failed")] public int RedTestsFailed { get; init; }

    /// <summary>Times red was sent back because some new tests already passed or failed for the wrong reason.</summary>
    [JsonPropertyName("red_rewrites")] public int RedRewrites { get; init; }

    /// <summary>True when a reviewer accepted a stated change to the red tests.</summary>
    [JsonPropertyName("red_tests_changed")] public bool RedTestsChanged { get; init; }

    [JsonPropertyName("debug_rounds")] public int DebugRounds { get; init; }

    /// <summary>Every checklist item of every stage, with its final status (the evidence stays in the run folder).</summary>
    [JsonPropertyName("checks")] public List<CodingCheckResult> Checks { get; init; } = new();

    /// <summary>The test report, the diff summary and the other documents the stages reported (hashes only).</summary>
    [JsonPropertyName("documents")] public List<DocumentSummary> Documents { get; init; } = new();

    /// <summary>Self-review findings that did not block (ids and closed values, never text): notes for the parent and the PR.</summary>
    [JsonPropertyName("review_notes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ReviewIssueRef>? ReviewNotes { get; init; }

    /// <summary>True when the last self-review attempt settled on findings that repeated with the tests green.</summary>
    [JsonPropertyName("review_settled")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReviewSettled { get; init; }

    /// <summary>A stuck self-review loop was accepted as done: <c>known_issue</c> or <c>tech_debt</c>.</summary>
    [JsonPropertyName("deferred_as")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeferredAs { get; init; }

    /// <summary>With <see cref="DeferredAs"/>: <c>backlog</c> or <c>fix_next</c>.</summary>
    [JsonPropertyName("fix_when")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FixWhen { get; init; }

    /// <summary>With <see cref="DeferredAs"/>: <c>orchestrator</c>, <c>person</c>, or <c>unknown</c> when the client did not say who answered.</summary>
    [JsonPropertyName("deferred_by")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeferredBy { get; init; }

    /// <summary>With <see cref="DeferredAs"/>: the priority hint from the risk assessment (<c>p0</c> … <c>p3</c>), when rated.</summary>
    [JsonPropertyName("priority")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Priority { get; init; }
}

public sealed class CodingCheckResult
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("status")] public required string Status { get; init; }
}

/// <summary>
/// What a <c>desktop-requirements</c> step reports back. Each stage reads the field it needs:
/// <c>assess</c> → <c>verdict</c>; <c>ask</c> → <c>questions</c>; <c>incorporate</c> → <c>new_questions</c>.
/// </summary>
public sealed class RequirementsReceipt
{
    /// <summary><c>proceed</c> | <c>clarify</c> | <c>escalate</c>.</summary>
    [JsonPropertyName("verdict")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Verdict { get; init; }

    /// <summary>1 to 5 plain questions, each with suggested answers.</summary>
    [JsonPropertyName("questions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WaitQuestion>? Questions { get; init; }

    /// <summary>True only when the answers opened a real question that was not asked before.</summary>
    [JsonPropertyName("new_questions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? NewQuestions { get; init; }

    /// <summary><c>assess</c>: the request is a bug report whose cause is not known (routes to <c>desktop-debug</c>).</summary>
    [JsonPropertyName("cause_unknown")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CauseUnknown { get; init; }

    /// <summary>
    /// <c>ask</c> without a question that is new or still open: what settled the open points (engine 25).
    /// <c>answers</c>: each links to a recorded answer of the person that covers it; a client that doubts a link leaves this
    /// out, since the cell cannot check it. <c>left_to_tamma</c>: the person left at least one to Tamma. Any other value counts as missing.
    /// </summary>
    [JsonPropertyName("settled_by")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SettledBy { get; init; }
}

/// <summary>One question shown to the user, with suggested answers they can pick or ignore.</summary>
public sealed class WaitQuestion
{
    /// <summary>Set by the cell on <c>await_human</c>; optional on a receipt.</summary>
    [JsonPropertyName("id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Id { get; init; }

    [JsonPropertyName("text")] public required string Text { get; init; }
    [JsonPropertyName("options")] public List<string> Options { get; init; } = new();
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

    /// <summary><c>decision.draft</c>: the issue is a bug whose cause is not known (work on it uses <c>desktop-debug</c>).</summary>
    [JsonPropertyName("cause_unknown")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CauseUnknown { get; init; }
}

public sealed record InternalCellStartRequest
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

    /// <summary>
    /// What the client can do beyond its protocol version (see <see cref="BrainCellCapabilities"/>).
    /// Absent or empty: none. Unknown values are ignored.
    /// </summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    /// <summary>
    /// This run fixes a deferred issue another run filed with <c>when: fix_next</c>: its run id and the
    /// issue number. The run id must be that run's <c>follow_up.run_id</c>, so the same follow-up
    /// started twice replays the first one instead of starting another.
    /// </summary>
    [JsonPropertyName("follow_up_of")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FollowUpOf? FollowUpOf { get; init; }

    /// <summary>Required for <c>desktop-requirements</c>; optional for the other Desktop roots.</summary>
    [JsonPropertyName("run_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunContext? RunContext { get; init; }

    /// <summary>Protocol v3 closed client start facts (zero source code or paths).</summary>
    [JsonPropertyName("client_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClientStartFacts? ClientFacts { get; init; }

    /// <summary>A value for every input the flow declares. The client works them out; label text never comes here.</summary>
    [JsonPropertyName("inputs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Inputs { get; init; }

    /// <summary><c>desktop-debug</c> only: the measured failure of the coding run that handed over. A start without it is fine.</summary>
    [JsonPropertyName("measured_failure")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MeasuredFailure? MeasuredFailure { get; init; }
}

public sealed class InternalChildResult
{
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("outcome")] public required ChildOutcome Outcome { get; init; }
}

public sealed record InternalCellNextStepRequest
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

    /// <summary>What the client can do now, when it says. Without <c>refusal_dispute</c> the run goes on without disputes. Null: as at its start.</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    /// <summary>Whether the client declared <c>approval_changes</c> on this request. A run that has it answers <c>false</c> with 422 <c>client_update_required</c>
    /// and takes nothing. Null: nobody asked, and it goes on.</summary>
    [JsonPropertyName("approval_changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ApprovalChanges { get; init; }
}

public sealed record InternalCellRespondRequest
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

    /// <summary>Instead of a choice, on a wait with <c>question_fill</c> or <c>questions_from</c>: why the client could not show it.</summary>
    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }


    [JsonPropertyName("answer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Answer { get; init; }

    [JsonPropertyName("answered_by")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AnsweredBy? AnsweredBy { get; init; }

    [JsonPropertyName("resume_state")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ResumeState? ResumeState { get; init; }

    /// <summary>
    /// Only with <see cref="ResumeState"/>, at a step: <c>true</c> when the step waits for a person, in a card on the
    /// computer; <c>false</c> when it no longer does. Null says nothing about it. No text comes with it.
    /// </summary>
    [JsonPropertyName("step_waits_for_person")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? StepWaitsForPerson { get; init; }

    [JsonPropertyName("expired")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Expired { get; init; }

    /// <summary>What the client can do now, when it says. Without <c>refusal_dispute</c> the run goes on without disputes. Null: as at its start.</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    /// <summary>Whether the client declared <c>approval_changes</c> on this request. A run that has it answers <c>false</c> with 422 <c>client_update_required</c>
    /// and takes nothing. Null: nobody asked, and it goes on.</summary>
    [JsonPropertyName("approval_changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ApprovalChanges { get; init; }
}

public sealed record InternalCellEventsRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("after_seq")] public uint AfterSeq { get; init; }

    /// <summary>Per-call client capabilities (also populated from <c>x-tamma-client-capabilities</c>).</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }
}

/// <summary><c>POST /workflows/catalog</c>: what this client may start, given what it would send with a start.</summary>
public sealed record InternalCellCatalogRequest
{
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }

    [JsonPropertyName("protocol_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProtocolVersion { get; init; }

    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    /// <summary>The app knows the form <c>blocks.v1</c>.</summary>
    [JsonPropertyName("blocks_v1")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool BlocksV1 { get; init; }
}

public sealed class WorkflowCatalogResponse
{
    [JsonPropertyName("pack_version")] public required string PackVersion { get; init; }

    /// <summary>Sorted by id.</summary>
    [JsonPropertyName("workflows")] public required List<WorkflowCatalogEntry> Workflows { get; init; }

    /// <summary>A start here needs no title, summary or original request: the client keeps them and adds them to the steps itself.</summary>
    [JsonPropertyName("start_without_text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool StartWithoutText { get; init; }

    /// <summary>The flows in the form <c>blocks.v1</c>; only for an app that asked for them. They are never among <see cref="Workflows"/>.</summary>
    [JsonPropertyName("blocks_v1_workflows")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Blocks.BlockFlowEntry>? BlockWorkflows { get; init; }

    /// <summary>Every stored version in this form that is withdrawn. For an app that asked it is there whenever <see cref="BlockWorkflows"/> is, also if it is empty; both are missing while nobody can tell.</summary>
    [JsonPropertyName("withdrawn_versions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Blocks.WithdrawnFlowVersion>? WithdrawnVersions { get; init; }
}

/// <summary>One flow a client may start. Nothing about its stages, briefs, limits or routes, nor why it is off.</summary>
public sealed class WorkflowCatalogEntry
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }

    /// <summary>The version a start pins, as the start's own <c>workflow_version</c>.</summary>
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }
    [JsonPropertyName("delivers_changes")] public required bool DeliversChanges { get; init; }

    /// <summary>Each once, in stage order.</summary>
    [JsonPropertyName("roles")] public required IReadOnlyList<BrainRole> Roles { get; init; }

    /// <summary>False when the flow is switched off: its start answers 409 <c>WORKFLOW.NOT_AVAILABLE</c>.</summary>
    [JsonPropertyName("available")] public required bool Available { get; init; }
}

/// <summary><c>POST /workflows/active</c>: the caller's unfinished root runs, optionally narrowed.</summary>
public sealed record InternalCellActiveRequest
{
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }

    [JsonPropertyName("device_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DeviceId { get; init; }

    [JsonPropertyName("thread_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ThreadId { get; init; }

    [JsonPropertyName("project_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProjectId { get; init; }

    /// <summary>Per-call client capabilities (also populated from <c>x-tamma-client-capabilities</c>).</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    /// <summary>Whether the client declared <c>approval_changes</c> on this request; absent from a rolled-back gateway.</summary>
    [JsonPropertyName("approval_changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ApprovalChanges { get; init; }

    /// <summary>With <see cref="Computer"/>: the app knows the form <c>blocks.v1</c>. Undefined is a field that isn't there, which null is not.</summary>
    [JsonPropertyName("blocks_v1")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement BlocksV1 { get; init; }

    /// <summary>The id of the app's installation. It only says which of the runs are on this computer.</summary>
    [JsonPropertyName("computer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement Computer { get; init; }
}

/// <summary>One unfinished run, with what it is waiting for, so a restarted client can pick it up.</summary>
public sealed class ActiveRunDto
{
    /// <summary>The Brain flow the run executes; absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowId { get; init; }

    /// <summary>The flow version the run is pinned to (<c>major.minor.patch</c>, <c>+studio.N</c> after a Studio edit); absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowVersion { get; init; }

    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("stage_label")] public required string StageLabel { get; init; }

    /// <summary><c>human</c> (decision is <c>await_human</c>), <c>step</c> (decision is <c>execute</c>) or <c>children</c>.</summary>
    [JsonPropertyName("waiting_for")] public required string WaitingFor { get; init; }

    /// <summary>Since when the step waits for a person on the computer (Unix milliseconds), while the client says so.</summary>
    [JsonPropertyName("step_waits_since_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? StepWaitsSinceMs { get; init; }

    /// <summary>The pending <c>await_human</c> or <c>execute</c> decision; absent while waiting for children.</summary>
    [JsonPropertyName("decision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InternalCellDecision? Decision { get; init; }

    /// <summary>
    /// <c>true</c> when the run waits for a step or a person but what it stored for that cannot be read
    /// (written by a newer engine before a rollback, or a corrupt row). <c>decision</c> is then left out;
    /// every other field is as usual. Absent on a run that reads.
    /// </summary>
    [JsonPropertyName("decision_unreadable")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DecisionUnreadable { get; init; }

    /// <summary>Why <c>decision</c> is left out; set only with <c>decision_unreadable</c>.</summary>
    [JsonPropertyName("decision_unreadable_reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public UnreadableReason? DecisionUnreadableReason { get; init; }

    [JsonPropertyName("child_instance_ids")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ChildInstanceIds { get; init; }

    /// <summary>While waiting for children: each unfinished child with its own pending step and token.</summary>
    [JsonPropertyName("children")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ActiveRunDto>? Children { get; init; }

    /// <summary>While waiting for children, whatever kind of stage started them: what each unfinished one is doing. With <c>for_each</c>: every child of the round, ended ones too.</summary>
    [JsonPropertyName("child_states")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChildStateDto>? ChildStates { get; init; }

    /// <summary>Clarifying rounds so far (<c>desktop-requirements</c>); 0 elsewhere.</summary>
    [JsonPropertyName("round")] public uint Round { get; init; }

    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }

    [JsonPropertyName("run_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunContext? RunContext { get; init; }

    [JsonPropertyName("started_at_ms")] public long StartedAtMs { get; init; }
    [JsonPropertyName("updated_at_ms")] public long UpdatedAtMs { get; init; }
}

/// <summary>
/// Why a listed run's <c>decision</c> could not be read. <c>not_decodable</c>: the stored JSON does not
/// match this engine's types (an unknown call type or field, or a broken row). <c>not_readable</c>: reading it failed another way.
/// </summary>
[JsonConverter(typeof(SnakeCaseEnumConverter<UnreadableReason>))]
public enum UnreadableReason { NotDecodable, NotReadable }

public sealed class ActiveRunsResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;
    [JsonPropertyName("runs")] public List<ActiveRunDto> Runs { get; init; } = new();

    /// <summary>A run that fits the request is not in the list: over the bound, or it is just moving. So one that is missing may still be open.</summary>
    [JsonPropertyName("more")] public bool More { get; init; }

    /// <summary>The open runs in the form <c>blocks.v1</c>; only for an app that asked for them.</summary>
    [JsonPropertyName("blocks_v1_runs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Blocks.OpenBlockRun>? BlockRuns { get; init; }

    [JsonPropertyName("blocks_v1_more")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? MoreBlockRuns { get; init; }
}

/// <summary><c>POST /workflows/open</c>: everything the seat still has open, on whatever computer it was started.</summary>
public sealed record InternalCellOpenRunsRequest
{
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }

    /// <summary>The last run of the page before; absent for the first page.</summary>
    [JsonPropertyName("after")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public OpenRunsAfter? After { get; init; }

    /// <summary>Per-call client capabilities (also populated from <c>x-tamma-client-capabilities</c>).</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    /// <summary>Whether the client declared <c>approval_changes</c> on this request; absent from a rolled-back gateway.</summary>
    [JsonPropertyName("approval_changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ApprovalChanges { get; init; }
}

/// <summary>Where a page of open runs starts: behind the run with these two values.</summary>
public sealed class OpenRunsAfter
{
    [JsonPropertyName("waiting_since_ms")] public required long WaitingSinceMs { get; init; }
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
}

/// <summary>An unfinished root run, for a person who looks for what still waits. No question, step or token.</summary>
public sealed class OpenRunDto
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }

    /// <summary>The Brain flow the run executes; absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowId { get; init; }

    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("stage_label")] public required string StageLabel { get; init; }

    /// <summary>What the root is at: <c>human</c>, <c>step</c> or <c>children</c>.</summary>
    [JsonPropertyName("waiting_for")] public required string WaitingFor { get; init; }

    /// <summary>A person is asked, by the run or by a run below it, or a step waits for one on the computer.</summary>
    [JsonPropertyName("waits_for_person")] public bool WaitsForPerson { get; init; }

    /// <summary>Of its oldest open question, and absent when that is a card on the computer: <c>question</c>, <c>plan_decision</c>, <c>action_approval</c> or <c>escalation</c>.</summary>
    [JsonPropertyName("wait_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WaitKind { get; init; }

    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }


    [JsonPropertyName("action_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKey { get; init; }

    [JsonPropertyName("wait_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WaitId { get; init; }

    /// <summary>When its oldest open question was asked; without one, when the run last moved.</summary>
    [JsonPropertyName("waiting_since_ms")] public long WaitingSinceMs { get; init; }
    [JsonPropertyName("started_at_ms")] public long StartedAtMs { get; init; }

    [JsonPropertyName("run_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunContext? RunContext { get; init; }
}

public sealed class OpenRunsResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;

    /// <summary>The longest waiting first.</summary>
    [JsonPropertyName("runs")] public List<OpenRunDto> Runs { get; init; } = new();

    /// <summary>The seat has more open runs than are listed.</summary>
    [JsonPropertyName("more")] public bool More { get; init; }
}

/// <summary>
/// <c>POST /seats/erase</c>: the gateway erases a seat (account deletion). Deletes every run the
/// caller's tenant + seat owns in this cell's pool, any status, roots and children.
/// </summary>
public sealed class InternalCellEraseSeatRequest
{
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
}

/// <summary>Reply to <c>POST /seats/erase</c>: how many workflow instances were deleted.</summary>
public sealed class EraseSeatResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;
    [JsonPropertyName("erased")] public bool Erased { get; init; } = true;
    [JsonPropertyName("deleted")] public long Deleted { get; init; }
}

/// <summary><c>POST /workflows/cancel</c>: the owning seat ends a run, root or fan-out child.</summary>
public sealed class InternalCellCancelRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }

    /// <summary>The run's instance, from its token. Left out when the seat cancels by run id: then <see cref="RunId"/> names one of its root runs.</summary>
    [JsonPropertyName("elsa_instance_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ElsaInstanceId { get; init; }

    /// <summary>Protocol v3: checkout-local monotonic hygiene counter captured when stopping hygiene/onboarding.</summary>
    [JsonPropertyName("stopped_hygiene_seq")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? StoppedHygieneSeq { get; init; }
}

/// <summary><c>POST /workflows/continue</c>: the owning seat asks where a run stands, to go on with a new token.</summary>
public sealed record InternalCellContinueRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }

    /// <summary>The run's instance, as the gateway keeps it: a root or one of its parts.</summary>
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }

    /// <summary>Per-call client capabilities (also populated from <c>x-tamma-client-capabilities</c>).</summary>
    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    /// <summary>Whether the client declared <c>approval_changes</c> on this request. A run that has it answers <c>false</c> with 422 <c>client_update_required</c>
    /// and takes nothing. Null: nobody asked, and it goes on.</summary>
    [JsonPropertyName("approval_changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ApprovalChanges { get; init; }
}

public sealed class RunEventDto
{
    /// <summary>The Brain flow the run executes; absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowId { get; init; }

    /// <summary>The flow version the run is pinned to (<c>major.minor.patch</c>, <c>+studio.N</c> after a Studio edit); absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowVersion { get; init; }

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

    /// <summary><c>run.context_bound</c> only: <c>chat</c> | <c>issue</c> | <c>connector</c>.</summary>
    [JsonPropertyName("origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; init; }

    /// <summary>
    /// <c>run.finished</c> of a Desktop issue cycle only: <c>judged</c> | <c>accepted_by_person</c> |
    /// <c>not_judged</c>; absent when the change was never accepted. Optional, so a reader that does
    /// not know it ignores it.
    /// </summary>
    [JsonPropertyName("acceptance")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Acceptance { get; init; }
}

public sealed class RunEventsResponse
{
    /// <summary>The Brain flow the run executes; absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowId { get; init; }

    /// <summary>The flow version the run is pinned to (<c>major.minor.patch</c>, <c>+studio.N</c> after a Studio edit); absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowVersion { get; init; }

    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }
    [JsonPropertyName("events")] public List<RunEventDto> Events { get; init; } = new();

    /// <summary>True when earlier events of the run could not be read, so <see cref="Events"/> is not its whole history; absent otherwise.</summary>
    [JsonPropertyName("history_incomplete")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HistoryIncomplete { get; init; }

    [JsonPropertyName("run_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunContext? RunContext { get; init; }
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
    public sealed record ProviderTurn(
        BrainRole Role, ModelTier Tier, IReadOnlyList<string> AllowedTools, ushort? MaxTurns = null,
        ulong? TimeoutMs = null, string? Skill = null) : ExactCall;
    public sealed record VerifyGate(
        string GateId, IReadOnlyList<string> RequiredChecks, IReadOnlyList<CheckSpec>? Checks = null) : ExactCall;
    /// <param name="Params">As those of <see cref="TrackerAction"/>, for a key that has some without a field of their own (engine 21).</param>
    public sealed record GitAction(
        string ActionKey, string? BaseRef = null, bool? AllowDetached = null, IReadOnlyDictionary<string, JsonElement>? Params = null) : ExactCall;
    public sealed record McpTool(string Server, string Tool, string ArgsSchemaRef) : ExactCall;

    /// <summary>
    /// File (or reuse, by exact title) a tracker issue for review findings deferred as a known issue
    /// or tech debt, and document it where the project keeps such notes. <c>kind</c>:
    /// <c>known-issue</c> | <c>tech-debt</c>; <c>when</c>: <c>backlog</c> | <c>fix_next</c>.
    /// </summary>
    public sealed record FileIssue(
        string Kind, string Title, string Body, IReadOnlyList<string> Labels, string DocLocationHint,
        FileIssueCodeComment CodeComment, string When, IReadOnlyList<string> FindingIds) : ExactCall;

    /// <summary>The client checks the evidence of a disputed refusal again, with no model turn, and reports <c>verification</c>.</summary>
    public sealed record VerifyRefusal(string RefusalId, string DisputeId, string EvidenceSha256) : ExactCall;

    // Protocol v3 ExactCall variants (D14-1)
    public sealed record ProjectProbe(IReadOnlyList<ProjectProbeKind> Probes) : ExactCall;
    public sealed record HygieneAction(HygieneOp Action) : ExactCall;
    public sealed record DoneFacts(IReadOnlyList<string> Checks) : ExactCall;

    /// <param name="Params">Each value is a literal, <c>{"fill": "…"}</c>, which only the client fills, or <c>{"from": "stage.field"}</c>, a list only the client has.</param>
    public sealed record TrackerAction(string Action, IReadOnlyDictionary<string, JsonElement>? Params = null) : ExactCall;

    /// <summary>An action on the code host (engine 21).</summary>
    /// <param name="Params">As those of <see cref="TrackerAction"/>.</param>
    public sealed record ForgeAction(string Action, IReadOnlyDictionary<string, JsonElement>? Params = null) : ExactCall;

    /// <summary>Structural equality over the list fields (records compare lists by reference).</summary>
    public static bool SameAs(ExactCall a, ExactCall b) => (a, b) switch
    {
        (ProviderTurn x, ProviderTurn y) => x.Role == y.Role && x.Tier == y.Tier && x.MaxTurns == y.MaxTurns
                                            && x.TimeoutMs == y.TimeoutMs && x.Skill == y.Skill
                                            && x.AllowedTools.SequenceEqual(y.AllowedTools),
        (VerifyGate x, VerifyGate y) => x.GateId == y.GateId && x.RequiredChecks.SequenceEqual(y.RequiredChecks)
                                        && (x.Checks ?? Array.Empty<CheckSpec>()).SequenceEqual(y.Checks ?? Array.Empty<CheckSpec>()),
        (GitAction x, GitAction y) => x.ActionKey == y.ActionKey && x.BaseRef == y.BaseRef && x.AllowDetached == y.AllowDetached
                                      && SameParams(x.Params, y.Params),
        (FileIssue x, FileIssue y) => x.Kind == y.Kind && x.Title == y.Title && x.Body == y.Body && x.When == y.When
                                      && x.DocLocationHint == y.DocLocationHint && x.Labels.SequenceEqual(y.Labels)
                                      && x.FindingIds.SequenceEqual(y.FindingIds)
                                      && x.CodeComment.Prefix == y.CodeComment.Prefix && x.CodeComment.Sites.SequenceEqual(y.CodeComment.Sites),
        (ProjectProbe x, ProjectProbe y) => x.Probes.SequenceEqual(y.Probes),
        (DoneFacts x, DoneFacts y) => x.Checks.SequenceEqual(y.Checks),
        (TrackerAction x, TrackerAction y) => x.Action == y.Action && SameParams(x.Params, y.Params),
        (ForgeAction x, ForgeAction y) => x.Action == y.Action && SameParams(x.Params, y.Params),
        _ => a.Equals(b),
    };

    private static bool SameParams(IReadOnlyDictionary<string, JsonElement>? x, IReadOnlyDictionary<string, JsonElement>? y)
        => (x?.Count ?? 0) == (y?.Count ?? 0)
           && (x is null || x.All(p => y!.TryGetValue(p.Key, out var other)
               && JsonNode.DeepEquals(JsonNode.Parse(p.Value.GetRawText()), JsonNode.Parse(other.GetRawText()))));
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
                allowed = new[] { "type", "role", "tier", "allowed_tools", "max_turns", "timeout_ms", "skill" };
                ushort? maxTurns = o.TryGetProperty("max_turns", out var mt) && mt.ValueKind != JsonValueKind.Null
                    ? mt.GetUInt16()
                    : null;
                ulong? timeoutMs = o.TryGetProperty("timeout_ms", out var tm) && tm.ValueKind != JsonValueKind.Null
                    ? tm.GetUInt64()
                    : null;
                string? skill = OptStr(o, "skill");
                call = new ExactCall.ProviderTurn(
                    Enum<BrainRole>(o, "role", options),
                    Enum<ModelTier>(o, "tier", options),
                    StrList(o, "allowed_tools"),
                    maxTurns,
                    timeoutMs,
                    skill);
                break;
            case "verify_gate":
                allowed = new[] { "type", "gate_id", "required_checks", "checks" };
                IReadOnlyList<CheckSpec>? checks = null;
                if (o.TryGetProperty("checks", out var ch) && ch.ValueKind != JsonValueKind.Null)
                {
                    if (ch.ValueKind != JsonValueKind.Array) throw new JsonException("'checks' must be an array");
                    var parsed = ch.Deserialize<List<CheckSpec>>(options) ?? new List<CheckSpec>();
                    if (parsed.Count > 0) checks = parsed;
                }
                call = new ExactCall.VerifyGate(Str(o, "gate_id"), StrList(o, "required_checks"), checks);
                break;
            case "git_action":
                allowed = new[] { "type", "action_key", "base_ref", "allow_detached", "params" };
                call = new ExactCall.GitAction(Str(o, "action_key"), OptStr(o, "base_ref"), OptBool(o, "allow_detached"), Params(o));
                break;
            case "mcp_tool":
                allowed = new[] { "type", "server", "tool", "args_schema_ref" };
                call = new ExactCall.McpTool(Str(o, "server"), Str(o, "tool"), Str(o, "args_schema_ref"));
                break;
            case "file_issue":
            {
                allowed = new[] { "type", "kind", "title", "body", "labels", "doc_location_hint", "code_comment", "when", "finding_ids" };
                var comment = Req(o, "code_comment");
                if (comment.ValueKind != JsonValueKind.Object) throw new JsonException("'code_comment' must be an object");
                foreach (var p in comment.EnumerateObject())
                    if (p.Name is not ("prefix" or "sites")) throw new JsonException($"unknown field '{p.Name}' in code_comment");
                call = new ExactCall.FileIssue(
                    Str(o, "kind"), Str(o, "title"), Str(o, "body"), StrList(o, "labels"), Str(o, "doc_location_hint"),
                    new FileIssueCodeComment(Str(comment, "prefix"), StrList(comment, "sites")),
                    Str(o, "when"), StrList(o, "finding_ids"));
                break;
            }
            case "project_probe":
                allowed = new[] { "type", "probes" };
                var probesEl = Req(o, "probes");
                if (probesEl.ValueKind != JsonValueKind.Array) throw new JsonException("'probes' must be an array");
                call = new ExactCall.ProjectProbe(
                    probesEl.Deserialize<List<ProjectProbeKind>>(options) ?? throw new JsonException("'probes' is null"));
                break;
            case "hygiene_action":
                allowed = new[] { "type", "action" };
                call = new ExactCall.HygieneAction(Enum<HygieneOp>(o, "action", options));
                break;
            case "done_facts":
                allowed = new[] { "type", "checks" };
                call = new ExactCall.DoneFacts(StrList(o, "checks"));
                break;
            case "tracker_action":
                allowed = new[] { "type", "action", "params" };
                call = new ExactCall.TrackerAction(Str(o, "action"), Params(o));
                break;
            case "forge_action":
                allowed = new[] { "type", "action", "params" };
                call = new ExactCall.ForgeAction(Str(o, "action"), Params(o));
                break;
            case "verify_refusal":
                allowed = new[] { "type", "refusal_id", "dispute_id", "evidence_sha256" };
                call = new ExactCall.VerifyRefusal(Str(o, "refusal_id"), Str(o, "dispute_id"), Str(o, "evidence_sha256"));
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
                if (p.MaxTurns is ushort turns)
                    writer.WriteNumber("max_turns", turns);
                if (p.TimeoutMs is ulong timeoutMs)
                    writer.WriteNumber("timeout_ms", timeoutMs);
                if (p.Skill is not null)
                    writer.WriteString("skill", p.Skill);
                break;
            case ExactCall.VerifyGate g:
                writer.WriteString("type", "verify_gate");
                writer.WriteString("gate_id", g.GateId);
                WriteList(writer, "required_checks", g.RequiredChecks);
                if (g.Checks is { Count: > 0 })
                {
                    writer.WritePropertyName("checks");
                    JsonSerializer.Serialize(writer, g.Checks, options);
                }
                break;
            case ExactCall.GitAction a:
                writer.WriteString("type", "git_action");
                writer.WriteString("action_key", a.ActionKey);
                if (a.BaseRef is not null)
                    writer.WriteString("base_ref", a.BaseRef);
                if (a.AllowDetached is bool allowDetached)
                    writer.WriteBoolean("allow_detached", allowDetached);
                WriteParams(writer, a.Params);
                break;
            case ExactCall.McpTool m:
                writer.WriteString("type", "mcp_tool");
                writer.WriteString("server", m.Server);
                writer.WriteString("tool", m.Tool);
                writer.WriteString("args_schema_ref", m.ArgsSchemaRef);
                break;
            case ExactCall.FileIssue f:
                writer.WriteString("type", "file_issue");
                writer.WriteString("kind", f.Kind);
                writer.WriteString("title", f.Title);
                writer.WriteString("body", f.Body);
                WriteList(writer, "labels", f.Labels);
                writer.WriteString("doc_location_hint", f.DocLocationHint);
                writer.WriteStartObject("code_comment");
                writer.WriteString("prefix", f.CodeComment.Prefix);
                WriteList(writer, "sites", f.CodeComment.Sites);
                writer.WriteEndObject();
                writer.WriteString("when", f.When);
                WriteList(writer, "finding_ids", f.FindingIds);
                break;
            case ExactCall.ProjectProbe pp:
                writer.WriteString("type", "project_probe");
                writer.WritePropertyName("probes");
                JsonSerializer.Serialize(writer, pp.Probes, options);
                break;
            case ExactCall.HygieneAction h:
                writer.WriteString("type", "hygiene_action");
                writer.WritePropertyName("action");
                JsonSerializer.Serialize(writer, h.Action, options);
                break;
            case ExactCall.DoneFacts df:
                writer.WriteString("type", "done_facts");
                WriteList(writer, "checks", df.Checks);
                break;
            case ExactCall.TrackerAction ta:
                writer.WriteString("type", "tracker_action");
                writer.WriteString("action", ta.Action);
                WriteParams(writer, ta.Params);
                break;
            case ExactCall.ForgeAction fa:
                writer.WriteString("type", "forge_action");
                writer.WriteString("action", fa.Action);
                WriteParams(writer, fa.Params);
                break;
            case ExactCall.VerifyRefusal vr:
                writer.WriteString("type", "verify_refusal");
                writer.WriteString("refusal_id", vr.RefusalId);
                writer.WriteString("dispute_id", vr.DisputeId);
                writer.WriteString("evidence_sha256", vr.EvidenceSha256);
                break;
            default:
                throw new JsonException("unknown exact_call variant");
        }
        writer.WriteEndObject();
    }

    private static IReadOnlyDictionary<string, JsonElement>? Params(JsonElement o)
    {
        if (!o.TryGetProperty("params", out var given) || given.ValueKind == JsonValueKind.Null) return null;
        if (given.ValueKind != JsonValueKind.Object) throw new JsonException("'params' must be an object");
        return given.Clone().EnumerateObject().ToDictionary(p => p.Name, p => p.Value, StringComparer.Ordinal);
    }

    private static void WriteParams(Utf8JsonWriter writer, IReadOnlyDictionary<string, JsonElement>? args)
    {
        if (args is not { Count: > 0 }) return;
        writer.WriteStartObject("params");
        foreach (var (name, value) in args)
        {
            writer.WritePropertyName(name);
            value.WriteTo(writer);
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

    private static string? OptStr(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind == JsonValueKind.String ? v.GetString() : throw new JsonException($"'{name}' must be a string");
    }

    private static bool? OptBool(JsonElement o, string name)
    {
        if (!o.TryGetProperty(name, out var v) || v.ValueKind == JsonValueKind.Null) return null;
        return v.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? v.GetBoolean()
            : throw new JsonException($"'{name}' must be a boolean");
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

/// <summary>The hash a step reports in its receipt's <c>hashes</c>: one it locks, or one it must match.</summary>
public sealed class InternalStepHash
{
    [JsonPropertyName("lock")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Lock { get; init; }

    [JsonPropertyName("match")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Match { get; init; }

    /// <summary>With <c>match</c>: the locked value.</summary>
    [JsonPropertyName("sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Sha256 { get; init; }
}

/// <summary>The locked hash an answer is given for. The client shows the person what it belongs to.</summary>
public sealed record HashBinding
{
    [JsonPropertyName("name")] public required string Name { get; init; }
    [JsonPropertyName("sha256")] public required string Sha256 { get; init; }
}

public sealed class InternalStep
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("role")] public required BrainRole Role { get; init; }
    [JsonPropertyName("recommended_tier")] public required ModelTier RecommendedTier { get; init; }
    [JsonPropertyName("brief")] public required string Brief { get; init; }

    /// <summary>The brief as a template. The client fills it and uses it instead of <see cref="Brief"/>, which is then only the stage's title.</summary>
    [JsonPropertyName("brief_fill")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogFill? BriefFill { get; init; }

    /// <summary>What the client gives the model, once it has filled the placeholders and put in the person's own edits. It ends with <see cref="Brief"/>.</summary>
    [JsonPropertyName("prompt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InternalStepPrompt? Prompt { get; init; }

    /// <summary>
    /// How many of the last <see cref="ExactCalls"/> come after the model's turn. The client makes them in order,
    /// stops at the first one that is not done, and reports each in the receipt's <c>calls</c>.
    /// </summary>
    [JsonPropertyName("after_calls")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? AfterCalls { get; init; }

    [JsonPropertyName("acceptance_checks")] public List<string> AcceptanceChecks { get; init; } = new();
    [JsonPropertyName("exact_calls")] public List<ExactCall> ExactCalls { get; init; } = new();
    [JsonPropertyName("max_retries")] public byte MaxRetries { get; init; }

    /// <summary>
    /// The <c>action_outcome</c> values this step takes beyond <c>done</c>, <c>needs_approval</c> and <c>denied</c>. A client sends no
    /// other. Left out when empty; the gateway takes at most 16 names, each a plain id.
    /// </summary>
    [JsonPropertyName("accepts_action_outcomes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AcceptsActionOutcomes { get; init; }

    /// <summary>
    /// Names among <c>build</c>, <c>lint</c>, <c>typecheck</c> that this step's checks ask for and accept in
    /// <see cref="StepReceipt.ChecksAbsent"/> for a check the project does not define. Left out when empty.
    /// </summary>
    [JsonPropertyName("accepts_checks_absent")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AcceptsChecksAbsent { get; init; }

    /// <summary>The refusal this step answers. Left out without refusal disputes.</summary>
    [JsonPropertyName("refusal")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StepRefusal? Refusal { get; set; }

    /// <summary>The person asked for a change at an approval (<see cref="ApprovalChanges"/>), and this step makes it. Left out otherwise.</summary>
    [JsonPropertyName("rework")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StepRework? Rework { get; init; }

    // Protocol v3 & D15-2 optional fields (omitted when null so v1/v2 wire snapshots stay identical).

    [JsonPropertyName("step_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StepKind? StepKind { get; init; }

    [JsonPropertyName("narration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NarrationCue? Narration { get; init; }

    [JsonPropertyName("timeout_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? TimeoutMs { get; init; }

    [JsonPropertyName("poll_interval_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? PollIntervalMs { get; init; }

    [JsonPropertyName("retry_policy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StepRetryPolicy? RetryPolicy { get; init; }

    [JsonPropertyName("approval_policy")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StepApprovalPolicy? ApprovalPolicy { get; init; }

    /// <summary>Structured output schema identifier (e.g. <c>"review_vote"</c>, <c>"review_findings"</c>).</summary>
    [JsonPropertyName("output_schema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputSchema { get; init; }

    /// <summary>D15-2: explicit review-vote operation flag so any specialist role extracts <c>review_approved</c>.</summary>
    [JsonPropertyName("review_vote")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReviewVote { get; init; }

    /// <summary>The client refuses every action above a read in the model's turn. Only ever <c>true</c>; <see cref="AfterCalls"/> keep their own rules.</summary>
    [JsonPropertyName("read_only")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReadOnly { get; init; }

    /// <summary>
    /// The client runs this review once per role, each on its own, and sends one receipt with <c>result</c>
    /// (<c>approved</c> or <c>rejected</c>) and <c>votes</c>. None of them may be the agent that did the work.
    /// </summary>
    [JsonPropertyName("seats")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<BrainRole>? Seats { get; init; }

    /// <summary>With <see cref="Seats"/>: <c>majority</c> or <c>all</c> of the seats must approve.</summary>
    [JsonPropertyName("pass")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Pass { get; init; }

    /// <summary>
    /// Earlier stages whose output the client adds to this step. Only stage names cross the wire;
    /// the outputs stay on the client's computer.
    /// </summary>
    [JsonPropertyName("reads_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ReadsStages { get; init; }

    /// <summary>The client repeats this step once per target that an earlier stage listed, and sends one receipt with <c>items</c>.</summary>
    [JsonPropertyName("for_each")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogForEach? ForEach { get; init; }

    /// <summary>A later stage starts a flow for each target this step lists: the receipt says how many in <c>targets</c>.</summary>
    [JsonPropertyName("count_targets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CountTargets { get; init; }

    /// <summary>What the receipt's <c>report</c> must hold, and the caps the client checks on the output it keeps.</summary>
    [JsonPropertyName("output")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogOutput? Output { get; init; }

    [JsonPropertyName("hash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InternalStepHash? Hash { get; init; }

    /// <summary>
    /// D15-2b: exact final <c>tamma:</c> labels supplied by Brain on <c>labels.write</c>
    /// (validated against <c>TriageLabels.AllowedFinalLabels</c>; omitted when null).
    /// </summary>
    [JsonPropertyName("labels")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? Labels { get; init; }
}

public sealed class InternalChildSpawn
{
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }
    [JsonPropertyName("role")] public required BrainRole Role { get; init; }
    [JsonPropertyName("step")] public required InternalStep Step { get; init; }

    /// <summary>Of a <c>sub_flow</c>: the child's inputs, fixed text from the parent's flow file.</summary>
    [JsonPropertyName("inputs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Inputs { get; init; }

    /// <summary>Of a <c>sub_flow</c>: earlier stages of the parent whose outputs the client hands to the child.</summary>
    [JsonPropertyName("reads_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ReadsStages { get; init; }

    /// <summary>Of a <c>sub_flow</c> with <c>for_each</c>: the target this child is for, <c>target-0</c> up.</summary>
    [JsonPropertyName("target")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Target { get; init; }
}

/// <summary>What a child is doing. <c>ended</c> only in a stage with <c>for_each</c>.</summary>
[JsonConverter(typeof(SnakeCaseEnumConverter<ChildRunState>))]
public enum ChildRunState { Running, WaitingForPerson, Ended }

public sealed class ChildStateDto
{
    /// <summary>The child's Elsa instance id, the only id the cell has for it.</summary>
    [JsonPropertyName("child_run_id")] public required string ChildRunId { get; init; }

    /// <summary><c>waiting_for_person</c> also when a flow the child started waits for one.</summary>
    [JsonPropertyName("state")] public required ChildRunState State { get; init; }

    /// <summary>Of a <c>sub_flow</c> with <c>for_each</c>: the target this child is for.</summary>
    [JsonPropertyName("target")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Target { get; init; }

    /// <summary>When <c>temporary_error_retry</c> is active and this child waits on <c>retry_wait</c>.</summary>
    [JsonPropertyName("waiting_for")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WaitingFor { get; init; }

    /// <summary>Current bookmark token of a child waiting on <c>retry_wait</c>.</summary>
    [JsonPropertyName("bookmark_token")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? BookmarkToken { get; init; }

    /// <summary>Current <c>wait_retry</c> decision of a waiting child.</summary>
    [JsonPropertyName("decision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InternalCellDecision? Decision { get; init; }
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

    /// <summary>Why, when the code does not say it: <see cref="NoNews"/>.</summary>
    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }


    /// <summary>With <c>run_expired</c>: the cell closed the run, since the computer sent no news of it for too long.</summary>
    public const string NoNews = "no_news";

    /// <summary>
    /// The cell ended the run while a step with these actions was handed out, in it or below it, and no receipt had come:
    /// they may have been done all the same.
    /// </summary>
    [JsonPropertyName("open_actions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? OpenActions { get; init; }

    [JsonPropertyName("remaining_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StageRef>? RemainingStages { get; init; }
}

public sealed class SpawnSubWorkflowsBody
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("await_all")] public required bool AwaitAll { get; init; }
    [JsonPropertyName("children")] public required List<InternalChildSpawn> Children { get; init; }

    /// <summary>
    /// Of a <c>sub_flow</c>: every unfinished child, and with <c>for_each</c> the ended ones too. <see cref="Children"/> then holds only those at a step,
    /// because asking again for where the parent is answers this body again.
    /// </summary>
    [JsonPropertyName("child_states")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ChildStateDto>? ChildStates { get; init; }

    /// <summary>One child per target. The receipt at the end has <c>items</c>, one for each child of this answer.</summary>
    [JsonPropertyName("for_each")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogForEach? ForEach { get; init; }

    /// <summary>With <see cref="ForEach"/>: caps on the output that stays on the computer. Only the client checks them.</summary>
    [JsonPropertyName("output")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogOutput? Output { get; init; }

    /// <summary>A later stage starts a flow for each target this child lists: the receipt says how many in <c>targets</c>.</summary>
    [JsonPropertyName("count_targets")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CountTargets { get; init; }
}

public sealed class WaitOption
{
    [JsonPropertyName("id")] public required string Id { get; init; }
    [JsonPropertyName("label")] public required string Label { get; init; }

    /// <summary>True when the client's Orchestrator may pick it with <c>answered_by: auto</c>. Left out means only a person may.</summary>
    [JsonPropertyName("orchestrator")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Orchestrator { get; init; }

    /// <summary>True when picking it approves the action the wait asks about. Left out means it is not an approval, whatever its id and also when the run goes on.</summary>
    [JsonPropertyName("approves")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Approves { get; init; }

    /// <summary>The action of the client's matrix that picking it stands for. Left out means only a person may pick it.</summary>
    [JsonPropertyName("action_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKey { get; init; }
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

    /// <summary>The question as a template. The client fills it and shows it instead of <see cref="Question"/>.</summary>
    [JsonPropertyName("question_fill")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogFill? QuestionFill { get; init; }

    /// <summary>The client shows these questions from its own output. The answers stay there too; only the choice is sent.</summary>
    [JsonPropertyName("questions_from")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogQuestionsFrom? QuestionsFrom { get; init; }

    /// <summary>The stages whose output the two fields above need.</summary>
    [JsonPropertyName("reads_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ReadsStages { get; init; }

    [JsonPropertyName("options")] public List<WaitOption> Options { get; init; } = new();

    /// <summary><c>approval</c> | <c>technical_stop</c> | <c>question</c> (<see cref="WaitPurposes"/>). Left out or unknown means the person answers.</summary>
    [JsonPropertyName("purpose")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Purpose { get; init; }

    [JsonPropertyName("action_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKey { get; init; }

    /// <summary>True when the requirements document went ahead on stated assumptions (<c>desktop-requirements</c> <c>approve</c>).</summary>
    [JsonPropertyName("assumed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Assumed { get; init; }

    /// <summary>Why the document went ahead on stated assumptions (<c>round_cap</c> | <c>no_new_questions</c> | <c>user_skipped</c> | <c>left_to_tamma</c>).</summary>
    [JsonPropertyName("assumption_reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssumptionReason { get; init; }

    /// <summary>What Tamma chose, on the approval of <c>desktop-requirements</c>. Beside the person's answers, never among them.</summary>
    [JsonPropertyName("assumptions")]
    [JsonConverter(typeof(AssumptionListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Assumption>? Assumptions { get; init; }

    /// <summary>On <c>needs_debug</c>, with refusal disputes: the failure to start <c>desktop-debug</c> with.</summary>
    [JsonPropertyName("measured_failure")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public MeasuredFailure? MeasuredFailure { get; init; }

    /// <summary>0 when the wait has no deadline.</summary>
    [JsonPropertyName("expires_at_ms")] public required long ExpiresAtMs { get; init; }

    /// <summary>The locked hash this approval is for.</summary>
    [JsonPropertyName("binds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HashBinding? Binds { get; init; }

    /// <summary>The open questions, each with suggested answers (<c>desktop-requirements</c> <c>ask</c>).</summary>
    [JsonPropertyName("questions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WaitQuestion>? Questions { get; init; }

    // Protocol v3 fields (D14-1; omitted when default/null for v1/v2 compatibility).

    [JsonPropertyName("allow_auto_answer")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowAutoAnswer { get; init; }

    /// <summary>When true, Desktop keeps free-text answers local and sends only <c>choice</c>.</summary>
    [JsonPropertyName("answer_stays_local")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AnswerStaysLocal { get; init; }

    [JsonPropertyName("insistence")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InsistenceContext? Insistence { get; init; }

    [JsonPropertyName("narration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NarrationCue? Narration { get; init; }

    [JsonPropertyName("poll_interval_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? PollIntervalMs { get; init; }
}

/// <summary>The flow a finished run offers, and the version the run pinned for it.</summary>
public sealed class NextFlow
{
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }
    [JsonPropertyName("version")] public required string Version { get; init; }
}

/// <summary>
/// The optional body of a <c>complete</c> decision. <c>desktop-requirements</c> sends the accepted
/// requirements document; <c>desktop-debug</c> sends the root-cause document, the fix and the
/// regression test (all kept on the computer; the cell holds their hashes). <c>desktop-triage</c>
/// sends a body only to name <c>desktop-debug</c> as the workflow for the issue.
/// Every other workflow still writes the unit form <c>{"kind":"complete"}</c>.
/// </summary>
public sealed class CompleteBody
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }

    [JsonPropertyName("document")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DocumentSummary? Document { get; init; }

    /// <summary>True when the document went ahead on stated assumptions (questions skipped or the round cap hit).</summary>
    [JsonPropertyName("assumed")] public bool Assumed { get; init; }

    /// <summary>What Tamma chose where nobody stated a preference; the client hands it to the next flow with the issue.</summary>
    [JsonPropertyName("assumptions")]
    [JsonConverter(typeof(AssumptionListConverter))]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<Assumption>? Assumptions { get; init; }

    /// <summary>The workflow the client should start next with this document (<c>desktop-issue-cycle</c> or <c>desktop-debug</c>).</summary>
    [JsonPropertyName("next_workflow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextWorkflowId { get; init; }

    /// <summary><c>desktop-coding</c>: the tests, the checks and the documents of the finished change.</summary>
    [JsonPropertyName("coding")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CodingResult? Coding { get; init; }

    /// <summary>Review findings this run deferred (a known issue or tech debt), filed or not.</summary>
    [JsonPropertyName("deferral")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DeferralResult? Deferral { get; init; }

    /// <summary>Review findings this run's child runs deferred, carried up at fan-in (follow-ups set only on the root).</summary>
    [JsonPropertyName("child_deferrals")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<DeferralResult>? ChildDeferrals { get; init; }

    /// <summary><c>desktop-debug</c>: the fix (a patch document).</summary>
    [JsonPropertyName("fix")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DocumentSummary? Fix { get; init; }

    /// <summary><c>desktop-debug</c>: the regression test and its command (absent when the user chose to go on without a reproduction).</summary>
    [JsonPropertyName("regression_test")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public DocumentSummary? RegressionTest { get; init; }

    [JsonPropertyName("assumption_reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssumptionReason { get; init; }

    [JsonPropertyName("narration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NarrationCue? Narration { get; init; }

    /// <summary>
    /// A flow the client may offer the person as the next one (engine 10). The cell never starts it. Not
    /// <see cref="NextWorkflowId"/>, which a client may act on by itself.
    /// </summary>
    [JsonPropertyName("next_flow")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NextFlow? NextFlow { get; init; }
}

/// <summary>Sent with <c>not_delivered</c> only when the undo after a refused push, pull request or merge failed.</summary>
public sealed class NotDeliveredBody
{
    /// <summary><c>undo_failed</c>: some of the work that led up to it may still be there.</summary>
    [JsonPropertyName("reason_code")] public required string ReasonCode { get; init; }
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
    public const string KindWaitRetry = "wait_retry";

    [JsonIgnore] public abstract string Kind { get; }

    public sealed record Execute(InternalStep Step) : InternalCellDecision
    {
        public override string Kind => KindExecute;
    }

    public sealed record Complete(CompleteBody? Body = null) : InternalCellDecision
    {
        public override string Kind => KindComplete;
    }

    /// <param name="Body">Only when there is something besides "not delivered" to tell the person.</param>
    public sealed record NotDelivered(NotDeliveredBody? Body = null) : InternalCellDecision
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

    /// <summary>Non-terminal durable backoff pause before retrying a step after a temporary error (<see cref="BrainCellCapabilities.TemporaryErrorRetry"/>).</summary>
    public sealed record WaitRetry(RetryWaitBody Retry) : InternalCellDecision
    {
        public override string Kind => KindWaitRetry;
    }
}

/// <summary>Body of a <c>wait_retry</c> decision: visible while the cell waits on a durable backoff timer.</summary>
public sealed class RetryWaitBody
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("reason_code")] public required string ReasonCode { get; init; }
    [JsonPropertyName("retry_at_ms")] public required long RetryAtMs { get; init; }
    [JsonPropertyName("attempt")] public required int Attempt { get; init; }
    [JsonPropertyName("max_attempts")] public required int MaxAttempts { get; init; }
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
            InternalCellDecision.KindComplete => new InternalCellDecision.Complete(
                body.ValueKind == JsonValueKind.Object ? body.Deserialize<CompleteBody>(options) : null),
            InternalCellDecision.KindNotDelivered => new InternalCellDecision.NotDelivered(
                body.ValueKind == JsonValueKind.Object ? body.Deserialize<NotDeliveredBody>(options) : null),
            InternalCellDecision.KindEscalate => new InternalCellDecision.Escalate(Body<EscalationDirective>()),
            InternalCellDecision.KindHalt => new InternalCellDecision.Halt(Body<HaltReason>()),
            InternalCellDecision.KindSpawnSubWorkflows => new InternalCellDecision.SpawnSubWorkflows(Body<SpawnSubWorkflowsBody>()),
            InternalCellDecision.KindAwaitHuman => new InternalCellDecision.AwaitHuman(Body<InternalAwaitHuman>()),
            InternalCellDecision.KindWaitRetry => new InternalCellDecision.WaitRetry(Body<RetryWaitBody>()),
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
            case InternalCellDecision.WaitRetry r:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, r.Retry, options);
                break;
            case InternalCellDecision.Complete { Body: { } completeBody }:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, completeBody, options);
                break;
            case InternalCellDecision.NotDelivered { Body: { } notDeliveredBody }:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, notDeliveredBody, options);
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
    /// <summary>The Brain flow the run executes; absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowId { get; init; }

    /// <summary>The flow version the run is pinned to (<c>major.minor.patch</c>, <c>+studio.N</c> after a Studio edit); absent on runs started before flow versions.</summary>
    [JsonPropertyName("flow_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowVersion { get; init; }

    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }
    [JsonPropertyName("pack_version")] public required string PackVersion { get; init; }
    [JsonPropertyName("decision")] public required InternalCellDecision Decision { get; init; }

    /// <summary>
    /// With an ending only, and only ever true: the cell ended the run (a cancel of it or its parent, a wait or step that
    /// ran out of time, the cell's deadline). Left out, a receipt or an answer ended it, or the cell does not know.
    /// </summary>
    [JsonPropertyName("ended_by_cell")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? EndedByCell { get; init; }

    /// <summary>
    /// With an ending only: the stages where a person chose to go on, or finish, while something found was still open
    /// (<see cref="CatalogRoute.AcceptsOpenFindings"/>), each once, the first first. Left out when there is none.
    /// </summary>
    [JsonPropertyName("accepted_open_findings")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? AcceptedOpenFindings { get; init; }

    /// <summary>
    /// On the answer to a cancel by <c>run_id</c> only: the actions that a receipt of the run, or of a run below it, reported as
    /// done. Who cancels from another computer learns from it what stays.
    /// </summary>
    [JsonPropertyName("done_actions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? DoneActions { get; set; }

    /// <summary>On the answer to a start only: whether this flow or a flow it starts lands code in the repository (<see cref="BrainFlowFacts"/>).</summary>
    [JsonPropertyName("delivers_changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DeliversChanges { get; set; }

    /// <summary>On the answer to a start only: true when the run opted into <c>approval_changes</c>; left out otherwise.</summary>
    [JsonPropertyName("approval_changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ApprovalChanges { get; set; }

    /// <summary>The run's device, thread, project and request, when the start named them.</summary>
    [JsonPropertyName("run_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunContext? RunContext { get; init; }

    /// <summary>Protocol v3: resolved concrete workflow ID (never <c>"auto"</c>).</summary>
    [JsonPropertyName("workflow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkflowId { get; init; }

    [JsonPropertyName("remaining_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StageRef>? RemainingStages { get; init; }

    [JsonPropertyName("skipped_stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public StageRef? SkippedStage { get; init; }

    [JsonPropertyName("narration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NarrationCue? Narration { get; init; }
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

/// <summary>Client capabilities a start request can declare in <c>capabilities</c>.</summary>
public static class BrainCellCapabilities
{
    /// <summary>Master activation flag for Full-mode Protocol v3 Brain-driven flows (D14-1).</summary>
    public const string FullV3 = "full_v3";
    public const string Narration = "narration";
    public const string Intervene = "intervene";
    public const string DoneFacts = "done_facts";
    public const string ProjectProbe = "project_probe";
    public const string NewProject = "new_project";

    /// <summary>
    /// The client runs the <c>accept</c> stage itself and reports
    /// <c>acceptance {criteria, met, unmet, untested}</c> on its receipt. Without it,
    /// <c>desktop-issue-cycle</c> skips accept and records that acceptance was not judged.
    /// </summary>
    public const string Acceptance = "acceptance";

    /// <summary>
    /// The client runs the <c>file_issue</c> step: it files (or reuses) a tracker issue for review
    /// findings deferred as a known issue or tech debt, and reports <c>filed_issue</c>. Without it a
    /// deferral is recorded as "deferred, not filed (unsupported)".
    /// </summary>
    public const string FileIssue = "file_issue";

    /// <summary>
    /// The client repeats a step that carries <c>for_each</c>. One without it would ignore the field and
    /// run the step once, so it cannot start a flow that uses it, itself or in a child flow.
    /// </summary>
    public const string ForEach = "for_each";

    /// <summary>
    /// The client makes the calls of <c>after_calls</c> and reports each, fills <c>brief_fill</c>, <c>question_fill</c>
    /// and call <c>params</c>, and shows <c>questions_from</c>. One without it would leave out a call or show a
    /// template, so the cell does not start such a flow for it.
    /// </summary>
    public const string CallsAndFill = "calls_and_fill";

    /// <summary>
    /// The client runs a review with <c>seats</c> once per role and reports <c>votes</c>. One without it would
    /// ask a single reviewer, so the cell does not start such a flow for it.
    /// </summary>
    public const string Seats = "seats";

    /// <summary>
    /// The client runs several children of one stage, also at the same time, each for its own target, and reports
    /// <c>targets</c> and one item per child. One without it would run them all on the same target.
    /// </summary>
    public const string ForEachFlows = "for_each_flows";

    /// <summary>
    /// The client completes the prompt a step carries in <c>prompt</c>. One without it would work from
    /// the brief alone, so the cell does not start such a flow for it.
    /// </summary>
    public const string StagePrompts = "stage_prompts";

    /// <summary>
    /// The client makes the calls that take a list from an earlier stage's reply (<c>{"from": "stage.field"}</c>) and the
    /// worktree calls. One without it cannot make them, so the cell does not start such a flow for it.
    /// </summary>
    public const string DataCalls = "data_calls";

    /// <summary>
    /// The client makes the call <c>git.release.publish</c>. One without it cannot, so the cell does not
    /// start a flow that publishes a release for it.
    /// </summary>
    public const string ReleasePublish = "release_publish";

    /// <summary>
    /// The client refuses every action above a read in a step with <c>read_only</c>. One without it would ignore the
    /// field and let the step change something, so the cell does not start such a flow for it.
    /// </summary>
    public const string ReadOnlySteps = "read_only_steps";

    /// <summary>
    /// The client makes the calls <c>merge_pull_request</c> and <c>forge.pr.checks.wait</c>. One without it cannot, so
    /// the cell does not start a flow with either for it.
    /// </summary>
    public const string PrDelivery = "pr_delivery";

    /// <summary>
    /// The client makes the call <c>preview.teardown</c>. One without it cannot, so the cell does not start a flow
    /// that takes a preview down for it.
    /// </summary>
    public const string PreviewTeardown = "preview_teardown";

    /// <summary>
    /// The client has the shared flow <c>run.worktrees.prepare</c> and makes the call <c>local_flow.run</c>. One without
    /// it cannot, so the cell does not start a flow with that call for it. A shared flow added later gets a capability of its own.
    /// </summary>
    public const string LocalFlows = "local_flows";

    /// <summary>
    /// The client makes this call in its engine 21 form. Each of these calls has a capability of its own, since a client may
    /// get them one at a time. One without it cannot make the call, so the cell does not start such a flow for it.
    /// </summary>
    public const string GitBranchDeleteLocal = "git_branch_delete_local";
    /// <inheritdoc cref="GitBranchDeleteLocal"/>
    public const string ForgePrComment = "forge_pr_comment";
    /// <inheritdoc cref="GitBranchDeleteLocal"/>
    public const string ForgePrReviewComment = "forge_pr_review_comment";

    /// <summary>
    /// The client's Orchestrator answers only options marked <c>orchestrator: true</c> in the coded Desktop flows too, and
    /// asks the person for the rest. Without it those waits have no marks and take the answers they always took.
    /// </summary>
    public const string MarkedAnswers = "marked_answers";

    /// <summary>
    /// The person can answer the <c>desktop-coding</c> question <c>red_tests_edited</c> in the client, also when nobody explained
    /// the change to the tests. One without it is asked <c>retries_exhausted</c> or <c>blocked</c> there.
    /// </summary>
    public const string RedTestsEdited = "red_tests_edited";

    /// <summary>
    /// The client checks a disputed refusal itself (<c>dispute</c>, <c>verification</c>, <c>verify_refusal</c>) and can answer the
    /// <c>desktop-coding</c> question <c>refusal_disputed</c>, also of a child run. Without it, or on a flow without
    /// <c>refusalRoutes</c>, no refusal can be disputed.
    /// </summary>
    public const string RefusalDispute = "refusal_dispute";

    /// <summary>
    /// The client can run a flow that a disputed refusal starts from <c>desktop-coding</c> (<c>spawn_sub_workflows</c> at stage
    /// <c>refusal_flow</c>, also of a child run) and fills in that flow's texts from its own store. Without it those outcomes go to the person.
    /// </summary>
    public const string RefusalFlows = "refusal_flows";

    /// <summary>
    /// The client says what settled the open points of a requirements run (<c>settled_by</c>), and names the open point when
    /// <c>ask</c> comes a second time. A <c>desktop-requirements</c> version with <c>untilAnswered</c> needs it. Unlike the other
    /// needs, a version that has it is passed over for a client without it: an older one in range runs instead.
    /// </summary>
    public const string RequirementsSettledBy = "requirements_settled_by";

    /// <summary>
    /// The client reports structured temporary-error codes (and optional <c>retry_after_ms</c>)
    /// on failed receipts and handles the <c>wait_retry</c> decision while the cell waits on a durable backoff timer.
    /// Without it the client gets today's behaviour.
    /// </summary>
    public const string TemporaryErrorRetry = "temporary_error_retry";

    /// <summary>
    /// The person can answer <c>request_changes</c> at the approval of a commit, push, pull request or merge, the client does the
    /// work of a step with <c>rework</c> anew, and a child run can ask for an approval of its own. Fixed for a run at its start:
    /// a client without it cannot go on with such a run, which stays as it is.
    /// </summary>
    public const string ApprovalChanges = "approval_changes";

    /// <summary>
    /// The person can answer every choice on <c>review_settle_person</c>, <c>stuck</c>, and
    /// <c>round_cap_reached</c>. Without it, runs keep the existing settle behaviour.
    /// </summary>
    public const string SettleChoices = "settle_choices";

    public static bool Has(IEnumerable<string>? capabilities, string capability)
        => capabilities?.Any(c => string.Equals(c?.Trim(), capability, StringComparison.OrdinalIgnoreCase)) == true;
}

/// <summary>Constants + the one serializer configuration used on the wire.</summary>
public static class BrainCellWire
{
    public const string ProtocolVersion = "v1";
    public const string ProtocolVersionV2 = "v2";
    public const string ProtocolVersionV3 = "v3";

    public const string PathPrefix = "/internal/brain/v1";
    public const string PathStart = "/internal/brain/v1/workflows/start";
    public const string PathNextStep = "/internal/brain/v1/workflows/next-step";
    public const string PathRespond = "/internal/brain/v1/workflows/respond";
    public const string PathEvents = "/internal/brain/v1/workflows/events";
    public const string PathEvaluate = "/internal/brain/v1/workflows/evaluate";
    public const string PathCatalog = "/internal/brain/v1/workflows/catalog";
    public const string PathActive = "/internal/brain/v1/workflows/active";
    public const string PathCancel = "/internal/brain/v1/workflows/cancel";
    public const string PathContinue = "/internal/brain/v1/workflows/continue";
    public const string PathIntervene = "/internal/brain/v1/workflows/intervene";
    public const string PathTriggersFire = "/internal/brain/v1/triggers/fire";
    public const string PathTriggersPending = "/internal/brain/v1/triggers/pending";
    public const string PathEraseSeat = "/internal/brain/v1/seats/erase";
    public const string PathOrcDecide = "/internal/brain/v1/orc/decide";
    public const string PathHealth = "/internal/brain/v1/health";

    /// <summary>Protocol v3 allowlisted receipt reasons for VerifyGate safety refusals.</summary>
    public const string ReceiptReasonVerifyGatePinBroken = "verify_gate.pin_broken";
    public const string ReceiptReasonVerifyGateConfinementFailed = "verify_gate.confinement_failed";

    public const string HeaderSig = "X-Tamma-Brain-Sig";
    public const string HeaderTs = "X-Tamma-Brain-Ts";
    public const string HeaderPool = "X-Tamma-Pool";
    public const string HeaderCellId = "X-Tamma-Cell-Id";
    public const string HeaderTenantId = "X-Tamma-Tenant-Id";
    public const string HeaderClientCapabilities = "X-Tamma-Client-Capabilities";

    /// <summary><c>tamma_brain_protocol::limits::MAX_BODY_BYTES</c>.</summary>
    public const int MaxBodyBytes = 256 * 1024;

    /// <summary>The most the gateway adds to a <c>start</c> or a <c>report</c> of an app: who asks and what they may. It comes on top of <see cref="MaxBodyBytes"/>.</summary>
    public const int MaxAddedBytes = 1024;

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

    public static T Deserialize<T>(string json) => Deserialize<T>(System.Text.Encoding.UTF8.GetBytes(json).AsSpan());

    /// <summary>Reads a message, such as a request body. A name that an object has twice is refused before anything is used (<see cref="JsonNames"/>).</summary>
    public static T Deserialize<T>(ReadOnlySpan<byte> json)
    {
        JsonNames.RequireUnique(json);
        return JsonSerializer.Deserialize<T>(json, Options) ?? throw new JsonException("null payload");
    }
}

/// <summary>The <c>file_issue</c> call's code-comment guidance: the comment prefix and the sites (file:line), when known.</summary>
public sealed record FileIssueCodeComment(string Prefix, IReadOnlyList<string> Sites);

/// <summary>The <c>file_issue</c> receipt's issue (required with <c>action_outcome: done</c>).</summary>
public sealed class FiledIssueReceipt
{
    [JsonPropertyName("number")] public long? Number { get; init; }
    [JsonPropertyName("url")] public string? Url { get; init; }

    /// <summary>True when an open issue with the same title was reused instead of filing a new one.</summary>
    [JsonPropertyName("reused")] public bool? Reused { get; init; }

    /// <summary><c>dev_bugs</c> | <c>wiki</c> | <c>code_comment</c> | <c>changelog</c> | <c>pr_body</c> | <c>none</c>.</summary>
    [JsonPropertyName("doc_location")] public string? DocLocation { get; init; }
}

/// <summary>A start request's link to the run whose deferred issue this run fixes.</summary>
public sealed class FollowUpOf
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("issue_number")] public required long IssueNumber { get; init; }
}

/// <summary>The run to start after delivery for a deferral filed with <c>when: fix_next</c>.</summary>
public sealed class FollowUp
{
    [JsonPropertyName("issue_number")] public required long IssueNumber { get; init; }
    [JsonPropertyName("when")] public string When { get; init; } = "after_delivery";

    /// <summary>The run id to start it with (<c>&lt;run_id&gt;.follow-up.&lt;issue&gt;</c>), so a second start replays the first.</summary>
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
}

/// <summary>Review findings a run deferred, as its <c>complete</c> body reports them.</summary>
public sealed class DeferralResult
{
    /// <summary><c>known_issue</c> | <c>tech_debt</c>.</summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    /// <summary><c>backlog</c> | <c>fix_next</c>.</summary>
    [JsonPropertyName("when")] public required string When { get; init; }

    /// <summary><c>orchestrator</c> | <c>person</c>.</summary>
    [JsonPropertyName("by")] public required string By { get; init; }

    [JsonPropertyName("priority")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Priority { get; init; }

    [JsonPropertyName("finding_ids")] public List<string> FindingIds { get; init; } = new();

    /// <summary>True when the client filed (or reused) the issue.</summary>
    [JsonPropertyName("filed")] public bool Filed { get; init; }

    /// <summary>Not filed: why (<see cref="DesktopFiling.Reason"/>).</summary>
    [JsonPropertyName("not_filed_reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NotFiledReason { get; init; }

    [JsonPropertyName("issue_number")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? IssueNumber { get; init; }

    [JsonPropertyName("issue_url")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? IssueUrl { get; init; }

    [JsonPropertyName("reused")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Reused { get; init; }

    [JsonPropertyName("doc_location")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? DocLocation { get; init; }

    /// <summary>Plain words: "Deferred as tech debt #812 (fix queued next)." or "Deferred as tech debt, not filed (unsupported)."</summary>
    [JsonPropertyName("summary")] public required string Summary { get; init; }

    /// <summary><c>when: fix_next</c>, filed, and the run ended done: the linked run to start after delivery.</summary>
    [JsonPropertyName("follow_up")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public FollowUp? FollowUp { get; init; }
}


// ─── Protocol v3 Wire DTOs (Story D14-1) ────────────────────────────────────

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class OpenInterruptionRef
{
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("action")] public required string Action { get; init; }
    [JsonPropertyName("occurred_at_ms")] public required ulong OccurredAtMs { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProjectFacts
{
    [JsonPropertyName("project_type")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectType? ProjectType { get; init; }

    [JsonPropertyName("is_git_repo")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? IsGitRepo { get; init; }

    [JsonPropertyName("has_remote")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasRemote { get; init; }

    [JsonPropertyName("default_branch_present")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? DefaultBranchPresent { get; init; }

    [JsonPropertyName("head_detached")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HeadDetached { get; init; }

    [JsonPropertyName("has_agent_instructions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? HasAgentInstructions { get; init; }

    [JsonPropertyName("instruction_kinds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? InstructionKinds { get; init; }

    [JsonPropertyName("languages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Languages { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ProjectCheckFacts
{
    [JsonPropertyName("has_confirmed_test")] public bool HasConfirmedTest { get; init; }
    [JsonPropertyName("test_candidate_count")] public byte TestCandidateCount { get; init; }
    [JsonPropertyName("test_unambiguous")] public bool TestUnambiguous { get; init; }
    [JsonPropertyName("test_pin_eligible")] public bool TestPinEligible { get; init; }
    [JsonPropertyName("has_confirmed_lint")] public bool HasConfirmedLint { get; init; }
    [JsonPropertyName("lint_candidate_count")] public byte LintCandidateCount { get; init; }
    [JsonPropertyName("lint_unambiguous")] public bool LintUnambiguous { get; init; }
    [JsonPropertyName("lint_pin_eligible")] public bool LintPinEligible { get; init; }
    [JsonPropertyName("pin_intact")] public bool PinIntact { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class CheckResultFact
{
    [JsonPropertyName("check_id")] public required string CheckId { get; init; }
    [JsonPropertyName("status")] public required CheckOutcomeStatus Status { get; init; }
    [JsonPropertyName("duration_ms")] public required ulong DurationMs { get; init; }
    [JsonPropertyName("timed_out")] public bool TimedOut { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class DoneCheckFact
{
    [JsonPropertyName("gate_id")] public required string GateId { get; init; }
    [JsonPropertyName("status")] public required DoneGateStatus Status { get; init; }

    [JsonPropertyName("reason_code")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReasonCode { get; init; }

}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PreMergeFacts
{
    [JsonPropertyName("checked_tree_matches")] public bool CheckedTreeMatches { get; init; }
    [JsonPropertyName("secret_scan_clean")] public bool SecretScanClean { get; init; }
    [JsonPropertyName("base_current")] public bool BaseCurrent { get; init; }
    [JsonPropertyName("remote_exists")] public bool RemoteExists { get; init; }
    [JsonPropertyName("head_detached")] public bool HeadDetached { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class HygieneCountsDto
{
    [JsonPropertyName("secret")] public uint Secret { get; init; }
    [JsonPropertyName("generated")] public uint Generated { get; init; }
    [JsonPropertyName("local")] public uint Local { get; init; }
}

/// <summary>Nested hygiene receipt carried on <see cref="StepReceipt.Hygiene"/> for <c>new-project</c> stages.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class HygieneReceiptDto
{
    [JsonPropertyName("run_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RunId { get; init; }

    [JsonPropertyName("outcome")] public required string Outcome { get; init; }

    [JsonPropertyName("counts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public HygieneCountsDto? Counts { get; init; }

    [JsonPropertyName("rules_added")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? RulesAdded { get; init; }

    [JsonPropertyName("files_untracked")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? FilesUntracked { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class ClientStartFacts
{
    [JsonPropertyName("caller_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CallerKind? CallerKind { get; init; }

    [JsonPropertyName("tutorial_completed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? TutorialCompleted { get; init; }

    /// <summary>Current local autonomy dial (<c>0..=100</c>), strictly validated and never clamped.</summary>
    [JsonPropertyName("autonomy_dial")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    [JsonConverter(typeof(AutonomyDialJsonConverter))]
    public byte? AutonomyDial { get; init; }

    [JsonPropertyName("request_held_locally")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? RequestHeldLocally { get; init; }

    [JsonPropertyName("request_char_len")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public uint? RequestCharLen { get; init; }

    [JsonPropertyName("chat_settled_count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ushort? ChatSettledCount { get; init; }

    [JsonPropertyName("provider_offers")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ProviderOffer>? ProviderOffers { get; init; }

    [JsonPropertyName("supported_tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? SupportedTools { get; init; }

    [JsonPropertyName("project_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectFacts? ProjectFacts { get; init; }

    [JsonPropertyName("check_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ProjectCheckFacts? CheckFacts { get; init; }

    [JsonPropertyName("active_runs_on_project")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ushort? ActiveRunsOnProject { get; init; }

    [JsonPropertyName("active_runs_total")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ushort? ActiveRunsTotal { get; init; }

    [JsonPropertyName("open_interruptions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<OpenInterruptionRef>? OpenInterruptions { get; init; }
}

public sealed class NarrationCue
{
    [JsonPropertyName("label")] public required string Label { get; init; }
    [JsonPropertyName("message")] public required string Message { get; init; }

    [JsonPropertyName("why")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Why { get; init; }

    [JsonPropertyName("importance")] public ImportanceLevel Importance { get; init; } = ImportanceLevel.Normal;
}

public sealed class StepRetryPolicy
{
    [JsonPropertyName("max_retries")] public byte MaxRetries { get; init; }
    [JsonPropertyName("backoff_base_ms")] public ulong BackoffBaseMs { get; init; }
    [JsonPropertyName("backoff_max_ms")] public ulong BackoffMaxMs { get; init; }
    [JsonPropertyName("max_turn_resumes")] public byte MaxTurnResumes { get; init; }
}

public sealed class StepApprovalPolicy
{
    [JsonPropertyName("mode")] public required StepApprovalMode Mode { get; init; }

    [JsonPropertyName("action_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionId { get; init; }

    [JsonPropertyName("action_level")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public byte? ActionLevel { get; init; }
}

public sealed class InsistenceContext
{
    [JsonPropertyName("level")] public required ImportanceLevel Level { get; init; }
    [JsonPropertyName("why")] public required string Why { get; init; }
    [JsonPropertyName("risk_summary")] public required string RiskSummary { get; init; }
    [JsonPropertyName("is_follow_up")] public bool IsFollowUp { get; init; }
}

public sealed class StageRef
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("label")] public required string Label { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CheckSpec
{
    [JsonPropertyName("check_id")] public required string CheckId { get; init; }
    [JsonPropertyName("source")] public required CheckSource Source { get; init; }
    [JsonPropertyName("required")] public required bool Required { get; init; }

    [JsonPropertyName("timeout_ms")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ulong? TimeoutMs { get; init; }
}

/// <summary>
/// Closed, fact-only summary of incoming commits from a pull (never paths, filenames, or diffs).
/// Required iff <see cref="TriggerKind.RepoPulled"/>; forbidden for every other trigger.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PullFacts
{
    [JsonPropertyName("source")] public required PullSource Source { get; init; }
    [JsonPropertyName("commits_received")] public required uint CommitsReceived { get; init; }
    [JsonPropertyName("files_changed")] public required uint FilesChanged { get; init; }
    [JsonPropertyName("ignore_files_changed")] public required bool IgnoreFilesChanged { get; init; }
    [JsonPropertyName("hygiene_relevant_files_changed")] public required bool HygieneRelevantFilesChanged { get; init; }
    [JsonPropertyName("tracked_files_added")] public required bool TrackedFilesAdded { get; init; }
    [JsonPropertyName("hygiene_seq")] public required ulong HygieneSeq { get; init; }
}

/// <summary>Public-shape mirror of Rust <c>FireTriggerRequest</c> (D14-1).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class FireTriggerRequest
{
    [JsonPropertyName("trigger")] public required TriggerKind Trigger { get; init; }
    [JsonPropertyName("run_context")] public required RunContext RunContext { get; init; }

    [JsonPropertyName("trigger_fire_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TriggerFireId { get; init; }

    [JsonPropertyName("queue_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QueueId { get; init; }

    [JsonPropertyName("pull_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PullFacts? PullFacts { get; init; }

    [JsonPropertyName("client_request_id")] public required string ClientRequestId { get; init; }

    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    [JsonPropertyName("client_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClientStartFacts? ClientFacts { get; init; }
}

/// <summary><c>POST /internal/brain/v1/triggers/fire</c> (gateway → cell hop).</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class InternalCellFireTriggerRequest
{
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("trigger")] public required TriggerKind Trigger { get; init; }
    [JsonPropertyName("run_context")] public required RunContext RunContext { get; init; }

    [JsonPropertyName("trigger_fire_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TriggerFireId { get; init; }

    [JsonPropertyName("queue_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QueueId { get; init; }

    [JsonPropertyName("pull_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public PullFacts? PullFacts { get; init; }

    [JsonPropertyName("client_request_id")] public required string ClientRequestId { get; init; }

    [JsonPropertyName("protocol_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProtocolVersion { get; init; }

    [JsonPropertyName("capabilities")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Capabilities { get; init; }

    [JsonPropertyName("client_facts")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ClientStartFacts? ClientFacts { get; init; }
}

[JsonConverter(typeof(InternalCellTriggerDecisionConverter))]
public abstract record InternalCellTriggerDecision
{
    public const string KindStartRun = "start_run";
    public const string KindAttachExisting = "attach_existing";
    public const string KindQueued = "queued";
    public const string KindDeferred = "deferred";
    public const string KindNoOp = "no_op";

    [JsonIgnore] public abstract string Kind { get; }

    public sealed record StartRun(InternalCellDirectiveResponse Response) : InternalCellTriggerDecision
    {
        public override string Kind => KindStartRun;
    }

    public sealed record AttachExisting(string RunId, string WorkflowId, NarrationCue? Narration = null) : InternalCellTriggerDecision
    {
        public override string Kind => KindAttachExisting;
    }

    public sealed record Queued(string QueueId, string WorkflowId, ushort Position, NarrationCue? Narration = null) : InternalCellTriggerDecision
    {
        public override string Kind => KindQueued;
    }

    public sealed record Deferred(ulong RetryAfterMs, string ReasonCode, NarrationCue? Narration = null) : InternalCellTriggerDecision
    {
        public override string Kind => KindDeferred;
    }

    public sealed record NoOp(string ReasonCode, NarrationCue? Narration = null) : InternalCellTriggerDecision
    {
        public override string Kind => KindNoOp;
    }
}

public sealed class InternalCellTriggerDecisionConverter : JsonConverter<InternalCellTriggerDecision>
{
    public override InternalCellTriggerDecision Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        var o = doc.RootElement;
        if (o.ValueKind != JsonValueKind.Object || !o.TryGetProperty("kind", out var k) || k.ValueKind != JsonValueKind.String)
            throw new JsonException("trigger decision must be an object with a string 'kind'");
        if (!o.TryGetProperty("body", out var body) || body.ValueKind != JsonValueKind.Object)
            throw new JsonException("trigger decision requires an object 'body'");

        var kind = k.GetString();
        static string Str(JsonElement e, string name) =>
            e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                ? v.GetString()!
                : throw new JsonException($"missing string '{name}'");
        static NarrationCue? Narration(JsonElement e, JsonSerializerOptions opts) =>
            e.TryGetProperty("narration", out var n) && n.ValueKind != JsonValueKind.Null
                ? n.Deserialize<NarrationCue>(opts)
                : null;

        return kind switch
        {
            InternalCellTriggerDecision.KindStartRun => new InternalCellTriggerDecision.StartRun(
                body.Deserialize<InternalCellDirectiveResponse>(options) ?? throw new JsonException("start_run body is null")),
            InternalCellTriggerDecision.KindAttachExisting => new InternalCellTriggerDecision.AttachExisting(
                Str(body, "run_id"), Str(body, "workflow_id"), Narration(body, options)),
            InternalCellTriggerDecision.KindQueued => new InternalCellTriggerDecision.Queued(
                Str(body, "queue_id"), Str(body, "workflow_id"),
                body.TryGetProperty("position", out var pos) ? pos.GetUInt16() : throw new JsonException("missing 'position'"),
                Narration(body, options)),
            InternalCellTriggerDecision.KindDeferred => new InternalCellTriggerDecision.Deferred(
                body.TryGetProperty("retry_after_ms", out var ra) ? ra.GetUInt64() : throw new JsonException("missing 'retry_after_ms'"),
                Str(body, "reason_code"), Narration(body, options)),
            InternalCellTriggerDecision.KindNoOp => new InternalCellTriggerDecision.NoOp(
                Str(body, "reason_code"), Narration(body, options)),
            _ => throw new JsonException($"unknown trigger decision kind '{kind}'"),
        };
    }

    public override void Write(Utf8JsonWriter writer, InternalCellTriggerDecision value, JsonSerializerOptions options)
    {
        writer.WriteStartObject();
        writer.WriteString("kind", value.Kind);
        writer.WritePropertyName("body");
        switch (value)
        {
            case InternalCellTriggerDecision.StartRun sr:
                JsonSerializer.Serialize(writer, sr.Response, options);
                break;
            case InternalCellTriggerDecision.AttachExisting ae:
                writer.WriteStartObject();
                writer.WriteString("run_id", ae.RunId);
                writer.WriteString("workflow_id", ae.WorkflowId);
                if (ae.Narration is not null)
                {
                    writer.WritePropertyName("narration");
                    JsonSerializer.Serialize(writer, ae.Narration, options);
                }
                writer.WriteEndObject();
                break;
            case InternalCellTriggerDecision.Queued q:
                writer.WriteStartObject();
                writer.WriteString("queue_id", q.QueueId);
                writer.WriteString("workflow_id", q.WorkflowId);
                writer.WriteNumber("position", q.Position);
                if (q.Narration is not null)
                {
                    writer.WritePropertyName("narration");
                    JsonSerializer.Serialize(writer, q.Narration, options);
                }
                writer.WriteEndObject();
                break;
            case InternalCellTriggerDecision.Deferred d:
                writer.WriteStartObject();
                writer.WriteNumber("retry_after_ms", d.RetryAfterMs);
                writer.WriteString("reason_code", d.ReasonCode);
                if (d.Narration is not null)
                {
                    writer.WritePropertyName("narration");
                    JsonSerializer.Serialize(writer, d.Narration, options);
                }
                writer.WriteEndObject();
                break;
            case InternalCellTriggerDecision.NoOp n:
                writer.WriteStartObject();
                writer.WriteString("reason_code", n.ReasonCode);
                if (n.Narration is not null)
                {
                    writer.WritePropertyName("narration");
                    JsonSerializer.Serialize(writer, n.Narration, options);
                }
                writer.WriteEndObject();
                break;
            default:
                throw new JsonException("unknown trigger decision variant");
        }
        writer.WriteEndObject();
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class PendingTriggersRequest
{
    [JsonPropertyName("device_id")] public required string DeviceId { get; init; }
    [JsonPropertyName("project_ids")] public required List<string> ProjectIds { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class InternalCellPendingTriggersRequest
{
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("device_id")] public required string DeviceId { get; init; }
    [JsonPropertyName("project_ids")] public required List<string> ProjectIds { get; init; }
}

public sealed class DueTrigger
{
    [JsonPropertyName("kind")] public required PendingTriggerKind Kind { get; init; }
    [JsonPropertyName("trigger_fire_id")] public required string TriggerFireId { get; init; }
    [JsonPropertyName("project_id")] public required string ProjectId { get; init; }
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }

    [JsonPropertyName("queue_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? QueueId { get; init; }

    [JsonPropertyName("narration")] public required NarrationCue Narration { get; init; }
}

public sealed class PendingTriggersResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersionV3;
    [JsonPropertyName("due")] public List<DueTrigger> Due { get; init; } = new();
    [JsonPropertyName("next_poll_ms")] public ulong NextPollMs { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class InterveneRequest
{
    [JsonPropertyName("run_token")] public required string RunToken { get; init; }
    [JsonPropertyName("kind")] public required InterventionKind Kind { get; init; }
    [JsonPropertyName("instruction")] public required string Instruction { get; init; }

    [JsonPropertyName("client_request_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientRequestId { get; init; }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed class InternalCellInterveneRequest
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("caller")] public required InternalCaller Caller { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }
    [JsonPropertyName("kind")] public required InterventionKind Kind { get; init; }
    [JsonPropertyName("instruction")] public required string Instruction { get; init; }

    [JsonPropertyName("client_request_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ClientRequestId { get; init; }
}

public sealed class InterveneResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersionV3;
    [JsonPropertyName("run_token")] public required string RunToken { get; init; }
    [JsonPropertyName("decision")] public required InternalCellDecision Decision { get; init; }

    [JsonPropertyName("narration")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public NarrationCue? Narration { get; init; }

    [JsonPropertyName("remaining_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<StageRef>? RemainingStages { get; init; }
}
