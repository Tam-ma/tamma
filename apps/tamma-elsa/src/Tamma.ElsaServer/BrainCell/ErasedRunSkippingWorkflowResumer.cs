using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Decorates Elsa's <see cref="IWorkflowResumer"/> so a queued bookmark for a positively recognised
/// erased Brain run does not throw out of <c>BookmarkQueueProcessor</c> and hold up later items on
/// the page. Every other failure propagates unchanged so outer decorators (such as general queue
/// error handling) compose cleanly.
/// </summary>
public sealed class ErasedRunSkippingWorkflowResumer(
    IWorkflowResumer inner,
    IBookmarkStore bookmarkStore,
    ISeatErasureStore? seatStore,
    ILogger<ErasedRunSkippingWorkflowResumer>? logger = null) : IWorkflowResumer
{
    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
        => await inner.ResumeAsync<TActivity>(stimulus, options, cancellationToken).ConfigureAwait(false);

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, string? workflowInstanceId, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
    {
        if (await IsPositivelyErasedBrainRunAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false))
            return Array.Empty<RunWorkflowInstanceResponse>();
        try
        {
            return await inner.ResumeAsync<TActivity>(stimulus, workflowInstanceId, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            if (await IsPositivelyErasedBrainRunAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false))
            {
                LogSkipped(workflowInstanceId!);
                return Array.Empty<RunWorkflowInstanceResponse>();
            }
            throw;
        }
    }

    public async Task<RunWorkflowInstanceResponse?> ResumeAsync<TActivity>(
        string bookmarkId, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
    {
        var instId = await ResolveInstanceIdForBookmarkAsync(bookmarkId, cancellationToken).ConfigureAwait(false);
        if (await IsPositivelyErasedBrainRunAsync(instId, cancellationToken).ConfigureAwait(false))
            return null;
        try
        {
            return await inner.ResumeAsync<TActivity>(bookmarkId, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            instId ??= await ResolveInstanceIdForBookmarkAsync(bookmarkId, cancellationToken).ConfigureAwait(false);
            if (await IsPositivelyErasedBrainRunAsync(instId, cancellationToken).ConfigureAwait(false))
            {
                LogSkipped(instId!);
                return null;
            }
            throw;
        }
    }

    public async Task<RunWorkflowInstanceResponse?> ResumeAsync(
        string bookmarkId, IDictionary<string, object>? input = null, CancellationToken cancellationToken = default)
    {
        var instId = await ResolveInstanceIdForBookmarkAsync(bookmarkId, cancellationToken).ConfigureAwait(false);
        if (await IsPositivelyErasedBrainRunAsync(instId, cancellationToken).ConfigureAwait(false))
            return null;
        try
        {
            return await inner.ResumeAsync(bookmarkId, input, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            instId ??= await ResolveInstanceIdForBookmarkAsync(bookmarkId, cancellationToken).ConfigureAwait(false);
            if (await IsPositivelyErasedBrainRunAsync(instId, cancellationToken).ConfigureAwait(false))
            {
                LogSkipped(instId!);
                return null;
            }
            throw;
        }
    }

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync(
        ResumeBookmarkRequest request, CancellationToken cancellationToken = default)
    {
        var instId = !string.IsNullOrWhiteSpace(request.BookmarkId)
            ? await ResolveInstanceIdForBookmarkAsync(request.BookmarkId, cancellationToken).ConfigureAwait(false)
            : null;
        if (await IsPositivelyErasedBrainRunAsync(instId, cancellationToken).ConfigureAwait(false))
            return Array.Empty<RunWorkflowInstanceResponse>();
        try
        {
            return await inner.ResumeAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            if (await IsPositivelyErasedBrainRunAsync(instId, cancellationToken).ConfigureAwait(false))
            {
                LogSkipped(instId!);
                return Array.Empty<RunWorkflowInstanceResponse>();
            }
            throw;
        }
    }

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync(
        BookmarkFilter filter, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
    {
        var instId = !string.IsNullOrWhiteSpace(filter.WorkflowInstanceId)
            ? filter.WorkflowInstanceId
            : !string.IsNullOrWhiteSpace(filter.BookmarkId)
                ? await ResolveInstanceIdForBookmarkAsync(filter.BookmarkId, cancellationToken).ConfigureAwait(false)
                : null;

        if (await IsPositivelyErasedBrainRunAsync(instId, cancellationToken).ConfigureAwait(false))
        {
            LogSkipped(instId!);
            return Array.Empty<RunWorkflowInstanceResponse>();
        }

        try
        {
            return await inner.ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            if (await IsPositivelyErasedBrainRunAsync(instId, cancellationToken).ConfigureAwait(false))
            {
                LogSkipped(instId!);
                return Array.Empty<RunWorkflowInstanceResponse>();
            }

            // Stimulus-only filter matching both an erased Brain run and a live run: skip only positively erased Brain bookmarks.
            if (string.IsNullOrWhiteSpace(filter.WorkflowInstanceId) && string.IsNullOrWhiteSpace(filter.BookmarkId) && seatStore is not null)
            {
                var matches = (await bookmarkStore.FindManyAsync(filter, cancellationToken).ConfigureAwait(false)).ToList();
                var brainIds = matches
                    .Select(b => b.WorkflowInstanceId)
                    .Where(SeatErasureKeys.IsBrainInstanceId)
                    .Distinct(StringComparer.Ordinal)
                    .ToList();
                if (brainIds.Count > 0)
                {
                    var erasedIds = await seatStore.GetErasedInstanceIdsAsync(brainIds, cancellationToken).ConfigureAwait(false);
                    if (erasedIds.Count > 0)
                    {
                        var responses = new List<RunWorkflowInstanceResponse>();
                        foreach (var bm in matches)
                        {
                            if (erasedIds.Contains(bm.WorkflowInstanceId))
                            {
                                LogSkipped(bm.WorkflowInstanceId);
                                continue;
                            }
                            var singleFilter = new BookmarkFilter { BookmarkId = bm.Id, WorkflowInstanceId = bm.WorkflowInstanceId };
                            responses.AddRange(await ResumeAsync(singleFilter, options, cancellationToken).ConfigureAwait(false));
                        }
                        return responses;
                    }
                }
            }

            throw;
        }
    }

    private async Task<string?> ResolveInstanceIdForBookmarkAsync(string bookmarkId, CancellationToken ct)
    {
        try
        {
            var bm = await bookmarkStore.FindAsync(new BookmarkFilter { BookmarkId = bookmarkId }, ct).ConfigureAwait(false);
            return bm?.WorkflowInstanceId;
        }
        catch
        {
            return null;
        }
    }

    private async Task<bool> IsPositivelyErasedBrainRunAsync(string? instanceId, CancellationToken ct)
    {
        if (seatStore is null || !SeatErasureKeys.IsBrainInstanceId(instanceId))
            return false;
        try
        {
            return await seatStore.IsInstanceErasedAsync(instanceId!, ct).ConfigureAwait(false);
        }
        catch
        {
            return false;
        }
    }

    private void LogSkipped(string instanceId)
        => logger?.LogInformation("Bookmark resume skipped: instance {InstanceId} was erased.", instanceId);
}

public static class ErasedRunSkippingWorkflowResumerExtensions
{
    /// <summary>Decorates the currently registered <see cref="IWorkflowResumer"/>. Call after <c>AddElsa</c>.</summary>
    public static IServiceCollection AddErasedRunSkippingWorkflowResumer(this IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IWorkflowResumer));
        if (descriptor is null) return services;
        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowResumer),
            sp =>
            {
                var inner = descriptor switch
                {
                    { ImplementationInstance: IWorkflowResumer i } => i,
                    { ImplementationFactory: { } f } => (IWorkflowResumer)f(sp),
                    { ImplementationType: { } t } => (IWorkflowResumer)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException("IWorkflowResumer descriptor has no resolvable implementation."),
                };
                return new ErasedRunSkippingWorkflowResumer(
                    inner,
                    sp.GetRequiredService<IBookmarkStore>(),
                    sp.GetService<ISeatErasureStore>(),
                    sp.GetService<ILogger<ErasedRunSkippingWorkflowResumer>>());
            },
            descriptor.Lifetime));
        return services;
    }
}
