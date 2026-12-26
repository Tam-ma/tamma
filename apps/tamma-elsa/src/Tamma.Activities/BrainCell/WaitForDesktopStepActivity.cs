using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Wave 15A — hands ONE compiled step to a Desktop/SaaS client through the tamma-brain
/// gateway and WAITS DURABLY for its receipt.
///
/// <para><b>Execute mode</b> (<see cref="StepJson"/> set): writes an <c>execute</c> directive
/// carrying the wire <c>InternalStep</c> into the instance's step mailbox
/// (<see cref="DesktopStepMailbox"/>), creates a bookmark and suspends. The instance is
/// Suspended with no thread and no in-memory task; the directive and the bookmark are both in the
/// persisted workflow state. <c>POST /internal/brain/v1/workflows/next-step</c> resumes the
/// bookmark with the client's receipt and the activity routes out by its status.</para>
///
/// <para><b>Fan-out mode</b> (<see cref="FanOutJson"/> set): writes a <c>spawn_request</c>
/// directive and suspends; the bridge starts the child instances and resumes with their ids;
/// the activity then writes an <c>await_children</c> directive and suspends again on the
/// fan-in bookmark. The next <c>next-step</c> delivers the gateway-verified child outcomes
/// (<see cref="DesktopStepMailbox.InputChildren"/>).</para>
///
/// <para>A <see cref="StepJson"/> made by <see cref="SubFlowJson"/> is a fan-out of one child (a catalog
/// stage with <c>sub_flow</c>), so flow files need no other wiring for it.</para>
///
/// <para><b>Outcomes.</b> <c>Succeeded</c> / <c>NeedsRevision</c> / <c>Failed</c> /
/// <c>Blocked</c> mirror the receipt status, with two fail-closed rules: a <c>succeeded</c>
/// receipt that reports a failing gate flag (<c>tests_passed</c>, <c>lint_passed</c> or
/// <c>review_approved</c> = false) routes <c>NeedsRevision</c>, and an unreadable receipt routes
/// <c>Failed</c>. At fan-in every child must be <c>completed</c> for <c>Succeeded</c>; a halted
/// child routes <c>Blocked</c>, an escalated one <c>Failed</c>.</para>
/// </summary>
[Activity(
    "Tamma.BrainCell",
    "Wait For Desktop Step",
    "Emit one step for a tamma-brain client, then suspend on a durable bookmark until its receipt arrives")]
[FlowNode(OutcomeSucceeded, OutcomeNeedsRevision, OutcomeFailed, OutcomeBlocked, OutcomeNeedsApproval, OutcomeDenied, OutcomeExpired)]
public class WaitForDesktopStepActivity : Activity
{
    public const string OutcomeSucceeded = "Succeeded";
    public const string OutcomeNeedsRevision = "NeedsRevision";
    public const string OutcomeFailed = "Failed";
    public const string OutcomeBlocked = "Blocked";
    public const string OutcomeNeedsApproval = "NeedsApproval";
    public const string OutcomeDenied = "Denied";
    public const string OutcomeExpired = "Expired";

    public const string StepBookmarkName = "tamma-brain-step";
    public const string SpawnBookmarkName = "tamma-brain-spawn";
    public const string FanInBookmarkName = "tamma-brain-fan-in";
    public const string EffectCheckBookmarkName = "tamma-brain-effect-check";

    private const string SubFlowKey = "sub_flow";
    private const string ChildIdsProperty = "Tamma:BrainCell:ChildIds";
    private const string StepWaitStartedAtMsProperty = "Tamma:BrainCell:StepWaitStartedAtMs";
    private const string RequiredFlagsProperty = "Tamma:BrainCell:RequiredFlags";
    private const string RetryCountProperty = "Tamma:BrainCell:TempRetryCount";
    private const string RetryDeadlineMsProperty = "Tamma:BrainCell:TempRetryDeadlineMs";
    private const string RetryStepJsonProperty = "Tamma:BrainCell:TempRetryStepJson";
    private const string RetryTimerIdProperty = "Tamma:BrainCell:TempRetryTimerId";
    private const string RetryClaimedTimerIdProperty = "Tamma:BrainCell:TempRetryClaimedTimerId";
    private const string PendingEffectReceiptProperty = "Tamma:BrainCell:PendingEffectReceipt";
    private const string PendingEffectOutcomeProperty = "Tamma:BrainCell:PendingEffectOutcome";

    /// <summary>
    /// Optional lookup <c>(callType, callKey) =&gt; bool?</c> backed by <c>CatalogCalls.Find(type, key)?.Changes</c>.
    /// Wired at server composition so <see cref="RiskyActionRetryGuard"/> reads the exact call catalog metadata.
    /// </summary>
    public static Func<string, string?, bool?>? CallChangesLookup { get; set; }

    /// <summary>The actions the step asks for, fixed when it is handed out.</summary>
    private const string ActionKeysProperty = "ActionKeys";

    /// <summary>The step said that it takes <see cref="DesktopActionOutcomes.NothingToDo"/>.</summary>
    private const string TakesNothingToDoProperty = "TakesNothingToDo";

    public const string FlagTestsPassed = "tests_passed";
    public const string FlagLintPassed = "lint_passed";
    public const string FlagReviewApproved = "review_approved";

