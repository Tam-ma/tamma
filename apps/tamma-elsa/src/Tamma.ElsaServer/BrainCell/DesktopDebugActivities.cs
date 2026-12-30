using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Initializes <see cref="DesktopDebugState"/> and records run.started (and run.context_bound).</summary>
[Activity("Tamma.BrainCell", "Init Desktop Debug", "Initialize the Desktop debug state and record run.started")]
public class DesktopDebugInitActivity : CodeActivity
{
    [Input(Description = "Reproduction attempts before the user is asked for more information or to go on without one (default 2)")]
    public Input<int> MaxReproAttempts { get; set; } = new(DesktopDebugPolicy.DefaultMaxReproAttempts);

    [Input(Description = "Hypothesis rounds before the user is asked (default 4)")]
    public Input<int> MaxRounds { get; set; } = new(DesktopDebugPolicy.DefaultMaxRounds);

    [Input(Description = "Times verify may send the fix back before the cause is looked at again (default 3). A review that sends back a progressing fix does not count.")]
    public Input<int> MaxFixRounds { get; set; } = new(DesktopDebugPolicy.DefaultMaxFixRounds);

    [Input(Description = "Runaway guard: fix review rounds before the loop settles even while each round makes progress (default 10). A last resort, not the normal stop.")]
    public Input<int> MaxReviewRounds { get; set; } = new(DesktopReviewProgress.DefaultMaxRounds);

    [Input(Description = "Instrumentation rounds when the gathered evidence is thin (default 2; 0 = never instrument)")]
    public Input<int> MaxInstrumentRounds { get; set; } = new(DesktopDebugPolicy.DefaultMaxInstrumentRounds);

    [Input(Description = "Seconds a wait stays open before the run halts with wait_expired (default 86400)")]
    public Input<int> WaitTimeoutSeconds { get; set; } = new(DesktopDebugPolicy.DefaultWaitTimeoutSeconds);

    [Input(Description = "Clarify rounds at intake before gathering starts anyway (default 2, at most 10)")]
    public Input<int> MaxIntakeRounds { get; set; } = new(DesktopDebugPolicy.MaxIntakeRounds);

    [Input(Description = "Retries per stage before the run asks the person (default 2, at most 10)")]
    public Input<int> MaxRetries { get; set; } = new(DesktopDebugPolicy.MaxRetries);

    [Output(Description = "Serialized DesktopDebugState JSON")]
    public Output<string> DebugStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopDebugInitActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var protocolVersion = context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputProtocolVersion, out var pv)
            ? pv
            : BrainCellProtocolVersion.V2;
        var settleChoices = context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropSettleChoices, out var sc)
            && DesktopStepMailbox.ExtractString(sc) == "true";
        var markedAnswers = context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropMarkedAnswers, out var ma)
            && DesktopStepMailbox.ExtractString(ma) == "true";
        var initial = DesktopDebugPolicy.Initial(
            MaxReproAttempts.GetOrDefault(context), MaxRounds.GetOrDefault(context), MaxFixRounds.GetOrDefault(context),
            WaitTimeoutSeconds.GetOrDefault(context), MaxInstrumentRounds.GetOrDefault(context), MaxReviewRounds.GetOrDefault(context),
            DesktopFileIssue.IsSupported(context), protocolVersion,
            MaxIntakeRounds.GetOrDefault(context), MaxRetries.GetOrDefault(context),
            DesktopAssumptions.OfIssue(context)?.Assumptions, DesktopAssumptions.OfIssue(context)?.OriginalRequest,
            context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputMeasuredFailure, out var failure) ? failure : null,
            ApprovalChanges.IsSupported(context),
            keepCountsOnAutoRetry: AutomaticAnswers.KeepCountsOnAutoRetry(context),
            settleChoices: settleChoices,
            markedAnswers: markedAnswers,
            commitSentBack: DesktopAssumptions.OfIssue(context)?.CommitSentBack == true,
            personSaid: DesktopAssumptions.OfIssue(context)?.PersonSaid);
        DebugStateJson.Set(context, DesktopDebugPolicy.Serialize(initial));
        RunContextRules.RecordStart(context, initial.Stage);
        DesktopFileIssue.RecordFollowUpStart(context, DesktopDebugPolicy.WorkflowId);
        DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: initial.Stage, toStage: initial.Stage);
    }
}

