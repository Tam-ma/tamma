using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>Elsa activity type names for the declarative catalog flow engine.</summary>
public static class CatalogFlowActivities
{
    public const string InitTypeName = "Tamma.BrainCell." + nameof(InitCatalogFlow);
    public const string PrepareTypeName = "Tamma.BrainCell." + nameof(PrepareCatalogStep);
    public const string AdvanceTypeName = "Tamma.BrainCell." + nameof(AdvanceCatalogFlow);
    public const string FinishTypeName = "Tamma.BrainCell." + nameof(FinishCatalogFlow);
}

/// <summary>Events for the tenant's event stream only; the run ledger the client reads is unchanged. Closed ids and hashes, never text.</summary>
public static class CatalogFlowEvents
{
    /// <summary>A stage was passed over because its <c>when</c> did not hold.</summary>
    public const string StageSkipped = "BRAIN.STAGE.SKIPPED";

    /// <summary>A gate that binds a hash was answered.</summary>
    public const string BoundAnswer = "BRAIN.APPROVAL.BOUND";

    internal static void RecordSkipped(ActivityExecutionContext context, CatalogFlowState state)
    {
        foreach (var stage in state.JustSkipped)
            DesktopEventLedger.EmitToEventStream(context, StageSkipped, stage, new Dictionary<string, object?> { ["stageId"] = stage });
    }

    internal static void RecordBoundAnswer(ActivityExecutionContext context, CatalogBoundAnswer answer)
        => DesktopEventLedger.EmitToEventStream(context, BoundAnswer, answer.StageId, new Dictionary<string, object?>
        {
            ["stageId"] = answer.StageId, ["hashName"] = answer.Name, ["sha256"] = answer.Sha256, ["choice"] = answer.Choice,
        });
}

/// <summary>
/// Initializes a declarative catalog flow run from <c>customProperties["tamma:catalogSpec"]</c>
/// (or the explicit <see cref="SpecJson"/> input, editable in Elsa Studio) and records
/// <c>run.started</c>.
/// </summary>
[Activity("Tamma.BrainCell", "Init Catalog Flow", "Initialize declarative catalog flow state from tamma:catalogSpec or SpecJson and record run.started")]
public class InitCatalogFlow : CodeActivity
{
    [Input(Description = "Optional declarative CatalogFlowSpec JSON (overrides workflow customProperties['tamma:catalogSpec'] when set)")]
    public Input<string?> SpecJson { get; set; } = new((string?)null);

    [Input(Description = "Optional step budget override (0 or less uses spec default; clamped to [1, 500])")]
    public Input<int> MaxSteps { get; set; } = new(0);

    [Input(Description = "Optional max revise rounds override (negative uses spec default; clamped to [0, 10])")]
    public Input<int> MaxReviseRounds { get; set; } = new(-1);

    [Output(Description = "Serialized CatalogFlowState JSON")]
    public Output<string> StateJson { get; set; } = default!;

    [JsonConstructor]
    public InitCatalogFlow() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var workflow = context.WorkflowExecutionContext.Workflow;
        var workflowId = context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropWorkflowId, out var wfProp)
            ? DesktopStepMailbox.ExtractString(wfProp) ?? workflow.Identity.DefinitionId
            : workflow.Identity.DefinitionId;

        var specJson = SpecJson.GetOrDefault(context);
        if (string.IsNullOrWhiteSpace(specJson)
            && workflow.CustomProperties.TryGetValue(BrainFlowKeys.CatalogSpec, out var rawSpec))
        {
            specJson = CatalogFlowPolicy.ExtractSpecJson(rawSpec);
        }

        if (string.IsNullOrWhiteSpace(specJson))
            throw new InvalidOperationException(
                $"Catalog flow '{workflowId}' has no specification in SpecJson or customProperties['{BrainFlowKeys.CatalogSpec}'].");

        var protocolVersion = context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputProtocolVersion, out var pv)
            ? pv
            : BrainCellProtocolVersion.V3;

        var maxSteps = MaxSteps.GetOrDefault(context);
        var maxRevise = MaxReviseRounds.GetOrDefault(context);

        var initial = CatalogFlowPolicy.Initial(
            workflowId,
            specJson,
            protocolVersion,
            maxSteps > 0 ? maxSteps : null,
            maxRevise >= 0 ? maxRevise : null,
            ElsaBrainCellBridgeService.DepthOf(context.WorkflowExecutionContext.Properties),
            context.TryGetWorkflowInput<string>(CatalogFlowPolicy.FlowInputs, out var inputs) && !string.IsNullOrWhiteSpace(inputs)
                ? JsonSerializer.Deserialize<Dictionary<string, string>>(inputs)
                : null)
            with { RepeatableFlows = ElsaBrainCellBridgeService.RepeatableFlowsOf(context.WorkflowExecutionContext.Properties) };

        StateJson.Set(context, CatalogFlowPolicy.Serialize(initial));
        RunContextRules.RecordStart(context, initial.CurrentStageId);
        DesktopFileIssue.RecordFollowUpStart(context, workflowId);
        CatalogFlowEvents.RecordSkipped(context, initial);
        if (!initial.IsTerminal)
            DesktopEventLedger.Append(context, DesktopRunEventKinds.StageChanged, stageId: initial.CurrentStageId, toStage: initial.CurrentStageId);
    }
}

