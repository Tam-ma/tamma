namespace Tamma.Core.Acceptance;

/// <summary>
/// The rules for closing a split parent (workflow <c>split-parent-acceptance</c>).
/// A split parent is never triaged or split again. When all its child issues are closed,
/// final acceptance runs on the parent against the parent's own criteria:
/// <list type="bullet">
///   <item>accepted → close the parent;</item>
///   <item>anything else → a person decides (final acceptance has already written the
///   gaps and <c>tamma:needs-human</c> on the issue). There is no rework round and no
///   new split;</item>
///   <item>no recorded result → <c>tamma:error</c> on the parent (fail closed).</item>
/// </list>
/// Pure, so tests can pin it.
/// </summary>
public static class SplitParentAcceptance
{
    /// <summary>The <c>WorkItem.Type</c> intake gives a split parent whose children are all closed.</summary>
    public const string WorkItemType = "split-parent";

    public const string Close = "close";
    public const string HandOff = "needs_human";
    public const string Fail = "error";

    /// <summary>What to do with the parent after final acceptance.</summary>
    public static string Route(string? decision, bool recorded)
    {
        if (!recorded) return Fail;
        return decision switch
        {
            FinalAcceptance.Accept => Close,
            FinalAcceptance.NeedsHuman => HandOff,
            // Gaps cannot happen (no revision budget is given); treat anything else as an error.
            _ => Fail,
        };
    }

    /// <summary>
    /// What the verifier is told in place of a diff: the children's changes are already on
    /// the base branch, so it checks each criterion against the code there.
    /// </summary>
    public static string ScopeNote(string? baseBranch)
    {
        var branch = string.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch;
        return $"This issue was split into smaller issues, and they are all closed. Their changes are already merged into `{branch}`, "
             + $"so there is no single diff. The checkout is `{branch}`: check each acceptance criterion against the code there.";
    }

    public const string ClosedComment =
        "✅ All the smaller issues this was split into are closed, and final acceptance passed. Closing this issue.";

    public static string ErrorComment(string? detail)
        => "⚠️ Tamma could not finish final acceptance for this split issue, so it stays open and is marked `tamma:error`."
           + (string.IsNullOrWhiteSpace(detail) ? "" : $"\n\n{detail.Trim()}")
           + "\n\nA person needs to check it.";
}
