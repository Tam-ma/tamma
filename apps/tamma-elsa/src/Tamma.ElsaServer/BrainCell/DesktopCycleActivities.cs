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

/// <summary>
/// Initializes <see cref="DesktopCycleState"/> from the workflow's <c>issueJson</c> input
/// and records the <c>run.started</c> and initial <c>stage.changed</c> events.
/// Fully JSON-serializable so Desktop workflows can be seeded into Postgres and edited in Elsa Studio.
/// </summary>
[Activity(
    "Tamma.BrainCell",
    "Init Desktop Cycle",
    "Initialize Desktop cycle state from the issue context and record run.started")]
public class DesktopCycleInitActivity : CodeActivity
{
    [Input(Description = "True for desktop-subtask child workflows, false for root desktop-issue-cycle")]
    public Input<bool> IsChild { get; set; } = new(false);

    [Input(Description = "Timeout in seconds for paused decision/approval waits; -1 (default) waits until answered (editable in Studio)")]
    public Input<int> DefaultHumanWaitTimeoutSeconds { get; set; } =
        new(WaitForHumanResponseActivity.NoTimeout);

    [Input(Description = "Runaway guard: review rounds before the loop stops even while each round makes progress (default 10). A last resort, not the normal stop.")]
    public Input<int> MaxReviewRounds { get; set; } = new(DesktopReviewProgress.DefaultMaxRounds);

    [Input(Description = "Protocol v1 step budget: receipts before the run halts (default 40, at most 500)")]
    public Input<int> MaxSteps { get; set; } = new(DesktopCyclePolicy.MaxSteps);

    [Input(Description = "Children a fan-out label asks for (default 2, 2..8)")]
    public Input<int> FanOutDefaultWidth { get; set; } = new(DesktopCyclePolicy.DefaultFanOutWidth);

    [Input(Description = "JSON array of issue labels that ask for fan-out; fanout:N always asks for N")]
    public Input<string> FanOutLabelsJson { get; set; } = new(DesktopFlowSettings.DefaultFanOutLabelsJson);

    [Input(Description = "JSON object: retry budget per stage (0..10); a stage not listed keeps the built-in budget")]
    public Input<string> StageRetriesJson { get; set; } = new(DesktopFlowSettings.DefaultStageRetriesJson);

    [Output(Description = "Serialized DesktopCycleState JSON")]
    public Output<string> CycleStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopCycleInitActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var issueJson = context.GetWorkflowInput<string>(DesktopStepMailbox.InputIssueJson);
        var protocolVersion = context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputProtocolVersion, out var pv)
            ? pv
            : BrainCellWire.ProtocolVersion;
        var acceptanceSupported = context.TryGetWorkflowInput<bool>(DesktopStepMailbox.InputAcceptanceSupported, out var acceptance)
                                  && acceptance;
        var isChild = IsChild.GetOrDefault(context);
        var timeoutSeconds = DefaultHumanWaitTimeoutSeconds.GetOrDefault(context);

        var initial = DesktopCyclePolicy.Initial(issueJson, isChild, timeoutSeconds, protocolVersion, acceptanceSupported,
            MaxReviewRounds.GetOrDefault(context), DesktopFileIssue.IsSupported(context),
            stepBudget: MaxSteps.GetOrDefault(context),
            fanOutDefaultWidth: FanOutDefaultWidth.GetOrDefault(context),
            fanOutLabels: DesktopFlowSettings.ReadLabels(FanOutLabelsJson.GetOrDefault(context), nameof(FanOutLabelsJson)),
            stageRetries: DesktopFlowSettings.ReadBudgets(StageRetriesJson.GetOrDefault(context), nameof(StageRetriesJson)),
            approvalChanges: ApprovalChanges.IsSupported(context),
            keepCountsOnAutoRetry: AutomaticAnswers.KeepCountsOnAutoRetry(context));
        CycleStateJson.Set(context, DesktopCyclePolicy.Serialize(initial));

        RunContextRules.RecordStart(context, initial.Stage);
        if (!isChild) DesktopFileIssue.RecordFollowUpStart(context, DesktopCyclePolicy.RootWorkflowId);

        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.StageChanged,
            stageId: initial.Stage,
            toStage: initial.Stage);
    }
}

