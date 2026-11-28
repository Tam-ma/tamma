using Microsoft.Extensions.DependencyInjection.Extensions;
using Tamma.Api.Services.Billing;
using Tamma.Api.Services.PlatformTasks;
using Tamma.Api.Services.PromptStore;

namespace Tamma.Api.Extensions;

/// <summary>
/// Story 35-3 (AC12) — mode-gated DI registration for BYOK-aware usage metering,
/// Stripe meter-event batch flushing, and hourly Stripe reconciliation.
///

/// handlers and NO metering services are registered, and
/// <c>GET /api/v1/billing/usage</c> is unmapped (zero Stripe coupling).</para>
/// </summary>
public static class BillingUsageServiceCollectionExtensions
{
    public static IServiceCollection AddBillingUsageMetering(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<BillingUsageOptions>()
            .Configure(opts =>
                configuration.GetSection(BillingUsageOptions.SectionName).Bind(opts));

        services.TryAddSingleton<TimeProvider>(TimeProvider.System);
        services.TryAddScoped<IUsageMeteringService, UsageMeteringService>();
        services.AddPlatformTaskHandler<MeterEventFlushTaskHandler>();
        services.AddPlatformTaskHandler<UsageReconciliationTaskHandler>();

        return services;
    }

}