    /// <summary>
    /// A required-flag token, not a wire flag: <c>lint_passed: true</c>, or no <c>lint_passed</c>
    /// with the receipt's <c>coding.checks</c> marking <c>lint</c> as <c>n/a</c>. This is what a
    /// <c>desktop-coding</c> verify sends on a project with no confirmed lint command.
    /// </summary>
    public const string RequireLintPassedOrNotApplicable = "lint_passed|n/a";

    /// <summary>The Desktop coding root, whose verify marks a missing linter <c>n/a</c>.</summary>
    public const string CodingWorkflowId = "desktop-coding";

    /// <summary>The Desktop debug root, whose verify sends <c>lint_passed</c> only when lint ran.</summary>
    public const string DebugWorkflowId = "desktop-debug";

    /// <summary>
    /// The coded Desktop roots whose <c>review</c> stage is a reviewer turn that reports
    /// <c>review_approved</c>. Only these read meaning into a stage named <c>review</c>; a store
    /// (catalog) flow declares what a stage proves through its kind and proof instead.
    /// </summary>
    public static readonly IReadOnlySet<string> CodedReviewStageWorkflowIds =
        new HashSet<string>(StringComparer.Ordinal) { "desktop-issue-cycle", "desktop-subtask", DebugWorkflowId };

    private readonly ILogger<WaitForDesktopStepActivity>? _logger;

    [Input(Description = "Stage id of the step (e.g. plan, implement, verify, review)")]
    public Input<string> StageId { get; set; } = new(string.Empty);

    [Input(Description = "Wire InternalStep JSON (execute mode)")]
    public Input<string?> StepJson { get; set; } = new((string?)null);

    [Input(Description = "JSON array of DesktopChildRequest (fan-out mode). Takes precedence over StepJson when non-empty.")]
    public Input<string?> FanOutJson { get; set; } = new((string?)null);

    [Input(Description = "Fan-in waits for every child")]
    public Input<bool> AwaitAll { get; set; } = new(true);

    [Output(Description = "The routed outcome (Succeeded | NeedsRevision | Failed | Blocked)")]
    public Output<string> Outcome { get; set; } = default!;

    [Output(Description = "The receipt JSON delivered on resume")]
    public Output<string?> ReceiptJson { get; set; } = default!;

    [Output(Description = "JSON array of DesktopChildResult delivered at fan-in")]
    public Output<string?> ChildResultsJson { get; set; } = default!;

    [JsonConstructor]
    public WaitForDesktopStepActivity() { }

    public WaitForDesktopStepActivity(ILogger<WaitForDesktopStepActivity> logger) => _logger = logger;

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        if (string.IsNullOrWhiteSpace(stage))
            throw new InvalidOperationException("WaitForDesktopStepActivity requires a StageId.");

