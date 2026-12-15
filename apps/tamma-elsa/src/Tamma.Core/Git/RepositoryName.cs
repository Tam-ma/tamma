namespace Tamma.Core.Git;

/// <summary>
/// One reading of a repository reference, so every place that compares or keys on a repository
/// agrees: an <c>owner/repo</c> full name, a browser or clone URL
/// (<c>https://github.com/owner/repo.git</c>, <c>http://gitea:3000/owner/repo</c>), a scheme-less
/// URL (<c>github.com/owner/repo</c>) or an scp-like remote (<c>git@host:owner/repo.git</c>) all
/// are read by one set of rules.
/// <list type="bullet">
/// <item><see cref="Same"/> and <see cref="Key"/> are strict: host, port and full path count, so
/// two repositories are never mixed. Use them to compare and to name.</item>
/// <item><see cref="Normalize"/> collapses to the last two path parts (<c>owner/repo</c>), as the
/// mediation endpoints take two path segments. Use it only to build those paths: two
/// repositories can collapse to the same value.</item>
/// </list>
/// </summary>
public static class RepositoryName
{
    /// <summary>
    /// <c>owner/repo</c> (the last two path parts), with the input's case; empty for an empty
    /// input. For mediation endpoint paths only; never to compare (see <see cref="Same"/>).
    /// </summary>
    public static string Normalize(string? repository)
    {
        var (_, _, path) = Parse(repository);
        var segments = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
        return segments.Length >= 2 ? $"{segments[^2]}/{segments[^1]}" : path;
    }

    /// <summary>The host a bare <c>owner/repo</c> is taken to live on.</summary>
    public const string DefaultHost = "github.com";

    /// <summary>
    /// A key for names, locks and lookups: equal exactly when <see cref="Same"/> says so. It is
    /// <c>host|path</c>: the host (lower case, as given, with a port only when it is not the
    /// scheme's own) and the full path (nested groups don't collapse), lower case. The host part
    /// is empty for a bare name and for <see cref="DefaultHost"/>, the one allowed alias; the
    /// separator keeps <c>https://git/acme/app</c> apart from the bare <c>git/acme/app</c>.
    /// </summary>
    public static string Key(string? repository)
    {
        var (host, path) = Identity(repository);
        if (path.Length == 0) return "";
        return $"{(host is null || host == DefaultHost ? "" : host)}|{path}";
    }

    /// <summary>
    /// Whether two references are the same repository. Strict, so two repositories are never
    /// mixed (a deploy history, a sweep lock): the full path must match (any case), and so must
    /// the host when both sides name one. A host is compared as given, in lower case (so
    /// <c>www.git.example</c> is not <c>git.example</c>), and a port that is the scheme's own
    /// (443 for https, 80 for http, 22 for ssh and scp-like remotes, 9418 for git) is dropped. A
    /// bare <c>owner/repo</c> matches only a bare name or a URL on <see cref="DefaultHost"/>. Empty
    /// names nothing.
    /// </summary>
    public static bool Same(string? a, string? b)
    {
        var x = Key(a);
        return x.Length > 0 && x == Key(b);
    }

    /// <summary>The lower-case host (port kept unless it is the scheme's own; null when none is named) and full path.</summary>
    private static (string? Host, string Path) Identity(string? repository)
    {
        var (scheme, host, path) = Parse(repository);
        host = string.IsNullOrWhiteSpace(host) ? null : WithoutDefaultPort(host.Trim().ToLowerInvariant(), scheme);
        return (host, path.ToLowerInvariant());
    }