/// <summary>
/// Inspects <see cref="DesktopCycleState"/> and branches the Flowchart to execute the next step,
/// pause on <see cref="WaitForHumanResponseActivity"/>, or finish the cycle.
/// </summary>
[Activity(
    "Tamma.BrainCell",
    "Prepare Desktop Step",
    "Resolve the next Desktop step, pending decision wait, or terminal state")]
[FlowNode(OutcomeExecuteStep, OutcomeAwaitHuman, OutcomeTerminal)]
public class DesktopCyclePrepareStepActivity : Activity
{
    public const string OutcomeExecuteStep = "ExecuteStep";
    public const string OutcomeAwaitHuman = "AwaitHuman";
    public const string OutcomeTerminal = "Terminal";

    [Input(Description = "Serialized DesktopCycleState JSON")]
    public Input<string> CycleStateJson { get; set; } = new(string.Empty);

    [Output(Description = "Current stage id")]
    public Output<string> StageId { get; set; } = default!;

    [Output(Description = "Wire InternalStep JSON (execute mode)")]
    public Output<string?> StepJson { get; set; } = default!;

    [Output(Description = "Fan-out child requests JSON (fan-out mode)")]
    public Output<string?> FanOutJson { get; set; } = default!;

    [Output(Description = "Pending wait identifier (await_human mode)")]
    public Output<string?> WaitId { get; set; } = default!;

    [Output(Description = "Pending wait kind (question | plan_decision | action_approval | escalation)")]
    public Output<string?> WaitKind { get; set; } = default!;

    [Output(Description = "Optional machine-readable reason code for the pending wait")]
    public Output<string?> WaitReasonCode { get; set; } = default!;

    [Output(Description = "Prompt text for the pending wait")]
    public Output<string?> WaitQuestion { get; set; } = default!;

    [Output(Description = "JSON array of choice objects ([{\"id\":\"...\",\"label\":\"...\"}]) for the pending wait")]
    public Output<string?> WaitOptionsJson { get; set; } = default!;

    [Output(Description = "Optional action key for the pending wait")]
    public Output<string?> WaitActionKey { get; set; } = default!;

    [Output(Description = "Timeout in seconds for the pending wait")]
    public Output<int> WaitTimeoutSeconds { get; set; } = default!;

    [JsonConstructor]
    public DesktopCyclePrepareStepActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var state = DesktopCyclePolicy.Deserialize(CycleStateJson.Get(context));
        StageId.Set(context, state.Stage);
        StageOutputs.ClearStepRequestsActionOutcome(context);
        AutomaticAnswers.SetOnWait(context, state.PendingWait);
        WaitPurposes.SetOnWait(context, state.PendingWait?.Purpose);
        DesktopAssumptions.SetOnWait(context, state.PendingWait is { } open && DesktopCyclePolicy.ShowsAssumptions(state.Stage, open.Kind)
            ? DesktopCyclePolicy.ParseIssue(state.IssueJson).Assumptions : null);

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
            WaitActionKey.Set(context, wait.ActionKey);
            WaitTimeoutSeconds.Set(context, wait.TimeoutSeconds);
            await context.CompleteActivityWithOutcomesAsync(OutcomeAwaitHuman);
            return;
        }

        var stepJson = DesktopCyclePolicy.StepJsonFor(state);
        StepJson.Set(context, stepJson);
        FanOutJson.Set(context, DesktopCyclePolicy.FanOutJsonFor(state));
        if (!string.IsNullOrWhiteSpace(stepJson))
            StageOutputs.SetStepRequestsActionOutcome(context, state.Stage, DesktopCyclePolicy.OutputsOf(state.Stage));
        await context.CompleteActivityWithOutcomesAsync(OutcomeExecuteStep);
    }
}

/// <summary>
/// Advances <see cref="DesktopCycleState"/> after a step receipt arrives from
/// <see cref="WaitForDesktopStepActivity"/> and emits <c>stage.changed</c> on stage transitions.
/// </summary>
[Activity(
    "Tamma.BrainCell",
    "Advance Desktop Cycle",
    "Apply a step receipt outcome (done, needs_approval, denied, revise, fail, blocked) to Desktop cycle state")]
