using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Desktop debugging: intake → gather → reproduce → hypothesize → experiment → root cause → fix → verify → review. Desktop pool only.
/// Its steps, wiring and policy values live in <c>flows/brain/definitions/desktop-debug/*.json</c>;
/// the transitions live in <see cref="DesktopDebugPolicy"/>.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class DesktopDebugWorkflow : BrainFlowWorkflow
{
    public const string WorkflowDefinitionId = DesktopDebugPolicy.WorkflowId;
    protected override string FlowId => WorkflowDefinitionId;
}
