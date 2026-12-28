using System.Diagnostics;
using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Scheduling.Bookmarks;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Elsa.Workflows.State;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Ambient database-clock anchor carried by the active locked run scope so Brain activities read
/// authoritative UTC time (<c>anchorDbTime + monotonicElapsed</c>) without making any database
/// call during activity execution.
/// </summary>
public static class BrainCellRunClock
{
    private readonly record struct Anchor(DateTimeOffset DbUtcNow, long StartTimestamp);
    private static readonly AsyncLocal<Anchor?> Current = new();

    /// <summary>Current authoritative UTC time for the active run scope, or <c>null</c> outside a claim scope.</summary>
    public static DateTimeOffset? CurrentUtcNow
    {
        get
        {
            if (Current.Value is not { } anchor) return null;
            var elapsed = Stopwatch.GetElapsedTime(anchor.StartTimestamp);
            return anchor.DbUtcNow + (elapsed > TimeSpan.Zero ? elapsed : TimeSpan.Zero);
        }
    }

    /// <summary>Anchors the current async flow to <paramref name="dbUtcNow"/> until disposed.</summary>
    public static IDisposable Push(DateTimeOffset dbUtcNow)
    {
        var previous = Current.Value;
        Current.Value = new Anchor(dbUtcNow, Stopwatch.GetTimestamp());
        return new Scope(previous);
    }

    private sealed class Scope(Anchor? previous) : IDisposable
    {
        private int _disposed;
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Current.Value = previous;
        }
    }
}

/// <summary>Helpers for reading <see cref="BrainCellRunClock"/> and arming absolute <c>Elsa.Delay</c> bookmarks.</summary>
public static class BrainCellClockExtensions
{
    /// <summary>
    /// Returns the authoritative Brain UTC time from the active run scope's anchored database clock
    /// (<c>dbNow + monotonicElapsed</c>), falling back to <see cref="TimeProvider"/> outside a claim scope.
    /// Never performs I/O or throws inside an activity.
    /// </summary>
    public static DateTimeOffset GetBrainUtcNow(this ActivityExecutionContext context)
    {
        if (BrainCellRunClock.CurrentUtcNow is { } anchored)
            return anchored;
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        return time.GetUtcNow();
    }

