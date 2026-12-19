using System.Collections.Concurrent;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// Which tenants' runner-channel records cannot be saved right now. A tenant is failing from a
/// record that could not be saved until its queued records are all saved again; meanwhile the
/// host answers that tenant's tool approvals with a refusal at once (no call runs automatically
/// without a record, and nobody is asked about each call) and retries the records in the
/// background. Other tenants are not affected. Holds tenant ids only, never shown anywhere.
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