/// <summary>Branches the debug Flowchart: hand out a step, pause for the user, or finish.</summary>
[Activity("Tamma.BrainCell", "Prepare Desktop Debug Step", "Resolve the next debug step, pending wait, or terminal state")]
[FlowNode(OutcomeExecuteStep, OutcomeAwaitHuman, OutcomeTerminal)]
public class DesktopDebugPrepareStepActivity : Activity
{
    public const string OutcomeExecuteStep = DesktopCyclePrepareStepActivity.OutcomeExecuteStep;
    public const string OutcomeAwaitHuman = DesktopCyclePrepareStepActivity.OutcomeAwaitHuman;
    public const string OutcomeTerminal = DesktopCyclePrepareStepActivity.OutcomeTerminal;

    [Input(Description = "Serialized DesktopDebugState JSON")]
    public Input<string> DebugStateJson { get; set; } = new(string.Empty);

    [Output] public Output<string> StageId { get; set; } = default!;
    [Output] public Output<string?> StepJson { get; set; } = default!;
    [Output] public Output<string?> WaitId { get; set; } = default!;
    [Output] public Output<string?> WaitKind { get; set; } = default!;
    [Output] public Output<string?> WaitReasonCode { get; set; } = default!;
    [Output] public Output<string?> WaitQuestion { get; set; } = default!;
    [Output] public Output<string?> WaitOptionsJson { get; set; } = default!;
    [Output] public Output<string?> WaitQuestionsJson { get; set; } = default!;
    [Output] public Output<int> WaitTimeoutSeconds { get; set; } = default!;
    [Output] public Output<string?> WaitActionKey { get; set; } = default!;

    [JsonConstructor]
    public DesktopDebugPrepareStepActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var state = DesktopDebugPolicy.Deserialize(DebugStateJson.Get(context));
        StageId.Set(context, state.Stage);
        StageOutputs.ClearStepRequestsActionOutcome(context);
        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.RoundProperty] = state.Rounds;
        AutomaticAnswers.SetOnWait(context, state.PendingWait);
        WaitPurposes.SetOnWait(context, state.PendingWait?.Purpose);

        if (state.IsTerminal)
        {
            StepJson.Set(context, (string?)null);
            await context.CompleteActivityWithOutcomesAsync(OutcomeTerminal);
            return;
        }

        if (state.PendingWait is { } wait)
        {
            StepJson.Set(context, (string?)null);
            WaitId.Set(context, wait.WaitId);
            WaitKind.Set(context, wait.Kind);
            WaitReasonCode.Set(context, wait.ReasonCode);
            WaitQuestion.Set(context, wait.Question);
            WaitOptionsJson.Set(context, JsonSerializer.Serialize(wait.Options, DesktopStepMailbox.Json));
            WaitQuestionsJson.Set(context, wait.Questions is { Count: > 0 } q ? JsonSerializer.Serialize(q, DesktopStepMailbox.Json) : null);
            WaitTimeoutSeconds.Set(context, wait.TimeoutSeconds);
            WaitActionKey.Set(context, wait.ActionKey);
            await context.CompleteActivityWithOutcomesAsync(OutcomeAwaitHuman);
            return;
        }

        var stepJson = DesktopDebugPolicy.StepJsonFor(state);
        StepJson.Set(context, stepJson);
        if (!string.IsNullOrWhiteSpace(stepJson))
            StageOutputs.SetStepRequestsActionOutcome(context, state.Stage, DesktopDebugPolicy.OutputsOf(state.Stage));
        await context.CompleteActivityWithOutcomesAsync(OutcomeExecuteStep);
    }
}

