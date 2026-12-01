namespace Tamma.Core.Requirements;

/// <summary>
/// Which issue comments count as answers to Tamma's clarifying questions. An answer becomes
/// the requirement that drives planning and code, so it must come from someone allowed to
/// define the work, and it must say something.
/// <list type="bullet">
///   <item><b>Who:</b> the issue author, or a repo collaborator with write access or more
///   (on GitHub, <c>author_association</c> OWNER / MEMBER / COLLABORATOR). Everyone else is
///   ignored, so a drive-by comment on a public repo cannot inject requirements or burn the
///   wait.</item>
///   <item><b>What:</b> at least <see cref="MinimumAnswerCharacters"/> letters or digits.
///   "+1", emoji-only and "ok thanks" do not end the wait.</item>
/// </list>
/// </summary>
public static class IssueReplyPolicy
{
    /// <summary>Letters and digits an answer needs (markers and markup excluded).</summary>
    public const int MinimumAnswerCharacters = 10;

    private static readonly HashSet<string> TrustedAssociations = new(StringComparer.OrdinalIgnoreCase)
    {
        "OWNER", "MEMBER", "COLLABORATOR",
    };

    /// <summary>Whether the comment has answer content.</summary>
    public static bool IsSubstantive(string? body)
    {
        if (string.IsNullOrWhiteSpace(body)) return false;
        var text = body
            .Replace(TammaCommentMarker.Value, string.Empty, StringComparison.Ordinal)
            .Replace(TammaCommentMarker.ClarifyAnchor, string.Empty, StringComparison.Ordinal);
        return text.Count(char.IsLetterOrDigit) >= MinimumAnswerCharacters;
    }

    /// <summary>GitHub author associations trusted to answer without a permission lookup.</summary>
    public static bool IsTrustedAssociation(string? association)
        => association is not null && TrustedAssociations.Contains(association);

    /// <summary>Whether <paramref name="commenter"/> opened the issue.</summary>
    public static bool IsIssueAuthor(string? commenter, string? issueAuthor)
        => !string.IsNullOrWhiteSpace(commenter) && !string.IsNullOrWhiteSpace(issueAuthor)
           && string.Equals(commenter, issueAuthor, StringComparison.OrdinalIgnoreCase);
}
