using Elsa.Workflows;

namespace Tamma.Activities.Core;

/// <summary>
/// The HTTP client for the engine's calls to the API: it carries the service key
/// (<see cref="LlmCall.TammaEngineAuthHandler"/>) and names the organization the call is for.
/// </summary>
public static class EngineApiClient
{
    public const string Name = "tamma-engine";

    /// <summary>A client for the organization of the current run.</summary>
    public static HttpClient ForRun(IHttpClientFactory factory, ActivityExecutionContext context)
        => ForTenant(factory, RunTenant.Resolve(context)?.ToString("D"));

    public static HttpClient ForTenant(IHttpClientFactory factory, string? tenantId)
    {
        var client = factory.CreateClient(Name);
        if (!string.IsNullOrWhiteSpace(tenantId))
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Tenant-Id", tenantId.Trim());
        return client;
    }
}
