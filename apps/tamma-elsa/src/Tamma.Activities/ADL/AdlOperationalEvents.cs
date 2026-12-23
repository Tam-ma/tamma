using System.Text.Json;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.ADL;

/// <summary>
/// Records what the loop's background services saw. An event about an organization's run
/// goes to that organization's events; one that belongs to no organization goes to the
/// platform events, because the API keeps no organization event without one.
/// </summary>
public static class AdlOperationalEvents
{
    /// <summary>True when the API stored the event.</summary>
    public static async Task<bool> AppendAsync(
        TammaApiClient api, TammaEvent evt, Guid? tenantId, CancellationToken ct)
    {
        var record = EventPersistenceMiddleware.ToWireRecord(evt);
        return tenantId is { } tenant && tenant != Guid.Empty
            ? await api.AppendEventsAsync(new[] { record }, tenant, ct).ConfigureAwait(false)
            : await api.AppendPlatformEventsAsync(new[] { ToPlatformRecord(record) }, ct).ConfigureAwait(false);
    }

    internal static PlatformEventRecord ToPlatformRecord(EngineEventRecord e) => new(
        e.Id,
        e.EventType,
        TenantId: null,
        UserId: null,
        e.Tags,
        JsonSerializer.SerializeToElement(new
        {
            status = e.Status,
            activityName = e.ActivityName,
            workflowInstanceId = e.WorkflowInstanceId,
        }),
        e.Data,
        e.Timestamp);
}
