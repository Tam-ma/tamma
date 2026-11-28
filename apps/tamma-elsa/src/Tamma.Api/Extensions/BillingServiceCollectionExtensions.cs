using Microsoft.Extensions.DependencyInjection.Extensions;
using Tamma.Api.Services.Billing;
using Tamma.Api.Services.Billing.Tasks;
using Tamma.Api.Services.PlatformTasks;
using Tamma.Data.Repositories;

namespace Tamma.Api.Extensions;

/// <summary>
/// Story 35-1 — billing DI. Registers <see cref="IBillingProvider"/> as
/// <see cref="StripeBillingProvider"/>, plus the catalog reader, Stripe client
/// factory, options, and customer-create retry handler.
/// </summary>
public static class BillingServiceCollectionExtensions
{
    public static IServiceCollection AddTammaBilling(
        this IServiceCollection services, IConfiguration configuration)
    {
        ArgumentNullException.ThrowIfNull(services);
        ArgumentNullException.ThrowIfNull(configuration);

        services.AddOptions<BillingOptions>()
            .Configure(opts =>
                configuration.GetSection(BillingOptions.SectionName).Bind(opts));

        services.AddOptions<DunningOptions>()
            .Configure(opts =>
                configuration.GetSection(DunningOptions.SectionName).Bind(opts));

        services.TryAddSingleton<TimeProvider>(TimeProvider.System);

        // Catalog reader + Stripe client factory are mode-agnostic singletons
        // (the catalog is platform-global; the factory caches the resolved key
        // ONCE per process). The factory MUST be a singleton so its in-process key
        // cache and SemaphoreSlim gate live for the whole process — at a scoped
        // lifetime the key would be re-resolved every request and the gate would
        // be pointless. Lifetime-safe: the factory captures only the root
        // IServiceProvider + singletons (BillingOptions, IHostEnvironment, logger)
        // and lazily resolves the singleton IRuntimeSecretResolver — nothing scoped
        // is captured.
        services.TryAddSingleton<IBillingCatalog, BillingCatalog>();
        services.TryAddSingleton<IStripeServicesFactory, StripeClientFactory>();

        services.AddScoped<IBillingProvider, StripeBillingProvider>();

        // Story 35-8 (AC2, AC5, AC13) — invoice projection, dunning state machine,
        // and scheduled dunning-advance task handler.
        services.TryAddScoped<IPlatformQueuedTaskRepository, PlatformQueuedTaskRepository>();
        services.AddScoped<IInvoiceService, InvoiceService>();
        services.AddScoped<IDunningStateMachine, DunningStateMachine>();
        services.AddPlatformTaskHandler<DunningAdvanceTaskHandler>();

        // Retry handler for the non-blocking tenant-create hook.
        services.AddPlatformTaskHandler<CreateBillingCustomerTaskHandler>();

        // Story 35-4 — subscription lifecycle seam. The mirror updater is also
        // consumed by the 35-5 webhook handler (SubscriptionMirrorWebhookHandler),
        // so the mirror logic lives once.
        services.AddScoped<IBillingSubscriptionRepository, BillingSubscriptionRepository>();
        services.AddScoped<SubscriptionMirrorUpdater>();
        services.AddScoped<ISubscriptionService, SubscriptionService>();

        return services;
    }

}
