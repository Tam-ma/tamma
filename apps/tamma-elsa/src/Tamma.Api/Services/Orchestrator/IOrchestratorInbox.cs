using Tamma.Core.Documents.Channels;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Story 39-17 (D10) — one item delivered to a tenant's Orchestrator Agent over
/// <see cref="IOrchestratorInbox"/>.
/// </summary>
public sealed record OrchestratorInboxItem(
    Guid ItemId,
    Guid TenantId,
    ChannelMessage Message,
    DateTimeOffset EnqueuedAt,
    Guid? ActingUserId = null);

/// <summary>
/// Story 39-17 (D10) / Story 39-18 lockstep seam — the in-process inbox each
/// per-tenant <see cref="OrchestratorAgentInstance"/> consumes.
///
/// <para>Story 39-17 ships <see cref="InMemoryOrchestratorInbox"/> for
/// development and deterministic tests; Story 39-18 swaps in
/// <c>PersistedOrchestratorInbox</c> backed by <c>channel_outbox</c> so
/// restarts drain every unacked row without loss.</para>
/// </summary>
public interface IOrchestratorInbox
{
    /// <summary>
    /// Enqueue an item for <paramref name="item"/>.<see cref="OrchestratorInboxItem.TenantId"/>.
    /// Signals live subscribers and wakes <c>OrchestratorAgentHost</c> on-demand.
    /// </summary>
    Task EnqueueAsync(OrchestratorInboxItem item, CancellationToken ct = default);

    /// <summary>
    /// Subscribe to pending (unacked) then live items for <paramref name="tenantId"/>.
    /// Pending items are re-delivered on restart until acknowledged via <see cref="AckAsync"/>.
    /// </summary>
    IAsyncEnumerable<OrchestratorInboxItem> SubscribeAsync(Guid tenantId, CancellationToken ct = default);

    /// <summary>
    /// Mark <paramref name="itemId"/> acknowledged for <paramref name="tenantId"/>.
    /// Idempotent — acknowledging an already-acked item is a no-op.
    /// </summary>
    Task AckAsync(Guid tenantId, Guid itemId, CancellationToken ct = default);

    /// <summary>The kind of the decision an earlier attempt at this item saved and did not finish, or null.</summary>
    Task<string?> UnfinishedDecisionAsync(Guid tenantId, Guid itemId, CancellationToken ct = default);

    /// <summary>
    /// Save what the Orchestrator decided on the item before it takes effect, with its short reason (masked and bounded
    /// already). False when the item's decision already took effect: do not apply this one.
    /// </summary>
    Task<bool> SaveDecisionAsync(Guid tenantId, Guid itemId, string kind, string? reasoning, CancellationToken ct = default);

    /// <summary>
    /// As <see cref="AckAsync"/>, for a decided item: with <paramref name="applied"/> the saved decision took effect and is
    /// kept; without it something else decided, and the saved reason is removed.
    /// </summary>
    Task FinishDecisionAsync(Guid tenantId, Guid itemId, bool applied, CancellationToken ct = default);

    /// <summary>
    /// The handling of <paramref name="itemId"/> failed: the running subscriber gets it again after a delay. Until this is
    /// called, an item a subscriber has is not delivered to it a second time.
    /// </summary>
    void RetryLater(Guid tenantId, Guid itemId);

    /// <summary>
    /// Return tenants that currently have pending (unacked) items waiting.
    /// Used by <c>OrchestratorAgentHost</c> on startup to bootstrap active tenants.
    /// </summary>
    Task<IReadOnlyList<Guid>> GetTenantsWithPendingItemsAsync(CancellationToken ct = default);

    /// <summary>
    /// Stream tenant IDs as new items arrive so <c>OrchestratorAgentHost</c> can
    /// start per-tenant instances on demand without polling.
    /// </summary>
    IAsyncEnumerable<Guid> WatchTenantActivityAsync(CancellationToken ct = default);
}
