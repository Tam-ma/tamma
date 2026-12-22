using Tamma.Api.Dtos.Tracker;
using Tamma.Core;
using Tamma.Core.Tracking;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Tracker;

/// <summary>
/// Story 44-3 (D1–D5) — hierarchy enforcement, neighbour-addressed backlog
/// moves, kind-change validation, and recursive-CTE subtree reads.
///
/// <para>All structural invariants come from Core's <see cref="TrackerHierarchy"/>
/// (<c>CanParent</c> and <c>MaxDepth</c>) and <see cref="Rank"/> — never
/// duplicated as literals or a reinstated parenting matrix.</para>
/// </summary>
public sealed class TrackerHierarchyService(
    IWorkItemRepository workItems,
    WorkItemVisibility visibility,
    ITenantContext tenantContext,
    ITrackerEventsService? events = null)
{
    private readonly ITrackerEventsService _events = events ?? NullTrackerEventsService.Instance;

    private void EnsureTenant()
    {
        if (tenantContext.TenantId is Guid id && id != Guid.Empty)
            return;
        throw new TammaError(
            "TRACKER.TENANT_UNRESOLVED",
            "No tenant context — every tracker table is tenant-schema resident, so this "
            + "request cannot be served. Sign in against a provisioned tenant and retry.",
            retryable: false,
            severity: TammaErrorSeverity.Medium);
    }

    /// <summary>The item, or null when it does not exist or the viewer may not see it.</summary>
    private async Task<WorkItemEntity?> VisibleAsync(Guid id, Guid? viewerUserId) =>
        await workItems.GetAsync(id) is { } item && await visibility.CanSeeAsync(item, viewerUserId) ? item : null;

    /// <summary>
    /// AC1/AC2 — reparent a work item (null detaches to top-level) inside ONE
    /// serialized Postgres transaction against persisted state.
    /// </summary>
    public async Task<WorkItemEntity?> ReparentAsync(Guid id, Guid? viewerUserId, Guid? parentId, int? ifMatchVersion)
    {
        EnsureTenant();
        if (await VisibleAsync(id, viewerUserId) is not { } before)
            return null;
        if (parentId is Guid pid && await VisibleAsync(pid, viewerUserId) is null)
            throw ParentNotFound(pid);
        var updated = await workItems.ReparentTransactionalAsync(id, parentId, ifMatchVersion);
        if (updated is not null && _events is not NullTrackerEventsService)
            await _events.EmitWorkItemReparentedAsync(updated, before.ParentId, updated.ParentId);
        return updated;
    }

    /// <summary>
    /// AC3 / D3 — neighbour-addressed move in the project backlog writing
    /// exactly ONE row (<c>Rank</c> only) via <see cref="IWorkItemRepository.SetRanksAsync"/>.
    /// </summary>
    public async Task<WorkItemEntity?> MoveAsync(
        Guid id, Guid? viewerUserId, Guid? afterId, Guid? beforeId, int? ifMatchVersion)
    {
        EnsureTenant();

        if (afterId == id || beforeId == id)
        {
            throw new TammaError(
                "TRACKER.INVALID_MOVE_NEIGHBOR",
                "A work item cannot be moved relative to itself (afterId/beforeId must differ from id).",
                new Dictionary<string, object?> { ["workItemId"] = id },
                retryable: false,
                severity: TammaErrorSeverity.Low);
        }
        if (afterId is Guid aSame && beforeId is Guid bSame && aSame == bSame)
        {
            throw new TammaError(
                "TRACKER.INVALID_MOVE_NEIGHBOR",
                "afterId and beforeId cannot reference the same work item.",
                new Dictionary<string, object?> { ["neighborId"] = aSame },
                retryable: false,
                severity: TammaErrorSeverity.Low);
        }

        var target = await VisibleAsync(id, viewerUserId);
        if (target is null)
            return null;

        WorkItemEntity? after = null;
        if (afterId is Guid aid)
        {
            after = await VisibleAsync(aid, viewerUserId)
                ?? throw InvalidNeighbor("afterId", aid, "does not exist in this tenant");
            if (after.ProjectId != target.ProjectId)
                throw InvalidNeighbor("afterId", aid, "belongs to a different project");
        }

        WorkItemEntity? before = null;
        if (beforeId is Guid bid)
        {
            before = await VisibleAsync(bid, viewerUserId)
                ?? throw InvalidNeighbor("beforeId", bid, "does not exist in this tenant");
            if (before.ProjectId != target.ProjectId)
                throw InvalidNeighbor("beforeId", bid, "belongs to a different project");
        }

        string newRank;
        if (after is null && before is null)
        {
            var maxRank = await workItems.GetMaxRankAsync(target.ProjectId, excludeWorkItemId: id);
            newRank = Rank.Append(maxRank);
        }
        else if (after is null)
        {
            newRank = Rank.Prepend(before!.Rank);
        }
        else if (before is null)
        {
            newRank = Rank.Append(after.Rank);
        }
        else
        {
            if (string.CompareOrdinal(after.Rank, before.Rank) >= 0)
            {
                throw new TammaError(
                    "TRACKER.INVALID_MOVE_NEIGHBOR",
                    $"Cannot place item between '{after.Key}' (rank '{after.Rank}') and "
                    + $"'{before.Key}' (rank '{before.Rank}'): afterId must sort strictly before beforeId.",
                    new Dictionary<string, object?>
                    {
                        ["afterId"] = after.Id,
                        ["afterRank"] = after.Rank,
                        ["beforeId"] = before.Id,
                        ["beforeRank"] = before.Rank,
                    },
                    retryable: false,
                    severity: TammaErrorSeverity.Low);
            }
            newRank = Rank.Between(after.Rank, before.Rank);
        }

        var fromRank = target.Rank;
        var updated = await workItems.SetRanksAsync(id, newRank, siblingRank: null, expectedVersion: ifMatchVersion);
        if (updated is not null && _events is not NullTrackerEventsService)
            await _events.EmitWorkItemMovedAsync(updated, fromRank, updated.Rank);
        return updated;
    }

    /// <summary>
    /// AC5/AC6 — return the item and its descendants to <see cref="TrackerHierarchy.MaxDepth"/>
    /// in ONE recursive CTE query with SQL-aggregated direct-child roll-ups. A hidden item is left out
    /// with everything below it; empty when the item itself is hidden.
    /// </summary>
    public async Task<List<WorkItemSubtreeNode>> GetSubtreeAsync(Guid id, Guid? viewerUserId)
    {
        EnsureTenant();
        return await workItems.GetSubtreeAsync(
            id, TrackerHierarchy.MaxDepth, await visibility.ForAsync(viewerUserId, null));
    }

    /// <summary>
    /// AC4 / D4 — validate changing <paramref name="existing"/>'s kind to
    /// <paramref name="newKind"/> against BOTH its current parent and ALL its
    /// direct children, collecting every violating edge rather than stopping at
    /// the first.
    /// </summary>
    public Task ValidateKindChangeAsync(WorkItemEntity existing, Guid? viewerUserId, WorkItemKind newKind)
    {
        EnsureTenant();
        return ValidateKindChangeAsync(workItems, existing, newKind, related => visibility.CanSeeAsync(related, viewerUserId));
    }

    /// <summary>
    /// Shared static core so <see cref="TrackerService.PatchWorkItemAsync"/>
    /// enforces the exact same rule without altering its existing constructor. An item
    /// <paramref name="canSee"/> refuses still blocks the change, but is not counted or named.
    /// </summary>
    internal static async Task ValidateKindChangeAsync(
        IWorkItemRepository repo, WorkItemEntity existing, WorkItemKind newKind, Func<WorkItemEntity, Task<bool>> canSee)
    {
        var newKindWire = newKind.ToWire();
        var violations = new List<HierarchyViolation>();
        var hiddenViolation = false;

        // 1. Validate against current parent (if any).
        if (existing.ParentId is Guid parentId)
        {
            var parent = await repo.GetAsync(parentId);
            if (parent is not null)
            {
                var parentKind = WorkItemKindExtensions.Parse(parent.Kind);
                if (TrackerHierarchy.CanParent(parentKind, newKind))
                {
                    // allowed
                }
                else if (!await canSee(parent))
                {
                    hiddenViolation = true;
                }
                else
                {
                    violations.Add(new HierarchyViolation(
                        Direction: "parent",
                        RelatedItemId: parent.Id,
                        RelatedItemKey: parent.Key,
                        ParentKind: parent.Kind,
                        ChildKind: newKindWire,
                        Rule: "KIND_NOT_PERMITTED",
                        Message: $"Current parent '{parent.Key}' ({parent.Kind}) may not parent '{existing.Key}' as '{newKindWire}'."));
                }
            }
        }

        // 2. Validate against ALL direct children.
        var children = await repo.ListAsync(new WorkItemQuery
        {
            ParentId = existing.Id,
            Limit = 500,
        });
        foreach (var child in children)
        {
            var childKind = WorkItemKindExtensions.Parse(child.Kind);
            if (TrackerHierarchy.CanParent(newKind, childKind))
                continue;
            if (!await canSee(child))
            {
                hiddenViolation = true;
            }
            else
            {
                violations.Add(new HierarchyViolation(
                    Direction: "child",
                    RelatedItemId: child.Id,
                    RelatedItemKey: child.Key,
                    ParentKind: newKindWire,
                    ChildKind: child.Kind,
                    Rule: "KIND_NOT_PERMITTED",
                    Message: $"'{existing.Key}' as '{newKindWire}' may not parent child '{child.Key}' ({child.Kind})."));
            }
        }

        if (violations.Count > 0 || hiddenViolation)
        {
            throw new TammaError(
                "KIND_NOT_PERMITTED",
                $"Cannot change '{existing.Key}' to kind '{newKindWire}': "
                + (violations.Count > 0 ? $"{violations.Count} hierarchy relationship(s)" : "its hierarchy relationships")
                + " violate TrackerHierarchy.CanParent "
                + "(KIND_NOT_PERMITTED).",
                new Dictionary<string, object?>
                {
                    ["workItemId"] = existing.Id,
                    ["targetKind"] = newKindWire,
                    ["violations"] = violations,
                },
                retryable: false,
                severity: TammaErrorSeverity.Medium);
        }
    }

    /// <summary>One answer for a parent that does not exist and one the person may not see.</summary>
    internal static TammaError ParentNotFound(Guid parentId) => new(
        "TRACKER.PARENT_NOT_FOUND",
        $"Parent work item '{parentId}' does not exist in this tenant.",
        new Dictionary<string, object?> { ["parentId"] = parentId },
        retryable: false,
        severity: TammaErrorSeverity.Medium);

    private static TammaError InvalidNeighbor(string field, Guid id, string reason) => new(
        "TRACKER.INVALID_MOVE_NEIGHBOR",
        $"Move neighbour {field} '{id}' {reason}.",
        new Dictionary<string, object?> { ["field"] = field, ["neighborId"] = id },
        retryable: false,
        severity: TammaErrorSeverity.Low);
}
