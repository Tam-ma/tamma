using Elsa.Workflows;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// What a wait is for (<c>purpose</c>), beside its kind: the client's rule for who may answer needs it. A wait without one,
/// such as one that was opened before this field, or a value the client does not know, is the person's.
/// </summary>
public static class WaitPurposes
{
    /// <summary>Somebody allows an action, or accepts a document or the work.</summary>
    public const string Approval = "approval";

    /// <summary>The run cannot get further by itself: something failed, is missing or is stuck.</summary>
    public const string TechnicalStop = "technical_stop";

    /// <summary>Something only an answer can settle.</summary>
    public const string Question = "question";

    /// <summary>Set to the open wait's purpose. A property, so no flow version needs a change for it.</summary>
    public const string Property = "Tamma:BrainCell:WaitPurpose";

    public static bool IsKnown(string? purpose) => purpose is Approval or TechnicalStop or Question;

    /// <summary>Puts the open wait's purpose on the run, or takes the last one's off.</summary>
    public static void SetOnWait(ActivityExecutionContext context, string? purpose)
    {
        if (IsKnown(purpose)) context.WorkflowExecutionContext.Properties[Property] = purpose!;
        else context.WorkflowExecutionContext.Properties.Remove(Property);
    }
}

/// <summary>
/// The actions of the client's action matrix that an option of a wait stands for (<c>options[].action_key</c>). An option
/// without one is the person's. Where the cell cannot tell which of two actions it is, it names the one with the higher level.
/// </summary>
public static class WaitActions
{
    public const string AcceptPlan = "doc.accept.plan";
    public const string AcceptReview = "doc.accept.review";
    public const string AcceptDiagnosis = "doc.accept.diagnosis";
    public const string Commit = "git.commit";
    public const string Push = "git.push";
    public const string MergeLocal = "git.merge.local";
    public const string OpenPullRequest = "forge.pr.create";

    /// <summary>The cell does not know the target branch, so never <c>forge.pr.merge.non_default</c>.</summary>
    public const string Merge = "forge.pr.merge.default";

    public const string RepoCommit = "repo.commit";

    /// <summary>The cell does not know the branch, so never <c>repo.push</c>.</summary>
    public const string RepoPush = "git.push.default";

    /// <summary>The cell is not told whether a proposal takes files out of Git, so never <c>repo.ignore.add</c>.</summary>
    public const string RepoHygiene = "repo.untrack";
}