    /// <summary>
    /// Creates an <c>Elsa.Delay</c> bookmark directly for an absolute <paramref name="resumeAt"/> timestamp
    /// without calling <c>DelayFor</c> (which would add a relative span to the cell's local <c>ISystemClock</c>).
    /// </summary>
    public static Bookmark CreateDelayUntilBookmark(
        this ActivityExecutionContext context,
        DateTimeOffset resumeAt,
        ExecuteActivityDelegate callback)
        => context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = "Elsa.Delay",
            Stimulus = new DelayPayload(resumeAt),
            Callback = callback,
            AutoBurn = true,
        });
}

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

    /// <summary>
    /// Bookmark id of an <c>execute</c> directive created while settling a stored receipt
    /// (not yet handed out to a client). Cleared once a client receives the directive or the run advances/ends.
    /// </summary>
    public const string UnissuedExecuteBookmarkProperty = "Tamma:BrainCell:UnissuedExecuteBookmark";

    /// <summary>Workflow-instance property holding the persisted run/stage event ledger (JSON array).</summary>
    public const string EventsProperty = "Tamma:BrainCell:Events";

    /// <summary>Workflow-instance property holding the cumulative sorted JSON array of action keys reported as done.</summary>
    public const string DoneActionsSummaryProperty = "Tamma:BrainCell:DoneActions";

    /// <summary>An event list that could not be read, exactly as it was stored. A second one gets <c>:2</c>, and so on.</summary>
    public const string UnreadableEventsProperty = "Tamma:BrainCell:EventsUnreadable";

    /// <summary>Instance property: the Brain flow (definition id) the run executes; stamped on every run event.</summary>
    public const string FlowIdProperty = "Tamma:BrainCell:FlowId";

    /// <summary>Instance property: the flow version the run is pinned to (<c>major.minor.patch</c>, <c>+studio.N</c> for a Studio edit); stamped on every run event.</summary>
    public const string FlowVersionProperty = "Tamma:BrainCell:FlowVersion";

    /// <summary>Workflow-instance property: the run's clarifying round (shown by <c>/workflows/active</c>).</summary>
    public const string RoundProperty = "Tamma:BrainCell:Round";

    /// <summary>
    /// Workflow-instance property: <c>"true"</c> while no wait opened since the last one ran out of time. A run that
    /// ends with it was ended by the cell, not by a receipt or an answer.
    /// </summary>
    public const string RanOutProperty = "Tamma:BrainCell:RanOut";

    /// <summary>When a wait without a deadline last ended: for a person, or for a pull request's checks (Unix milliseconds). Retention counts again from there.</summary>
    public const string AnsweredAtProperty = "Tamma:BrainCell:AnsweredAt";

    /// <summary>
    /// Set while the client says that the step it is at waits for a person, in a card on the computer that this cell does not
    /// see: <c>{bookmark id}|{since, Unix milliseconds}</c>. It holds for that step alone; its receipt ends it.
    /// </summary>
    public const string StepWaitProperty = "Tamma:BrainCell:StepWait";

    /// <summary>
    /// Saved run-level rule (#910): <c>"true"</c> for runs started with the new automatic-retry and same-result rules,
    /// <c>"false"</c> for children spawned by an old parent, absent for runs that started before this change.
    /// Both the bridge and every Init activity read this one saved rule.
    /// </summary>
    public const string KeepCountsOnAutoRetryProperty = "Tamma:BrainCell:KeepCountsOnAutoRetry";

    /// <summary>Optional JSON schedule (pauses + time_limit_seconds) overriding <see cref="RetryBackoffSchedule.Default"/>.</summary>
    public const string RetryBackoffSecondsProperty = "Tamma:BrainCell:RetryBackoffSeconds";

    /// <summary>Closed lasting-error reason recorded when a reading-only step exhausts temporary retries or hits a <c>Retry-After</c> cutoff.</summary>
    public const string LastingErrorReasonProperty = "Tamma:BrainCell:LastingErrorReason";

    /// <summary>Optional flow-declared safety override (<c>"false"</c>) forbidding automatic temporary-error retries on the active stage.</summary>
    public const string StepSafeToRepeatProperty = "Tamma:BrainCell:StepSafeToRepeat";

    /// <summary>
    /// The id of the active step when its requested outputs include <c>action_outcome</c>; cleared otherwise.
    /// It counts only for the step it names. Allows <see cref="WaitForDesktopStepActivity.AttributeActionOutcomes"/> to
    /// attribute a definite stage-level outcome when the step declares no action call in <c>exact_calls</c>.
    /// </summary>
    public const string StepRequestsActionOutcomeProperty = "Tamma:BrainCell:StepRequestsActionOutcome";

    /// <summary>One-shot marker set when a person chooses <c>abort</c> on a step-level <c>account_limit</c> wait; read and cleared once by each flow's Advance activity.</summary>
    public const string StepAbortedByPersonProperty = "Tamma:BrainCell:StepAbortedByPerson";

    /// <summary>
    /// Accepted absent checks for the immediately following advance activity: the names in both the issued
    /// step's <c>accepts_checks_absent</c> and the receipt's <c>checks_absent</c>.
    /// </summary>
    public const string AcceptedChecksAbsentProperty = "Tamma:BrainCell:AcceptedChecksAbsent";

    /// <summary>
    /// Deterministic fingerprint of the request that transitioned this run to a <c>SpawnRequest</c>
    /// directive; cleared as soon as the spawn moves to <c>AwaitChildren</c> so retrying the exact
    /// same request after a retryable fan-out conflict completes the spawn instead of returning 409.
    /// </summary>
    public const string SpawnRequestFingerprintProperty = "Tamma:BrainCell:SpawnRequestFingerprint";

    /// <summary>Per-call resume input: deterministic fingerprint of the incoming request.</summary>
    public const string InputRequestFingerprint = "brainCellRequestFingerprint";

    /// <summary>Per-call resume input: <c>"true"</c> when the current request declared <c>temporary_error_retry</c> AND the run is eligible.</summary>
    public const string InputTemporaryErrorRetry = "brainCellTemporaryErrorRetry";

    /// <summary>Resume input for step receipts (when temporary_error_retry is active): Unix ms when the cell first accepted the receipt (anchors the retry window on kill recovery).</summary>
    public const string InputReceiptAcceptedAtMs = "brainCellReceiptAcceptedAtMs";

    /// <summary>Workflow input: the validated wire <c>run_context</c> JSON (absent when the start named none).</summary>
    public const string InputRunContext = "runContextJson";

    /// <summary>Resume input: the client's step receipt, wire JSON (snake_case).</summary>
    public const string InputReceipt = "brainCellReceipt";

    /// <summary>Resume input: <c>"true"</c> when a suspended step exceeded its bounded resume window.</summary>
    public const string InputStepExpired = "brainCellStepExpired";

    /// <summary>Resume input at fan-in: verified children, JSON array of <see cref="DesktopChildResult"/>.</summary>
    public const string InputChildren = "brainCellChildren";

    /// <summary>Resume input after fan-out: the started child instance ids, JSON string array.</summary>
    public const string InputSpawnedChildIds = "brainCellSpawnedChildIds";

    /// <summary>Workflow input: the wire <c>IssueContext</c> JSON.</summary>
    public const string InputIssueJson = "issueJson";

    /// <summary>Workflow input: negotiated client protocol version (<c>v1</c> | <c>v2</c> | <c>v3</c>).</summary>
    public const string InputProtocolVersion = "protocolVersion";

    /// <summary>Workflow input: the client declared the <c>acceptance</c> capability (bool).</summary>
    public const string InputAcceptanceSupported = "acceptanceSupported";

    /// <summary>Workflow input: true when the client declared <c>red_tests_edited</c> (absent otherwise).</summary>
    public const string InputRedTestsEditedSupported = "redTestsEditedSupported";

    /// <summary>Workflow input: true when the client declared <c>refusal_dispute</c> (absent otherwise).</summary>
    public const string InputRefusalDisputeSupported = "refusalDisputeSupported";

    /// <summary>Workflow input: true when the run can start the flows of <c>refusalRoutes</c> (absent otherwise).</summary>
    public const string InputRefusalFlowsSupported = "refusalFlowsSupported";

    /// <summary>Workflow input: true when the flow version needs engine 23, which brought two rules about a missing tool (absent otherwise).</summary>
    public const string InputMissingToolRulesSupported = "missingToolRulesSupported";

    /// <summary>Workflow input of <c>desktop-debug</c>: the wire <c>measured_failure</c> it was handed (absent otherwise).</summary>
    public const string InputMeasuredFailure = "measuredFailureJson";

    /// <summary>Resume input for human wait: selected option id.</summary>
    public const string InputHumanChoice = "brainCellHumanChoice";

    /// <summary>Resume input for human wait: optional short user answer/note.</summary>
    public const string InputHumanAnswer = "brainCellHumanAnswer";

    /// <summary>Resume input for human wait: wait id echoed by caller.</summary>
    public const string InputHumanWaitId = "brainCellHumanWaitId";

    /// <summary>Resume input for human wait: audit-only attribution ("auto" | "user").</summary>
    public const string InputHumanAnsweredBy = "brainCellHumanAnsweredBy";

    /// <summary>Workflow input key carrying pre-shortening <see cref="StepErrorClassification"/> JSON computed from the full wire receipt.</summary>
    public const string InputPreClassifiedError = "brainCellPreClassifiedError";

    /// <summary>Resume input for human wait: Unix ms when the cell first accepted the answer (judges deadline on replay).</summary>
    public const string InputHumanAcceptedAtMs = "brainCellHumanAcceptedAtMs";

    /// <summary>Internal resume input stamped while settling a stored receipt so newly created <c>execute</c> directives are marked unissued atomically.</summary>
    public const string InputSettlingStoredReceipt = "brainCellSettlingStoredReceipt";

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

    /// <summary>Suspended on a durable Elsa backoff timer waiting to retry a step after a temporary error.</summary>
    public const string RetryWait = "retry_wait";

    public const string Complete = "complete";
    public const string NotDelivered = "not_delivered";
    public const string Escalate = "escalate";
    public const string Halt = "halt";

    public static bool IsTerminal(string? kind) => kind is Complete or NotDelivered or Escalate or Halt;
}

