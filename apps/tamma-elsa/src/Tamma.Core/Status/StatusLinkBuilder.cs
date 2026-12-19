namespace Tamma.Core.Status;

/// <summary>
/// The SaaS equivalent of Desktop's <c>desktop_link</c>: a full link for every source the job
/// reads. A link opens a page of the user dashboard (<c>packages/dashboard-user</c>) that a plain
/// tenant member can open and that shows the thing the claim names. It is NOT a JSON API route:
/// the API has no cookie sign-in, so a browser opening an API route gets a 401.
///
/// <para>The link kinds, and the dashboard route each one targets (the contract test
/// <c>StatusLinkRoutesTests</c> pins every one against <c>App.tsx</c>, the member guards, and the
/// API routes the page reads):
/// <list type="bullet">
///   <item><see cref="Task"/> → <c>/tasks?session={guid}</c> — the member's own task inbox, row highlighted.</item>
///   <item><see cref="Conversation"/> → <c>/chat?conversation={guid}</c> — the member's own conversation.</item>
///   <item><see cref="Event"/> → <c>/events/{sequence}</c> — one recorded event of the tenant.</item>
/// </list></para>
///
/// <para>The base is the customer dashboard URL (<c>Dashboard:CustomerUrl</c>, falling back to
/// <c>Dashboard:Url</c>), never the webhook ingress base <c>Tamma:PublicBaseUrl</c>. With no
/// absolute base the links are rooted dashboard paths, which the dashboard chat resolves on its
/// own origin. Every id is parsed or escaped, so a value taken from a stored record can never add
/// path, query or fragment parts.</para>
/// </summary>
public sealed class StatusLinkBuilder
{
    /// <summary>Dashboard route patterns this builder can emit (the contract test checks each).</summary>
    public static IReadOnlyList<string> DashboardRoutePatterns { get; } =
        ["/tasks", "/chat", "/events/:sequence"];

    private readonly string _base;

    public StatusLinkBuilder(string? dashboardBaseUrl)
    {
        _base = string.Empty;
        if (!string.IsNullOrWhiteSpace(dashboardBaseUrl)
            && Uri.TryCreate(dashboardBaseUrl.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            _base = uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/');
            IsAbsolute = true;
        }
    }

    /// <summary>True when links carry scheme and host.</summary>
    public bool IsAbsolute { get; }

    /// <summary>A decision / approval card in the member's Task View.</summary>
    public string Task(Guid sessionId) => $"{_base}/tasks?session={sessionId:D}";

    /// <summary>One chat conversation (the caller's own).</summary>
    public string Conversation(Guid conversationId) => $"{_base}/chat?conversation={conversationId:D}";

    /// <summary>One recorded event, by its sequence number.</summary>
    public string Event(long sequence)
    {
        if (sequence < 1)
            throw new ArgumentOutOfRangeException(nameof(sequence), "An event sequence number is positive.");
        return $"{_base}/events/{sequence.ToString(System.Globalization.CultureInfo.InvariantCulture)}";
    }
}
