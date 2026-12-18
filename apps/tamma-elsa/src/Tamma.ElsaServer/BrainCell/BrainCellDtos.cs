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

    /// <summary>With <see cref="DeferredAs"/>: <c>orchestrator</c> or <c>person</c>.</summary>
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

/// <summary><c>POST /workflows/active</c>: the caller's unfinished root runs, optionally narrowed.</summary>
public sealed class InternalCellActiveRequest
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
}

/// <summary>One unfinished run, with what it is waiting for, so a restarted client can pick it up.</summary>
public sealed class ActiveRunDto
{
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("stage_label")] public required string StageLabel { get; init; }

    /// <summary><c>human</c> (decision is <c>await_human</c>), <c>step</c> (decision is <c>execute</c>) or <c>children</c>.</summary>
    [JsonPropertyName("waiting_for")] public required string WaitingFor { get; init; }

    /// <summary>The pending <c>await_human</c> or <c>execute</c> decision; absent while waiting for children.</summary>
    [JsonPropertyName("decision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public InternalCellDecision? Decision { get; init; }

    [JsonPropertyName("child_instance_ids")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ChildInstanceIds { get; init; }

    /// <summary>While waiting for children: each unfinished child with its own pending step and token.</summary>
    [JsonPropertyName("children")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<ActiveRunDto>? Children { get; init; }

    /// <summary>Clarifying rounds so far (<c>desktop-requirements</c>); 0 elsewhere.</summary>
    [JsonPropertyName("round")] public uint Round { get; init; }

    [JsonPropertyName("bookmark_token")] public required string BookmarkToken { get; init; }

    [JsonPropertyName("run_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunContext? RunContext { get; init; }

    [JsonPropertyName("started_at_ms")] public long StartedAtMs { get; init; }
    [JsonPropertyName("updated_at_ms")] public long UpdatedAtMs { get; init; }
}

public sealed class ActiveRunsResponse
{
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;
    [JsonPropertyName("runs")] public List<ActiveRunDto> Runs { get; init; } = new();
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
    [JsonPropertyName("elsa_instance_id")] public required string ElsaInstanceId { get; init; }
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
    [JsonPropertyName("protocol_version")] public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;
    [JsonPropertyName("run_id")] public required string RunId { get; init; }
    [JsonPropertyName("workflow_version")] public required string WorkflowVersion { get; init; }
    [JsonPropertyName("events")] public List<RunEventDto> Events { get; init; } = new();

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
    public sealed record ProviderTurn(BrainRole Role, ModelTier Tier, IReadOnlyList<string> AllowedTools, ushort? MaxTurns = null) : ExactCall;
    public sealed record VerifyGate(string GateId, IReadOnlyList<string> RequiredChecks) : ExactCall;
    public sealed record GitAction(string ActionKey) : ExactCall;
    public sealed record McpTool(string Server, string Tool, string ArgsSchemaRef) : ExactCall;

    /// <summary>
    /// File (or reuse, by exact title) a tracker issue for review findings deferred as a known issue
    /// or tech debt, and document it where the project keeps such notes. <c>kind</c>:
    /// <c>known-issue</c> | <c>tech-debt</c>; <c>when</c>: <c>backlog</c> | <c>fix_next</c>.
    /// </summary>
    public sealed record FileIssue(
        string Kind, string Title, string Body, IReadOnlyList<string> Labels, string DocLocationHint,
        FileIssueCodeComment CodeComment, string When, IReadOnlyList<string> FindingIds) : ExactCall;

    /// <summary>Structural equality over the list fields (records compare lists by reference).</summary>
    public static bool SameAs(ExactCall a, ExactCall b) => (a, b) switch
    {
        (ProviderTurn x, ProviderTurn y) => x.Role == y.Role && x.Tier == y.Tier && x.MaxTurns == y.MaxTurns
                                            && x.AllowedTools.SequenceEqual(y.AllowedTools),
        (VerifyGate x, VerifyGate y) => x.GateId == y.GateId && x.RequiredChecks.SequenceEqual(y.RequiredChecks),
        (FileIssue x, FileIssue y) => x.Kind == y.Kind && x.Title == y.Title && x.Body == y.Body && x.When == y.When
                                      && x.DocLocationHint == y.DocLocationHint && x.Labels.SequenceEqual(y.Labels)
                                      && x.FindingIds.SequenceEqual(y.FindingIds)
                                      && x.CodeComment.Prefix == y.CodeComment.Prefix && x.CodeComment.Sites.SequenceEqual(y.CodeComment.Sites),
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
                ushort? maxTurns = o.TryGetProperty("max_turns", out var mt) && mt.ValueKind != JsonValueKind.Null
                    ? mt.GetUInt16()
                    : null;
                call = new ExactCall.ProviderTurn(
                    Enum<BrainRole>(o, "role", options),
                    Enum<ModelTier>(o, "tier", options),
                    StrList(o, "allowed_tools"),
                    maxTurns);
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

    /// <summary>True when the requirements document went ahead on stated assumptions (<c>desktop-requirements</c> <c>approve</c>).</summary>
    [JsonPropertyName("assumed")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? Assumed { get; init; }

    /// <summary>Why the document went ahead on stated assumptions (<c>round_cap</c> | <c>no_new_questions</c> | <c>user_skipped</c>).</summary>
    [JsonPropertyName("assumption_reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssumptionReason { get; init; }

    [JsonPropertyName("expires_at_ms")] public required long ExpiresAtMs { get; init; }

    /// <summary>The open questions, each with suggested answers (<c>desktop-requirements</c> <c>ask</c>).</summary>
    [JsonPropertyName("questions")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<WaitQuestion>? Questions { get; init; }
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

    public sealed record Complete(CompleteBody? Body = null) : InternalCellDecision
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
            InternalCellDecision.KindComplete => new InternalCellDecision.Complete(
                body.ValueKind == JsonValueKind.Object ? body.Deserialize<CompleteBody>(options) : null),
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
            case InternalCellDecision.Complete { Body: { } completeBody }:
                writer.WritePropertyName("body");
                JsonSerializer.Serialize(writer, completeBody, options);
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

    /// <summary>The run's device, thread, project and request, when the start named them.</summary>
    [JsonPropertyName("run_context")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public RunContext? RunContext { get; init; }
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

    public static bool Has(IEnumerable<string>? capabilities, string capability)
        => capabilities?.Any(c => string.Equals(c?.Trim(), capability, StringComparison.OrdinalIgnoreCase)) == true;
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
    public const string PathActive = "/internal/brain/v1/workflows/active";
    public const string PathCancel = "/internal/brain/v1/workflows/cancel";
    public const string PathEraseSeat = "/internal/brain/v1/seats/erase";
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

    /// <summary>Not filed: <c>unsupported</c> | <c>denied</c> | <c>failed</c> | <c>invalid_receipt</c>.</summary>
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