/// <summary>
/// Branches a declarative catalog flow Flowchart: emit the next canonical <c>InternalStep</c>,
/// pause on a <see cref="WaitForHumanResponseActivity"/> approval gate, or finish.
/// </summary>
[Activity("Tamma.BrainCell", "Prepare Catalog Step", "Resolve the next declarative catalog flow step, human approval gate, or terminal state")]
[FlowNode(OutcomeExecuteStep, OutcomeAwaitHuman, OutcomeTerminal)]
public class PrepareCatalogStep : Activity
{
    public const string OutcomeExecuteStep = DesktopCyclePrepareStepActivity.OutcomeExecuteStep;
    public const string OutcomeAwaitHuman = DesktopCyclePrepareStepActivity.OutcomeAwaitHuman;
    public const string OutcomeTerminal = DesktopCyclePrepareStepActivity.OutcomeTerminal;

    [Input(Description = "Serialized CatalogFlowState JSON")]
    public Input<string> StateJson { get; set; } = new(string.Empty);

    [Output] public Output<string> StageId { get; set; } = default!;
    [Output] public Output<string?> StepJson { get; set; } = default!;
    [Output] public Output<string?> WaitId { get; set; } = default!;
    [Output] public Output<string?> WaitKind { get; set; } = default!;
    [Output] public Output<string?> WaitReasonCode { get; set; } = default!;
    [Output] public Output<string?> WaitQuestion { get; set; } = default!;
    [Output] public Output<string?> WaitOptionsJson { get; set; } = default!;
    [Output] public Output<string?> WaitActionKey { get; set; } = default!;
    [Output] public Output<int> WaitTimeoutSeconds { get; set; } = default!;

    [JsonConstructor]
    public PrepareCatalogStep() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var state = CatalogFlowPolicy.Deserialize(StateJson.Get(context));
        StageId.Set(context, state.CurrentStageId);
        StageOutputs.ClearStepRequestsActionOutcome(context);

        if (state.IsTerminal)
        {
            StepJson.Set(context, (string?)null);
            await context.CompleteActivityWithOutcomesAsync(OutcomeTerminal);
            return;
        }

        var open = CatalogFlowPolicy.PendingApprovalOf(state);
        WaitPurposes.SetOnWait(context, open?.Purpose);
        if (open is { } wait)
        {
            StepJson.Set(context, (string?)null);
            WaitId.Set(context, wait.WaitId);
            WaitKind.Set(context, wait.WaitKind);
            WaitReasonCode.Set(context, wait.ReasonCode);
            WaitQuestion.Set(context, wait.Question);
            WaitOptionsJson.Set(context, wait.OptionsJson);
            WaitActionKey.Set(context, wait.ActionKey);
            WaitTimeoutSeconds.Set(context, wait.TimeoutSeconds);
            context.WorkflowExecutionContext.Properties[CatalogAnswerRules.Property] =
                JsonSerializer.Serialize(new CatalogAnswerRule(wait.WaitId, wait.Answers, wait.Binds, wait.Text));
            await context.CompleteActivityWithOutcomesAsync(OutcomeAwaitHuman);
            return;
        }