    /// <summary>
    /// The one reading behind <see cref="Normalize"/> and <see cref="Key"/>: the scheme (lower
    /// case; <c>ssh</c> for an scp-like remote), the host as given (null when none is named) and the
    /// path with its case, with no <c>.git</c> and no empty parts. An <c>@</c> in the path is part
    /// of the name (<c>team@east/app</c>), never cut off. Never throws.
    /// </summary>
    private static (string? Scheme, string? Host, string Path) Parse(string? repository)
    {
        if (string.IsNullOrWhiteSpace(repository)) return (null, null, "");
        var value = repository.Trim();
        string? host = null;
        string? scheme = null;
        var schemeIdx = value.IndexOf("://", StringComparison.Ordinal);
        if (schemeIdx >= 0)
        {
            scheme = value[..schemeIdx].ToLowerInvariant();
            value = value[(schemeIdx + 3)..];
            var at = value.IndexOf('@');
            var slash = value.IndexOf('/');
            if (at >= 0 && (slash < 0 || at < slash)) value = value[(at + 1)..]; // user@host
            slash = value.IndexOf('/');
            host = slash >= 0 ? value[..slash] : value;
            value = slash >= 0 ? value[(slash + 1)..] : "";
        }
        else if (TrySplitScp(value, out var scpHost, out var scpPath))
        {
            scheme = "ssh";
            host = scpHost;
            value = scpPath;
        }
        else
        {
            // A scheme-less URL: a first part with a dot or a port is a host, not an owner.
            var parts = value.Trim('/').Split('/', 2);
            if (parts.Length == 2 && (parts[0].Contains('.') || parts[0].Contains(':')))
            {
                host = parts[0];
                value = parts[1];
            }
        }

        value = value.Trim('/');
        if (value.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) value = value[..^4];
        return (scheme, host, string.Join('/', value.Split('/', StringSplitOptions.RemoveEmptyEntries)));
    }

    /// <summary>
    /// An scp-like remote, <c>[user@]host:path</c>. A <c>user@</c> counts only before the first
    /// <c>:</c> and <c>/</c>. The host ends at the first <c>:</c>, or for an IPv6 host
    /// (<c>git@[2001:db8::1]:owner/repo</c>) at the <c>:</c> after the closing bracket, and no
    /// <c>/</c> comes before it. With no user, all digits after the colon (up to the next
    /// <c>/</c>) are a port, so <c>host:3000/owner/repo</c> is a scheme-less URL, not scp.
    /// </summary>
    private static bool TrySplitScp(string value, out string host, out string path)
    {
        host = path = "";
        var at = value.IndexOf('@');
        var hasUser = at >= 0 && value[..at].IndexOfAny([':', '/']) < 0;
        var rest = hasUser ? value[(at + 1)..] : value;
        int sep;
        if (rest.StartsWith('['))
        {
            var close = rest.IndexOf(']');
            if (close < 0 || close + 1 >= rest.Length || rest[close + 1] != ':') return false;
            sep = close + 1;
        }
        else
        {
            sep = rest.IndexOf(':');
            var slash = rest.IndexOf('/');
            if (sep <= 0 || (slash >= 0 && slash < sep)) return false;
        }
        host = rest[..sep];
        // A forge assumption: host:acme/app and host:/acme/app are one repository. Plain git
        // hands upload-pack a home-relative path for the first and an absolute one for the
        // second, but GitHub, GitLab, Gitea, Forgejo, Bitbucket and Azure DevOps treat them as
        // the same repository, and so must we, or git@gitea:acme/app stops matching
        // https://gitea/acme/app. A bare ssh server whose home directory holds a different
        // repository is not supported.
        path = rest[(sep + 1)..];
        if (!hasUser)
        {
            var slash = path.IndexOf('/');
            var head = slash >= 0 ? path[..slash] : path;
            if (head.Length > 0 && head.All(char.IsAsciiDigit)) return false; // host:3000/... is a port
        }
        return true;
    }

    private static string WithoutDefaultPort(string host, string? scheme)
    {
        var colon = host.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(host[(colon + 1)..], out var port)) return host;
        var own = scheme switch
        {
            "https" => 443,
            "http" => 80,
            "ssh" or "git+ssh" or "ssh+git" => 22,
            "git" => 9418,
            _ => -1,
        };
        return port == own ? host[..colon] : host;
    }
}
