using System.Diagnostics.Metrics;
using Elsa.Common.DistributedHosting;
using Elsa.Workflows;
using Elsa.Workflows.Helpers;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Exceptions;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.Runtime.Options;
using Medallion.Threading;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Replaces Elsa 3.5.3's <see cref="WorkflowResumer"/> so Brain runs (identified solely by the
/// <c>tbr-</c> instance id prefix) are never resumed through Elsa's bookmark queue or stimulus
/// dispatch (Brain runs are resumed exclusively by the Brain cell bridge,
/// <c>SingleFireScheduler</c>, and <c>BrainCellTakeover</c>). Filters without an instance id
/// acquire Elsa's filter lock once, load matching bookmarks once, skip Brain bookmarks (recording
/// and logging positively erased ones without an instance id), and resume each non-Brain bookmark
/// directly by bookmark id. All other database errors propagate unchanged.
///
/// Must be re-compared against <see cref="WorkflowResumer"/> on any Elsa upgrade (verified by the
/// assembly version test in <c>BrainCellSeatEraserTests</c>).
/// </summary>
public sealed class ErasedRunSkippingWorkflowResumer(
    IWorkflowRuntime workflowRuntime,
    IBookmarkStore bookmarkStore,
    IStimulusHasher stimulusHasher,
    IDistributedLockProvider distributedLockProvider,
    IOptions<DistributedLockingOptions> distributedLockingOptions,
    ISeatErasureStore? seatStore = null,
    ILogger<ErasedRunSkippingWorkflowResumer>? logger = null) : IWorkflowResumer
{
    private static readonly Meter SeatErasureMeter = new("Tamma.BrainCell.SeatErasure");
    private static readonly Counter<long> SkippedErasedCounter =
        SeatErasureMeter.CreateCounter<long>("tamma.brain_cell.bookmark_queue.skipped_erased");

    public Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
        => ResumeAsync<TActivity>(stimulus, null, options, cancellationToken);

    public async Task<IEnumerable<RunWorkflowInstanceResponse>> ResumeAsync<TActivity>(
        object stimulus, string? workflowInstanceId = null, ResumeBookmarkOptions? options = null, CancellationToken cancellationToken = default)
        where TActivity : IActivity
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

    public async Task<RunWorkflowInstanceResponse?> ResumeAsync(
        string bookmarkId, IDictionary<string, object>? input = null, CancellationToken cancellationToken = default)
    {
        var filter = new BookmarkFilter { BookmarkId = bookmarkId };
        var options = new ResumeBookmarkOptions { Input = input };
        var responses = await ResumeAsync(filter, options, cancellationToken).ConfigureAwait(false);
        return responses.FirstOrDefault();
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
        if (SeatErasureKeys.IsBrainInstanceId(filter.WorkflowInstanceId))
        {
            if (await IsPositivelyErasedBrainRunAsync(filter.WorkflowInstanceId, cancellationToken).ConfigureAwait(false))
                RecordSkipped();
            return Array.Empty<RunWorkflowInstanceResponse>();
        }

        // Mirrors Elsa 3.5.3 WorkflowResumer.ResumeAsync(BookmarkFilter, ResumeBookmarkOptions?, CancellationToken):
        // acquire Elsa's filter lock once, look up matching bookmarks once, skip Brain runs by
        // prefix, and invoke each non-Brain workflow client directly by bookmark id without
        // re-entering the resumer or re-querying the bookmark store.
        var lockKey = $"workflow-resumer:{filter.GetHashableString()}";
        var lockTimeout = distributedLockingOptions.Value.LockAcquisitionTimeout;
        try
        {
            await using var filterLock = await distributedLockProvider
                .AcquireLockAsync(lockKey, lockTimeout, cancellationToken)
                .ConfigureAwait(false);

            var bookmarks = (await bookmarkStore.FindManyAsync(filter, cancellationToken).ConfigureAwait(false)).ToList();
            if (bookmarks.Count == 0)
            {
                logger?.LogDebug("No bookmarks found in store for filter {@Filter}", filter);
                return Array.Empty<RunWorkflowInstanceResponse>();
            }

            var responses = new List<RunWorkflowInstanceResponse>();
            foreach (var bookmark in bookmarks)
            {
                if (SeatErasureKeys.IsBrainInstanceId(bookmark.WorkflowInstanceId))
                {
                    if (await IsPositivelyErasedBrainRunAsync(bookmark.WorkflowInstanceId, cancellationToken).ConfigureAwait(false))
                        RecordSkipped();
                    continue;
                }

                var workflowClient = await workflowRuntime
                    .CreateClientAsync(bookmark.WorkflowInstanceId, cancellationToken)
                    .ConfigureAwait(false);
                var request = new RunWorkflowInstanceRequest
                {
                    Input = options?.Input,
                    Properties = options?.Properties,
                    BookmarkId = bookmark.Id,
                };
                try
                {
                    var response = await workflowClient.RunInstanceAsync(request, cancellationToken).ConfigureAwait(false);
                    logger?.LogDebug(
                        "Resumed workflow instance {WorkflowInstanceId} with bookmark {BookmarkId}",
                        bookmark.WorkflowInstanceId, bookmark.Id);
                    responses.Add(response);
                }
                catch (WorkflowInstanceNotFoundException)
                {
                    logger?.LogDebug(
                        "No workflow instance with ID {WorkflowInstanceId} found for bookmark {BookmarkId} at this time.",
                        bookmark.WorkflowInstanceId, bookmark.Id);
                }
                catch (MissingWorkflowInstanceStateException)
                {
                    logger?.LogDebug(
                        "No workflow instance with ID {WorkflowInstanceId} found for bookmark {BookmarkId} at this time.",
                        bookmark.WorkflowInstanceId, bookmark.Id);
                }
                catch (Exception ex) when (SeatErasureErrors.IsInstanceErased(ex))
                {
                    RecordSkipped();
                }
            }
            return responses;
        }
        catch (TimeoutException e)
        {
            throw new TimeoutException(
                $"Could not acquire distributed lock with key '{lockKey}' within the configured timeout of {lockTimeout}.", e);
        }
    }

    /// <summary>
    /// Fast-path check before resuming a Brain bookmark. When the seat-erasure store is unready or
    /// unhealthy, treat the run as not known to be erased so earlier live matches in the batch are
    /// never aborted; the database trigger still refuses erased runs with <c>P0410</c>.
    /// </summary>
    private async Task<bool> IsPositivelyErasedBrainRunAsync(string? instanceId, CancellationToken ct)
    {
        if (seatStore is null
            || !seatStore.IsReady
            || !seatStore.TriggersHealthy
            || !SeatErasureKeys.IsBrainInstanceId(instanceId))
        {
            return false;
        }

        try
        {
            return await seatStore.IsInstanceErasedAsync(instanceId!, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            return false;
        }
    }

    private void RecordSkipped()
    {
        SkippedErasedCounter.Add(1);
        logger?.LogInformation("Skipped bookmark resume for an erased run.");
    }
}

public static class ErasedRunSkippingWorkflowResumerExtensions
{
    /// <summary>Replaces Elsa's registered <see cref="IWorkflowResumer"/>. Call after <c>AddElsa</c>.</summary>
    public static IServiceCollection AddErasedRunSkippingWorkflowResumer(this IServiceCollection services)
    {
        var descriptor = services.LastOrDefault(d => d.ServiceType == typeof(IWorkflowResumer));
        if (descriptor is null) return services;
        services.Remove(descriptor);
        services.Add(new ServiceDescriptor(
            typeof(IWorkflowResumer),
            sp => new ErasedRunSkippingWorkflowResumer(
                sp.GetRequiredService<IWorkflowRuntime>(),
                sp.GetRequiredService<IBookmarkStore>(),
                sp.GetRequiredService<IStimulusHasher>(),
                sp.GetRequiredService<IDistributedLockProvider>(),
                sp.GetRequiredService<IOptions<DistributedLockingOptions>>(),
                sp.GetService<ISeatErasureStore>(),
                sp.GetService<ILogger<ErasedRunSkippingWorkflowResumer>>()),
            descriptor.Lifetime));
        return services;
    }
}
