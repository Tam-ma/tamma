using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// The tamma-brain <b>cell</b> issue cycle (<c>DefinitionId = "desktop-issue-cycle"</c>), driven
/// step by step through the gateway's <c>/internal/brain/v1/*</c> hop:
/// <c>plan → implement (optional fan-out) → verify ⇄ repair → sync → review → accept → push → open_pull_request → merge → complete</c>.
/// Its steps, wiring and policy values live in <c>flows/brain/definitions/desktop-issue-cycle/*.json</c>;
/// the transitions live in <see cref="DesktopCyclePolicy"/>.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class DesktopIssueCycleWorkflow : DesktopCycleWorkflowBase
{
    public const string WorkflowDefinitionId = DesktopCyclePolicy.RootWorkflowId;
    protected override string FlowId => WorkflowDefinitionId;
}

/// <summary>
/// One fanned-out part of a <see cref="DesktopIssueCycleWorkflow"/>
/// (<c>DefinitionId = "desktop-subtask"</c>): <c>implement → verify ⇄ repair → complete</c>.
/// Child-only: the bridge starts it at fan-out and refuses it as a root workflow.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class DesktopSubtaskWorkflow : DesktopCycleWorkflowBase
{
    public const string WorkflowDefinitionId = DesktopCyclePolicy.ChildWorkflowId;
    protected override string FlowId => WorkflowDefinitionId;
}

/// <summary>The workflow inputs the bridge hands every Desktop flow.</summary>
public abstract class DesktopCycleWorkflowBase : BrainFlowWorkflow
{
    /// <summary>Workflow input: the wire <c>IssueContext</c> JSON.</summary>
    public const string InputIssueJson = "issueJson";

    /// <summary>Workflow input: negotiated client protocol version (<c>v1</c> | <c>v2</c> | <c>v3</c>).</summary>
    public const string InputProtocolVersion = "protocolVersion";

    /// <summary>Workflow input: the client declared <see cref="BrainCell.BrainCellCapabilities.Acceptance"/> (bool).</summary>
    public const string InputAcceptanceSupported = "acceptanceSupported";
}
