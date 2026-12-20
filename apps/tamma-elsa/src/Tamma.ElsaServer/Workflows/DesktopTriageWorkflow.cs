using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Desktop triage: mark → context → ambiguity (ask, no deadline) → decision (panel review) → split → tamma: labels, one client step at a time. Triage never starts work on the issue.
/// Its steps, wiring and policy values live in <c>flows/brain/definitions/desktop-triage/*.json</c>;
/// the transitions live in <see cref="DesktopTriagePolicy"/>.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class DesktopTriageWorkflow : BrainFlowWorkflow
{
    public const string WorkflowDefinitionId = DesktopTriagePolicy.WorkflowId;
    protected override string FlowId => WorkflowDefinitionId;
}