        var backoff = state.CurrentStage?.RetryBackoffSeconds ?? state.Spec.RetryBackoffSeconds;
        var timeLimit = state.CurrentStage?.RetryTimeLimitSeconds ?? state.Spec.RetryTimeLimitSeconds;
        if (backoff is not null || timeLimit is not null)
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.RetryBackoffSecondsProperty] = RetryBackoffSchedule.FromData(backoff, timeLimit).ToJson();
        else
            context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.RetryBackoffSecondsProperty);

        // Cleanup stages (undo, finally, or after a stop) never hold back or pause on account_limit / backoff retries, even when reading-only.
        var inCleanup = state.FailedStageId is not null
            || state.PendingEnd is not null
            || state.CurrentStage?.OnlyOnFail == true
            || state.CurrentStage?.Finally == true;
        if (state.CurrentStage?.SafeToRepeat == false || inCleanup)
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.StepSafeToRepeatProperty] = "false";
        else
            context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.StepSafeToRepeatProperty);

        var stepJson = CatalogFlowPolicy.StepJsonFor(state);
        StepJson.Set(context, stepJson);
        if (!string.IsNullOrWhiteSpace(stepJson))
            StageOutputs.SetStepRequestsActionOutcome(context, state.CurrentStageId, CatalogFlowPolicy.RequestsActionOutcome(state.CurrentStage));
        await context.CompleteActivityWithOutcomesAsync(OutcomeExecuteStep);
    }
}

/// <summary>
/// Applies either a client step receipt or a human approval response to <see cref="CatalogFlowState"/>.
/// </summary>
[Activity("Tamma.BrainCell", "Advance Catalog Flow", "Apply a step receipt or human approval response to declarative catalog flow state")]
public class AdvanceCatalogFlow : CodeActivity
{
    [Input(Description = "Serialized CatalogFlowState JSON")]
    public Input<string> StateJson { get; set; } = new(string.Empty);

    [Input(Description = "Routed outcome from WaitForDesktopStepActivity")]
    public Input<string?> Outcome { get; set; } = new((string?)null);

    [Input(Description = "Wire StepReceipt JSON from WaitForDesktopStepActivity")]
    public Input<string?> ReceiptJson { get; set; } = new((string?)null);

    [Input(Description = "Human choice from WaitForHumanResponseActivity")]
    public Input<string?> Choice { get; set; } = new((string?)null);

    [Input(Description = "True when WaitForHumanResponseActivity expired")]
    public Input<bool> TimedOut { get; set; } = new(false);

    [Output(Description = "Updated serialized CatalogFlowState JSON")]
    public Output<string> NextStateJson { get; set; } = default!;

