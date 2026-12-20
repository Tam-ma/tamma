using Elsa.Extensions;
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
/// The tamma-brain <b>cell</b> issue cycle (<c>DefinitionId = "desktop-issue-cycle"</c>)
/// driven step by step through the gateway's <c>/internal/brain/v1/*</c> hop.
///
/// <para>Built entirely from JSON-serializable Elsa <c>[Activity]</c> nodes and
/// <see cref="Flowchart"/> connections (zero <c>Inline</c> delegates or C# lambdas), so
/// <see cref="WorkflowSeeder"/> seeds it into Postgres as an editable, versioned definition
/// that platform engineers can inspect and modify live in Elsa Studio.</para>
///
/// <para>Shape: <c>plan → implement (optional fan-out) → verify ⇄ repair → sync → review → accept → push → open_pull_request → merge → complete</c>,
/// with durable <see cref="WaitForHumanResponseActivity"/> pause/resume bookmarks for decisions,
/// per-action approvals and escalations.</para>
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class LegacyDesktopIssueCycleWorkflow : LegacyDesktopCycleWorkflowBase
{
    internal const string WorkflowDefinitionId = DesktopCyclePolicy.RootWorkflowId;

    protected override string DefinitionId => WorkflowDefinitionId;
    protected override string DisplayName => "Desktop Issue Cycle";
    protected override bool IsChild => false;
}

/// <summary>
/// One fanned-out part of a <see cref="DesktopIssueCycleWorkflow"/>
/// (<c>DefinitionId = "desktop-subtask"</c>): <c>implement → verify ⇄ repair → complete</c>.
/// Child-only: the bridge starts it at fan-out and refuses it as a root workflow.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class LegacyDesktopSubtaskWorkflow : LegacyDesktopCycleWorkflowBase
{
    internal const string WorkflowDefinitionId = DesktopCyclePolicy.ChildWorkflowId;

    protected override string DefinitionId => WorkflowDefinitionId;
    protected override string DisplayName => "Desktop Subtask";
    protected override bool IsChild => true;
}

/// <summary>The shared, Studio-editable Flowchart shell of the desktop cycle workflows.</summary>
public abstract class LegacyDesktopCycleWorkflowBase : WorkflowBase
{
    /// <summary>Workflow input: the wire <c>IssueContext</c> JSON.</summary>
    public const string InputIssueJson = "issueJson";

    /// <summary>Workflow input: negotiated client protocol version (<c>v1</c> | <c>v2</c>).</summary>
    public const string InputProtocolVersion = "protocolVersion";

    /// <summary>Workflow input: the client declared <see cref="BrainCell.BrainCellCapabilities.Acceptance"/> (bool).</summary>
    public const string InputAcceptanceSupported = "acceptanceSupported";

    protected abstract string DefinitionId { get; }
    protected abstract string DisplayName { get; }
    protected abstract bool IsChild { get; }

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = DisplayName;
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = IsChild
            ? "tamma-brain cell sub-workflow: implement → verify ⇄ repair → complete, one client step at a time"
            : "tamma-brain cell issue cycle: plan → implement → verify ⇄ repair → sync → review → accept → push → open_pull_request → merge → complete, with durable pause/resume waits";

        var cycleVar = builder.WithVariable<string>("CycleStateJson", string.Empty).Persisted();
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
        var waitActionKeyVar = builder.WithVariable<string?>("PendingWaitActionKey", null).Persisted();
        var waitTimeoutVar = builder.WithVariable<int>(
            "PendingWaitTimeoutSeconds", WaitForHumanResponseActivity.NoTimeout).Persisted();
        var humanChoiceVar = builder.WithVariable<string?>("LastHumanChoice", null).Persisted();
        var humanAnswerVar = builder.WithVariable<string?>("LastHumanAnswer", null).Persisted();
        var humanTimedOutVar = builder.WithVariable<bool>("LastHumanTimedOut", false).Persisted();

        var init = new DesktopCycleInitActivity
        {
            Id = "InitCycle",
            Name = "Init Cycle",
            IsChild = new Input<bool>(IsChild),
            // A question waits until it is answered: only the person ends unfinished work.
            DefaultHumanWaitTimeoutSeconds = new Input<int>(WaitForHumanResponseActivity.NoTimeout),
            CycleStateJson = new Output<string>(cycleVar),
        };

