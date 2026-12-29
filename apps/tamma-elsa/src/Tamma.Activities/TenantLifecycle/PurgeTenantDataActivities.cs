using System.Net.Http.Headers;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Data;

namespace Tamma.Activities.TenantLifecycle;

// ═══════════════════════════════════════════════════════════════════════
// GDPR audit B4/B5 — data the tenant's schema drop does not reach.
//
// DROP SCHEMA removes the tenant's own tables. Three stores hold tenant data
// outside that schema and are purged here, before the terminal event:
//   1. Elsa workflow history (instances, bookmarks, execution logs) — issue
//      text, comments, LLM output live in instance state.
//   2. Control-plane platform_events rows for the tenant (auth events carry
//      emails and IPs). TENANT.* lifecycle events stay: they hold ids only
//      and are the record of the deletion.
//   3. The tenant's vector collection in the intelligence sidecar.
// Each step is continue-on-error (CleanupStepActivity) and skips when the
// delete was cancelled. TENANT.PURGED.SUCCESS is only emitted by the
// terminal when every step, these included, succeeded.
// ═══════════════════════════════════════════════════════════════════════

public static class PurgeSteps
{
    public const string ElsaHistory = "purge-elsa-history";
    public const string ControlPlaneEvents = "purge-cp-platform-events";
    public const string VectorCollection = "delete-vector-collection";
}

/// <summary>
/// Deletes the tenant's Elsa workflow instances and their children. An
/// instance belongs to the tenant only through a structured tenant key (the
/// brain-cell tenant property, or a <c>tenantId</c>/<c>TenantId</c>/<c>AccountId</c>
/// input or property) or a correlation id whose <c>:</c>-separated segment is
/// the tenant id. Free text (issue bodies, diffs) never counts, and an
/// instance whose tenant key names another tenant is never matched.
///
/// <para>The scan only collects ids; deletion happens after it, through
/// <see cref="IWorkflowInstanceManager.BulkDeleteAsync"/> (which also removes
/// bookmarks, activity execution records and execution logs). The scan then
/// repeats until it finds nothing, so an instance that is made meanwhile is
/// found too. A page that cannot be read fails the step, so the terminal
/// never reports the purge done. Tenant lifecycle workflows (this one
/// included) are kept: they hold only the tenant id.</para>
/// </summary>
[Activity(
    "Tamma.TenantLifecycle",
    "Purge Tenant Elsa History",
    "Delete the tenant's Elsa workflow instances and their logs. Continue-on-error.",
    Kind = ActivityKind.Task)]
public sealed class PurgeTenantElsaHistoryActivity : CleanupStepActivity
{
    public const int PageSize = 50;
    public const int MaxPasses = 5;

