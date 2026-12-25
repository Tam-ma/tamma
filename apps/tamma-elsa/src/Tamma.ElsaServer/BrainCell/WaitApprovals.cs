using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Which option of a coded flow's wait approves what it asks about (<see cref="WaitOption.Approves"/>). A catalog flow's
/// routes say it, so the run marks those itself.
/// </summary>
public static class WaitApprovals
{
    private const string Approve = "approve";

    /// <summary>Only <c>approve</c>, and only where the wait asks for an approval: an action or a plan. An escalation asks how to go on.</summary>
    public static IReadOnlyList<DesktopWaitOption>? Mark(DesktopStepDirective wait)
        => wait.WaitKind is not ("action_approval" or "plan_decision") ? wait.Options
            : wait.Options?.Select(o => string.Equals(o.Id, Approve, StringComparison.Ordinal)
                // The options of the repo-git flows are in their definition, so their action is put on here.
                ? o with { Approves = true, ActionKey = o.ActionKey ?? (RepoGitPolicy.IsApprovalAction(wait.ActionKey) ? wait.ActionKey : null) }
                : o with { Approves = false }).ToList();
}
