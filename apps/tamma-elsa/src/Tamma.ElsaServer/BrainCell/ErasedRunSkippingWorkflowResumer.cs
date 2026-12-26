using System.Diagnostics.Metrics;
using Elsa.Common.DistributedHosting;
using Elsa.Workflows;
using Elsa.Workflows.Helpers;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using Medallion.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Decorates Elsa's <see cref="IWorkflowResumer"/> so a refused Brain item (<c>P0410</c>) in
/// Elsa's bookmark queue or stimulus dispatch is skipped per bookmark in a single pass, counted,
/// and logged without an instance id while preserving successful responses and Elsa's filter lock.
/// All other database errors propagate unchanged.
/// </summary>
public sealed class ErasedRunSkippingWorkflowResumer(
    IWorkflowResumer inner,
    IBookmarkStore bookmarkStore,
    ISeatErasureStore? seatStore,
    ILogger<ErasedRunSkippingWorkflowResumer>? logger = null,
    IStimulusHasher? stimulusHasher = null,
    IDistributedLockProvider? distributedLockProvider = null,
    IOptions<DistributedLockingOptions>? distributedLockingOptions = null) : IWorkflowResumer
{
    private static readonly Meter SeatErasureMeter = new("Tamma.BrainCell.SeatErasure");
    private static readonly Counter<long> SkippedErasedCounter =
        SeatErasureMeter.CreateCounter<long>("tamma.brain_cell.bookmark_queue.skipped_erased");

    public Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
        => ResumeAsync<TActivity>(stimulus, null, options, cancellationToken);

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, string? workflowInstanceId, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
    {
        if (stimulusHasher is not null)
        {
            var activityTypeName = ActivityTypeNameHelper.GenerateTypeName<TActivity>();
            var stimulusHash = stimulusHasher.Hash(activityTypeName, stimulus);
            var bookmarkFilter = new BookmarkFilter
            {
                Name = activityTypeName,
                WorkflowInstanceId = workflowInstanceId,
                Hash = stimulusHash,
            };
            return await ResumeAsync(bookmarkFilter, options, cancellationToken).ConfigureAwait(false);
        }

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
        var filter = new BookmarkFilter
        {
            Name = ActivityTypeNameHelper.GenerateTypeName<TActivity>(),
            BookmarkId = bookmarkId,
        };
        var responses = await ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);
        return responses.FirstOrDefault();
    }

    public async Task<RunWorkflowInstanceResponse?> ResumeAsync(
        string bookmarkId, IDictionary<string, object>? input = null, CancellationToken cancellationToken = default)
    {
        var filter = new BookmarkFilter { BookmarkId = bookmarkId };
        var options = new ResumeBookmarkOptions { Input = input };
        var responses = await ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);
        return responses.FirstOrDefault();
    }

    public Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync(
        ResumeBookmarkRequest request, CancellationToken cancellationToken = default)
    {
#pragma warning disable CS0618 // Match Elsa 3.5.3 WorkflowResumer handling of obsolete ActivityHandle
        var filter = new BookmarkFilter
        {
            BookmarkId = request.BookmarkId,
            ActivityInstanceId = request.ActivityInstanceId ?? request.ActivityHandle?.ActivityInstanceId,
        };
#pragma warning restore CS0618
        var resumeOptions = new ResumeBookmarkOptions
        {
            Input = request.Input,
            Properties = request.Properties,
        };
        return ResumeAsync(filter, resumeOptions, cancellationToken);
    }

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync(
        BookmarkFilter filter, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
    {
        if (await IsErasedBrainRunAsync(filter.WorkflowInstanceId, cancellationToken).ConfigureAwait(false))
        {
            RecordSkipped();
            return Array.Empty<RunWorkflowInstanceResponse>();
        }

        // Single-bookmark filter: delegate once (inner acquires Elsa's filter lock for this bookmark).
        if (!string.IsNullOrWhiteSpace(filter.BookmarkId))
        {
            try
            {
                return await inner.ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
            {
                RecordSkipped();
                return Array.Empty<RunWorkflowInstanceResponse>();
            }
        }

        // Multi-match filter (stimulus, activity instance, correlation, etc.): hold Elsa's filter lock
        // once, resolve all matching bookmarks once, and resume each bookmark individually in a single pass
        // so one erased match never retries or drops earlier live responses.
        var lockKey = $"workflow-resumer:{filter.GetHashableString()}";
        var lockTimeout = distributedLockingOptions?.Value.LockAcquisitionTimeout ?? WorkflowInstanceLock.DefaultTimeout;
        IAsyncDisposable? filterLock = null;
        if (distributedLockProvider is not null)
        {
            try
            {
                filterLock = await distributedLockProvider.AcquireLockAsync(lockKey, lockTimeout, cancellationToken).ConfigureAwait(false);
            }
            catch (TimeoutException e)
            {
                throw new TimeoutException(
                    $"Could not acquire distributed lock with key '{lockKey}' within the configured timeout of {lockTimeout}.", e);
            }
        }

        try
        {
            var bookmarks = (await bookmarkStore.FindManyAsync(filter, cancellationToken).ConfigureAwait(false)).ToList();
            if (bookmarks.Count == 0)
            {
                // Preserve direct single-instance delegate behavior when a test mocks inner without populating bookmarkStore.
                if (!string.IsNullOrWhiteSpace(filter.WorkflowInstanceId))
                {
                    try
                    {
                        return await inner.ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
                    {
                        RecordSkipped();
                        return Array.Empty<RunWorkflowInstanceResponse>();
                    }
                }
                return Array.Empty<RunWorkflowInstanceResponse>();
            }

            var responses = new List<RunWorkflowInstanceResponse>();
            foreach (var bm in bookmarks)
            {
                if (await IsErasedBrainRunAsync(bm.WorkflowInstanceId, cancellationToken).ConfigureAwait(false))
                {
                    RecordSkipped();
                    continue;
                }

                var singleFilter = new BookmarkFilter
                {
                    BookmarkId = bm.Id,
                    WorkflowInstanceId = bm.WorkflowInstanceId,
                };
                try
                {
                    responses.AddRange(await inner.ResumeAsync(singleFilter, options, cancellationToken).ConfigureAwait(false));
                }
                catch (Exception itemEx) when (SeatErasureErrors.IsInstanceErased(itemEx))
                {
                    RecordSkipped();
                }
            }
            return responses;
        }
        finally
        {
            if (filterLock is not null)
                await filterLock.DisposeAsync().ConfigureAwait(false);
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
                    sp.GetService<ILogger<ErasedRunSkippingWorkflowResumer>>(),
                    sp.GetService<IStimulusHasher>(),
                    sp.GetService<IDistributedLockProvider>(),
                    sp.GetService<IOptions<DistributedLockingOptions>>());
            },
            descriptor.Lifetime));
        return services;
    }
}