public class DesktopCycleAdvanceActivity : CodeActivity
{
    [Input(Description = "Serialized DesktopCycleState JSON")]
    public Input<string> CycleStateJson { get; set; } = new(string.Empty);

    [Input(Description = "Outcome routed by WaitForDesktopStepActivity")]
    public Input<string> Outcome { get; set; } = new(string.Empty);

    [Input(Description = "Raw wire receipt JSON delivered on resume")]
    public Input<string?> ReceiptJson { get; set; } = new((string?)null);

    [Input(Description = "JSON array of DesktopChildResult delivered at fan-in (null for a plain step)")]
    public Input<string?> ChildResultsJson { get; set; } = new((string?)null);

    [Output(Description = "Updated serialized DesktopCycleState JSON")]
    public Output<string> NextCycleStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopCycleAdvanceActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopCyclePolicy.Deserialize(CycleStateJson.Get(context)) with { RunMark = DesktopFileIssue.RunMarkOf(context) };
        var outcome = Outcome.GetOrDefault(context) ?? string.Empty;
        var receipt = ReceiptJson.GetOrDefault(context);
        var lastingError = AutomaticAnswers.ConsumeLastingErrorReason(context);
        var abortedByPerson = AutomaticAnswers.ConsumeStepAbortedByPerson(context);
        var retryAutoRoundUsed = DesktopStepRetryState.HasUsedTempRetryAutoRound(context, current.Stage);
        var acceptedChecksAbsent = DesktopChecksAbsent.ConsumeAccepted(context);

        var next = DesktopCyclePolicy.Advance(current, outcome, receipt, ChildResultsJson.GetOrDefault(context), lastingError, abortedByPerson, retryAutoRoundUsed, acceptedChecksAbsent);
        AutomaticAnswers.RecordStepResultForTempRetry(
            context, current.Stage, outcome,
            accepted: next.PendingWait is null
                && !next.IsRevision
                && (next.Stage == DesktopCyclePolicy.Complete
                    || (!next.IsTerminal
                        && !string.Equals(next.Stage, current.Stage, StringComparison.Ordinal)
                        && !(current.Stage == DesktopCyclePolicy.Sync && next.Stage == DesktopCyclePolicy.Verify))));
        next = next with { ChildDeferrals = DesktopFileIssue.Carry(next.ChildDeferrals, ChildResultsJson.GetOrDefault(context)) };
        NextCycleStateJson.Set(context, DesktopCyclePolicy.Serialize(next));
        DesktopSettleEvents.RecordRound(context, DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.Review, current.ReviewLoop, next.ReviewLoop);
        DesktopSettleEvents.Record(context, DesktopCyclePolicy.RootWorkflowId, current.Settle, next.Settle);
        DesktopFileIssue.Record(context, DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.FileIssue, current.Filing, next.Filing);

        // The client cannot report acceptance, so the cell skipped accept: say so in the run's events.
        if (DesktopCyclePolicy.SkippedAcceptance(current, next))
        {
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.AcceptanceNotJudged,
                stageId: DesktopCyclePolicy.Accept,
                fromStage: current.Stage,
                toStage: next.Stage,
                reasonCode: DesktopCyclePolicy.AcceptanceNotJudgedReason);
        }

        if (!next.IsTerminal && !string.Equals(next.Stage, current.Stage, StringComparison.Ordinal))
        {
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.StageChanged,
                stageId: next.Stage,
                fromStage: current.Stage,
                toStage: next.Stage);
        }
    }
}

/// <summary>
/// Applies the decision answer (from <see cref="WaitForHumanResponseActivity"/>) or expiry
/// to <see cref="DesktopCycleState"/> and emits <c>stage.changed</c> on stage transitions.
/// </summary>
[Activity(
    "Tamma.BrainCell",
    "Apply Human Response",
    "Apply a decision/approval response (or wait expiry) to Desktop cycle state")]
public class DesktopCycleApplyHumanResponseActivity : CodeActivity
{
    [Input(Description = "Serialized DesktopCycleState JSON")]
    public Input<string> CycleStateJson { get; set; } = new(string.Empty);

