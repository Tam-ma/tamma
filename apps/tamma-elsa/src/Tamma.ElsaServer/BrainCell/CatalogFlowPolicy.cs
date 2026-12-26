using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Stage kinds supported by declarative catalog flows.</summary>
public static class CatalogStageKinds
{
    public const string Work = "work";
    public const string ReviewVote = "review_vote";
    public const string Gate = "gate";
    public const string Bookkeeping = "bookkeeping";

    public static bool IsValid(string? kind) => kind is Work or ReviewVote or Gate or Bookkeeping;
}

/// <summary>Optional receipt proof requirements for a declarative catalog stage.</summary>
public static class CatalogProofKinds
{
    public const string TestsPassed = "tests_passed";
    public const string LintPassed = "lint_passed";
    public const string TestsAndLint = "tests_and_lint";
    public const string ReviewApproved = "review_approved";
    public const string Document = "document";
    public const string ActionDone = "action_done";

    public static bool IsValid(string? proofKind) => proofKind is null or ""
        or TestsPassed or LintPassed or TestsAndLint or ReviewApproved or Document or ActionDone;
}

/// <summary>Where a run goes when a stage fails for good.</summary>
public sealed record CatalogOnFail
{
    [JsonPropertyName("goto")] public required string Goto { get; init; }
}

