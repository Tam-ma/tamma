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
/// Desktop requirements gathering in the tamma-brain cell (<c>DefinitionId = "desktop-requirements"</c>).
/// Any work request (chat, issue or connector) goes through it before planning: assess → ask and
/// wait for answers → incorporate → (re-assess) → write the requirements → wait for approval →
/// complete with the accepted document's hash. Rules in <see cref="DesktopRequirementsPolicy"/>;
/// the computer runs every step and keeps the request, the answers and the document.
/// Same JSON-serializable shape as <see cref="DesktopTriageWorkflow"/>, so it is seeded and Studio-editable.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class LegacyDesktopRequirementsWorkflow : WorkflowBase
{
    internal const string WorkflowDefinitionId = DesktopRequirementsPolicy.WorkflowId;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Desktop Requirements";
        builder.DefinitionId = WorkflowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "tamma-brain cell requirements: assess → ask (wait) → incorporate → write → approve (wait) → complete, one client step at a time";

        var stateVar = builder.WithVariable<string>("RequirementsStateJson", string.Empty).Persisted();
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
        var waitTimeoutVar = builder.WithVariable<int>("PendingWaitTimeoutSeconds", DesktopRequirementsPolicy.DefaultWaitTimeoutSeconds).Persisted();
        var waitActionKeyVar = builder.WithVariable<string?>("PendingWaitActionKey", null).Persisted();
        var waitAssumedVar = builder.WithVariable<bool?>("PendingWaitAssumed", null).Persisted();
        var waitAssumptionReasonVar = builder.WithVariable<string?>("PendingWaitAssumptionReason", null).Persisted();
        var humanChoiceVar = builder.WithVariable<string?>("LastHumanChoice", null).Persisted();
        var humanTimedOutVar = builder.WithVariable<bool>("LastHumanTimedOut", false).Persisted();

        var init = new DesktopRequirementsInitActivity
        {
            Id = "InitRequirements", Name = "Init Requirements",
            MaxRounds = new Input<int>(DesktopRequirementsPolicy.DefaultMaxRounds),
            WaitTimeoutSeconds = new Input<int>(DesktopRequirementsPolicy.DefaultWaitTimeoutSeconds),
            RequirementsStateJson = new Output<string>(stateVar),
        };

        var prepare = new DesktopRequirementsPrepareStepActivity
        {
            Id = "PrepareStep", Name = "Prepare Step",
            RequirementsStateJson = new Input<string>(stateVar),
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
            WaitAssumed = new Output<bool?>(waitAssumedVar),
            WaitAssumptionReason = new Output<string?>(waitAssumptionReasonVar),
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

        var advance = new DesktopRequirementsAdvanceActivity
        {
            Id = "AdvanceRequirements", Name = "Advance Requirements",
            RequirementsStateJson = new Input<string>(stateVar),
            Outcome = new Input<string>(outcomeVar),
            ReceiptJson = new Input<string?>(receiptVar),
            NextRequirementsStateJson = new Output<string>(stateVar),
        };

        var waitHuman = new WaitForHumanResponseActivity
        {
            Id = "WaitForHumanResponse", Name = "Wait For Answers Or Approval",
            StageId = new Input<string>(stageVar),
            WaitId = new Input<string>(waitIdVar),
            WaitKind = new Input<string>(waitKindVar),
            ReasonCode = new Input<string?>(waitReasonCodeVar),
            Question = new Input<string>(waitQuestionVar),
            OptionsJson = new Input<string?>(waitOptionsVar),
            QuestionsJson = new Input<string?>(waitQuestionsVar),
            TimeoutSeconds = new Input<int>(waitTimeoutVar),
            ActionKey = new Input<string?>(waitActionKeyVar),
            Assumed = new Input<bool?>(waitAssumedVar),
            AssumptionReason = new Input<string?>(waitAssumptionReasonVar),
            Choice = new Output<string?>(humanChoiceVar),
            TimedOut = new Output<bool>(humanTimedOutVar),
        };

        var applyHuman = new DesktopRequirementsApplyHumanResponseActivity
        {
            Id = "ApplyHumanResponse", Name = "Apply Answer",
            RequirementsStateJson = new Input<string>(stateVar),
            TimedOut = new Input<bool>(humanTimedOutVar),
            Choice = new Input<string?>(humanChoiceVar),
            NextRequirementsStateJson = new Output<string>(stateVar),
        };

        var finishRequirements = new DesktopRequirementsFinishActivity
        {
            Id = "FinishRequirements", Name = "Finish Requirements",
            RequirementsStateJson = new Input<string>(stateVar),
        };
        var finish = new Finish { Id = "Done", Name = "Done" };

        builder.Root = new Flowchart
        {
            Id = "DesktopRequirementsFlowchart",
            Name = "Desktop Requirements",
            Start = init,
            Activities = { init, prepare, waitStep, advance, waitHuman, applyHuman, finishRequirements, finish },
            Connections =
            {
                new FlowConnection(init, prepare),
                new FlowConnection(new FlowEndpoint(prepare, DesktopRequirementsPrepareStepActivity.OutcomeExecuteStep), new FlowEndpoint(waitStep)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopRequirementsPrepareStepActivity.OutcomeAwaitHuman), new FlowEndpoint(waitHuman)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopRequirementsPrepareStepActivity.OutcomeTerminal), new FlowEndpoint(finishRequirements)),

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

                new FlowConnection(finishRequirements, finish),
            },
        };
    }
}
