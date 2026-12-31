using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Initializes <see cref="DesktopCodingState"/> and records run.started (and run.context_bound).</summary>
[Activity("Tamma.BrainCell", "Init Desktop Coding", "Initialize the Desktop coding state from the task and record run.started")]
public class DesktopCodingInitActivity : CodeActivity
{
    [Input(Description = "Green attempts (verify failures count too) before the task goes to debugging (default 3)")]
    public Input<int> MaxGreenAttempts { get; set; } = new(DesktopCodingPolicy.DefaultMaxGreenAttempts);

    [Input(Description = "Runaway guard: self-review rounds before the loop stops even while each round makes progress (default 10). A last resort, not the normal stop.")]
    public Input<int> MaxReviewRounds { get; set; } = new(DesktopReviewProgress.DefaultMaxRounds);

    [Input(Description = "True when the desktop-debug child workflow is registered in this cell")]
    public Input<bool> DebugWorkflowAvailable { get; set; } = new(false);

    [Input(Description = "Seconds a question to the person stays open; -1 (default) waits until answered")]
    public Input<int> WaitTimeoutSeconds { get; set; } = new(WaitForHumanResponseActivity.NoTimeout);

    [Input(Description = "Protocol v1 step budget: receipts before the run halts (default 40, at most 500)")]
    public Input<int> MaxSteps { get; set; } = new(DesktopCodingPolicy.MaxSteps);

    [Input(Description = "Debug rounds after the green budget is spent, before the run asks the person (default 2, at most 10)")]
    public Input<int> MaxDebugRounds { get; set; } = new(DesktopCodingPolicy.MaxDebugRounds);

    [Input(Description = "Where each outcome of a disputed refusal goes: a text with one JSON object, outcome to target (continue | same_stage | stage:<id> | flow:<id> | person). An outcome that is left out goes to the person. Left out altogether, no refusal can be disputed.")]
    public Input<string?> RefusalRoutes { get; set; } = new((string?)null);

    [Output(Description = "Serialized DesktopCodingState JSON")]
    public Output<string> CodingStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopCodingInitActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var issueJson = context.GetWorkflowInput<string>(DesktopStepMailbox.InputIssueJson);
        var protocolVersion = context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputProtocolVersion, out var pv)
            ? pv
            : BrainCellWire.ProtocolVersion;
        var isChild = !string.IsNullOrEmpty(context.WorkflowExecutionContext.ParentWorkflowInstanceId);

        var initial = DesktopCodingPolicy.Initial(
            issueJson, isChild, protocolVersion,
            DebugWorkflowAvailable.GetOrDefault(context),
            MaxGreenAttempts.GetOrDefault(context),
            WaitTimeoutSeconds.GetOrDefault(context),
            MaxReviewRounds.GetOrDefault(context),
            DesktopFileIssue.IsSupported(context),
            MaxSteps.GetOrDefault(context),
            MaxDebugRounds.GetOrDefault(context),
            context.TryGetWorkflowInput<bool>(DesktopStepMailbox.InputRedTestsEditedSupported, out var redEdit) && redEdit,
            RefusalRoutes.GetOrDefault(context),
            context.TryGetWorkflowInput<bool>(DesktopStepMailbox.InputRefusalDisputeSupported, out var disputes) && disputes,
            context.WorkflowExecutionContext.Id,
            context.TryGetWorkflowInput<bool>(DesktopStepMailbox.InputRefusalFlowsSupported, out var flows) && flows,
            context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropRunId, out var run) ? DesktopStepMailbox.ExtractString(run) : null,
            context.TryGetWorkflowInput<bool>(DesktopStepMailbox.InputMissingToolRulesSupported, out var toolRules) && toolRules,
            ApprovalChanges.IsSupported(context),
            keepCountsOnAutoRetry: AutomaticAnswers.KeepCountsOnAutoRetry(context));
        CodingStateJson.Set(context, DesktopCodingPolicy.Serialize(initial));
        RunContextRules.RecordStart(context, initial.Stage);
        DesktopFileIssue.RecordFollowUpStart(context, DesktopCodingPolicy.WorkflowId);
        DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: initial.Stage, toStage: initial.Stage);
    }
}

/// <summary>Branches the coding Flowchart: hand out a step (or the debug child), pause on needs_debug, or finish.</summary>
[Activity("Tamma.BrainCell", "Prepare Desktop Coding Step", "Resolve the next coding step, debug hand-off, pending wait, or terminal state")]
[FlowNode(OutcomeExecuteStep, OutcomeAwaitHuman, OutcomeTerminal)]
public class DesktopCodingPrepareStepActivity : Activity
{
    public const string OutcomeExecuteStep = DesktopCyclePrepareStepActivity.OutcomeExecuteStep;
    public const string OutcomeAwaitHuman = DesktopCyclePrepareStepActivity.OutcomeAwaitHuman;
    public const string OutcomeTerminal = DesktopCyclePrepareStepActivity.OutcomeTerminal;