        var prepare = new DesktopCyclePrepareStepActivity
        {
            Id = "PrepareStep",
            Name = "Prepare Step",
            CycleStateJson = new Input<string>(cycleVar),
            StageId = new Output<string>(stageVar),
            StepJson = new Output<string?>(stepJsonVar),
            FanOutJson = new Output<string?>(fanOutJsonVar),
            WaitId = new Output<string?>(waitIdVar),
            WaitKind = new Output<string?>(waitKindVar),
            WaitReasonCode = new Output<string?>(waitReasonCodeVar),
            WaitQuestion = new Output<string?>(waitQuestionVar),
            WaitOptionsJson = new Output<string?>(waitOptionsVar),
            WaitActionKey = new Output<string?>(waitActionKeyVar),
            WaitTimeoutSeconds = new Output<int>(waitTimeoutVar),
        };

        var waitStep = new WaitForDesktopStepActivity
        {
            Id = "WaitForDesktopStep",
            Name = "Wait For Desktop Step",
            StageId = new Input<string>(stageVar),
            StepJson = new Input<string?>(stepJsonVar),
            FanOutJson = new Input<string?>(fanOutJsonVar),
            AwaitAll = new Input<bool>(true),
            Outcome = new Output<string>(outcomeVar),
            ReceiptJson = new Output<string?>(receiptVar),
            ChildResultsJson = new Output<string?>(childResultsVar),
        };

        var advance = new DesktopCycleAdvanceActivity
        {
            Id = "AdvanceCycle",
            Name = "Advance Cycle",
            CycleStateJson = new Input<string>(cycleVar),
            Outcome = new Input<string>(outcomeVar),
            ReceiptJson = new Input<string?>(receiptVar),
            ChildResultsJson = new Input<string?>(childResultsVar),
            NextCycleStateJson = new Output<string>(cycleVar),
        };

        var waitHuman = new WaitForHumanResponseActivity
        {
            Id = "WaitForHumanResponse",
            Name = "Wait For Human Response",
            StageId = new Input<string>(stageVar),
            WaitId = new Input<string>(waitIdVar),
            WaitKind = new Input<string>(waitKindVar),
            ReasonCode = new Input<string?>(waitReasonCodeVar),
            Question = new Input<string>(waitQuestionVar),
            OptionsJson = new Input<string?>(waitOptionsVar),
            ActionKey = new Input<string?>(waitActionKeyVar),
            TimeoutSeconds = new Input<int>(waitTimeoutVar),
            Choice = new Output<string?>(humanChoiceVar),
            Answer = new Output<string?>(humanAnswerVar),
            TimedOut = new Output<bool>(humanTimedOutVar),
        };

        var applyHuman = new DesktopCycleApplyHumanResponseActivity
        {
            Id = "ApplyHumanResponse",
            Name = "Apply Human Response",
            CycleStateJson = new Input<string>(cycleVar),
            TimedOut = new Input<bool>(humanTimedOutVar),
            Choice = new Input<string?>(humanChoiceVar),
            Answer = new Input<string?>(humanAnswerVar),
            NextCycleStateJson = new Output<string>(cycleVar),
        };

        var finishCycle = new DesktopCycleFinishActivity
        {
            Id = "FinishCycle",
            Name = "Finish Cycle",
            CycleStateJson = new Input<string>(cycleVar),
        };

        var finish = new Finish
        {
            Id = "Done",
            Name = "Done",
        };

        builder.Root = new Flowchart
        {
            Id = "DesktopCycleFlowchart",
            Name = DisplayName,
            Start = init,
            Activities =
            {
                init,
                prepare,
                waitStep,
                advance,
                waitHuman,
                applyHuman,
                finishCycle,
                finish,
            },
            Connections =
            {
                new FlowConnection(init, prepare),
                new FlowConnection(new FlowEndpoint(prepare, DesktopCyclePrepareStepActivity.OutcomeExecuteStep), new FlowEndpoint(waitStep)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopCyclePrepareStepActivity.OutcomeAwaitHuman), new FlowEndpoint(waitHuman)),
                new FlowConnection(new FlowEndpoint(prepare, DesktopCyclePrepareStepActivity.OutcomeTerminal), new FlowEndpoint(finishCycle)),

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

                new FlowConnection(finishCycle, finish),
            },
        };
    }
}
