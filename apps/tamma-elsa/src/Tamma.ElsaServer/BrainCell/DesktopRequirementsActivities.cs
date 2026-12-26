using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Initializes <see cref="DesktopRequirementsState"/> and records run.started (and run.context_bound).</summary>
[Activity("Tamma.BrainCell", "Init Desktop Requirements", "Initialize the Desktop requirements state and record run.started")]
public class DesktopRequirementsInitActivity : CodeActivity
{
    [Input(Description = "Most question rounds before the flow writes the requirements on stated assumptions (default 3)")]
    public Input<int> MaxRounds { get; set; } = new(DesktopRequirementsPolicy.DefaultMaxRounds);

    [Input(Description = "Seconds a question or approval wait stays open before the run halts with wait_expired (default 86400)")]
    public Input<int> WaitTimeoutSeconds { get; set; } = new(DesktopRequirementsPolicy.DefaultWaitTimeoutSeconds);

    [Input(Description = "Retries per stage before the run asks the person (default 2, at most 10)")]
    public Input<int> MaxRetries { get; set; } = new(DesktopRequirementsPolicy.MaxRetries);

    [Input(Description = "True: no limit on question rounds, and no assumptions before the person had their say; maxRounds is then not used (default false)")]
    public Input<bool> UntilAnswered { get; set; } = new(false);

    [Input(Description = "Most changes to the written requirements that need no person, 1 to 10 (default: maxRounds)")]
    public Input<int> MaxChangeRounds { get; set; } = new(0);

    [Output(Description = "Serialized DesktopRequirementsState JSON")]
    public Output<string> RequirementsStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopRequirementsInitActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var protocolVersion = context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputProtocolVersion, out var pv)
            ? pv
            : BrainCellProtocolVersion.V2;
        var initial = DesktopRequirementsPolicy.Initial(
            MaxRounds.GetOrDefault(context),
            WaitTimeoutSeconds.GetOrDefault(context),
            protocolVersion,
            MaxRetries.GetOrDefault(context),
            DesktopAssumptions.OfIssue(context)?.Assumptions,
            UntilAnswered.GetOrDefault(context),
            MaxChangeRounds.GetOrDefault(context),
            keepCountsOnAutoRetry: AutomaticAnswers.KeepCountsOnAutoRetry(context));
        RequirementsStateJson.Set(context, DesktopRequirementsPolicy.Serialize(initial));
        RunContextRules.RecordStart(context, initial.Stage);
        DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: initial.Stage, toStage: initial.Stage);
    }
}

/// <summary>Branches the requirements Flowchart: hand out a step, pause for the user, or finish.</summary>
[Activity("Tamma.BrainCell", "Prepare Desktop Requirements Step", "Resolve the next requirements step, pending wait, or terminal state")]
[FlowNode(OutcomeExecuteStep, OutcomeAwaitHuman, OutcomeTerminal)]
public class DesktopRequirementsPrepareStepActivity : Activity
{
    public const string OutcomeExecuteStep = DesktopCyclePrepareStepActivity.OutcomeExecuteStep;
    public const string OutcomeAwaitHuman = DesktopCyclePrepareStepActivity.OutcomeAwaitHuman;
    public const string OutcomeTerminal = DesktopCyclePrepareStepActivity.OutcomeTerminal;

    [Input(Description = "Serialized DesktopRequirementsState JSON")]
    public Input<string> RequirementsStateJson { get; set; } = new(string.Empty);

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
    [Output] public Output<bool?> WaitAssumed { get; set; } = default!;
    [Output] public Output<string?> WaitAssumptionReason { get; set; } = default!;

    [JsonConstructor]
    public DesktopRequirementsPrepareStepActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var state = DesktopRequirementsPolicy.Deserialize(RequirementsStateJson.Get(context));
        StageId.Set(context, state.Stage);
        StageOutputs.ClearStepRequestsActionOutcome(context);
        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.RoundProperty] = state.Rounds;
        AutomaticAnswers.SetOnWait(context, state.PendingWait);
        WaitPurposes.SetOnWait(context, state.PendingWait?.Purpose);
        DesktopAssumptions.SetOnWait(context, state.Stage == DesktopRequirementsPolicy.Approve && state.PendingWait is not null ? state.Assumptions : null);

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
            WaitAssumed.Set(context, wait.Assumed);
            WaitAssumptionReason.Set(context, wait.AssumptionReason);
            await context.CompleteActivityWithOutcomesAsync(OutcomeAwaitHuman);
            return;
        }

        var stepJson = DesktopRequirementsPolicy.StepJsonFor(state);
        StepJson.Set(context, stepJson);
        if (!string.IsNullOrWhiteSpace(stepJson))
            StageOutputs.SetStepRequestsActionOutcome(context, state.Stage, DesktopRequirementsPolicy.OutputsOf(state.Stage));
        await context.CompleteActivityWithOutcomesAsync(OutcomeExecuteStep);
    }
}

