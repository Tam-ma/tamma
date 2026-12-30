using System.Diagnostics.CodeAnalysis;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Pending approval / decision wait tracked inside <see cref="DesktopCycleState"/>.
/// The workflow never decides approvals itself — it pauses with this typed request,
/// lets the Desktop answer via <c>/respond</c> (either automatically within the user's
/// automation level or after asking the user), and accepts either answer identically.
/// </summary>
public sealed record PendingHumanWait
{
    public PendingHumanWait() { }

    /// <summary>For a stored wait only: one from before <see cref="Purpose"/> has none, which must not stop its run.</summary>
    [JsonConstructor, SetsRequiredMembers]
    private PendingHumanWait(string waitId, string kind, string question, string? purpose = null)
        => (WaitId, Kind, Question, Purpose) = (waitId, kind, question, purpose);

    public required string WaitId { get; init; }

    /// <summary><c>question</c> | <c>plan_decision</c> | <c>action_approval</c> | <c>escalation</c>.</summary>
    public required string Kind { get; init; }

    /// <summary>What it is for (<see cref="WaitPurposes"/>). Every new wait says it; null on one that was stored before.</summary>
    public required string? Purpose { get; init; }

    public string? ReasonCode { get; init; }

    /// <summary>Never longer than the gateway takes (<see cref="WireText.FitQuestion"/>), however it was put together.</summary>
    public required string Question { get => _question; init => _question = WireText.FitQuestion(value); }
    private readonly string _question = string.Empty;
    public IReadOnlyList<DesktopWaitOption> Options { get; init; } = Array.Empty<DesktopWaitOption>();
    public string? ActionKey { get; init; }
    public int TimeoutSeconds { get; init; } = WaitForHumanResponseActivity.DefaultTimeoutSeconds;

    /// <summary>The open questions shown with the wait (<c>desktop-requirements</c> only).</summary>
    public IReadOnlyList<DesktopWaitQuestion>? Questions { get; init; }

    /// <summary>True when the requirements document went ahead on stated assumptions (<c>desktop-requirements</c> <c>approve</c>).</summary>
    public bool? Assumed { get; init; }

    /// <summary>Why the document went ahead on stated assumptions (<c>round_cap</c> | <c>no_new_questions</c> | <c>user_skipped</c> | <c>left_to_tamma</c>).</summary>
    public string? AssumptionReason { get; init; }

    /// <summary>Reason code to use if the user chooses <c>abort</c>.</summary>
    public string? OriginalReasonCode { get; init; }

    /// <summary>True when an answer that is not the person's may start one more round here (<see cref="AutomaticAnswers"/>).</summary>
    public bool? AutomaticRound { get; init; }

    /// <summary>Nothing here is for an automatic answer any more: the Orchestrator handed it over, or had nothing new to say (<see cref="AutomaticAnswers"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PersonOnly { get; init; }

    /// <summary>The Orchestrator chose to hand it to the person (<see cref="AutomaticAnswers.HandOver"/>). Then no client answers it without one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool HandedOver { get; init; }

    /// <summary>
    /// The same question for the person alone. No round without them is left, and nothing names an action: a client answers by itself
    /// only what does. An approval still says what it approves.
    /// </summary>
    public PendingHumanWait ForThePerson() => this with
    {
        PersonOnly = true,
        AutomaticRound = false,
        ActionKey = Kind == "action_approval" ? ActionKey : null,
        Options = Options.Select(o => o.ActionKey is null ? o : o with { ActionKey = null }).ToList(),
    };
}

/// <summary>
/// The cycle state a desktop workflow carries in one persisted variable between steps.
/// Immutable: every transition returns a new value.
/// </summary>
public sealed record DesktopCycleState
{
    /// <summary>Current stage, or a terminal marker (<see cref="DesktopCyclePolicy.Complete"/> / Escalate / Halt).</summary>
    public required string Stage { get; init; }
    public required bool IsChild { get; init; }
    public required string IssueJson { get; init; }

    /// <summary>Revision attempts per retry budget key (verify and repair share "verify").</summary>
    public IReadOnlyDictionary<string, int> Attempts { get; init; } = new Dictionary<string, int>();

    /// <summary>
    /// A stage that passed starts its count over, and a denied commit is a question. A run that started before this rule has it
    /// off and goes on as it began. Also off on v1, which cannot be asked.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProgressRules { get; init; }

    /// <summary>
    /// An automatic retry keeps the counts instead of starting them over; only the person's retry resets them (#910).
    /// A run started before this change has it off and keeps its old behaviour.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeepCountsOnAutoRetry { get; init; }

    /// <summary>The last result that was not accepted, as closed codes (stage, why),
    /// never the reply's text: a reworded reply is still the same result.</summary>
    public string? LastResultCode { get; init; }

    /// <summary>The result the person answered "continue" to. If that result comes back before
    /// its stage succeeds or another result comes in between, Tamma asks again at once instead of
    /// spending a new round of attempts on it (port of tamma-desktop #538).</summary>
    public string? AnsweredResultCode { get; init; }

    /// <summary>The result the Orchestrator already answered once (#910): if the exact same result returns again, only the person answers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SameResultAutoAnswered { get; init; }

    /// <summary>Steps handed out so far (each receipt counts one).</summary>
    public int Steps { get; init; }

    /// <summary>Children to spawn for the implement stage (0 = no fan-out).</summary>
    public int FanOutWidth { get; init; }

    /// <summary>The fan-out already ran once; a review revision re-implements in this instance.</summary>
    public bool FannedOut { get; init; }

    /// <summary>
    /// The task is code (root only): every implement pass runs <c>desktop-coding</c> as a child
    /// (one per fan-out part on the first pass, one with the revision notes after that).
    /// Docs, chore and other non-code tasks keep the single implement step.
    /// </summary>
    public bool DelegatesCoding { get; init; }

    /// <summary>Notes of the previous receipt or user answer, quoted into a revision brief.</summary>
    public string? LastNotes { get; init; }

    /// <summary>Who wrote <see cref="LastNotes"/>, when they are an answer; null when they come from a step or from Tamma.</summary>
    public string? LastNotesBy { get; init; }

    /// <summary>The answers and directions given at this run's questions, each with its author.</summary>
    public IReadOnlyList<SaidAtWait> Said { get; init; } = Array.Empty<SaidAtWait>();

    /// <summary>The current step re-does work the previous receipt did not get accepted.</summary>
    public bool IsRevision { get; init; }

    /// <summary>The last real stage before a terminal marker (the escalation's stage_id).</summary>
    public string? LastStage { get; init; }

    /// <summary>Non-null when the next activity must suspend on <see cref="WaitForHumanResponseActivity"/>.</summary>
    public PendingHumanWait? PendingWait { get; init; }

    /// <summary>Monotonic wait sequence for generating unique wait ids within this run.</summary>
    public int WaitSeq { get; init; }

    /// <summary>How many times the person answered a "not done" question on this work (a count, not a limit).</summary>
    public int HumanEscalations { get; init; }

    /// <summary>
    /// A stage ran out of attempts and the cycle went back to plan. Cleared when the person answers.
    /// While set, the next stage that runs out of attempts asks the person instead of planning again.
    /// </summary>
    public bool Replanned { get; init; }

    /// <summary>
    /// Wait timeout in seconds. Default: no timeout, a question waits until it is answered.
    /// A number comes only from the activity in Studio or a <c>wait-timeout:N</c> label.
    /// </summary>
    public int HumanWaitTimeoutSeconds { get; init; } = WaitForHumanResponseActivity.NoTimeout;

    /// <summary>True once a plan decision wait has been approved.</summary>
    public bool PlanApproved { get; init; }

    /// <summary>The person sent a plan back: every later one waits for them, until they approve one.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool PlanRefusedByPerson { get; init; }

    /// <summary>The person sent the finished work back at final acceptance: the next one that passes waits for them too.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AcceptanceRefusedByPerson { get; init; }

    /// <summary>The person's words in <see cref="LastNotes"/> are followed by the pointer to the gaps the acceptance check found.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GapsBesideWords { get; init; }

    /// <summary>The actions the person wanted a change before: the next approval of each is theirs, whether the work changed or not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SentBackActions { get; init; }

    /// <summary>Action key most recently approved via <c>/respond</c>, stamped onto the re-issued step brief.</summary>
    public string? ApprovedActionKey { get; init; }

    /// <summary>The person can ask for a change at an approval, and a subtask asks for its own approvals (<see cref="BrainCell.ApprovalChanges"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApprovalChanges { get; init; }

    /// <summary>The change the person asked for at an approval, until the stage that makes it is done.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApprovalRework? Rework { get; init; }

    /// <summary>Negotiated client protocol version (<c>v1</c> | <c>v2</c> | <c>v3</c>). v1 never sees <c>await_human</c> or delivery stages.</summary>
    public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;

    /// <summary>
    /// The client declared the <c>acceptance</c> capability at start: it runs the accept stage and
    /// reports acceptance counts. False (every client today): review goes straight to delivery and
    /// the run records <c>acceptance.not_judged</c>. Not a weaker accept: when true, the accept
    /// guard is unchanged.
    /// </summary>
    public bool AcceptanceSupported { get; init; }

    /// <summary>
    /// How the change was accepted, once it was: <see cref="DesktopCyclePolicy.AcceptanceJudged"/>
    /// (the client's counts passed the guard), <see cref="DesktopCyclePolicy.AcceptanceAcceptedByPerson"/>
    /// (a person chose to accept at the gaps question) or <see cref="DesktopCyclePolicy.AcceptanceNotJudged"/>
    /// (the client cannot report acceptance, so accept was skipped). Null until then. Carried on
    /// <c>run.finished</c> so a judged success can be told from an unjudged one.
    /// </summary>
    public string? Acceptance { get; init; }

    /// <summary>True once <c>open_pull_request</c> succeeded, so a later denied <c>merge</c> still finishes as delivered.</summary>
    public bool DeliveredViaPr { get; init; }

    /// <summary>The person skipped or denied push/pull request and chose local merge; survives rework.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool LocalDeliveryOnly { get; init; }

    /// <summary>The review→implement loop (progress rule, <see cref="DesktopReviewProgress"/>): a review
    /// with finding ids that sends progressing work back spends no review attempt.</summary>
    public ReviewLoop? ReviewLoop { get; init; }

    /// <summary>The runaway guard for that loop (config; a last resort, not the normal stop).</summary>
    public int MaxReviewRounds { get; init; } = DesktopReviewProgress.DefaultMaxRounds;

    /// <summary>v1 step budget, from the flow definition (default <see cref="DesktopCyclePolicy.MaxSteps"/>).</summary>
    public int StepBudget { get; init; } = DesktopCyclePolicy.MaxSteps;

    /// <summary>Retry budget per stage, from the flow definition; a stage not listed keeps <see cref="DesktopCyclePolicy.MaxRetriesFor(string)"/>.</summary>
    public IReadOnlyDictionary<string, int>? StageRetries { get; init; }

    /// <summary>Labels that ask for fan-out, from the flow definition; null keeps <see cref="DesktopCyclePolicy.DefaultFanOutLabels"/>.</summary>
    public IReadOnlyList<string>? FanOutLabels { get; init; }

    /// <summary>The open settle of a stuck review loop (v2 root), or the last one; null when none ran.</summary>
    public ReviewSettle? Settle { get; init; }

    /// <summary>Directions the Orchestrator gave at a stuck review loop (it may give one; then done or the person).</summary>
    public int SettleExtraRounds { get; init; }

    /// <summary>The direction the stuck review loop carries on with (Orchestrator or person), kept in later briefs.</summary>
    public string? LoopDirection { get; init; }

    /// <summary>Who gave <see cref="LoopDirection"/>.</summary>
    public string? LoopDirectionBy { get; init; }

    /// <summary>The review's open findings were deferred: known_issue | tech_debt (null when not).</summary>
    public string? DeferredAs { get; init; }

    /// <summary>With <see cref="DeferredAs"/>: backlog | fix_next.</summary>
    public string? FixWhen { get; init; }

    /// <summary>With <see cref="DeferredAs"/>: orchestrator | person.</summary>
    public string? DeferredBy { get; init; }

    /// <summary>The client declared the <c>file_issue</c> capability (v2 only): a deferral is filed as a tracker issue.</summary>
    public bool FileIssueSupported { get; init; }

    /// <summary>Tells this run's issue apart from another's (<see cref="DesktopFileIssue.RunMarkOf(Elsa.Workflows.ActivityExecutionContext)"/>). Set from the running flow each time, never saved.</summary>
    [JsonIgnore]
    public string? RunMark { get; init; }

    /// <summary>The deferral's tracker issue: planned, filed or not filed (<see cref="DesktopFileIssue"/>).</summary>
    public DesktopFiling? Filing { get; init; }

    /// <summary>Where the cycle goes once the <c>file_issue</c> step is done (accept, or delivery).</summary>
    public string? AfterFilingStage { get; init; }

    /// <summary>Deferrals carried up from finished child runs (the cell's record, read at fan-in).</summary>
    public IReadOnlyList<DeferralResult> ChildDeferrals { get; init; } = Array.Empty<DeferralResult>();

    /// <summary>Checks the project did not define at the latest verification.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? ChecksAbsent { get; init; }

    public string? ReasonCode { get; init; }
    public string? Message { get; init; }

    [JsonIgnore]
    public bool IsAtLeastV2 => BrainCellProtocolVersion.IsAtLeastV2(ProtocolVersion);

    [JsonIgnore]
    public bool IsV3 => BrainCellProtocolVersion.IsAtLeastV3(ProtocolVersion);

    [JsonIgnore]
    public bool IsTerminal => DesktopCyclePolicy.IsTerminalStage(Stage);
}

/// <summary>
/// The deterministic rules of the desktop issue cycle (and its <c>desktop-subtask</c> child):
/// which step each stage hands out, and where each receipt or approval response leads.
/// Pure — the Elsa workflow is a serializable Flowchart of registered activities around it.
///
/// <code>
/// root (v1): plan → implement (or fan-out) → verify ⇄ repair → sync → review → accept → complete
/// root (v2): plan → implement (or fan-out) → verify ⇄ repair → sync → review → accept → push → open_pull_request → merge → complete
/// sync brings the branch up to date with its base; a receipt with "changed": true goes back to verify.
/// accept: final acceptance on the computer. Gaps (needs_revision) → implement, on the review
///   budget. The gap list stays in the run folder; the cell sees only outcomes and counts.
///   A succeeded receipt counts only with criteria > 0 and 0 unmet and 0 untested.
///   Only a client that declared the "acceptance" capability at start gets the accept step.
///   For any other client review goes straight to delivery (v2) or complete (v1), and the run
///   records acceptance.not_judged: no client can be stuck on a step it cannot report.
/// child    : implement → verify ⇄ repair → complete
/// Per-action receipt outcomes (v2):
///   Done (Succeeded) → advance to next stage
///   NeedsApproval    → pause on durable Elsa bookmark (await_human) with {id, label} options. With approval_changes
///     (<see cref="ApprovalChanges"/>) one of them is request_changes: a commit's stage works again; push, open_pull_request
///     and merge go → repair → verify → sync → review → accept → push, with a new approval. A child then asks too.
///   Denied           → stage fallback (push/open_pull_request → merge; merge → complete if PR opened, else not_delivered)
/// Work does not end unfinished on its own (v2 root). The only ends are complete, the person
/// stopping it (abort at a question, or cancel), and a delivery action the person's rules deny:
///   step not done (needs_revision / failed) → the stage that can fix it, with what failed
///   same stage out of attempts (<see cref="MaxRetriesFor(DesktopCycleState, string)"/>) → back to plan with the failure history
///     (a plan step or a delivery action that keeps failing asks the person directly)
///   a delivery whose change is no longer the verified one (needs_revision) → verify, on the verify
///     budget, then sync, review and delivery again; out of that budget → ask the person
///   out of attempts again after that re-plan → ask the person (await_human); the answer goes
///     into the next brief, the counters start over, and the cycle carries on
///   blocked → ask the person, carry on from the answer
///   a fan-out child escalated → ask the person (child_escalated) with the child's reason and the
///     stage it stopped at, instead of a new child that starts again at design; retry implements
///     again with the answer. A failed fan-in with no escalated child implements again (same ladder);
///     a halted child (the person cancelled it) still ends the parent with child_not_completed
///   no step cap, and a question waits until answered (no timeout unless one was set)
/// review → implement is a progress loop (<see cref="DesktopReviewProgress"/>): it carries on while
///   each round clears findings; the first round without progress tries a different approach; stuck
///   (or the runaway guard) goes to settle_orchestrator: the Orchestrator gives a direction (implement),
///   re-plans (plan), defers the findings as a known issue or tech debt (then accept / delivery), or
///   asks the person. Its choice runs as an action_approval at review.settle.*, so the run's dial
///   decides whether it has the authority; otherwise the person chooses.
/// v1 clients cannot be asked: they keep the old ends (retries_exhausted, step_failed, blocked,
///   child_not_completed, step_budget_exhausted). A desktop-subtask child also still ends when it
///   is out of attempts or blocked; its parent carries on from there.
/// The gateway closing a run whose client was away for the whole suspension window still ends it
///   (wait_expired / run_expired).
/// </code>
/// </summary>
public static class DesktopCyclePolicy
{
    public const string RootWorkflowId = "desktop-issue-cycle";