/// <summary>
/// The flow a stage runs as a child. Everything here is fixed in the flow file: no run-time value goes
/// through the cell. The child declares the inputs it takes in <see cref="BrainFlowKeys.Subflow"/>.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogSubFlow
{
    [JsonPropertyName("workflow_id")] public required string WorkflowId { get; init; }

    /// <summary>An exact version, or a <c>^</c>/<c>~</c> range whose exact version the index pins.</summary>
    [JsonPropertyName("version")] public required string Version { get; init; }

    [JsonPropertyName("inputs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Inputs { get; init; }

    /// <summary>Earlier stages of the caller whose output the client gives the child.</summary>
    [JsonPropertyName("reads_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ReadsStages { get; init; }
}

/// <summary>One declarative stage inside a catalog flow specification.</summary>
public sealed record CatalogStageSpec
{
    [JsonPropertyName("stage_id")] public required string StageId { get; init; }
    [JsonPropertyName("title")] public required string Title { get; init; }

    /// <summary>Canonical role wire name (one of the 15 <see cref="BrainRoles.Canonical"/>).</summary>
    [JsonPropertyName("role")] public required string Role { get; init; }

    /// <summary>Optional skill id attached to the emitted <see cref="ExactCall.ProviderTurn"/>.</summary>
    [JsonPropertyName("skill")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Skill { get; init; }

    /// <summary><c>work</c> | <c>review_vote</c> | <c>gate</c> | <c>bookkeeping</c>.</summary>
    [JsonPropertyName("kind")] public required string Kind { get; init; }

    [JsonPropertyName("allowed_tools")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? AllowedTools { get; init; }

    /// <summary>The model's turn may only read. Only ever <c>true</c>; the calls of <see cref="After"/> keep their own rules.</summary>
    [JsonPropertyName("read_only")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? ReadOnly { get; init; }

    [JsonPropertyName("recommended_tier")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RecommendedTier { get; init; }

    [JsonPropertyName("proof_kind")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ProofKind { get; init; }

    /// <summary>
    /// Action key that requires an explicit <see cref="WaitForHumanResponseActivity"/> approval
    /// gate (e.g. <c>prod.deploy</c>, <c>release.publish</c>, <c>emergency.rollback</c>,
    /// <c>db.destructive</c>). On a <c>gate</c> stage this names the gate; on a <c>work</c> or
    /// <c>bookkeeping</c> stage it gates execution BEFORE the client step runs.
    /// </summary>
    [JsonPropertyName("human_approval_action")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? HumanApprovalAction { get; init; }

    [JsonPropertyName("human_approval_question")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogText? HumanApprovalQuestion { get; init; }

    /// <summary>Of a gate: the client shows these questions from its own output of an earlier stage.</summary>
    [JsonPropertyName("questions_from")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogQuestionsFrom? QuestionsFrom { get; init; }

    [JsonPropertyName("on_revise_stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OnReviseStage { get; init; }

    /// <summary>
    /// Stages whose output this stage reads. The client adds those outputs on its own computer; the
    /// cell only ever names the stages. A later stage may be named only when the flow can loop back
    /// from it, such as a rework stage that reads the review.
    /// </summary>
    [JsonPropertyName("reads_stages")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ReadsStages { get; init; }

    /// <summary>
    /// The undo stage the run goes to when this stage fails for good. On a gate it also covers a
    /// declined or expired approval, for a gate that comes after a change.
    /// </summary>
    [JsonPropertyName("on_fail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogOnFail? OnFail { get; init; }

    /// <summary>
    /// Runs only after a failure: an <see cref="OnFail"/> names it, or it directly follows another
    /// such stage. A run without a failure skips it.
    /// </summary>
    [JsonPropertyName("only_on_fail")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool OnlyOnFail { get; init; }

    /// <summary>The closed values this step can report in its receipt's <c>result</c>. Each has its own route.</summary>
    [JsonPropertyName("result")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Result { get; init; }

    /// <summary>Where the run goes for each result, choice or reserved key (<see cref="CatalogRouteKeys"/>).</summary>
    [JsonPropertyName("routes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, CatalogRoute>? Routes { get; init; }

    /// <summary>What a gate offers instead of approve and decline: a choice id and its fixed label.</summary>
    [JsonPropertyName("choices")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Choices { get; init; }

    /// <summary>Runs before every end of the run, after any undo, and never changes how the run ends.</summary>
    [JsonPropertyName("finally")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Finally { get; init; }

    /// <summary>Runs another flow as a child instead of a step of its own.</summary>
    [JsonPropertyName("sub_flow")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogSubFlow? SubFlow { get; init; }

    /// <summary>Repeats the step once per target that an earlier stage listed. For the cell it stays one step.</summary>
    [JsonPropertyName("for_each")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogForEach? ForEach { get; init; }

    /// <summary>The stage is skipped unless every clause holds.</summary>
    [JsonPropertyName("when")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CatalogCondition>? When { get; init; }

    /// <summary>What the step must hand back, as closed values.</summary>
    [JsonPropertyName("output")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogOutput? Output { get; init; }

    /// <summary>Locks one of the flow's hashes, or must match it.</summary>
    [JsonPropertyName("hash")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogHash? Hash { get; init; }

    /// <summary>The hash a gate's answer is given for.</summary>
    [JsonPropertyName("binds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Binds { get; init; }

    /// <summary><c>none</c> on a gate: it waits until a person answers or cancels the run.</summary>
    [JsonPropertyName("timeout")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Timeout { get; init; }

    /// <summary>Of a review: the roles that vote in this one step. The client runs them all and reports the counts.</summary>
    [JsonPropertyName("seats")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Seats { get; init; }

    /// <summary>With <see cref="Seats"/>: <c>majority</c> (more than half of the seats approve) or <c>all</c>.</summary>
    [JsonPropertyName("pass")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Pass { get; init; }

    [JsonPropertyName("max_retries")] public int MaxRetries { get; init; } = CatalogFlowPolicy.DefaultMaxRetries;

    [JsonPropertyName("brief")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogText? Brief { get; init; }

    /// <summary>The stored prompt the step works with. The brief comes after it, with what is specific to this step.</summary>
    [JsonPropertyName("prompt")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogStagePrompt? Prompt { get; init; }

    [JsonPropertyName("output_schema")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputSchema { get; init; }

    [JsonPropertyName("acceptance_checks")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? AcceptanceChecks { get; init; }

    [JsonPropertyName("action_key")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ActionKey { get; init; }

    /// <summary>The one call a bookkeeping stage makes, from the activity catalog's list.</summary>
    [JsonPropertyName("call")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public CatalogCall? Call { get; init; }

    /// <summary>Calls the client makes after the model's turn of a work stage, in order. It stops at the first one that is not done.</summary>
    [JsonPropertyName("after")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CatalogCall>? After { get; init; }

    [JsonPropertyName("timeout_seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? TimeoutSeconds { get; init; }

    /// <summary>Optional pause durations (seconds) for automatic temporary-error retries on this stage; overrides the flow's list.</summary>
    [JsonPropertyName("retry_backoff_seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? RetryBackoffSeconds { get; init; }

    /// <summary>Optional wall-clock retry time limit (seconds, default max(1200, sum)) counted from first failure; overrides the flow's limit.</summary>
    [JsonPropertyName("retry_time_limit_seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RetryTimeLimitSeconds { get; init; }

    /// <summary>Optional flow-level opt-out (<c>false</c> only) forbidding automatic temporary-error retries on this stage.</summary>
    [JsonPropertyName("safe_to_repeat")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? SafeToRepeat { get; init; }

    [JsonIgnore] public bool IsAiStage => Kind is CatalogStageKinds.Work or CatalogStageKinds.ReviewVote;
    [JsonIgnore] public bool IsBookkeeping => Kind == CatalogStageKinds.Bookkeeping;
    [JsonIgnore] public bool IsGate => Kind == CatalogStageKinds.Gate;
    [JsonIgnore] public List<string>? Reads => SubFlow is null ? ReadsStages : SubFlow.ReadsStages;
    [JsonIgnore] public bool RequiresApproval => IsGate || !string.IsNullOrWhiteSpace(HumanApprovalAction);
}

/// <summary>
/// Declarative specification of a catalog flow, carried in a workflow definition's
/// <c>customProperties["tamma:catalogSpec"]</c> or on <see cref="InitCatalogFlow.SpecJson"/>.
/// Editable directly in Elsa Studio without C# changes.
/// </summary>
public sealed record CatalogFlowSpec
{
    [JsonPropertyName("workflow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? WorkflowId { get; init; }

    [JsonPropertyName("max_steps")] public int MaxSteps { get; init; } = CatalogFlowPolicy.DefaultMaxSteps;

    /// <summary>Null means the default. A version with routes uses <see cref="Loops"/> instead.</summary>
    [JsonPropertyName("max_revise_rounds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxReviseRounds { get; init; }

    /// <summary>Named counters for the routes that name them.</summary>
    [JsonPropertyName("loops")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, CatalogLoop>? Loops { get; init; }

    /// <summary>The ways the run can end, each <c>complete</c> or <c>escalate</c>. <c>completed</c> always exists.</summary>
    [JsonPropertyName("outcomes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? Outcomes { get; init; }

    /// <summary>The closed values a client gives when it starts the run.</summary>
    [JsonPropertyName("inputs")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, CatalogInput>? Inputs { get; init; }

    /// <summary>The names of the hashes that stages lock and match.</summary>
    [JsonPropertyName("hashes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Hashes { get; init; }

    /// <summary>Optional pause durations (seconds) for automatic temporary-error retries; defaults to [10, 30, 60, 180, 300].</summary>
    [JsonPropertyName("retry_backoff_seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<int>? RetryBackoffSeconds { get; init; }

    /// <summary>Optional wall-clock retry time limit (seconds, default 1200) counted from first failure.</summary>
    [JsonPropertyName("retry_time_limit_seconds")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RetryTimeLimitSeconds { get; init; }

    [JsonPropertyName("stages")] public required List<CatalogStageSpec> Stages { get; init; }

    /// <summary>True when the version uses any routing field, and so follows the routing rules.</summary>
    [JsonIgnore]
    public bool UsesRoutes => Loops is not null || Outcomes is not null || Inputs is not null || Hashes is not null
        || Stages.Any(s => s.Routes is not null || s.Result is not null || s.Choices is not null || s.Finally
            || s.When is not null || s.Output is not null || s.Hash is not null || s.Binds is not null || s.Timeout is not null
            || s.Call is not null || s.After is not null || s.Brief?.Template is not null || s.HumanApprovalQuestion?.Template is not null || s.QuestionsFrom is not null
            || s.Seats is not null || s.Pass is not null);
}

/// <summary>
/// Persisted state of a declarative catalog flow run. Holds only the declarative spec, stage
/// index, counters, and closed outcome codes — never raw issue text, source code, or free-text
/// notes.
/// </summary>
public sealed record CatalogFlowState
{
    public required string WorkflowId { get; init; }
    public required CatalogFlowSpec Spec { get; init; }
    public string ProtocolVersion { get; init; } = BrainCellProtocolVersion.V3;

    /// <summary>1 for a run a client started, 2 for its child, 3 for the child's child.</summary>
    public int Depth { get; init; } = 1;

    public int StageIndex { get; init; }
    public int Steps { get; init; }
    public int ReviseRounds { get; init; }
    public int WaitSeq { get; init; }
    public bool CurrentStageApproved { get; init; }

    /// <summary>Stages that have returned a result, each once. A revision can skip stages, so the position alone does not tell.</summary>
    public List<string> StagesWithResult { get; init; } = new();

    /// <summary>The stage whose failure sent the run to its undo stages; null while nothing failed.</summary>
    public string? FailedStageId { get; init; }
    public string? FailedReasonCode { get; init; }

    public Dictionary<string, int> Attempts { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The questions (<c>stage:key</c>) the Orchestrator went past with <c>retry</c> at a stage without retries: once each, until
    /// a step succeeds and the run goes on. Null while there is none.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? AutomaticRetries { get; init; }

    /// <summary>What the <c>for_each</c> stages reported. Null while none has.</summary>
    public CatalogTargetState? Targets { get; init; }

    /// <summary>The stages with an <c>after</c> call that changed something, or may have. Null while there is none.</summary>
    public List<string>? CalledStages { get; init; }

    /// <summary>A person refused a push, a pull request or a merge, here or in a child. The run can only end as not delivered.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DeliveryRefused { get; init; }

    // Set only by versions that use routes.

    /// <summary>How often each named loop was taken.</summary>
    public Dictionary<string, int>? LoopCounts { get; init; }
    public CatalogPendingAsk? PendingAsk { get; init; }
    public CatalogPendingEnd? PendingEnd { get; init; }

    /// <summary>The first undo stage that failed, when the flow goes on undoing after it.</summary>
    public string? UndoFailedStageId { get; init; }
    public string? UndoFailedReasonCode { get; init; }

    /// <summary>The stages where a person's choice accepted open findings (<see cref="CatalogRoute.AcceptsOpenFindings"/>), each once, the first first. Null while there is none.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? AcceptedOpenFindings { get; init; }

    /// <summary>The closed value of each flow input.</summary>
    public Dictionary<string, string>? Inputs { get; init; }

    /// <summary>The latest result of each stage that has one now.</summary>
    public Dictionary<string, string>? Results { get; init; }

    /// <summary>Stages the run passed over the last time it came to them.</summary>
    public List<string>? SkippedStages { get; init; }

    /// <summary>The locked hash of each name.</summary>
    public Dictionary<string, string>? Hashes { get; init; }

    /// <summary>The stage that locked each hash.</summary>
    public Dictionary<string, string>? LockedBy { get; init; }

    /// <summary>The answers for hashes that are still locked with the same value, the latest last.</summary>
    public List<CatalogBoundAnswer>? BoundAnswers { get; init; }

    /// <summary>The flows it may start again without harm: neither they nor what they start changes something each time. A flow that is not here counts as one that does.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? RepeatableFlows { get; init; }

    /// <summary>Closed check names (<c>build</c>, <c>lint</c>, <c>typecheck</c>) that the last verify step reported absent on this project. Never stored as passed; replaced by a later verify.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? ChecksAbsent { get; init; }

    /// <summary>What this one transition skipped, for the audit trail. Not saved.</summary>
    [JsonIgnore] public IReadOnlyList<string> JustSkipped { get; init; } = Array.Empty<string>();

    /// <summary>The counts this one receipt reported, for the event at the end of the run. Not saved here.</summary>
    [JsonIgnore] public CatalogStageCounts? JustReported { get; init; }

    /// <summary>True on the one transition where <see cref="CatalogFlowPolicy.Advance"/> accepted a succeeded step receipt after every check (role, proof, hash, output, votes). Not saved.</summary>
    [JsonIgnore] public bool StageAccepted { get; init; }

    /// <summary>Non-null once the run reached a terminal state (<c>complete</c> | <c>not_delivered</c> | <c>escalate</c> | <c>halt</c>).</summary>
    public string? TerminalKind { get; init; }
    public string? TerminalStageId { get; init; }
    public string? ReasonCode { get; init; }
    public string? Message { get; init; }

    /// <summary>The declared outcome the run ended with, when a route named one.</summary>
    public string? EndOutcome { get; init; }

    /// <summary>The flow to offer after a run that completed, when its route named one.</summary>
    public string? EndNextFlow { get; init; }

    [JsonIgnore] public bool IsTerminal => TerminalKind is not null;

    [JsonIgnore]
    public CatalogStageSpec? CurrentStage
        => !IsTerminal && StageIndex >= 0 && StageIndex < Spec.Stages.Count ? Spec.Stages[StageIndex] : null;

    [JsonIgnore]
    public string CurrentStageId
        => TerminalStageId ?? CurrentStage?.StageId ?? "done";
}

/// <summary>Approval prompt details produced for a stage requiring human sign-off.</summary>
public sealed record CatalogApprovalWait(
    string WaitId,
    string StageId,
    string ActionKey,
    string Question,
    string OptionsJson,
    int TimeoutSeconds,
    string Purpose,
    string WaitKind = "action_approval",
    string ReasonCode = "human_approval_required",
    string Answers = CatalogAnswerRules.PersonOnly,
    HashBinding? Binds = null,
    CatalogWaitText? Text = null);

/// <summary>Whose answer a wait takes. Saved with the wait, so nothing has to guess it from the choices.</summary>
public static class CatalogAnswerRules
{
    /// <summary>
    /// Only an explicit person: approvals, asks, a gate's own choices, and any wait without a rule. A wait saved before
    /// engine 20 may have another rule for an approval (<c>plain_approval</c>, <c>unrouted</c>); it counts as this one.
    /// </summary>
    public const string PersonOnly = "person_only";
    /// <summary>An ask the client's Orchestrator may answer too, but only with an option marked for it.</summary>
    public const string Orchestrator = "orchestrator";

    /// <summary>Workflow property holding the <see cref="CatalogAnswerRule"/> of the current wait.</summary>
    public const string Property = "Tamma:BrainCell:CatalogAnswerRule";

    /// <summary>Who may give this answer, with or without a deadline. A missing <paramref name="by"/> is not a person, and <c>abort</c> is always the person's.</summary>
    public static bool Allows(string? rule, AnsweredBy? by, string choice, bool marked = false)
        => by == AnsweredBy.User || (rule == Orchestrator && by == AnsweredBy.Auto && marked && !AutomaticAnswers.IsAbort(choice));

    /// <summary>The rule saved for this wait. One saved for another wait does not count.</summary>
    public static string? For(string? savedJson, string? waitId) => Read(savedJson, waitId)?.Rule;

    /// <summary>The hash this wait's answer is given for, if any.</summary>
    public static HashBinding? BindingFor(string? savedJson, string? waitId) => Read(savedJson, waitId)?.Binds;

    /// <summary>What this wait shows that only the client has, if anything.</summary>
    public static CatalogWaitText? TextFor(string? savedJson, string? waitId) => Read(savedJson, waitId)?.Text;

    private static CatalogAnswerRule? Read(string? savedJson, string? waitId)
        => savedJson is not null && JsonSerializer.Deserialize<CatalogAnswerRule>(savedJson) is { } saved && saved.WaitId == waitId ? saved : null;
}

public sealed record CatalogAnswerRule(
    string WaitId, string Rule, [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] HashBinding? Binds = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] CatalogWaitText? Text = null);

/// <summary>
/// Pure, deterministic execution engine for declarative catalog flows (Epic D15 Waves 2–6).
///
/// <para>Any flow in <c>Tam-ma/flows/brain/&lt;id&gt;/1.0.0.json</c> using the four catalog
/// activities (<see cref="InitCatalogFlow"/>, <see cref="PrepareCatalogStep"/>,
/// <see cref="AdvanceCatalogFlow"/>, <see cref="FinishCatalogFlow"/>) declares its ordered stages
/// in <c>customProperties["tamma:catalogSpec"]</c> (or on <see cref="InitCatalogFlow.SpecJson"/>).
/// This policy emits canonical <see cref="InternalStep"/> directives, validates receipts
/// (<c>executed_role</c>, <c>review_approved</c>, proof fields, zero free-text leakage), enforces
/// human approval gates, bounds retries and revise loops, and produces clean terminal directives.</para>
/// </summary>
public static partial class CatalogFlowPolicy
{
    public const int DefaultMaxSteps = 60;
    public const int MaxStepBudget = 500;
    public const int DefaultMaxReviseRounds = 3;
    public const int MaxReviseRounds = 10;
    public const int DefaultMaxRetries = 2;
    public const int MaxStageRetries = 10;
    public const int MaxStages = 64;
    public const int MaxReadsStages = 8;

    /// <summary>The run failed and every undo stage it went through succeeded.</summary>
    public const string ReasonFailedAndUndone = "failed_and_undone";
    /// <summary>The run failed and so did its undo.</summary>
    public const string ReasonUndoFailed = "undo_failed";

    public const string ReviewVoteOutputSchema = "review_vote";
    public const string ChoiceApprove = "approve";
    public const string ChoiceDecline = "decline";
    public const string ApprovalOptionsJson =
        "[{\"id\":\"approve\",\"label\":\"Approve\"},{\"id\":\"decline\",\"label\":\"Decline\"}]";
    private static readonly IReadOnlyDictionary<string, string> s_approveOrDecline =
        new Dictionary<string, string> { [ChoiceApprove] = "Approve", [ChoiceDecline] = "Decline" };

    private static readonly IReadOnlyList<string> s_defaultAiTools = new[] { "read", "grep", "glob" };

    public static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web)
    {
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    // ── Spec parsing & validation ───────────────────────────────────────

    /// <summary>Extracts a JSON string from a workflow custom property or activity input value.</summary>
    public static string? ExtractSpecJson(object? raw) => raw switch
    {
        null => null,
        string s when !string.IsNullOrWhiteSpace(s) => s,
        JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
        JsonElement { ValueKind: JsonValueKind.Object } e => e.GetRawText(),
        JsonNode node => node.ToJsonString(),
        _ => JsonSerializer.Serialize(raw),
    };

    /// <summary>Validates a declarative spec JSON string; returns an empty list when valid.</summary>
    public static IReadOnlyList<string> ValidateSpec(string? specJson)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(specJson))
        {
            errors.Add("catalog spec is empty");
            return errors;
        }

        CatalogFlowSpec? spec;
        try
        {
            JsonNames.RequireUnique(specJson);
            spec = JsonSerializer.Deserialize<CatalogFlowSpec>(specJson);
        }
        catch (JsonException ex)
        {
            errors.Add($"catalog spec JSON is invalid: {UnreadableStage(specJson)}{ex.Message}");
            return errors;
        }

        if (spec is null)
        {
            errors.Add("catalog spec deserialized to null");
            return errors;
        }
        if (spec.Stages is null || spec.Stages.Count == 0)
        {
            errors.Add("catalog spec must define at least one stage");
            return errors;
        }
        if (spec.Stages.Count > MaxStages)
            errors.Add($"catalog spec exceeds maximum stage count ({MaxStages})");

        errors.AddRange(RetryBackoffSchedule.Validate(spec.RetryBackoffSeconds, "retry_backoff_seconds", spec.RetryTimeLimitSeconds, "retry_time_limit_seconds"));

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var stage in spec.Stages)
        {
            errors.AddRange(RetryBackoffSchedule.Validate(stage.RetryBackoffSeconds, $"stage '{stage.StageId}': retry_backoff_seconds",
                stage.RetryTimeLimitSeconds, $"stage '{stage.StageId}': retry_time_limit_seconds"));
            if (string.IsNullOrWhiteSpace(stage.StageId))
                errors.Add("stage_id is required");
            else if (SanitizeIdentifier(stage.StageId) != stage.StageId)
                errors.Add("a stage_id has only ASCII letters, digits and . _ - :, at most 64");
            else if (!ids.Add(stage.StageId))
                errors.Add($"duplicate stage_id '{stage.StageId}'");

            if (string.IsNullOrWhiteSpace(stage.Title))
                errors.Add($"stage '{stage.StageId}': title is required");

            if (!BrainCellFlowRegistry.IsCanonicalRole(stage.Role))
                errors.Add($"stage '{stage.StageId}': role '{stage.Role}' is not one of the 15 canonical roles");

            if (!CatalogStageKinds.IsValid(stage.Kind))
                errors.Add($"stage '{stage.StageId}': invalid kind '{stage.Kind}'");

            if (!CatalogProofKinds.IsValid(stage.ProofKind))
                errors.Add($"stage '{stage.StageId}': invalid proof_kind '{stage.ProofKind}'");

            if (stage.RecommendedTier is not null && !TryParseTier(stage.RecommendedTier, out _))
                errors.Add($"stage '{stage.StageId}': invalid recommended_tier '{stage.RecommendedTier}'");
        }

        foreach (var stage in spec.Stages)
        {
            if (!string.IsNullOrWhiteSpace(stage.OnReviseStage) && !ids.Contains(stage.OnReviseStage))
                errors.Add($"stage '{stage.StageId}': on_revise_stage '{stage.OnReviseStage}' does not match any stage_id");
        }

        ValidateRawTexts(specJson, errors);
        ValidateNobodyChoosesOnFail(specJson, errors);
        ValidateSubFlows(spec.Stages, errors);
        ValidateForEach(spec.Stages, errors);
        ValidateSeats(spec.Stages, errors);
        ValidatePrompts(spec.Stages, errors);
        ValidateReadOnly(spec.Stages, specJson, errors);
        ValidateSafeToRepeat(spec.Stages, specJson, errors);
        if (spec.UsesRoutes)
        {
            ValidateRoutes(spec, specJson, errors);
        }
        else
        {
            ValidateOnFail(spec.Stages, errors);
            ValidateReadsStages(spec, errors);
        }
        if (errors.Count == 0) ValidateTargetsAreListed(spec, errors);
        return errors;
    }

    /// <summary>The engine version a spec needs (<see cref="BrainEngine.SpecFieldsIntroduced"/>); 1 when it cannot be read.</summary>
    public static int RequiredEngine(string? specJson)
        => Math.Max(EngineOfFields(specJson), RevisesADelivery(specJson) ? BrainEngine.SpecFieldsIntroduced[BrainEngine.SpecReviseDelivery] : 1);

    /// <summary>The same for the fields alone. It does not look at the routes, so the checker can use it.</summary>
    private static int EngineOfFields(string? specJson)
    {
        if (string.IsNullOrWhiteSpace(specJson)) return 1;
        try
        {
            var spec = JsonSerializer.Deserialize<CatalogFlowSpec>(specJson);
            var stages = spec?.Stages;
            var needed = 1;
            if (spec?.Loops is not null) Need(BrainEngine.SpecLoops);
            if (spec?.Outcomes is not null) Need(BrainEngine.SpecOutcomes);
            if (spec?.Inputs is not null) Need(BrainEngine.SpecInputs);
            if (spec?.Hashes is not null) Need(BrainEngine.SpecHashes);
            if (spec?.RetryBackoffSeconds is not null) Need(BrainEngine.SpecRetryBackoff);
            if (spec?.RetryTimeLimitSeconds is not null) Need(BrainEngine.SpecRetryTimeLimit);
            if (spec?.Loops?.Values.Any(l => l is { Max: null }) == true) Need(BrainEngine.SpecLoopWithoutMax);
            foreach (var stage in stages ?? new List<CatalogStageSpec>())
            {
                if (stage?.RetryBackoffSeconds is not null) Need(BrainEngine.SpecRetryBackoff);
                if (stage?.RetryTimeLimitSeconds is not null) Need(BrainEngine.SpecRetryTimeLimit);
                if (stage?.SafeToRepeat is not null) Need(BrainEngine.SpecSafeToRepeat);
                if (stage?.ReadsStages is not null) Need(BrainEngine.SpecReadsStages);
                if (stage?.OnFail is not null) Need(BrainEngine.SpecOnFail);
                if (stage?.OnlyOnFail == true) Need(BrainEngine.SpecOnlyOnFail);
                if (stage?.Result is not null) Need(BrainEngine.SpecResult);
                if (stage?.Routes is not null) Need(BrainEngine.SpecRoutes);
                if (stage?.Choices is not null) Need(BrainEngine.SpecChoices);
                if (stage?.Finally == true) Need(BrainEngine.SpecFinally);
                if (stage?.SubFlow is not null) Need(BrainEngine.SpecSubFlow);
                if (stage?.ForEach is not null) Need(BrainEngine.SpecForEach);
                if (stage is not null && RunsFlowPerTarget(stage)) Need(BrainEngine.SpecForEachFlow);
                if (stage?.When is not null) Need(BrainEngine.SpecWhen);
                if (stage?.Output is not null) Need(BrainEngine.SpecOutput);
                if (stage?.Output?.RepairTurns is not null) Need(BrainEngine.SpecRepairTurns);
                if (stage?.Hash is not null) Need(BrainEngine.SpecHash);
                if (stage?.Binds is not null) Need(BrainEngine.SpecBinds);
                if (stage?.Timeout is not null) Need(BrainEngine.SpecTimeout);
                if (stage?.Routes?.Values.Any(HasOpenEndedAsk) == true) Need(BrainEngine.SpecAskTimeout);
                if (stage?.Routes?.Values.Any(HasOrchestratorAsk) == true) Need(BrainEngine.SpecAskAnswers);
                if (stage?.Call is not null) Need(BrainEngine.SpecCall);
                if (stage?.After is not null) Need(BrainEngine.SpecAfter);
                if (stage is not null) needed = CallsOf(stage).Select(c => Math.Max(c.Known?.SinceEngine ?? 1, c.RunsLocalFlow?.SinceEngine ?? 1)).Append(needed).Max();
                if (stage?.Brief?.Template is not null) Need(BrainEngine.SpecBriefFill);
                if (stage?.HumanApprovalQuestion?.Template is not null) Need(BrainEngine.SpecQuestionFill);
                if (stage?.QuestionsFrom is not null) Need(BrainEngine.SpecQuestionsFrom);
                if (stage?.Routes?.Values.Any(HasQuestions) == true) Need(BrainEngine.SpecAskQuestionsFrom);
                if (stage?.Seats is not null) Need(BrainEngine.SpecSeats);
                if (stage?.Pass is not null) Need(BrainEngine.SpecPass);
                if (stage?.Prompt is not null) Need(BrainEngine.SpecPrompt);
                if (stage?.ReadOnly is not null) Need(BrainEngine.SpecReadOnly);
                if (stage?.Routes?.Values.SelectMany(NextFlowsIn).Any() == true) Need(BrainEngine.SpecNextFlow);
                if (stage?.Routes?.ContainsKey(CatalogRouteKeys.NothingToDo) == true && TakesNothingToDo(stage)) Need(BrainEngine.SpecNothingToDo);
                if (stage?.Routes?.Values.Any(HasAcceptsOpenFindings) == true) Need(BrainEngine.SpecAcceptsOpenFindings);
            }
            return needed;

            void Need(string field) => needed = Math.Max(needed, BrainEngine.SpecFieldsIntroduced[field]);
        }
        catch (JsonException)
        {
            return 1;
        }
    }

    /// <summary>An <c>on_fail</c> is read without the fields it does not know, but this one would seem to record a person's choice.</summary>
    private static void ValidateNobodyChoosesOnFail(string specJson, List<string> errors)
    {
        using var doc = JsonDocument.Parse(specJson);
        foreach (var stage in doc.RootElement.GetProperty("stages").EnumerateArray())
            if (stage.TryGetProperty("on_fail", out var onFail) && onFail.ValueKind == JsonValueKind.Object && onFail.TryGetProperty("accepts_open_findings", out _))
                errors.Add($"stage '{stage.GetProperty("stage_id").GetString()}': on_fail: {OnlyAPersonAccepts}");
    }

    private static void ValidateOnFail(List<CatalogStageSpec> stages, List<string> errors)
    {
        var targets = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            if (stage.OnFail is { } onFail)
            {
                var target = IndexOf(stages, onFail.Goto);
                if (stage.OnlyOnFail)
                    errors.Add($"stage '{stage.StageId}': an only_on_fail stage cannot have on_fail; a failed undo stops the run");
                else if (target < 0)
                    errors.Add($"stage '{stage.StageId}': on_fail.goto does not match any stage_id");
                else if (target <= i)
                    errors.Add($"stage '{stage.StageId}': on_fail.goto must name a later stage");
                else if (!stages[target].OnlyOnFail)
                    errors.Add($"stage '{stage.StageId}': on_fail.goto must name a stage with only_on_fail");
                else
                    targets.Add(stages[target].StageId);
            }

            var revise = IndexOf(stages, stage.OnReviseStage);
            if (revise >= 0 && stages[revise].OnlyOnFail != stage.OnlyOnFail)
                errors.Add($"stage '{stage.StageId}': on_revise_stage cannot cross between normal and only_on_fail stages");
            // Going back over it would run the child a second time without anyone asking for it.
            if (revise >= 0 && stages.Skip(revise).Take(i - revise).Any(s => s.SubFlow is not null))
                errors.Add($"stage '{stage.StageId}': on_revise_stage cannot go back over a stage with sub_flow");
            // The stage itself counts too: its own revision would run it again.
            if (revise >= 0 && stages.Skip(revise).Take(i - revise + 1).Any(RepeatsChanges))
                errors.Add($"stage '{stage.StageId}': on_revise_stage cannot go back over a stage with for_each that changes something");
        }

        for (var i = 0; i < stages.Count; i++)
        {
            if (!stages[i].OnlyOnFail) continue;
            var first = i;
            while (first > 0 && stages[first - 1].OnlyOnFail && !targets.Contains(stages[first].StageId)) first--;
            if (!targets.Contains(stages[first].StageId))
                errors.Add($"stage '{stages[i].StageId}': only_on_fail, but no on_fail leads to it");
        }

        if (stages.Count > 0 && stages.All(s => s.OnlyOnFail))
            errors.Add("catalog spec needs at least one stage without only_on_fail");
    }

    /// <summary>True when only undo stages lie between the two: a run ends after the undo block it entered.</summary>
    private static bool SameUndoBlock(List<CatalogStageSpec> stages, int a, int b)
        => stages.Skip(Math.Min(a, b)).Take(Math.Abs(a - b) + 1).All(s => s.OnlyOnFail || s.Finally);

    private static int IndexOf(List<CatalogStageSpec> stages, string? stageId)
        => string.IsNullOrWhiteSpace(stageId)
            ? -1
            : stages.FindIndex(s => string.Equals(s.StageId, stageId, StringComparison.Ordinal));

    private static void ValidateReadsStages(CatalogFlowSpec spec, List<string> errors, Func<int, int, bool>? canRunBefore = null)
    {
        canRunBefore ??= (from, to) => CanRunBefore(spec, from, to);
        var stages = spec.Stages;
        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            if (stage.Reads is not { Count: > 0 } reads) continue;

            if (!stage.IsAiStage && stage.SubFlow is null && stage.Call is null && !AsksLocalText(stage))
                errors.Add($"stage '{stage.StageId}': reads_stages is only allowed on work and review_vote stages, a stage with call, and a gate that shows a filled text or questions");
            if (reads.Count > MaxReadsStages)
            {
                errors.Add($"stage '{stage.StageId}': reads_stages names more than {MaxReadsStages} stages");
                continue;
            }

            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var read in reads)
            {
                // The names reach the client: ids only, and a malformed one is not repeated here.
                if (read is null || SanitizeIdentifier(read) != read)
                {
                    errors.Add($"stage '{stage.StageId}': reads_stages holds a value that is not a stage id (ASCII letters, digits, . _ - :, at most 64)");
                    continue;
                }
                if (!seen.Add(read))
                {
                    errors.Add($"stage '{stage.StageId}': reads_stages repeats '{read}'");
                    continue;
                }

                var readIndex = stages.FindIndex(s => string.Equals(s.StageId, read, StringComparison.Ordinal));
                if (readIndex < 0)
                    errors.Add($"stage '{stage.StageId}': reads_stages '{read}' does not match any stage_id");
                else if (readIndex == i)
                    errors.Add($"stage '{stage.StageId}': reads_stages must not name the stage itself");
                else if (stages[readIndex] is { IsGate: true, QuestionsFrom: null })
                    errors.Add($"stage '{stage.StageId}': reads_stages '{read}' is a gate, which has no output");
                else if (stages[readIndex].OnlyOnFail && !stage.OnlyOnFail && !stage.Finally)
                    errors.Add($"stage '{stage.StageId}': reads_stages '{read}' runs only after a failure");
                else if (stages[readIndex].OnlyOnFail && !stage.Finally && !SameUndoBlock(stages, readIndex, i))
                    errors.Add($"stage '{stage.StageId}': reads_stages '{read}' belongs to another undo");
                else if (stages[readIndex].Finally && !(stage.Finally && readIndex < i))
                    errors.Add($"stage '{stage.StageId}': reads_stages '{read}' runs only at the end");
                else if (!canRunBefore(readIndex, i))
                    errors.Add($"stage '{stage.StageId}': reads_stages '{read}' always runs later");
            }
        }
    }

    /// <summary>
    /// True when the run can reach stage <paramref name="to"/> after stage <paramref name="from"/>,
    /// within the revise budget. Stages run in order; any stage but a gate can send the run to its
    /// <c>on_revise_stage</c>, which costs one round.
    /// </summary>
    private static bool CanRunBefore(CatalogFlowSpec spec, int from, int to)
    {
        var earliest = from;
        var budget = Math.Clamp(spec.MaxReviseRounds ?? DefaultMaxReviseRounds, 0, MaxReviseRounds);
        for (var round = 0; earliest > to && round < budget; round++)
        {
            var next = earliest;
            for (var i = earliest; i < spec.Stages.Count; i++)
            {
                if (spec.Stages[i].IsGate || string.IsNullOrWhiteSpace(spec.Stages[i].OnReviseStage)) continue;
                var target = spec.Stages.FindIndex(s => string.Equals(s.StageId, spec.Stages[i].OnReviseStage, StringComparison.Ordinal));
                if (target >= 0) next = Math.Min(next, target);
            }
            if (next == earliest) return false;
            earliest = next;
        }
        return earliest <= to;
    }

    public static CatalogFlowSpec ParseSpec(string specJson)
    {
        var errors = ValidateSpec(specJson);
        if (errors.Count > 0)
            throw new FormatException("Invalid catalog flow spec: " + string.Join("; ", errors));
        var parsed = JsonSerializer.Deserialize<CatalogFlowSpec>(specJson)!;
        return parsed with
        {
            MaxSteps = Math.Clamp(parsed.MaxSteps <= 0 ? DefaultMaxSteps : parsed.MaxSteps, 1, MaxStepBudget),
            MaxReviseRounds = parsed.UsesRoutes ? null : Math.Clamp(parsed.MaxReviseRounds ?? DefaultMaxReviseRounds, 0, MaxReviseRounds),
            Stages = parsed.Stages.Select(s => s with
            {
                MaxRetries = Math.Clamp(s.MaxRetries, 0, MaxStageRetries),
            }).ToList(),
        };
    }

    /// <summary>Extracts a <see cref="CatalogFlowSpec"/> from a <see cref="BrainFlowFile"/>, if it declares one.</summary>
    public static CatalogFlowSpec? TryParseSpecFromFlow(BrainFlowFile flow)
    {
        if (!string.IsNullOrWhiteSpace(flow.CatalogSpecJson))
        {
            try { return ParseSpec(flow.CatalogSpecJson); }
            catch (FormatException) { return null; }
        }

        // Also check InitCatalogFlow activity's specJson literal input.
        try
        {
            var root = JsonNode.Parse(flow.Json)?["root"];
            var specLiteral = FindInitSpecLiteral(root);
            return string.IsNullOrWhiteSpace(specLiteral) ? null : ParseSpec(specLiteral);
        }
        catch (Exception ex) when (ex is JsonException or FormatException)
        {
            return null;
        }
    }

    /// <summary>
    /// The spec a run of <paramref name="flow"/> uses: the one written on its init activity, else the
    /// workflow's. Null when it has none, or one that is not valid.
    /// </summary>
    public static CatalogFlowSpec? EffectiveSpecOf(BrainFlowFile flow)
    {
        var literal = FindInitSpecLiteral(JsonNode.Parse(flow.Json)?["root"]);
        try { return (literal ?? flow.CatalogSpecJson) is { } json && !string.IsNullOrWhiteSpace(json) ? ParseSpec(json) : null; }
        catch (FormatException) { return null; }
    }

    private static string? FindInitSpecLiteral(JsonNode? node)
    {
        switch (node)
        {
            case JsonObject o:
                if (o["type"] is JsonValue t && t.TryGetValue<string>(out var type)
                    && type == CatalogFlowActivities.InitTypeName
                    && o["specJson"] is JsonObject input
                    && input["expression"] is JsonObject expr
                    && expr["type"]?.GetValue<string>() == "Literal"
                    && expr["value"] is JsonValue val && val.TryGetValue<string>(out var s)
                    && !string.IsNullOrWhiteSpace(s))
                {
                    return s;
                }
                foreach (var (_, child) in o)
                    if (FindInitSpecLiteral(child) is { } found) return found;
                return null;
            case JsonArray a:
                foreach (var child in a)
                    if (FindInitSpecLiteral(child) is { } found) return found;
                return null;
            default:
                return null;
        }
    }

    // ── Initialization & privacy redaction ──────────────────────────────

    /// <summary>Redacted issue placeholder so raw user text never enters cell storage for catalog runs.</summary>
    public static string SafeIssueJson() => BrainCellWire.Serialize(new IssueContext
    {
        Title = "Catalog flow run",
        Labels = new List<string>(),
    });

    /// <summary>
    /// Projects a client <see cref="StepReceipt"/> onto closed/structured fields only: preserves
    /// status, <c>executed_role</c>, <c>review_approved</c>, <c>tests_passed</c>,
    /// <c>lint_passed</c>, <c>action_outcome</c>, <c>action_key</c>, and document hashes (with
    /// empty summaries). Strips all free-text fields (<c>notes</c>, <c>document.summary</c>, etc.)
    /// so zero free text leaks into workflow state.
    /// </summary>
    public static string ReceiptJsonFor(StepReceipt receipt)
    {
        var docs = receipt.Documents?
            .Where(d => !string.IsNullOrWhiteSpace(d.Sha256) && d.ByteLen > 0)
            .Select(d => new DocumentSummary
            {
                Kind = d.Kind,
                Sha256 = d.Sha256,
                ByteLen = d.ByteLen,
                Summary = string.Empty,
            })
            .ToList() ?? new List<DocumentSummary>();

        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = receipt.Status,
            Documents = docs,
            TestsPassed = receipt.TestsPassed,
            LintPassed = receipt.LintPassed,
            ChecksAbsent = DesktopChecksAbsent.Normalize(receipt.ChecksAbsent),
            ReviewApproved = receipt.ReviewApproved,
            ActionOutcome = receipt.ActionOutcome,
            ActionKey = SanitizeIdentifier(receipt.ActionKey),
            ExecutedRole = receipt.ExecutedRole,
            Result = CatalogIds.IsValid(receipt.Result) ? receipt.Result : null,
            Report = receipt.Report is { } report && CatalogReport.IsWellFormed(report) ? report : null,
            Hashes = receipt.Hashes is { } hashes && AreWellFormedHashes(hashes) ? hashes : null,
            Items = receipt.Items is { } items && CatalogTargets.AreValid(items, CatalogForEach.MaxTargets) ? items : null,
            Targets = receipt.Targets is >= 0 and <= CatalogReport.MaxCount ? receipt.Targets : null,
            Calls = receipt.Calls is { } calls && CatalogCalls.AreWellFormed(calls) ? calls : null,
            Votes = receipt.Votes is { } votes && votes.Fits(MaxSeats) ? votes : null,
            ReasonCode = CatalogFillReasons.IsKnown(receipt.ReasonCode) || receipt.ReasonCode == ReasonPromptInvalid ? receipt.ReasonCode : null,
        });
    }

    public static CatalogFlowState Initial(
        string workflowId,
        string specJson,
        string? protocolVersion = null,
        int? maxStepsOverride = null,
        int? maxReviseRoundsOverride = null,
        int depth = 1,
        IReadOnlyDictionary<string, string>? inputs = null)
    {
        var spec = ParseSpec(specJson);
        // A child is given every fixed input of its stage; only the ones its spec declares are conditions.
        var given = spec.Inputs is { } declared ? inputs?.Where(i => declared.ContainsKey(i.Key)).ToDictionary(i => i.Key, i => i.Value) : null;
        if (InputsProblem(spec, given) is { } problem) throw new FormatException($"The flow's inputs are not complete: {problem}");
        var maxSteps = maxStepsOverride is > 0
            ? Math.Clamp(maxStepsOverride.Value, 1, MaxStepBudget)
            : spec.MaxSteps;
        var maxRevise = !spec.UsesRoutes && maxReviseRoundsOverride is >= 0
            ? Math.Clamp(maxReviseRoundsOverride.Value, 0, MaxReviseRounds)
            : spec.MaxReviseRounds;

        var state = new CatalogFlowState
        {
            Depth = depth,
            WorkflowId = string.IsNullOrWhiteSpace(workflowId) ? (spec.WorkflowId ?? "catalog-flow") : workflowId,
            Spec = spec with
            {
                WorkflowId = workflowId, MaxSteps = maxSteps, MaxReviseRounds = maxRevise,
                // Only the client maps labels to values.
                Inputs = spec.Inputs?.ToDictionary(i => i.Key, i => i.Value with { FromLabels = null }),
            },
            Inputs = given,
            ProtocolVersion = BrainCellProtocolVersion.Normalize(protocolVersion ?? BrainCellProtocolVersion.V3),
            StageIndex = spec.UsesRoutes ? NextNormal(spec.Stages, -1) : 0,
        };
        return Settled(spec.UsesRoutes ? Arrive(state, state.StageIndex) : state);
    }

    // ── Stage preparation (ExecuteStep / AwaitHuman / Terminal) ─────────

    public static bool IsAwaitingApproval(CatalogFlowState state)
        => state.CurrentStage is { } stage
           && (state.PendingAsk is not null || stage.IsGate || (!string.IsNullOrWhiteSpace(stage.HumanApprovalAction) && !state.CurrentStageApproved));

    public static CatalogApprovalWait? PendingApprovalOf(CatalogFlowState state)
    {
        if (!IsAwaitingApproval(state) || state.CurrentStage is not { } stage) return null;
        var timeout = stage.TimeoutSeconds is > 0
            ? Math.Clamp(stage.TimeoutSeconds.Value, 60, WaitForHumanResponseActivity.MaxTimeoutSeconds)
            : WaitForHumanResponseActivity.DefaultTimeoutSeconds;
        if (state.PendingAsk is { } ask) return AskWaitOf(state, stage, ask, timeout);

        var actionKey = !string.IsNullOrWhiteSpace(stage.HumanApprovalAction)
            ? stage.HumanApprovalAction!
            : stage.StageId;
        var question = !string.IsNullOrWhiteSpace(stage.HumanApprovalQuestion?.Plain)
            ? stage.HumanApprovalQuestion!.Plain!
            : stage.Choices is not null ? $"{stage.Title}: what should happen next?" : $"Approve '{stage.Title}' ({actionKey})?";
        var waitId = $"approve-{stage.StageId}-{state.WaitSeq + 1}";
        return new CatalogApprovalWait(waitId, stage.StageId, actionKey, question,
            stage.Choices is { } choices ? OptionsJsonOf(choices, approves: id => ApprovesTheAction(stage, id), action: stage.HumanApprovalAction)
                : string.IsNullOrWhiteSpace(stage.HumanApprovalAction) ? ApprovalOptionsJson
                : OptionsJsonOf(s_approveOrDecline, approves: id => id == ChoiceApprove, action: stage.HumanApprovalAction),
            stage.Timeout == NoTimeout ? WaitForHumanResponseActivity.NoTimeout : timeout,
            string.IsNullOrWhiteSpace(stage.HumanApprovalAction) ? WaitPurposes.Question : WaitPurposes.Approval,
            Binds: stage.Binds is { } name && KeptHash(state, name) is { } sha256 ? new HashBinding { Name = name, Sha256 = sha256 } : null,
            Text: WaitTextOf(state, stage));
    }

    /// <summary>The wire step, or the request for a child or one per target (<see cref="WaitForDesktopStepActivity.SubFlowJson"/>).</summary>
    public static string? StepJsonFor(CatalogFlowState state)
        => state.IsTerminal || IsAwaitingApproval(state) ? null
            : state.CurrentStage is { } parts && RunsFlowPerTarget(parts) ? PartsJsonFor(state, parts)
            : state.CurrentStage is { SubFlow: { } sub } stage
                ? WaitForDesktopStepActivity.SubFlowJson(
                    new DesktopChildRequest(sub.WorkflowId, stage.Role, SafeIssueJson(), sub.Inputs, ReadsStagesFor(state, stage)), CountsTargets(state, stage))
                : BrainCellWire.Serialize(StepFor(state));

    public static InternalStep StepFor(CatalogFlowState state)
    {
        var stage = state.CurrentStage
            ?? throw new InvalidOperationException("Cannot emit a step for a terminal catalog flow state.");
        if (!BrainCellFlowRegistry.TryParseCanonicalRole(stage.Role, out var role))
            throw new InvalidOperationException($"Stage '{stage.StageId}' has non-canonical role '{stage.Role}'.");

        var tier = ParseTierOrDefault(stage.RecommendedTier, stage.IsBookkeeping ? ModelTier.Fast : ModelTier.Balanced);
        var tools = stage.AllowedTools is { Count: > 0 }
            ? (IReadOnlyList<string>)stage.AllowedTools
            : stage.IsAiStage ? s_defaultAiTools : Array.Empty<string>();

        var calls = new List<ExactCall>();
        if (stage.IsAiStage)
        {
            calls.Add(new ExactCall.ProviderTurn(role, tier, tools, Skill: stage.Skill));
            if (RequiredChecksFor(stage.ProofKind) is { Count: > 0 } checks)
                calls.Add(new ExactCall.VerifyGate(stage.StageId, checks));
        }
        else if (stage.IsBookkeeping && !string.IsNullOrWhiteSpace(stage.ActionKey))
        {
            calls.Add(new ExactCall.TrackerAction(stage.ActionKey!));
        }
        calls.AddRange(CallsOf(stage).Select(c => CatalogCalls.ToWire(c, stage.StageId)));

        var isReviewVote = stage.Kind == CatalogStageKinds.ReviewVote;
        var outputSchema = !string.IsNullOrWhiteSpace(stage.OutputSchema)
            ? stage.OutputSchema
            : isReviewVote ? ReviewVoteOutputSchema : null;

        var brief = BriefOf(stage, state.ReviseRounds);

        return new InternalStep
        {
            StageId = stage.StageId,
            Role = role,
            RecommendedTier = tier,
            Brief = brief,
            BriefFill = stage.Brief?.Template,
            Prompt = InternalStepPrompt.Of(stage.Prompt),
            AfterCalls = stage.After?.Count,
            AcceptanceChecks = stage.AcceptanceChecks?.ToList() ?? new List<string>(),
            ExactCalls = calls,
            // The client does not repeat such a step by itself either.
            MaxRetries = CallsChange(stage) ? (byte)0 : (byte)Math.Clamp(stage.MaxRetries, 0, MaxStageRetries),
            AcceptsActionOutcomes = TakesNothingToDo(stage) ? s_commitOutcomes : null,
            AcceptsChecksAbsent = AcceptsChecksAbsentFor(stage),
            OutputSchema = outputSchema,
            ReviewVote = isReviewVote ? true : null,
            ReadsStages = ReadsStagesFor(state, stage),
            ForEach = stage.ForEach,
            CountTargets = CountsTargets(state, stage),
            Output = stage.Output,
            Hash = StepHashOf(state, stage),
            Seats = stage.Seats?.Select(s => BrainRoles.TryParseWire(s, out var seat) ? seat : throw new InvalidOperationException($"Stage '{stage.StageId}' has a seat with a non-canonical role.")).ToList(),
            Pass = stage.Pass,
            ReadOnly = stage.ReadOnly,
        };
    }

    /// <summary>
    /// The stages to read. One without a result is left out only where the flow allows for that: a
    /// later stage before the run has looped back from it, or anything an undo reads, since the
    /// failure may have come before it. Any other one is still named, so the client sees that an
    /// output is missing and stops a step that changes something. A stage that was skipped after an
    /// earlier turn is left out: the client would hand over the output of that turn.
    /// </summary>
    private static List<string>? ReadsStagesFor(CatalogFlowState state, CatalogStageSpec stage)
    {
        var named = stage.Reads?
            .Where(read => state.StagesWithResult.Contains(read, StringComparer.Ordinal)
                ? !WasSkipped(state, read)
                : (!stage.OnlyOnFail && !stage.Finally && IndexOf(state.Spec.Stages, read) < state.StageIndex))
            .ToList();
        return named is { Count: > 0 } ? named : null;
    }

    // ── Transitions ─────────────────────────────────────────────────────

    /// <summary>Goes past every stage the cell does not hand out. An undo is the last thing the depth limit can lead to.</summary>
    private static CatalogFlowState Settled(CatalogFlowState state)
    {
        while (true)
        {
            var next = PastPartsWithoutAStart(AtDepthLimit(state));
            if (ReferenceEquals(next, state)) return PastEmptyUndos(state);
            state = next;
        }
    }

    /// <param name="by">Who answered (<see cref="DesktopAuthors"/>). Only <see cref="DesktopLoopSettle.ByPerson"/> is a person.</param>
    public static CatalogFlowState ApplyHumanResponse(CatalogFlowState state, bool timedOut, string? choice, string by)
        => Settled(ApplyAnswer(state, timedOut, choice, by));

    private static CatalogFlowState ApplyAnswer(CatalogFlowState state, bool timedOut, string? choice, string by)
    {
        if (state.IsTerminal || state.CurrentStage is not { } stage) return state;

        var bumped = state with { WaitSeq = state.WaitSeq + 1 };
        if (state.Spec.UsesRoutes) return RouteBudget(RouteHumanResponse(bumped, stage, timedOut, choice?.Trim(), by == DesktopLoopSettle.ByPerson, by == DesktopLoopSettle.ByOrchestrator),
            (state.PendingAsk is { } ask ? ask.CanUndo || ask.NeverStarted : stage.IsGate) ? stage : null, state.PendingAsk?.NeverStarted == true);

        // Nobody else approves or declines: the person is asked again.
        if (!timedOut && by != DesktopLoopSettle.ByPerson) return bumped;
        var approved = !timedOut && string.Equals(choice?.Trim(), ChoiceApprove, StringComparison.OrdinalIgnoreCase);
        if (!approved && (state.FailedStageId is not null || (stage.IsGate && stage.OnFail is not null)))
        {
            return Fail(bumped, stage, timedOut ? "wait_expired" : "approval_declined",
                $"Approval at stage '{stage.StageId}' was {(timedOut ? "not answered in time" : "declined")}.");
        }

        if (timedOut)
            return Terminal(bumped, DesktopDirectiveKinds.Halt, "wait_expired", $"Approval gate at '{stage.StageId}' expired.");

        if (approved)
        {
            return stage.IsGate
                ? WithinBudget(AdvanceToNextStage(bumped), stage)
                : bumped with { CurrentStageApproved = true };
        }

        return Terminal(bumped, DesktopDirectiveKinds.NotDelivered, "approval_declined",
            $"Approval declined at stage '{stage.StageId}'.");
    }

    public static CatalogFlowState Advance(
        CatalogFlowState state, string outcome, string? receiptJson, string? lastingErrorReason = null, bool abortedByPerson = false, bool retryAutoRoundUsed = false)
        => abortedByPerson
            ? Settled(AbortCurrentStage(state))
            : Settled(Budgeted(ApplyReceipt(state, outcome, receiptJson, lastingErrorReason, retryAutoRoundUsed), state.CurrentStage));

    private static CatalogFlowState Budgeted(CatalogFlowState state, CatalogStageSpec? last)
        => state.Spec.UsesRoutes ? RouteBudget(state, last) : WithinBudget(state, last);

    /// <summary>
    /// Stops the run before a step it has no budget for, so every step that ran is judged first.
    /// Gates cost nothing, and the budget never cuts an undo short.
    /// </summary>
    private static CatalogFlowState WithinBudget(CatalogFlowState state, CatalogStageSpec? last)
    {
        if (state.IsTerminal || state.FailedStageId is not null || state.Steps < state.Spec.MaxSteps
            || state.CurrentStage is not { IsGate: false })
            return state;

        const string reason = "step_budget_exhausted";
        var message = $"Step budget ({state.Spec.MaxSteps}) exhausted.";
        return last?.OnFail is not null
            ? Fail(state, last, reason, message)
            : Terminal(state, DesktopDirectiveKinds.Halt, reason, message);
    }

    private static CatalogFlowState ApplyReceipt(
        CatalogFlowState state, string outcome, string? receiptJson, string? lastingErrorReason = null, bool retryAutoRoundUsed = false)
    {
        if (state.IsTerminal || state.CurrentStage is not { } stage) return state;

        StepReceipt? receipt = null;
        if (!string.IsNullOrWhiteSpace(receiptJson))
        {
            try { receipt = BrainCellWire.Deserialize<StepReceipt>(receiptJson); }
            catch (JsonException) { receipt = null; }
        }

        if (string.Equals(outcome, WaitForDesktopStepActivity.OutcomeExpired, StringComparison.Ordinal))
        {
            // The client is gone, so nothing more can run. A run in its finally stages has already ended.
            if (state is { PendingEnd: null, DeliveryRefused: true })
            {
                return Close(state with { UndoFailedStageId = state.UndoFailedStageId ?? stage.StageId, UndoFailedReasonCode = state.UndoFailedReasonCode ?? "run_expired" },
                    new CatalogPendingEnd(DesktopDirectiveKinds.NotDelivered, stage.StageId, null, null));
            }
            // A person refused a delivery in a flow this stage started, and the client never got to report it.
            if (stage.SubFlow is not null && WithRefusal(state, stage, receipt) is { } refusedBelow)
                return Close(refusedBelow, new CatalogPendingEnd(DesktopDirectiveKinds.NotDelivered, stage.StageId, null, null));
            // It ends as it would have, but there is no client left to offer the next flow to.
            return state.PendingEnd is { } end
                ? Close(state, end with { NextFlow = null })
                : Terminal(state, DesktopDirectiveKinds.Halt, "run_expired", "Step suspension window expired.");
        }

        var routed = state.Spec.UsesRoutes;
        var nextSteps = state.Steps + 1;
        // What the stage reported last time no longer holds, whatever this receipt says.
        var progressed = NewAttempt(state, stage.StageId) with { Steps = nextSteps, StagesWithResult = routed ? WithResult(state, stage) : state.StagesWithResult };

        var refused = receipt is not null && UnfinishedKey(outcome, receipt) is CatalogRouteKeys.Denied or CatalogRouteKeys.NeedsApproval;
        if (!refused) progressed = WithCount(WithNewList(progressed, stage), stage, receipt?.Targets);

        if (RunsFlowPerTarget(stage)) return ApplyPartResults(state, progressed, stage, receipt);
        if (stage.SubFlow is not null) return ApplyChildResult(progressed, stage, outcome, receipt);

        if (receipt is null)
        {
            if (!string.IsNullOrWhiteSpace(lastingErrorReason))
                return Fail(progressed, stage, lastingErrorReason, $"Stage '{stage.StageId}' failed ({lastingErrorReason}).", personOnly: retryAutoRoundUsed);
            return FailOrRetry(stage.ForEach is not null ? WithTargets(progressed, stage, items: null) : CallsChange(stage) ? WithCalled(progressed, stage) : progressed,
                stage, "invalid_receipt", $"Stage '{stage.StageId}' returned an unreadable receipt.", mayRetry: stage.ForEach is null && !CallsChange(stage));
        }

        // The client fills every text before it starts the step, and filling it again gives the same.
        if (NotFilled(stage, receipt) is { } notFilled)
        {
            var message = $"Stage '{stage.StageId}' did not start: a text could not be filled ({notFilled}).";
            // It returned nothing, so what it did in an earlier attempt, if any, is all there is.
            return RouteBudget(Fail(progressed with { StagesWithResult = state.StagesWithResult }, stage, notFilled, message, canUndo: false), stage, neverStarted: true);
        }

        // Trying again gives the same prompt, so this takes no retry. Earlier work, also of this stage, is still undone.
        if (PromptFailed(stage, receipt))
        {
            var ranBefore = state.StagesWithResult.Count > 0 || state.Attempts.ContainsKey(stage.StageId);
            var failed = Fail(progressed with { StagesWithResult = state.StagesWithResult }, stage, ReasonPromptInvalid,
                $"Stage '{stage.StageId}' did not start: its prompt could not be completed.", canUndo: !routed && ranBefore);
            return routed ? RouteBudget(failed, stage, neverStarted: true) : failed with { StagesWithResult = state.StagesWithResult };
        }

        var targets = stage.ForEach is null ? null : CatalogTargets.CountOf(receipt.Items);
        if (targets is not null)
        {
            if (targets.Reported || !refused) progressed = WithTargets(progressed, stage, receipt.Items);
            // Refused halfway: earlier targets were changed, so this is a failure with something to undo.
            if (refused && targets is { Reported: true, MayHaveChanged: true }) return FailTargets(progressed, stage, targets);
        }

        if (CallsOf(stage).Any() && TakeRefusal(progressed, stage, receipt, UnfinishedKey(outcome, receipt)) is { } afterRefusal)
            return RouteBudget(afterRefusal, null);
        if (MayHaveCalled(stage, receipt)) progressed = WithCalled(progressed, stage);

        // A refused or unapproved action did not happen, so a spent budget has nothing of this stage to undo.
        if (routed && UnfinishedKey(outcome, receipt) is { } unfinished)
            return RouteBudget(Take(progressed, stage, unfinished), unfinished == CatalogRouteKeys.Blocked ? stage : null);

        if (targets is not null && IsOtherCount(progressed, stage, receipt.Items))
        {
            return Fail(progressed, stage, ReasonPlanChanged,
                $"Stage '{stage.StageId}' did not report the same number of targets as before for the same list.");
        }

        // Running the stage again would do a confirmed action twice, so what is wrong with it is final. That
        // holds for a target changed by any attempt: only a person may start another one.
        var mayRetry = (!routed || receipt.ActionOutcome != ActionOutcome.Done) && !MayHaveChanged(progressed, stage) && !RepeatsACall(progressed, stage);

        if (outcome is WaitForDesktopStepActivity.OutcomeBlocked or WaitForDesktopStepActivity.OutcomeDenied
            || receipt.Status == ReceiptStatus.Blocked
            || receipt.ActionOutcome == ActionOutcome.Denied)
        {
            var message = $"Stage '{stage.StageId}' reported blocked or denied.";
            // A refused action did not happen, so there is nothing of this stage to undo.
            var denied = outcome == WaitForDesktopStepActivity.OutcomeDenied || receipt.ActionOutcome == ActionOutcome.Denied;
            return Fail(progressed, stage, "blocked", message, canUndo: !denied);
        }

        // The action is still waiting for an approval, so it has not happened.
        if (outcome == WaitForDesktopStepActivity.OutcomeNeedsApproval || receipt.ActionOutcome == ActionOutcome.NeedsApproval)
        {
            return Fail(progressed, stage, "approval_missing",
                $"Stage '{stage.StageId}' returned while its action still needs approval.", canUndo: false);
        }

        // Exhausted backoff retries or a Retry-After exceeding the window are final BEFORE retryable
        // receipt validation (e.g. missing executed_role on a failed receipt cannot bypass via role_mismatch).
        if (!string.IsNullOrWhiteSpace(lastingErrorReason)
            && (outcome == WaitForDesktopStepActivity.OutcomeFailed || receipt.Status == ReceiptStatus.Failed))
        {
            return Fail(progressed, stage, lastingErrorReason, $"Stage '{stage.StageId}' failed ({lastingErrorReason}).", personOnly: retryAutoRoundUsed);
        }

        // Validate executed_role integrity (CT-2).
        if (stage.IsAiStage)
        {
            if (receipt.ExecutedRole is null
                || !BrainCellFlowRegistry.TryParseCanonicalRole(stage.Role, out var expectedRole)
                || receipt.ExecutedRole.Value != expectedRole)
            {
                return FailOrRetry(progressed, stage, "role_mismatch",
                    $"Stage '{stage.StageId}' expected executed_role '{stage.Role}'.", mayRetry);
            }
        }
        else if (stage.IsBookkeeping && receipt.ExecutedRole is not null)
        {
            return FailOrRetry(progressed, stage, "unexpected_executed_role",
                $"Bookkeeping stage '{stage.StageId}' must not report an executed_role.", mayRetry);
        }

        // The items decide, whatever the receipt says about itself.
        if (targets is not null && !AllDone(progressed, stage, targets, receipt.Items) && (!targets.IsEmpty || receipt.Status != ReceiptStatus.Failed))
        {
            // Without a target another attempt finds the same empty list.
            return mayRetry && !targets.IsEmpty
                ? FailOrRetry(progressed, stage, targets.Reason, targets.Describe(stage.StageId))
                : FailTargets(progressed, stage, targets);
        }

        if (HashDiffers(progressed, stage, receipt))
            return Take(progressed, stage, CatalogRouteKeys.HashChanged, ReasonHashChanged, $"Stage '{stage.StageId}' did not work on what was locked.");

        if (TakeUnfinishedCalls(progressed, stage, receipt, mayRetry) is { } unfinishedCalls) return unfinishedCalls;

        if (receipt.ActionOutcome == ActionOutcome.NothingToDo && TakesNothingToDo(stage)) return NothingToCommit(progressed, stage, mayRetry);

        if (outcome == WaitForDesktopStepActivity.OutcomeFailed || receipt.Status == ReceiptStatus.Failed)
            return FailOrRetry(progressed, stage, "stage_failed", $"Stage '{stage.StageId}' failed.", mayRetry);

        // On a panel the votes decide what the result may be.
        if (routed && stage.Seats is null && receipt.Result is not null && stage.Result?.Contains(receipt.Result, StringComparer.Ordinal) != true)
            return ResultNotDeclared(progressed, stage, mayRetry);

        // An undo action counts only when the client says it was done.
        if (stage.OnlyOnFail && !string.IsNullOrWhiteSpace(stage.ActionKey) && receipt.ActionOutcome != ActionOutcome.Done)
            return FailOrRetry(progressed, stage, "missing_action_done", $"Undo stage '{stage.StageId}' did not confirm its action.", mayRetry);

        // Check review_vote / proof fields.
        var (proofState, proofReason) = EvaluateProof(stage, receipt);
        if (proofState == ProofOutcome.Failed)
            return FailOrRetry(progressed, stage, proofReason!, $"Stage '{stage.StageId}' failed proof validation ({proofReason}).", mayRetry);
        progressed = progressed with { JustReported = CountsOf(stage, receipt) };
        // A call that asks for revision did nothing, so it does not say done. Its revise route decides, when it has one.
        var asksRevision = receipt.Status == ReceiptStatus.NeedsRevision && receipt.ActionOutcome is null && stage.Routes?.ContainsKey(CatalogRouteKeys.Revise) == true;
        if (stage.Call is not null && proofState != ProofOutcome.NeedsRevision && !asksRevision && receipt.ActionOutcome != ActionOutcome.Done)
            return FailOrRetry(progressed, stage, "missing_action_done", $"Stage '{stage.StageId}' did not confirm its call.", mayRetry);

        if (proofState == ProofOutcome.NeedsRevision
            || outcome == WaitForDesktopStepActivity.OutcomeNeedsRevision
            || receipt.Status == ReceiptStatus.NeedsRevision)
        {
            return ReviseOrEscalate(progressed, stage, mayRetry);
        }

        if (AcceptsChecksAbsentFor(stage) is { Count: > 0 } acceptedAbsent)
        {
            progressed = progressed with
            {
                ChecksAbsent = DesktopChecksAbsent.Normalize(
                    receipt.ChecksAbsent?.Where(c => acceptedAbsent.Contains(c, StringComparer.Ordinal))),
            };
        }

        if (routed)
        {
            var (fits, result) = JudgeOutput(stage, receipt);
            if (!fits)
                return FailOrRetry(progressed, stage, ReasonOutputInvalid, $"Stage '{stage.StageId}' did not report what its output asks for.", mayRetry);
            if (stage.Result is not null && result is null) return ResultNotDeclared(progressed, stage, mayRetry);
            if (HashProblem(stage, receipt) is { } hashProblem)
                return FailOrRetry(progressed, stage, hashProblem, $"Stage '{stage.StageId}' did not report its hash.", mayRetry);

            progressed = WithLock(progressed, stage, receipt);
            var accepted = stage.Result is null
                ? Take(progressed, stage, CatalogRouteKeys.Pass)
                : Take(WithResultOf(progressed, stage, result!), stage, result!);
            return accepted with { StageAccepted = true };
        }

        return AdvanceToNextStage(progressed) with { StageAccepted = true };
    }

    private enum ProofOutcome { Passed, NeedsRevision, Failed }

    private static (ProofOutcome Outcome, string? Reason) EvaluateProof(CatalogStageSpec stage, StepReceipt receipt)
    {
        if (stage.Seats is not null)
        {
            var judged = JudgeVotes(stage, receipt);
            if (judged.Outcome != ProofOutcome.Passed) return judged;
        }
        else if (stage.Kind == CatalogStageKinds.ReviewVote || stage.ProofKind == CatalogProofKinds.ReviewApproved)
        {
            if (receipt.ReviewApproved is null) return (ProofOutcome.Failed, "missing_review_approved");
            if (receipt.ReviewApproved == false) return (ProofOutcome.NeedsRevision, null);
        }

        var acceptsLintAbsent = AcceptsChecksAbsentFor(stage)?.Contains(DesktopChecksAbsent.Lint, StringComparer.Ordinal) == true;

        switch (stage.ProofKind)
        {
            case CatalogProofKinds.TestsPassed:
                if (receipt.TestsPassed is null) return (ProofOutcome.Failed, "missing_tests_passed");
                if (receipt.TestsPassed == false) return (ProofOutcome.NeedsRevision, null);
                break;

            case CatalogProofKinds.LintPassed:
                var lintOnly = EvaluateLintProof(receipt, acceptsLintAbsent);
                if (lintOnly.Outcome != ProofOutcome.Passed) return lintOnly;
                break;

            case CatalogProofKinds.TestsAndLint:
                if (receipt.TestsPassed is null) return (ProofOutcome.Failed, "missing_tests_passed");
                var lintResult = EvaluateLintProof(receipt, acceptsLintAbsent);
                if (lintResult.Outcome == ProofOutcome.Failed) return lintResult;
                if (receipt.TestsPassed == false || lintResult.Outcome == ProofOutcome.NeedsRevision) return (ProofOutcome.NeedsRevision, null);
                break;

            case CatalogProofKinds.Document:
                if (receipt.Documents is null || !receipt.Documents.Any(d => !string.IsNullOrWhiteSpace(d.Sha256) && d.ByteLen > 0))
                    return (ProofOutcome.Failed, "missing_document_proof");
                break;

            case CatalogProofKinds.ActionDone:
                if (receipt.ActionOutcome != ActionOutcome.Done)
                    return (ProofOutcome.Failed, "missing_action_done");
                break;
        }

        var checks = ChecksToProve(stage, receipt).ToHashSet(StringComparer.Ordinal);
        if (checks.Contains(CatalogCalls.Tests) && receipt.TestsPassed is null) return (ProofOutcome.Failed, "missing_tests_passed");
        if (checks.Contains(CatalogCalls.Lint))
        {
            var gateLint = EvaluateLintProof(receipt, acceptsLintAbsent);
            if (gateLint.Outcome == ProofOutcome.Failed) return gateLint;
            if (gateLint.Outcome == ProofOutcome.NeedsRevision || (checks.Contains(CatalogCalls.Tests) && receipt.TestsPassed == false))
                return (ProofOutcome.NeedsRevision, null);
        }
        else if (checks.Contains(CatalogCalls.Tests) && receipt.TestsPassed == false)
        {
            return (ProofOutcome.NeedsRevision, null);
        }

        return (ProofOutcome.Passed, null);
    }

    private static (ProofOutcome Outcome, string? Reason) EvaluateLintProof(StepReceipt receipt, bool acceptsLintAbsent)
    {
        if (receipt.LintPassed == false) return (ProofOutcome.NeedsRevision, null);
        var lintAbsent = receipt.ChecksAbsent?.Contains(DesktopChecksAbsent.Lint, StringComparer.Ordinal) == true;
        if (receipt.LintPassed == true)
            return lintAbsent && acceptsLintAbsent
                ? (ProofOutcome.Failed, "contradictory_checks_absent")
                : (ProofOutcome.Passed, null);
        return lintAbsent && acceptsLintAbsent
            ? (ProofOutcome.Passed, null)
            : (ProofOutcome.Failed, "missing_lint_passed");
    }

    private static List<string>? AcceptsChecksAbsentFor(CatalogStageSpec stage)
    {
        var names = new List<string>();
        if (RequiredChecksFor(stage.ProofKind) is { Count: > 0 } proofChecks)
            names.AddRange(proofChecks);
        foreach (var call in CallsOf(stage))
        {
            if (call.Type == CatalogCalls.VerifyGate && call.Checks is { Count: > 0 })
                names.AddRange(call.Checks);
        }
        return DesktopChecksAbsent.ForChecks(names);
    }

    private static CatalogFlowState AdvanceToNextStage(CatalogFlowState state)
    {
        var stages = state.Spec.Stages;
        var nextIndex = state.StageIndex + 1;
        if (state.FailedStageId is not null)
        {
            if (nextIndex >= stages.Count || !stages[nextIndex].OnlyOnFail)
            {
                return Terminal(state, DesktopDirectiveKinds.Escalate, ReasonFailedAndUndone,
                    $"Stage '{state.FailedStageId}' failed ({state.FailedReasonCode}). Its undo steps succeeded.");
            }
        }
        else
        {
            while (nextIndex < stages.Count && stages[nextIndex].OnlyOnFail) nextIndex++;
        }

        if (nextIndex >= stages.Count)
            return Terminal(state, DesktopDirectiveKinds.Complete, null, null);

        return state with
        {
            StageIndex = nextIndex,
            StagesWithResult = WithResult(state, stages[state.StageIndex]),
            CurrentStageApproved = false,
        };
    }

    /// <summary>
    /// A stage failed for good: go to its undo stage, or stop when it has none. A failure while
    /// undoing always stops, and says which stage failed first and which undo stage failed.
    /// </summary>
    private static CatalogFlowState Fail(
        CatalogFlowState state, CatalogStageSpec stage, string reasonCode, string message, bool canUndo = true, bool personOnly = false)
    {
        if (state.Spec.UsesRoutes)
            return Take(state, stage, new Cause(CatalogRouteKeys.Failed, reasonCode, message, canUndo, NeverStarted: canUndo ? null : reasonCode, PersonOnly: personOnly));

        if (state.FailedStageId is not null)
        {
            return Terminal(state, DesktopDirectiveKinds.Escalate, ReasonUndoFailed,
                $"Stage '{state.FailedStageId}' failed ({state.FailedReasonCode}), and undo stage '{stage.StageId}' failed too ({reasonCode}).");
        }

        var target = canUndo ? IndexOf(state.Spec.Stages, stage.OnFail?.Goto) : -1;
        if (target < 0) return Terminal(state, DesktopDirectiveKinds.Escalate, reasonCode, message);

        return state with
        {
            StageIndex = target,
            CurrentStageApproved = false,
            // The undo stage may read what the failed stage left behind.
            StagesWithResult = WithResult(state, stage),
            FailedStageId = stage.StageId,
            FailedReasonCode = reasonCode,
        };
    }

    /// <summary>The stages with a result once this stage has returned one. A gate never has one.</summary>
    private static List<string> WithResult(CatalogFlowState state, CatalogStageSpec stage)
        => !stage.IsGate && !state.StagesWithResult.Contains(stage.StageId, StringComparer.Ordinal)
            ? state.StagesWithResult.Append(stage.StageId).ToList()
            : state.StagesWithResult;

    private static CatalogFlowState ReviseOrEscalate(CatalogFlowState state, CatalogStageSpec stage, bool mayRetry)
    {
        if (stage.Routes?.ContainsKey(CatalogRouteKeys.Revise) == true)
            return Take(state, stage, CatalogRouteKeys.Revise, "needs_revision", $"Stage '{stage.StageId}' needs revision.");

        if (!string.IsNullOrWhiteSpace(stage.OnReviseStage))
        {
            if (state.ReviseRounds >= state.Spec.MaxReviseRounds)
            {
                return Fail(state, stage, "revise_cap_reached",
                    $"Stage '{stage.StageId}' exceeded max revise rounds ({state.Spec.MaxReviseRounds}).");
            }
            var targetIndex = state.Spec.Stages.FindIndex(s => string.Equals(s.StageId, stage.OnReviseStage, StringComparison.Ordinal));
            if (targetIndex < 0)
            {
                return Terminal(state, DesktopDirectiveKinds.Escalate, "invalid_revise_target",
                    $"Stage '{stage.StageId}' names unknown revise target '{stage.OnReviseStage}'.");
            }
            return state with
            {
                StageIndex = targetIndex,
                StagesWithResult = WithResult(state, stage),
                ReviseRounds = state.ReviseRounds + 1,
                CurrentStageApproved = false,
            };
        }

        return FailOrRetry(state, stage, "needs_revision", $"Stage '{stage.StageId}' requested revision past its retry cap.", mayRetry);
    }

    private static CatalogFlowState FailOrRetry(
        CatalogFlowState state, CatalogStageSpec stage, string reasonCode, string message, bool mayRetry = true)
    {
        var attempts = new Dictionary<string, int>(state.Attempts, StringComparer.Ordinal);
        var count = attempts.TryGetValue(stage.StageId, out var prev) ? prev + 1 : 1;
        attempts[stage.StageId] = count;
        var updated = state with { Attempts = attempts };

        if (mayRetry && count <= stage.MaxRetries)
            return updated;

        return Fail(updated, stage, reasonCode, message);
    }

    private static CatalogFlowState Terminal(CatalogFlowState state, string kind, string? reasonCode, string? message)
        => state with
        {
            TerminalKind = kind,
            TerminalStageId = state.CurrentStage?.StageId ?? "done",
            ReasonCode = reasonCode,
            Message = message,
        };

    // ── Terminal directives & dry-run StageOutputs ──────────────────────

    public static DesktopStepDirective TerminalDirective(CatalogFlowState state) => state.TerminalKind switch
    {
        DesktopDirectiveKinds.Complete => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Complete,
            StageId = state.TerminalStageId ?? "done",
            ReasonCode = state.ReasonCode,
            ReplayEnding = state.Spec.UsesRoutes,
            FlowOutcome = state.EndOutcome,
            NextFlowId = state.EndNextFlow,
        },
        DesktopDirectiveKinds.NotDelivered => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.NotDelivered,
            StageId = state.TerminalStageId ?? "done",
            ReasonCode = state.ReasonCode ?? "not_delivered",
            Message = state.Message ?? "Not delivered.",
            ReplayEnding = state.Spec.UsesRoutes,
        },
        DesktopDirectiveKinds.Halt => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Halt,
            StageId = state.TerminalStageId ?? "done",
            ReasonCode = state.ReasonCode ?? "step_budget_exhausted",
            Message = state.Message ?? "Halted.",
            ReplayEnding = state.Spec.UsesRoutes,
        },
        _ => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Escalate,
            StageId = state.TerminalStageId ?? "done",
            ReasonCode = state.ReasonCode ?? "escalated",
            Message = state.Message ?? "Escalated.",
            ReplayEnding = state.Spec.UsesRoutes,
            FlowOutcome = state.EndOutcome,
        },
    };

    public static string RunOutcomeOf(CatalogFlowState state) => state.TerminalKind switch
    {
        DesktopDirectiveKinds.Complete => "completed",
        DesktopDirectiveKinds.NotDelivered => "not_delivered",
        DesktopDirectiveKinds.Halt => "halted",
        _ => "escalated",
    };

    /// <summary>
    /// Dry-run <see cref="StageOutputs"/> for a declarative catalog flow: derives the passing
    /// receipt fields directly from the flow's <see cref="CatalogFlowSpec"/> so
    /// <c>Tamma.FlowRunner</c> dry-runs every Wave 2–6 flow cleanly with zero hardcoded stage lists.
    /// </summary>
    public static IReadOnlyList<StageOutput>? OutputsOf(BrainFlowFile flow, string stageId)
    {
        var spec = TryParseSpecFromFlow(flow);
        var stage = spec?.Stages.FirstOrDefault(s => string.Equals(s.StageId, stageId, StringComparison.Ordinal));
        if (stage is null) return null;

        var outputs = new List<StageOutput>();
        var wanted = stage.Result?.FirstOrDefault(r => stage.Routes?.GetValueOrDefault(r)?.Kind == CatalogRouteKind.Next) ?? stage.Result?[0];
        if (wanted is not null && stage.Output?.ResultFrom is null) outputs.Add(StageOutputs.Of("result", wanted));
        if (stage.Output?.Report is not null) outputs.Add(StageOutputs.Of("report", PassingReport(stage, wanted)));
        if (stage.Hash is { } hash) outputs.Add(StageOutputs.Of("hashes", new JsonObject { [hash.Name] = StageOutputs.Sha256 }));
        if (stage.IsAiStage)
            outputs.Add(StageOutputs.Of("executed_role", stage.Role));
        if (spec!.Stages.Any(s => RunsFlowPerTarget(s) && ListOf(spec.Stages, s) == stage.StageId))
            outputs.Add(StageOutputs.Of("targets", 1));
        if (stage.ForEach is not null)
            outputs.Add(StageOutputs.Of("items", new JsonArray(new JsonObject { ["id"] = "target-0", ["status"] = CatalogTargets.Succeeded })));

        if (stage.Seats is not null)
            outputs.AddRange(PassingVotes(stage));
        else if (stage.Kind == CatalogStageKinds.ReviewVote || stage.ProofKind == CatalogProofKinds.ReviewApproved)
            outputs.Add(StageOutputs.ReviewApproved);

        switch (stage.ProofKind)
        {
            case CatalogProofKinds.TestsPassed:
                outputs.Add(StageOutputs.TestsPassed);
                break;
            case CatalogProofKinds.LintPassed:
                outputs.Add(StageOutputs.LintPassed);
                break;
            case CatalogProofKinds.TestsAndLint:
                outputs.Add(StageOutputs.TestsPassed);
                outputs.Add(StageOutputs.LintPassed);
                break;
            case CatalogProofKinds.Document:
                outputs.Add(StageOutputs.Documents("summary"));
                break;
            case CatalogProofKinds.ActionDone:
                outputs.Add(StageOutputs.ActionDone);
                break;
        }
        outputs.AddRange(PassingCalls(stage).Where(o => outputs.All(known => known.Field != o.Field)).ToList());

        return outputs;
    }

    /// <summary>
    /// Builds a valid, <c>brain-flow.schema.json</c>-compliant Elsa 3 Flowchart definition JSON
    /// for a declarative catalog flow, with <c>tamma:catalogSpec</c> stored in
    /// <c>customProperties</c>.
    /// </summary>
    public static string BuildFlowDefinitionJson(
        string definitionId,
        string name,
        IReadOnlyList<string> pools,
        CatalogFlowSpec spec,
        string flowVersion = "1.0.0",
        int elsaVersion = 1)
    {
        var specNode = JsonSerializer.SerializeToNode(spec)!;
        var requires = new JsonObject { ["engine"] = $">={Math.Max(2, RequiredEngine(specNode.ToJsonString()))}" };
        foreach (var sub in spec.Stages.Select(s => s.SubFlow).OfType<CatalogSubFlow>())
            ((JsonObject)(requires["flows"] ??= new JsonObject()))[sub.WorkflowId] = sub.Version;
        var root = new JsonObject
        {
            ["definitionId"] = definitionId,
            ["name"] = name,
            ["version"] = elsaVersion,
            ["requires"] = requires,
            ["customProperties"] = new JsonObject
            {
                [BrainFlowKeys.FlowVersion] = flowVersion,
                [BrainFlowKeys.Pools] = new JsonArray(pools.Select(p => (JsonNode)p).ToArray()),
                [BrainFlowKeys.CatalogSpec] = specNode,
            },
            ["variables"] = new JsonArray
            {
                Var("state", "String"),
                Var("stageId", "String"),
                Var("stepJson", "String"),
                Var("outcome", "String"),
                Var("receiptJson", "String"),
                Var("waitId", "String"),
                Var("waitKind", "String"),
                Var("waitReasonCode", "String"),
                Var("waitQuestion", "String"),
                Var("waitOptionsJson", "String"),
                Var("waitActionKey", "String"),
                Var("waitTimeoutSeconds", "Int32"),
                Var("choice", "String"),
                Var("timedOut", "Boolean"),
            },
            ["root"] = new JsonObject
            {
                ["id"] = "CatalogFlowchart",
                ["type"] = "Elsa.Flowchart",
                ["version"] = 1,
                ["activities"] = new JsonArray
                {
                    new JsonObject
                    {
                        ["id"] = "Init",
                        ["type"] = CatalogFlowActivities.InitTypeName,
                        ["version"] = 1,
                        ["stateJson"] = Out("String", "state"),
                    },
                    new JsonObject
                    {
                        ["id"] = "Prepare",
                        ["type"] = CatalogFlowActivities.PrepareTypeName,
                        ["version"] = 1,
                        ["stateJson"] = InVar("String", "state"),
                        ["stageId"] = Out("String", "stageId"),
                        ["stepJson"] = Out("String", "stepJson"),
                        ["waitId"] = Out("String", "waitId"),
                        ["waitKind"] = Out("String", "waitKind"),
                        ["waitReasonCode"] = Out("String", "waitReasonCode"),
                        ["waitQuestion"] = Out("String", "waitQuestion"),
                        ["waitOptionsJson"] = Out("String", "waitOptionsJson"),
                        ["waitActionKey"] = Out("String", "waitActionKey"),
                        ["waitTimeoutSeconds"] = Out("Int32", "waitTimeoutSeconds"),
                    },
                    new JsonObject
                    {
                        ["id"] = "Step",
                        ["type"] = "Tamma.BrainCell.WaitForDesktopStepActivity",
                        ["version"] = 1,
                        ["stageId"] = InVar("String", "stageId"),
                        ["stepJson"] = InVar("String", "stepJson"),
                        ["outcome"] = Out("String", "outcome"),
                        ["receiptJson"] = Out("String", "receiptJson"),
                    },
                    new JsonObject
                    {
                        ["id"] = "Human",
                        ["type"] = "Tamma.BrainCell.WaitForHumanResponseActivity",
                        ["version"] = 1,
                        ["stageId"] = InVar("String", "stageId"),
                        ["waitId"] = InVar("String", "waitId"),
                        ["waitKind"] = InVar("String", "waitKind"),
                        ["reasonCode"] = InVar("String", "waitReasonCode"),
                        ["question"] = InVar("String", "waitQuestion"),
                        ["optionsJson"] = InVar("String", "waitOptionsJson"),
                        ["actionKey"] = InVar("String", "waitActionKey"),
                        ["timeoutSeconds"] = InVar("Int32", "waitTimeoutSeconds"),
                        ["choice"] = Out("String", "choice"),
                        ["timedOut"] = Out("Boolean", "timedOut"),
                    },
                    new JsonObject
                    {
                        ["id"] = "Advance",
                        ["type"] = CatalogFlowActivities.AdvanceTypeName,
                        ["version"] = 1,
                        ["stateJson"] = InVar("String", "state"),
                        ["outcome"] = InVar("String", "outcome"),
                        ["receiptJson"] = InVar("String", "receiptJson"),
                        ["choice"] = InVar("String", "choice"),
                        ["timedOut"] = InVar("Boolean", "timedOut"),
                        ["nextStateJson"] = Out("String", "state"),
                    },
                    new JsonObject
                    {
                        ["id"] = "Finish",
                        ["type"] = CatalogFlowActivities.FinishTypeName,
                        ["version"] = 1,
                        ["stateJson"] = InVar("String", "state"),
                    },
                    new JsonObject
                    {
                        ["id"] = "Done",
                        ["type"] = "Elsa.Finish",
                        ["version"] = 1,
                    },
                },
                ["connections"] = new JsonArray
                {
                    Conn("Init", "Prepare"),
                    Conn("Prepare", "Step", PrepareCatalogStep.OutcomeExecuteStep),
                    Conn("Prepare", "Human", PrepareCatalogStep.OutcomeAwaitHuman),
                    Conn("Prepare", "Finish", PrepareCatalogStep.OutcomeTerminal),
                    Conn("Step", "Advance", WaitForDesktopStepActivity.OutcomeSucceeded),
                    Conn("Step", "Advance", WaitForDesktopStepActivity.OutcomeNeedsRevision),
                    Conn("Step", "Advance", WaitForDesktopStepActivity.OutcomeFailed),
                    Conn("Step", "Advance", WaitForDesktopStepActivity.OutcomeBlocked),
                    Conn("Step", "Advance", WaitForDesktopStepActivity.OutcomeNeedsApproval),
                    Conn("Step", "Advance", WaitForDesktopStepActivity.OutcomeDenied),
                    Conn("Step", "Advance", WaitForDesktopStepActivity.OutcomeExpired),
                    Conn("Human", "Advance", WaitForHumanResponseActivity.OutcomeResponded),
                    Conn("Human", "Advance", WaitForHumanResponseActivity.OutcomeExpired),
                    Conn("Advance", "Prepare"),
                    Conn("Finish", "Done"),
                },
            },
        };

        return root.ToJsonString(new JsonSerializerOptions
        {
            WriteIndented = true,
            Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        });

        static JsonObject Var(string id, string typeName) => new()
        {
            ["id"] = id,
            ["name"] = id,
            ["typeName"] = typeName,
            ["storageDriverTypeName"] = "Elsa.Workflows.WorkflowInstanceStorageDriver, Elsa.Workflows.Core",
        };
        static JsonObject Out(string typeName, string varId) => new()
        {
            ["typeName"] = typeName,
            ["memoryReference"] = new JsonObject { ["id"] = varId },
        };
        static JsonObject InVar(string typeName, string varId) => new()
        {
            ["typeName"] = typeName,
            ["expression"] = new JsonObject
            {
                ["type"] = "Variable",
                ["value"] = new JsonObject { ["id"] = varId, ["name"] = varId, ["typeName"] = typeName },
            },
        };
        static JsonObject Conn(string from, string to, string? port = null)
        {
            var source = new JsonObject { ["activity"] = from };
            if (port is not null) source["port"] = port;
            return new JsonObject { ["source"] = source, ["target"] = new JsonObject { ["activity"] = to } };
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    public static string Serialize(CatalogFlowState state) => JsonSerializer.Serialize(state, StateJson);

    public static CatalogFlowState Deserialize(string? json)
        => string.IsNullOrWhiteSpace(json)
            ? throw new InvalidOperationException("Catalog flow state is not initialized.")
            : JsonSerializer.Deserialize<CatalogFlowState>(json, StateJson)
              ?? throw new InvalidOperationException("Catalog flow state deserialized to null.");

    private static IReadOnlyList<string>? RequiredChecksFor(string? proofKind) => proofKind switch
    {
        CatalogProofKinds.TestsPassed => new[] { "tests" },
        CatalogProofKinds.LintPassed => new[] { "lint" },
        CatalogProofKinds.TestsAndLint => new[] { "tests", "lint" },
        _ => null,
    };

    private static bool TryParseTier(string? raw, out ModelTier tier)
    {
        switch (raw?.Trim().ToLowerInvariant())
        {
            case "fast": tier = ModelTier.Fast; return true;
            case "balanced": tier = ModelTier.Balanced; return true;
            case "frontier": tier = ModelTier.Frontier; return true;
            default: tier = default; return false;
        }
    }

    private static ModelTier ParseTierOrDefault(string? raw, ModelTier fallback)
        => TryParseTier(raw, out var tier) ? tier : fallback;

    /// <summary>Only what the gateway takes as an id, or it would refuse the step.</summary>
    private static string? SanitizeIdentifier(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        var trimmed = value.Trim();
        if (trimmed.Length > 64) return null;
        return trimmed.All(c => char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-' or ':') ? trimmed : null;
    }
}
