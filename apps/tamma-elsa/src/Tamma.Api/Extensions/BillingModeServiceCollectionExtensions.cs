using Microsoft.Extensions.DependencyInjection.Extensions;
using Tamma.Api.Services.Billing;
using Tamma.Api.Services.Pricing;

namespace Tamma.Api.Extensions;

/// <summary>
/// Story 35-2 — registers <see cref="IBillingModeTagger"/> as
/// <see cref="BillingModeTagger"/> to read the 34-3 owner and reconcile 32-3's
/// credential source. The owner reader
/// (<see cref="ITenantProviderBillingResolver"/>) is registered by
/// <c>AddUsagePricingEngine</c>; a <see cref="ServiceCollectionDescriptorExtensions.TryAddScoped{TService,TImplementation}"/>
/// here keeps it available even if that extension has not run yet.
/// </summary>
public static class BillingModeServiceCollectionExtensions
{
    public static IServiceCollection AddBillingModeTagging(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        // The 34-3 owner reader (Reader A also uses it). Idempotent.
        services.TryAddScoped<ITenantProviderBillingResolver, TenantProviderBillingResolver>();

        services.TryAddScoped<IBillingModeTagger, BillingModeTagger>();

        return services;
    }

}
