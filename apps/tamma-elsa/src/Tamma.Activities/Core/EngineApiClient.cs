using System.Net;
using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;

namespace Tamma.Activities.Core;

/// <summary>
/// The HTTP client for the engine's calls to the API: it carries the service key
/// (<see cref="TammaEngineAuthHandler"/>) and names the organization the call is for.
/// </summary>
public static class EngineApiClient
{
    public const string Name = "tamma-engine";

    /// <summary>Registers the client. It follows no redirect: an answer that points elsewhere is a failed call.</summary>
    public static IHttpClientBuilder AddEngineApiClient(this IServiceCollection services)
    {
        services.AddTransient<TammaEngineAuthHandler>();
        return services.AddHttpClient(Name)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = DecompressionMethods.All })
            .AddHttpMessageHandler<TammaEngineAuthHandler>();
    }

    /// <summary>A client for the organization of the current run.</summary>
    public static HttpClient ForRun(IHttpClientFactory factory, ActivityExecutionContext context)
        => ForTenant(factory, RunTenant.Resolve(context)?.ToString("D"));

    public static HttpClient ForTenant(IHttpClientFactory factory, string? tenantId)
    {
        var client = factory.CreateClient(Name);
        client.DefaultRequestHeaders.Remove("X-Tenant-Id");
        if (!string.IsNullOrWhiteSpace(tenantId))
            client.DefaultRequestHeaders.TryAddWithoutValidation("X-Tenant-Id", tenantId.Trim());
        return client;
    }

    /// <summary>
    /// The organization a call is for: the run's own. <paramref name="input"/>, an activity's tenant input,
    /// counts only for a run that has none.
    /// </summary>
    public static string? TenantOf(ActivityExecutionContext context, string? input)
    {
        var given = EventPersistenceMiddleware.CoerceTenantId(input?.Trim());
        if (RunTenant.Resolve(context) is not Guid run) return given?.ToString("D");
        if (!string.IsNullOrWhiteSpace(input) && given != run)
            context.GetService<ILoggerFactory>()?.CreateLogger(typeof(EngineApiClient)).LogWarning("The tenant input of {Activity} is not the run's organization; the run's is used", context.Activity.Type);
        return run.ToString("D");
    }

    /// <summary>The run's repository (owner/name), as its workflow keeps it, or null.</summary>
    public static string? RepositoryOf(ActivityExecutionContext context)
    {
        var name = context.GetVariable<object?>("Repository")?.ToString()?.Trim();
        return string.IsNullOrEmpty(name) ? null : name;
    }
}