    /// <summary>The reason code of a question asked because the result right after the person's
    /// answer was the same as the one they answered.</summary>
    public const string SameResultAfterAnswer = "same_result_after_answer";
    public const string ChildWorkflowId = "desktop-subtask";

    /// <summary>The reason code of the question asked when the change to deliver keeps being another one than was verified.</summary>
    public const string UnverifiedChange = "unverified_change";

    /// <summary>
    /// The questions only a person answers directly with HTTP 400 (safety floors that never go through Orchestrator retry).
    /// Runs started before #913 (<paramref name="keepCountsOnAutoRetry"/> = <c>false</c>) keep the older rule where
    /// <see cref="SameResultAfterAnswer"/> in the issue cycle is also rejected with 400 for non-user answers.
    /// For new runs, the Orchestrator may answer <see cref="SameResultAfterAnswer"/> once and then the wait is marked
    /// <see cref="PendingHumanWait.PersonOnly"/> (handed over via <see cref="AutomaticAnswers.HandOver"/> on released Desktops).
    /// In <c>desktop-coding</c> it is the test change that was refused twice. In all of them, that a denied commit is made after all.
    /// </summary>
    public static bool OnlyAPersonAnswers(string workflowId, string? reasonCode, bool keepCountsOnAutoRetry = true)
        => workflowId switch
        {
            RootWorkflowId or ChildWorkflowId => reasonCode is UnverifiedChange or CommitDenied or AcceptanceReview
                || (!keepCountsOnAutoRetry && reasonCode == SameResultAfterAnswer),
            DesktopCodingPolicy.WorkflowId => reasonCode is DesktopCodingPolicy.RedTestsEdited or CommitDenied,
            DesktopDebugPolicy.WorkflowId => reasonCode is CommitDenied,
            _ => false,
        };

    public const string Plan = "plan";
    public const string Implement = "implement";
    public const string Verify = "verify";
    public const string Repair = "repair";
    public const string Sync = "sync";
    public const string Review = "review";
    public const string Accept = "accept";
    public const string Push = "push";
    public const string OpenPr = "open_pull_request";
    public const string Merge = "merge";

    /// <summary>The client files the deferred review findings as a tracker issue (v2 with <c>file_issue</c>).</summary>
    public const string FileIssue = DesktopFileIssue.Stage;

    /// <summary>The Orchestrator decides how a stuck review loop goes on (v2 root only).</summary>
    public const string SettleOrchestrator = DesktopReviewSettle.OrchestratorStage;

    public const string Complete = "@complete";
    public const string NotDelivered = "@not_delivered";
    public const string Escalate = "@escalate";
    public const string Halt = "@halt";

    /// <summary>Ceiling on receipts per instance for v1 clients only. v2 work has no step cap.</summary>
    public const int MaxSteps = 40;

    public const int DefaultFanOutWidth = 2;
    public const int MaxFanOutWidth = 8; // tamma-brain MAX_PENDING_CHILDREN

    /// <summary>Safety ceilings the flow definition cannot raise past.</summary>
    public const int MaxStepBudget = 500;
    public const int MaxStageRetries = 10;

    /// <summary>Labels that ask for fan-out when the flow definition names none.</summary>
    public static readonly IReadOnlyList<string> DefaultFanOutLabels = new[] { "fanout", "epic", "tamma:fanout" };

