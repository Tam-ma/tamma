using Tamma.Core.Git;

namespace Tamma.Api.Services.Access;

/// <summary>
/// What a stored record says about its repository: the ones it names, that it has none, or that it
/// can't tell. A person needs access to every one it names; one that can't tell is for admins and owners.
/// </summary>
public sealed record RepositoryScope(IReadOnlyList<string> Names, bool CannotTell = false)
{
    public static readonly RepositoryScope None = new([]);
    public static readonly RepositoryScope Unknown = new([], CannotTell: true);

    /// <summary>The one name to pass on, or null.</summary>
    public string? First => Names.Count > 0 ? Names[0] : null;
}

/// <summary>The repository a stored id or name is about. The one place that reads it, for every access check.</summary>
public static class RepositoryNames
{
    /// <summary>The longest name saved with a document.</summary>
    public const int MaxLength = 255;

    private const string TechDebt = "techdebt:";
    private static readonly string[] Generated = ["backlog:", "roadmap:", "sprint:"];

    /// <summary>
    /// The <c>owner/repo</c> an issue id starts with, or null when it names none (<c>TAM-42</c>).
    /// Reads every form the workflows write: <c>owner/repo#12</c>, <c>owner/repo#12#task-creation</c>,
    /// <c>owner/repo:source:title</c>, <c>techdebt:owner/repo#12</c>, <c>owner/repo@sha@diff</c> and
    /// <c>host|owner/repo#12</c>.
    /// </summary>
    public static string? InIssue(string? issueId)
    {
        if (string.IsNullOrWhiteSpace(issueId)) return null;
        var text = issueId.Trim();
        if (text.StartsWith(TechDebt, StringComparison.OrdinalIgnoreCase)) text = text[TechDebt.Length..];
        var host = text.IndexOfAny(['|', '/', '#']);
        if (host >= 0 && text[host] == '|') text = text[(host + 1)..];
        var end = text.IndexOfAny(['#', ':']);
        var name = (end < 0 ? text : text[..end]).Trim();
        var version = name.IndexOf('@', name.LastIndexOf('/') + 1);
        if (version >= 0) name = name[..version];
        return IsFullName(name) ? name : null;
    }

    /// <summary>
    /// Whether the id was made from a repository's name in a way the name can't be read back from
    /// (<c>backlog:acme-shop:q1</c>). One made without a repository has <c>_</c> there.
    /// </summary>
    public static bool IsMadeFromARepository(string? issueId)
    {
        if (issueId?.Trim() is not { } text || !Generated.Any(g => text.StartsWith(g, StringComparison.OrdinalIgnoreCase))) return false;
        var parts = text.Split(':');
        return parts[1].Trim() is not ("" or "_");
    }

    /// <summary>
    /// The full name in a repository reference (a name or a URL). Empty for an empty one; text that
    /// holds no full name comes back as it is, and is then a repository nobody can tell.
    /// </summary>
    public static string? Read(string? repository)
    {
        if (repository is null) return null;
        var text = repository.Trim();
        if (text.Length == 0 || IsFullName(text) && text.Count(c => c == '/') == 1) return Bounded(text);
        var key = RepositoryName.Key(text);
        var path = key[(key.IndexOf('|') + 1)..];
        return Bounded(IsFullName(path) ? path : text);

        static string Bounded(string name) => name.Length <= MaxLength ? name : "?";
    }

    /// <summary>Whether the text is a full name (<c>owner/repo</c>, or <c>group/subgroup/repo</c>), not a short name or a URL.</summary>
    public static bool IsFullName(string? name) =>
        name is not null && !name.Contains("://", StringComparison.Ordinal)
        && name.Split('/') is { Length: > 1 } parts && !parts.Any(string.IsNullOrWhiteSpace);

    /// <summary>What a saved name and an issue id say together.</summary>
    public static RepositoryScope Scope(string? repository, string? issueId)
    {
        var name = Read(repository);
        var names = new[] { name, InIssue(issueId) }.Where(IsFullName).Select(n => n!).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return names.Count > 0 ? new RepositoryScope(names)
            : !string.IsNullOrEmpty(name) || IsMadeFromARepository(issueId) ? RepositoryScope.Unknown
            : RepositoryScope.None;
    }
}