    [Input(Description = "Serialized DesktopCodingState JSON")]
    public Input<string> CodingStateJson { get; set; } = new(string.Empty);

    [Output] public Output<string> StageId { get; set; } = default!;
    [Output] public Output<string?> StepJson { get; set; } = default!;
    [Output] public Output<string?> FanOutJson { get; set; } = default!;
    [Output] public Output<string?> WaitId { get; set; } = default!;
    [Output] public Output<string?> WaitKind { get; set; } = default!;
    [Output] public Output<string?> WaitReasonCode { get; set; } = default!;
    [Output] public Output<string?> WaitQuestion { get; set; } = default!;
    [Output] public Output<string?> WaitOptionsJson { get; set; } = default!;
    [Output] public Output<int> WaitTimeoutSeconds { get; set; } = default!;
    [Output] public Output<string?> WaitActionKey { get; set; } = default!;

    [JsonConstructor]
    public DesktopCodingPrepareStepActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var state = DesktopCodingPolicy.Deserialize(CodingStateJson.Get(context));
        StageId.Set(context, state.Stage);
        StageOutputs.ClearStepRequestsActionOutcome(context);
        AutomaticAnswers.SetOnWait(context, state.PendingWait);
        WaitPurposes.SetOnWait(context, state.PendingWait?.Purpose);
        DesktopRefusalEvents.SetMeasuredFailure(context, DesktopCodingPolicy.MeasuredFailureOf(state));

        if (state.IsTerminal)
        {
            StepJson.Set(context, (string?)null);
            FanOutJson.Set(context, (string?)null);
            await context.CompleteActivityWithOutcomesAsync(OutcomeTerminal);
            return;
        }

        if (state.PendingWait is { } wait)
        {
            StepJson.Set(context, (string?)null);
            FanOutJson.Set(context, (string?)null);
            WaitId.Set(context, wait.WaitId);
            WaitKind.Set(context, wait.Kind);
            WaitReasonCode.Set(context, wait.ReasonCode);
            WaitQuestion.Set(context, wait.Question);
            WaitOptionsJson.Set(context, JsonSerializer.Serialize(wait.Options, DesktopStepMailbox.Json));
            WaitTimeoutSeconds.Set(context, wait.TimeoutSeconds);
            WaitActionKey.Set(context, wait.ActionKey);
            await context.CompleteActivityWithOutcomesAsync(OutcomeAwaitHuman);
            return;
        }

        var stepJson = DesktopCodingPolicy.StepJsonFor(state);
        StepJson.Set(context, stepJson);
        FanOutJson.Set(context, DesktopCodingPolicy.FanOutJsonFor(state));
        if (!string.IsNullOrWhiteSpace(stepJson))
            StageOutputs.SetStepRequestsActionOutcome(context, state.Stage, DesktopCodingPolicy.OutputsOf(state.Stage));
        await context.CompleteActivityWithOutcomesAsync(OutcomeExecuteStep);
    }
}

/// <summary>Applies a step receipt (or the debug child's outcome) to <see cref="DesktopCodingState"/>.</summary>
[Activity("Tamma.BrainCell", "Advance Desktop Coding", "Apply a step receipt to the Desktop coding state")]
public class DesktopCodingAdvanceActivity : CodeActivity
{
    [Input] public Input<string> CodingStateJson { get; set; } = new(string.Empty);
    [Input] public Input<string> Outcome { get; set; } = new(string.Empty);
    [Input] public Input<string?> ReceiptJson { get; set; } = new((string?)null);
    [Input(Description = "The fan-in results of the debug child, when it finished")]
    public Input<string?> ChildResultsJson { get; set; } = new((string?)null);
    [Output] public Output<string> NextCodingStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopCodingAdvanceActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopRefusalEvents.WithClientSupport(context, DesktopCodingPolicy.Deserialize(CodingStateJson.Get(context))) with { RunMark = DesktopFileIssue.RunMarkOf(context) };
        var lastingError = AutomaticAnswers.ConsumeLastingErrorReason(context);
        var abortedByPerson = AutomaticAnswers.ConsumeStepAbortedByPerson(context);
        var retryAutoRoundUsed = DesktopStepRetryState.HasUsedTempRetryAutoRound(context, current.Stage);
        var outcome = Outcome.GetOrDefault(context) ?? string.Empty;
        var next = DesktopCodingPolicy.Advance(current, outcome, ReceiptJson.GetOrDefault(context),
            ChildResultsJson.GetOrDefault(context), lastingError, abortedByPerson, retryAutoRoundUsed);
        AutomaticAnswers.RecordStepResultForTempRetry(
            context, current.Stage, outcome,
            accepted: next.PendingWait is null
                && (next.Stage == DesktopCodingPolicy.Complete
                    || (!next.IsTerminal
                        && !string.Equals(next.Stage, current.Stage, StringComparison.Ordinal)
                        && next.Stage != DesktopCodingPolicy.Debug
                        && !DesktopReviewSettle.IsSettleStage(next.Stage)
                        && (!next.IsRevision || current.Stage == DesktopCodingPolicy.Design))));
        next = next with { ChildDeferrals = DesktopFileIssue.Carry(next.ChildDeferrals, ChildResultsJson.GetOrDefault(context)) };
        NextCodingStateJson.Set(context, DesktopCodingPolicy.Serialize(next));
        DesktopSettleEvents.RecordRound(context, DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.SelfReview, current.SelfReviewLoop, next.SelfReviewLoop);
        DesktopRefusalEvents.Record(context, next.RefusalEvents);
        DesktopSettleEvents.Record(context, DesktopCodingPolicy.WorkflowId, current.Settle, next.Settle);
        DesktopFileIssue.Record(context, DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.FileIssue, current.Filing, next.Filing);
        StageChanged(context, current.Stage, next);
    }

    internal static void StageChanged(ActivityExecutionContext context, string from, DesktopCodingState next)
    {
        if (!next.IsTerminal && !string.Equals(next.Stage, from, StringComparison.Ordinal))
            DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: next.Stage, fromStage: from, toStage: next.Stage);
    }
}