    public static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);

    public static bool IsTerminalStage(string stage) => stage is Complete or NotDelivered or Escalate or Halt;

    // ── Start ───────────────────────────────────────────────────────────

    public static DesktopCycleState Initial(
        string issueJson,
        bool isChild,
        int defaultHumanWaitTimeoutSeconds = WaitForHumanResponseActivity.NoTimeout,
        string? protocolVersion = null,
        bool acceptanceSupported = false,
        int maxReviewRounds = DesktopReviewProgress.DefaultMaxRounds,
        bool fileIssueSupported = false,
        int stepBudget = MaxSteps,
        int fanOutDefaultWidth = DefaultFanOutWidth,
        IReadOnlyList<string>? fanOutLabels = null,
        IReadOnlyDictionary<string, int>? stageRetries = null,
        bool approvalChanges = false,
        bool keepCountsOnAutoRetry = true)
    {
        var issue = ParseIssue(issueJson);
        var defaultTimeout = defaultHumanWaitTimeoutSeconds > 0
            ? Math.Clamp(defaultHumanWaitTimeoutSeconds, 1, WaitForHumanResponseActivity.MaxTimeoutSeconds)
            : WaitForHumanResponseActivity.NoTimeout;
        var labelTimeout = WaitTimeoutSecondsFor(issue.Labels);
        var normalizedProtocol = BrainCellProtocolVersion.Normalize(protocolVersion);

        return new DesktopCycleState
        {
            Stage = isChild ? Implement : Plan,
            IsChild = isChild,
            IssueJson = BrainCellWire.Serialize(issue),
            SentBackActions = isChild && issue.CommitSentBack ? With(null, "commit") : null,
            FanOutWidth = isChild ? 0 : FanOutWidthFor(issue.Labels, fanOutLabels, fanOutDefaultWidth),
            DelegatesCoding = !isChild && DesktopCodingPolicy.IsCodeTask(issue.Labels),
            HumanWaitTimeoutSeconds = labelTimeout ?? defaultTimeout,
            ProtocolVersion = normalizedProtocol,
            ProgressRules = BrainCellProtocolVersion.IsAtLeastV2(normalizedProtocol),
            KeepCountsOnAutoRetry = keepCountsOnAutoRetry,
            ApprovalChanges = approvalChanges && BrainCellProtocolVersion.IsAtLeastV2(normalizedProtocol),
            AcceptanceSupported = acceptanceSupported,
            FileIssueSupported = fileIssueSupported,
            MaxReviewRounds = DesktopReviewProgress.ClampMaxRounds(maxReviewRounds),
            StepBudget = Math.Clamp(stepBudget, 1, MaxStepBudget),
            StageRetries = stageRetries?.ToDictionary(kv => kv.Key, kv => Math.Clamp(kv.Value, 0, MaxStageRetries), StringComparer.Ordinal),
            FanOutLabels = fanOutLabels?.Select(l => l.Trim().ToLowerInvariant()).ToList(),
        };
    }

    /// <summary>
    /// Fan-out is opt-in per issue: label <c>fanout</c>, <c>epic</c> or <c>tamma:fanout</c>
    /// gives <see cref="DefaultFanOutWidth"/> children; <c>fanout:N</c> asks for N (2..8).
    /// </summary>
    public static int FanOutWidthFor(IEnumerable<string> labels)
        => FanOutWidthFor(labels, fanOutLabels: null, DefaultFanOutWidth);

    /// <summary>
    /// <see cref="FanOutWidthFor(IEnumerable{string})"/> with the flow definition's fan-out labels and
    /// default width (clamped to 2..<see cref="MaxFanOutWidth"/>, the gateway's limit).
    /// </summary>
    public static int FanOutWidthFor(IEnumerable<string> labels, IReadOnlyList<string>? fanOutLabels, int defaultWidth)
    {
        var asks = fanOutLabels ?? DefaultFanOutLabels;
        var floor = Math.Clamp(defaultWidth, 2, MaxFanOutWidth);
        var width = 0;
        foreach (var raw in labels)
        {
            var label = raw.Trim().ToLowerInvariant();
            if (asks.Contains(label, StringComparer.Ordinal))
                width = Math.Max(width, floor);
            else if (label.StartsWith("fanout:", StringComparison.Ordinal)
                     && int.TryParse(label["fanout:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                width = Math.Max(width, Math.Clamp(n, DefaultFanOutWidth, MaxFanOutWidth)); // an explicit width wins over the default
        }
        return width;
    }

    /// <summary>Optional per-issue wait timeout override via <c>wait-timeout:N</c> label (1..86400s).</summary>
    public static int? WaitTimeoutSecondsFor(IEnumerable<string> labels)
    {
        foreach (var raw in labels)
        {
            var label = raw.Trim().ToLowerInvariant();
            if (label.StartsWith("wait-timeout:", StringComparison.Ordinal)
                && int.TryParse(label["wait-timeout:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var seconds)
                && seconds >= 1)
                return Math.Clamp(seconds, 1, WaitForHumanResponseActivity.MaxTimeoutSeconds);
        }
        return null;
    }

    public static bool RequiresPlanDecision(IEnumerable<string> labels)
        => labels.Any(raw => raw.Trim().ToLowerInvariant() is "plan-approval" or "require-plan-approval" or "plan-decision");

    /// <summary>Default action key requested by a stage (null when a stage has no git/delivery action).</summary>
    public static string? ActionKeyForStage(string stage) => stage switch
    {
        Implement or Repair => "commit",
        Push => "push",
        OpenPr => "open_pull_request",
        Merge => "merge",
        _ => null,
    };

    /// <summary>Stages whose action may be skipped by the caller/user (e.g. skipping remote PR to merge locally).</summary>
    public static bool IsSkippableActionStage(string stage) => stage is Push or OpenPr;

    // ── What the current stage hands out ────────────────────────────────

    /// <summary>
    /// True when the current stage is the fan-out: root implement of a code task (every pass), or
    /// root implement, first pass, opted in to fan-out. A commit the person let through after all, or wants changed first, is the
    /// run's own step: a new coding run would start again at the design.
    /// </summary>
    public static bool IsFanOutStage(DesktopCycleState s)
        => !s.IsChild && s.Stage == Implement && s.PendingWait is null && s.Rework is null
           && ((s.DelegatesCoding && s.ApprovedActionKey != "commit") || (s.FanOutWidth > 0 && !s.FannedOut));

    /// <summary>The child requests of a fan-out stage, as the mailbox JSON (null otherwise).</summary>
    public static string? FanOutJsonFor(DesktopCycleState s)
    {
        if (!IsFanOutStage(s)) return null;
        var issue = ParseIssue(s.IssueJson);
        if (s.DelegatesCoding)
            return JsonSerializer.Serialize(CodingRequests(s, issue), DesktopStepMailbox.Json);
        var soFar = PersonsTexts(s, withLast: true) is { Count: > 0 } texts ? texts : null;
        var requests = Enumerable.Range(1, s.FanOutWidth).Select(k =>
        {
            var prefix = $"Implement part {k} of {s.FanOutWidth} of the accepted plan for this issue. "
                         + "Change only what this part needs and keep the other parts' work intact.\n\n";
            var childIssue = new IssueContext
            {
                Title = WireText.CutTitle(DesktopRequest.Titled($"Part {k}/{s.FanOutWidth}", issue), 256),
                Summary = SummaryOf(issue, prefix),
                Labels = issue.Labels.Where(l => FanOutWidthFor(new[] { l }, s.FanOutLabels, DefaultFanOutWidth) == 0).ToList(),
                Language = issue.Language,
                Assumptions = issue.Assumptions,
                OriginalRequest = CutOff(issue, prefix),
                PersonSaid = soFar,
                CommitSentBack = s.SentBackActions?.Contains("commit") == true,
            };
            return new DesktopChildRequest(ChildWorkflowId, ChildRoleOf(ChildWorkflowId), BrainCellWire.Serialize(childIssue));
        }).ToList();
        return JsonSerializer.Serialize(requests, DesktopStepMailbox.Json);
    }

    /// <summary>The role a child of the issue cycle starts with.</summary>
    public static string ChildRoleOf(string workflowId) => workflowId == DesktopCodingPolicy.WorkflowId ? "planner" : "implementer";

    /// <summary>
    /// The <c>desktop-coding</c> children of a code task's implement stage: one per fan-out part on
    /// the first pass (one when not fanned out), and one carrying the revision notes after a
    /// review or acceptance sent the work back. The task's kind labels go along; fan-out labels do not.
    /// </summary>
    private static List<DesktopChildRequest> CodingRequests(DesktopCycleState s, IssueContext issue)
    {
        var labels = issue.Labels.Where(l => FanOutWidthFor(new[] { l }, s.FanOutLabels, DefaultFanOutWidth) == 0).ToList();
        DesktopChildRequest Request(string title, string prefix, bool revision = false, List<string>? personSaid = null, bool crowded = false)
            => new(DesktopCodingPolicy.WorkflowId, ChildRoleOf(DesktopCodingPolicy.WorkflowId), BrainCellWire.Serialize(new IssueContext
            {
                Title = WireText.CutTitle(title, 256),
                Summary = SummaryOf(issue, prefix),
                Labels = revision ? labels.Append(DesktopCodingPolicy.RevisionLabel).ToList() : labels,
                Language = issue.Language,
                Assumptions = issue.Assumptions,
                OriginalRequest = crowded && !string.IsNullOrWhiteSpace(issue.Summary) ? issue.Summary : CutOff(issue, prefix),
                PersonSaid = personSaid,
                CommitSentBack = s.SentBackActions?.Contains("commit") == true,
            }));

        if ((s.FannedOut || s.IsRevision) && PersonsWords(s) is { } words)
            return new List<DesktopChildRequest>
            {
                Request(DesktopRequest.Titled("Revise", issue),
                    "The previous change was not accepted. Do what the person wrote, with tests where it changes behaviour, and change nothing else."
                    + (words.Gaps ? " " + AcceptGapsToo : string.Empty) + "\n"
                    + DirectionForPart(s) + "\n", revision: true, personSaid: PersonsTexts(s, withLast: false).Append(words.Text).ToList()),
            };
        if (s.FannedOut || s.IsRevision)
        {
            // The direction comes first: what has no room at the end is a step's text, and says so. The request then stands by itself.
            var crowded = false;
            var intro = "The previous change was not accepted. Fix every finding below, with tests where the finding changes behaviour, and change nothing else.\n"
                        + DirectionForPart(s);
            var said = PersonsTexts(s, withLast: true);
            if (!string.IsNullOrWhiteSpace(s.LastNotes))
            {
                intro += $"\n{(s.LastNotesBy is null ? "Findings to address" : $"Answer from the {DesktopAuthors.Name(s.LastNotesBy)}")}:\n\n";
                var quote = DesktopAuthors.QuoteIn(s.LastNotes, MaxSummaryChars - WireText.Length(intro) - 2);
                crowded = quote != DesktopAuthors.Quote(s.LastNotes);
                intro += quote;
            }
            return new List<DesktopChildRequest>
            {
                Request(DesktopRequest.Titled("Revise", issue), intro + "\n\n", revision: true, personSaid: said.Count > 0 ? said : null, crowded: crowded),
            };
        }
        // What the person wrote about the plan goes to every part of the first pass too.
        var soFar = PersonsTexts(s, withLast: true) is { Count: > 0 } texts ? texts : null;
        if (s.FanOutWidth == 0)
            return new List<DesktopChildRequest> { Request(DesktopRequest.TitleOf(issue), string.Empty, personSaid: soFar) };
        return Enumerable.Range(1, s.FanOutWidth).Select(k => Request(
            DesktopRequest.Titled($"Part {k}/{s.FanOutWidth}", issue),
            $"Implement part {k} of {s.FanOutWidth} of the accepted plan for this issue. "
            + "Change only what this part needs and keep the other parts' work intact.\n\n", personSaid: soFar)).ToList();
    }

    /// <summary>What the person wrote about the previous result, whole, and whether the acceptance check found gaps besides; null when the notes are not theirs.</summary>
    private static (string Text, bool Gaps)? PersonsWords(DesktopCycleState s)
        => s.LastNotesBy != DesktopLoopSettle.ByPerson || string.IsNullOrWhiteSpace(s.LastNotes) ? null
            : (s.GapsBesideWords ? s.LastNotes[..^GapNoteAfterWords.Length] : s.LastNotes, s.GapsBesideWords);

    /// <summary>Everything the person wrote so far, oldest first, with their direction whole. A part gets it as theirs, apart from its instructions.</summary>
    private static List<string> PersonsTexts(DesktopCycleState s, bool withLast)
    {
        var last = withLast ? -1 : s.Said.ToList().FindLastIndex(w => w is { By: DesktopLoopSettle.ByPerson, Text: not null });
        return DesktopAuthors.PersonsTexts(null, s.Said.Where((_, i) => i != last), s.LoopDirection, s.LoopDirectionBy);
    }

    private static bool IsPersonsDirection(DesktopCycleState s)
        => s.LoopDirectionBy == DesktopLoopSettle.ByPerson && !string.IsNullOrWhiteSpace(s.LoopDirection) && !DesktopLoopSettle.IsTammasSentence(s.LoopDirection);

    private static string DirectionForPart(DesktopCycleState s)
        => IsPersonsDirection(s) ? "\nThe person gave a direction for this work. It is under \"What the person wrote\": keep to it, except where they wrote something newer.\n"
            : DesktopLoopSettle.DirectionSection(s.LoopDirection, s.LoopDirectionBy, notes: null);

    /// <summary>A part's instructions and the request, which is there whole or named: <see cref="CutOff"/> has it then.</summary>
    private static string SummaryOf(IssueContext issue, string prefix)
    {
        const string below = "The request is below, as the original request.";
        return CutOff(issue, prefix) is null ? prefix + DesktopRequest.TextOf(issue)
            : DesktopRequest.IsOnComputer(issue) || WireText.Length(prefix) + below.Length > MaxSummaryChars ? prefix : prefix + below;
    }

    /// <summary>The request, when a child's instructions leave no room for all of it in its summary. The reviewers there need it whole.</summary>
    private static string? CutOff(IssueContext issue, string prefix)
        => WireText.Length(prefix) + WireText.Length(DesktopRequest.TextOf(issue)) > MaxSummaryChars ? DesktopRequest.TextOf(issue) : null;

    private const int MaxSummaryChars = 4_000;

    /// <summary>The wire <c>InternalStep</c> JSON for the current stage (null for fan-out / wait / terminal).</summary>
    public static string? StepJsonFor(DesktopCycleState s)
        => s.IsTerminal || s.PendingWait is not null || IsFanOutStage(s) ? null : BrainCellWire.Serialize(StepFor(s));

    /// <summary>Checks that the verify stage accepts as absent on projects that do not define them.</summary>
    public static readonly IReadOnlyList<string> VerifyAcceptsChecksAbsent =
        new[] { DesktopChecksAbsent.Build, DesktopChecksAbsent.Lint };

    public static InternalStep StepFor(DesktopCycleState s)
    {
        if (s.Stage == FileIssue && s.Filing is { } filing) return DesktopFileIssue.StepFor(filing);
        if (s.Stage == SettleOrchestrator && s.Settle is { } settle)
            return DesktopReviewSettle.StepFor("Issue cycle", s.Stage, settle, ReviewLabel, 1);
        var issue = ParseIssue(s.IssueJson);
        var attempt = s.IsRevision
            ? Math.Max(1, s.Attempts.Values.DefaultIfEmpty(0).Max())
            : 0;
        var (role, tier, maxRetries, goal, checks, calls) = s.Stage switch
        {
            Plan => (BrainRole.Planner, ModelTier.Frontier, (byte)2,
                "Read the code the issue touches and write an implementation plan: the files to change, the order, and how each change is tested." + DesktopAssumptions.RecordRule,
                new List<string> { "plan lists every file to change", "plan names the tests that prove the change" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, new[] { "read", "grep", "glob" }),
                }),
            Implement => (BrainRole.Implementer, ModelTier.Balanced, (byte)3,
                (s.IsChild
                    ? "Implement this part of the plan. Keep the change small and add or update tests for it."
                    : "Implement the plan. Keep the change small and add or update tests for it.")
                + DesktopAssumptions.RecordRule,
                new List<string> { "code compiles", "new behaviour is covered by tests" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced,
                        new[] { "read", "grep", "glob", "edit", "write", "bash" }),
                    new ExactCall.GitAction("commit"),
                }),
            Verify => (BrainRole.Tester, ModelTier.Balanced, (byte)3,
                "Run the build, the tests and the linter, and report each result." + DesktopAssumptions.CheckRule,
                new List<string> { "build passes", "tests pass", "lint passes" },
                new List<ExactCall> { new ExactCall.VerifyGate("verify", new[] { "build", "test", "lint" }) }),
            Repair => (BrainRole.Repairer, ModelTier.Balanced, (byte)3,
                s.Rework is null && RepairsConflict(s)
                    ? "Merge the base branch in and resolve the conflicts the way the person said, without weakening any test, and commit the merge."
                    : s.Rework is null && s.LastResultCode?.EndsWith("|" + DoneChecksFailed, StringComparison.Ordinal) == true
                    ? "Repair exactly what the check before the delivery found missing, without weakening any test."
                    : s.Rework is null
                    ? "Verification failed. Find the cause from the reported failures and fix it without weakening any test."
                    : "The work was verified and reviewed, and the person wants something changed first. Make that change without weakening any test.",
                new List<string> { RepairsConflict(s) ? "the base branch is merged in and no conflict marker remains" : s.Rework is null ? "the reported failures are fixed" : "what the person asked for is done, and nothing else changed", "no test was deleted or skipped" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Repairer, ModelTier.Balanced,
                        new[] { "read", "grep", "glob", "edit", "write", "bash" }),
                    new ExactCall.GitAction("commit"),
                }),
            Sync => (BrainRole.Implementer, ModelTier.Balanced, (byte)2,
                "Bring the branch up to date with its base branch: fetch the base and merge it in. "
                + "Resolve any conflicts keeping the intent of both sides, and commit the merge. "
                + "If a conflict is in a migration or in CI or deploy config, or you are not sure how to resolve a file, "
                + "stop and report blocked. Report \"changed\": true when the branch got new commits, false when it was already up to date.",
                new List<string> { "the branch contains the latest base", "no conflict markers remain", "changed is reported" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced,
                        new[] { "read", "grep", "glob", "edit", "write", "bash" }),
                }),
            Review => (BrainRole.Reviewer, ModelTier.Frontier, (byte)2,
                "Review the change against the issue and the plan. Approve it, or list the changes it needs."
                + DesktopAssumptions.CheckRule,
                new List<string> { "every requirement of the issue is met", "review_approved is reported" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, new[] { "read", "grep", "glob" }),
                }),
            Accept => (BrainRole.Reviewer, ModelTier.Frontier, (byte)2,
                AcceptGoal + AcceptAssumptionRule,
                new List<string>
                {
                    "only the issue's accepted acceptance criteria are judged; none are added or reworded",
                    "each criterion is marked met, unmet or untested with evidence",
                    "the gap list is written to the run folder's acceptance.json, never into the receipt",
                    "the receipt reports acceptance counts (criteria, met, unmet, untested)",
                },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Tester, ModelTier.Balanced, new[] { "read", "grep", "glob" }),
                    new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, new[] { "read", "grep", "glob" }),
                }),
            Push => (BrainRole.Orchestrator, ModelTier.Fast, (byte)1,
                "Push the branch according to the user's automation level, and report done, needs_approval, or denied.",
                new List<string> { "action outcome reported (done | needs_approval | denied)" },
                new List<ExactCall> { new ExactCall.GitAction("push") }),
            OpenPr => (BrainRole.Orchestrator, ModelTier.Fast, (byte)1,
                "Open a pull request according to the user's automation level, and report done, needs_approval, or denied.",
                new List<string> { "action outcome reported (done | needs_approval | denied)" },
                new List<ExactCall> { new ExactCall.GitAction("open_pull_request") }),
            Merge => (BrainRole.Orchestrator, ModelTier.Fast, (byte)1,
                "Merge the verified change according to the user's automation level, and report done, needs_approval, or denied.",
                new List<string> { "action outcome reported (done | needs_approval | denied)" },
                new List<ExactCall> { new ExactCall.GitAction("merge") }),
            _ => throw new InvalidOperationException($"Stage '{s.Stage}' has no step."),
        };

        return new InternalStep
        {
            StageId = s.Stage,
            Role = role,
            RecommendedTier = tier,
            Brief = Brief(s, issue, goal, attempt),
            AcceptanceChecks = checks,
            ExactCalls = calls,
            AcceptsChecksAbsent = s.Stage == Verify ? VerifyAcceptsChecksAbsent : null,
            Rework = s.Rework?.OnStep,
            // The flow definition's budget for this stage, when it sets one, is what the client is told.
            MaxRetries = s.StageRetries is { } budgets && budgets.TryGetValue(s.Stage, out var budget)
                ? (byte)Math.Clamp(budget, 0, byte.MaxValue)
                : maxRetries,
        };
    }

    /// <summary>The stage's retry budget: the flow definition's, else <see cref="MaxRetriesFor(string)"/>.</summary>
    public static int MaxRetriesFor(DesktopCycleState s, string stage)
        => s.StageRetries is { } budgets && budgets.TryGetValue(stage, out var n) ? n : MaxRetriesFor(stage);

    public static byte MaxRetriesFor(string stage) => stage switch
    {
        Plan => 2,
        Implement => 3,
        Verify or Repair => 3,
        Sync => 3,
        Review or Accept => 2,
        Push or OpenPr or Merge => 1,
        _ => 0,
    };

    /// <summary>What a passing receipt of <paramref name="stage"/> carries (<see cref="StageOutputs"/>); null for an unknown stage.</summary>
    public static IReadOnlyList<StageOutput>? OutputsOf(string stage) => stage switch
    {
        Plan => new[] { StageOutputs.Documents("plan") },
        Implement or Repair => new[] { StageOutputs.ActionDone, StageOutputs.Documents("patch") },
        Verify => new[] { StageOutputs.TestsPassed, StageOutputs.LintPassed },
        Sync => new[] { StageOutputs.ActionDone, StageOutputs.Of("changed", false) }, // changed: the base moved, verify again
        Review => new[] { StageOutputs.ReviewApproved },
        Accept => new[]
        {
            StageOutputs.Of("acceptance", new JsonObject { ["criteria"] = 1, ["met"] = 1, ["unmet"] = 0, ["untested"] = 0 }),
        },
        Push or OpenPr or Merge => new[] { StageOutputs.ActionDone },
        _ => stage == DesktopReviewSettle.TeamStage ? null : StageOutputs.Shared(stage),
    };

    // ── Where a step receipt leads ──────────────────────────────────────

    /// <summary>
    /// Advances the cycle by one receipt. <paramref name="outcome"/> is a
    /// <see cref="WaitForDesktopStepActivity"/> outcome.
    /// </summary>
    public static DesktopCycleState Advance(
        DesktopCycleState s, string outcome, string? receiptJson, string? childResultsJson = null, string? lastingErrorReason = null, bool abortedByPerson = false, bool? retryAutoRoundUsed = null, IReadOnlyList<string>? acceptedChecksAbsent = null)
    {
        if (s.Rework is not { } rework || s.IsTerminal) return AdvanceResult(s, outcome, receiptJson, childResultsJson, lastingErrorReason, abortedByPerson, retryAutoRoundUsed, acceptedChecksAbsent);
        var next = AdvanceResult(s with { Rework = rework with { Answered = true } }, outcome, receiptJson, childResultsJson, lastingErrorReason, abortedByPerson, retryAutoRoundUsed, acceptedChecksAbsent);
        if (!rework.Answered && !next.IsTerminal && ApprovalChanges.IsUnchanged(receiptJson)
            && outcome is WaitForDesktopStepActivity.OutcomeSucceeded or WaitForDesktopStepActivity.OutcomeNeedsApproval)
            return AskUnchanged(s with { Steps = next.Steps, IssueJson = next.IssueJson }, rework);
        // The change is made, or the work goes another way: the next steps are not about it any more.
        return next.Stage == s.Stage ? next : next with { Rework = null };
    }

    private static DesktopCycleState AdvanceResult(
        DesktopCycleState s, string outcome, string? receiptJson, string? childResultsJson, string? lastingErrorReason = null, bool abortedByPerson = false, bool? retryAutoRoundUsed = null, IReadOnlyList<string>? acceptedChecksAbsent = null)
    {
        if (s.IsTerminal) return s;
        if (abortedByPerson)
            // The parent would ask the same question again.
            return s.IsChild
                ? Terminal(s with { Steps = s.Steps + 1, PendingWait = null }, Halt, "cancelled", $"The person stopped this part at its {s.Stage} stage.")
                : Terminal(s with { Steps = s.Steps + 1, PendingWait = null }, Escalate, "user_aborted",
                    $"Escalation at stage '{s.Stage}' ended with choice 'abort'.");
        if (s.Stage == FileIssue && s.Filing is { } filing)
            return AfterFiling(s with { Steps = s.Steps + 1, PendingWait = null, LastNotes = null, LastNotesBy = null }, filing, outcome, receiptJson);
        var wasFanOut = IsFanOutStage(s);
        // Only disturbed runs in a row are counted.
        if (s.Stage == Verify && s.Attempts.ContainsKey(ChangedCheckout) && string.IsNullOrWhiteSpace(lastingErrorReason)
            && !DesktopResultWords.Names(NotesOf(receiptJson), DesktopResultWords.ChangedCheckout))
            s = s with { Attempts = Without(s.Attempts, ChangedCheckout) };
        if (s.Stage == Accept && outcome == WaitForDesktopStepActivity.OutcomeSucceeded)
        {
            // The guard: accept only with criteria, and 0 unmet and 0 untested.
            var counts = AcceptanceCountsOf(receiptJson);
            if (counts is null || counts.Criteria <= 0 || (long)counts.Met + counts.Unmet + counts.Untested != counts.Criteria)
                return AdvanceResult(s, WaitForDesktopStepActivity.OutcomeBlocked, null, null);
            if (counts.Unmet > 0 || counts.Untested > 0 || counts.Met < counts.Criteria)
                return AdvanceResult(s, WaitForDesktopStepActivity.OutcomeNeedsRevision, receiptJson, null);
        }
        // The cell never holds acceptance gap text: the next brief points at the local file, but
        // only when the client found gaps. A receipt without counts judged nothing, and one where
        // every criterion is met has none, so there is no gap file to point at.
        var notes = s.Stage == Accept
            ? (outcome == WaitForDesktopStepActivity.OutcomeNeedsRevision
               || (outcome != WaitForDesktopStepActivity.OutcomeSucceeded && AcceptanceCountsOf(receiptJson) is { } judged
                   && (judged.Unmet > 0 || judged.Untested > 0 || judged.Met < judged.Criteria))
                ? AcceptGapNote
                : null)
            : NotesOf(receiptJson);
        var next = s with
        {
            Steps = s.Steps + 1,
            LastNotes = notes,
            LastNotesBy = null,
            GapsBesideWords = false,
            IssueJson = DesktopAssumptions.Add(s.IssueJson, s.Stage == Accept ? null : receiptJson, childResultsJson),
            // The answered stage succeeded: its answered result is no longer remembered.
            AnsweredResultCode = outcome == WaitForDesktopStepActivity.OutcomeSucceeded
                                 && s.AnsweredResultCode is { } r && r.StartsWith(s.Stage + "|", StringComparison.Ordinal)
                ? null : s.AnsweredResultCode,
            SameResultAutoAnswered = outcome == WaitForDesktopStepActivity.OutcomeSucceeded
                                     && s.SameResultAutoAnswered is { } sr && sr.StartsWith(s.Stage + "|", StringComparison.Ordinal)
                ? null : s.SameResultAutoAnswered,
            FannedOut = s.FannedOut || wasFanOut,
            ApprovedActionKey = null,
            PendingWait = null,
        };

        if (!s.IsAtLeastV2 && next.Steps > s.StepBudget)
            return Terminal(next, Halt, "step_budget_exhausted", $"More than {s.StepBudget} steps without finishing.");

        if (outcome == WaitForDesktopStepActivity.OutcomeExpired)
            return Terminal(next, Halt, s.IsAtLeastV2 ? "wait_expired" : "run_expired",
                "Client suspension window expired before resume.");

        if (s.Stage == SettleOrchestrator)
        {
            if (s.Settle is null)
                return Terminal(next, Escalate, "unknown_stage", "No settle is open.");
            // A receipt that is not a usable answer (failed, blocked, malformed) goes to the person by rule.
            var answer = outcome == WaitForDesktopStepActivity.OutcomeSucceeded ? SettleOf(receiptJson) : null;
            return LoopSettleWait(next, DesktopReviewSettle.DecideLoop(s.Settle, answer), string.Empty);
        }

        if (wasFanOut)
        {
            next = next with
            {
                SentBackActions = CommitSentBackAfter(s.SentBackActions?.Contains("commit") == true, childResultsJson)
                    ? With(s.SentBackActions, "commit") : Without(s.SentBackActions, "commit"),
            };
            if (outcome == WaitForDesktopStepActivity.OutcomeSucceeded)
                return Passed(next, Implement) with { Stage = Verify };
            // Blocked at fan-in means a child was halted. "Cancel the run" there ends the issue, as the person's decision.
            if (s.IsAtLeastV2 && ChildOf(childResultsJson, c => c is { Outcome: "halted", ReasonCode: "cancelled" }) is { } cancelled)
                return Terminal(next, Halt, "cancelled", $"{cancelled.Message ?? "A part was cancelled."} That stopped the whole issue.");
            // Any other halt (its deadline passed, its client went away) stays an end, like the old v1
            // behaviour for any child that did not complete.
            if (!s.IsAtLeastV2 || outcome == WaitForDesktopStepActivity.OutcomeBlocked)
                return Terminal(next, Escalate, "child_not_completed",
                    "At least one sub-workflow did not complete, so the parts cannot be merged.");
            // A child that escalated stopped for a reason (a check it could not run, a denied
            // action, a question it could not settle). Starting a new child would begin again at
            // design and throw away the stages it finished, so the person decides, with the reason.
            if (s.ProgressRules && ChildOf(childResultsJson, c => c is { Outcome: "escalated", ReasonCode: CommitDenied or CommitDeniedInChild }) is not null)
                return DeniedCommitWait(next);
            // One question for all of them: a part whose end only the person can settle comes first.
            if ((ChildOf(childResultsJson, c => c is { Outcome: "escalated", NeedsPerson: true } && !string.IsNullOrWhiteSpace(c.ReasonCode))
                 ?? ChildOf(childResultsJson, c => c.Outcome == "escalated" && !string.IsNullOrWhiteSpace(c.ReasonCode))) is { } escalated)
                return PauseForChildEscalation(next, escalated);
            // Otherwise (every child completed, the parent's own receipt failed): implement again.
            return NotDone(s, next with { LastNotes = ChildNotCompletedNote }, "child_not_completed");
        }

        switch (outcome)
        {
            case WaitForDesktopStepActivity.OutcomeSucceeded:
            {
                var issue = ParseIssue(s.IssueJson);
                if (s.IsAtLeastV2 && !s.IsChild && s.Stage == Plan && !s.PlanApproved && RequiresPlanDecision(issue.Labels))
                {
                    return PauseForDecision(
                        next,
                        kind: "plan_decision",
                        reasonCode: "plan_decision_required",
                        actionKey: null,
                        question: DesktopRequest.TitleOf(issue) is { Length: > 0 } title ? $"Approve the plan for '{WireText.CutTitle(title, 120)}'?" : "Approve the plan?",
                        options: new[]
                        {
                            new DesktopWaitOption("approve", "Approve plan", ActionKey: WaitActions.AcceptPlan),
                            new DesktopWaitOption("revise", "Revise plan"),
                            new DesktopWaitOption("abort", "Abort run"),
                        },
                        originalReason: "plan_rejected",
                        personOnly: s.PlanRefusedByPerson);
                }

                if (s.Stage == Sync && ChangedOf(receiptJson))
                {
                    // The base moved: not a success of sync, so the answered result is compared,
                    // not cleared (next cleared a sync| result for a succeeded receipt).
                    const string baseMoved = Sync + "|base_moved";
                    var key = s.ProgressRules ? BaseMoved : Verify;
                    var used = s.Attempts.GetValueOrDefault(key) + 1;
                    var counted = next with
                    {
                        Attempts = new Dictionary<string, int>(s.Attempts) { [key] = used },
                        LastResultCode = baseMoved,
                        AnsweredResultCode = s.AnsweredResultCode == baseMoved ? baseMoved : null,
                        SameResultAutoAnswered = s.SameResultAutoAnswered == baseMoved ? baseMoved : null,
                    };
                    if (s.IsAtLeastV2 && !s.IsChild && s.AnsweredResultCode == baseMoved)
                    {
                        var personOnly = !s.KeepCountsOnAutoRetry || s.SameResultAutoAnswered == baseMoved;
                        return PauseForDecision(
                            counted,
                            kind: "escalation",
                            reasonCode: SameResultAfterAnswer,
                            actionKey: ActionKeyForStage(Sync),
                            question: "The base branch moved again right after your answer, so the change has to be verified again. What should Tamma do differently?",
                            options: EscalationOptionsFor(Sync),
                            originalReason: "retries_exhausted",
                            personOnly: personOnly,
                            automaticRound: s.KeepCountsOnAutoRetry ? !personOnly : null);
                    }
                    return used > MaxRetriesFor(s, Verify)
                        ? OutOfAttempts(s, counted, "retries_exhausted", used)
                        : counted with { Stage = Verify };
                }

                // The commit is in, but the part that asked for it had stopped there: its later stages are still to come. Where parts
                // do the coding, this stage commits by itself for no other reason: approved as it was, or after the change the person wanted first.
                if (s is { Stage: Implement, DelegatesCoding: true } && (s.ApprovedActionKey == "commit" || s.Rework is not null))
                    return next with { IsRevision = true, Rework = null, LastNotes = PartGoesOnNote, LastNotesBy = null };

                if (s is { Stage: Accept, AcceptanceRefusedByPerson: true })
                    return PauseForDecision(
                        next,
                        kind: "escalation",
                        reasonCode: AcceptanceReview,
                        actionKey: null,
                        question: "You were asked about this work before, and it now passes final acceptance. Accept it, send it back, or stop?",
                        // No action key anywhere: a client answers by itself only what names one.
                        options: EscalationOptionsFor(Accept, canAccept: true).Select(o => o with { ActionKey = null }).ToList(),
                        originalReason: AcceptanceReview,
                        personOnly: true,
                        purpose: WaitPurposes.Approval,
                        timeoutSeconds: WaitForHumanResponseActivity.NoTimeout);

                var skipsAccept = s.Stage == Review && !s.AcceptanceSupported;
                var nextStage = skipsAccept
                    ? NextStageAfterSuccess(Accept, s.IsChild, s.IsAtLeastV2, s.LocalDeliveryOnly)
                    : NextStageAfterSuccess(s.Stage, s.IsChild, s.IsAtLeastV2, s.LocalDeliveryOnly);
                return (s.Stage == Sync ? Passed(next, Sync, BaseMoved)
                    // A repair is judged by the verification after it.
                    : s.Stage == Repair ? next : Passed(next, s.Stage)) with
                {
                    IsRevision = false,
                    DeliveredViaPr = s.DeliveredViaPr || s.Stage == OpenPr,
                    LocalDeliveryOnly = nextStage == Merge ? false : s.LocalDeliveryOnly,
                    Stage = nextStage,
                    ChecksAbsent = s.Stage == Verify
                        ? DesktopChecksAbsent.Normalize(acceptedChecksAbsent)
                        : s.ChecksAbsent,
                    // Only the guard above lets a succeeded accept through, so this is a judged pass.
                    Acceptance = s.Stage == Accept ? AcceptanceJudged
                        : skipsAccept && !s.IsChild ? AcceptanceNotJudged
                        : next.Acceptance,
                };
            }

            case WaitForDesktopStepActivity.OutcomeNeedsApproval:
            {
                var actionKey = ActionKeyOf(receiptJson) ?? ActionKeyForStage(s.Stage) ?? s.Stage;
                if (!s.IsAtLeastV2)
                {
                    return Terminal(next, Escalate, "action_approval_required",
                        $"Stage '{s.Stage}' requested approval for '{actionKey}'.");
                }
                if (s.IsChild && !s.ApprovalChanges)
                {
                    return Terminal(next, Escalate, NeedsApprovalInChild,
                        $"Subtask stage '{s.Stage}' requested approval for '{actionKey}'.");
                }

                return PauseForApproval(next, actionKey);
            }

            case WaitForDesktopStepActivity.OutcomeDenied:
            {
                // Denied is NOT a run failure: route to the stage's fallback (e.g. denied push or
                // open_pull_request falls back to local merge; if merge is also denied without an
                // opened PR, finish cleanly with NotDelivered). A denied commit is the person's to decide.
                return IsCommitStage(s) ? DeniedCommitWait(next) : ApplyActionDeniedFallback(next);
            }

            case WaitForDesktopStepActivity.OutcomeExpired:
            {
                return Terminal(next, Halt, s.IsAtLeastV2 ? "wait_expired" : "run_expired",
                    $"Run suspension window at stage '{s.Stage}' expired.");
            }

            case WaitForDesktopStepActivity.OutcomeBlocked
                when s.IsAtLeastV2 && !s.IsChild && s.Stage == Sync && DesktopResultWords.Names(NotesOf(receiptJson), DesktopResultWords.SyncConflict):
                return ConflictWithTheBase(s, next);

            // The person resolved the conflict by hand, so the step found nothing left to commit.
            case WaitForDesktopStepActivity.OutcomeFailed
                when RepairsConflict(s) && DesktopResultWords.Names(NotesOf(receiptJson), DesktopResultWords.NothingToCommit):
                return next with { Stage = Verify, IsRevision = false, LastNotes = null };

            case WaitForDesktopStepActivity.OutcomeBlocked:
            {
                // v1 cannot be asked; a child hands back to its parent, which carries on.
                if (!s.IsAtLeastV2 || s.IsChild)
                    return Terminal(next, Escalate, "blocked", $"The {s.Stage} step reported it is blocked.");

                var blockedResult = $"{s.Stage}|blocked";
                var sameBlocked = s.KeepCountsOnAutoRetry && s.AnsweredResultCode == blockedResult;
                var tracked = s.KeepCountsOnAutoRetry
                    ? next with
                    {
                        LastResultCode = blockedResult,
                        AnsweredResultCode = sameBlocked ? blockedResult : null,
                        SameResultAutoAnswered = s.SameResultAutoAnswered == blockedResult ? blockedResult : null,
                    }
                    : next;
                var personOnly = sameBlocked && s.SameResultAutoAnswered == blockedResult;
                return PauseForDecision(
                    tracked,
                    kind: "escalation",
                    reasonCode: "blocked",
                    actionKey: ActionKeyForStage(s.Stage),
                    question: s.Stage == Accept
                        ? (AcceptanceCountsOf(receiptJson) is null
                            ? "Final acceptance reported no acceptance counts, so nothing was judged. Send it back to implement with your guidance, or stop?"
                            : "Final acceptance needs a decision on how to proceed.")
                        : sameBlocked
                        ? $"The {s.Stage} step is still blocked right after your answer.{LastResult(tracked.LastNotes)} What should Tamma do differently?"
                        : $"The {s.Stage} step is blocked.{LastResult(tracked.LastNotes)} What should Tamma do to get past it?",
                    options: EscalationOptionsFor(s.Stage, AcceptanceCountsOf(receiptJson) is
                        { Criteria: > 0, Met: var met, Unmet: 0, Untested: 0 } counts && met == counts.Criteria),
                    originalReason: "blocked",
                    personOnly: personOnly,
                    automaticRound: sameBlocked ? !personOnly : null);
            }

            case WaitForDesktopStepActivity.OutcomeNeedsRevision
                when s.Stage == Review && ReviewIssuesOf(receiptJson) is { } reviewIssues:
                return ReviewRejected(s, next, reviewIssues, TestsPassedOf(receiptJson) != false);

            case WaitForDesktopStepActivity.OutcomeNeedsRevision
                when s.Stage is Push or OpenPr or Merge && s.IsAtLeastV2 && !s.IsChild:
                return DeliveryNotVerified(s, next);

            case WaitForDesktopStepActivity.OutcomeFailed when !string.IsNullOrWhiteSpace(lastingErrorReason):
            {
                var result = $"{s.Stage}|{AutomaticAnswers.TempRetryErrorKey}";
                var same = s.KeepCountsOnAutoRetry && s.AnsweredResultCode == result;
                var autoUsed = retryAutoRoundUsed ?? (s.SameResultAutoAnswered == result);
                var recorded = next with
                {
                    LastResultCode = result,
                    AnsweredResultCode = same ? result : null,
                    SameResultAutoAnswered = autoUsed ? result : null,
                };
                if (!s.IsAtLeastV2 || s.IsChild)
                    return Terminal(recorded, Escalate, lastingErrorReason, AutomaticAnswers.FormatLastingErrorQuestion(s.Stage, lastingErrorReason));
                // Technical failure (used-up temporary retry): offer retry (back to the same stage, including accept) and abort.
                var options = new[]
                {
                    new DesktopWaitOption("retry", "Continue with my answer"),
                    new DesktopWaitOption("abort", "Stop this work"),
                };
                return PauseForDecision(
                    recorded,
                    kind: "escalation",
                    reasonCode: same ? SameResultAfterAnswer : lastingErrorReason,
                    actionKey: ActionKeyForStage(s.Stage),
                    question: AutomaticAnswers.FormatLastingErrorQuestion(s.Stage, lastingErrorReason),
                    options: options,
                    originalReason: lastingErrorReason,
                    personOnly: autoUsed,
                    automaticRound: !autoUsed);
            }

            case WaitForDesktopStepActivity.OutcomeFailed when s.IsAtLeastV2 && DesktopResultWords.Names(NotesOf(receiptJson), DesktopResultWords.CommitLost):
                return CommitIsLost(next);

            case WaitForDesktopStepActivity.OutcomeFailed
                when s.IsAtLeastV2 && s.Stage == Verify && DesktopResultWords.Names(NotesOf(receiptJson), DesktopResultWords.ChangedCheckout):
                return VerifyAgain(s, next);

            case WaitForDesktopStepActivity.OutcomeFailed
                when s.IsAtLeastV2 && !s.IsChild && s.Stage is Push or OpenPr or Merge
                     && DesktopResultWords.Names(NotesOf(receiptJson), DesktopResultWords.ChecksBeforeDeliveryFailed):
                return RepairBeforeDelivery(s, next);

            default: // NeedsRevision, Failed (and anything unknown, fail-closed)
                return NotDone(s, next,
                    outcome == WaitForDesktopStepActivity.OutcomeFailed ? "step_failed" : "retries_exhausted",
                    acceptGaps: outcome == WaitForDesktopStepActivity.OutcomeNeedsRevision);
        }
    }

    /// <summary>
    /// The step is not done: count the attempt and send the work to the stage that can fix it,
    /// with what failed in the next brief. Out of attempts → <see cref="OutOfAttempts"/>.
    /// </summary>
    private static DesktopCycleState NotDone(DesktopCycleState s, DesktopCycleState next, string reason, bool acceptGaps = true)
    {
        var key = s.ProgressRules ? OwnBudgetKey(s.Stage) : BudgetKey(s.Stage);
        var used = (s.Attempts.TryGetValue(key, out var a) ? a : 0) + 1;
        var result = $"{s.Stage}|{reason}";
        next = next with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [key] = used },
            LastResultCode = result,
            // A repair of a conflict stays one until it is done.
            AnsweredResultCode = s.AnsweredResultCode == result || RepairsConflict(s) ? s.AnsweredResultCode : null,
            SameResultAutoAnswered = s.SameResultAutoAnswered == result ? result : null,
        };
        if (s.IsAtLeastV2 && !s.IsChild && s.AnsweredResultCode == result)
        {
            var personOnly = !s.KeepCountsOnAutoRetry || s.SameResultAutoAnswered == result;
            return PauseForDecision(
                next,
                kind: "escalation",
                reasonCode: SameResultAfterAnswer,
                actionKey: ActionKeyForStage(s.Stage),
                question: $"The {s.Stage} stage came back the same right after your answer.{LastResult(next.LastNotes)} What should Tamma do differently?",
                options: EscalationOptionsFor(s.Stage),
                originalReason: reason,
                personOnly: personOnly,
                automaticRound: s.KeepCountsOnAutoRetry ? !personOnly : null);
        }
        if (used > MaxRetriesFor(s, s.Stage))
            return OutOfAttempts(s, next, reason, used);
        return next with
        {
            IsRevision = true,
            Stage = s.Stage switch
            {
                Verify => Repair,
                Review => Implement,
                // Gaps go back to implement; a failed acceptance step runs again.
                Accept when acceptGaps => Implement,
                _ => s.Stage,
            },
        };
    }

    /// <summary>
    /// The change to deliver is gone or is not the one that was verified, so approving or repeating the delivery
    /// cannot help: verify it, then sync, review and deliver as usual. Nothing said about the earlier change carries over.
    /// It has as many attempts as verify, like a base that moved.
    /// </summary>
    private static DesktopCycleState DeliveryNotVerified(DesktopCycleState s, DesktopCycleState next)
    {
        var result = $"{s.Stage}|{UnverifiedChange}";
        // Its own count: the verification passes every time, and that must not hide that this goes round.
        var key = s.ProgressRules ? UnverifiedChange : Verify;
        var used = s.Attempts.GetValueOrDefault(key) + 1;
        var sameAgain = s.AnsweredResultCode == result;
        next = next with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [key] = used },
            LastResultCode = result,
            AnsweredResultCode = sameAgain ? result : null,
            DeliveredViaPr = false,
            LocalDeliveryOnly = false,
            Acceptance = null,
        };
        if (!sameAgain && used <= MaxRetriesFor(s, Verify))
            return next with { Stage = Verify, IsRevision = false };
        return PauseForDecision(
            next,
            kind: "escalation",
            reasonCode: sameAgain ? SameResultAfterAnswer : UnverifiedChange,
            actionKey: null,
            question: $"The {s.Stage} stage stopped{(sameAgain ? " again right after your answer" : string.Empty)}: "
                      + "the change on this computer is no longer the one that was verified."
                      + LastResult(next.LastNotes) + " What should Tamma do before it verifies the change again?",
            options: EscalationOptionsFor(s.Stage),
            originalReason: UnverifiedChange,
            personOnly: true,
            handedOver: sameAgain);
    }

    /// <summary>The question about a change that keeps failing the check before its delivery. The client shows what is missing under this word only.</summary>
    public const string DoneChecksFailed = "done_checks_failed";

    /// <summary><see cref="DesktopResultWords.CommitLost"/> as the reason of a wait, and of a part that ended on it.</summary>
    public const string CommitLost = "commit_lost";

    /// <summary><see cref="DesktopResultWords.ChangedCheckout"/> as the reason of a wait, and of a part that ended on it.</summary>
    public const string ChangedCheckout = "changed_checkout";

    internal const string CommitLostQuestion =
        "The branch no longer has a commit Tamma made or started from, and no further step can bring it back. "
        + "Put the branch right on this computer and continue, or stop?";

    internal const string CheckAgainNote =
        "The files changed while the checks ran, so what they found does not count. Run the same checks again and change nothing.";

    internal static string KeepsChangingQuestion(int used)
        => $"The files changed while the checks ran, {used.ToString(CultureInfo.InvariantCulture)} times in a row, so there is no result that counts. "
           + "Stop what is changing them on this computer and continue, or stop?";

    private const string RepairBeforeDeliveryNote =
        "The check before the delivery did not pass. Nothing was delivered, and the work is still there. What is missing is in the check output "
        + "on this computer: repair exactly that.";

    /// <summary>No attempt can bring the commit back, so none is spent: the person puts the branch right. The parent of a part asks.</summary>
    private static DesktopCycleState CommitIsLost(DesktopCycleState next)
        => next.IsChild
            ? Terminal(next, Escalate, CommitLost, CommitLostQuestion)
            : PauseForDecision(
                next with { LastResultCode = $"{next.Stage}|{CommitLost}", AnsweredResultCode = null, SameResultAutoAnswered = null, LastNotes = null },
                kind: "escalation",
                reasonCode: "step_failed",
                actionKey: null,
                question: CommitLostQuestion,
                options: EscalationOptionsFor(next.Stage),
                originalReason: CommitLost,
                personOnly: true);

    /// <summary>Nothing failed, so nothing is repaired: the checks run again, on a count of their own.</summary>
    private static DesktopCycleState VerifyAgain(DesktopCycleState s, DesktopCycleState next)
    {
        var used = s.Attempts.GetValueOrDefault(ChangedCheckout) + 1;
        next = next with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [ChangedCheckout] = used },
            LastResultCode = $"{Verify}|{ChangedCheckout}",
            AnsweredResultCode = null,
            SameResultAutoAnswered = null,
            LastNotes = CheckAgainNote,
            IsRevision = true,
        };
        if (used <= MaxRetriesFor(s, Verify)) return next;
        return s.IsChild
            ? Terminal(next, Escalate, ChangedCheckout, KeepsChangingQuestion(used))
            : PauseForDecision(next, kind: "escalation", reasonCode: "step_failed", actionKey: null, question: KeepsChangingQuestion(used),
                options: EscalationOptionsFor(Verify), originalReason: ChangedCheckout, personOnly: true);
    }

    /// <summary>
    /// The check right before the delivery found something missing, so delivering again cannot help: repair it, then verify, sync,
    /// review and deliver as usual. It has as many attempts as verify, on a count of its own, since everything in between passes.
    /// </summary>
    private static DesktopCycleState RepairBeforeDelivery(DesktopCycleState s, DesktopCycleState next)
    {
        var result = $"{s.Stage}|{DoneChecksFailed}";
        var used = s.Attempts.GetValueOrDefault(DoneChecksFailed) + 1;
        var sameAgain = s.AnsweredResultCode == result;
        next = next with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [DoneChecksFailed] = used },
            LastResultCode = result,
            AnsweredResultCode = sameAgain ? result : null,
            SameResultAutoAnswered = null,
            // A push that was declined on the way to a local merge stays declined.
            LocalDeliveryOnly = s.LocalDeliveryOnly || (s.Stage == Merge && !s.DeliveredViaPr),
            DeliveredViaPr = false,
            Acceptance = null,
            LastNotes = RepairBeforeDeliveryNote,
        };
        if (!sameAgain && used <= MaxRetriesFor(s, Verify))
            return next with { Stage = Repair, IsRevision = true };
        return PauseForDecision(
            next,
            kind: "escalation",
            reasonCode: DoneChecksFailed,
            actionKey: null,
            question: $"The check before the {s.Stage} stage "
                      + (sameAgain ? "did not pass again right after your answer." : $"did not pass {used.ToString(CultureInfo.InvariantCulture)} times.")
                      + " Nothing was delivered, and the work is still there. What should Tamma do differently?",
            options: EscalationOptionsFor(s.Stage),
            originalReason: DoneChecksFailed,
            personOnly: true);
    }

    private const string SyncConflict = "sync_conflict";
    private const string SyncConflictResult = Sync + "|" + SyncConflict;

    /// <summary>The base and the branch disagree: how is the person's to say, and the repair carries it out.</summary>
    private static DesktopCycleState ConflictWithTheBase(DesktopCycleState s, DesktopCycleState next)
    {
        var sameAgain = s.AnsweredResultCode == SyncConflictResult;
        return PauseForDecision(
            next with
            {
                LastResultCode = SyncConflictResult,
                AnsweredResultCode = sameAgain ? SyncConflictResult : null,
                SameResultAutoAnswered = null,
                LastNotes = null,
            },
            kind: "escalation",
            reasonCode: "blocked",
            actionKey: null,
            question: $"The base branch and this work changed the same lines, so merging the base branch in ended in a conflict{(sameAgain ? " again right after your answer" : string.Empty)}. "
                      + "Nothing was merged, and the work is as it was. "
                      // Not every client's repair can bring the base in, so the same question alone would lead nowhere.
                      + (sameAgain
                          ? "The repair did not bring the base branch in. Resolve it on this computer and continue, tell Tamma what to do differently, or stop."
                          : "Which side counts where they differ? You can also resolve it on this computer and continue, or stop."),
            options: EscalationOptionsFor(Sync),
            originalReason: SyncConflict,
            personOnly: true);
    }

    /// <summary>The repair after the answer to <see cref="ConflictWithTheBase"/>, until the base is in.</summary>
    private static bool RepairsConflict(DesktopCycleState s)
        => s.Stage == Repair && s.AnsweredResultCode == SyncConflictResult && s.LastResultCode is { } last
           && (last == SyncConflictResult || last.StartsWith(Repair + "|", StringComparison.Ordinal));

    /// <summary>
    /// The review sent the work back with finding ids: a round of the review→implement loop
    /// (<see cref="DesktopReviewProgress"/>). Progress, or a first round without it (told to take a
    /// different approach), goes back to implement without spending a review attempt. Stuck, or
    /// past the runaway guard: the Orchestrator settles it (v2 root); v1 and a child keep the
    /// out-of-attempts end. A review without finding ids keeps the review budget.
    /// </summary>
    private static DesktopCycleState ReviewRejected(DesktopCycleState s, DesktopCycleState next, IReadOnlyList<SettleIssue> issues, bool testsGreen)
    {
        var ids = issues.Select(i => i.Id).ToList();
        var (verdict, loop) = DesktopReviewProgress.Judge(s.ReviewLoop, ids, testsGreen, testsTotal: null, changeSha256: null, s.MaxReviewRounds);
        var looped = next with { ReviewLoop = loop, LastResultCode = $"{Review}|review_" + (loop.LastReason ?? "changes"), AnsweredResultCode = null };
        if (verdict is ReviewRoundVerdict.Stuck or ReviewRoundVerdict.CapReached)
        {
            var trigger = verdict == ReviewRoundVerdict.Stuck ? DesktopReviewProgress.StuckReason : DesktopReviewProgress.RoundCapReason;
            if (!s.IsAtLeastV2 || s.IsChild)
                return OutOfAttempts(s, looped, trigger, loop.Rounds);
            var settle = DesktopReviewSettle.Begin(
                (s.Settle?.Seq ?? 0) + 1, Review, DesktopReviewSettle.Orchestrator, issues, reviewers: 1, s.SettleExtraRounds, documentSha256: null)
                with { Trigger = trigger, AfterPersonsDirection = s.LoopDirectionBy == DesktopLoopSettle.ByPerson };
            return looped with { Settle = settle, Stage = SettleOrchestrator, IsRevision = false };
        }
        var prefix = verdict == ReviewRoundVerdict.TryDifferent ? DesktopReviewProgress.DifferentApproachNote(loop) + " " : string.Empty;
        return looped with
        {
            IsRevision = true,
            Stage = Implement,
            LastNotes = WireText.Shorten(prefix + FixWholeClassNote
                                 + (string.IsNullOrWhiteSpace(s.LoopDirection) ? string.Empty : $" Keep to this direction from the {DesktopAuthors.Name(s.LoopDirectionBy)}: " + s.LoopDirection)
                                 + (string.IsNullOrWhiteSpace(next.LastNotes) ? string.Empty : " " + next.LastNotes), DesktopLoopSettle.MaxNoteChars(s.LoopDirection)),
        };
    }

    private const string ReviewLabel = "review";

    private const string FixWholeClassNote =
        "Fix each review finding everywhere the same pattern occurs, not only the line named, and add a test for each place you fix.";

    /// <summary>The review's findings (the open ones, or all when none is open), or null when it has no usable list.</summary>
    private static IReadOnlyList<SettleIssue>? ReviewIssuesOf(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            var receipt = BrainCellWire.Deserialize<StepReceipt>(receiptJson);
            var issues = DesktopReviewSettle.ReadIssues(receipt?.ReviewIssues);
            if (issues is null || issues.Count == 0) return null;
            var open = issues.Where(i => DesktopReviewSettle.IsOpen(i.Severity)).ToList();
            return open.Count > 0 ? open : issues;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The settle answer of a settle_orchestrator receipt, bounded and redacted; null when unusable.</summary>
    private static SettleReceipt? SettleOf(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            var receipt = BrainCellWire.Deserialize<StepReceipt>(receiptJson);
            return receipt is null || !DesktopReviewSettle.IsValidWire(receipt) ? null : DesktopReviewSettle.Filter(receipt.Settle);
        }
        catch (JsonException) { return null; }
    }

    // ── A stuck review loop: the Orchestrator first, the person without its authority ──

    private static string LoopStopMessage(DesktopCycleState s, string trigger)
        => trigger == DesktopReviewProgress.RoundCapReason
            ? $"The review loop reached its runaway guard ({s.MaxReviewRounds.ToString(CultureInfo.InvariantCulture)} rounds) while still progressing."
            : "The review loop is stuck: " + (s.ReviewLoop is { } l ? DesktopReviewProgress.Explain(l) : "no progress") + ", also after a different approach.";

    /// <summary>The wait for a decided loop settle (<see cref="DesktopLoopSettle.WaitFor"/>).</summary>
    private static DesktopCycleState LoopSettleWait(DesktopCycleState s, ReviewSettle settle, string prefix)
    {
        var tried = s.ReviewLoop is { } l
            ? $" Tried: {l.Rounds.ToString(CultureInfo.InvariantCulture)} review round(s), then a different approach; last result: {DesktopReviewProgress.Explain(l)}."
            : null;
        var seq = s.WaitSeq + 1;
        return s with
        {
            Settle = settle,
            WaitSeq = seq,
            PendingWait = DesktopLoopSettle.WaitFor(settle, s.Stage, seq, s.HumanWaitTimeoutSeconds, LoopStopMessage(s, settle.Trigger!), tried, prefix, isPart: s.IsChild, repeated: s.ReviewLoop?.Repeated),
        };
    }

    /// <summary>The answer to a stuck review loop's wait.</summary>
    private static DesktopCycleState AfterLoopSettleAnswer(DesktopCycleState s, ReviewSettle settle, PendingHumanWait wait, string choice, string? answer, string by)
        => DesktopLoopSettle.Answer(settle, wait, choice, answer, by) switch
        {
            LoopAnswer.Continue c => ContinueWithDirection(s, c),
            LoopAnswer.Defer d => DeferFindings(s, d),
            LoopAnswer.AskAgain a => LoopSettleWait(s, a.Settle, a.Prefix),
            LoopAnswer.Cancel x => Terminal(s with { Settle = x.Settle },
                Halt, "cancelled", $"The {DesktopAuthors.Name(by)} cancelled the run when the review loop could not go on by itself."),
            _ => throw new InvalidOperationException("unknown loop answer"),
        };

    /// <summary>Carry on with a direction: back to implement, or to plan for a re-plan; fresh rounds and attempts.</summary>
    private static DesktopCycleState ContinueWithDirection(DesktopCycleState s, LoopAnswer.Continue c)
    {
        var who = DesktopAuthors.Name(c.By);
        var open = c.Settle.Issues is { Count: > 0 } issues
            ? " Open findings: " + string.Join(", ", issues.Select(i => $"{i.Id} ({i.Severity}, {i.Category})")) + "."
            : string.Empty;
        return s with
        {
            Settle = DesktopLoopSettle.Resolved(c),
            SettleExtraRounds = s.SettleExtraRounds + (c.By != DesktopLoopSettle.ByPerson ? 1 : 0),
            ReviewLoop = DesktopReviewProgress.AfterDirection(s.ReviewLoop),
            LoopDirection = c.Direction,
            LoopDirectionBy = c.By,
            LastNotesBy = null,
            Said = DesktopAuthors.Add(s.Said, "direction for the review loop", c.By, DesktopLoopSettle.SaidIn(c)),
            Attempts = new Dictionary<string, int>(),
            Stage = c.Replan ? Plan : Implement,
            Replanned = s.Replanned || c.Replan,
            PlanApproved = c.Replan ? false : s.PlanApproved,
            IsRevision = true,
            LastNotes = WireText.Shorten(
                $"The review loop was stuck. Direction from the {who}: {c.Direction}.{open} "
                + (c.Replan ? "Write a new plan that follows it; keep the work that is already good." : FixWholeClassNote),
                DesktopLoopSettle.MaxNoteChars(c.Direction)),
        };
    }

    /// <summary>
    /// The review's open findings are deferred (known issue or tech debt): the cycle goes on as if
    /// the review passed — to accept, or straight to delivery when the client cannot judge acceptance.
    /// </summary>
    private static DesktopCycleState DeferFindings(DesktopCycleState s, LoopAnswer.Defer d)
    {
        var skipsAccept = !s.AcceptanceSupported;
        var nextStage = skipsAccept ? NextStageAfterSuccess(Accept, s.IsChild, s.IsAtLeastV2, s.LocalDeliveryOnly) : Accept;
        var deferred = s with
        {
            Settle = DesktopLoopSettle.Resolved(d),
            DeferredAs = d.Kind,
            FixWhen = d.When,
            DeferredBy = d.By,
            IsRevision = false,
            LastNotes = null,
            LastNotesBy = null,
            Stage = nextStage,
            Acceptance = skipsAccept && !s.IsChild ? AcceptanceNotJudged : s.Acceptance,
        };
        var tried = s.ReviewLoop is { } l
            ? DesktopFileIssue.TriedOf($"{l.Rounds.ToString(CultureInfo.InvariantCulture)} review round(s)", l, d.Shown)
            : null;
        var filing = DesktopFileIssue.Plan(RootWorkflowId, ReviewLabel, d.Settle, d.Shown, d.Kind, d.When, d.By, d.SuggestedFix,
            DesktopRequest.TitleOf(ParseIssue(s.IssueJson)), tried, s.RunMark);
        // The client files the issue first, then the cycle goes on as if the review passed.
        return s.IsAtLeastV2 && s.FileIssueSupported
            ? deferred with { Filing = filing, AfterFilingStage = deferred.Stage, Stage = FileIssue }
            : deferred with { Filing = DesktopFileIssue.NotFiledAs(filing, DesktopFileIssue.Unsupported), LocalDeliveryOnly = nextStage == Merge ? false : s.LocalDeliveryOnly };
    }

    /// <summary>The <c>file_issue</c> receipt: filed or not, the cycle goes on; a client that asks first asks the person.</summary>
    private static DesktopCycleState AfterFiling(DesktopCycleState next, DesktopFiling filing, string outcome, string? receiptJson)
    {
        StepReceipt? receipt = null;
        if (!string.IsNullOrWhiteSpace(receiptJson))
            try { receipt = BrainCellWire.Deserialize<StepReceipt>(receiptJson); }
            catch (JsonException) { receipt = null; }
        var (f, needsApproval) = DesktopFileIssue.Apply(filing, outcome, receipt, next.RunMark);
        if (!needsApproval && f.Status == DesktopFileIssue.Pending) return next with { Filing = f };
        if (!needsApproval) return FinishFiling(next with { Filing = f });
        var seq = next.WaitSeq + 1;
        return next with { Filing = f, WaitSeq = seq, PendingWait = DesktopFileIssue.ApprovalWait(f, FileIssue, seq, next.HumanWaitTimeoutSeconds) };
    }

    /// <summary>The deferral is recorded (filed, or loudly not filed): on to accept or delivery.</summary>
    private static DesktopCycleState FinishFiling(DesktopCycleState s)
    {
        var nextStage = s.AfterFilingStage ?? Accept;
        return s with { Stage = nextStage, AfterFilingStage = null, IsRevision = false, LocalDeliveryOnly = nextStage == Merge ? false : s.LocalDeliveryOnly };
    }

    private static bool? TestsPassedOf(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try { return BrainCellWire.Deserialize<StepReceipt>(receiptJson)?.TestsPassed; }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// The same stage kept failing (no progress). v2 root: back to plan with the failure history;
    /// if a re-plan already happened since the person last answered, ask the person. Never an end.
    /// v1 cannot be asked and a child hands back to its parent: both keep the old end.
    /// </summary>
    private static DesktopCycleState OutOfAttempts(DesktopCycleState s, DesktopCycleState next, string reason, int used)
    {
        if (!s.IsAtLeastV2 || s.IsChild)
            return Terminal(next, Escalate, reason, $"The {s.Stage} stage did not succeed after {used} attempts.");

        // A new plan cannot fix a failing plan step or a failing delivery action: those ask directly.
        var planCanHelp = s.Stage is not (Plan or Push or OpenPr or Merge);
        if (!s.Replanned && planCanHelp)
            return next with
            {
                Stage = Plan,
                IsRevision = true,
                Replanned = true,
                PlanApproved = false,
                Attempts = new Dictionary<string, int>(),
                LastNotes = WireText.Shorten(
                    $"The {s.Stage} stage did not succeed after {used} attempts, so the plan has to change. "
                    + "Write a new plan that avoids this failure; keep the work that is already good."
                    + (next.LastNotes == AcceptGapNote ? " The gaps are listed in the run folder's acceptance.json." : LastResult(next.LastNotes)),
                    2_000),
            };

        return PauseForDecision(
            next,
            kind: "escalation",
            reasonCode: reason,
            actionKey: ActionKeyForStage(s.Stage),
            question: s.Stage == Accept
                ? $"Final acceptance still does not pass after {used} attempts and a new plan. Send it back with your guidance, or stop?"
                : $"The {s.Stage} stage is still not done after {used} attempts"
                  + (planCanHelp ? " and a new plan." : ".")
                  + LastResult(next.LastNotes) + " What should Tamma do differently?",
            options: EscalationOptionsFor(s.Stage),
            originalReason: reason);
    }

    /// <summary>
    /// The first escalated child with a reason the cell recorded for it, or null. A child
    /// without a recorded reason (an older stored result) keeps the old route: implement again.
    /// </summary>
    private static DesktopChildResult? ChildOf(string? childResultsJson, Func<DesktopChildResult, bool> which)
        => ChildrenOf(childResultsJson).FirstOrDefault(which);

    private static IReadOnlyList<DesktopChildResult> ChildrenOf(string? childResultsJson)
    {
        if (string.IsNullOrWhiteSpace(childResultsJson)) return Array.Empty<DesktopChildResult>();
        try
        {
            return JsonSerializer.Deserialize<List<DesktopChildResult>>(childResultsJson, DesktopStepMailbox.Json) ?? new();
        }
        catch (JsonException)
        {
            return Array.Empty<DesktopChildResult>();
        }
    }

    /// <summary>
    /// Whether the next approval of the commit is the person's after the parts ended. A part starts with what its parent knew
    /// (<paramref name="before"/>), so only when all of them completed without it has the person approved one since.
    /// </summary>
    internal static bool CommitSentBackAfter(bool before, string? childResultsJson)
        => ChildrenOf(childResultsJson) is { Count: > 0 } children
            ? children.Any(c => c.CommitSentBack) || (before && children.Any(c => c.Outcome != "completed")) : before;

    /// <summary>
    /// A v2 root whose child escalated: ask the person, quoting the child's reason and the stage it
    /// stopped at. Retry implements again with the answer in the brief; abort ends the run as before.
    /// </summary>
    private static DesktopCycleState PauseForChildEscalation(DesktopCycleState next, DesktopChildResult child)
    {
        var stage = string.IsNullOrWhiteSpace(child.StageId) ? "a" : $"its {child.StageId}";
        var message = string.IsNullOrWhiteSpace(child.Message) ? string.Empty : $" \"{WireText.Shorten(child.Message.Trim(), 500)}\"";
        return PauseForDecision(
            next with { LastNotes = ChildNotCompletedNote },
            kind: "escalation",
            reasonCode: "child_escalated",
            actionKey: ActionKeyForStage(Implement),
            question: $"A part of the work stopped at {stage} stage ({child.ReasonCode}).{message} "
                      + "Continue with your guidance, or stop?",
            options: EscalationOptionsFor(Implement),
            originalReason: "child_not_completed",
            personOnly: child.NeedsPerson);
    }

    public const string ChildNotCompletedNote =
        "At least one part of the work did not complete. Check what is there, finish the unfinished parts, and keep the parts that are done.";

    /// <summary>The last receipt's notes, quoted into a re-plan brief or a question (empty when none).</summary>
    private static string LastResult(string? notes)
        => string.IsNullOrWhiteSpace(notes) || notes == AcceptGapNote
            ? string.Empty
            : $" Last result: \"{WireText.Shorten(notes.Trim(), 500)}\".";

    // ── Where a human/auto response (or expiry) leads ───────────────────

    /// <summary>
    /// Applies the answer delivered to <see cref="WaitForHumanResponseActivity"/> (whether
    /// answered automatically by Desktop's orchestrator or by the user — accepted identically, and
    /// <paramref name="by"/> says which, so the next steps are told)
    /// or transitions to a clear terminal outcome on expiry.
    /// </summary>
    public static DesktopCycleState ApplyHumanResponse(
        DesktopCycleState s,
        bool timedOut,
        string? choice,
        string? answer,
        string by = DesktopLoopSettle.ByPerson)
    {
        var next = Answered(s, timedOut, choice, answer, by);
        var wait = AutomaticAnswers.StaysWith(s.PendingWait, next.PendingWait, sameStage: next.Stage == s.Stage, by);
        return ReferenceEquals(wait, next.PendingWait) ? next : next with { PendingWait = wait };
    }

    private static DesktopCycleState Answered(
        DesktopCycleState s, bool timedOut, string? choice, string? answer, string by)
    {
        if (s.IsTerminal) return s;
        if (AutomaticAnswers.HandOver(s.PendingWait, timedOut, choice, by) is { } handed) return s with { PendingWait = handed };
        if (s.Stage == FileIssue && s.Filing is { } filing && DesktopFileIssue.IsApprovalWait(s.PendingWait))
        {
            var (after, again, done) = DesktopFileIssue.Answer(filing, timedOut, choice, FileIssue, s.WaitSeq + 1, s.HumanWaitTimeoutSeconds, s.RunMark);
            var answered = s with { PendingWait = again, WaitSeq = again is null ? s.WaitSeq : s.WaitSeq + 1, Filing = after };
            return done ? FinishFiling(answered) : answered;
        }
        var wait = s.PendingWait;
        var cleared = s with
        {
            PendingWait = null,
            LastNotes = NotesAfterAnswer(s, answer),
            LastNotesBy = string.IsNullOrWhiteSpace(answer) ? s.LastNotesBy : by,
            GapsBesideWords = string.IsNullOrWhiteSpace(answer) ? s.GapsBesideWords : HasGapNote(s),
            Said = DesktopAuthors.Add(s.Said, $"answer at {s.Stage}", by, answer),
        };

        if (timedOut || wait is null)
        {
            return Terminal(cleared, Halt, s.IsAtLeastV2 ? "wait_expired" : "run_expired",
                $"Decision wait at stage '{s.Stage}' expired without a response.");
        }

        var normalized = (choice ?? string.Empty).Trim().ToLowerInvariant();

        // A stuck review loop's settle: its own answers (the Orchestrator's choice, a direction, a deferral).
        if (s.Stage == SettleOrchestrator && s.Settle is { Trigger: not null } loopSettle && DesktopLoopSettle.IsLoopWait(loopSettle, wait))
            return AfterLoopSettleAnswer(s with { PendingWait = null }, loopSettle, wait, normalized, answer, by);

        if (ApprovalChanges.IsChoice(normalized) && ApprovalChanges.IsOffered(wait))
            // Nobody but the person asks for a change here, so for any other the question stays open.
            return by == DesktopLoopSettle.ByPerson ? ChangeFirst(s, wait) : s;

        switch (wait.Kind)
        {
            case "action_approval" when wait.ReasonCode == CommitDenied:
                if (by != DesktopLoopSettle.ByPerson) return DeniedCommitWait(s);
                return normalized switch
                {
                    "approve" => cleared with
                    {
                        ApprovedActionKey = wait.ActionKey, SentBackActions = Without(s.SentBackActions, wait.ActionKey), IsRevision = true, LastNotes = CommitAfterAll(answer), LastNotesBy = null,
                    },
                    // The person changed the task: the counters start over, as after any answer.
                    "retry" => cleared with
                    {
                        Attempts = new Dictionary<string, int>(),
                        Replanned = false,
                        HumanEscalations = s.HumanEscalations + 1,
                        SentBackActions = With(s.SentBackActions, wait.ActionKey),
                        IsRevision = true,
                        AnsweredResultCode = null,
                        LastNotes = string.IsNullOrWhiteSpace(answer) ? CommitDeniedNote + DesktopLoopSettle.PersonsWordsAreLocal : cleared.LastNotes,
                        LastNotesBy = string.IsNullOrWhiteSpace(answer) ? null : by,
                    },
                    // Asking again in the parent would be the same question twice.
                    _ when s.IsChild => Terminal(cleared, Halt, "cancelled", $"The person stopped this part at its {s.Stage} stage."),
                    _ => ApplyActionDeniedFallback(cleared),
                };

            case "action_approval":
                if (normalized != "approve" && IsCommitStage(s)) return DeniedCommitWait(cleared);
                return normalized switch
                {
                    "approve" => cleared with
                    {
                        ApprovedActionKey = wait.ActionKey ?? ActionKeyForStage(s.Stage) ?? s.Stage,
                        SentBackActions = by == DesktopLoopSettle.ByPerson ? Without(s.SentBackActions, wait.ActionKey) : s.SentBackActions,
                        IsRevision = false,
                    },
                    "skip" when IsSkippableActionStage(s.Stage) => ApplyActionDeniedFallback(cleared),
                    _ => ApplyActionDeniedFallback(cleared),
                };

            case "plan_decision":
                return normalized switch
                {
                    "approve" => cleared with
                    {
                        PlanApproved = true,
                        PlanRefusedByPerson = false,
                        IsRevision = false,
                        Stage = Implement,
                    },
                    "revise" => cleared with
                    {
                        PlanApproved = false,
                        PlanRefusedByPerson = s.PlanRefusedByPerson || by == DesktopLoopSettle.ByPerson,
                        IsRevision = true,
                        Stage = Plan,
                    },
                    _ => Terminal(cleared, Escalate, wait.OriginalReasonCode ?? "user_aborted",
                        "Run stopped at plan decision."),
                };

            case "question":
                return normalized switch
                {
                    "abort" => Terminal(cleared, Escalate, wait.OriginalReasonCode ?? "user_aborted",
                        $"Run stopped at stage '{s.Stage}'."),
                    _ => cleared with { IsRevision = true },
                };

            case "escalation":
                if (s.Stage == Accept && normalized == "accept" && wait.Options.Any(o => o.Id == normalized))
                    return cleared with
                    {
                        IsRevision = false, AnsweredResultCode = null, Stage = NextStageAfterSuccess(Accept, s.IsChild, s.IsAtLeastV2, s.LocalDeliveryOnly),
                        LocalDeliveryOnly = false,
                        Acceptance = AcceptanceAcceptedByPerson,
                        AcceptanceRefusedByPerson = false,
                    };
                // Only the person's retry starts the budgets over (#910); an automatic retry keeps the counts
                // (while still remembering the answered result; the Orchestrator may answer the same result at most once).
                var keepCounts = s.KeepCountsOnAutoRetry && by != DesktopLoopSettle.ByPerson;
                var remembered = wait.ReasonCode is "retries_exhausted" or "step_failed" or "child_not_completed" or UnverifiedChange or DoneChecksFailed or SameResultAfterAnswer
                                 || wait.OriginalReasonCode == SyncConflict
                                 || (s.KeepCountsOnAutoRetry && wait.ReasonCode is "blocked"
                                     or StepErrorClassifier.TemporaryErrorExhausted or StepErrorClassifier.RetryAfterExceedsWindow)
                    ? s.LastResultCode : null;
                var answered = cleared with
                {
                    Attempts = keepCounts ? s.Attempts : new Dictionary<string, int>(),
                    Replanned = keepCounts && s.Replanned,
                    HumanEscalations = keepCounts ? s.HumanEscalations : s.HumanEscalations + 1,
                    IsRevision = true,
                    // The answered result is kept, so the same result straight after it asks again at once.
                    AnsweredResultCode = remembered,
                    SameResultAutoAnswered = s.KeepCountsOnAutoRetry && by != DesktopLoopSettle.ByPerson ? remembered : null,
                };
                if (s.Stage == Accept && normalized == "revise")
                    return answered with { Stage = Implement, AcceptanceRefusedByPerson = s.AcceptanceRefusedByPerson || by == DesktopLoopSettle.ByPerson };
                if (normalized == "retry")
                    return answered with
                    {
                        LastNotes = wait.OriginalReasonCode == SyncConflict && string.IsNullOrWhiteSpace(answer)
                            ? DesktopLoopSettle.PersonsWordsAreLocal + "." : answered.LastNotes,
                        Stage = s.Stage switch
                        {
                            // Nothing of the work was at fault: the same stage runs again.
                            _ when wait.OriginalReasonCode is ChangedCheckout or CommitLost => s.Stage,
                            _ when wait.OriginalReasonCode is DoneChecksFailed or SyncConflict => Repair,
                            Verify => Repair,
                            // The base moved since the last verify: verify before sync and review.
                            Sync => Verify,
                            _ when wait.OriginalReasonCode == UnverifiedChange => Verify,
                            _ => s.Stage,
                        },
                    };
                return Terminal(cleared, Escalate, wait.OriginalReasonCode ?? "user_aborted",
                    $"Escalation at stage '{s.Stage}' ended with choice '{normalized}'.");

            default:
                return Terminal(cleared, Escalate, "unknown_wait_kind",
                    $"Unsupported wait kind '{wait.Kind}' at stage '{s.Stage}'.");
        }
    }

    /// <summary>
    /// The answer becomes the next brief's notes, at every stage. At accept, when the
    /// client found gaps, the pointer to the local gap file stays after the answer.
    /// </summary>
    private static string? NotesAfterAnswer(DesktopCycleState s, string? answer)
    {
        if (string.IsNullOrWhiteSpace(answer)) return s.LastNotes;
        if (HasGapNote(s))
            return DesktopAuthors.Answer(answer, DesktopLoopSettle.ByPerson) + GapNoteAfterWords;
        return DesktopAuthors.Answer(answer, DesktopLoopSettle.ByPerson);
    }

    /// <summary>The acceptance check's own note is there, and nobody's words.</summary>
    private static bool HasGapNote(DesktopCycleState s) => s.Stage == Accept && s.LastNotesBy is null && s.LastNotes == AcceptGapNote;

    private const string GapNoteAfterWords = "\n\n" + AcceptGapNote;

    /// <summary>The reason code of the question about work that passes after the person sent it back.</summary>
    public const string AcceptanceReview = "acceptance_review";

    /// <summary>The reason code on <c>acceptance.not_judged</c>.</summary>
    public const string AcceptanceNotJudgedReason = "client_cannot_report_acceptance";

    /// <summary><c>run.finished</c> <c>acceptance</c>: the client's acceptance counts passed the guard.</summary>
    public const string AcceptanceJudged = "judged";

    /// <summary><c>run.finished</c> <c>acceptance</c>: a person accepted the change at the gaps question.</summary>
    public const string AcceptanceAcceptedByPerson = "accepted_by_person";

    /// <summary><c>run.finished</c> <c>acceptance</c>: the client cannot report acceptance, so nothing was judged.</summary>
    public const string AcceptanceNotJudged = "not_judged";

    /// <summary>
    /// True when this transition skipped the accept stage because the client did not declare the
    /// acceptance capability (review succeeded and went straight to delivery, or complete on v1).
    /// </summary>
    public static bool SkippedAcceptance(DesktopCycleState before, DesktopCycleState after)
        => before.Stage is Review or SettleOrchestrator or FileIssue && !before.IsChild && !before.AcceptanceSupported
           && after.PendingWait is null
           && after.Stage == NextStageAfterSuccess(Accept, before.IsChild, before.IsAtLeastV2, before.LocalDeliveryOnly);

    private static string NextStageAfterSuccess(string stage, bool isChild, bool isV2, bool localDeliveryOnly = false) => stage switch
    {
        Plan => Implement,
        Implement => Verify,
        Repair => Verify,
        Verify => isChild ? Complete : Sync,
        Sync => Review,
        Review => Accept,
        Accept => !isV2 ? Complete : localDeliveryOnly ? Merge : Push,
        Push => OpenPr,
        OpenPr => Merge,
        Merge => Complete,
        _ => Escalate,
    };

    /// <summary>
    /// Stage fallback when a requested action is denied or skipped:
    /// <list type="bullet">
    ///   <item><c>push</c> denied → skip <c>open_pull_request</c> (cannot open PR without a push) and try local <c>merge</c>.</item>
    ///   <item><c>open_pull_request</c> denied → fall back to local <c>merge</c>.</item>
    ///   <item><c>merge</c> denied → <c>complete</c> if a PR was already opened, otherwise <c>not_delivered</c>.</item>
    ///   <item>Any other stage denied → <c>not_delivered</c> (or <c>escalate</c> in a subtask child).</item>
    /// </list>
    /// </summary>
    private static DesktopCycleState ApplyActionDeniedFallback(DesktopCycleState s)
    {
        if (s.IsChild)
            return Terminal(s, Escalate, "action_denied_in_child",
                $"Subtask action at stage '{s.Stage}' was denied.");

        return s.Stage switch
        {
            Push or OpenPr => s with
            {
                IsRevision = false,
                ApprovedActionKey = null,
                Stage = Merge,
            },
            Merge => s.DeliveredViaPr
                ? Terminal(s, Complete, "delivered_via_pr",
                    "Pull request was opened; merge was declined by policy.")
                : Terminal(s, NotDelivered, "not_delivered",
                    "All delivery actions were denied; verified change remains on the local branch."),
            _ => Terminal(s, NotDelivered, "not_delivered",
                $"Action at stage '{s.Stage}' was denied; change was not delivered."),
        };
    }

    /// <summary>The reason code of the question about a denied commit, here and in <c>desktop-coding</c>, and of a child that ended on one.</summary>
    public const string CommitDenied = "action_denied";
    private const string CommitDeniedInChild = "action_denied_in_child";

    /// <summary>What the next coding part is told when the part before it stopped at a commit the person then let through.</summary>
    private const string PartGoesOnNote =
        "The part before this one stopped when its commit was denied. That work is now committed. Check what is there and finish what is still open, "
        + "with its tests, verification and self-review. Keep what is done.";

    public const string CommitDeniedNote = "The commit was denied. The work is still there. ";

    /// <summary>The next brief when the person lets a denied commit through.</summary>
    public static string CommitAfterAll(string? answer)
        => "The person let the commit go in after all. The work is already there: commit it as it is, change nothing else, and report this step again in full."
           + (string.IsNullOrWhiteSpace(answer) ? string.Empty : " They said: " + DesktopAuthors.Answer(answer, DesktopLoopSettle.ByPerson));

    /// <summary>
    /// The question about a denied commit: nothing is thrown away, and only the person says what it means. It is an approval of
    /// the commit, so the client lets exactly that through when they approve. No option has an action: the person's rules said no.
    /// </summary>
    /// <param name="stage">The stage whose commit it was.</param>
    /// <param name="seq">The wait's number in the run.</param>
    /// <param name="timeoutSeconds">How long it stays open.</param>
    /// <param name="approvalChanges">The run's client knows <see cref="ApprovalChanges.Choice"/>, which then says "change something" here too.</param>
    /// <param name="isPart">True when the run is part of an issue cycle, where <c>abort</c> ends the parent too.</param>
    internal static PendingHumanWait DeniedCommit(string stage, int seq, int timeoutSeconds, bool approvalChanges = false, bool isPart = false) => new PendingHumanWait
    {
        WaitId = $"wait-{stage}-{seq}",
        Kind = "action_approval",
        Purpose = WaitPurposes.Approval,
        ReasonCode = CommitDenied,
        Question = $"The commit of the {stage} step was denied. The work is kept, but not committed. What should Tamma do?",
        Options = new[]
        {
            new DesktopWaitOption("approve", "Commit it after all"),
            new DesktopWaitOption(approvalChanges ? ApprovalChanges.Choice : "retry", ApprovalChanges.Label),
            new DesktopWaitOption("abort", isPart ? DesktopLoopSettle.AbortWholeIssueLabel : "Stop this work"),
        },
        ActionKey = "commit",
        TimeoutSeconds = timeoutSeconds,
        OriginalReasonCode = CommitDenied,
    }.ForThePerson();

    private static DesktopCycleState DeniedCommitWait(DesktopCycleState s)
        => s with { WaitSeq = s.WaitSeq + 1, PendingWait = DeniedCommit(s.Stage, s.WaitSeq + 1, s.HumanWaitTimeoutSeconds, s.ApprovalChanges, isPart: s.IsChild) };

    private static DesktopCycleState PauseForApproval(DesktopCycleState s, string actionKey)
        => PauseForDecision(
            s,
            kind: "action_approval",
            reasonCode: "action_approval_required",
            actionKey: actionKey,
            question: $"Approval requested for action '{actionKey}' at stage '{s.Stage}'.",
            // Only of the stage's own action is it clear which work goes back.
            options: s.ApprovalChanges && actionKey == ActionKeyForStage(s.Stage)
                ? ApprovalChanges.With(ActionApprovalOptionsFor(s.Stage, actionKey)) : ActionApprovalOptionsFor(s.Stage, actionKey),
            originalReason: "action_denied",
            personOnly: s.SentBackActions?.Contains(actionKey) == true);

    /// <summary>
    /// The person wants a change before the action. A commit's stage does its work again; from a delivery the verified change goes
    /// to repair and through verify, sync, review and acceptance again. Nothing said about the earlier work carries over.
    /// </summary>
    private static DesktopCycleState ChangeFirst(DesktopCycleState s, PendingHumanWait wait)
    {
        var action = wait.ActionKey ?? ActionKeyForStage(s.Stage) ?? s.Stage;
        return s with
        {
            PendingWait = null,
            Stage = s.Stage is Push or OpenPr or Merge ? Repair : s.Stage,
            SentBackActions = With(s.SentBackActions, action),
            Rework = new ApprovalRework(wait.WaitId, s.Stage, action, wait.ReasonCode == CommitDenied) { Acceptance = s.Acceptance, DeliveredViaPr = s.DeliveredViaPr },
            Acceptance = null,
            DeliveredViaPr = false,
            LocalDeliveryOnly = s.LocalDeliveryOnly || (s.ApprovalChanges && s.Stage == Merge && !s.DeliveredViaPr),
            ApprovedActionKey = null,
            Attempts = new Dictionary<string, int>(),
            ReviewLoop = null,
            SettleExtraRounds = 0,
            Replanned = false,
            LastResultCode = null,
            AnsweredResultCode = null,
            IsRevision = true,
            LastNotes = ApprovalChanges.NoteFor(action),
            LastNotesBy = null,
            Said = DesktopAuthors.Add(s.Said, ApprovalChanges.SaidFor(action), DesktopLoopSettle.ByPerson),
        };
    }

    private static IReadOnlyList<string>? With(IReadOnlyList<string>? actions, string? action)
        => action is null ? actions : (actions ?? Array.Empty<string>()).Append(action).Distinct(StringComparer.Ordinal).ToList();

    private static IReadOnlyList<string>? Without(IReadOnlyList<string>? actions, string? action)
        => actions?.Where(a => a != action).ToList() is { Count: > 0 } left ? left : null;

    /// <summary>The work came back as it was: the person is told, and has the same approval in front of them again.</summary>
    private static DesktopCycleState AskUnchanged(DesktopCycleState s, ApprovalRework rework)
    {
        var back = s with
        {
            Stage = rework.Stage, Rework = null, IsRevision = false, LastNotes = null, LastNotesBy = null,
            Acceptance = rework.Acceptance, DeliveredViaPr = rework.DeliveredViaPr,
        };
        var asked = rework.Denied ? DeniedCommitWait(back) : PauseForApproval(back, rework.ActionKey);
        return asked with { PendingWait = asked.PendingWait! with { Question = ApprovalChanges.UnchangedNote + asked.PendingWait.Question } };
    }

    /// <summary>A stage whose action is the commit, in a run that can ask about it.</summary>
    private static bool IsCommitStage(DesktopCycleState s) => s.ProgressRules && (!s.IsChild || s.ApprovalChanges) && ActionKeyForStage(s.Stage) == "commit";

    /// <summary>An answer to another action than the stage's own is the person's: "approve" allows exactly that one.</summary>
    private static IReadOnlyList<DesktopWaitOption> ActionApprovalOptionsFor(string stage, string actionKey)
        => actionKey == ActionKeyForStage(stage) ? ActionApprovalOptionsFor(stage)
            : ActionApprovalOptionsFor(stage).Select(o => o with { ActionKey = null }).ToList();

    private static IReadOnlyList<DesktopWaitOption> ActionApprovalOptionsFor(string stage) => stage switch
    {
        Push => new[]
        {
            new DesktopWaitOption("approve", "Approve push", ActionKey: WaitActions.Push),
            new DesktopWaitOption("skip", "Skip push and merge locally", ActionKey: WaitActions.MergeLocal),
            new DesktopWaitOption("deny", "Deny push"),
        },
        OpenPr => new[]
        {
            new DesktopWaitOption("approve", "Approve pull request", ActionKey: WaitActions.OpenPullRequest),
            new DesktopWaitOption("skip", "Skip pull request and merge locally", ActionKey: WaitActions.MergeLocal),
            new DesktopWaitOption("deny", "Deny pull request"),
        },
        Merge => new[]
        {
            new DesktopWaitOption("approve", "Approve merge", ActionKey: WaitActions.Merge),
            new DesktopWaitOption("deny", "Deny merge"),
        },
        _ => new[]
        {
            new DesktopWaitOption("approve", "Approve", ActionKey: ActionKeyForStage(stage) == "commit" ? WaitActions.Commit : null),
            new DesktopWaitOption("deny", "Deny"),
        },
    };

    /// <summary>The questions that judge the plan or the finished work: the plan approval and final acceptance. They show what Tamma assumed.</summary>
    public static bool ShowsAssumptions(string stage, string kind)
        => kind == "plan_decision" || (stage == Accept && kind == "escalation");

    private static DesktopCycleState PauseForDecision(
        DesktopCycleState s,
        string kind,
        string reasonCode,
        string? actionKey,
        string question,
        IReadOnlyList<DesktopWaitOption> options,
        string originalReason,
        bool personOnly = false,
        bool? automaticRound = null,
        bool handedOver = false,
        string? purpose = null,
        int? timeoutSeconds = null)
    {
        var seq = s.WaitSeq + 1;
        var wait = new PendingHumanWait
            {
                WaitId = $"wait-{s.Stage}-{seq}",
                Kind = kind,
                // An escalation is one unless it offers to accept the finished work.
                Purpose = purpose ?? (kind is "action_approval" or "plan_decision" || options.Any(o => o.ActionKey == WaitActions.AcceptReview)
                    ? WaitPurposes.Approval : WaitPurposes.TechnicalStop),
                ReasonCode = reasonCode,
                Question = ShowsAssumptions(s.Stage, kind)
                    ? question + DesktopAssumptions.ChangesNote(ParseIssue(s.IssueJson).Assumptions, question.Length)
                    : question,
                Options = options,
                ActionKey = actionKey,
                TimeoutSeconds = timeoutSeconds ?? s.HumanWaitTimeoutSeconds,
                OriginalReasonCode = originalReason,
                AutomaticRound = automaticRound,
                HandedOver = handedOver,
            };
        return s with { WaitSeq = seq, PendingWait = personOnly ? wait.ForThePerson() : wait };
    }

    /// <summary>The terminal mailbox directive for a finished cycle.</summary>
    public static DesktopStepDirective TerminalDirective(DesktopCycleState s) => EndOf(s) with { CommitSentBack = s.SentBackActions?.Contains("commit") == true };

    private static DesktopStepDirective EndOf(DesktopCycleState s) => s.Stage switch
    {
        Complete => new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "done", AssumptionsJson = DesktopAssumptions.Json(ParseIssue(s.IssueJson).Assumptions) },
        NotDelivered => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.NotDelivered,
            StageId = "done",
            ReasonCode = s.ReasonCode ?? "not_delivered",
            Message = s.Message ?? "not delivered",
        },
        Halt => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Halt, StageId = "done",
            ReasonCode = s.ReasonCode ?? "step_budget_exhausted", Message = s.Message ?? "halted",
        },
        _ => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Escalate, StageId = LastRealStage(s),
            ReasonCode = s.ReasonCode ?? "escalated", Message = s.Message ?? "escalated",
            // The commit this part asks for is the person's, so the issue's question about it is too.
            NeedsPerson = s.ReasonCode is CommitLost or ChangedCheckout
                          || (s.ReasonCode == NeedsApprovalInChild && s.SentBackActions?.Contains("commit") == true),
        },
    };

    /// <summary>Wire <c>ChildOutcome</c> of a finished cycle.</summary>
    public static string ChildOutcomeOf(DesktopCycleState s) => s.Stage switch
    {
        Complete or NotDelivered => "completed",
        Halt => "halted",
        _ => "escalated",
    };

    /// <summary>Event-ledger outcome code for <c>run.finished</c>.</summary>
    public static string RunOutcomeOf(DesktopCycleState s) => s.Stage switch
    {
        Complete => "completed",
        NotDelivered => "not_delivered",
        Halt => "halted",
        _ => "escalated",
    };

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>Verify and repair share one attempt count, so a verify ⇄ repair loop reaches the re-plan.</summary>
    /// <summary>Acceptance gaps spend the review budget (one rework budget for both).</summary>
    public static string BudgetKey(string stage) => stage switch
    {
        Repair or Sync => Verify,
        Accept => Review,
        _ => stage,
    };

    /// <summary>
    /// With <see cref="DesktopCycleState.ProgressRules"/>, where a pass starts a stage's count over, each has its own: a review
    /// that passes says nothing about acceptance, nor a verification about a base that keeps moving.
    /// </summary>
    private static string OwnBudgetKey(string stage) => stage == Repair ? Verify : stage;

    private const string BaseMoved = "base_moved";

    private const string NeedsApprovalInChild = "needs_approval_in_child";

    private static DesktopCycleState Passed(DesktopCycleState s, params string[] keys)
        => !s.ProgressRules || !keys.Any(s.Attempts.ContainsKey) ? s : s with { Attempts = Without(s.Attempts, keys) };

    internal static Dictionary<string, int> Without(IReadOnlyDictionary<string, int> attempts, params string[] keys)
        => attempts.Where(a => !keys.Contains(a.Key)).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);

    private const string AcceptGoal =
        "Final acceptance. Check the change against the issue's accepted acceptance criteria, one by one. "
        + "First, as tester, mark each criterion met, unmet or untested, with evidence from the diff (`git diff base...HEAD`) "
        + "and the last verify results. Then decide: accept only when every criterion is met. Never add, split or reword criteria. "
        + "Write the per-criterion results and the gap list to the run folder's acceptance.json and record the result on the issue's tracker "
        + "(a comment and one label: tamma:accepted, tamma:acceptance-gaps or tamma:needs-human). "
        + "Report succeeded when all are met, needs_revision when there are gaps, and blocked when the issue has no acceptance criteria "
        + "or you are unsure. Put only the counts in the receipt (acceptance: criteria, met, unmet, untested), never criterion text.";

    /// <summary>Acceptance judges the criteria as written, so a finding on one is a gap, not a new criterion.</summary>
    private const string AcceptAssumptionRule =
        DesktopAssumptions.CheckRule + " Mark such a criterion unmet and say in the gap list what it conflicts with.";

    /// <summary>The note the cell keeps after an acceptance step: a pointer, never the gaps.</summary>
    public const string AcceptGapNote =
        "Final acceptance found gaps. Fix every gap listed in the run folder's acceptance.json, with tests, and change nothing else.";

    /// <summary>As above, next to what the person wrote.</summary>
    private const string AcceptGapsToo =
        "Final acceptance also found gaps, listed in the run folder's acceptance.json. Fix those too, with tests.";

    private static IReadOnlyList<DesktopWaitOption> EscalationOptionsFor(string stage, bool canAccept = false)
    {
        if (stage != Accept)
            return new[]
            {
                new DesktopWaitOption("retry", "Continue with my answer"),
                new DesktopWaitOption("abort", "Stop this work"),
            };

        var options = new List<DesktopWaitOption>();
        if (canAccept) options.Add(new DesktopWaitOption("accept", "Accept the change", ActionKey: WaitActions.AcceptReview));
        options.Add(new DesktopWaitOption("revise", "Send it back to implement"));
        options.Add(new DesktopWaitOption("abort", "Stop this work"));
        return options;
    }

    internal static string AcceptanceReceiptJson(StepReceipt receipt)
        => BrainCellWire.Serialize(new { status = receipt.Status, acceptance = receipt.Acceptance });

    /// <summary>The <c>acceptance</c> counts of a receipt, or null when absent or unreadable.</summary>
    public static AcceptanceCounts? AcceptanceCountsOf(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("acceptance", out var a)
                || a.ValueKind != JsonValueKind.Object)
                return null;
            static int N(JsonElement e, string name)
                => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) ? n : -1;
            var counts = new AcceptanceCounts
            {
                Criteria = N(a, "criteria"), Met = N(a, "met"), Unmet = N(a, "unmet"), Untested = N(a, "untested"),
            };
            return counts.Criteria < 0 || counts.Met < 0 || counts.Unmet < 0 || counts.Untested < 0 ? null : counts;
        }
        catch (JsonException) { return null; }
    }

    public static string Serialize(DesktopCycleState s) => JsonSerializer.Serialize(s, StateJson);

    public static DesktopCycleState Deserialize(string json)
        => JsonSerializer.Deserialize<DesktopCycleState>(json, StateJson)
           ?? throw new InvalidOperationException("Empty desktop cycle state.");

    public static IssueContext ParseIssue(string? issueJson)
    {
        if (string.IsNullOrWhiteSpace(issueJson))
            throw new InvalidOperationException("Desktop cycle requires an issue.");
        return BrainCellWire.Deserialize<IssueContext>(issueJson);
    }

    private static DesktopCycleState Terminal(DesktopCycleState s, string stage, string reason, string message)
        => s with { Stage = stage, ReasonCode = reason, Message = message, LastStage = s.Stage, PendingWait = null };

    private static string LastRealStage(DesktopCycleState s) => s.LastStage ?? "done";

    private static string? NotesOf(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String
                ? WireText.Shorten(n.GetString()!, 2_000)
                : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>The sync receipt's <c>changed</c> flag. Only an explicit <c>true</c> sends the cycle back to verify.</summary>
    public static bool ChangedOf(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("changed", out var c)
                   && c.ValueKind == JsonValueKind.True;
        }
        catch (JsonException) { return false; }
    }

    private static string? ActionKeyOf(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("action_key", out var k) && k.ValueKind == JsonValueKind.String
                ? Truncate(k.GetString()!, 64)
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static string Brief(DesktopCycleState s, IssueContext issue, string goal, int attempt)
    {
        var (stage, lastNotes, approvedActionKey) = (s.Stage, s.LastNotes, s.ApprovedActionKey);
        var sb = new BriefText();
        sb.Append("# ").Append(char.ToUpperInvariant(stage[0])).Append(stage[1..]).Append("\n\n");
        sb.Append(goal).Append("\n\n");
        if (stage == Review && DesktopChecksAbsent.ReviewNote(s.ChecksAbsent) is { } absentNote)
            sb.Append(absentNote).Append("\n\n");
        if (!string.IsNullOrWhiteSpace(approvedActionKey))
            sb.Append("Approval granted for action `").Append(approvedActionKey).Append("`. Proceed with execution.\n\n");
        sb.Append("## Issue\n\n").Append(DesktopRequest.Section(issue));
        if (issue.Labels.Count > 0) sb.Append("Labels: ").Append(string.Join(", ", issue.Labels.Take(16))).Append('\n');
        if (!string.IsNullOrWhiteSpace(issue.Language)) sb.Append("Language: ").Append(issue.Language).Append('\n');
        if (issue.OriginalRequest is { } request) sb.Append("\n## Original request\n\n").Append(Truncate(request, 4_000)).Append('\n');
        sb.AppendPersons(issue.PersonSaid).AppendSaid(s.Said, attempt > 0 || approvedActionKey is not null ? lastNotes : null, stage is Plan or Implement or Repair or Review ? s.LoopDirection : null);
        sb.AppendAssumptions(issue.Assumptions);
        if (stage is Plan or Implement or Repair)
            sb.Append(DesktopLoopSettle.DirectionSection(s.LoopDirection, s.LoopDirectionBy, lastNotes));
        else if (stage == Review && DesktopLoopSettle.DirectionForReview(s.LoopDirection, s.LoopDirectionBy) is { Length: > 0 } direction)
            sb.Append("\n## Direction for this work\n\n").Append(direction.Trim()).Append(DesktopAuthors.NewerThanDirection(s.Said, s.LoopDirection)).Append('\n');
        if (attempt > 0)
        {
            sb.Append("\n## Revision ").Append(attempt.ToString(CultureInfo.InvariantCulture)).Append("\n\n");
            sb.Append("The previous attempt was not accepted. Address the findings before anything else.\n");
            if (PersonsWords(s) is { } words)
                sb.Append("\nAnswer from the person:\n\n").Append(DesktopAuthors.Quote(words.Text)).Append('\n').Append(words.Gaps ? "\n" + AcceptGapsToo + "\n" : string.Empty);
            else if (!string.IsNullOrWhiteSpace(lastNotes))
            {
                sb.Append(s.LastNotesBy is { } by ? $"\nAnswer from the {DesktopAuthors.Name(by)}:\n\n" : "\nPrevious notes:\n\n");
                (HoldsPersonsWords(s) ? sb.Append(DesktopAuthors.Quote(lastNotes)) : sb.AppendNotes(lastNotes)).Append('\n');
            }
        }
        else if (!string.IsNullOrWhiteSpace(lastNotes) && !string.IsNullOrWhiteSpace(approvedActionKey))
        {
            sb.Append("\nDecision notes:\n\n").Append(DesktopAuthors.Quote(lastNotes)).Append('\n');
        }
        return sb.ToString();
    }

    /// <summary>The notes are, or have in them, what the person wrote: a commit let through and a direction quote it.</summary>
    private static bool HoldsPersonsWords(DesktopCycleState s)
        => s.ApprovedActionKey is not null
           || (s.LoopDirectionBy == DesktopLoopSettle.ByPerson && s.LoopDirection is { } words && s.LastNotes!.Contains(words, StringComparison.Ordinal));

    internal static string Truncate(string s, int max) => WireText.Cut(s, max);
}
