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
/// Desktop debugging in the tamma-brain cell (<c>DefinitionId = "desktop-debug"</c>), for a bug whose
/// cause is not known: intake (questions if the report is thin) → gather the evidence (logs, data,
/// config, changes, traces) ⇄ instrument → reproduce in the stated runtime → hypothesize ⇄ experiment
/// until one cause is confirmed → root-cause document → independent review → fix → verify (rejects
/// a fix that masks the symptom) → review → complete with the root-cause document, the fix and the
/// regression test. Rules in <see cref="DesktopDebugPolicy"/>; the computer runs every step and keeps
/// the report, the evidence and the documents. Same JSON-serializable shape as
/// <see cref="DesktopRequirementsWorkflow"/>, so it is seeded and Studio-editable.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class LegacyDesktopDebugWorkflow : WorkflowBase
{
    internal const string WorkflowDefinitionId = DesktopDebugPolicy.WorkflowId;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Desktop Debug";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "tamma-brain cell debugging: intake → gather ⇄ instrument → reproduce → hypothesize ⇄ experiment → root cause → review → fix → verify → review → complete, one client step at a time";

        var stateVar = builder.WithVariable<string>("DebugStateJson", string.Empty).Persisted();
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
        var waitQuestionsVar = builder.WithVariable<string?>("PendingWaitQuestionsJson", null).Persisted();
        var waitTimeoutVar = builder.WithVariable<int>("PendingWaitTimeoutSeconds", DesktopDebugPolicy.DefaultWaitTimeoutSeconds).Persisted();
        var waitActionKeyVar = builder.WithVariable<string?>("PendingWaitActionKey", null).Persisted();
        var humanChoiceVar = builder.WithVariable<string?>("LastHumanChoice", null).Persisted();
        var humanAnswerVar = builder.WithVariable<string?>("LastHumanAnswer", null).Persisted();
        var humanTimedOutVar = builder.WithVariable<bool>("LastHumanTimedOut", false).Persisted();

        var init = new DesktopDebugInitActivity
        {
            Id = "InitDebug", Name = "Init Debug",
            MaxReproAttempts = new Input<int>(DesktopDebugPolicy.DefaultMaxReproAttempts),
            MaxRounds = new Input<int>(DesktopDebugPolicy.DefaultMaxRounds),
            MaxFixRounds = new Input<int>(DesktopDebugPolicy.DefaultMaxFixRounds),
            MaxReviewRounds = new Input<int>(DesktopReviewProgress.DefaultMaxRounds),
            MaxInstrumentRounds = new Input<int>(DesktopDebugPolicy.DefaultMaxInstrumentRounds),
            WaitTimeoutSeconds = new Input<int>(DesktopDebugPolicy.DefaultWaitTimeoutSeconds),
            DebugStateJson = new Output<string>(stateVar),
        };

        var prepare = new DesktopDebugPrepareStepActivity
        {
            Id = "PrepareStep", Name = "Prepare Step",
            DebugStateJson = new Input<string>(stateVar),
            StageId = new Output<string>(stageVar),
            StepJson = new Output<string?>(stepJsonVar),
            WaitId = new Output<string?>(waitIdVar),
            WaitKind = new Output<string?>(waitKindVar),
            WaitReasonCode = new Output<string?>(waitReasonCodeVar),
            WaitQuestion = new Output<string?>(waitQuestionVar),
            WaitOptionsJson = new Output<string?>(waitOptionsVar),
            WaitQuestionsJson = new Output<string?>(waitQuestionsVar),
            WaitTimeoutSeconds = new Output<int>(waitTimeoutVar),
            WaitActionKey = new Output<string?>(waitActionKeyVar),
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

        var advance = new DesktopDebugAdvanceActivity
        {
            Id = "AdvanceDebug", Name = "Advance Debug",
            DebugStateJson = new Input<string>(stateVar),
            Outcome = new Input<string>(outcomeVar),
            ReceiptJson = new Input<string?>(receiptVar),
            NextDebugStateJson = new Output<string>(stateVar),
        };

        var waitHuman = new WaitForHumanResponseActivity
        {
            Id = "WaitForHumanResponse", Name = "Wait For The User",
            StageId = new Input<string>(stageVar),
            WaitId = new Input<string>(waitIdVar),
            WaitKind = new Input<string>(waitKindVar),
            ReasonCode = new Input<string?>(waitReasonCodeVar),
            Question = new Input<string>(waitQuestionVar),
            OptionsJson = new Input<string?>(waitOptionsVar),
            QuestionsJson = new Input<string?>(waitQuestionsVar),
            TimeoutSeconds = new Input<int>(waitTimeoutVar),
            ActionKey = new Input<string?>(waitActionKeyVar),
            Choice = new Output<string?>(humanChoiceVar),
            Answer = new Output<string?>(humanAnswerVar),
            TimedOut = new Output<bool>(humanTimedOutVar),
        };

        var applyHuman = new DesktopDebugApplyHumanResponseActivity
        {
            Id = "ApplyHumanResponse", Name = "Apply Answer",
            DebugStateJson = new Input<string>(stateVar),
            TimedOut = new Input<bool>(humanTimedOutVar),
            Choice = new Input<string?>(humanChoiceVar),
            Answer = new Input<string?>(humanAnswerVar),
            NextDebugStateJson = new Output<string>(stateVar),
        };

        var finishDebug = new DesktopDebugFinishActivity
        {
            Id = "FinishDebug", Name = "Finish Debug",
            DebugStateJson = new Input<string>(stateVar),
        };
        var finish = new Finish { Id = "Done", Name = "Done" };

        builder.Root = new Flowchart
        {
            Id = "DesktopDebugFlowchart",
            Name = "Desktop Debug",
            Start = init,
            Activities = { init, prepare, waitStep, advance, waitHuman, applyHuman, finishDebug, finish },
            Connections =
            {
                new FlowConnection(init, prepare),
                new FlowConnection(new FlowEndpoint(prepare, DesktopDebugPrepareStepActivity.OutcomeExecuteStep), new FlowEndpoint(waitStep)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopDebugPrepareStepActivity.OutcomeAwaitHuman), new FlowEndpoint(waitHuman)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopDebugPrepareStepActivity.OutcomeTerminal), new FlowEndpoint(finishDebug)),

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

                new FlowConnection(finishDebug, finish),
            },
        };
    }
}