/// <summary>Applies the answer to the needs_debug wait (retry with the root cause, or abort) or its expiry.</summary>
[Activity("Tamma.BrainCell", "Apply Coding Answer", "Apply the answer to a needs_debug wait to the Desktop coding state")]
public class DesktopCodingApplyHumanResponseActivity : CodeActivity
{
    [Input] public Input<string> CodingStateJson { get; set; } = new(string.Empty);
    [Input] public Input<bool> TimedOut { get; set; } = new(false);
    [Input] public Input<string?> Choice { get; set; } = new((string?)null);
    [Input] public Input<string?> Answer { get; set; } = new((string?)null);
    [Output] public Output<string> NextCodingStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopCodingApplyHumanResponseActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopRefusalEvents.WithClientSupport(context, DesktopCodingPolicy.Deserialize(CodingStateJson.Get(context))) with { RunMark = DesktopFileIssue.RunMarkOf(context) };
        var timedOut = TimedOut.GetOrDefault(context);
        var by = DesktopAuthors.Of(context);
        var next = DesktopCodingPolicy.ApplyHumanResponse(
            current, timedOut, Choice.GetOrDefault(context), Answer.GetOrDefault(context), by,
            keepCounters: AutomaticAnswers.KeepsCounters(context));
        AutomaticAnswers.RecordHumanAnswerForTempRetry(
            context, current.Stage, current.PendingWait?.OriginalReasonCode, timedOut, by,
            resolvedToWork: !next.IsTerminal && next.PendingWait is null);
        NextCodingStateJson.Set(context, DesktopCodingPolicy.Serialize(next));
        DesktopRefusalEvents.Record(context, next.RefusalEvents);
        DesktopSettleEvents.Record(context, DesktopCodingPolicy.WorkflowId, current.Settle, next.Settle);
        DesktopFileIssue.Record(context, DesktopCodingPolicy.WorkflowId, DesktopCodingPolicy.FileIssue, current.Filing, next.Filing);
        DesktopCodingAdvanceActivity.StageChanged(context, current.Stage, next);
    }
}

/// <summary>Writes the terminal directive (with the coding result on complete) and records run.finished.</summary>
[Activity("Tamma.BrainCell", "Finish Desktop Coding", "Write the terminal mailbox directive and record run.finished")]
public class DesktopCodingFinishActivity : CodeActivity
{
    [Input] public Input<string> CodingStateJson { get; set; } = new(string.Empty);

    [JsonConstructor]
    public DesktopCodingFinishActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var final = DesktopCodingPolicy.Deserialize(CodingStateJson.Get(context));
        var directive = DesktopCodingPolicy.TerminalDirective(final);
        if (final.Stage == DesktopCodingPolicy.Complete)
            directive = DesktopFileIssue.Finish(context, DesktopCodingPolicy.WorkflowId, directive, final.Filing, final.ChildDeferrals, runDone: true);
        var outcome = DesktopCodingPolicy.RunOutcomeOf(final);

        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(directive);
        context.WorkflowExecutionContext.Output[DesktopStepMailbox.OutcomeOutput] = DesktopCodingPolicy.ChildOutcomeOf(final);

        // A run done with a deferral says so (known_issue | tech_debt), not plain success.
        DesktopEventLedger.Append(context, DesktopRunEventKinds.RunFinished,
            stageId: directive.StageId, outcome: outcome, reasonCode: directive.ReasonCode ?? final.DeferredAs);
    }
}
