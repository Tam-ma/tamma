using System.Collections.Concurrent;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// Which tenants' runner-channel records cannot be saved right now. A tenant is failing from a
/// record that could not be saved until its queued records are all saved again; meanwhile
/// nothing is allowed automatically for that tenant (<see cref="RunnerToolApprovalHandler"/> asks
/// a person instead, or refuses when the ask cannot be saved) and the host retries the records
/// in the background. Other tenants are not affected. Holds tenant ids only, never shown anywhere.
/// </summary>
public sealed class RunnerRecordHealth
{
    private readonly ConcurrentDictionary<Guid, byte> _failing = new();

    public bool IsFailing(Guid tenantId) => _failing.ContainsKey(tenantId);

    /// <summary>True while any tenant's records cannot be saved (the API's <c>/health</c>).</summary>
    public bool AnyFailing => !_failing.IsEmpty;

    /// <summary>True when the tenant was not failing before.</summary>
    internal bool MarkFailing(Guid tenantId) => _failing.TryAdd(tenantId, 0);

    /// <summary>True when the tenant was failing before.</summary>
    internal bool MarkSaved(Guid tenantId) => _failing.TryRemove(tenantId, out _);
}
