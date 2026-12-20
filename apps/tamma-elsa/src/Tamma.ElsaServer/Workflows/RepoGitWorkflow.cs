using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// <c>DefinitionId = "git-commit-push"</c> (contract v1): <c>stage → hygiene-check → approve → commit → push → report</c>.
/// A staged secret ends the run as <c>blocked-secret</c> before approval. Every step except
/// <c>approve</c> runs on the client that holds the checkout; the cell sees step ids,
/// outcomes and counts only. Started through the brain-cell bridge (protocol v2).
/// Steps and wiring live in <c>flows/brain/definitions/git-commit-push/*.json</c>.
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[]
{
    typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity),
})]
public class GitCommitPushWorkflow : RepoGitWorkflowBase
{
    public const string WorkflowDefinitionId = RepoGitPolicy.GitCommitPushId;
    protected override string FlowId => WorkflowDefinitionId;
}

/// <summary>
/// <c>repo-hygiene</c> (contract v1): <c>hygiene-check → propose → approve → apply → report</c>.
/// Proposes <c>.gitignore</c> additions and files to untrack, applies them after approval,
/// and never rewrites history. Steps and wiring live in <c>flows/brain/definitions/repo-hygiene/*.json</c>.
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[]
{
    typeof(WaitForDesktopStepActivity), typeof(WaitForHumanResponseActivity),
})]
public class RepoHygieneWorkflow : RepoGitWorkflowBase
{
    public const string WorkflowDefinitionId = RepoGitPolicy.RepoHygieneId;
    protected override string FlowId => WorkflowDefinitionId;
}

/// <summary>A loop over one client step or one human approval, then report (see <see cref="RepoGitPolicy"/>).</summary>
public abstract class RepoGitWorkflowBase : BrainFlowWorkflow
{
    /// <summary>Workflow output: the typed outcome string.</summary>
    public const string OutcomeOutput = "outcome";
}