    [JsonConstructor]
    public AdvanceCatalogFlow() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var current = CatalogFlowPolicy.Deserialize(StateJson.Get(context));
        var answered = CatalogFlowPolicy.IsAwaitingApproval(current);
        if (!answered && CatalogFlowPolicy.WaitsForChecks(current.CurrentStage))
        {
            // Retention left the run alone while it waited; its age counts again from now. A person's answer notes this itself.
            var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
            context.WorkflowExecutionContext.Properties[ElsaBrainCellBridgeService.PropAnsweredAt] =
                time.GetUtcNow().ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture);
        }
        string? lastingErrorReason = null;
        if (!answered && context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.LastingErrorReasonProperty, out var rawLasting))
            lastingErrorReason = DesktopStepMailbox.ExtractString(rawLasting);
        var abortedByPerson = !answered && AutomaticAnswers.ConsumeStepAbortedByPerson(context);
        var retryAutoRoundUsed = !answered && DesktopStepRetryState.HasUsedTempRetryAutoRound(context, current.CurrentStage?.StageId);
        var timedOut = TimedOut.GetOrDefault(context);
        var author = DesktopAuthors.Of(context);
        var outcome = Outcome.GetOrDefault(context) ?? string.Empty;
        var acceptedChecksAbsent = answered ? null : DesktopChecksAbsent.ConsumeAccepted(context);
        var next = answered
            ? CatalogFlowPolicy.ApplyHumanResponse(current, timedOut, Choice.GetOrDefault(context), author)
            : CatalogFlowPolicy.Advance(current, outcome, ReceiptJson.GetOrDefault(context), lastingErrorReason, abortedByPerson, retryAutoRoundUsed, acceptedChecksAbsent);
        if (answered)
            AutomaticAnswers.RecordHumanAnswerForTempRetry(
                context, current.CurrentStageId, current.PendingAsk?.CauseReasonCode, timedOut, author,
                resolvedToWork: !next.IsTerminal && !CatalogFlowPolicy.IsAwaitingApproval(next));
        else
            AutomaticAnswers.RecordStepResultForTempRetry(
                context, current.CurrentStageId, outcome,
                accepted: next.StageAccepted
                    && next.PendingAsk is null
                    && (next.StageIndex != current.StageIndex || next.IsTerminal || next.PendingEnd is not null));

        NextStateJson.Set(context, CatalogFlowPolicy.Serialize(next));
        // Kept apart from the directive, which a cancel or an expiry replaces.
        if (CatalogFlowPolicy.RefusalOf(next) is { } refusal)
            context.WorkflowExecutionContext.Properties[ElsaBrainCellBridgeService.PropDeliveryRefused] = refusal;
        if (next.AcceptedOpenFindings is { } accepted)
            context.WorkflowExecutionContext.Properties[BrainRunEndEvent.AcceptedOpenFindingsProperty] = JsonSerializer.Serialize(accepted);
        if ((abortedByPerson || (answered && !TimedOut.GetOrDefault(context)))
            && context.WorkflowInput.TryGetValue(DesktopStepMailbox.InputHumanAnsweredBy, out var by) && DesktopStepMailbox.ExtractString(by) == "user")
        {
            context.WorkflowExecutionContext.Properties[ElsaBrainCellBridgeService.PropAnsweredByPerson] = "true";
            // This one transition: a step or an expiry between the choice and the end would be another.
            if (next.IsTerminal) context.WorkflowExecutionContext.Properties[ElsaBrainCellBridgeService.PropEndedByPerson] = "true";
        }
        if (next.JustReported is { } reported)
            context.WorkflowExecutionContext.Properties[BrainRunEndEvent.LastReportProperty] = JsonSerializer.Serialize(reported);
        CatalogFlowEvents.RecordSkipped(context, next);
        if (answered && next.BoundAnswers is { } bound && !ReferenceEquals(bound, current.BoundAnswers))
            CatalogFlowEvents.RecordBoundAnswer(context, bound[^1]);

        if (!next.IsTerminal && !string.Equals(next.CurrentStageId, current.CurrentStageId, StringComparison.Ordinal))
        {
            DesktopEventLedger.Append(
                context,
                DesktopRunEventKinds.StageChanged,
                stageId: next.CurrentStageId,
                fromStage: current.CurrentStageId,
                toStage: next.CurrentStageId);
        }
    }
}

/// <summary>Writes the terminal directive and records <c>run.finished</c> for a declarative catalog flow.</summary>
[Activity("Tamma.BrainCell", "Finish Catalog Flow", "Write the terminal mailbox directive and record run.finished for a declarative catalog flow")]
public class FinishCatalogFlow : CodeActivity
{
    [Input(Description = "Serialized CatalogFlowState JSON")]
    public Input<string> StateJson { get; set; } = new(string.Empty);

    [JsonConstructor]
    public FinishCatalogFlow() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var final = CatalogFlowPolicy.Deserialize(StateJson.Get(context));
        var directive = CatalogFlowPolicy.TerminalDirective(final);
        var outcome = CatalogFlowPolicy.RunOutcomeOf(final);

        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(directive);
        context.WorkflowExecutionContext.Output[DesktopStepMailbox.OutcomeOutput] = outcome;

        DesktopEventLedger.AppendRunEnd(context, directive.StageId, outcome, directive.ReasonCode,
            final.EndOutcome ?? (directive.Kind == DesktopDirectiveKinds.Complete ? CatalogFlowPolicy.OutcomeCompleted : null));
    }
}
