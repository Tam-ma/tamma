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

/// <summary>Initializes <see cref="DesktopTriageState"/> from the workflow's <c>issueJson</c> input.</summary>
[Activity("Tamma.BrainCell", "Init Desktop Triage", "Initialize Desktop triage state from the issue context and record run.started")]
public class DesktopTriageInitActivity : CodeActivity
{
    [Input(Description = "Protocol v1 step budget: receipts before the run halts (default 30, at most 500)")]
    public Input<int> MaxSteps { get; set; } = new(DesktopTriagePolicy.MaxSteps);

    [Input(Description = "Review rounds for the decision draft and the split before triage moves on (default 2, at most 10)")]
    public Input<int> MaxReviewRounds { get; set; } = new(DesktopTriagePolicy.MaxReviewRounds);

    [Input(Description = "Retries per stage before triage asks the person (default 2, at most 10)")]
    public Input<int> MaxRetries { get; set; } = new(DesktopTriagePolicy.MaxRetries);

    [Output(Description = "Serialized DesktopTriageState JSON")]
    public Output<string> TriageStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopTriageInitActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var issueJson = context.GetWorkflowInput<string>(DesktopStepMailbox.InputIssueJson);
        var protocolVersion = context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputProtocolVersion, out var pv)
            ? pv
            : BrainCellWire.ProtocolVersion;

        var initial = DesktopTriagePolicy.Initial(issueJson, protocolVersion,
            MaxSteps.GetOrDefault(context), MaxReviewRounds.GetOrDefault(context), MaxRetries.GetOrDefault(context),
            keepCountsOnAutoRetry: AutomaticAnswers.KeepCountsOnAutoRetry(context));
        TriageStateJson.Set(context, DesktopTriagePolicy.Serialize(initial));

        RunContextRules.RecordStart(context, initial.Stage);
        if (!initial.IsTerminal)
            DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: initial.Stage, toStage: initial.Stage);
    }
}

/// <summary>Branches the triage Flowchart: hand out a step, pause for the user, or finish.</summary>
[Activity("Tamma.BrainCell", "Prepare Desktop Triage Step", "Resolve the next Desktop triage step, pending question wait, or terminal state")]
[FlowNode(OutcomeExecuteStep, OutcomeAwaitHuman, OutcomeTerminal)]
public class DesktopTriagePrepareStepActivity : Activity
{
    public const string OutcomeExecuteStep = DesktopCyclePrepareStepActivity.OutcomeExecuteStep;
    public const string OutcomeAwaitHuman = DesktopCyclePrepareStepActivity.OutcomeAwaitHuman;
    public const string OutcomeTerminal = DesktopCyclePrepareStepActivity.OutcomeTerminal;

    [Input(Description = "Serialized DesktopTriageState JSON")]
    public Input<string> TriageStateJson { get; set; } = new(string.Empty);

    [Output] public Output<string> StageId { get; set; } = default!;
    [Output] public Output<string?> StepJson { get; set; } = default!;
    [Output] public Output<string?> WaitId { get; set; } = default!;
    [Output] public Output<string?> WaitKind { get; set; } = default!;
    [Output] public Output<string?> WaitReasonCode { get; set; } = default!;
    [Output] public Output<string?> WaitQuestion { get; set; } = default!;
    [Output] public Output<string?> WaitOptionsJson { get; set; } = default!;
    [Output] public Output<int> WaitTimeoutSeconds { get; set; } = default!;

    [JsonConstructor]
    public DesktopTriagePrepareStepActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var state = DesktopTriagePolicy.Deserialize(TriageStateJson.Get(context));
        StageId.Set(context, state.Stage);
        StageOutputs.ClearStepRequestsActionOutcome(context);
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
            WaitTimeoutSeconds.Set(context, wait.TimeoutSeconds);
            await context.CompleteActivityWithOutcomesAsync(OutcomeAwaitHuman);
            return;
        }

        var stepJson = DesktopTriagePolicy.StepJsonFor(state);
        StepJson.Set(context, stepJson);
        if (!string.IsNullOrWhiteSpace(stepJson))
            StageOutputs.SetStepRequestsActionOutcome(context, state.Stage, DesktopTriagePolicy.OutputsOf(state.Stage));
        await context.CompleteActivityWithOutcomesAsync(OutcomeExecuteStep);
    }
}

