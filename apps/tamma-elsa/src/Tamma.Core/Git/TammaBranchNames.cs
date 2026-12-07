namespace Tamma.Core.Git;

/// <summary>
/// The branch-name prefixes Tamma owns. New branches use <see cref="Prefix"/>
/// (<c>tamma/</c>). Branches made before the switch use <c>adl/</c> and are still
/// recognised wherever Tamma reads branch names (branch-cleanup).
/// </summary>
public static class TammaBranchNames
{
    /// <summary>The prefix for every new Tamma branch.</summary>
    public const string Prefix = "tamma/";

    /// <summary>The prefix Tamma used before <see cref="Prefix"/>. Read only.</summary>
    public const string LegacyPrefix = "adl/";

    /// <summary>All prefixes that mark a branch as Tamma's.</summary>
    public static readonly IReadOnlyList<string> KnownPrefixes = [Prefix, LegacyPrefix];

    /// <summary>True when <paramref name="branchName"/> starts with a Tamma prefix and has
    /// something after it.</summary>
    public static bool IsTammaBranch(string? branchName)
        => !string.IsNullOrWhiteSpace(branchName)
           && KnownPrefixes.Any(p => branchName.Length > p.Length
                                     && branchName.StartsWith(p, StringComparison.Ordinal));

    /// <summary>The issue number a Tamma branch was made for (<c>tamma/42-title</c> → 42),
    /// or null when the name does not carry one.</summary>
    public static int? IssueNumber(string? branchName)
    {
        if (!IsTammaBranch(branchName)) return null;
        var prefix = KnownPrefixes.First(p => branchName!.StartsWith(p, StringComparison.Ordinal));
        var rest = branchName![prefix.Length..];
        var dash = rest.IndexOf('-');
        var digits = dash < 0 ? rest : rest[..dash];
        return int.TryParse(digits, System.Globalization.NumberStyles.None,
            System.Globalization.CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }
}