/// <summary>One selectable choice offered by an <c>await_human</c> wait.</summary>
/// <param name="Orchestrator">True when the client's Orchestrator may pick it too. Left out means only a person may.</param>
/// <param name="Approves">True when picking it approves the action the wait asks about. Left out means it is not an approval, also when the run goes on.</param>
public sealed record DesktopWaitOption(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("label")] string Label,
    [property: JsonPropertyName("orchestrator"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Orchestrator = false,
    [property: JsonPropertyName("approves"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Approves = false,
    [property: JsonPropertyName("action_key"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ActionKey = null);

/// <summary>One open question on an <c>await_human</c> wait, with suggested answers.</summary>
public sealed record DesktopWaitQuestion(
    [property: JsonPropertyName("id")] string Id,
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("options")] IReadOnlyList<string> Options);

/// <summary>A document kept on the computer, named by its hash (the cell never holds its text).</summary>
public sealed record DesktopDocumentRef(
    [property: JsonPropertyName("kind")] string Kind,
    [property: JsonPropertyName("sha256")] string Sha256,
    [property: JsonPropertyName("byte_len")] ulong ByteLen);

/// <summary>One mailbox entry. Only the fields of its <see cref="Kind"/> are set.</summary>
public sealed record DesktopStepDirective
{
    public required string Kind { get; init; }
    public required string StageId { get; init; }

    /// <summary>The Elsa bookmark id the bridge must resume (the opaque <c>bookmark_token</c>).</summary>
    public string? BookmarkId { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.Execute"/>: the wire <c>InternalStep</c> JSON.</summary>
    public string? StepJson { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.Execute"/>: when the cell handed the step out (Unix milliseconds). Sending it again does not change it.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? SentAtMs { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.SpawnRequest"/>: the children to start.</summary>
    public IReadOnlyList<DesktopChildRequest>? ChildRequests { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.AwaitChildren"/>: the children the fan-in waits for.</summary>
    public IReadOnlyList<string>? ChildInstanceIds { get; init; }

    public bool AwaitAll { get; init; } = true;

    /// <summary>
    /// Spawn request or await children: one child a catalog stage runs (<c>sub_flow</c>).
    /// <see cref="ChildRequests"/> then stays set while waiting, so a client that lost the answer gets it again.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SubFlow { get; init; }

    /// <summary>Of such a stage with <c>for_each</c>: the wire object, shown to the client. Then there is a child per target.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ForEachJson { get; init; }

    /// <summary>With <see cref="ForEachJson"/>: the wire <c>output</c>, when the stage has one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? OutputJson { get; init; }

    /// <summary>The client reports how many targets the one child listed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public bool? CountTargets { get; init; }

    /// <summary>Complete or escalate of a catalog flow: the outcome it declared, when it ended on one.</summary>
    public string? FlowOutcome { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.RetryWait"/>: when the durable backoff timer will fire (Unix milliseconds).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? RetryAtMs { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.RetryWait"/>: 1-based retry pause number.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RetryAttempt { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.RetryWait"/>: total retry pauses in the schedule.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RetryMaxAttempts { get; init; }

    /// <summary><see cref="DesktopDirectiveKinds.AwaitHuman"/> fields.</summary>
    public string? WaitId { get; init; }
    public string? WaitKind { get; init; }
    public string? WaitReasonCode { get; init; }
    public string? Question { get; init; }
    public IReadOnlyList<DesktopWaitOption>? Options { get; init; }
    public string? ActionKey { get; init; }
    public long? ExpiresAtMs { get; init; }
    public IReadOnlyList<DesktopWaitQuestion>? Questions { get; init; }

    /// <summary>AwaitHuman (v3): when true, Desktop keeps free-text answers local and sends only <c>choice</c>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AnswerStaysLocal { get; init; }

    /// <summary>AwaitHuman (v3): when true, Desktop may auto-answer this wait.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AllowAutoAnswer { get; init; }

    /// <summary>AwaitHuman (v3): Brain-controlled wait poll interval in milliseconds.</summary>
    public ulong? PollIntervalMs { get; init; }

    /// <summary>Complete: the accepted document (<c>desktop-requirements</c>), or the root-cause document (<c>desktop-debug</c>).</summary>
    public DesktopDocumentRef? Document { get; init; }

    /// <summary>Complete or AwaitHuman: the document went ahead on stated assumptions.</summary>
    public bool? Assumed { get; init; }

    /// <summary>AwaitHuman: why the document went ahead on stated assumptions.</summary>
    public string? AssumptionReason { get; init; }

    /// <summary>Complete: the wire list of what Tamma assumed, when it assumed something.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AssumptionsJson { get; init; }

    /// <summary>Complete: the workflow the client should start next with the document.</summary>
    public string? NextWorkflowId { get; init; }

    /// <summary>Complete of a catalog flow: the flow the client may offer the person next. The bridge looks up whether it can start.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NextFlowId { get; init; }

    /// <summary>Complete: the wire <c>CodingResult</c> JSON (<c>desktop-coding</c>).</summary>
    public string? CodingResultJson { get; init; }

    /// <summary>Complete: the wire <c>DeferralResult</c> JSON when the run deferred review findings.</summary>
    public string? DeferralJson { get; init; }

    /// <summary>Complete: the wire <c>DeferralResult</c> list JSON of deferrals carried up from child runs.</summary>
    public string? ChildDeferralsJson { get; init; }
    /// <summary>Complete (<c>desktop-debug</c>): the fix.</summary>
    public DesktopDocumentRef? Fix { get; init; }

    /// <summary>Complete (<c>desktop-debug</c>): the regression test that reproduced the bug.</summary>
    public DesktopDocumentRef? RegressionTest { get; init; }

    /// <summary>Escalate / halt.</summary>
    public string? ReasonCode { get; init; }

    /// <summary>Escalate / halt.</summary>
    public string? Message { get; init; }

    /// <summary>Halt by the cell: the actions of steps that were handed out and had no receipt yet. The computer may have done them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? OpenActions { get; init; }

    /// <summary>Terminal: a late or repeated answer to the run's last wait gets this ending instead of a bare 409.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ReplayEnding { get; init; }
}

/// <summary>A child sub-workflow the parent asks the bridge to start at fan-out.</summary>
/// <param name="Inputs">Of a <c>sub_flow</c>: fixed text from the caller's flow file.</param>
/// <param name="ReadsStages">Of a <c>sub_flow</c>: earlier stages of the parent whose outputs the client hands to the child.</param>
/// <param name="Target">Of a <c>sub_flow</c> with <c>for_each</c>: the number of its target, from 0.</param>
/// <param name="Count">With <paramref name="Target"/>: how many targets there are.</param>
public sealed record DesktopChildRequest(
    string WorkflowId,
    string Role,
    string IssueJson,
    IReadOnlyDictionary<string, string>? Inputs = null,
    IReadOnlyList<string>? ReadsStages = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Target = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] int? Count = null);

/// <summary>
/// A verified child completion delivered at fan-in. For an escalated child the bridge also copies
/// the reason from the child's own terminal directive (the cell's record, not the client's claim):
/// its reason code, message and the stage it stopped at. All three are absent for other outcomes
/// and in results stored before they existed.
/// </summary>
/// <param name="FlowOutcome">Of a <c>sub_flow</c> child: the outcome its flow declared, from the cell's record.</param>
/// <param name="Refusal">Of a <c>sub_flow</c> child: a push, a pull request or a merge in it, or below it, was refused. A closed code.</param>
/// <param name="Stopped">Of a <c>sub_flow</c> child: a person stopped it, or one below it, from the cell's record.</param>
/// <param name="EndedByPerson">Of a <c>sub_flow</c> child: a person's choice ended it, with no step or expiry in between, from the cell's record.</param>
/// <param name="AnsweredByPerson">Of a <c>sub_flow</c> child: a person answered a question in it, from the cell's record.</param>
/// <param name="AssumptionsJson">Of a completed child: the wire list of what it assumed, from the cell's record.</param>
public sealed record DesktopChildResult(
    string InstanceId,
    string Outcome,
    string? ReasonCode = null,
    string? Message = null,
    string? StageId = null,
    string? DeferralsJson = null,
    string? FlowOutcome = null,
    string? Refusal = null,
    bool Stopped = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AssumptionsJson = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool EndedByPerson = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool AnsweredByPerson = false);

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

    [JsonPropertyName("origin")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Origin { get; init; }

    /// <summary>
    /// <c>run.finished</c> of a Desktop issue cycle: how the change was accepted
    /// (<c>judged</c> | <c>accepted_by_person</c> | <c>not_judged</c>); absent when it never was.
    /// </summary>
    [JsonPropertyName("acceptance")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Acceptance { get; init; }

    /// <summary>The Brain flow the run executes (absent on runs started before flow versions).</summary>
    [JsonPropertyName("flow_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowId { get; init; }

    /// <summary>The flow version the run is pinned to (absent on runs started before flow versions).</summary>
    [JsonPropertyName("flow_version")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? FlowVersion { get; init; }
}

/// <summary>Values of a receipt's <c>action_outcome</c> that a client sends only to a step that names them in <c>accepts_action_outcomes</c>.</summary>
public static class DesktopActionOutcomes
{
    /// <summary>A commit stage had nothing to commit. It never counts as done.</summary>
    public const string NothingToDo = "nothing_to_do";

    /// <summary>The reason of <see cref="NothingToDo"/>, in events and results. The client's note has the same name.</summary>
    public const string ReasonNothingToCommit = "git_action.nothing_to_commit";
}

/// <summary>Result of evaluating a receipt's lint check against the step's issued <c>accepts_checks_absent</c>.</summary>
public enum AbsentLintVerdict
{
    Passed,
    Absent,
    NeedsRevision,
    Contradiction,
    Missing,
}

/// <summary>Result of <see cref="DesktopChecksAbsent.Evaluate"/>.</summary>
public sealed record AbsentCheckEvaluation(
    AbsentLintVerdict LintVerdict,
    IReadOnlyList<string>? AcceptedAbsent);

/// <summary>
/// Closed check names (<c>build</c>, <c>lint</c>, <c>typecheck</c>) that a step may announce in
/// <c>accepts_checks_absent</c> and a receipt may report in <c>checks_absent</c> for a check
/// the project does not define. A check that is defined but whose command is missing or cannot
/// run is failed, or a missing tool; it is not absent.
/// </summary>
public static class DesktopChecksAbsent
{
    public const string Build = "build";
    public const string Lint = "lint";
    public const string Typecheck = "typecheck";
    public const string InvalidErrorCode = "invalid_checks_absent";
    public const int MaxItems = 16;

    /// <summary>Sentinel list returned by the JSON reader when <c>checks_absent</c> has a non-array or non-string shape.</summary>
    public static readonly List<string> InvalidSentinel = new() { string.Empty };

    public static readonly IReadOnlyList<string> Allowed = new[] { Build, Lint, Typecheck };

    public static bool IsAllowed(string? name) => name is Build or Lint or Typecheck;

    public static bool IsValid(IReadOnlyList<string>? names)
        => names is null || (names.Count <= MaxItems && names.All(IsAllowed));

    /// <summary>Deduplicated allowed names in order, or null when empty.</summary>
    public static List<string>? Normalize(IEnumerable<string>? names)
    {
        if (names is null) return null;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var result = new List<string>();
        foreach (var name in names)
        {
            if (IsAllowed(name) && seen.Add(name))
                result.Add(name);
        }
        return result.Count > 0 ? result : null;
    }

    /// <summary>The subset of <paramref name="checks"/> eligible for <c>accepts_checks_absent</c>, or null when empty.</summary>
    public static List<string>? ForChecks(IEnumerable<string>? checks) => Normalize(checks);

    /// <summary>
    /// Evaluates absent-check rules from the issued step's <c>accepts_checks_absent</c>,
    /// the receipt's <c>checks_absent</c>, and the receipt's <c>lint_passed</c> flag.
    /// </summary>
    public static AbsentCheckEvaluation Evaluate(
        IReadOnlyList<string>? issuedAccepts,
        IReadOnlyList<string>? reportedAbsent,
        bool? lintPassed)
    {
        List<string>? accepted = null;
        if (issuedAccepts is { Count: > 0 } && reportedAbsent is { Count: > 0 })
        {
            var issuedSet = new HashSet<string>(issuedAccepts.Where(IsAllowed), StringComparer.Ordinal);
            var seen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in reportedAbsent)
            {
                if (IsAllowed(name) && issuedSet.Contains(name) && seen.Add(name))
                    (accepted ??= new List<string>()).Add(name);
            }
        }

        var lintAcceptedAbsent = accepted?.Contains(Lint, StringComparer.Ordinal) == true;
        var verdict = lintPassed switch
        {
            false => AbsentLintVerdict.NeedsRevision,
            true => lintAcceptedAbsent ? AbsentLintVerdict.Contradiction : AbsentLintVerdict.Passed,
            null => lintAcceptedAbsent ? AbsentLintVerdict.Absent : AbsentLintVerdict.Missing,
        };
        return new AbsentCheckEvaluation(verdict, accepted);
    }

    /// <summary>Reads <c>accepts_checks_absent</c> from an issued step JSON; null when absent or empty.</summary>
    public static List<string>? ReadIssuedFromStep(string? stepJson) => ReadClosedArray(stepJson, "accepts_checks_absent");

    /// <summary>Reads <c>checks_absent</c> from a receipt JSON; null when absent or empty.</summary>
    public static List<string>? ReadFromReceipt(string? receiptJson) => ReadClosedArray(receiptJson, "checks_absent");

    /// <summary>Consumes the accepted absent-check list passed from <see cref="WaitForDesktopStepActivity"/> to the advance activity.</summary>
    public static IReadOnlyList<string> ConsumeAccepted(ActivityExecutionContext context)
    {
        if (!context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.AcceptedChecksAbsentProperty, out var raw))
            return Array.Empty<string>();
        var text = DesktopStepMailbox.ExtractString(raw);
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        return Normalize(text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            ?? (IReadOnlyList<string>)Array.Empty<string>();
    }

    private static List<string>? ReadClosedArray(string? json, string propertyName)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty(propertyName, out var arr)
                || arr.ValueKind != JsonValueKind.Array)
                return null;
            var seen = new HashSet<string>(StringComparer.Ordinal);
            var result = new List<string>();
            foreach (var entry in arr.EnumerateArray())
            {
                if (entry.ValueKind == JsonValueKind.String
                    && entry.GetString() is { } name
                    && IsAllowed(name)
                    && seen.Add(name))
                    result.Add(name);
            }
            return result.Count > 0 ? result : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>One plain sentence for a review brief naming the checks this project does not define; null when none.</summary>
    public static string? ReviewNote(IReadOnlyList<string>? absent)
    {
        var list = Normalize(absent);
        return list switch
        {
            null => null,
            [var one] => $"This project has no {one} command.",
            [var first, var second] => $"This project has no {first} or {second} command.",
            _ => $"This project has no {string.Join(", ", list.Take(list.Count - 1))}, or {list[^1]} command.",
        };
    }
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

    /// <summary>The run was started with a device / thread / request context (ids only; carries <c>origin</c>).</summary>
    public const string ContextBound = "run.context_bound";

    /// <summary>The owning seat went on with the run under a new token, after its computer lost the last answer. The run did not move.</summary>
    public const string Continued = "run.continued";

    /// <summary>The owning seat cancelled the run.</summary>
    public const string Cancelled = "run.cancelled";

    /// <summary>
    /// The cell closed a run no client came back to within <c>BrainCell:ParkedRunHours</c>
    /// (<c>cell_deadline</c> on the root, <c>parent_expired</c> on its children). Distinct from
    /// <see cref="HumanWaitExpired"/>: no person's question expired here.
    /// </summary>
    public const string ParkedExpired = "run.parked_expired";

    /// <summary>
    /// The cell skipped the <c>accept</c> stage because the client did not declare the
    /// <c>acceptance</c> capability: the change was not judged against its acceptance criteria.
    /// </summary>
    public const string AcceptanceNotJudged = "acceptance.not_judged";

    // Protocol v3 event kinds (D14-1).
    public const string Narration = "narration";
    public const string InterventionApplied = "intervention.applied";
    public const string InsistAcknowledged = "insist.acknowledged";
    public const string RunInterrupted = "run.interrupted";
    public const string StepSkipped = "step.skipped";

    /// <summary>The events before this one could not be read. The cell keeps them, and goes on in a new list that starts here.</summary>
    public const string HistoryIncomplete = "run.history_incomplete";

    /// <summary>A step hit a temporary error and is waiting on a durable backoff timer before retrying.</summary>
    public const string RetryScheduled = "step.retry_scheduled";

    /// <summary>The durable backoff timer fired and the step is ready for the client to retry.</summary>
    public const string RetryReady = "step.retry_ready";

    /// <summary>Automatic retries for a temporary error stopped (exhausted or Retry-After exceeded window).</summary>
    public const string RetryExhausted = "step.retry_exhausted";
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
        string? reasonCode = null,
        string? origin = null,
        long? waitedMs = null,
        string? acceptance = null)
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var now = time.GetUtcNow();
        var nextSeq = AppendTo(context.WorkflowExecutionContext.Properties, new DesktopRunEvent
        {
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
            Origin = origin,
            Acceptance = acceptance,
        }, LoggerOf(context), context.WorkflowExecutionContext.Id);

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
        if (origin is not null) data["origin"] = origin;
        if (acceptance is not null) data["acceptance"] = acceptance;
        if (PropertyText(context.WorkflowExecutionContext.Properties, DesktopStepMailbox.FlowIdProperty) is { } flowId) data["flowId"] = flowId;
        if (PropertyText(context.WorkflowExecutionContext.Properties, DesktopStepMailbox.FlowVersionProperty) is { } flowVersion) data["flowVersion"] = flowVersion;
        // How long the wait lasted: the event stream only (the Desktop ledger shape is unchanged).
        if (waitedMs is not null) data["waitedMs"] = waitedMs;

        var eventType = $"BRAIN.{kind.ToUpperInvariant()}";
        var anchor = TurnAnchor(context);
        var id = LedgerEventId(
            context.WorkflowExecutionContext.Id, anchor, eventType,
            stageId, fromStage, toStage, actionKey, actionOutcome,
            waitId, choice, answeredBy, outcome, reasonCode, origin, acceptance);
        AddToEventStream(context, eventType,
            outcome is "escalated" or "halted" ? "warning" : "info", now, stageId ?? toStage, data, id);
    }

    /// <summary>
    /// Writes one event to the tenant's event stream only (not the run ledger Desktop reads),
    /// e.g. <see cref="BrainWaitEvents"/>.
    /// </summary>
    public static void EmitToEventStream(
        ActivityExecutionContext context, string eventType, string? stageId, IReadOnlyDictionary<string, object?> data,
        string status = "info")
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var anchor = TurnAnchor(context);
        AddToEventStream(context, eventType, status, time.GetUtcNow(), stageId, new Dictionary<string, object?>(data),
            StreamEventId(context.WorkflowExecutionContext.Id, anchor, eventType, stageId, status, data));
    }

    private const string TurnAnchorKey = "Tamma:BrainCell:TurnAnchor";

    /// <summary>
    /// Captures the pre-turn saved bookmark id (or <c>"start"</c>) into transient properties
    /// before a wait activity writes a fresh bookmark into <see cref="DesktopStepMailbox.DirectiveProperty"/>.
    /// Because the anchor comes from the saved state before this turn, neither wall-clock time nor
    /// <c>run.continued</c> sequence increments affect event ids across retries.
    /// </summary>
    public static string AnchorTurn(ActivityExecutionContext context)
        => TurnAnchor(context);

    private static string TurnAnchor(ActivityExecutionContext context)
    {
        var transient = context.WorkflowExecutionContext.TransientProperties;
        if (transient.TryGetValue(TurnAnchorKey, out var existing) && existing is string cached)
            return cached;

        var props = context.WorkflowExecutionContext.Properties;
        var anchor = props.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
            && DesktopStepMailbox.Read(raw) is { BookmarkId: { Length: > 0 } bm }
            ? bm
            : "start";
        transient[TurnAnchorKey] = anchor;
        return anchor;
    }

    /// <summary>
    /// Deterministic UUID v5-style id derived from run, turn anchor (saved wait/step bookmark),
    /// event type, and meaningful content (choice, answeredBy, outcome, stage, etc.) — without
    /// timestamps or sequence counters. Replaying the exact same event produces the same id
    /// (dropped by the store); changing the answer after a kill (e.g. approve -&gt; decline)
    /// produces a distinct id so the effective answer is never silently dropped.
    /// </summary>
    public static Guid LedgerEventId(
        string instanceId,
        string turnAnchor,
        string eventType,
        string? stageId = null,
        string? fromStage = null,
        string? toStage = null,
        string? actionKey = null,
        string? actionOutcome = null,
        string? waitId = null,
        string? choice = null,
        string? answeredBy = null,
        string? outcome = null,
        string? reasonCode = null,
        string? origin = null,
        string? acceptance = null)
        => DeterministicGuid(string.Join('|',
            "ledger", instanceId, turnAnchor, eventType,
            stageId ?? "", fromStage ?? "", toStage ?? "",
            actionKey ?? "", actionOutcome ?? "",
            waitId ?? "", choice ?? "", answeredBy ?? "",
            outcome ?? "", reasonCode ?? "", origin ?? "", acceptance ?? ""));

    /// <summary>
    /// Deterministic UUID v5-style id for a stream-only brain event derived from run, turn anchor,
    /// event type, stage, status, and non-timing content keys (excluding <c>seq</c> and <c>*Ms</c>).
    /// </summary>
    public static Guid StreamEventId(
        string instanceId,
        string turnAnchor,
        string eventType,
        string? stageId = null,
        string? status = null,
        IReadOnlyDictionary<string, object?>? data = null)
    {
        var sb = new StringBuilder();
        sb.Append("stream|").Append(instanceId).Append('|').Append(turnAnchor)
          .Append('|').Append(eventType).Append('|').Append(stageId ?? "").Append('|').Append(status ?? "");
        if (data is { Count: > 0 })
        {
            foreach (var kv in data.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                if (kv.Key is "seq" or "waitedMs" or "timestamp" or "atMs"
                    || kv.Key.EndsWith("Ms", StringComparison.Ordinal))
                    continue;
                sb.Append('|').Append(kv.Key).Append('=').Append(kv.Value is null ? "" : JsonSerializer.Serialize(kv.Value, WireJson));
            }
        }
        return DeterministicGuid(sb.ToString());
    }

    private static Guid DeterministicGuid(string input)
    {
        var g = SHA256.HashData(Encoding.UTF8.GetBytes(input))[..16];
        g[7] = (byte)((g[7] & 0x0F) | 0x50); // version 5-style (name-based)
        g[8] = (byte)((g[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(g);
    }

    /// <summary>
    /// Ends a catalog run: <c>run.finished</c> in the ledger as ever, and the run's one end event in the
    /// tenant's stream (<see cref="BrainRunEndEvent"/>).
    /// </summary>
    public static void AppendRunEnd(ActivityExecutionContext context, string stageId, string outcome, string? reasonCode, string? flowOutcome)
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var props = context.WorkflowExecutionContext.Properties;
        AppendTo(props, new DesktopRunEvent
        {
            AtMs = time.GetUtcNow().ToUnixTimeMilliseconds(), Kind = DesktopRunEventKinds.RunFinished,
            StageId = stageId, Outcome = outcome, ReasonCode = reasonCode,
        }, LoggerOf(context), context.WorkflowExecutionContext.Id);
        props[BrainRunEndEvent.EndProperty] = flowOutcome ?? string.Empty;
        var end = BrainRunEndEvent.From(context.WorkflowExecutionContext.Id, props)!;
        end.ActivityId = context.Activity.Id;
        end.ActivityName = context.Activity.Name ?? context.Activity.Type;
        AddToEventStream(context, end);
    }

    /// <summary>Milliseconds since <paramref name="startedAtMs"/> (0 or less = not known → null).</summary>
    public static long? WaitedMs(ActivityExecutionContext context, long startedAtMs)
    {
        if (startedAtMs <= 0) return null;
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        return Math.Max(0, time.GetUtcNow().ToUnixTimeMilliseconds() - startedAtMs);
    }

    private static void AddToEventStream(
        ActivityExecutionContext context, string eventType, string status, DateTimeOffset now, string? stage,
        Dictionary<string, object?> data, Guid id)
    {
        AddToEventStream(context, new TammaEvent
        {
            Id = id,
            EventType = eventType,
            Status = status,
            Timestamp = now.UtcDateTime,
            ActivityId = context.Activity.Id,
            ActivityName = context.Activity.Name ?? context.Activity.Type,
            WorkflowInstanceId = context.WorkflowExecutionContext.Id,
            Data = data,
            Tags = new Dictionary<string, object?>
            {
                ["component"] = "brain-cell",
                ["stage"] = stage ?? string.Empty,
            },
        });
    }

    private static void AddToEventStream(ActivityExecutionContext context, TammaEvent tammaEvent)
    {
        var transient = context.WorkflowExecutionContext.TransientProperties;
        if (!transient.TryGetValue(EventDrain.EventsKey, out var existing) || existing is not List<TammaEvent> events)
        {
            events = new List<TammaEvent>();
            transient[EventDrain.EventsKey] = events;
        }
        events.Add(tammaEvent);
    }

    /// <summary>
    /// Appends <paramref name="ev"/> (its <c>Seq</c> is assigned here) to a persisted property bag.
    /// Used directly by the bridge for events that happen outside a running activity (cancel).
    /// </summary>
    private static string? PropertyText(IDictionary<string, object> props, string key)
        => props.TryGetValue(key, out var raw) && DesktopStepMailbox.ExtractString(raw) is { Length: > 0 } text ? text : null;

    public static uint AppendTo(IDictionary<string, object> props, DesktopRunEvent ev, ILogger? logger = null, string? instanceId = null)
    {
        var hasEvents = props.TryGetValue(DesktopStepMailbox.EventsProperty, out var value);
        var list = hasEvents ? TryReadPresent(value) : new List<DesktopRunEvent>();
        if (list is null)
        {
            // Never overwritten: that would lose the run's history.
            var kept = DesktopStepMailbox.UnreadableEventsProperty;
            for (var n = 2; props.ContainsKey(kept); n++) kept = $"{DesktopStepMailbox.UnreadableEventsProperty}:{n}";
            props[kept] = value ?? string.Empty;
            logger?.LogError("The stored events of instance {InstanceId} cannot be read. They are kept in {Property}; a new list starts", instanceId, kept);
            list = new() { new() { Seq = LastSeqIn(value) + 1u, AtMs = ev.AtMs, Kind = DesktopRunEventKinds.HistoryIncomplete } };
        }
        var nextSeq = list.Count == 0 ? 1u : list[^1].Seq + 1u;
        UpdateDoneActionsSummary(props, list, ev);
        if (list.Count >= DesktopStepMailbox.MaxEventsPerRun)
        {
            PromoteVisibleDoneActionsBeforeEviction(props, list);
            list.RemoveAt(0);
        }
        list.Add(ev with
        {
            Seq = nextSeq,
            FlowId = ev.FlowId ?? PropertyText(props, DesktopStepMailbox.FlowIdProperty),
            FlowVersion = ev.FlowVersion ?? PropertyText(props, DesktopStepMailbox.FlowVersionProperty),
        });
        props[DesktopStepMailbox.EventsProperty] = JsonSerializer.Serialize(list, WireJson);
        return nextSeq;
    }

    private static void PromoteVisibleDoneActionsBeforeEviction(IDictionary<string, object> props, List<DesktopRunEvent> existingEvents)
    {
        if (props.TryGetValue(DesktopStepMailbox.DoneActionsSummaryProperty, out var rawSummary))
        {
            var current = TryReadStringList(rawSummary);
            if (current is null) return;
            var merged = new SortedSet<string>(current, StringComparer.Ordinal);
            var initialCount = merged.Count;
            foreach (var prior in existingEvents)
                if (prior is { Kind: DesktopRunEventKinds.ActionOutcome, ActionOutcome: "done", ActionKey: { Length: > 0 } k })
                    merged.Add(k);
            if (merged.Count != initialCount)
                props[DesktopStepMailbox.DoneActionsSummaryProperty] = JsonSerializer.Serialize(merged, WireJson);
            return;
        }

        // Preserve visible done actions before evicting the oldest entry when the ledger is still complete from seq 1.
        if (existingEvents.Count > 0 && existingEvents[0].Seq == 1 && !props.ContainsKey(DesktopStepMailbox.UnreadableEventsProperty))
        {
            var merged = new SortedSet<string>(StringComparer.Ordinal);
            foreach (var prior in existingEvents)
                if (prior is { Kind: DesktopRunEventKinds.ActionOutcome, ActionOutcome: "done", ActionKey: { Length: > 0 } k })
                    merged.Add(k);
            props[DesktopStepMailbox.DoneActionsSummaryProperty] = JsonSerializer.Serialize(merged, WireJson);
        }
    }

    private static void UpdateDoneActionsSummary(IDictionary<string, object> props, List<DesktopRunEvent> existingEvents, DesktopRunEvent ev)
    {
        if (existingEvents.Count == 0 && !props.ContainsKey(DesktopStepMailbox.DoneActionsSummaryProperty))
            props[DesktopStepMailbox.DoneActionsSummaryProperty] = "[]";

        if (ev is not { Kind: DesktopRunEventKinds.ActionOutcome, ActionOutcome: "done", ActionKey: { Length: > 0 } doneKey })
            return;

        if (props.TryGetValue(DesktopStepMailbox.DoneActionsSummaryProperty, out var rawSummary))
        {
            var current = TryReadStringList(rawSummary);
            if (current is null) return;
            var merged = new SortedSet<string>(current, StringComparer.Ordinal) { doneKey };
            props[DesktopStepMailbox.DoneActionsSummaryProperty] = JsonSerializer.Serialize(merged, WireJson);
            return;
        }

        // Pre-existing run without a summary property: promote to a full summary only when the
        // existing ledger is demonstrably complete from sequence 1.
        if (existingEvents.Count == 0 || (existingEvents[0].Seq == 1 && !props.ContainsKey(DesktopStepMailbox.UnreadableEventsProperty)))
        {
            var merged = new SortedSet<string>(StringComparer.Ordinal) { doneKey };
            foreach (var prior in existingEvents)
                if (prior is { Kind: DesktopRunEventKinds.ActionOutcome, ActionOutcome: "done", ActionKey: { Length: > 0 } k })
                    merged.Add(k);
            props[DesktopStepMailbox.DoneActionsSummaryProperty] = JsonSerializer.Serialize(merged, WireJson);
        }
    }

    /// <summary>
    /// Reads the cumulative done-actions summary property if present. Returns <c>(false, null)</c> when
    /// absent (pre-summary run), <c>(true, list)</c> when readable, or <c>(true, null)</c> when unreadable.
    /// </summary>
    public static (bool Present, List<string>? Actions) TryReadDoneActionsSummary(WorkflowState state)
    {
        if (!state.Properties.TryGetValue(DesktopStepMailbox.DoneActionsSummaryProperty, out var raw))
            return (false, null);
        return (true, TryReadStringList(raw));
    }

    private static List<string>? TryReadStringList(object? value)
    {
        var json = DesktopStepMailbox.ExtractString(value);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<string>>(json, WireJson) is { } items && items.All(s => !string.IsNullOrWhiteSpace(s)) ? items : null; }
        catch (JsonException) { return null; }
    }

    public static List<DesktopRunEvent> ReadEvents(WorkflowState state, uint afterSeq = 0)
    {
        var all = ReadEvents(state.Properties);
        return afterSeq == 0 ? all : all.Where(e => e.Seq > afterSeq).ToList();
    }

    /// <summary>The same, or null when the property is present but blank or cannot be read.</summary>
    public static List<DesktopRunEvent>? TryReadEvents(WorkflowState state, uint afterSeq = 0)
    {
        var all = state.Properties.TryGetValue(DesktopStepMailbox.EventsProperty, out var raw)
            ? TryReadPresent(raw)
            : new List<DesktopRunEvent>();
        return afterSeq == 0 ? all : all?.Where(e => e.Seq > afterSeq).ToList();
    }

    /// <summary>True when an earlier part of the run's events could not be read and was set aside.</summary>
    public static bool IsHistoryIncomplete(WorkflowState state) => state.Properties.ContainsKey(DesktopStepMailbox.UnreadableEventsProperty);

    internal static List<DesktopRunEvent> ReadEvents(IDictionary<string, object> props)
        => (props.TryGetValue(DesktopStepMailbox.EventsProperty, out var raw) ? TryReadPresent(raw) : new List<DesktopRunEvent>()) ?? new();

    /// <summary>Reads a stored events property value; null when blank or unreadable.</summary>
    private static List<DesktopRunEvent>? TryReadPresent(object? value)
    {
        var json = DesktopStepMailbox.ExtractString(value);
        if (string.IsNullOrWhiteSpace(json)) return null;
        try { return JsonSerializer.Deserialize<List<DesktopRunEvent>>(json, WireJson) is { } all && all.All(e => e is not null) ? all : null; }
        catch (JsonException) { return null; }
    }

    /// <summary>The highest event number that can still be seen in a list that cannot be read, so a client that asks for events after its last one gets the new ones. 0 when none can.</summary>
    private static uint LastSeqIn(object? value)
        => System.Text.RegularExpressions.Regex.Matches(DesktopStepMailbox.ExtractString(value) ?? string.Empty, "\"seq\":([0-9]{1,8})(?![0-9])")
            .Select(m => uint.Parse(m.Groups[1].Value, System.Globalization.CultureInfo.InvariantCulture)).DefaultIfEmpty().Max();

    private static ILogger? LoggerOf(ActivityExecutionContext context)
        => context.GetService<ILoggerFactory>()?.CreateLogger(typeof(DesktopEventLedger));
}
