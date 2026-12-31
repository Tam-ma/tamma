using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;
using Tamma.ElsaServer.Workflows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Starts a <c>git-commit-push</c> or <c>repo-hygiene</c> run: builds <see cref="RepoGitState"/>
/// from the workflow input (push-only when the trigger is <c>agent_push</c>) and records the
/// run context.
/// </summary>
[Activity("Tamma.BrainCell", "Init Repo Git", "Initialize the git-commit-push / repo-hygiene state")]
public class RepoGitInitActivity : CodeActivity
{
    [Input(Description = "The flow: git-commit-push or repo-hygiene")]
    public Input<string> WorkflowId { get; set; } = new(RepoGitPolicy.GitCommitPushId);

    [Output(Description = "Serialized RepoGitState JSON")]
    public Output<string> RepoGitStateJson { get; set; } = default!;

    [JsonConstructor]
    public RepoGitInitActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var input = context.WorkflowInput;
        var pushOnly = input.TryGetValue(RepoGitPolicy.TriggerInput, out var trigger)
            && trigger is RepoGitPolicy.AgentPushTrigger;
        var protocolVersion = input.TryGetValue(DesktopStepMailbox.InputProtocolVersion, out var pv)
            ? pv?.ToString()
            : BrainCellProtocolVersion.V2;
        var workflowId = WorkflowId.GetOrDefault(context) ?? RepoGitPolicy.GitCommitPushId;
        RepoGitStateJson.Set(context, RepoGitPolicy.Serialize(RepoGitPolicy.Initial(workflowId, pushOnly, protocolVersion)));
        RunContextRules.RecordBound(context);
    }
}

/// <summary>Branches the repo-git Flowchart: one client step, the approval, or the report.</summary>
[Activity("Tamma.BrainCell", "Prepare Repo Git Step", "Resolve the next repo-git client step, approval, or report")]
[FlowNode(OutcomeExecuteStep, OutcomeApprove, OutcomeTerminal)]
public class RepoGitPrepareStepActivity : Activity
{
    public const string OutcomeExecuteStep = "ExecuteStep";
    public const string OutcomeApprove = "Approve";
    public const string OutcomeTerminal = "Terminal";

    [Input(Description = "Serialized RepoGitState JSON")]
    public Input<string> RepoGitStateJson { get; set; } = new(string.Empty);

    [Output] public Output<string> StageId { get; set; } = default!;
    [Output] public Output<string?> StepJson { get; set; } = default!;
    [Output] public Output<string?> ApprovalActionKey { get; set; } = default!;
    [Output] public Output<string?> ApprovalQuestion { get; set; } = default!;

    [JsonConstructor]
    public RepoGitPrepareStepActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var s = RepoGitPolicy.Deserialize(RepoGitStateJson.Get(context));
        StageId.Set(context, s.Step);
        if (RepoGitPolicy.SecretToReplace(s))
            context.WorkflowExecutionContext.Properties[RepoGitPolicy.SecretToReplaceProperty] = "true";
        StageOutputs.ClearStepRequestsActionOutcome(context);
        WaitPurposes.SetOnWait(context, s is { IsTerminal: false, Step: RepoGitPolicy.Approve } ? WaitPurposes.Approval : null);
        if (s.IsTerminal)
        {
            await context.CompleteActivityWithOutcomesAsync(OutcomeTerminal);
            return;
        }
        if (s.Step == RepoGitPolicy.Approve)
        {
            ApprovalActionKey.Set(context, RepoGitPolicy.ApprovalActionOf(s));
            ApprovalQuestion.Set(context, RepoGitPolicy.ApprovalQuestion(s));
            await context.CompleteActivityWithOutcomesAsync(OutcomeApprove);
            return;
        }
        var stepJson = RepoGitPolicy.StepJsonFor(s);
        StepJson.Set(context, stepJson);
        if (!string.IsNullOrWhiteSpace(stepJson))
            StageOutputs.SetStepRequestsActionOutcome(context, s.Step, RepoGitPolicy.OutputsOf(s.Step));
        await context.CompleteActivityWithOutcomesAsync(OutcomeExecuteStep);
    }
}

/// <summary>Applies a client receipt, or the person's approval answer, to <see cref="RepoGitState"/>.</summary>
[Activity("Tamma.BrainCell", "Advance Repo Git", "Apply a step receipt or the approval answer to the repo-git state")]
public class RepoGitAdvanceActivity : CodeActivity
{
    [Input] public Input<string> RepoGitStateJson { get; set; } = new(string.Empty);
    [Input] public Input<string?> ReceiptJson { get; set; } = new((string?)null);
    [Input] public Input<string?> Choice { get; set; } = new((string?)null);
    [Input] public Input<bool> TimedOut { get; set; } = new(false);
    [Output] public Output<string> NextRepoGitStateJson { get; set; } = default!;

    [JsonConstructor]
    public RepoGitAdvanceActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var s = RepoGitPolicy.Deserialize(RepoGitStateJson.Get(context));
        var r = s.Step == RepoGitPolicy.Approve
            ? new RepoGitReceipt(RepoGitPolicy.ApprovalOutcome(Choice.GetOrDefault(context), TimedOut.GetOrDefault(context)))
            : RepoGitPolicy.ReadReceipt(ReceiptJson.GetOrDefault(context));
        NextRepoGitStateJson.Set(context, RepoGitPolicy.Serialize(RepoGitPolicy.Advance(s, r)));
    }
}

/// <summary>Writes the terminal directive and the typed outcome, and records the run's events.</summary>
[Activity("Tamma.BrainCell", "Report Repo Git", "Write the terminal directive and outcome, and record run.finished")]
public class RepoGitReportActivity : CodeActivity
{
    [Input] public Input<string> RepoGitStateJson { get; set; } = new(string.Empty);

    [JsonConstructor]
    public RepoGitReportActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var s = RepoGitPolicy.Deserialize(RepoGitStateJson.Get(context));
        var runId = context.WorkflowExecutionContext.CorrelationId;
        context.WorkflowExecutionContext.Properties[DesktopStepMailbox.DirectiveProperty] =
            DesktopStepMailbox.Serialize(RepoGitPolicy.TerminalDirective(s));
        context.WorkflowExecutionContext.Output[RepoGitPolicy.OutcomeOutput] = s.Outcome!;
        var reportEventType = RepoGitPolicy.EventType(s);
        TammaEventEmitter.Emit(context, context.Activity, null, new TammaEvent
        {
            Id = DesktopEventLedger.StreamEventId(context.WorkflowExecutionContext.Id, "report", reportEventType, "report", s.Outcome),
            EventType = reportEventType,
            Status = s.Outcome is RepoGitPolicy.GitOutcomes.Failed or RepoGitPolicy.GitOutcomes.BlockedSecret
                or RepoGitPolicy.HygieneOutcomes.SecretTrackedRotate ? "error" : "success",
            Data = RepoGitPolicy.EventData(s, runId),
            Tags = new Dictionary<string, object?> { ["workflowId"] = s.WorkflowId, ["runId"] = runId },
        });
        DesktopEventLedger.Append(context, DesktopRunEventKinds.RunFinished, stageId: "report", outcome: s.Outcome);
    }
}
