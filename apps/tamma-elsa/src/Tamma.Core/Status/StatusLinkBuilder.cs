namespace Tamma.Core.Status;

/// <summary>
/// The SaaS equivalent of Desktop's <c>desktop_link</c>: a full link for every source the job
/// reads. Links are built from the configured public base URL (<c>Tamma:PublicBaseUrl</c>) and
/// point at member-readable API/dashboard routes of the SAME tenant. Every path segment is
/// escaped, so an id taken from a stored record can never add path, query or fragment parts.
/// Without a configured absolute http(s) base the links are rooted paths and
/// <see cref="IsAbsolute"/> is <c>false</c> (the answer then says so).
/// </summary>
public sealed class StatusLinkBuilder
{
    private readonly string _base;
    private readonly Guid _tenantId;

    public StatusLinkBuilder(string? publicBaseUrl, Guid tenantId)
    {
        _tenantId = tenantId;
        _base = string.Empty;
        if (!string.IsNullOrWhiteSpace(publicBaseUrl)
            && Uri.TryCreate(publicBaseUrl.Trim(), UriKind.Absolute, out var uri)
            && uri.Scheme is "http" or "https")
        {
            _base = uri.GetLeftPart(UriPartial.Authority) + uri.AbsolutePath.TrimEnd('/');
            IsAbsolute = true;
        }
    }

    /// <summary>True when links carry scheme and host.</summary>
    public bool IsAbsolute { get; }

    /// <summary>A pending or completed decision / approval card in the Task View.</summary>
    public string Task(Guid sessionId) => $"{_base}/api/tasks/{Seg(sessionId.ToString("D"))}";

    /// <summary>One chat conversation (the caller's own).</summary>
    public string Conversation(Guid conversationId) => $"{_base}/api/chat/conversations/{Seg(conversationId.ToString("D"))}";

    /// <summary>A workflow / agent run.</summary>
    public string Run(string runId) => $"{_base}/api/v1/runs/{Seg(runId)}";

    /// <summary>A recorded event, by type and sequence (the trail page starts just after it).</summary>
    public string Event(string eventType, long sequence) =>
        $"{_base}/api/v1/orgs/{_tenantId:D}/audit?action={Uri.EscapeDataString(eventType)}&cursor={sequence + 1}";

    /// <summary>The user's task inbox (used when a source has no better target).</summary>
    public string Inbox() => $"{_base}/tasks";

    private static string Seg(string value)
    {
        var escaped = Uri.EscapeDataString(value ?? string.Empty);
        // "." and ".." are unreserved, so they survive escaping and would be dot-segments.
        return escaped is "." or ".." ? escaped.Replace(".", "%2E") : escaped;
    }
}