/// <summary>Applies a step receipt to <see cref="DesktopDebugState"/>.</summary>
[Activity("Tamma.BrainCell", "Advance Desktop Debug", "Apply a step receipt to the Desktop debug state")]
public class DesktopDebugAdvanceActivity : CodeActivity
{
    [Input] public Input<string> DebugStateJson { get; set; } = new(string.Empty);
    [Input] public Input<string> Outcome { get; set; } = new(string.Empty);
    [Input] public Input<string?> ReceiptJson { get; set; } = new((string?)null);
    [Output] public Output<string> NextDebugStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopDebugAdvanceActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopDebugPolicy.Deserialize(DebugStateJson.Get(context)) with { RunMark = DesktopFileIssue.RunMarkOf(context) };
        var lastingError = AutomaticAnswers.ConsumeLastingErrorReason(context);
        var abortedByPerson = AutomaticAnswers.ConsumeStepAbortedByPerson(context);
        var retryAutoRoundUsed = DesktopStepRetryState.HasUsedTempRetryAutoRound(context, current.Stage);
        var outcome = Outcome.GetOrDefault(context) ?? string.Empty;
        var next = DesktopDebugPolicy.Advance(current, outcome, ReceiptJson.GetOrDefault(context), lastingError, abortedByPerson, retryAutoRoundUsed);
        AutomaticAnswers.RecordStepResultForTempRetry(
            context, current.Stage, outcome,
            accepted: next.PendingWait is null
                && (next.Stage == DesktopDebugPolicy.Complete
                    || (!next.IsTerminal
                        && !string.Equals(next.Stage, current.Stage, StringComparison.Ordinal)
                        && !next.RootCauseRejected
                        && next.Rejection.Count == 0
                        && !DesktopReviewSettle.IsSettleStage(next.Stage))));
        NextDebugStateJson.Set(context, DesktopDebugPolicy.Serialize(next));
        DesktopSettleEvents.RecordRound(context, DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.Review, current.ReviewLoop, next.ReviewLoop);
        DesktopSettleEvents.Record(context, DesktopDebugPolicy.WorkflowId, current.Settle, next.Settle);
        DesktopFileIssue.Record(context, DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.FileIssue, current.Filing, next.Filing);
        StageChanged(context, current.Stage, next);
    }

    internal static void StageChanged(ActivityExecutionContext context, string from, DesktopDebugState next)
    {
        if (!next.IsTerminal && !string.Equals(next.Stage, from, StringComparison.Ordinal))
            DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: next.Stage, fromStage: from, toStage: next.Stage);
    }
}

/// <summary>Applies the user's choice (answer | proceed | more_info | no_repro | escalate) or the wait's expiry.</summary>
[Activity("Tamma.BrainCell", "Apply Debug Answer", "Apply the user's choice to the Desktop debug state")]
public class DesktopDebugApplyHumanResponseActivity : CodeActivity
{
    [Input] public Input<string> DebugStateJson { get; set; } = new(string.Empty);
    [Input] public Input<bool> TimedOut { get; set; } = new(false);
    [Input] public Input<string?> Choice { get; set; } = new((string?)null);
    [Input(Description = "Optional answer text: the person's direction at a stuck fix-review loop")]
    public Input<string?> Answer { get; set; } = new((string?)null);
    [Output] public Output<string> NextDebugStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopDebugApplyHumanResponseActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopDebugPolicy.Deserialize(DebugStateJson.Get(context)) with { RunMark = DesktopFileIssue.RunMarkOf(context) };
        var timedOut = TimedOut.GetOrDefault(context);
        var by = DesktopAuthors.Of(context);
        var next = DesktopDebugPolicy.ApplyHumanResponse(
            current, timedOut, Choice.GetOrDefault(context), Answer.GetOrDefault(context), by,
            keepCounters: AutomaticAnswers.KeepsCounters(context));
        AutomaticAnswers.RecordHumanAnswerForTempRetry(
            context, current.Stage, current.PendingWait?.OriginalReasonCode, timedOut, by,
            resolvedToWork: !next.IsTerminal && next.PendingWait is null);
        NextDebugStateJson.Set(context, DesktopDebugPolicy.Serialize(next));
        DesktopSettleEvents.Record(context, DesktopDebugPolicy.WorkflowId, current.Settle, next.Settle);
        DesktopFileIssue.Record(context, DesktopDebugPolicy.WorkflowId, DesktopDebugPolicy.FileIssue, current.Filing, next.Filing);
        DesktopDebugAdvanceActivity.StageChanged(context, current.Stage, next);
    }
}

/// <summary>Writes the terminal directive and records run.finished.</summary>
[Activity("Tamma.BrainCell", "Finish Desktop Debug", "Write the terminal mailbox directive and record run.finished")]
public class DesktopDebugFinishActivity : CodeActivity
{
    [Input] public Input<string> DebugStateJson { get; set; } = new(string.Empty);

    [JsonConstructor]
    public DesktopDebugFinishActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var final = DesktopDebugPolicy.Deserialize(DebugStateJson.Get(context));
        var directive = DesktopDebugPolicy.TerminalDirective(final);
        if (final.Stage == DesktopDebugPolicy.Complete)
            directive = DesktopFileIssue.Finish(context, DesktopDebugPolicy.WorkflowId, directive, final.Filing,
                Array.Empty<DeferralResult>(), runDone: true);
        var outcome = DesktopDebugPolicy.RunOutcomeOf(final);

        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(directive);
        context.WorkflowExecutionContext.Output[DesktopStepMailbox.OutcomeOutput] = outcome;

        DesktopEventLedger.Append(context, DesktopRunEventKinds.RunFinished,
            // A fix done with deferred review findings says so (known_issue | tech_debt).
            stageId: directive.StageId, outcome: outcome, reasonCode: directive.ReasonCode ?? final.DeferredAs);
    }
}
