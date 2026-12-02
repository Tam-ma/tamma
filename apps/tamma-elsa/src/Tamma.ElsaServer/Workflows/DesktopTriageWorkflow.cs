using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Models;
using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Desktop triage in the tamma-brain cell (<c>DefinitionId = "desktop-triage"</c>). The cell
/// holds the steps and counters (<see cref="DesktopTriagePolicy"/>); the computer runs every
/// step and keeps the issue text. Same shape as the desktop issue cycle: prepare → step →
/// advance, with a no-deadline <see cref="WaitForHumanResponseActivity"/> for the clarifying
/// questions. Triage never starts work on the issue.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class DesktopTriageWorkflow : WorkflowBase
{
    public const string WorkflowDefinitionId = DesktopTriagePolicy.WorkflowId;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Desktop Triage";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "tamma-brain cell triage: mark → context → ambiguity (ask, no deadline) → decision (panel review) → split → tamma: labels, one client step at a time";

        var stateVar = builder.WithVariable<string>("TriageStateJson", string.Empty).Persisted();
        var stageVar = builder.WithVariable<string>("CurrentStageId", string.Empty).Persisted();
        var stepJsonVar = builder.WithVariable<string?>("CurrentStepJson", null).Persisted();
        var outcomeVar = builder.WithVariable<string>("LastOutcome", string.Empty).Persisted();
        var receiptVar = builder.WithVariable<string?>("LastReceiptJson", null).Persisted();
        var childResultsVar = builder.WithVariable<string?>("LastChildResultsJson", null).Persisted();

        var waitIdVar = builder.WithVariable<string?>("PendingWaitId", null).Persisted();
        var waitKindVar = builder.WithVariable<string?>("PendingWaitKind", null).Persisted();
        var waitReasonCodeVar = builder.WithVariable<string?>("PendingWaitReasonCode", null).Persisted();
        var waitQuestionVar = builder.WithVariable<string?>("PendingWaitQuestion", null).Persisted();
        var waitOptionsVar = builder.WithVariable<string?>("PendingWaitOptionsJson", null).Persisted();
        var waitTimeoutVar = builder.WithVariable<int>("PendingWaitTimeoutSeconds", WaitForHumanResponseActivity.NoTimeout).Persisted();
        var humanChoiceVar = builder.WithVariable<string?>("LastHumanChoice", null).Persisted();
        var humanAnswerVar = builder.WithVariable<string?>("LastHumanAnswer", null).Persisted();
        var humanTimedOutVar = builder.WithVariable<bool>("LastHumanTimedOut", false).Persisted();

        var init = new DesktopTriageInitActivity
        {
            Id = "InitTriage", Name = "Init Triage",
            TriageStateJson = new Output<string>(stateVar),
        };

        var prepare = new DesktopTriagePrepareStepActivity
        {
            Id = "PrepareStep", Name = "Prepare Step",
            TriageStateJson = new Input<string>(stateVar),
            StageId = new Output<string>(stageVar),
            StepJson = new Output<string?>(stepJsonVar),
            WaitId = new Output<string?>(waitIdVar),
            WaitKind = new Output<string?>(waitKindVar),
            WaitReasonCode = new Output<string?>(waitReasonCodeVar),
            WaitQuestion = new Output<string?>(waitQuestionVar),
            WaitOptionsJson = new Output<string?>(waitOptionsVar),
            WaitTimeoutSeconds = new Output<int>(waitTimeoutVar),
        };

        var waitStep = new WaitForDesktopStepActivity
        {
            Id = "WaitForDesktopStep", Name = "Wait For Desktop Step",
            StageId = new Input<string>(stageVar),
            StepJson = new Input<string?>(stepJsonVar),
            FanOutJson = new Input<string?>((string?)null),
            AwaitAll = new Input<bool>(true),
            Outcome = new Output<string>(outcomeVar),
            ReceiptJson = new Output<string?>(receiptVar),
            ChildResultsJson = new Output<string?>(childResultsVar),
        };

        var advance = new DesktopTriageAdvanceActivity
        {
            Id = "AdvanceTriage", Name = "Advance Triage",
            TriageStateJson = new Input<string>(stateVar),
            Outcome = new Input<string>(outcomeVar),
            ReceiptJson = new Input<string?>(receiptVar),
            NextTriageStateJson = new Output<string>(stateVar),
        };

        var waitHuman = new WaitForHumanResponseActivity
        {
            Id = "WaitForHumanResponse", Name = "Wait For Answers",
            StageId = new Input<string>(stageVar),
            WaitId = new Input<string>(waitIdVar),
            WaitKind = new Input<string>(waitKindVar),
            ReasonCode = new Input<string?>(waitReasonCodeVar),
            Question = new Input<string>(waitQuestionVar),
            OptionsJson = new Input<string?>(waitOptionsVar),
            TimeoutSeconds = new Input<int>(waitTimeoutVar),
            Choice = new Output<string?>(humanChoiceVar),
            Answer = new Output<string?>(humanAnswerVar),
            TimedOut = new Output<bool>(humanTimedOutVar),
        };

        var applyHuman = new DesktopTriageApplyHumanResponseActivity
        {
            Id = "ApplyHumanResponse", Name = "Apply Answer",
            TriageStateJson = new Input<string>(stateVar),
            TimedOut = new Input<bool>(humanTimedOutVar),
            Choice = new Input<string?>(humanChoiceVar),
            Answer = new Input<string?>(humanAnswerVar),
            NextTriageStateJson = new Output<string>(stateVar),
        };

        var finishTriage = new DesktopTriageFinishActivity
        {
            Id = "FinishTriage", Name = "Finish Triage",
            TriageStateJson = new Input<string>(stateVar),
        };
        var finish = new Finish { Id = "Done", Name = "Done" };

        builder.Root = new Flowchart
        {
            Id = "DesktopTriageFlowchart",
            Name = "Desktop Triage",
            Start = init,
            Activities = { init, prepare, waitStep, advance, waitHuman, applyHuman, finishTriage, finish },
            Connections =
            {
                new FlowConnection(init, prepare),
                new FlowConnection(new FlowEndpoint(prepare, DesktopTriagePrepareStepActivity.OutcomeExecuteStep), new FlowEndpoint(waitStep)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopTriagePrepareStepActivity.OutcomeAwaitHuman), new FlowEndpoint(waitHuman)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopTriagePrepareStepActivity.OutcomeTerminal), new FlowEndpoint(finishTriage)),

                new FlowConnection(new FlowEndpoint(waitStep, WaitForDesktopStepActivity.OutcomeSucceeded), new FlowEndpoint(advance)),
                new FlowConnection(new FlowEndpoint(waitStep, WaitForDesktopStepActivity.OutcomeNeedsRevision), new FlowEndpoint(advance)),
                new FlowConnection(new FlowEndpoint(waitStep, WaitForDesktopStepActivity.OutcomeFailed), new FlowEndpoint(advance)),
                new FlowConnection(new FlowEndpoint(waitStep, WaitForDesktopStepActivity.OutcomeBlocked), new FlowEndpoint(advance)),
                new FlowConnection(new FlowEndpoint(waitStep, WaitForDesktopStepActivity.OutcomeNeedsApproval), new FlowEndpoint(advance)),
                new FlowConnection(new FlowEndpoint(waitStep, WaitForDesktopStepActivity.OutcomeDenied), new FlowEndpoint(advance)),
                new FlowConnection(new FlowEndpoint(waitStep, WaitForDesktopStepActivity.OutcomeExpired), new FlowEndpoint(advance)),
                new FlowConnection(advance, prepare),

                new FlowConnection(new FlowEndpoint(waitHuman, WaitForHumanResponseActivity.OutcomeResponded), new FlowEndpoint(applyHuman)),
                new FlowConnection(new FlowEndpoint(waitHuman, WaitForHumanResponseActivity.OutcomeExpired), new FlowEndpoint(applyHuman)),
                new FlowConnection(applyHuman, prepare),

                new FlowConnection(finishTriage, finish),
            },
        };
    }
}
