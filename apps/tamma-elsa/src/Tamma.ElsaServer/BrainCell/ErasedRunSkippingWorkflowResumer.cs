using System.Diagnostics.Metrics;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Decorates Elsa's <see cref="IWorkflowResumer"/> so a refused Brain item (<c>P0410</c>) in
/// Elsa's bookmark queue is skipped, counted, and logged without an instance id so later items
/// on the page still deliver. All other database errors propagate unchanged.
/// </summary>
public sealed class ErasedRunSkippingWorkflowResumer(
    IWorkflowResumer inner,
    IBookmarkStore bookmarkStore,
    ISeatErasureStore? seatStore,
    ILogger<ErasedRunSkippingWorkflowResumer>? logger = null) : IWorkflowResumer
{
    private static readonly Meter SeatErasureMeter = new("Tamma.BrainCell.SeatErasure");
    private static readonly Counter<long> SkippedErasedCounter =
        SeatErasureMeter.CreateCounter<long>("tamma.brain_cell.bookmark_queue.skipped_erased");

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
        => await inner.ResumeAsync<TActivity>(stimulus, options, cancellationToken).ConfigureAwait(false);

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, string? workflowInstanceId, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
    {
        if (await IsErasedBrainRunAsync(workflowInstanceId, cancellationToken).ConfigureAwait(false))
        {
            RecordSkipped();
            return Array.Empty<RunWorkflowInstanceResponse>();
        }
        try
        {
            return await inner.ResumeAsync<TActivity>(stimulus, workflowInstanceId, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            RecordSkipped();
            return Array.Empty<RunWorkflowInstanceResponse>();
        }
    }

    public async Task<RunWorkflowInstanceResponse?> ResumeAsync<TActivity>(
        string bookmarkId, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
    {
        try
        {
            return await inner.ResumeAsync<TActivity>(bookmarkId, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            RecordSkipped();
            return null;
        }
    }

    public async Task<RunWorkflowInstanceResponse?> ResumeAsync(
        string bookmarkId, IDictionary<string, object>? input = null, CancellationToken cancellationToken = default)
    {
        try
        {
            return await inner.ResumeAsync(bookmarkId, input, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            RecordSkipped();
            return null;
        }
    }

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync(
        ResumeBookmarkRequest request, CancellationToken cancellationToken = default)
    {
        try
        {
            return await inner.ResumeAsync(request, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            RecordSkipped();
            return Array.Empty<RunWorkflowInstanceResponse>();
        }
    }

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync(
        BookmarkFilter filter, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (await IsErasedBrainRunAsync(filter.WorkflowInstanceId, cancellationToken).ConfigureAwait(false))
        {
            RecordSkipped();
            return Array.Empty<RunWorkflowInstanceResponse>();
        }

        var isStimulusOnly = string.IsNullOrWhiteSpace(filter.WorkflowInstanceId)
                             && string.IsNullOrWhiteSpace(filter.BookmarkId);
        List<StoredBookmark>? originalMatches = null;
        if (isStimulusOnly)
        {
            originalMatches = (await bookmarkStore.FindManyAsync(filter, cancellationToken).ConfigureAwait(false)).ToList();
        }

        try
        {
            return await inner.ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
        {
            // Stimulus-only filter may match erased Brain, live Brain, and ordinary bookmarks together.
            // Handle each originally matched bookmark individually so live Brain and ordinary bookmarks still deliver.
            if (isStimulusOnly && originalMatches is { Count: > 0 })
            {
                var responses = new List<RunWorkflowInstanceResponse>();
                var skippedAny = false;
                foreach (var bm in originalMatches)
                {
                    if (await IsErasedBrainRunAsync(bm.WorkflowInstanceId, cancellationToken).ConfigureAwait(false))
                    {
                        RecordSkipped();
                        skippedAny = true;
                        continue;
                    }
                    var singleFilter = new BookmarkFilter { BookmarkId = bm.Id, WorkflowInstanceId = bm.WorkflowInstanceId };
                    try
                    {
                        responses.AddRange(await inner.ResumeAsync(singleFilter, options, cancellationToken).ConfigureAwait(false));
                    }
                    catch (Exception itemEx) when (SeatErasureErrors.IsInstanceErased(itemEx))
                    {
                        RecordSkipped();
                        skippedAny = true;
                    }
                }
                if (!skippedAny)
                    RecordSkipped();
                return responses;
            }

            RecordSkipped();
            return Array.Empty<RunWorkflowInstanceResponse>();
        }
    }

    private async Task<bool> IsErasedBrainRunAsync(string? instanceId, CancellationToken ct)
    {
        if (seatStore is null || !SeatErasureKeys.IsBrainInstanceId(instanceId))
            return false;
        return await seatStore.IsInstanceErasedAsync(instanceId!, ct).ConfigureAwait(false);
    }

    private void RecordSkipped()
    {
        SkippedErasedCounter.Add(1);
        logger?.LogInformation("Skipped bookmark resume for an erased run.");
    }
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
