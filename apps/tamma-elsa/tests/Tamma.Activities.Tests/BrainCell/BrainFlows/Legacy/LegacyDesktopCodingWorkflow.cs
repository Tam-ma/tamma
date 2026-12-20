using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Models;
using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;

using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows.Legacy;

/// <summary>
/// The Desktop coding workflow (<c>DefinitionId = "desktop-coding"</c>), the Desktop counterpart
/// of the SaaS <c>tdd-cycle</c> + <c>tdd-with-debug-retry</c>: one task in, one tested change out.
/// design → red → green (→ red_review) → refactor → verify → self_review → complete, with a
/// bounded debug hand-off when green keeps failing. Rules in <see cref="DesktopCodingPolicy"/>;
/// every stage runs on the computer. Started by <c>desktop-issue-cycle</c> per code task (child),
/// or by Desktop directly (root, Desktop pool only). Same JSON-serializable shape as the other
/// Desktop workflows, so it is seeded and Studio-editable.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class LegacyDesktopCodingWorkflow : WorkflowBase
{
    internal const string WorkflowDefinitionId = DesktopCodingPolicy.WorkflowId;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Desktop Coding";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "tamma-brain cell coding: design → red → green → refactor → verify → self-review → complete, with a bounded debug hand-off";

        var stateVar = builder.WithVariable<string>("CodingStateJson", string.Empty).Persisted();
        var stageVar = builder.WithVariable<string>("CurrentStageId", string.Empty).Persisted();
        var stepJsonVar = builder.WithVariable<string?>("CurrentStepJson", null).Persisted();
        var fanOutJsonVar = builder.WithVariable<string?>("CurrentFanOutJson", null).Persisted();
        var outcomeVar = builder.WithVariable<string>("LastOutcome", string.Empty).Persisted();
        var receiptVar = builder.WithVariable<string?>("LastReceiptJson", null).Persisted();
        var childResultsVar = builder.WithVariable<string?>("LastChildResultsJson", null).Persisted();

        var waitIdVar = builder.WithVariable<string?>("PendingWaitId", null).Persisted();
        var waitKindVar = builder.WithVariable<string?>("PendingWaitKind", null).Persisted();
        var waitReasonCodeVar = builder.WithVariable<string?>("PendingWaitReasonCode", null).Persisted();
        var waitQuestionVar = builder.WithVariable<string?>("PendingWaitQuestion", null).Persisted();
        var waitOptionsVar = builder.WithVariable<string?>("PendingWaitOptionsJson", null).Persisted();
        var waitTimeoutVar = builder.WithVariable<int>("PendingWaitTimeoutSeconds", WaitForHumanResponseActivity.NoTimeout).Persisted();
        var waitActionKeyVar = builder.WithVariable<string?>("PendingWaitActionKey", null).Persisted();
        var humanChoiceVar = builder.WithVariable<string?>("LastHumanChoice", null).Persisted();
        var humanAnswerVar = builder.WithVariable<string?>("LastHumanAnswer", null).Persisted();
        var humanTimedOutVar = builder.WithVariable<bool>("LastHumanTimedOut", false).Persisted();

        var init = new DesktopCodingInitActivity
        {
            Id = "InitCoding", Name = "Init Coding",
            MaxGreenAttempts = new Input<int>(DesktopCodingPolicy.DefaultMaxGreenAttempts),
            MaxReviewRounds = new Input<int>(DesktopReviewProgress.DefaultMaxRounds),
            DebugWorkflowAvailable = new Input<bool>(ElsaBrainCellBridgeService.ChildWorkflows.ContainsKey(DesktopCodingPolicy.DebugWorkflowId)),
            WaitTimeoutSeconds = new Input<int>(WaitForHumanResponseActivity.NoTimeout),
            CodingStateJson = new Output<string>(stateVar),
        };

        var prepare = new DesktopCodingPrepareStepActivity
        {
            Id = "PrepareStep", Name = "Prepare Step",
            CodingStateJson = new Input<string>(stateVar),
            StageId = new Output<string>(stageVar),
            StepJson = new Output<string?>(stepJsonVar),
            FanOutJson = new Output<string?>(fanOutJsonVar),
            WaitId = new Output<string?>(waitIdVar),
            WaitKind = new Output<string?>(waitKindVar),
            WaitReasonCode = new Output<string?>(waitReasonCodeVar),
            WaitQuestion = new Output<string?>(waitQuestionVar),
            WaitOptionsJson = new Output<string?>(waitOptionsVar),
            WaitTimeoutSeconds = new Output<int>(waitTimeoutVar),
            WaitActionKey = new Output<string?>(waitActionKeyVar),
        };

        var waitStep = new WaitForDesktopStepActivity
        {
            Id = "WaitForDesktopStep", Name = "Wait For Desktop Step",
            StageId = new Input<string>(stageVar),
            StepJson = new Input<string?>(stepJsonVar),
            FanOutJson = new Input<string?>(fanOutJsonVar),
            AwaitAll = new Input<bool>(true),
            Outcome = new Output<string>(outcomeVar),
            ReceiptJson = new Output<string?>(receiptVar),
            ChildResultsJson = new Output<string?>(childResultsVar),
        };

        var advance = new DesktopCodingAdvanceActivity
        {
            Id = "AdvanceCoding", Name = "Advance Coding",
            CodingStateJson = new Input<string>(stateVar),
            Outcome = new Input<string>(outcomeVar),
            ReceiptJson = new Input<string?>(receiptVar),
            ChildResultsJson = new Input<string?>(childResultsVar),
            NextCodingStateJson = new Output<string>(stateVar),
        };

        var waitHuman = new WaitForHumanResponseActivity
        {
            Id = "WaitForHumanResponse", Name = "Wait For Root Cause",
            StageId = new Input<string>(stageVar),
            WaitId = new Input<string>(waitIdVar),
            WaitKind = new Input<string>(waitKindVar),
            ReasonCode = new Input<string?>(waitReasonCodeVar),
            Question = new Input<string>(waitQuestionVar),
            OptionsJson = new Input<string?>(waitOptionsVar),
            TimeoutSeconds = new Input<int>(waitTimeoutVar),
            ActionKey = new Input<string?>(waitActionKeyVar),
            Choice = new Output<string?>(humanChoiceVar),
            Answer = new Output<string?>(humanAnswerVar),
            TimedOut = new Output<bool>(humanTimedOutVar),
        };

        var applyHuman = new DesktopCodingApplyHumanResponseActivity
        {
            Id = "ApplyHumanResponse", Name = "Apply Answer",
            CodingStateJson = new Input<string>(stateVar),
            TimedOut = new Input<bool>(humanTimedOutVar),
            Choice = new Input<string?>(humanChoiceVar),
            Answer = new Input<string?>(humanAnswerVar),
            NextCodingStateJson = new Output<string>(stateVar),
        };

        var finishCoding = new DesktopCodingFinishActivity
        {
            Id = "FinishCoding", Name = "Finish Coding",
            CodingStateJson = new Input<string>(stateVar),
        };
        var finish = new Finish { Id = "Done", Name = "Done" };

        builder.Root = new Flowchart
        {
            Id = "DesktopCodingFlowchart",
            Name = "Desktop Coding",
            Start = init,
            Activities = { init, prepare, waitStep, advance, waitHuman, applyHuman, finishCoding, finish },
            Connections =
            {
                new FlowConnection(init, prepare),
                new FlowConnection(new FlowEndpoint(prepare, DesktopCodingPrepareStepActivity.OutcomeExecuteStep), new FlowEndpoint(waitStep)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopCodingPrepareStepActivity.OutcomeAwaitHuman), new FlowEndpoint(waitHuman)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopCodingPrepareStepActivity.OutcomeTerminal), new FlowEndpoint(finishCoding)),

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

                new FlowConnection(finishCoding, finish),
            },
        };
    }
}
