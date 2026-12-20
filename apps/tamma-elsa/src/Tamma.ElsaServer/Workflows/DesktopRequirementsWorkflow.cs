using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Desktop requirements gathering: questions with no deadline, then the requirements document for approval. Desktop pool only.
/// Its steps, wiring and policy values live in <c>flows/brain/definitions/desktop-requirements/*.json</c>;
/// the transitions live in <see cref="DesktopRequirementsPolicy"/>.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class DesktopRequirementsWorkflow : BrainFlowWorkflow
{
    public const string WorkflowDefinitionId = DesktopRequirementsPolicy.WorkflowId;
    protected override string FlowId => WorkflowDefinitionId;
}
