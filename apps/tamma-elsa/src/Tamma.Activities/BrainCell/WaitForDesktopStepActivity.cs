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

        var forceCheck = context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.ForceEffectCheckProperty, out var rawForce)
            && string.Equals(DesktopStepMailbox.ExtractString(rawForce), "true", StringComparison.OrdinalIgnoreCase);

        // What a succeeded receipt for this step must prove, fixed when the step is handed out.
        DesktopStepRetryState.ClearStepMarkers(context, stage, stepJson, preserveForCheckAgain: forceCheck);
        context.SetProperty(
            RequiredFlagsProperty,
            string.Join(",", RequiredFlagsFor(stepJson, context.WorkflowExecutionContext.Workflow.Identity.DefinitionId)));
        context.SetProperty(ActionKeysProperty, string.Join(",", ActionKeysOf(stepJson)));
        if (TakesNothingToDo(stepJson)) context.SetProperty(TakesNothingToDoProperty, "true");

        // Round-3 Point 5 + Round-4 Point 7: when the person or Orchestrator picked "check_again",
        // emit check_effect immediately while preserving the first failure's deadline and receipt!
        if (forceCheck)
        {
            var checkActions = RiskyActionRetryGuard.BuildCheckActions(stepJson, CallChangesLookup);
            if (checkActions.Count > 0)
            {
                EmitCheckEffect(context, stage, stepJson, checkActions, StepErrorClassifier.RiskyActionUnverified,
                    originalReceipt: DesktopStepRetryState.GetFirstReceipt(context), originalOutcome: OutcomeFailed, fromCheckAgain: true);
                await ValueTask.CompletedTask;
                return;
            }
        }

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

        // Per-call capability check + risky-action guard BEFORE every automatic repeat (Finding #5 / Round-3 Point 5)
        // + durable backoff timer for temporary errors (Round-3 Points 6, 8, 9).
        if (tempRetryOn && outcome is OutcomeFailed or OutcomeNeedsRevision or OutcomeBlocked)
        {
            if (TryGuardAndRetry(context, stage, receipt, outcome, verifiedNotApplied: false))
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

    private void EmitCheckEffect(
        ActivityExecutionContext context,
        string stage,
        string stepJson,
        IReadOnlyList<EffectCheckAction> actions,
        string reasonCode,
        string? originalReceipt,
        string originalOutcome,
        bool fromCheckAgain)
    {
        context.SetProperty(DesktopStepRetryState.PendingEffectReceiptProperty, originalReceipt ?? string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectOutcomeProperty, originalOutcome);
        context.SetProperty(DesktopStepRetryState.PendingEffectActionsProperty, JsonSerializer.Serialize(actions));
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
            "Brain step {Stage}: requesting Desktop check_effect ({Count} action(s)) before deciding repeat/continue",
            stage, actions.Count);
    }

    /// <summary>
    /// Desktop responded to our <see cref="DesktopDirectiveKinds.CheckEffect"/> request with a dedicated
    /// <see cref="EffectCheckResult"/> (NOT a step receipt).
    /// </summary>
    private async ValueTask OnEffectCheckReceiptAsync(ActivityExecutionContext context)
    {
        var stage = StageId.Get(context);
        if (await ExpiredAsync(context, stage)) return;

        var resultJson = ReadString(context.WorkflowInput, DesktopStepMailbox.InputEffectCheckResult);
        var actionsJson = context.GetProperty<string>(DesktopStepRetryState.PendingEffectActionsProperty);
        var originalReceipt = context.GetProperty<string>(DesktopStepRetryState.PendingEffectReceiptProperty);
        var originalOutcome = context.GetProperty<string>(DesktopStepRetryState.PendingEffectOutcomeProperty);
        var fromCheckAgain = string.Equals(
            context.GetProperty<string>(DesktopStepRetryState.PendingEffectFromCheckAgainProperty),
            "true",
            StringComparison.OrdinalIgnoreCase);
        if (string.IsNullOrEmpty(originalOutcome)) originalOutcome = OutcomeFailed;

        context.SetProperty(DesktopStepRetryState.PendingEffectReceiptProperty, string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectOutcomeProperty, string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectActionsProperty, string.Empty);
        context.SetProperty(DesktopStepRetryState.PendingEffectFromCheckAgainProperty, string.Empty);

        var expectedActions = !string.IsNullOrWhiteSpace(actionsJson)
            ? JsonSerializer.Deserialize<List<EffectCheckAction>>(actionsJson) ?? new List<EffectCheckAction>()
            : new List<EffectCheckAction>();

        EffectCheckResult? checkResult = null;
        if (!string.IsNullOrWhiteSpace(resultJson))
        {
            try { checkResult = JsonSerializer.Deserialize<EffectCheckResult>(resultJson); }
            catch (JsonException) { checkResult = null; }
        }

        var effectiveReceipt = !string.IsNullOrWhiteSpace(originalReceipt)
            ? originalReceipt
            : DesktopStepRetryState.GetFirstReceipt(context);
        var evaluation = RiskyActionRetryGuard.EvaluateEffectCheckResult(expectedActions, checkResult, effectiveReceipt);

        var tempRetryOn = string.Equals(
            ReadString(context.WorkflowInput, DesktopStepMailbox.InputTemporaryErrorRetry),
            "true",
            StringComparison.OrdinalIgnoreCase);

        if (evaluation.Verdict == RiskyRetryVerdict.AlreadyApplied)
        {
            // Round-4 Point 4: after already_applied, run the step's normal success checks against the real receipt;
            // NEVER invent a synthetic success when normal success conditions cannot be verified!
            var required = (context.GetProperty<string>(RequiredFlagsProperty) ?? string.Empty)
                .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
            if (CanCompleteFromProvedEffect(stepJson, effectiveReceipt, required))
            {
                var provedReceipt = BuildProvedDoneReceipt(effectiveReceipt);
                DesktopStepRetryState.ClearWorkflowMarkers(context.WorkflowExecutionContext.Properties);
                await CompleteStepAsync(context, stage, provedReceipt, OutcomeSucceeded);
                return;
            }

            // Actions are proved already_applied, but normal step success conditions did NOT hold or cannot be checked:
            // never repeat the mutating step and never invent success; surface action_already_applied.
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.ActionAlreadyApplied;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.ActionAlreadyApplied);
            await CompleteStepAsync(context, stage, effectiveReceipt, OutcomeFailed);
            return;
        }

        if (evaluation.Verdict != RiskyRetryVerdict.VerifiedNotApplied)
        {
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.RiskyActionUnverified;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.RiskyActionUnverified);
            await CompleteStepAsync(context, stage, effectiveReceipt, OutcomeFailed);
            return;
        }

        // Successful check PROVED every risky action is absent (not_applied)!
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var deadlineMs = DesktopStepRetryState.GetRetryDeadlineMs(context);
        if (fromCheckAgain)
        {
            // Came from "check_again" on risky_action_unverified: now safe to hand out the step for execution!
            var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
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

        // Round-4 Point 7: time limit counts from first failure through check_effect too!
        if (deadlineMs > 0 && nowMs > deadlineMs)
        {
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.TemporaryErrorExhausted;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.TemporaryErrorExhausted);
            await CompleteStepAsync(context, stage, effectiveReceipt, OutcomeFailed);
            return;
        }

        // If the original error was temporary (and client still supports temporary_error_retry), schedule backoff retry.
        if (tempRetryOn && TryGuardAndRetry(context, stage, effectiveReceipt, originalOutcome, verifiedNotApplied: true))
            return;

        // Original error was lasting, verified not_applied -> safe to complete with original outcome.
        await CompleteStepAsync(context, stage, effectiveReceipt, originalOutcome);
    }

    /// <summary>
    /// True only when all normal step success conditions hold on <paramref name="originalReceipt"/> without inventing
    /// missing evidence: any required flags must already pass on the real receipt, no failed checks/refusals may be
    /// present, and steps containing a <c>provider_turn</c> or <c>verify_gate</c> (which carry model/test outputs beyond
    /// the proved external action) never auto-complete without real step success evidence.
    /// </summary>
    private static bool CanCompleteFromProvedEffect(string? stepJson, string? originalReceipt, string[] requiredFlags)
    {
        if (string.IsNullOrWhiteSpace(originalReceipt))
            return false;

        if (requiredFlags.Length > 0
            && OutcomeForReceipt(BuildProvedDoneReceipt(originalReceipt), requiredFlags) != OutcomeSucceeded)
            return false;

        var cls = StepErrorClassifier.Classify(originalReceipt);
        if (cls.ReasonCode is StepErrorClassifier.CheckFailed or StepErrorClassifier.ActionDenied or StepErrorClassifier.ApprovalMissing)
            return false;

        // If the step also runs a provider_turn or verify_gate (not just external action calls),
        // proving the external action happened does NOT prove the turn's output/checks passed.
        if (!string.IsNullOrWhiteSpace(stepJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(stepJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Object)
                {
                    if (doc.RootElement.TryGetProperty("exact_calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
                    {
                        foreach (var call in calls.EnumerateArray())
                        {
                            if (call.ValueKind != JsonValueKind.Object) continue;
                            if (call.TryGetProperty("type", out var t) && t.ValueKind == JsonValueKind.String
                                && t.GetString() is "provider_turn" or "verify_gate")
                                return false;
                        }
                    }
                    if (doc.RootElement.TryGetProperty("output_schema", out var schema) && schema.ValueKind != JsonValueKind.Null)
                        return false;
                }
            }
            catch (JsonException)
            {
                return false;
            }
        }

        return true;
    }

    private static string BuildProvedDoneReceipt(string? originalReceipt)
    {
        if (!string.IsNullOrWhiteSpace(originalReceipt))
        {
            try
            {
                var node = System.Text.Json.Nodes.JsonNode.Parse(originalReceipt) as System.Text.Json.Nodes.JsonObject;
                if (node is not null)
                {
                    node["status"] = "succeeded";
                    node["action_outcome"] = "done";
                    return node.ToJsonString();
                }
            }
            catch (JsonException) { }
        }
        return """{"status":"succeeded","action_outcome":"done"}""";
    }

    /// <summary>
    /// Guards risky external actions BEFORE every automatic repeat (regardless of error kind) and schedules durable
    /// backoff timers for temporary errors using an independent persisted wall-clock deadline.
    /// </summary>
    private bool TryGuardAndRetry(
        ActivityExecutionContext context,
        string stage,
        string? receiptJson,
        string routedOutcome,
        bool verifiedNotApplied)
    {
        var stepJson = context.GetProperty<string>(DesktopStepRetryState.RetryStepJsonProperty) ?? StepJson.GetOrDefault(context);
        // Round-4 Point 9: prefer pre-shortening classification computed by the bridge from the full wire receipt.
        StepErrorClassification classification;
        var preClassifiedJson = ReadString(context.WorkflowInput, DesktopStepMailbox.InputPreClassifiedError);
        if (!string.IsNullOrWhiteSpace(preClassifiedJson))
        {
            try { classification = JsonSerializer.Deserialize<StepErrorClassification>(preClassifiedJson) ?? StepErrorClassifier.Classify(receiptJson); }
            catch (JsonException) { classification = StepErrorClassifier.Classify(receiptJson); }
        }
        else
        {
            classification = StepErrorClassifier.Classify(receiptJson);
        }

        // Round-4 Point 8: account_limit means ALL usable accounts are exhausted (Desktop already switched locally);
        // never pause with backoff and never emit check_effect; pass through as a lasting error that waits!
        if (classification.Kind == StepErrorKind.AccountLimit)
        {
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.AccountLimit;
            return false;
        }

        var scheduleJson = context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.RetryBackoffSecondsProperty, out var rawSched)
            ? DesktopStepMailbox.ExtractString(rawSched)
            : null;
        var schedule = RetryBackoffSchedule.FromJson(scheduleJson);
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();

        // Round-4 Point 7: record wall-clock deadline and first receipt from the FIRST failure on,
        // BEFORE check_effect and preserved through check_again!
        DesktopStepRetryState.EnsureFirstFailureRecorded(context, stage, nowMs, schedule.TimeLimitMs, receiptJson);

        // Round-3 Point 5 + Round-4 Point 4: guard risky external actions BEFORE ANY automatic repeat, whatever the error!
        if (!verifiedNotApplied)
        {
            var riskDecision = RiskyActionRetryGuard.Evaluate(stepJson, receiptJson, CallChangesLookup);
            if (riskDecision.IsRisky)
            {
                if (riskDecision.Verdict == RiskyRetryVerdict.CannotVerify)
                {
                    var reason = riskDecision.ReasonCode ?? StepErrorClassifier.RiskyActionUnverified;
                    context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = reason;
                    DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: reason);
                    _logger?.LogInformation("Brain step {Stage}: risky action unverified/already_applied ({Reason}); refusing automatic repeat", stage, reason);
                    return false;
                }

                // Not checked yet on Desktop: ask Desktop check_effect FIRST (except clean denials/failed checks).
                if (riskDecision.Verdict == RiskyRetryVerdict.NeedsCheck
                    && (classification.Kind == StepErrorKind.Temporary
                        || (routedOutcome == OutcomeFailed && classification.ReasonCode is not (StepErrorClassifier.ActionDenied or StepErrorClassifier.ApprovalMissing or StepErrorClassifier.CheckFailed))))
                {
                    EmitCheckEffect(
                        context,
                        stage,
                        stepJson ?? string.Empty,
                        riskDecision.Actions,
                        classification.ReasonCode ?? StepErrorClassifier.StepFailed,
                        originalReceipt: receiptJson,
                        originalOutcome: routedOutcome,
                        fromCheckAgain: false);
                    return true;
                }
            }
        }

        if (classification.Kind == StepErrorKind.MissingTool)
        {
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.ToolMissing;
            return false;
        }
        if (classification.Kind != StepErrorKind.Temporary)
            return false;

        var retriesDone = DesktopStepRetryState.GetRetryCount(context);
        var deadlineMs = DesktopStepRetryState.GetRetryDeadlineMs(context);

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
        var timerId = $"retry-{Guid.NewGuid():N}";

        DesktopStepRetryState.SetRetryCount(context, stage, decision.Attempt);
        context.SetProperty(DesktopStepRetryState.RetryTimerIdProperty, timerId);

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

    /// <summary>
    /// Durable backoff timer fired: check the persisted wall-clock deadline BEFORE handing out work (Round-3 Point 8).
    /// If the time limit has already passed (e.g. after a late restart), stop retrying instead of handing out work.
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
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var nowMs = time.GetUtcNow().ToUnixTimeMilliseconds();
        var deadlineMs = DesktopStepRetryState.GetRetryDeadlineMs(context);
        if (deadlineMs > 0 && nowMs > deadlineMs)
        {
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.LastingErrorReasonProperty] = StepErrorClassifier.TemporaryErrorExhausted;
            DesktopEventLedger.Append(context, DesktopRunEventKinds.RetryExhausted, stageId: stage, reasonCode: StepErrorClassifier.TemporaryErrorExhausted);
            _logger?.LogInformation("Brain step {Stage}: retry time limit passed before timer woke ({NowMs} > {DeadlineMs}); stopping retries", stage, nowMs, deadlineMs);
            var lastReceipt = DesktopStepRetryState.GetLastReceipt(context) ?? DesktopStepRetryState.GetFirstReceipt(context);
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
