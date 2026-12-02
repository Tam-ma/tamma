namespace Tamma.Core.BranchSync;

/// <summary>What branch-sync does with a pull request, from the platform's mergeable state.</summary>
public enum BranchSyncAction
{
    /// <summary>Nothing to do: clean, unknown, or behind without the merge needing it.</summary>
    None,

    /// <summary>The platform says the branch must be updated before it can merge (GitHub <c>behind</c>).</summary>
    Update,

    /// <summary>The branch conflicts with its base (GitHub <c>dirty</c>, or mergeable == false).</summary>
    Conflict,
}

/// <summary>
/// The pure rules of branch-sync. No I/O; shared by the API (the platform update), the
/// engine (the workflow) and the push webhook (which PRs to sync).
/// </summary>
public static class BranchSyncDecision
{
    // Outcomes of the API's sync call.
    public const string UpToDate = "UpToDate";
    public const string Updated = "Updated";
    public const string Conflict = "Conflict";

    /// <summary>
    /// GitHub reports <c>behind</c> only when branch protection requires an up-to-date
    /// branch, so a behind branch is updated exactly when the merge needs it. <c>dirty</c>
    /// (or a confirmed <c>mergeable == false</c>) is a conflict. Everything else — clean,
    /// blocked, unstable, has_hooks, unknown — needs nothing; the merge itself still
    /// refuses a real conflict.
    /// </summary>
    public static BranchSyncAction Decide(bool? mergeable, string? mergeableState)
    {
        var state = mergeableState?.Trim().ToLowerInvariant();
        if (state == "dirty" || mergeable == false) return BranchSyncAction.Conflict;
        if (state == "behind") return BranchSyncAction.Update;
        return BranchSyncAction.None;
    }

    /// <summary>True once the platform has finished computing mergeability.</summary>
    public static bool IsKnown(bool? mergeable, string? mergeableState)
        => mergeable is not null
           || !(string.IsNullOrWhiteSpace(mergeableState)
                || string.Equals(mergeableState.Trim(), "unknown", StringComparison.OrdinalIgnoreCase));

    /// <summary>
    /// True when every author is a Tamma bot (<c>tamma…[bot]</c>, e.g. the runner's
    /// <c>tamma-agent[bot]</c>). An empty list is false: rebase only over commits we know
    /// are ours.
    /// </summary>
    public static bool AllByTamma(IEnumerable<string?> authorNames)
    {
        var any = false;
        foreach (var name in authorNames)
        {
            any = true;
            if (!IsTammaAuthor(name)) return false;
        }
        return any;
    }

    public static bool IsTammaAuthor(string? name)
    {
        var n = name?.Trim() ?? "";
        return n.StartsWith("tamma", StringComparison.OrdinalIgnoreCase)
               && n.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// True for a branch Tamma opened: <c>tamma/</c>, or the older <c>adl/</c> prefix.
    /// </summary>
    public static bool IsTammaBranch(string? branch)
    {
        var b = branch?.Trim() ?? "";
        return b.StartsWith("tamma/", StringComparison.Ordinal) || b.StartsWith("adl/", StringComparison.Ordinal);
    }

    /// <summary>The issue number in a Tamma branch name (<c>adl/42-title</c>,
    /// <c>tamma/42-title</c>), or 0.</summary>
    public static int IssueNumberFromBranch(string? branch)
    {
        var b = branch?.Trim() ?? "";
        var slash = b.IndexOf('/');
        if (slash < 0 || !IsTammaBranch(b)) return 0;
        var digits = new string(b[(slash + 1)..].TakeWhile(char.IsAsciiDigit).ToArray());
        return int.TryParse(digits, System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : 0;
    }

    /// <summary>
    /// The repo's branch-update setting from <c>.tamma/config.json</c>
    /// (<c>"branchUpdate": "merge" | "rebase"</c>). Anything but "rebase" is merge.
    /// </summary>
    public static bool WantsRebase(string? branchUpdate)
        => string.Equals(branchUpdate?.Trim(), "rebase", StringComparison.OrdinalIgnoreCase);
}

/// <summary>The outcomes the <c>branch-sync</c> workflow reports to its caller.</summary>
public static class BranchSyncOutcome
{
    /// <summary>Nothing changed.</summary>
    public const string UpToDate = "up_to_date";

    /// <summary>The platform updated the branch from its base; no conflicts.</summary>
    public const string Updated = "updated";

    /// <summary>An agent resolved the conflicts and pushed the merge.</summary>
    public const string Resolved = "resolved";

    /// <summary>A person must take over (unsure file, failed run, failed CI, platform error).</summary>
    public const string NeedsHuman = "needs_human";

    /// <summary>True when the branch moved, so tests must run again.</summary>
    public static bool Changed(string? outcome) => outcome is Updated or Resolved;

    /// <summary>True for an outcome the caller can carry on from.</summary>
    public static bool IsSynced(string? outcome) => outcome is UpToDate or Updated or Resolved;
}
