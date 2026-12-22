using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.PromptStore.Published;
using Tamma.FlowStore;

namespace Tamma.Api.Extensions;

/// <summary>
/// DI registration for the prompt store services. The parent will call
/// <see cref="AddPromptStoreServices"/> from <c>Program.cs</c> after merging the
/// parallel workstreams.
/// </summary>
public static class PromptStoreServiceCollectionExtensions
{
    /// <summary>
    /// Registers <see cref="PromptStoreService"/> and <see cref="PromptEventsService"/>
    /// as scoped services. Assumes <c>AddTammaData()</c> has already registered
    /// <c>IPromptRepository</c> and <c>IEventRepository</c>.
    /// </summary>
    public static IServiceCollection AddPromptStoreServices(this IServiceCollection services, IConfiguration configuration)
    {
        services.AddScoped<PromptStoreService>();
        services.AddScoped<PromptEventsService>();
        services.AddSingleton<IStoredPromptReader, StoredPromptReader>();
        // Story 27-2 — process-wide operating mode. Used by handlers that
        // need to pick between the user-scoped and tenant-scoped resolver
        // surfaces on PromptStoreService. Singleton because the value is
        // resolved from configuration once at startup and never changes
        // (CLAUDE.md "Operating Modes / Mode detection").

        // The prompts of the signed flow store, read with the cells' own settings.
        var store = BrainFlowStoreOptions.FromConfiguration(configuration);
        services.AddSingleton<PublishedPromptState>();
        services.TryAddSingleton<IKeptPrompts, PostgresKeptPrompts>();
        if (store.Missing.Count == 0) services.TryAddSingleton<IBrainFlowObjectStore>(_ => new RelayBrainFlowObjectStore(store));
        services.AddSingleton(sp => new PublishedPromptReader(store, sp.GetRequiredService<PublishedPromptState>(),
            sp.GetRequiredService<IKeptPrompts>(), sp.GetRequiredService<ILogger<PublishedPromptReader>>(), sp.GetService<IBrainFlowObjectStore>()));
        services.AddHostedService<PublishedPromptRefresher>();

        return services;
    }
}
