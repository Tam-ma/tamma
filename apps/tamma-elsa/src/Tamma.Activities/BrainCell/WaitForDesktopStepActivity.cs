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

    private const string SubFlowKey = "sub_flow";
    private const string ChildIdsProperty = "Tamma:BrainCell:ChildIds";
    private const string StepWaitStartedAtMsProperty = "Tamma:BrainCell:StepWaitStartedAtMs";
    private const string RequiredFlagsProperty = "Tamma:BrainCell:RequiredFlags";

    private const string AccountLimitReceiptProperty = "Tamma:BrainCell:AccountLimitReceipt";
    private const string AccountLimitOutcomeProperty = "Tamma:BrainCell:AccountLimitOutcome";
    private const string AccountLimitWaitSeqProperty = "Tamma:BrainCell:AccountLimitWaitSeq";
    private const string AccountLimitWaitIdProperty = "Tamma:BrainCell:AccountLimitWaitId";
    private const string AccountLimitPersonOnlyProperty = "Tamma:BrainCell:AccountLimitPersonOnly";
    private const string AccountLimitWaitStartedAtMsProperty = "Tamma:BrainCell:AccountLimitWaitStartedAtMs";
    private const string WaitPurposeProperty = "Tamma:BrainCell:WaitPurpose";
    private const string WaitPurposeTechnicalStop = "technical_stop";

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
            context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.StepRequestsActionOutcomeProperty);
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
        DesktopStepRetryState.ClearStepMarkers(context, stage, stepJson);
        context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.AcceptedChecksAbsentProperty);
        context.SetProperty(AccountLimitWaitSeqProperty, 0);
        context.SetProperty(AccountLimitReceiptProperty, string.Empty);
        context.SetProperty(AccountLimitOutcomeProperty, string.Empty);
        context.SetProperty(AccountLimitWaitIdProperty, string.Empty);
        context.SetProperty(AccountLimitPersonOnlyProperty, string.Empty);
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
        var issuedStepJson = IssuedStepJson(context);
        var issuedAccepts = DesktopChecksAbsent.ReadIssuedFromStep(issuedStepJson);
        var acceptedAbsent = DesktopChecksAbsent.Evaluate(
            issuedAccepts, DesktopChecksAbsent.ReadFromReceipt(receipt), lintPassed: null).AcceptedAbsent;
        var outcome = OutcomeForReceipt(receipt, required, issuedAccepts);

        // Runs without temporary_error_retry take the exact main path untouched.
        if (!tempRetryOn)
        {
            await CompleteStepAsync(context, stage, receipt, outcome, acceptedAbsent);
            return;
        }

        // Once a step succeeds or reports a completed action, never retry or hold it back.
        // Removing the stage from the temp-retry auto-round set happens AFTER the policy accepts the result.
        var classification = ReadClassification(context, receipt);
        if (outcome == OutcomeSucceeded || classification.HasDoneCalls || SafeStepRetryPolicy.HasReportedDone(receipt))
        {
            DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
            context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
            await CompleteStepAsync(context, stage, receipt, outcome, acceptedAbsent);
            return;
        }

        // account_limit is held back here ONLY for pure reading AI steps (SafeStepRetryPolicy.IsSafeToRepeat == true).
        // Every other step (including mutating steps, cleanup, undo, and finally) takes its exact ordinary failure path.
        if (classification.Kind == StepErrorKind.AccountLimit && IsStepSafeToRepeat(context))
        {
            SuspendForAccountLimit(context, stage, receipt, outcome);
            return;
        }

        // Per-call capability check + durable backoff retry for reading-only AI steps on temporary errors (#912 Part 1).
        if (outcome is OutcomeFailed or OutcomeNeedsRevision or OutcomeBlocked)
        {
            if (TryScheduleTemporaryRetry(context, stage, receipt, classification))
                return;
            // Only exhausted/exceeded backoff retries set LastingErrorReasonProperty.
            if (context.WorkflowExecutionContext.Properties.ContainsKey(DesktopStepMailbox.LastingErrorReasonProperty))
                outcome = OutcomeFailed;
        }

        // Clear retry counters/deadlines while preserving LastingErrorReasonProperty for the Advance activity.
        DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
        await CompleteStepAsync(context, stage, receipt, outcome, acceptedAbsent);
    }

    private string? IssuedStepJson(ActivityExecutionContext context)
        => (context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
                ? DesktopStepMailbox.Read(raw)?.StepJson
                : null)
           ?? context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty)
           ?? StepJson.GetOrDefault(context);

    private static StepErrorClassification ReadClassification(ActivityExecutionContext context, string? receiptJson)
    {
        var preClassifiedJson = ReadString(context.WorkflowInput, DesktopStepMailbox.InputPreClassifiedError);
        if (!string.IsNullOrWhiteSpace(preClassifiedJson))
        {
            try { return JsonSerializer.Deserialize<StepErrorClassification>(preClassifiedJson) ?? StepErrorClassifier.Classify(receiptJson); }
            catch (JsonException) { return StepErrorClassifier.Classify(receiptJson); }
        }
        return StepErrorClassifier.Classify(receiptJson);
    }

    private bool IsStepSafeToRepeat(ActivityExecutionContext context)
    {
        var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
        bool? declaredSafe = null;
        if (context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.StepSafeToRepeatProperty, out var rawSafe)
            && string.Equals(DesktopStepMailbox.ExtractString(rawSafe), "false", StringComparison.OrdinalIgnoreCase))
            declaredSafe = false;
        return SafeStepRetryPolicy.IsSafeToRepeat(stepJson, declaredSafe);
    }

    private void SuspendForAccountLimit(
        ActivityExecutionContext context,
        string stage,
        string? receiptJson,
        string outcome)
    {
        // Only pure reading AI steps reach here; share the 1-automatic-retry budget across account_limit and lasting temporary errors.
        var personOnly = DesktopStepRetryState.HasUsedTempRetryAutoRound(context, stage);
        var waitSeq = context.GetProperty<int>(AccountLimitWaitSeqProperty) + 1;
        var waitId = $"wait-{stage}-account-limit-{waitSeq}";

        context.SetProperty(AccountLimitReceiptProperty, receiptJson ?? string.Empty);
        context.SetProperty(AccountLimitOutcomeProperty, outcome);
        context.SetProperty(AccountLimitWaitSeqProperty, waitSeq);
        context.SetProperty(AccountLimitWaitIdProperty, waitId);

        OpenAccountLimitWait(context, stage, waitId, personOnly, handedOver: false, appendEvent: true);
        _logger?.LogInformation(
            "Brain step {Stage}: account_limit held back in step activity (wait={WaitId}, personOnly={PersonOnly})",
            stage, waitId, personOnly);
    }

    private void OpenAccountLimitWait(
        ActivityExecutionContext context,
        string stage,
        string waitId,
        bool personOnly,
        bool handedOver,
        bool appendEvent)
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        context.SetProperty(AccountLimitPersonOnlyProperty, personOnly ? "true" : "false");
        if (appendEvent)
            context.SetProperty(AccountLimitWaitStartedAtMsProperty, nowMs);

        var props = context.WorkflowExecutionContext.Properties;
        props.Remove(DesktopStepMailbox.RanOutProperty);
        props[WaitPurposeProperty] = WaitPurposeTechnicalStop;
        if (personOnly) props[DesktopStepRetryState.WaitPersonOnlyProperty] = "true";
        else props.Remove(DesktopStepRetryState.WaitPersonOnlyProperty);
        if (!personOnly) props[DesktopStepRetryState.WaitAutomaticRoundProperty] = "true";
        else props.Remove(DesktopStepRetryState.WaitAutomaticRoundProperty);
        if (handedOver) props[DesktopStepRetryState.WaitHandedOverProperty] = "true";
        else props.Remove(DesktopStepRetryState.WaitHandedOverProperty);

        var bookmark = context.CreateBookmark(new CreateBookmarkArgs
        {
            BookmarkName = WaitForHumanResponseActivity.HumanWaitBookmarkName,
            Callback = OnAccountLimitResponseAsync,
            AutoBurn = true,
        });

        var question = $"All usable accounts for the {stage} step hit their account limit. Restore or add an account and retry, or stop?";

        WriteDirective(context, new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman,
            StageId = stage,
            BookmarkId = bookmark.Id,
            WaitId = waitId,
            WaitKind = "escalation",
            WaitReasonCode = StepErrorClassifier.AccountLimit,
            Question = question,
            Options = new[]
            {
                new DesktopWaitOption("retry", "Retry this step", Orchestrator: !personOnly),
                new DesktopWaitOption("abort", "Stop this work", Orchestrator: false),
            },
            ExpiresAtMs = null,
        });

        if (appendEvent)
        {
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.AwaitingHuman,
                stageId: stage,
                waitId: waitId,
                reasonCode: StepErrorClassifier.AccountLimit);
        }
    }

    private async ValueTask OnAccountLimitResponseAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        var waitId = context.GetProperty<string>(AccountLimitWaitIdProperty) ?? string.Empty;
        var choice = (ReadString(context.WorkflowInput, DesktopStepMailbox.InputHumanChoice) ?? string.Empty).Trim().ToLowerInvariant();
        var answeredBy = ReadString(context.WorkflowInput, DesktopStepMailbox.InputHumanAnsweredBy);
        var isUser = string.Equals(answeredBy, "user", StringComparison.OrdinalIgnoreCase);
        var personOnly = string.Equals(context.GetProperty<string>(AccountLimitPersonOnlyProperty), "true", StringComparison.Ordinal);
        var isRetry = string.Equals(choice, "retry", StringComparison.Ordinal);

        // Unmarked client attempting an automatic answer on a person-only wait or an automatic stop:
        // hand the wait over to the person, keeping the same waitId and leaving the run open.
        if (!isUser && (personOnly || !isRetry))
        {
            OpenAccountLimitWait(context, stage, waitId, personOnly: true, handedOver: true, appendEvent: false);
            _logger?.LogInformation("Brain step {Stage}: account_limit wait {WaitId} handed over to person", stage, waitId);
            return;
        }

        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var props = context.WorkflowExecutionContext.Properties;
        props[DesktopStepMailbox.AnsweredAtProperty] = nowMs.ToString(CultureInfo.InvariantCulture);
        props.Remove(DesktopStepRetryState.WaitPersonOnlyProperty);
        props.Remove(DesktopStepRetryState.WaitAutomaticRoundProperty);
        props.Remove(DesktopStepRetryState.WaitHandedOverProperty);
        props.Remove(WaitPurposeProperty);

        if (isUser)
            DesktopStepRetryState.ClearTempRetryAutoRound(props);

        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.Resumed,
            stageId: stage,
            waitId: string.IsNullOrEmpty(waitId) ? null : waitId,
            choice: string.IsNullOrEmpty(choice) ? null : choice,
            answeredBy: string.IsNullOrWhiteSpace(answeredBy) ? null : answeredBy,
            waitedMs: DesktopEventLedger.WaitedMs(context, context.GetProperty<long>(AccountLimitWaitStartedAtMsProperty)));

        if (isRetry)
        {
            if (!isUser)
                DesktopStepRetryState.MarkTempRetryAutoRoundUsed(props, stage);
            context.SetProperty(AccountLimitReceiptProperty, string.Empty);
            context.SetProperty(AccountLimitOutcomeProperty, string.Empty);

            var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
            if (string.IsNullOrWhiteSpace(stepJson))
                throw new InvalidOperationException($"WaitForDesktopStepActivity account_limit retry at stage '{stage}' has no StepJson.");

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
                SentAtMs = nowMs,
            });
            StartWait(context, stage, "step", null);
            _logger?.LogInformation("Brain step {Stage}: account_limit retried ({AnsweredBy}); exact same step re-emitted",
                stage, answeredBy ?? "unknown");
            return;
        }

        // Stop/abort: set the one-shot person-abort marker so the flow runs its own abort/cleanup
        // without retrying the reading step or asking a second question.
        var heldReceipt = context.GetProperty<string>(AccountLimitReceiptProperty);
        var heldOutcome = context.GetProperty<string>(AccountLimitOutcomeProperty);
        DesktopStepRetryState.ClearWorkflowMarkers(props);
        props[DesktopStepMailbox.StepAbortedByPersonProperty] = "true";
        await CompleteStepAsync(
            context,
            stage,
            string.IsNullOrEmpty(heldReceipt) ? null : heldReceipt,
            string.IsNullOrEmpty(heldOutcome) ? OutcomeFailed : heldOutcome);
    }

    private async ValueTask CompleteStepAsync(
        ActivityExecutionContext context,
        string stage,
        string? receipt,
        string outcome,
        IReadOnlyList<string>? acceptedChecksAbsent = null)
    {
        Outcome.Set(context, outcome);
        ReceiptJson.Set(context, receipt);
        ChildResultsJson.Set(context, (string?)null);
        if (acceptedChecksAbsent is { Count: > 0 })
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.AcceptedChecksAbsentProperty] = string.Join(",", acceptedChecksAbsent);
        else
            context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.AcceptedChecksAbsentProperty);

        EndWait(context, stage, outcome);
        var stepJson = StepJson.GetOrDefault(context) ?? context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty);
        var requestsActionOutcome = context.WorkflowExecutionContext.Properties.TryGetValue(
                DesktopStepMailbox.StepRequestsActionOutcomeProperty, out var rawRequestsActionOutcome)
            && string.Equals(DesktopStepMailbox.ExtractString(rawRequestsActionOutcome), "true", StringComparison.OrdinalIgnoreCase);
        if (!string.IsNullOrWhiteSpace(stepJson))
        {
            foreach (var attributed in AttributeActionOutcomes(
                receipt, outcome, stepJson, context.WorkflowExecutionContext.Workflow.Identity.DefinitionId, stage, requestsActionOutcome))
            {
                DesktopEventLedger.Append(
                    context,
                    DesktopRunEventKinds.ActionOutcome,
                    stageId: stage,
                    actionKey: attributed.ActionKey,
                    actionOutcome: attributed.ActionOutcome,
                    reasonCode: attributed.ReasonCode);
            }
        }
        else
        {
            var own = (context.GetProperty<string>(ActionKeysProperty) ?? string.Empty).Split(',', StringSplitOptions.RemoveEmptyEntries);
            var takesNothingToDo = context.GetProperty<string>(TakesNothingToDoProperty) == "true";
            if (AttributeActionOutcome(receipt, outcome, own, takesNothingToDo) is { } attributed)
            {
                DesktopEventLedger.Append(
                    context,
                    DesktopRunEventKinds.ActionOutcome,
                    stageId: stage,
                    actionKey: attributed.ActionKey,
                    actionOutcome: attributed.ActionOutcome,
                    reasonCode: attributed.ReasonCode);
            }
        }

        _logger?.LogInformation("Brain step {Stage}: receipt routed {Outcome}", stage, outcome);
        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    /// <summary>
    /// One attributed definite action outcome: either tied to a specific <c>exact_calls</c> occurrence
    /// (<see cref="CallIndex"/> &gt;= 0 and non-null <see cref="ActionKey"/>), or a stage-level outcome
    /// for a step whose requested outputs ask for <c>action_outcome</c> without a declared action call
    /// (<see cref="CallIndex"/> == -1 and <see cref="ActionKey"/> == null).
    /// </summary>
    public sealed record AttributedActionOutcome(
        int CallIndex,
        string? ActionKey,
        string ActionOutcome,
        string? ReasonCode = null);

    private static bool IsDefiniteActionOutcome(string? outcome)
        => outcome is "done" or "denied" or "needs_approval" or "skipped" or DesktopActionOutcomes.NothingToDo;

    /// <summary>
    /// Attributes the action outcome event for a single-action step receipt using the actions
    /// declared by the step itself (never trusting an arbitrary client-supplied action key).
    /// </summary>
    public static (string? ActionKey, string? ActionOutcome, string? ReasonCode)? AttributeActionOutcome(
        string? receiptJson,
        string routedOutcome,
        IReadOnlyList<string> stepActionKeys,
        bool takesNothingToDo)
    {
        var (actionKey, actionOutcome) = ExtractActionFields(receiptJson, routedOutcome);
        if (!IsDefiniteActionOutcome(actionOutcome))
            return null;

        // What the step asked for goes on record, not what the client calls it. With several actions the client says which one.
        actionKey = stepActionKeys.Count == 1
            ? stepActionKeys[0]
            : stepActionKeys.FirstOrDefault(k => k == actionKey);
        if (string.IsNullOrEmpty(actionKey))
            return null;

        var reasonCode = actionOutcome == DesktopActionOutcomes.NothingToDo && takesNothingToDo
            ? DesktopActionOutcomes.ReasonNothingToCommit
            : null;
        return (actionKey, actionOutcome, reasonCode);
    }

    /// <summary>
    /// Single unified action attribution function shared by normal step completion and cancel
    /// (including <c>after_calls</c> steps and coded repo-git flows):
    /// <list type="bullet">
    ///   <item>When <c>after_calls</c> is declared on <paramref name="stepJson"/>, ONLY checked
    ///     <c>call-N</c> entries in <c>receipt.calls</c> count (never top-level <c>action_outcome</c>),
    ///     closing only each exact call occurrence that reported a definite outcome.</item>
    ///   <item>Without <c>after_calls</c>, records a definite outcome when it uniquely identifies a
    ///     declared call occurrence, or once under the step's own stage (with no <c>action_key</c>)
    ///     when the step declares no action call and <paramref name="requestsActionOutcome"/> is true;
    ///     non-definite or unasked outcomes produce no record.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<AttributedActionOutcome> AttributeActionOutcomes(
        string? receiptJson,
        string routedOutcome,
        string stepJson,
        string? workflowId = null,
        string? stageId = null,
        bool requestsActionOutcome = false)
    {
        if (string.IsNullOrWhiteSpace(receiptJson) || string.IsNullOrWhiteSpace(stepJson))
            return Array.Empty<AttributedActionOutcome>();

        using var stepDoc = JsonDocument.Parse(stepJson);
        if (stepDoc.RootElement.ValueKind != JsonValueKind.Object)
            return Array.Empty<AttributedActionOutcome>();

        var hasAfterCalls = stepDoc.RootElement.TryGetProperty("after_calls", out var afterCallsProp)
            && afterCallsProp.ValueKind == JsonValueKind.Number
            && afterCallsProp.TryGetInt32(out var afterCount)
            && afterCount > 0;

        if (hasAfterCalls)
            return ExtractAfterCallOutcomes(receiptJson, stepDoc.RootElement, afterCallsProp.GetInt32());

        var declared = DeclaredActionCallsOf(stepDoc.RootElement);
        if (declared.Count == 0)
        {
            if (!requestsActionOutcome)
                return Array.Empty<AttributedActionOutcome>();

            var (_, stageRawOutcome) = ExtractActionFields(receiptJson, routedOutcome);
            if (!IsDefiniteActionOutcome(stageRawOutcome))
                return Array.Empty<AttributedActionOutcome>();

            var stageReasonCode = stageRawOutcome == DesktopActionOutcomes.NothingToDo && TakesNothingToDo(stepJson)
                ? DesktopActionOutcomes.ReasonNothingToCommit
                : null;
            return new[] { new AttributedActionOutcome(-1, null, stageRawOutcome!, stageReasonCode) };
        }

        var (clientKey, rawOutcome) = ExtractActionFields(receiptJson, routedOutcome);
        if (IsDefiniteActionOutcome(rawOutcome))
        {
            var matched = declared.Count == 1
                ? declared[0]
                : declared.Where(d => string.Equals(d.ActionKey, clientKey, StringComparison.Ordinal)).ToList() is [var single]
                    ? single
                    : ((int CallIndex, string ActionKey)?)null;
            if (matched is { } m)
            {
                var reasonCode = rawOutcome == DesktopActionOutcomes.NothingToDo && TakesNothingToDo(stepJson)
                    ? DesktopActionOutcomes.ReasonNothingToCommit
                    : null;
                return new[] { new AttributedActionOutcome(m.CallIndex, m.ActionKey, rawOutcome!, reasonCode) };
            }
        }

        // Coded repo-git workflows project receipt outcomes into `outcome` + `status` (never `action_outcome`).
        if (workflowId is "git-commit-push" or "repo-hygiene" && declared.Count == 1
            && TryAttributeRepoGitOutcome(stageId, receiptJson, declared[0]) is { } gitOutcome)
        {
            return new[] { gitOutcome };
        }

        return Array.Empty<AttributedActionOutcome>();
    }

    private static AttributedActionOutcome? TryAttributeRepoGitOutcome(
        string? stageId, string receiptJson, (int CallIndex, string ActionKey) declared)
    {
        if (string.IsNullOrWhiteSpace(stageId)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var status = root.TryGetProperty("status", out var s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            var outcome = root.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String ? o.GetString() : null;
            var isSecretBlock = status == "blocked" && outcome is "secret-staged" or "secret-tracked" or "blocked-secret";
            if (status != "succeeded" && !isSecretBlock) return null;
            return (stageId, outcome) switch
            {
                ("push", "pushed") or ("commit", "committed") or ("stage", "staged")
                    or ("apply", "applied") or ("hygiene-check", "clean" or "gaps-found") or ("propose", "proposed")
                    => new AttributedActionOutcome(declared.CallIndex, declared.ActionKey, "done"),
                ("stage", "nothing-to-commit") or ("propose", "nothing-to-propose")
                    => new AttributedActionOutcome(declared.CallIndex, declared.ActionKey, DesktopActionOutcomes.NothingToDo, DesktopActionOutcomes.ReasonNothingToCommit),
                ("push", "not-requested") or ("apply", "skipped")
                    => new AttributedActionOutcome(declared.CallIndex, declared.ActionKey, "skipped"),
                ("push", "blocked-secret") or ("hygiene-check", "secret-staged" or "secret-tracked")
                    => new AttributedActionOutcome(declared.CallIndex, declared.ActionKey, "denied"),
                _ => null,
            };
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? ActionKeyOfCallElement(JsonElement call)
    {
        if (call.ValueKind != JsonValueKind.Object) return null;
        if ((call.TryGetProperty("action_key", out var key) || call.TryGetProperty("action", out key))
            && key.ValueKind == JsonValueKind.String)
            return key.GetString();
        if (call.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String
            && type.GetString() == "file_issue")
            return "file_issue";
        return null;
    }

    private static IReadOnlyList<AttributedActionOutcome> ExtractAfterCallOutcomes(
        string receiptJson, JsonElement stepRoot, int afterCount)
    {
        if (!stepRoot.TryGetProperty("exact_calls", out var exactCallsProp)
            || exactCallsProp.ValueKind != JsonValueKind.Array)
            return Array.Empty<AttributedActionOutcome>();

        using var receiptDoc = JsonDocument.Parse(receiptJson);
        if (receiptDoc.RootElement.ValueKind != JsonValueKind.Object
            || !receiptDoc.RootElement.TryGetProperty("calls", out var callsProp)
            || callsProp.ValueKind != JsonValueKind.Array)
            return Array.Empty<AttributedActionOutcome>();

        var exactCalls = exactCallsProp.EnumerateArray().ToList();
        if (exactCalls.Count < afterCount)
            return Array.Empty<AttributedActionOutcome>();

        var afterOffset = exactCalls.Count - afterCount;
        var seen = new HashSet<int>();
        var results = new List<AttributedActionOutcome>();
        foreach (var entry in callsProp.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGetProperty("id", out var idProp) || idProp.ValueKind != JsonValueKind.String) continue;
            if (!entry.TryGetProperty("status", out var statusProp) || statusProp.ValueKind != JsonValueKind.String) continue;
            var id = idProp.GetString();
            if (id is null || !id.StartsWith("call-", StringComparison.Ordinal)
                || !int.TryParse(id.AsSpan(5), NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index < 0 || index >= afterCount || !seen.Add(index))
                continue;

            var status = statusProp.GetString();
            // Only definite outcomes close that call occurrence; failed/unknown leave it open.
            if (status is not ("done" or "denied" or "needs_approval" or "skipped"))
                continue;

            var callIndex = afterOffset + index;
            var actionKey = ActionKeyOfCallElement(exactCalls[callIndex]);
            if (string.IsNullOrEmpty(actionKey))
                continue;

            results.Add(new AttributedActionOutcome(callIndex, actionKey, status));
        }

        return results;
    }

    /// <summary>
    /// Schedules a durable backoff timer for temporary errors ONLY on pure reading AI steps.
    /// All other steps and lasting errors follow the policy's exact normal route (no automatic repeat,
    /// no route change from <c>reason_code</c> / <c>retry_after_ms</c>).
    /// </summary>
    private bool TryScheduleTemporaryRetry(
        ActivityExecutionContext context,
        string stage,
        string? receiptJson,
        StepErrorClassification classification)
    {
        if (classification.Kind != StepErrorKind.Temporary)
            return false;

        // Part 1 (#912): ONLY pure reading AI steps are retried automatically.
        // Every other step follows the policy's exact normal route without setting LastingErrorReasonProperty.
        if (!IsStepSafeToRepeat(context))
            return false;

        var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);

        var scheduleJson = context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.RetryBackoffSecondsProperty, out var rawSched)
            ? DesktopStepMailbox.ExtractString(rawSched)
            : null;
        var schedule = RetryBackoffSchedule.FromJson(scheduleJson);
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var acceptedAtMs = long.TryParse(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputReceiptAcceptedAtMs),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedAcceptedAt)
            ? Math.Min(parsedAcceptedAt, nowMs)
            : nowMs;

        DesktopStepRetryState.EnsureFirstFailureRecorded(context, stage, acceptedAtMs, schedule.TimeLimitMs, receiptJson);

        var retriesDone = DesktopStepRetryState.GetRetryCount(context);
        var deadlineMs = DesktopStepRetryState.GetRetryDeadlineMs(context);

        var decision = nowMs >= deadlineMs
            ? RetryPauseDecision.Stop(StepErrorClassifier.TemporaryErrorExhausted, schedule.PausesSeconds.Count, 0)
            : schedule.NextDecisionWithDeadline(retriesDone, acceptedAtMs, deadlineMs, classification.RetryAfterMs);
        if (!decision.ShouldRetry)
        {
            var stopReason = decision.StopReason ?? StepErrorClassifier.TemporaryErrorExhausted;
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = stopReason;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: stopReason);
            _logger?.LogInformation("Brain step {Stage}: temporary error ({Error}) stopped retrying ({StopReason})",
                stage, classification.ReasonCode, stopReason);
            return false;
        }

        var retryAtMs = acceptedAtMs + decision.PauseMs;
        var remainingDelayMs = Math.Max(1, retryAtMs - nowMs);
        var timerId = $"retry-{Guid.NewGuid():N}";

        DesktopStepRetryState.SetRetryCount(context, stage, decision.Attempt);
        context.SetProperty(DesktopStepRetryState.RetryTimerIdProperty, timerId);

        context.DelayFor(TimeSpan.FromMilliseconds(remainingDelayMs), OnRetryTimerAsync);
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

    /// <summary>
    /// Durable backoff timer fired: check the persisted wall-clock deadline BEFORE handing out work.
    /// If the step already completed or the time limit has passed, never hand out work again.
    /// </summary>
    private async ValueTask OnRetryTimerAsync(ActivityExecutionContext context)
    {
        var timerId = context.GetProperty<string>(DesktopStepRetryState.RetryTimerIdProperty);
        if (!string.IsNullOrEmpty(timerId))
        {
            if (string.Equals(context.GetProperty<string>(DesktopStepRetryState.RetryClaimedTimerIdProperty), timerId, StringComparison.Ordinal))
                return;
            context.SetProperty(DesktopStepRetryState.RetryClaimedTimerIdProperty, timerId);
        }

        var stage = StageId.Get(context);
        // If retry markers were already cleared (e.g. step reported done/succeeded or stage moved on), never hand out work again.
        if (!context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepRetryState.RetryStageIdProperty, out var rawRetryStage)
            || !string.Equals(DesktopStepMailbox.ExtractString(rawRetryStage), stage, StringComparison.Ordinal))
            return;

        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var deadlineMs = DesktopStepRetryState.GetRetryDeadlineMs(context);
        if (deadlineMs > 0 && nowMs > deadlineMs)
        {
            var lastReceipt = DesktopStepRetryState.GetLastReceipt(context);
            DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.TemporaryErrorExhausted;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.TemporaryErrorExhausted);
            _logger?.LogInformation("Brain step {Stage}: retry time limit passed before timer woke ({NowMs} > {DeadlineMs}); stopping retries", stage, nowMs, deadlineMs);
            await CompleteStepAsync(context, stage, string.IsNullOrEmpty(lastReceipt) ? null : lastReceipt, OutcomeFailed);
            return;
        }

        var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(stepJson))
            throw new InvalidOperationException($"WaitForDesktopStepActivity retry timer at stage '{stage}' has no StepJson.");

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
            SentAtMs = nowMs,
        });
        DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryReady, stageId: stage);
        StartWait(context, stage, "step", null);
        _logger?.LogInformation("Brain step {Stage}: durable retry timer fired; step re-emitted", stage);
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
    /// fail, review rejects), except when it reports an accepted lint both passed and absent: that is
    /// <c>Failed</c>. A <c>succeeded</c> receipt missing a flag in
    /// <paramref name="requiredFlags"/> is <c>Failed</c>: it proves nothing, so it is never a pass.
    /// </summary>
    public static string OutcomeForReceipt(
        string? receiptJson,
        IReadOnlyCollection<string>? requiredFlags = null,
        IReadOnlyList<string>? issuedAcceptsChecksAbsent = null)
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

            var absentEval = DesktopChecksAbsent.Evaluate(
                issuedAcceptsChecksAbsent,
                DesktopChecksAbsent.ReadFromReceipt(receiptJson),
                ReadNullableBool(root, FlagLintPassed));

            return status.GetString() switch
            {
                // Reported both passed and absent: the report proves nothing, whatever else it says.
                "succeeded" when absentEval.LintVerdict == AbsentLintVerdict.Contradiction => OutcomeFailed,
                "succeeded" when FlagIsFalse(root, FlagTestsPassed)
                                 || FlagIsFalse(root, FlagLintPassed)
                                 || FlagIsFalse(root, FlagReviewApproved) => OutcomeNeedsRevision,
                "succeeded" when requiredFlags?.Any(flag => !RequirementMet(root, flag, absentEval)) == true => OutcomeFailed,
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

    private static bool? ReadNullableBool(JsonElement root, string name)
        => root.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.True => true,
                JsonValueKind.False => false,
                _ => null,
            }
            : null;

    private static bool RequirementMet(JsonElement root, string requirement, AbsentCheckEvaluation absentEval)
    {
        if (requirement == RequireLintPassedOrNotApplicable)
        {
            return FlagIsTrue(root, FlagLintPassed)
                   || (!root.TryGetProperty(FlagLintPassed, out var lint) || lint.ValueKind == JsonValueKind.Null)
                      && CodingCheckIsNotApplicable(root, "lint");
        }
        if (requirement == FlagLintPassed)
        {
            return absentEval.LintVerdict is AbsentLintVerdict.Passed or AbsentLintVerdict.Absent;
        }
        return FlagIsTrue(root, requirement);
    }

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

    /// <summary>Every declared action call occurrence in <paramref name="stepJson"/> with its <c>exact_calls</c> index (preserving duplicates).</summary>
    public static IReadOnlyList<(int CallIndex, string ActionKey)> DeclaredActionCallsOf(string stepJson)
    {
        using var doc = JsonDocument.Parse(stepJson);
        return doc.RootElement.ValueKind == JsonValueKind.Object
            ? DeclaredActionCallsOf(doc.RootElement)
            : Array.Empty<(int, string)>();
    }

    private static IReadOnlyList<(int CallIndex, string ActionKey)> DeclaredActionCallsOf(JsonElement stepRoot)
    {
        if (!stepRoot.TryGetProperty("exact_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
            return Array.Empty<(int, string)>();
        var list = new List<(int, string)>();
        var idx = 0;
        foreach (var c in calls.EnumerateArray())
        {
            if (ActionKeyOfCallElement(c) is { Length: > 0 } key)
                list.Add((idx, key));
            idx++;
        }
        return list;
    }

    /// <summary>The actions a step asks for: the <c>action_key</c> or <c>action</c> of each of its calls that has one, or <c>file_issue</c> for a <c>file_issue</c> call.</summary>
    public static IEnumerable<string> ActionKeysOf(string stepJson)
        => DeclaredActionCallsOf(stepJson).Select(c => c.ActionKey).Distinct(StringComparer.Ordinal).ToList();

    public static bool TakesNothingToDo(string stepJson)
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
    {
        DesktopEventLedger.AnchorTurn(context);
        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] =
            DesktopStepMailbox.Serialize(directive);
    }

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
