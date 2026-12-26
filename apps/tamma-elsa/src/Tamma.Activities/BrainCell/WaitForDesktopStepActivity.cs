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

    /// <summary>
    /// Optional lookup <c>(callType, callKey) =&gt; bool?</c> backed by <c>CatalogCalls.Find(type, key)?.Changes</c>.
    /// Wired at server composition so <see cref="RiskyActionRetryGuard"/> reads exact call catalog metadata.
    /// </summary>
    public static Func<string, string?, bool?>? CallChangesLookup { get; set; }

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
    private const string EffectDoubtReceiptProperty = "Tamma:BrainCell:EffectDoubtReceipt";
    private const string EffectDoubtRawReceiptProperty = "Tamma:BrainCell:EffectDoubtRawReceipt";
    private const string EffectDoubtOutcomeProperty = "Tamma:BrainCell:EffectDoubtOutcome";
    private const string EffectDoubtReasonProperty = "Tamma:BrainCell:EffectDoubtReason";
    private const string EffectDoubtWaitSeqProperty = "Tamma:BrainCell:EffectDoubtWaitSeq";
    private const string EffectDoubtWaitIdProperty = "Tamma:BrainCell:EffectDoubtWaitId";
    private const string EffectDoubtPersonOnlyProperty = "Tamma:BrainCell:EffectDoubtPersonOnly";
    private const string EffectDoubtIncludeCheckAgainProperty = "Tamma:BrainCell:EffectDoubtIncludeCheckAgain";
    private const string EffectDoubtContradictoryProperty = "Tamma:BrainCell:EffectDoubtContradictory";
    private const string EffectDoubtWaitStartedAtMsProperty = "Tamma:BrainCell:EffectDoubtWaitStartedAtMs";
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
        // Also snapshot fixed risky-action targets BEFORE the step runs (never inferred after failure).
        DesktopStepRetryState.ClearStepMarkers(context, stage, stepJson);
        var preStepActions = RiskyActionRetryGuard.BuildCheckActions(stepJson, CallChangesLookup);
        context.SetProperty(
            DesktopStepRetryState.SavedEffectActionsProperty,
            preStepActions.Count > 0 ? JsonSerializer.Serialize(preStepActions) : string.Empty);
        context.SetProperty(AccountLimitWaitSeqProperty, 0);
        context.SetProperty(AccountLimitReceiptProperty, string.Empty);
        context.SetProperty(AccountLimitOutcomeProperty, string.Empty);
        context.SetProperty(AccountLimitWaitIdProperty, string.Empty);
        context.SetProperty(AccountLimitPersonOnlyProperty, string.Empty);
        context.SetProperty(EffectDoubtWaitSeqProperty, 0);
        context.SetProperty(EffectDoubtReceiptProperty, string.Empty);
        context.SetProperty(EffectDoubtRawReceiptProperty, string.Empty);
        context.SetProperty(EffectDoubtOutcomeProperty, string.Empty);
        context.SetProperty(EffectDoubtReasonProperty, string.Empty);
        context.SetProperty(EffectDoubtWaitIdProperty, string.Empty);
        context.SetProperty(EffectDoubtPersonOnlyProperty, string.Empty);
        context.SetProperty(EffectDoubtIncludeCheckAgainProperty, string.Empty);
        context.SetProperty(EffectDoubtContradictoryProperty, string.Empty);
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
        var rawReceipt = ReadString(context.WorkflowInput, DesktopStepMailbox.InputRawReceipt) ?? receipt;
        var tempRetryOn = string.Equals(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputTemporaryErrorRetry),
            "true",
            StringComparison.OrdinalIgnoreCase);
        var checkBeforeRepeatOn = string.Equals(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputCheckBeforeRepeat),
            "true",
            StringComparison.OrdinalIgnoreCase);

        // An instance suspended before this property existed has none: it keeps the old routing.
        var required = (context.GetProperty<string>(RequiredFlagsProperty) ?? string.Empty)
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var outcome = OutcomeForReceipt(receipt, required);

        // Runs with neither capability take the exact main path untouched.
        if (!tempRetryOn && !checkBeforeRepeatOn)
        {
            await CompleteStepAsync(context, stage, receipt, outcome);
            return;
        }

        // Once a step succeeds, never retry or hold it back.
        // Removing the stage from the auto-round sets happens AFTER the policy accepts the result.
        var classification = ReadClassification(context, rawReceipt);
        if (outcome == OutcomeSucceeded)
        {
            DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
            context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
            await CompleteStepAsync(context, stage, receipt, outcome);
            return;
        }

        // Part 2 (check_before_repeat): guard risky steps using the targets saved BEFORE the step ran
        // and the full unstripped wire receipt so no evidence is lost before proof/check validation.
        if (checkBeforeRepeatOn)
        {
            var savedActions = ReadSavedEffectActions(context);
            if (savedActions.Count > 0)
            {
                // If a failed receipt ALREADY reported any risky action as done (even alongside a failed check flag),
                // NEVER repeat blindly and never bypass the person-only action_already_applied confirmation!
                if (outcome == OutcomeFailed && RiskyActionRetryGuard.ReceiptReportedActionDone(rawReceipt, savedActions))
                {
                    var schedule = ReadRetrySchedule(context);
                    var acceptedAtMs = ReadReceiptAcceptedAtMs(context);
                    DesktopStepRetryState.EnsureFirstFailureRecorded(
                        context, stage, acceptedAtMs, schedule.TimeLimitMs, receipt, rawReceipt);
                    SuspendForEffectDoubt(
                        context, stage, savedActions, StepErrorClassifier.ActionAlreadyApplied,
                        receipt, rawReceipt, outcome, contradictory: false, includeCheckAgain: false);
                    return;
                }

                // Clean non-ambiguous rejections (or non-failed outcomes like blocked / needs_revision / nothing_to_do)
                // where Desktop knows the external action did not fail mid-flight stay on their normal path.
                var nonAmbiguousRejection = outcome != OutcomeFailed
                    || classification.ReasonCode is StepErrorClassifier.ActionDenied
                        or StepErrorClassifier.ApprovalMissing
                        or StepErrorClassifier.CheckFailed
                        or StepErrorClassifier.ToolMissing
                    || HasActionOutcome(rawReceipt, "nothing_to_do");
                if (!nonAmbiguousRejection)
                {
                    var schedule = ReadRetrySchedule(context);
                    var acceptedAtMs = ReadReceiptAcceptedAtMs(context);
                    DesktopStepRetryState.EnsureFirstFailureRecorded(
                        context, stage, acceptedAtMs, schedule.TimeLimitMs, receipt, rawReceipt);

                    var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context) ?? string.Empty;
                    EmitCheckEffect(
                        context, stage, stepJson, savedActions,
                        classification.ReasonCode ?? StepErrorClassifier.StepFailed,
                        originalReceipt: receipt,
                        originalRawReceipt: rawReceipt,
                        originalOutcome: outcome,
                        fromCheckAgain: false);
                    return;
                }

                // Non-ambiguous rejection on a risky step: never schedule automatic retries; pass to policy.
                DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
                await CompleteStepAsync(context, stage, receipt, outcome);
                return;
            }
        }

        if (!tempRetryOn)
        {
            await CompleteStepAsync(context, stage, receipt, outcome);
            return;
        }

        // Part 1 (#912): once a non-succeeded receipt reports a completed action, never retry or hold it back.
        if (classification.HasDoneCalls || SafeStepRetryPolicy.HasReportedDone(rawReceipt))
        {
            DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
            context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
            await CompleteStepAsync(context, stage, receipt, outcome);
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
        await CompleteStepAsync(context, stage, receipt, outcome);
    }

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
        string outcome)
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
    /// Schedules a durable backoff timer for temporary errors ONLY on pure reading AI steps.
    /// All other steps and lasting errors follow the policy's exact normal route (no automatic repeat,
    /// no route change from <c>reason_code</c> / <c>retry_after_ms</c>).
    /// </summary>
    private bool TryScheduleTemporaryRetry(
        ActivityExecutionContext context,
        string stage,
        string? receiptJson,
        StepErrorClassification classification,
        bool verifiedNotApplied = false)
    {
        if (classification.Kind != StepErrorKind.Temporary)
            return false;

        // Part 1 (#912): pure reading AI steps retry automatically; Part 2 (#917) allows a risky step to schedule
        // backoff ONLY after Desktop's check_effect explicitly proved every risky action is not_applied.
        if (!verifiedNotApplied && !IsStepSafeToRepeat(context))
            return false;

        var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);

        var schedule = ReadRetrySchedule(context);
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var acceptedAtMs = ReadReceiptAcceptedAtMs(context);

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

    // ── Part 2: check_before_repeat (check_effect, proofs, check_again, confirm_done) ──

    private static IReadOnlyList<EffectCheckAction> ReadSavedEffectActions(ActivityExecutionContext context)
    {
        var json = context.GetProperty<string>(DesktopStepRetryState.SavedEffectActionsProperty);
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<EffectCheckAction>();
        try { return JsonSerializer.Deserialize<List<EffectCheckAction>>(json) ?? new List<EffectCheckAction>(); }
        catch (JsonException) { return Array.Empty<EffectCheckAction>(); }
    }

    private static RetryBackoffSchedule ReadRetrySchedule(ActivityExecutionContext context)
    {
        var scheduleJson = context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.RetryBackoffSecondsProperty, out var rawSched)
            ? DesktopStepMailbox.ExtractString(rawSched)
            : null;
        return RetryBackoffSchedule.FromJson(scheduleJson);
    }

    private static long ReadReceiptAcceptedAtMs(ActivityExecutionContext context)
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        return long.TryParse(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputReceiptAcceptedAtMs),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? Math.Min(parsed, nowMs)
            : nowMs;
    }

    private void EmitCheckEffect(
        ActivityExecutionContext context,
        string stage,
        string stepJson,
        IReadOnlyList<EffectCheckAction> actions,
        string reasonCode,
        string? originalReceipt,
        string? originalRawReceipt,
        string originalOutcome,
        bool fromCheckAgain)
    {
        context.SetProperty(DesktopStepRetryState.PendingEffectReceiptProperty, originalReceipt ?? string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectRawReceiptProperty, originalRawReceipt ?? string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectOutcomeProperty, originalOutcome);
        context.SetProperty(DesktopStepRetryState.PendingEffectFromCheckAgainProperty, fromCheckAgain ? "true" : string.Empty);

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
            WaitReasonCode = reasonCode,
            EffectCheckActions = actions,
        });
        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.EffectCheckRequested,
            stageId: stage,
            actionKey: actions.FirstOrDefault()?.ActionKey,
            checkKind: actions.FirstOrDefault()?.CheckKind ?? RiskyActionRetryGuard.CheckExternal);
        _logger?.LogInformation(
            "Brain step {Stage}: requesting Desktop check_effect ({Count} pre-saved action(s), fromCheckAgain={FromCheckAgain})",
            stage, actions.Count, fromCheckAgain);
    }

    private async ValueTask OnEffectCheckReceiptAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        if (await ExpiredAsync(context, stage)) return;

        var resultJson = ReadString(context.WorkflowInput, DesktopStepMailbox.InputEffectCheckResult);
        var originalReceipt = context.GetProperty<string>(DesktopStepRetryState.PendingEffectReceiptProperty);
        var originalRawReceipt = context.GetProperty<string>(DesktopStepRetryState.PendingEffectRawReceiptProperty);
        var originalOutcome = context.GetProperty<string>(DesktopStepRetryState.PendingEffectOutcomeProperty);
        var fromCheckAgain = string.Equals(
            context.GetProperty<string>(DesktopStepRetryState.PendingEffectFromCheckAgainProperty),
            "true",
            StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(originalOutcome)) originalOutcome = OutcomeFailed;

        context.SetProperty(DesktopStepRetryState.PendingEffectReceiptProperty, string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectRawReceiptProperty, string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectOutcomeProperty, string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectFromCheckAgainProperty, string.Empty);

        var savedActions = ReadSavedEffectActions(context);
        EffectCheckResult? checkResult = null;
        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            try { checkResult = JsonSerializer.Deserialize<EffectCheckResult>(resultJson); }
            catch (JsonException) { checkResult = null; }
        }

        var effectivePolicyReceipt = !string.IsNullOrWhiteSpace(originalReceipt)
            ? originalReceipt
            : DesktopStepRetryState.GetFirstReceipt(context);
        var effectiveRawReceipt = !string.IsNullOrWhiteSpace(originalRawReceipt)
            ? originalRawReceipt
            : DesktopStepRetryState.GetFirstRawReceipt(context) ?? effectivePolicyReceipt;

        var evaluation = RiskyActionRetryGuard.EvaluateEffectCheckResult(savedActions, checkResult, effectiveRawReceipt);

        var tempRetryOn = string.Equals(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputTemporaryErrorRetry),
            "true",
            StringComparison.OrdinalIgnoreCase);

        if (evaluation.Verdict == RiskyRetryVerdict.AlreadyApplied)
        {
            // Point 5: after proved already_applied, run the step's normal success checks — never invent success.
            var required = (context.GetProperty<string>(RequiredFlagsProperty) ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
            if (CanCompleteFromProvedEffect(stepJson, effectiveRawReceipt, required, savedActions))
            {
                var provedReceipt = BuildProvedDoneReceipt(effectivePolicyReceipt, effectiveRawReceipt, savedActions);
                var provedOutcome = OutcomeForReceipt(provedReceipt, required);
                DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
                context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
                await CompleteStepAsync(context, stage, provedReceipt, provedOutcome);
                return;
            }

            // Actions are proved already_applied, but normal step success checks cannot be verified from this receipt alone:
            // never repeat blindly and never invent success; ask the person explicitly to confirm_done or abort.
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.ActionAlreadyApplied);
            SuspendForEffectDoubt(
                context, stage, savedActions, StepErrorClassifier.ActionAlreadyApplied,
                effectivePolicyReceipt, effectiveRawReceipt, originalOutcome, contradictory: false, includeCheckAgain: false);
            return;
        }

        if (evaluation.Verdict == RiskyRetryVerdict.Contradictory)
        {
            // Point 7: a contradictory check answer NEVER repeats and goes straight to a person (personOnly: true).
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.RiskyActionUnverified);
            SuspendForEffectDoubt(
                context, stage, savedActions, StepErrorClassifier.RiskyActionUnverified,
                effectivePolicyReceipt, effectiveRawReceipt, originalOutcome, contradictory: true, includeCheckAgain: true);
            return;
        }

        if (evaluation.Verdict != RiskyRetryVerdict.VerifiedNotApplied)
        {
            // Unclear (status != succeeded or unknown): NEVER repeat blindly; open risky_action_unverified wait.
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.RiskyActionUnverified);
            SuspendForEffectDoubt(
                context, stage, savedActions, StepErrorClassifier.RiskyActionUnverified,
                effectivePolicyReceipt, effectiveRawReceipt, originalOutcome, contradictory: false, includeCheckAgain: true);
            return;
        }

        // Check PROVED every risky action is absent (not_applied)!
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var deadlineMs = DesktopStepRetryState.GetRetryDeadlineMs(context);

        if (fromCheckAgain)
        {
            var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
            if (string.IsNullOrWhiteSpace(stepJson))
                throw new InvalidOperationException($"WaitForDesktopStepActivity check_again at stage '{stage}' has no StepJson.");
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
            return;
        }

        if (tempRetryOn)
        {
            // Wall-clock retry time limit counts from the FIRST failure through check_effect too.
            if (deadlineMs > 0 && nowMs > deadlineMs)
            {
                DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
                context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.TemporaryErrorExhausted;
                DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.TemporaryErrorExhausted);
                await CompleteStepAsync(context, stage, effectivePolicyReceipt, OutcomeFailed);
                return;
            }

            var classification = StepErrorClassifier.Classify(effectiveRawReceipt);
            if (TryScheduleTemporaryRetry(context, stage, effectivePolicyReceipt, classification, verifiedNotApplied: true))
                return;
            if (context.WorkflowExecutionContext.Properties.ContainsKey(DesktopStepMailbox.LastingErrorReasonProperty))
            {
                DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
                await CompleteStepAsync(context, stage, effectivePolicyReceipt, OutcomeFailed);
                return;
            }
        }

        // Without temporary_error_retry (or when original error was lasting), verified not_applied is safe to hand back to the policy.
        DesktopStepRetryState.ClearStepRetryCounters(context.WorkflowExecutionContext.Properties);
        await CompleteStepAsync(context, stage, effectivePolicyReceipt, originalOutcome);
    }

    private void SuspendForEffectDoubt(
        ActivityExecutionContext context,
        string stage,
        IReadOnlyList<EffectCheckAction> actions,
        string reasonCode,
        string? policyReceipt,
        string? rawReceipt,
        string outcome,
        bool contradictory,
        bool includeCheckAgain)
    {
        var personOnly = contradictory
            || !includeCheckAgain
            || reasonCode == StepErrorClassifier.ActionAlreadyApplied
            || DesktopStepRetryState.HasUsedCheckEffectAutoRound(context, stage);
        var waitSeq = context.GetProperty<int>(EffectDoubtWaitSeqProperty) + 1;
        var waitId = $"wait-{stage}-effect-{waitSeq}";

        context.SetProperty(EffectDoubtReceiptProperty, policyReceipt ?? string.Empty);
        context.SetProperty(EffectDoubtRawReceiptProperty, rawReceipt ?? string.Empty);
        context.SetProperty(EffectDoubtOutcomeProperty, outcome);
        context.SetProperty(EffectDoubtReasonProperty, reasonCode);
        context.SetProperty(EffectDoubtWaitSeqProperty, waitSeq);
        context.SetProperty(EffectDoubtWaitIdProperty, waitId);
        context.SetProperty(EffectDoubtIncludeCheckAgainProperty, includeCheckAgain ? "true" : "false");
        context.SetProperty(EffectDoubtContradictoryProperty, contradictory ? "true" : "false");

        OpenEffectDoubtWait(context, stage, actions, waitId, reasonCode, personOnly, includeCheckAgain, contradictory, handedOver: false, appendEvent: true);
        _logger?.LogInformation(
            "Brain step {Stage}: suspended on effect doubt ({Reason}, wait={WaitId}, personOnly={PersonOnly}, contradictory={Contradictory})",
            stage, reasonCode, waitId, personOnly, contradictory);
    }

    private void OpenEffectDoubtWait(
        ActivityExecutionContext context,
        string stage,
        IReadOnlyList<EffectCheckAction> actions,
        string waitId,
        string reasonCode,
        bool personOnly,
        bool includeCheckAgain,
        bool contradictory,
        bool handedOver,
        bool appendEvent)
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        context.SetProperty(EffectDoubtPersonOnlyProperty, personOnly ? "true" : "false");
        if (appendEvent)
            context.SetProperty(EffectDoubtWaitStartedAtMsProperty, nowMs);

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
            Callback = OnEffectDoubtResponseAsync,
            AutoBurn = true,
        });

        var actionNames = actions.Count > 0
            ? string.Join(", ", actions.Select(a => a.ActionKey))
            : stage;
        var question = reasonCode == StepErrorClassifier.ActionAlreadyApplied
            ? $"Stage '{stage}' already applied its external action(s) ({actionNames}), but normal step success checks could not be verified automatically. Confirm that '{stage}' ({actionNames}) is done (normal checks will still run), or stop?"
            : contradictory
                ? $"Stage '{stage}' received a contradictory or mismatched effect check for ({actionNames}) and will not be repeated automatically. Check again, confirm that ({actionNames}) is already done (normal checks will still run), or stop?"
                : $"Stage '{stage}' could not verify whether ({actionNames}) already happened and will not be repeated automatically. Check again, confirm that ({actionNames}) is already done (normal checks will still run), or stop?";

        var options = new List<DesktopWaitOption>();
        if (includeCheckAgain)
            options.Add(new DesktopWaitOption("check_again", "Check again whether the action happened", Orchestrator: !personOnly));
        options.Add(new DesktopWaitOption("confirm_done", $"Continue: I confirmed {actionNames} already happened", Orchestrator: false));
        options.Add(new DesktopWaitOption("abort", "Stop this work", Orchestrator: false));

        WriteDirective(context, new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman,
            StageId = stage,
            BookmarkId = bookmark.Id,
            WaitId = waitId,
            WaitKind = "escalation",
            WaitReasonCode = reasonCode,
            Question = question,
            Options = options,
            ExpiresAtMs = null,
        });

        if (appendEvent)
        {
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.AwaitingHuman,
                stageId: stage,
                waitId: waitId,
                reasonCode: reasonCode);
        }
    }

    private async ValueTask OnEffectDoubtResponseAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        var waitId = context.GetProperty<string>(EffectDoubtWaitIdProperty) ?? string.Empty;
        var reasonCode = context.GetProperty<string>(EffectDoubtReasonProperty) ?? StepErrorClassifier.RiskyActionUnverified;
        var choice = (ReadString(context.WorkflowInput, DesktopStepMailbox.InputHumanChoice) ?? string.Empty).Trim().ToLowerInvariant();
        var answeredBy = ReadString(context.WorkflowInput, DesktopStepMailbox.InputHumanAnsweredBy);
        var isUser = string.Equals(answeredBy, "user", StringComparison.OrdinalIgnoreCase);
        var personOnly = string.Equals(context.GetProperty<string>(EffectDoubtPersonOnlyProperty), "true", StringComparison.Ordinal);
        var includeCheckAgain = string.Equals(context.GetProperty<string>(EffectDoubtIncludeCheckAgainProperty), "true", StringComparison.Ordinal);
        var contradictory = string.Equals(context.GetProperty<string>(EffectDoubtContradictoryProperty), "true", StringComparison.Ordinal);
        var isCheckAgain = includeCheckAgain && string.Equals(choice, "check_again", StringComparison.Ordinal);
        var isConfirmDone = string.Equals(choice, "confirm_done", StringComparison.Ordinal);
        var savedActions = ReadSavedEffectActions(context);

        // confirm_done and abort are ALWAYS person-only; check_again is person-only after the 1 automatic round or on contradiction.
        if (!isUser && (personOnly || !isCheckAgain))
        {
            OpenEffectDoubtWait(context, stage, savedActions, waitId, reasonCode, personOnly: true, includeCheckAgain, contradictory, handedOver: true, appendEvent: false);
            _logger?.LogInformation("Brain step {Stage}: effect doubt wait {WaitId} handed over to person", stage, waitId);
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
            waitedMs: DesktopEventLedger.WaitedMs(context, context.GetProperty<long>(EffectDoubtWaitStartedAtMsProperty)));

        var heldPolicyReceipt = context.GetProperty<string>(EffectDoubtReceiptProperty);
        var heldRawReceipt = context.GetProperty<string>(EffectDoubtRawReceiptProperty);
        var heldOutcome = context.GetProperty<string>(EffectDoubtOutcomeProperty);

        if (isCheckAgain)
        {
            if (!isUser)
                DesktopStepRetryState.MarkCheckEffectAutoRoundUsed(props, stage);

            var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context) ?? string.Empty;
            EmitCheckEffect(
                context, stage, stepJson, savedActions, reasonCode,
                originalReceipt: string.IsNullOrEmpty(heldPolicyReceipt) ? DesktopStepRetryState.GetFirstReceipt(context) : heldPolicyReceipt,
                originalRawReceipt: string.IsNullOrEmpty(heldRawReceipt) ? DesktopStepRetryState.GetFirstRawReceipt(context) : heldRawReceipt,
                originalOutcome: string.IsNullOrEmpty(heldOutcome) ? OutcomeFailed : heldOutcome,
                fromCheckAgain: true);
            return;
        }

        if (isConfirmDone)
        {
            // Point 5: record the person's confirmation and run the step's normal success checks (never skip them).
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.EffectConfirmed,
                stageId: stage,
                actionKey: savedActions.FirstOrDefault()?.ActionKey,
                answeredBy: answeredBy,
                checkKind: savedActions.FirstOrDefault()?.CheckKind ?? RiskyActionRetryGuard.CheckExternal);

            var required = (context.GetProperty<string>(RequiredFlagsProperty) ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var confirmedReceipt = BuildProvedDoneReceipt(
                string.IsNullOrEmpty(heldPolicyReceipt) ? null : heldPolicyReceipt,
                string.IsNullOrEmpty(heldRawReceipt) ? null : heldRawReceipt,
                savedActions);
            var confirmedOutcome = OutcomeForReceipt(confirmedReceipt, required);
            DesktopStepRetryState.ClearStepRetryCounters(props);
            props.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
            await CompleteStepAsync(context, stage, confirmedReceipt, confirmedOutcome);
            return;
        }

        // Stop/abort (person only): reuse the exact StepAbortedByPersonProperty handoff so every policy cleans up cleanly.
        DesktopStepRetryState.ClearWorkflowMarkers(props);
        props[DesktopStepMailbox.StepAbortedByPersonProperty] = "true";
        await CompleteStepAsync(
            context,
            stage,
            string.IsNullOrEmpty(heldPolicyReceipt) ? null : heldPolicyReceipt,
            string.IsNullOrEmpty(heldOutcome) ? OutcomeFailed : heldOutcome);
    }

    /// <summary>
    /// True only when all normal step success conditions hold on the full unstripped <paramref name="rawReceipt"/>
    /// without inventing missing evidence: no failed checks/refusals, no <c>provider_turn</c>/<c>verify_gate</c>/
    /// <c>output_schema</c>/<c>seats</c> outputs beyond the proved external action, and all required flags pass.
    /// </summary>
    private static bool CanCompleteFromProvedEffect(
        string? stepJson,
        string? rawReceipt,
        string[] requiredFlags,
        IReadOnlyList<EffectCheckAction> provedActions)
    {
        if (string.IsNullOrWhiteSpace(rawReceipt))
            return false;

        var cls = StepErrorClassifier.Classify(rawReceipt);
        if (cls.ReasonCode is StepErrorClassifier.CheckFailed or StepErrorClassifier.ActionDenied or StepErrorClassifier.ApprovalMissing)
            return false;

        var provedRaw = BuildProvedDoneReceipt(rawReceipt, rawReceipt, provedActions);
        if (requiredFlags.Length > 0 && OutcomeForReceipt(provedRaw, requiredFlags) != OutcomeSucceeded)
            return false;

        if (!string.IsNullOrWhiteSpace(stepJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(stepJson);
                var root = doc.RootElement;
                if (root.ValueKind != JsonValueKind.Object) return false;
                if (root.TryGetProperty("exact_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                {
                    foreach (var call in calls.EnumerateArray())
                    {
                        if (call.ValueKind != JsonValueKind.Object) continue;
                        if (call.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                            && t.GetString() is "provider_turn" or "verify_gate")
                            return false;
                    }
                }
                if (root.TryGetProperty("output_schema", out var schema) && schema.ValueKind != JsonValueKind.Null)
                    return false;
                if (root.TryGetProperty("seats", out var seats) && seats.ValueKind == JsonValueKind.Array && seats.GetArrayLength() > 0)
                    return false;
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>
    /// Builds a receipt with <c>status: "succeeded"</c> and confirmed action/call outcomes while preserving
    /// ALL original evidence fields intact (<c>documents</c>, <c>executed_role</c>, <c>hashes</c>, <c>report</c>,
    /// <c>tests_passed</c>, <c>lint_passed</c>, <c>review_approved</c>, <c>coding</c>, <c>debug</c>, etc.).
    /// </summary>
    private static string BuildProvedDoneReceipt(
        string? policyReceiptJson,
        string? rawReceiptJson,
        IReadOnlyList<EffectCheckAction> provedActions)
    {
        var source = !string.IsNullOrWhiteSpace(policyReceiptJson) ? policyReceiptJson : rawReceiptJson;
        System.Text.Json.Nodes.JsonObject obj;
        try
        {
            obj = !string.IsNullOrWhiteSpace(source)
                && System.Text.Json.Nodes.JsonNode.Parse(source) is System.Text.Json.Nodes.JsonObject parsed
                ? parsed
                : new System.Text.Json.Nodes.JsonObject();
        }
        catch (JsonException)
        {
            obj = new System.Text.Json.Nodes.JsonObject();
        }

        // Preserve any gate flags from rawReceiptJson if the policy sanitizer stripped them (so normal checks never skip a false flag!).
        if (!string.IsNullOrWhiteSpace(rawReceiptJson) && !string.Equals(rawReceiptJson, source, StringComparison.Ordinal))
        {
            try
            {
                if (System.Text.Json.Nodes.JsonNode.Parse(rawReceiptJson) is System.Text.Json.Nodes.JsonObject rawObj)
                {
                    foreach (var gateField in new[] { "tests_passed", "lint_passed", "review_approved" })
                    {
                        if (obj[gateField] is null && rawObj[gateField] is { } gateVal)
                            obj[gateField] = gateVal.DeepClone();
                    }
                }
            }
            catch (JsonException) { }
        }

        obj["status"] = "succeeded";
        obj.Remove("reason_code");
        obj.Remove("retry_after_ms");
        if (provedActions.Count > 0)
            obj["action_outcome"] = "done";

        // Mark proved relative after_calls entries as done while preserving other call entries intact.
        var provedCallIds = provedActions
            .Where(a => a.ReceiptCallIndex is not null)
            .Select(a => $"call-{a.ReceiptCallIndex!.Value}")
            .ToHashSet(StringComparer.Ordinal);
        if (provedCallIds.Count > 0 && obj["calls"] is System.Text.Json.Nodes.JsonArray callsArr)
        {
            foreach (var node in callsArr)
            {
                if (node is System.Text.Json.Nodes.JsonObject callObj
                    && callObj["id"]?.GetValue<string>() is { } cid
                    && provedCallIds.Contains(cid))
                    callObj["status"] = "done";
            }
        }

        return obj.ToJsonString();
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

    private static bool HasActionOutcome(string? receiptJson, string expected)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty("action_outcome", out var ao)
                && ao.ValueKind == JsonValueKind.String
                && string.Equals(ao.GetString(), expected, StringComparison.OrdinalIgnoreCase);
        }
        catch (JsonException)
        {
            return false;
        }
    }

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

    /// <summary>The actions a step asks for: the <c>action_key</c> or <c>action</c> of each of its calls that has one, or <c>file_issue</c> for a <c>file_issue</c> call.</summary>
    public static IEnumerable<string> ActionKeysOf(string stepJson)
    {
        using var doc = JsonDocument.Parse(stepJson);
        if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("exact_calls", out var calls) || calls.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        return calls.EnumerateArray().Where(c => c.ValueKind == JsonValueKind.Object)
            .Select(c => (c.TryGetProperty("action_key", out var key) || c.TryGetProperty("action", out key)) && key.ValueKind == JsonValueKind.String
                ? key.GetString()
                : c.TryGetProperty("type", out var type) && type.ValueKind == JsonValueKind.String && type.GetString() == "file_issue"
                    ? "file_issue" : null)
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
