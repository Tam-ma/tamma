namespace Tamma.Core.Git;

/// <summary>
/// One reading of a repository reference, so every place that compares or keys on a repository
/// agrees: an <c>owner/repo</c> full name, a browser or clone URL
/// (<c>https://github.com/owner/repo.git</c>, <c>http://gitea:3000/owner/repo</c>), a scheme-less
/// URL (<c>github.com/owner/repo</c>) or an scp-like remote (<c>git@host:owner/repo.git</c>) all
/// read as <c>owner/repo</c>. The scheme, host, a trailing <c>.git</c> and outer slashes are
/// dropped, and the last two path segments are kept (a nested group collapses to its last part,
/// as the mediation endpoints take <c>owner/repo</c> as two segments).
/// </summary>
public static class RepositoryName
{
    /// <summary><c>owner/repo</c>, with the input's case; empty for an empty input.</summary>
    public static string Normalize(string? repository)
    {
        if (string.IsNullOrWhiteSpace(repository)) return string.Empty;
        var value = repository.Trim().TrimEnd('/');

        var schemeIdx = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            // Drop the scheme and the host (with any port), whatever the host looks like.
            value = value[(schemeIdx + 3)..];
            var firstSlash = value.IndexOf('/');
            value = firstSlash >= 0 ? value[(firstSlash + 1)..] : value;
        }
        else if (value.Contains(':') && value.Contains('@'))
        {
            // scp-like git remote: git@host:owner/repo.git
            value = value[(value.IndexOf(':') + 1)..];
        }

        value = value.Trim('/');
        if (value.EndsWith(".git", StringComparison.OrdinalIgnoreCase))
            value = value[..^4];

        var segments = value.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 ? $"{segments[^2]}/{segments[^1]}" : value;
    }

    /// <summary><see cref="Normalize"/>, lowercased: a key for names, locks and lookups.</summary>
    public static string Key(string? repository) => Normalize(repository).ToLowerInvariant();

    /// <summary>Whether two references name the same repository (any form, any case). Empty names nothing.</summary>
    public static bool Same(string? a, string? b)
    {
        var x = Normalize(a);
        return x.Length > 0 && string.Equals(x, Normalize(b), StringComparison.OrdinalIgnoreCase);
    }
}