    /// <summary>Lifecycle workflows that are kept (they hold the tenant id only).</summary>
    public static readonly IReadOnlySet<string> KeptDefinitions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "delete-tenant", "create-tenant", "clean-up-failed-tenant",
    };

    private static readonly string[] TenantKeys = ["tenantId", "TenantId", "tenant_id", "AccountId", "accountId"];
    private const string CellTenantProperty = "Tamma:BrainCell:TenantId";

    public override string StepName => PurgeSteps.ElsaHistory;

    protected override async Task DoStepAsync(ActivityExecutionContext context, Guid tenantId)
    {
        var store = context.GetRequiredService<IWorkflowInstanceStore>();
        var manager = context.GetRequiredService<IWorkflowInstanceManager>();
        var self = context.WorkflowExecutionContext.Id;
        var ct = context.CancellationToken;

        var deleted = 0L;
        for (var pass = 1; pass <= MaxPasses; pass++)
        {
            var ids = await CollectAsync(store, tenantId, self, ct).ConfigureAwait(false);
            if (ids.Count == 0)
            {
                Logger?.LogInformation(
                    "tenant.delete.purge_elsa_history tenantId={TenantId} deleted={Deleted} passes={Passes}",
                    tenantId, deleted, pass);
                return;
            }
            foreach (var batch in ids.Chunk(100))
                deleted += await manager.BulkDeleteAsync(
                    new WorkflowInstanceFilter { Ids = batch.ToList() }, ct).ConfigureAwait(false);
        }
        throw new InvalidOperationException(
            $"Tenant workflow instances still found after {MaxPasses} purge passes.");
    }

    internal static async Task<List<string>> CollectAsync(
        IWorkflowInstanceStore store, Guid tenantId, string self, CancellationToken ct)
    {
        var owned = new HashSet<string>(StringComparer.Ordinal);
        var parents = new List<(string Id, string Parent)>();
        // The ids are read first and at once: an instance that is deleted meanwhile moves no other one out of the pages.
        List<string> all;
        try
        {
            all = (await store.FindManyIdsAsync(new WorkflowInstanceFilter(), ct).ConfigureAwait(false)).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            throw new InvalidOperationException("Could not read the ids of the workflow instances; purge not complete.", ex);
        }
        var read = 0;
        foreach (var ids in all.Chunk(PageSize))
        {
            List<WorkflowInstance> page;
            try
            {
                page = (await store.FindManyAsync(new WorkflowInstanceFilter { Ids = ids }, ct).ConfigureAwait(false)).ToList();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                throw new InvalidOperationException(
                    $"Could not read workflow instances at offset {read}; purge not complete.", ex);
            }
            read += ids.Length;
            foreach (var i in page)
            {
                if (i.Id == self || KeptDefinitions.Contains(i.DefinitionId)) continue;
                if (BelongsToTenant(i, tenantId)) owned.Add(i.Id);
                else if (!string.IsNullOrEmpty(i.ParentWorkflowInstanceId) && OwnerOf(i) is null)
                    parents.Add((i.Id, i.ParentWorkflowInstanceId));
            }
        }

        // Children that carry no tenant key of their own go with their parent.
        bool added;
        do
        {
            added = false;
            foreach (var (id, parent) in parents)
                if (owned.Contains(parent) && owned.Add(id)) added = true;
        } while (added);
        return owned.ToList();
    }

    /// <summary>Whether the instance's tenant key (or correlation id segment) is this tenant.</summary>
    public static bool BelongsToTenant(WorkflowInstance instance, Guid tenantId)
    {
        var owner = OwnerOf(instance);
        if (owner is not null) return owner.Value == tenantId;
        return CorrelationNames(instance.CorrelationId, tenantId);
    }

    /// <summary>The tenant named by the instance's structured tenant keys, if any.</summary>
    public static Guid? OwnerOf(WorkflowInstance instance)
    {
        var state = instance.WorkflowState;
        if (state is null) return null;
        if (state.Properties is { } props && props.TryGetValue(CellTenantProperty, out var cell) && AsGuid(cell) is { } c)
            return c;
        foreach (var bag in new[] { state.Input, state.Properties })
        {
            if (bag is null) continue;
            foreach (var key in TenantKeys)
                if (bag.TryGetValue(key, out var raw) && AsGuid(raw) is { } g) return g;
        }
        return null;
    }

    private static bool CorrelationNames(string? correlationId, Guid tenantId)
    {
        if (string.IsNullOrWhiteSpace(correlationId)) return false;
        foreach (var part in correlationId.Split(':', '/', '|'))
            if (Guid.TryParse(part, out var g) && g == tenantId) return true;
        return false;
    }

    private static Guid? AsGuid(object? raw) => raw switch
    {
        Guid g => g,
        string s when Guid.TryParse(s, out var g) => g,
        JsonElement { ValueKind: JsonValueKind.String } e when Guid.TryParse(e.GetString(), out var g) => g,
        _ => null,
    };
}

/// <summary>
/// Deletes the tenant's control-plane <c>platform_events</c> rows (auth and
/// admin events that can carry emails and IPs). <c>TENANT.*</c> lifecycle
/// events stay as the record of the deletion; they hold ids only.
/// Then destroys the tenant's crypto-shredding data key, so the tenant's
/// encrypted event payloads and sealed audit content are unreadable everywhere,
/// backups included (<c>audit_records</c> are append-only, so this is how they
/// are erased).
/// </summary>
[Activity(
    "Tamma.TenantLifecycle",
    "Purge Tenant Control-Plane Events",
    "Delete the tenant's non-lifecycle rows from control-plane platform_events. Continue-on-error.",
    Kind = ActivityKind.Task)]
public sealed class PurgeTenantControlPlaneEventsActivity : CleanupStepActivity
{
    public override string StepName => PurgeSteps.ControlPlaneEvents;

