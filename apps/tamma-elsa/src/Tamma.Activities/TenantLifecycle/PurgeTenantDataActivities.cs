using System.Net.Http.Headers;
using System.Text.Json;
using Elsa.Common.Entities;
using Elsa.Common.Models;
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
//   2. Control-plane domain_events rows carrying the tenant id.
//   3. The tenant's vector collection in the intelligence sidecar.
// Each step is continue-on-error (CleanupStepActivity) and skips when the
// delete was cancelled. TENANT.PURGED.SUCCESS is only emitted by the
// terminal when every step, these included, succeeded.
// ═══════════════════════════════════════════════════════════════════════

public static class PurgeSteps
{
    public const string ElsaHistory = "purge-elsa-history";
    public const string ControlPlaneEvents = "purge-cp-domain-events";
    public const string VectorCollection = "delete-vector-collection";
}

/// <summary>
/// Deletes every Elsa workflow instance that belongs to the tenant: its
/// correlation id, input or properties carry the tenant id. Deletion goes
/// through <see cref="IWorkflowInstanceManager.BulkDeleteAsync"/>, which also
/// removes bookmarks, activity execution records and execution logs. The
/// running delete workflow itself is kept (it holds only the tenant id).
/// </summary>
[Activity(
    "Tamma.TenantLifecycle",
    "Purge Tenant Elsa History",
    "Delete the tenant's Elsa workflow instances and their logs. Continue-on-error.",
    Kind = ActivityKind.Task)]
public sealed class PurgeTenantElsaHistoryActivity : CleanupStepActivity
{
    public const int PageSize = 200;

    public override string StepName => PurgeSteps.ElsaHistory;

    protected override async Task DoStepAsync(ActivityExecutionContext context, Guid tenantId)
    {
        var store = context.GetRequiredService<IWorkflowInstanceStore>();
        var manager = context.GetRequiredService<IWorkflowInstanceManager>();
        var self = context.WorkflowExecutionContext.Id;
        var ct = context.CancellationToken;

        var ids = new List<string>();
        for (var offset = 0; ; offset += PageSize)
        {
            var page = await store.FindManyAsync(
                new WorkflowInstanceFilter(),
                PageArgs.FromRange(offset, PageSize),
                new WorkflowInstanceOrder<DateTimeOffset>(x => x.CreatedAt, OrderDirection.Ascending),
                ct).ConfigureAwait(false);
            ids.AddRange(page.Items
                .Where(i => i.Id != self && BelongsToTenant(i, tenantId))
                .Select(i => i.Id));
            if (page.Items.Count < PageSize) break;
        }

        var deleted = 0L;
        foreach (var batch in ids.Chunk(100))
        {
            deleted += await manager.BulkDeleteAsync(
                new WorkflowInstanceFilter { Ids = batch.ToList() }, ct).ConfigureAwait(false);
        }

        Logger?.LogInformation(
            "tenant.delete.purge_elsa_history tenantId={TenantId} matched={Matched} deleted={Deleted}",
            tenantId, ids.Count, deleted);
    }

    /// <summary>Whether the instance's correlation id, input or properties name the tenant.</summary>
    public static bool BelongsToTenant(WorkflowInstance instance, Guid tenantId)
    {
        var d = tenantId.ToString("D");
        var n = tenantId.ToString("N");
        bool Names(object? value)
        {
            var text = value switch
            {
                null => null,
                string s => s,
                JsonElement e => e.ToString(),
                _ => Convert.ToString(value, System.Globalization.CultureInfo.InvariantCulture),
            };
            return text is not null
                && (text.Contains(d, StringComparison.OrdinalIgnoreCase)
                    || text.Contains(n, StringComparison.OrdinalIgnoreCase));
        }

        if (Names(instance.CorrelationId)) return true;
        var state = instance.WorkflowState;
        if (state is null) return false;
        if (state.Input?.Values.Any(Names) == true) return true;
        if (state.Properties?.Values.Any(Names) == true) return true;
        return false;
    }
}

/// <summary>
/// Deletes the tenant's rows from the control-plane <c>domain_events</c>
/// table (events written there before the per-tenant split, or by paths that
/// still append centrally). The tenant schema's own events go with the
/// schema drop; <c>platform_events</c> and <c>audit_records</c> are kept as
/// the operator's record of the deletion.
/// </summary>
[Activity(
    "Tamma.TenantLifecycle",
    "Purge Tenant Control-Plane Events",
    "Delete the tenant's rows from control-plane domain_events. Continue-on-error.",
    Kind = ActivityKind.Task)]
public sealed class PurgeTenantControlPlaneEventsActivity : CleanupStepActivity
{
    public override string StepName => PurgeSteps.ControlPlaneEvents;

    protected override async Task DoStepAsync(ActivityExecutionContext context, Guid tenantId)
    {
        var factory = context.GetRequiredService<IDbContextFactory<ControlPlaneDbContext>>();
        await using var db = await factory.CreateDbContextAsync(context.CancellationToken).ConfigureAwait(false);
        var deleted = await PurgeAsync(db, tenantId, context.CancellationToken).ConfigureAwait(false);
        Logger?.LogInformation(
            "tenant.delete.purge_cp_events tenantId={TenantId} deleted={Deleted}", tenantId, deleted);
    }

    public static Task<int> PurgeAsync(ControlPlaneDbContext db, Guid tenantId, CancellationToken ct)
        => db.DomainEvents.IgnoreQueryFilters()
            .Where(e => e.TenantId == tenantId)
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