/// <summary>Applies a step receipt to <see cref="DesktopTriageState"/>.</summary>
[Activity("Tamma.BrainCell", "Advance Desktop Triage", "Apply a step receipt outcome to Desktop triage state")]
public class DesktopTriageAdvanceActivity : CodeActivity
{
    [Input] public Input<string> TriageStateJson { get; set; } = new(string.Empty);
    [Input] public Input<string> Outcome { get; set; } = new(string.Empty);
    [Input] public Input<string?> ReceiptJson { get; set; } = new((string?)null);
    [Output] public Output<string> NextTriageStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopTriageAdvanceActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopTriagePolicy.Deserialize(TriageStateJson.Get(context));
        var lastingError = AutomaticAnswers.ConsumeLastingErrorReason(context);
        var abortedByPerson = AutomaticAnswers.ConsumeStepAbortedByPerson(context);
        var retryAutoRoundUsed = DesktopStepRetryState.HasUsedTempRetryAutoRound(context, current.Stage);
        var outcome = Outcome.GetOrDefault(context) ?? string.Empty;
        var next = DesktopTriagePolicy.Advance(current, outcome, ReceiptJson.GetOrDefault(context), lastingError, abortedByPerson, retryAutoRoundUsed);
        AutomaticAnswers.RecordStepResultForTempRetry(
            context, current.Stage, outcome,
            accepted: next.PendingWait is null
                && string.Equals(next.ReasonCode, current.ReasonCode, StringComparison.Ordinal)
                && string.Equals(next.FallbackReason, current.FallbackReason, StringComparison.Ordinal)
                && next.ReviewRounds == current.ReviewRounds
                && next.SplitReviewRounds == current.SplitReviewRounds
                && (next.Stage == DesktopTriagePolicy.Complete
                    || (!next.IsTerminal && !string.Equals(next.Stage, current.Stage, StringComparison.Ordinal))));
        NextTriageStateJson.Set(context, DesktopTriagePolicy.Serialize(next));
        StageChanged(context, current.Stage, next);
    }

    internal static void StageChanged(ActivityExecutionContext context, string from, DesktopTriageState next)
    {
        if (!next.IsTerminal && !string.Equals(next.Stage, from, StringComparison.Ordinal))
            DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: next.Stage, fromStage: from, toStage: next.Stage);
    }
}

/// <summary>Applies the user's answer to the clarifying questions.</summary>
[Activity("Tamma.BrainCell", "Apply Triage Answer", "Apply the user's answer (answer | skip | needs-human) to Desktop triage state")]
public class DesktopTriageApplyHumanResponseActivity : CodeActivity
{
    [Input] public Input<string> TriageStateJson { get; set; } = new(string.Empty);
    [Input] public Input<bool> TimedOut { get; set; } = new(false);
    [Input] public Input<string?> Choice { get; set; } = new((string?)null);
    [Output] public Output<string> NextTriageStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopTriageApplyHumanResponseActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopTriagePolicy.Deserialize(TriageStateJson.Get(context));
        var timedOut = TimedOut.GetOrDefault(context);
        var by = DesktopAuthors.Of(context);
        var next = DesktopTriagePolicy.ApplyHumanResponse(current, timedOut, Choice.GetOrDefault(context), by);
        AutomaticAnswers.RecordHumanAnswerForTempRetry(
            context, current.Stage, current.PendingWait?.OriginalReasonCode, timedOut, by,
            resolvedToWork: !next.IsTerminal && next.PendingWait is null);
        NextTriageStateJson.Set(context, DesktopTriagePolicy.Serialize(next));
        DesktopTriageAdvanceActivity.StageChanged(context, current.Stage, next);
    }
}

/// <summary>Writes the terminal directive and records run.finished.</summary>
[Activity("Tamma.BrainCell", "Finish Desktop Triage", "Write the terminal mailbox directive and record run.finished")]
public class DesktopTriageFinishActivity : CodeActivity
{
    [Input] public Input<string> TriageStateJson { get; set; } = new(string.Empty);

    [JsonConstructor]
    public DesktopTriageFinishActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var final = DesktopTriagePolicy.Deserialize(TriageStateJson.Get(context));
        var directive = DesktopTriagePolicy.TerminalDirective(final);
        var outcome = DesktopTriagePolicy.RunOutcomeOf(final);

        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(directive);
        context.WorkflowExecutionContext.Output[DesktopStepMailbox.OutcomeOutput] = outcome;

        DesktopEventLedger.Append(context, DesktopRunEventKinds.RunFinished,
            stageId: directive.StageId, outcome: outcome, reasonCode: directive.ReasonCode);
    }
}