        var children = ParseChildRequests(FanOutJson.GetOrDefault(context));
        var subFlow = children.Count == 0 ? SubFlowsOf(StepJson.GetOrDefault(context)) : null;
        if (subFlow is not null) children = subFlow.Children;
        if (children.Count > 0)
        {
            var spawn = context.CreateBookmark(new CreateBookmarkArgs
            {
                BookmarkName = SpawnBookmarkName,
                Callback = OnChildrenSpawnedAsync,
            });
            WriteDirective(context, new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.SpawnRequest,
                StageId = stage,
                BookmarkId = spawn.Id,
                ChildRequests = children,
                AwaitAll = AwaitAll.GetOrDefault(context),
                SubFlow = subFlow is not null,
                ForEachJson = subFlow?.ForEachJson,
                OutputJson = subFlow?.OutputJson,
                CountTargets = subFlow?.CountTargets,
            });
            StartWait(context, stage, "fan_out", children.Count);
            _logger?.LogInformation("Brain step {Stage}: fan-out of {Count} children requested", stage, children.Count);
            return;
        }

        var stepJson = StepJson.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(stepJson))
            throw new InvalidOperationException("WaitForDesktopStepActivity requires StepJson or FanOutJson.");

        // What a succeeded receipt for this step must prove, fixed when the step is handed out.
        context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
        context.SetProperty(RetryStepJsonProperty, stepJson);
        context.SetProperty(RetryCountProperty, 0);
        context.SetProperty(RetryDeadlineMsProperty, 0L);
        context.SetProperty(PendingEffectReceiptProperty, string.Empty);
        context.SetProperty(PendingEffectOutcomeProperty, string.Empty);
        context.SetProperty(
            RequiredFlagsProperty,
            string.Join(",", RequiredFlagsFor(stepJson, context.WorkflowExecutionContext.Workflow.Identity.DefinitionId)));
        context.SetProperty(ActionKeysProperty, string.Join(",", ActionKeysOf(stepJson)));
        if (TakesNothingToDo(stepJson)) context.SetProperty(TakesNothingToDoProperty, "true");
        var bookmark = context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = StepBookmarkName,
            Callback = OnReceiptAsync,
        });
        WriteDirective(context, new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Execute,
            StageId = stage,
            BookmarkId = bookmark.Id,
            StepJson = stepJson,
            SentAtMs = (context.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds(),
        });
        StartWait(context, stage, "step", null);
        _logger?.LogInformation("Brain step {Stage}: suspended awaiting the client receipt", stage);
        await ValueTask.CompletedTask;
    }

    /// <summary>The client's receipt (or suspension expiry signal) arrived.</summary>
    private async ValueTask OnReceiptAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        // A card on the computer had all the time there is, so retention counts the run's age again from now.
        if (context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.StepWaitProperty))
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.AnsweredAtProperty] =
                (context.GetService<TimeProvider>() ?? TimeProvider.System).GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        if (await ExpiredAsync(context, stage)) return;

        var receipt = ReadString(context.WorkflowInput, DesktopStepMailbox.InputReceipt);
        var tempRetryOn = string.Equals(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputTemporaryErrorRetry),
            "true",
            StringComparison.OrdinalIgnoreCase);

        // An instance suspended before this property existed has none: it keeps the old routing.
        var required = (context.GetProperty<string>(RequiredFlagsProperty) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var outcome = OutcomeForReceipt(receipt, required);

        // Per-call capability check (Finding #6) + risky-action guard BEFORE every automatic repeat (Finding #5)
        // + durable backoff timer for temporary errors (Goal A).
        if (tempRetryOn && outcome is OutcomeFailed or OutcomeNeedsRevision or OutcomeBlocked)
        {
            if (TryGuardAndRetry(context, stage, receipt, outcome, effectStatusOverride: null))
                return;
            // If guard recorded a lasting error (e.g. action_already_applied / risky_action_unverified on a NeedsRevision),
            // route as OutcomeFailed so policies never blindly repeat the risky step!
            if (context.WorkflowExecutionContext.Properties.ContainsKey(DesktopStepMailbox.LastingErrorReasonProperty))
                outcome = OutcomeFailed;
        }

        await CompleteStepAsync(context, stage, receipt, outcome);
    }

    private async ValueTask CompleteStepAsync(ActivityExecutionContext context, string stage, string? receipt, string outcome)
    {
        Outcome.Set(context, outcome);
        ReceiptJson.Set(context, receipt);
        ChildResultsJson.Set(context, (string?)null);

        EndWait(context, stage, outcome);
        var (actionKey, actionOutcome) = ExtractActionFields(receipt, outcome);
        if (actionKey is not null || actionOutcome is not null)
        {
            // What the step asked for goes on record, not what the client calls it. With several actions the client says which one.
            var own = (context.GetProperty<string>(ActionKeysProperty) ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
            actionKey = own.Length == 1 ? own[0] : own.FirstOrDefault(k => k == actionKey);
        }
        if (actionKey is not null || actionOutcome is not null)
        {
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.ActionOutcome,
                stageId: stage,
                actionKey: actionKey,
                actionOutcome: actionOutcome,
                reasonCode: actionOutcome == DesktopActionOutcomes.NothingToDo && context.GetProperty<string>(TakesNothingToDoProperty) == "true" ? DesktopActionOutcomes.ReasonNothingToCommit : null);
        }

        _logger?.LogInformation("Brain step {Stage}: receipt routed {Outcome}", stage, outcome);
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    /// <summary>
    /// Desktop responded to our <see cref="DesktopDirectiveKinds.CheckEffect"/> request with <c>effect_status</c>.
    /// </summary>
    private async ValueTask OnEffectCheckReceiptAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        if (await ExpiredAsync(context, stage)) return;

        var checkReceipt = ReadString(context.WorkflowInput, DesktopStepMailbox.InputReceipt);
        var effectStatus = RiskyActionRetryGuard.ReadEffectStatus(checkReceipt) ?? RiskyActionRetryGuard.EffectUnknown;
        var originalReceipt = context.GetProperty<string>(PendingEffectReceiptProperty);
        var originalOutcome = context.GetProperty<string>(PendingEffectOutcomeProperty);
        if (string.IsNullOrEmpty(originalOutcome)) originalOutcome = OutcomeFailed;

        context.SetProperty(PendingEffectReceiptProperty, string.Empty);
        context.SetProperty(PendingEffectOutcomeProperty, string.Empty);

        var tempRetryOn = string.Equals(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputTemporaryErrorRetry),
            "true",
            StringComparison.OrdinalIgnoreCase);

        if (effectStatus == RiskyActionRetryGuard.EffectAlreadyApplied)
        {
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.ActionAlreadyApplied;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.ActionAlreadyApplied);
            await CompleteStepAsync(context, stage, originalReceipt, OutcomeFailed);
            return;
        }

        if (effectStatus != RiskyActionRetryGuard.EffectNotApplied)
        {
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.RiskyActionUnverified;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.RiskyActionUnverified);
            await CompleteStepAsync(context, stage, originalReceipt, OutcomeFailed);
            return;
        }

        // Verified not_applied! If the original error was temporary (and client still supports temporary_error_retry), schedule backoff retry.
        if (tempRetryOn && TryGuardAndRetry(context, stage, originalReceipt, originalOutcome, effectStatusOverride: RiskyActionRetryGuard.EffectNotApplied))
            return;

        // Original error was lasting, verified not_applied -> safe to complete with original outcome.
        await CompleteStepAsync(context, stage, originalReceipt, originalOutcome);
    }

    /// <summary>
    /// Guards risky external actions BEFORE every automatic repeat (regardless of error kind) and schedules durable
    /// backoff timers for temporary errors using a persisted wall-clock deadline.
    /// Returns <c>true</c> when the activity stays suspended (waiting on <c>check_effect</c> or <c>retry_wait</c>).
    /// </summary>
    private bool TryGuardAndRetry(
        ActivityExecutionContext context,
        string stage,
        string? receiptJson,
        string routedOutcome,
        string? effectStatusOverride)
    {
        var stepJson = context.GetProperty<string>(RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
        var classification = StepErrorClassifier.Classify(receiptJson);

        // Rule C (Finding #5): guard risky external actions BEFORE ANY automatic repeat, whatever the error!
        // Evaluate using the override when we just finished a Desktop check_effect round-trip.
        var evalReceipt = effectStatusOverride is not null
            ? $"{{\"effect_status\":\"{effectStatusOverride}\"}}"
            : receiptJson;
        var riskDecision = RiskyActionRetryGuard.Evaluate(stepJson, evalReceipt, CallChangesLookup);

        if (riskDecision.IsRisky)
        {
            // 1. Already applied -> NEVER repeat, whatever the error (temporary OR lasting)!
            if (riskDecision.Verdict == RiskyRetryVerdict.AlreadyApplied)
            {
                context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.ActionAlreadyApplied;
                DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.ActionAlreadyApplied);
                _logger?.LogInformation("Brain step {Stage}: risky action already_applied; refusing automatic repeat", stage);
                return false;
            }

            // 2. Unknown after Desktop check -> NEVER repeat blindly!
            if (riskDecision.Verdict == RiskyRetryVerdict.CannotVerify)
            {
                context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.RiskyActionUnverified;
                DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.RiskyActionUnverified);
                _logger?.LogInformation("Brain step {Stage}: risky action effect_status=unknown; refusing automatic repeat", stage);
                return false;
            }

            // 3. Not checked yet on Desktop (effect_status absent) on a failed/non-succeeded risky action step:
            //    POINT2.md: first a check on the Desktop, then orchestrator, then person!
            //    (Skip if this is a clean refusal/failed check on a non-external turn; only check when a risky external action was attempted.)
            if (riskDecision.Verdict == RiskyRetryVerdict.NeedsCheck
                && effectStatusOverride is null
                && (classification.Kind == StepErrorKind.Temporary
                    || (routedOutcome == OutcomeFailed && classification.ReasonCode is not (StepErrorClassifier.ActionDenied or StepErrorClassifier.ApprovalMissing or StepErrorClassifier.CheckFailed))))
            {
                context.SetProperty(PendingEffectReceiptProperty, receiptJson ?? string.Empty);
                context.SetProperty(PendingEffectOutcomeProperty, routedOutcome);
                var checkBookmark = context.CreateBookmark(new CreateBookmarkArgs
                {
                    BookmarkName = EffectCheckBookmarkName,
                    Callback = OnEffectCheckReceiptAsync,
                });
                WriteDirective(context, new DesktopStepDirective
                {
                    Kind = DesktopDirectiveKinds.CheckEffect,
                    StageId = stage,
                    BookmarkId = checkBookmark.Id,
                    StepJson = stepJson,
                    WaitReasonCode = classification.ReasonCode ?? StepErrorClassifier.StepFailed,
                    EffectCheckKind = riskDecision.CheckKind ?? RiskyActionRetryGuard.CheckExternal,
                    EffectCheckActions = riskDecision.RiskyActions,
                });
                DesktopEventLedger.Append(
                    context,
                    DesktopRunEventKinds.EffectCheckRequested,
                    stageId: stage,
                    actionKey: riskDecision.RiskyActions.FirstOrDefault(),
                    reasonCode: riskDecision.CheckKind ?? RiskyActionRetryGuard.CheckExternal);
                _logger?.LogInformation(
                    "Brain step {Stage}: requesting Desktop check_effect ({CheckKind}) before deciding retry",
                    stage, riskDecision.CheckKind);
                return true;
            }
        }

        if (classification.Kind == StepErrorKind.AccountLimit)
        {
            // Rule B: Desktop picks the next account with no pause; cell never inserts a backoff wait.
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.AccountLimit;
            return false;
        }
        if (classification.Kind == StepErrorKind.MissingTool)
        {
            // Rule D: missing tool is a lasting error, reason carried.
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.ToolMissing;
            return false;
        }
        if (classification.Kind != StepErrorKind.Temporary)
            return false;

        var scheduleJson = context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.RetryBackoffSecondsProperty, out var rawSched)
            ? DesktopStepMailbox.ExtractString(rawSched)
            : null;
        var schedule = RetryBackoffSchedule.FromJson(scheduleJson);
        var retriesDone = context.GetProperty<int>(RetryCountProperty);

        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();

        // Finding #9: persist a wall-clock deadline on the first temporary error so work + downtime count too.
        var deadlineMs = context.GetProperty<long>(RetryDeadlineMsProperty);
        if (deadlineMs <= 0)
        {
            deadlineMs = nowMs + schedule.TotalWindowMs;
            context.SetProperty(RetryDeadlineMsProperty, deadlineMs);
        }

        var decision = schedule.NextDecisionWithDeadline(retriesDone, nowMs, deadlineMs, classification.RetryAfterMs);
        if (!decision.ShouldRetry)
        {
            var stopReason = decision.StopReason ?? StepErrorClassifier.TemporaryErrorExhausted;
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = stopReason;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: stopReason);
            _logger?.LogInformation("Brain step {Stage}: temporary error ({Error}) stopped retrying ({StopReason})",
                stage, classification.ReasonCode, stopReason);
            return false;
        }

        var retryAtMs = nowMs + decision.PauseMs;
        // Finding #7: always unique timer id, never truncated by stage id length!
        var timerId = $"retry-{Guid.NewGuid():N}";

        context.SetProperty(RetryCountProperty, decision.Attempt);
        context.SetProperty(RetryTimerIdProperty, timerId);

        // Durable Elsa timer: survives cell restart and is removed if the run is cancelled.
        context.DelayFor(TimeSpan.FromMilliseconds(Math.Max(1, decision.PauseMs)), OnRetryTimerAsync);
        var delayBookmarkId = context.Bookmarks.LastOrDefault()?.Id ?? timerId;

        WriteDirective(context, new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.RetryWait,
            StageId = stage,
            BookmarkId = delayBookmarkId,
            StepJson = stepJson,
            WaitReasonCode = classification.ReasonCode,
            RetryAtMs = retryAtMs,
            RetryAttempt = decision.Attempt,
            RetryMaxAttempts = decision.MaxAttempts,
        });

        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.RetryScheduled,
            stageId: stage,
            reasonCode: classification.ReasonCode);

        _logger?.LogInformation(
            "Brain step {Stage}: temporary error ({Error}) scheduled durable retry {Attempt}/{Max} in {PauseMs}ms",
            stage, classification.ReasonCode, decision.Attempt, decision.MaxAttempts, decision.PauseMs);
        return true;
    }

    /// <summary>Durable backoff timer fired: re-emit the step with a fresh bookmark so the client executes it again.</summary>
    private ValueTask OnRetryTimerAsync(ActivityExecutionContext context)
    {
        var timerId = context.GetProperty<string>(RetryTimerIdProperty);
        if (!string.IsNullOrEmpty(timerId))
        {
            if (string.Equals(context.GetProperty<string>(RetryClaimedTimerIdProperty), timerId, StringComparison.Ordinal))
                return ValueTask.CompletedTask;
            context.SetProperty(RetryClaimedTimerIdProperty, timerId);
        }

        var stage = StageId.Get(context);
        var stepJson = context.GetProperty<string>(RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(stepJson))
            throw new InvalidOperationException($"WaitForDesktopStepActivity retry timer at stage '{stage}' has no StepJson.");

        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var bookmark = context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = StepBookmarkName,
            Callback = OnReceiptAsync,
        });
        WriteDirective(context, new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Execute,
            StageId = stage,
            BookmarkId = bookmark.Id,
            StepJson = stepJson,
            SentAtMs = time.GetUtcNow().ToUnixTimeMilliseconds(),
        });
        DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryReady, stageId: stage);
        StartWait(context, stage, "step", null);
        _logger?.LogInformation("Brain step {Stage}: durable retry timer fired; step re-emitted", stage);
        return ValueTask.CompletedTask;
    }

    /// <summary>Ends the wait when the resume says the suspension window expired.</summary>
    private async ValueTask<bool> ExpiredAsync(ActivityExecutionContext context, string stage)
    {
        if (!string.Equals(
                ReadString(context.WorkflowInput, DesktopStepMailbox.InputStepExpired),
                "true",
                StringComparison.OrdinalIgnoreCase))
            return false;

        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.RanOutProperty] = "true";
        Outcome.Set(context, OutcomeExpired);
        // Only there when the cell found a refusal in a flow this step started.
        ReceiptJson.Set(context, ReadString(context.WorkflowInput, DesktopStepMailbox.InputReceipt));
        ChildResultsJson.Set(context, (string?)null);

        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.HumanWaitExpired,
            stageId: stage,
            reasonCode: "suspension_expired",
            waitedMs: DesktopEventLedger.WaitedMs(context, context.GetProperty<long>(StepWaitStartedAtMsProperty)));
        EndWait(context, stage, OutcomeExpired);

        _logger?.LogInformation("Brain step {Stage}: client suspension window expired; terminating workflow", stage);
        await context.CompleteActivityWithOutcomesAsync(OutcomeExpired);
        return true;
    }

    /// <summary>The cell starts waiting on the Desktop client: record it (DCB) and when.</summary>
    private static void StartWait(ActivityExecutionContext context, string stage, string mode, int? children)
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        context.SetProperty(StepWaitStartedAtMsProperty, time.GetUtcNow().ToUnixTimeMilliseconds());
        context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.RanOutProperty);
        var data = new Dictionary<string, object?> { ["stageId"] = stage, ["mode"] = mode };
        if (children is not null) data["children"] = children;
        DesktopEventLedger.EmitToEventStream(context, BrainWaitEvents.StepWaiting, stage, data);
    }

    /// <summary>
    /// The wait ended (receipt, fan-in or expiry): record the outcome and how long it took. Each
    /// bookmark resumes once (the bridge claims it, and Elsa burns it), so this runs once per wait.
    /// A run cancelled mid-wait is closed by <c>BRAIN.RUN.CANCELLED</c>, written by the bridge.
    /// </summary>
    private static void EndWait(ActivityExecutionContext context, string stage, string outcome)
    {
        var data = new Dictionary<string, object?> { ["stageId"] = stage, ["outcome"] = outcome };
        if (DesktopEventLedger.WaitedMs(context, context.GetProperty<long>(StepWaitStartedAtMsProperty)) is long waited)
            data["waitedMs"] = waited;
        DesktopEventLedger.EmitToEventStream(context, BrainWaitEvents.StepReceived, stage, data,
            outcome is OutcomeSucceeded or OutcomeNeedsRevision or OutcomeNeedsApproval ? "info" : "warning");
    }

    /// <summary>The bridge started the children; now wait at fan-in.</summary>
    private async ValueTask OnChildrenSpawnedAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        if (await ExpiredAsync(context, stage)) return;

        var ids = ParseStringArray(ReadString(context.WorkflowInput, DesktopStepMailbox.InputSpawnedChildIds));
        if (ids.Count == 0)
        {
            // Fail closed: a fan-out that started nothing can never fan in.
            Outcome.Set(context, OutcomeFailed);
            ReceiptJson.Set(context, (string?)null);
            ChildResultsJson.Set(context, "[]");
            EndWait(context, stage, OutcomeFailed);
            await context.CompleteActivityWithOutcomesAsync(OutcomeFailed);
            return;
        }

        context.SetProperty(ChildIdsProperty, JsonSerializer.Serialize(ids));
        var subFlow = ParseChildRequests(FanOutJson.GetOrDefault(context)).Count == 0
            ? SubFlowsOf(StepJson.GetOrDefault(context))
            : null;
        var fanIn = context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = FanInBookmarkName,
            Callback = OnFanInAsync,
        });
        WriteDirective(context, new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitChildren,
            StageId = stage,
            BookmarkId = fanIn.Id,
            ChildInstanceIds = ids,
            AwaitAll = AwaitAll.GetOrDefault(context),
            SubFlow = subFlow is not null,
            ChildRequests = subFlow?.Children,
            ForEachJson = subFlow?.ForEachJson,
            OutputJson = subFlow?.OutputJson,
            CountTargets = subFlow?.CountTargets,
        });
    }

    /// <summary>Fan-in: the gateway-verified child outcomes arrived (the bridge checked the set).</summary>
    private async ValueTask OnFanInAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        if (await ExpiredAsync(context, stage)) return;

        var receipt = ReadString(context.WorkflowInput, DesktopStepMailbox.InputReceipt);
        var childrenJson = ReadString(context.WorkflowInput, DesktopStepMailbox.InputChildren);
        var expected = ParseStringArray(context.GetProperty<string>(ChildIdsProperty));
        var outcome = OutcomeForFanIn(receipt, ParseChildResults(childrenJson), expected);

        Outcome.Set(context, outcome);
        ReceiptJson.Set(context, receipt);
        ChildResultsJson.Set(context, childrenJson);
        EndWait(context, stage, outcome);
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    // ── Pure routing (public for unit tests) ────────────────────────────

    /// <summary>
    /// The pass flags a <c>succeeded</c> receipt for this step must carry as <c>true</c>
    /// (a missing flag is not a pass):
    /// <list type="bullet">
    ///   <item>a step with a <c>verify_gate</c>: <c>tests_passed</c> when the gate asks for
    ///   <c>test</c>/<c>tests</c>. When it asks for <c>lint</c>, what counts depends on the root
    ///   (<paramref name="workflowDefinitionId"/>), because the Desktop client reports lint
    ///   differently per root:
    ///   <list type="bullet">
    ///     <item><c>desktop-issue-cycle</c> and <c>desktop-subtask</c> (and any other root): the
    ///     client's verify gate always sends <c>lint_passed</c>, so it is required;</item>
    ///     <item><c>desktop-coding</c>: a project with no confirmed lint command gets no
    ///     <c>lint_passed</c> and a <c>lint</c> check marked <c>n/a</c>; that counts
    ///     (<see cref="RequireLintPassedOrNotApplicable"/>), an absent flag with no <c>n/a</c> mark does not;</item>
    ///     <item><c>desktop-debug</c>: the client sends <c>lint_passed</c> only when lint ran, and the
    ///     debug policy fails only <c>lint_passed: false</c>, so nothing is required here
    ///     (<c>false</c> still routes <c>NeedsRevision</c>).</item>
    ///   </list></item>
    ///   <item>a step whose stage is <c>review</c> in a coded Desktop root that has one
    ///   (<see cref="CodedReviewStageWorkflowIds"/>: <c>desktop-issue-cycle</c>, <c>desktop-subtask</c>,
    ///   <c>desktop-debug</c>), or with no root given: <c>review_approved</c>. A store (catalog) flow
    ///   may name any stage <c>review</c>, so there the name requires nothing; its <c>review_vote</c>
    ///   stages and <c>review_approved</c> proofs are checked by <c>CatalogFlowPolicy</c>.</item>
    /// </list>
    /// Every other step (plan, implement, sync, accept, delivery actions, triage, requirements)
    /// proves nothing through these flags, and the Desktop client sends none there, so none is required.
    /// Unreadable step JSON requires nothing here; the step was built by the cell itself.
    /// </summary>
    public static IReadOnlyList<string> RequiredFlagsFor(string? stepJson, string? workflowDefinitionId = null)
    {
        var lintRequirement = workflowDefinitionId switch
        {
            DebugWorkflowId => null,
            CodingWorkflowId => RequireLintPassedOrNotApplicable,
            _ => FlagLintPassed,
        };
        var flags = new List<string>();
        if (string.IsNullOrWhiteSpace(stepJson)) return flags;
        try
        {
            using var doc = JsonDocument.Parse(stepJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return flags;
            if (root.TryGetProperty("exact_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    if (call.ValueKind != JsonValueKind.Object
                        || !call.TryGetProperty("type", out var type) || type.GetString() != "verify_gate"
                        || !call.TryGetProperty("required_checks", out var checks) || checks.ValueKind != JsonValueKind.Array)
                        continue;
                    foreach (var check in checks.EnumerateArray())
                    {
                        var name = check.ValueKind == JsonValueKind.String ? check.GetString() : null;
                        if (name is "test" or "tests" && !flags.Contains(FlagTestsPassed)) flags.Add(FlagTestsPassed);
                        if (name is "lint" && lintRequirement is not null && !flags.Contains(lintRequirement))
                            flags.Add(lintRequirement);
                    }
                }
            }
            if ((workflowDefinitionId is null || CodedReviewStageWorkflowIds.Contains(workflowDefinitionId))
                && root.TryGetProperty("stage_id", out var stage) && stage.ValueKind == JsonValueKind.String
                && stage.GetString() == "review")
                flags.Add(FlagReviewApproved);
        }
        catch (JsonException)
        {
            // The cell wrote this step; nothing to require from an unreadable one.
        }
        return flags;
    }

    /// <summary>
    /// Routes a wire <c>StepReceipt</c> JSON to an outcome (fail-closed). A <c>succeeded</c>
    /// receipt with any flag <c>false</c> is <c>NeedsRevision</c> (the step's own answer: tests
    /// fail, review rejects). A <c>succeeded</c> receipt missing a flag in
    /// <paramref name="requiredFlags"/> is <c>Failed</c>: it proves nothing, so it is never a pass.
    /// </summary>
    public static string OutcomeForReceipt(string? receiptJson, IReadOnlyCollection<string>? requiredFlags = null)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return OutcomeFailed;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return OutcomeFailed;

            // Per-action autonomy dial outcome takes precedence when reported.
            if (root.TryGetProperty("action_outcome", out var actionOutcome)
                && actionOutcome.ValueKind == JsonValueKind.String)
            {
                switch (actionOutcome.GetString())
                {
                    case "needs_approval": return OutcomeNeedsApproval;
                    case "denied": return OutcomeDenied;
                    case "done": break; // fall through to standard status & gate checks
                    // Also nothing_to_do: whatever the status says, the action was not done.
                    default: return OutcomeFailed;
                }
            }

            if (!root.TryGetProperty("status", out var status)
                || status.ValueKind != JsonValueKind.String)
                return OutcomeFailed;

            return status.GetString() switch
            {
                "succeeded" when FlagIsFalse(root, FlagTestsPassed)
                                 || FlagIsFalse(root, FlagLintPassed)
                                 || FlagIsFalse(root, FlagReviewApproved) => OutcomeNeedsRevision,
                "succeeded" when requiredFlags?.Any(flag => !RequirementMet(root, flag)) == true => OutcomeFailed,
                "succeeded" => OutcomeSucceeded,
                "needs_revision" => OutcomeNeedsRevision,
                "blocked" => OutcomeBlocked,
                _ => OutcomeFailed,
            };
        }
        catch (JsonException)
        {
            return OutcomeFailed;
        }
    }

    /// <summary>
    /// Fan-in routing: every expected child must be reported exactly once and be
    /// <c>completed</c>, and the parent's own receipt must route <c>Succeeded</c>.
    /// </summary>
    public static string OutcomeForFanIn(
        string? receiptJson, IReadOnlyList<DesktopChildResult> children, IReadOnlyList<string> expected)
    {
        var reported = children.Select(c => c.InstanceId).OrderBy(x => x, StringComparer.Ordinal).ToList();
        var want = expected.OrderBy(x => x, StringComparer.Ordinal).ToList();
        if (want.Count == 0 || !reported.SequenceEqual(want, StringComparer.Ordinal)) return OutcomeFailed;
        if (children.Any(c => c.Outcome == "halted")) return OutcomeBlocked;
        if (children.Any(c => c.Outcome != "completed")) return OutcomeFailed;

        // The parent's own receipt must route Succeeded too. The bridge always carries one (the
        // wire field is required, and the Desktop client sends {status} with no pass flags, which
        // fan-in does not ask for), so a missing receipt proves nothing: fail closed.
        // Blocked at fan-in means only "a child was halted": a blocked parent receipt is a failed fan-in.
        if (string.IsNullOrWhiteSpace(receiptJson)) return OutcomeFailed;
        var own = OutcomeForReceipt(receiptJson);
        return own == OutcomeBlocked ? OutcomeFailed : own;
    }

    /// <summary>The <see cref="StepJson"/> of a stage that starts another flow instead of handing out a step.</summary>
    public static string SubFlowJson(DesktopChildRequest child, bool? countTargets = null)
        => JsonSerializer.Serialize(new SubFlowRequest(SubFlow: child, CountTargets: countTargets), DesktopStepMailbox.Json);

    /// <summary>The same for a stage that starts a flow per target. The wire objects are kept as text for the bridge.</summary>
    public static string SubFlowsJson(IReadOnlyList<DesktopChildRequest> children, string forEachJson, string? outputJson)
        => children.Count == 0
            ? throw new InvalidOperationException("A stage that runs a flow per target has none to start.")
            : JsonSerializer.Serialize(new SubFlowRequest(SubFlows: children, ForEachJson: forEachJson, OutputJson: outputJson), DesktopStepMailbox.Json);

    private sealed record SubFlowRequest(
        [property: JsonPropertyName(SubFlowKey)] DesktopChildRequest? SubFlow = null,
        [property: JsonPropertyName("sub_flows")] IReadOnlyList<DesktopChildRequest>? SubFlows = null,
        [property: JsonPropertyName("for_each_json")] string? ForEachJson = null,
        [property: JsonPropertyName("output_json")] string? OutputJson = null,
        [property: JsonPropertyName("count_targets")] bool? CountTargets = null)
    {
        [JsonIgnore] public IReadOnlyList<DesktopChildRequest> Children => SubFlows ?? new[] { SubFlow! };
    }

    /// <summary>The child <see cref="SubFlowJson"/> asks for; null for a step.</summary>
    public static DesktopChildRequest? SubFlowOf(string? stepJson) => SubFlowsOf(stepJson)?.SubFlow;

    /// <summary>The children <see cref="SubFlowJson"/> or <see cref="SubFlowsJson"/> asks for; null for a step.</summary>
    private static SubFlowRequest? SubFlowsOf(string? stepJson)
    {
        if (string.IsNullOrWhiteSpace(stepJson)) return null;
        try
        {
            return JsonSerializer.Deserialize<SubFlowRequest>(stepJson, DesktopStepMailbox.Json) is { } asked
                && (asked.SubFlow is not null || asked.SubFlows is { Count: > 0 }) ? asked : null;
        }
        catch (JsonException) { return null; }
    }

    // ── Helpers ─────────────────────────────────────────────────────────

    private static bool FlagIsFalse(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.False;

    private static bool FlagIsTrue(JsonElement root, string name)
        => root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;

    private static bool RequirementMet(JsonElement root, string requirement)
        => requirement == RequireLintPassedOrNotApplicable
            ? FlagIsTrue(root, FlagLintPassed)
              || (!root.TryGetProperty(FlagLintPassed, out var lint) || lint.ValueKind == JsonValueKind.Null)
                 && CodingCheckIsNotApplicable(root, "lint")
            : FlagIsTrue(root, requirement);

    /// <summary>The receipt's <c>coding.checks</c> has <paramref name="id"/> with status <c>n/a</c>.</summary>
    private static bool CodingCheckIsNotApplicable(JsonElement root, string id)
    {
        if (!root.TryGetProperty("coding", out var coding) || coding.ValueKind != JsonValueKind.Object
            || !coding.TryGetProperty("checks", out var checks) || checks.ValueKind != JsonValueKind.Array)
            return false;
        foreach (var check in checks.EnumerateArray())
        {
            if (check.ValueKind == JsonValueKind.Object
                && check.TryGetProperty("id", out var cid) && cid.ValueKind == JsonValueKind.String && cid.GetString() == id
                && check.TryGetProperty("status", out var st) && st.ValueKind == JsonValueKind.String && st.GetString() == "n/a")
                return true;
        }
        return false;
    }

    /// <summary>The actions a step asks for: the <c>action_key</c> or <c>action</c> of each of its calls that has one.</summary>
    public static IEnumerable<string> ActionKeysOf(string stepJson)
    {
        using var doc = JsonDocument.Parse(stepJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("exact_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return calls.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => (c.TryGetProperty("action_key", out var key) || c.TryGetProperty("action", out key)) && key.ValueKind == JsonValueKind.String ? key.GetString() : null)
            .OfType<string>().Distinct(StringComparer.Ordinal).ToList();
    }

    private static bool TakesNothingToDo(string stepJson)
    {
        using var doc = JsonDocument.Parse(stepJson);
        return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("accepts_action_outcomes", out var taken)
            && taken.ValueKind == JsonValueKind.Array && taken.EnumerateArray().Any(t => t.ValueKind == JsonValueKind.String && t.GetString() == DesktopActionOutcomes.NothingToDo);
    }

    private static (string? ActionKey, string? ActionOutcome) ExtractActionFields(string? receiptJson, string routedOutcome)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return (null, null);
            var key = root.TryGetProperty("action_key", out var k) && k.ValueKind == JsonValueKind.String
                ? k.GetString()
                : null;
            var rawOutcome = root.TryGetProperty("action_outcome", out var ao) && ao.ValueKind == JsonValueKind.String
                ? ao.GetString()
                : routedOutcome switch
                {
                    OutcomeNeedsApproval => "needs_approval",
                    OutcomeDenied => "denied",
                    _ => null,
                };
            return (key, rawOutcome);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static void WriteDirective(ActivityExecutionContext context, DesktopStepDirective directive)
        => context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] =
            DesktopStepMailbox.Serialize(directive);

    private static string? ReadString(IDictionary<string, object>? input, string key)
        => input is not null && input.TryGetValue(key, out var v)
            ? v switch
            {
                null => null,
                string s => s,
                JsonElement { ValueKind: JsonValueKind.String } e => e.GetString(),
                JsonElement e => e.GetRawText(),
                _ => v.ToString(),
            }
            : null;

    private static IReadOnlyList<DesktopChildRequest> ParseChildRequests(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<DesktopChildRequest>();
        return JsonSerializer.Deserialize<List<DesktopChildRequest>>(json, DesktopStepMailbox.Json)
               ?? (IReadOnlyList<DesktopChildRequest>)Array.Empty<DesktopChildRequest>();
    }

    private static List<string> ParseStringArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new();
        try { return JsonSerializer.Deserialize<List<string>>(json) ?? new(); }
        catch (JsonException) { return new(); }
    }

    private static IReadOnlyList<DesktopChildResult> ParseChildResults(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<DesktopChildResult>();
        try
        {
            return JsonSerializer.Deserialize<List<DesktopChildResult>>(json, DesktopStepMailbox.Json)
                   ?? (IReadOnlyList<DesktopChildResult>)Array.Empty<DesktopChildResult>();
        }
        catch (JsonException) { return Array.Empty<DesktopChildResult>(); }
    }
}
