using System.Net;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The engine route a document lifecycle reads its tenant's acceptance rules from
/// (<c>GET /api/engine/acceptance-rules/{type}</c>). A test API that does not care about tenant
/// rules answers it with "no rule of its own", so the lifecycle uses the shipped default exactly as
/// before; a test API that answered anything else would make the lifecycle fall back and ask a
/// person to accept.
/// </summary>
internal static class TenantRulesRoute
{
    // The real route always sends a rules body, even for the shipped default; the API client
    // treats a reply without one as a failed read.
    public static readonly string SystemDefaultBody = System.Text.Json.JsonSerializer.Serialize(new
    {
        source = "system-default",
        rulesJson = Tamma.Core.Documents.Policy.AcceptanceRulesJson.Serialize(Tamma.Core.Documents.Policy.AcceptanceDefaults.Rules),
    });

    public static bool Matches(HttpRequestMessage request)
        => request.Method == HttpMethod.Get
           && request.RequestUri?.AbsolutePath.StartsWith("/api/engine/acceptance-rules/", StringComparison.Ordinal) == true;

    /// <summary>The "no rule of its own" answer for the rules route; null for any other request.</summary>
    public static HttpResponseMessage? SystemDefault(HttpRequestMessage request)
        => Matches(request)
            ? new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(SystemDefaultBody) }
            : null;
}
