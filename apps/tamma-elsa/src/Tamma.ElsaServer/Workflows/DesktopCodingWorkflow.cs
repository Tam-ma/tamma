using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Desktop coding (TDD): design → red → red review → green → refactor → verify → self-review, one client step at a time. A child of desktop-issue-cycle in any pool; a root only in the Desktop pool.
/// Its steps, wiring and policy values live in <c>flows/brain/definitions/desktop-coding/*.json</c>;
/// the transitions live in <see cref="DesktopCodingPolicy"/>.
/// </summary>
[ResumeBehavior(
    ResumeMode.BookmarkSuspend,
    SuspendActivities = new[] { typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity) })]
public class DesktopCodingWorkflow : BrainFlowWorkflow
{
    public const string WorkflowDefinitionId = DesktopCodingPolicy.WorkflowId;
    protected override string FlowId => WorkflowDefinitionId;
}