    protected override async Task DoStepAsync(ActivityExecutionContext context, Guid tenantId)
    {
        var factory = context.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>();
        await using var db = await factory.CreateDbContextAsync(context.CancellationToken).ConfigureAwait(false);
        var deleted = await PurgeAsync(db, tenantId, context.CancellationToken).ConfigureAwait(false);
        await DestroyDataKeyAsync(db, tenantId, DateTime.UtcNow, context.CancellationToken).ConfigureAwait(false);
        Logger?.LogInformation(
            "tenant.delete.purge_cp_events tenantId={TenantId} deleted={Deleted} dataKeyDestroyed=true", tenantId, deleted);
    }

    /// <summary>
    /// Destroys the tenant's data key (or records a destroyed marker when it never had one, so
    /// none is created later). Same effect as <c>DataKeyRing.DestroyAsync</c>.
    /// </summary>
    public static async Task DestroyDataKeyAsync(ControlPlaneDbContext db, Guid tenantId, DateTime now, CancellationToken ct)
    {
        // One statement, so a key created at the same moment is destroyed too.
        var scopeType = Tamma.Data.Crypto.DataKeyScope.TenantType;
        await db.Database.ExecuteSqlInterpolatedAsync($$"""
            INSERT INTO data_keys ("Id", "ScopeType", "ScopeId", "WrappedKey", "CreatedAt", "DestroyedAt")
            VALUES ({{Guid.NewGuid()}}, {{scopeType}}, {{tenantId}}, NULL, {{now}}, {{now}})
            ON CONFLICT ("ScopeType", "ScopeId") DO UPDATE
            SET "WrappedKey" = NULL, "DestroyedAt" = COALESCE(data_keys."DestroyedAt", EXCLUDED."DestroyedAt")
            """, ct).ConfigureAwait(false);
    }

    public static Task<int> PurgeAsync(ControlPlaneDbContext db, Guid tenantId, CancellationToken ct)
        => db.PlatformEvents
            .Where(e => e.TenantId == tenantId && !e.Type.StartsWith("TENANT."))
            .ExecuteDeleteAsync(ct);
}

/// <summary>
/// Deletes the tenant's vector collection (<c>tenant_&lt;id N&gt;</c>, the
/// only one the API lets a tenant use) from the intelligence sidecar. When no
/// sidecar is configured there is no knowledge base, so nothing to delete.
/// </summary>
[Activity(
    "Tamma.TenantLifecycle",
    "Delete Tenant Vector Collection",
    "Delete the tenant's knowledge-base collection in the intelligence sidecar. Continue-on-error.",
    Kind = ActivityKind.Task)]
public sealed class DeleteTenantVectorCollectionActivity : CleanupStepActivity
{
    public const string HttpClientName = "tenant-purge-intelligence";

    public override string StepName => PurgeSteps.VectorCollection;

    /// <summary>Same name as the API's <c>KbTenantCollection.For</c>.</summary>
    public static string CollectionFor(Guid tenantId) => "tenant_" + tenantId.ToString("N");

    protected override async Task DoStepAsync(ActivityExecutionContext context, Guid tenantId)
    {
        var config = context.GetRequiredService<IConfiguration>();
        var baseUrl = config["IntelligenceServer:Url"];
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            Logger?.LogWarning(
                "tenant.delete.vector_collection skipped tenantId={TenantId} reason=no_intelligence_server_configured",
                tenantId);
            return;
        }

        var http = context.GetRequiredService<IHttpClientFactory>().CreateClient(HttpClientName);
        await DeleteAsync(http, baseUrl, config["IntelligenceServer:ServiceToken"], tenantId, context.CancellationToken)
            .ConfigureAwait(false);
        Logger?.LogInformation("tenant.delete.vector_collection deleted tenantId={TenantId}", tenantId);
    }

    /// <summary>Throws on any non-success answer so the step records a failure.</summary>
    public static async Task DeleteAsync(
        HttpClient http, string baseUrl, string? serviceToken, Guid tenantId, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(
            HttpMethod.Delete,
            new Uri(new Uri(baseUrl.TrimEnd('/') + "/"), "kb/vector-db/collections/" + CollectionFor(tenantId)));
        if (!string.IsNullOrWhiteSpace(serviceToken))
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", serviceToken.Trim());
        using var response = await http.SendAsync(request, ct).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
            throw new InvalidOperationException(
                $"Intelligence sidecar refused the collection delete: HTTP {(int)response.StatusCode}.");
    }
}
