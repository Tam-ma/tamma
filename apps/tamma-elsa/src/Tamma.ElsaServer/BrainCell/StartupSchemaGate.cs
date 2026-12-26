using System.Diagnostics.CodeAnalysis;
using System.Threading.Channels;
using Elsa.Mediator.Contracts;
using Elsa.Mediator.Middleware.Command;
using Elsa.Workflows.Runtime;
using Microsoft.Extensions.DependencyInjection;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Shared startup readiness gate so background execution (scheduled tasks, queued dispatches,
/// and bookmark queue processing) waits for claim-fence and seat-erasure schema setup while
/// HTTP requests keep returning 503 and <c>/health</c> remains reachable.
/// </summary>
public static class StartupSchemaReadiness
{
    public static bool IsReady(IRunClaimFence? claimFence, ISeatErasureStore? seatStore)
        => claimFence is not { IsReady: false } && seatStore is not { IsReady: false };

    public static bool IsReady(IServiceProvider sp)
        => sp.GetService<BrainCellOptions>() is { Enabled: false }
           || IsReady(sp.GetService<IRunClaimFence>(), sp.GetService<ISeatErasureStore>());

    public static async Task WaitAsync(IServiceProvider sp, CancellationToken ct)
    {
        if (sp.GetService<BrainCellOptions>() is { Enabled: false })
            return;
        if (sp.GetService<IRunClaimFence>() is { IsReady: false } fence)
            await fence.WaitUntilReadyAsync(ct).ConfigureAwait(false);
        if (sp.GetService<ISeatErasureStore>() is { IsReady: false } seatStore)
            await seatStore.WaitUntilReadyAsync(ct).ConfigureAwait(false);
    }
}

/// <summary>
/// Decorates Elsa's <see cref="ICommandsChannel"/> so enqueuing dispatches stays non-blocking
/// while the background worker waits until schema setup finishes before draining commands.
/// </summary>
internal sealed class SchemaGatedCommandsChannel(ICommandsChannel inner, IServiceProvider sp) : ICommandsChannel
{
    private readonly ChannelReader<CommandContext> _reader = new GatedReader(inner.Reader, sp);

    public ChannelWriter<CommandContext> Writer => inner.Writer;
    public ChannelReader<CommandContext> Reader => _reader;

    private sealed class GatedReader(ChannelReader<CommandContext> innerReader, IServiceProvider sp)
        : ChannelReader<CommandContext>
    {
        public override Task Completion => innerReader.Completion;

        public override bool TryRead([MaybeNullWhen(false)] out CommandContext item)
        {
            if (!StartupSchemaReadiness.IsReady(sp))
            {
                item = default;
                return false;
            }
            return innerReader.TryRead(out item);
        }

        public override async ValueTask<bool> WaitToReadAsync(CancellationToken cancellationToken = default)
        {
            await StartupSchemaReadiness.WaitAsync(sp, cancellationToken).ConfigureAwait(false);
            return await innerReader.WaitToReadAsync(cancellationToken).ConfigureAwait(false);
        }
    }
}

/// <summary>
/// Decorates Elsa's <see cref="IBookmarkQueueProcessor"/> so bookmark queue processing waits
/// until startup schema setup finishes.
/// </summary>
internal sealed class SchemaGatedBookmarkQueueProcessor(IBookmarkQueueProcessor inner, IServiceProvider sp)
    : IBookmarkQueueProcessor
{
    public async Task ProcessAsync(CancellationToken cancellationToken = default)
    {
        await StartupSchemaReadiness.WaitAsync(sp, cancellationToken).ConfigureAwait(false);
        await inner.ProcessAsync(cancellationToken).ConfigureAwait(false);
    }
}

public static class StartupSchemaGateExtensions
{
    /// <summary>
    /// Decorates Elsa's background command channel and bookmark queue processor so queued work
    /// waits for startup schema setup without adding hosted services or blocking HTTP startup.
    /// Call after <c>AddElsa</c>.
    /// </summary>
    public static IServiceCollection AddSchemaGatedBackgroundExecution(this IServiceCollection services)
    {
        Decorate<ICommandsChannel>(services, (inner, sp) => new SchemaGatedCommandsChannel(inner, sp));
        Decorate<IBookmarkQueueProcessor>(services, (inner, sp) => new SchemaGatedBookmarkQueueProcessor(inner, sp));
        return services;
    }

    private static void Decorate<TService>(
        IServiceCollection services,
        Func<TService, IServiceProvider, TService> wrap) where TService : class
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(TService));
        if (descriptor is null) return;
        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(
            typeof(TService),
            sp =>
            {
                var inner = descriptor switch
                {
                    { ImplementationInstance: TService i } => i,
                    { ImplementationFactory: { } f } => (TService)f(sp),
                    { ImplementationType: { } t } => (TService)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException($"{typeof(TService).Name} descriptor has no resolvable implementation."),
                };
                return wrap(inner, sp);
            },
            descriptor.Lifetime));
    }
}