/// <summary>Applies a step receipt to <see cref="DesktopRequirementsState"/>.</summary>
[Activity("Tamma.BrainCell", "Advance Desktop Requirements", "Apply a step receipt to the Desktop requirements state")]
public class DesktopRequirementsAdvanceActivity : CodeActivity
{
    [Input] public Input<string> RequirementsStateJson { get; set; } = new(string.Empty);
    [Input] public Input<string> Outcome { get; set; } = new(string.Empty);
    [Input] public Input<string?> ReceiptJson { get; set; } = new((string?)null);
    [Output] public Output<string> NextRequirementsStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopRequirementsAdvanceActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopRequirementsPolicy.Deserialize(RequirementsStateJson.Get(context));
        var lastingError = AutomaticAnswers.ConsumeLastingErrorReason(context);
        var abortedByPerson = AutomaticAnswers.ConsumeStepAbortedByPerson(context);
        var retryAutoRoundUsed = DesktopStepRetryState.HasUsedTempRetryAutoRound(context, current.Stage);
        var outcome = Outcome.GetOrDefault(context) ?? string.Empty;
        var next = DesktopRequirementsPolicy.Advance(current, outcome, ReceiptJson.GetOrDefault(context), lastingError, abortedByPerson, retryAutoRoundUsed);
        AutomaticAnswers.RecordStepResultForTempRetry(
            context, current.Stage, outcome,
            accepted: next.PendingWait is null
                && (next.Stage == DesktopRequirementsPolicy.Complete
                    || (!next.IsTerminal && !string.Equals(next.Stage, current.Stage, StringComparison.Ordinal))));
        NextRequirementsStateJson.Set(context, DesktopRequirementsPolicy.Serialize(next));
        StageChanged(context, current.Stage, next);
    }

    internal static void StageChanged(ActivityExecutionContext context, string from, DesktopRequirementsState next)
    {
        if (!next.IsTerminal && !string.Equals(next.Stage, from, StringComparison.Ordinal))
            DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: next.Stage, fromStage: from, toStage: next.Stage);
    }
}

/// <summary>Applies the user's answer (answer | proceed | escalate, or approve | change) or the wait's expiry.</summary>
[Activity("Tamma.BrainCell", "Apply Requirements Answer", "Apply the user's answer or approval to the Desktop requirements state")]
public class DesktopRequirementsApplyHumanResponseActivity : CodeActivity
{
    [Input] public Input<string> RequirementsStateJson { get; set; } = new(string.Empty);
    [Input] public Input<bool> TimedOut { get; set; } = new(false);
    [Input] public Input<string?> Choice { get; set; } = new((string?)null);
    [Output] public Output<string> NextRequirementsStateJson { get; set; } = default!;

    [JsonConstructor]
    public DesktopRequirementsApplyHumanResponseActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = DesktopRequirementsPolicy.Deserialize(RequirementsStateJson.Get(context));
        var timedOut = TimedOut.GetOrDefault(context);
        var by = DesktopAuthors.Of(context);
        var next = DesktopRequirementsPolicy.ApplyHumanResponse(current, timedOut, Choice.GetOrDefault(context), by);
        AutomaticAnswers.RecordHumanAnswerForTempRetry(
            context, current.Stage, current.PendingWait?.OriginalReasonCode, timedOut, by,
            resolvedToWork: !next.IsTerminal && next.PendingWait is null);
        NextRequirementsStateJson.Set(context, DesktopRequirementsPolicy.Serialize(next));
        DesktopRequirementsAdvanceActivity.StageChanged(context, current.Stage, next);
    }
}

/// <summary>Writes the terminal directive and records run.finished.</summary>
[Activity("Tamma.BrainCell", "Finish Desktop Requirements", "Write the terminal mailbox directive and record run.finished")]
public class DesktopRequirementsFinishActivity : CodeActivity
{
    [Input] public Input<string> RequirementsStateJson { get; set; } = new(string.Empty);

    [JsonConstructor]
    public DesktopRequirementsFinishActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var final = DesktopRequirementsPolicy.Deserialize(RequirementsStateJson.Get(context));
        var directive = DesktopRequirementsPolicy.TerminalDirective(final);
        var outcome = DesktopRequirementsPolicy.RunOutcomeOf(final);

        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(directive);
        context.WorkflowExecutionContext.Output[DesktopStepMailbox.OutcomeOutput] = outcome;

        DesktopEventLedger.Append(context, DesktopRunEventKinds.RunFinished,
            stageId: directive.StageId, outcome: outcome, reasonCode: directive.ReasonCode);
    }
}