    [Input(Description = "True if the wait timed out without a response")]
    public Input<bool> TimedOut { get; set; } = new(false);

    [Input(Description = "Selected option id")]
    public Input<string?> Choice { get; set; } = new((string?)null);

    [Input(Description = "Optional answer or guidance")]
    public Input<string?> Answer { get; set; } = new((string?)null);

    [Output(Description = "Updated serialized DesktopCycleState JSON")]
    public Output<string> NextCycleStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopCycleApplyHumanResponseActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopCyclePolicy.Deserialize(CycleStateJson.Get(context)) with { RunMark = DesktopFileIssue.RunMarkOf(context) };
        var timedOut = TimedOut.GetOrDefault(context);
        var choice = Choice.GetOrDefault(context);
        var answer = Answer.GetOrDefault(context);

        var by = DesktopAuthors.Of(context);
        var next = DesktopCyclePolicy.ApplyHumanResponse(current, timedOut, choice, answer, by);
        AutomaticAnswers.RecordHumanAnswerForTempRetry(
            context, current.Stage, current.PendingWait?.OriginalReasonCode, timedOut, by,
            resolvedToWork: !next.IsTerminal && next.PendingWait is null);
        NextCycleStateJson.Set(context, DesktopCyclePolicy.Serialize(next));
        DesktopSettleEvents.Record(context, DesktopCyclePolicy.RootWorkflowId, current.Settle, next.Settle);
        DesktopFileIssue.Record(context, DesktopCyclePolicy.RootWorkflowId, DesktopCyclePolicy.FileIssue, current.Filing, next.Filing);

        // A deferral that skipped accept (the client cannot judge it) says so, like a passed review.
        if (DesktopCyclePolicy.SkippedAcceptance(current, next))
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.AcceptanceNotJudged,
                stageId: DesktopCyclePolicy.Accept,
                fromStage: current.Stage,
                toStage: next.Stage,
                reasonCode: DesktopCyclePolicy.AcceptanceNotJudgedReason);

        if (!next.IsTerminal && !string.Equals(next.Stage, current.Stage, StringComparison.Ordinal))
        {
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.StageChanged,
                stageId: next.Stage,
                fromStage: current.Stage,
                toStage: next.Stage);
        }
    }
}

/// <summary>
/// Writes the terminal directive into <see cref="DesktopStepMailbox"/>, sets the workflow's
/// <c>brainOutcome</c> output, and records the <c>run.finished</c> event.
/// </summary>
[Activity(
    "Tamma.BrainCell",
    "Finish Desktop Cycle",
    "Write the terminal mailbox directive and record run.finished")]
public class DesktopCycleFinishActivity : CodeActivity
{
    [Input(Description = "Final serialized DesktopCycleState JSON")]
    public Input<string> CycleStateJson { get; set; } = new(string.Empty);

    [JsonConstructor]
    public DesktopCycleFinishActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var final = DesktopCyclePolicy.Deserialize(CycleStateJson.Get(context));
        var directive = DesktopCyclePolicy.TerminalDirective(final);
        // Follow-ups only once delivered: a run that ends not delivered reports its deferrals, schedules nothing.
        if (final.Stage is DesktopCyclePolicy.Complete or DesktopCyclePolicy.NotDelivered)
            directive = DesktopFileIssue.Finish(context, DesktopCyclePolicy.RootWorkflowId, directive, final.Filing, final.ChildDeferrals,
                runDone: final.Stage == DesktopCyclePolicy.Complete);
        var childOutcome = DesktopCyclePolicy.ChildOutcomeOf(final);
        var runOutcome = DesktopCyclePolicy.RunOutcomeOf(final);

        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] =
            DesktopStepMailbox.Serialize(directive);
        context.WorkflowExecutionContext.Output[DesktopStepMailbox.OutcomeOutput] = childOutcome;

        DesktopEventLedger.Append(
            context,
            DesktopRunEventKinds.RunFinished,
            stageId: directive.StageId,
            outcome: runOutcome,
            // A run done with deferred review findings says so (known_issue | tech_debt).
            reasonCode: directive.ReasonCode ?? final.DeferredAs,
            acceptance: final.IsChild ? null : final.Acceptance);
    }
}
