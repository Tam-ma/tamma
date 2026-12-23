namespace Tamma.Api.Services.Access;

/// <summary>The repository a stored id is about. The one place that reads it, for every access check.</summary>
public static class RepositoryNames
{
    /// <summary>
    /// The <c>owner/repo</c> an issue id starts with, or null when it names none (<c>TAM-42</c>).
    /// Reads every form the workflows write: <c>owner/repo#12</c>, <c>owner/repo#12#task-creation</c>
    /// and <c>owner/repo:source:title</c>.
    /// </summary>
    public static string? InIssue(string? issueId)
    {
        if (string.IsNullOrWhiteSpace(issueId)) return null;
        var end = issueId.IndexOfAny(['#', ':']);
        var name = (end < 0 ? issueId : issueId[..end]).Trim();
        return IsFullName(name) ? name : null;
    }

    /// <summary>Whether the text is a full name (<c>owner/repo</c>, or <c>group/subgroup/repo</c>), not a short name or a URL.</summary>
    public static bool IsFullName(string? name) =>
        name is not null && !name.Contains("://", StringComparison.Ordinal)
        && name.Split('/') is { Length: > 1 } parts && !parts.Any(string.IsNullOrWhiteSpace);
}
