using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Dtos.KnowledgeBase;
using Tamma.Api.Services.KnowledgeBase;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Minimal-API handlers for the 30 /api/kb/* routes.
///
/// <para>
/// Each handler is a method-group-compatible delegate invoked by Program.cs'
/// <c>MapGet/MapPost/...</c> calls. They take <see cref="IIntelligenceHttpClient"/>
/// from DI and forward to the TS sidecar, returning the sidecar's response
/// verbatim to the caller. This keeps Program.cs wiring unchanged — the only
/// edit needed on the parent side is calling <c>AddKnowledgeBaseServices()</c>
/// (see the extension class of the same name).
/// </para>
///
/// <para>
/// Tenant isolation: the vector search/upsert/delete handlers replace the
/// caller's collection with <see cref="KbTenantCollection.For"/> of the
/// verified tenant. Every other route reads or changes the sidecar's shared
/// state (one index, one RAG pipeline, one MCP pool, cross-collection
/// stats), so Program.cs limits them to platform admins.
/// </para>
/// </summary>
public static class KbEndpoints
{
    // ── Index (6) ────────────────────────────────────────────────────────

    public static async Task<IResult> GetIndexStatus(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetIndexStatusAsync(ct));

    public static async Task<IResult> TriggerIndex(
        [FromServices] IIntelligenceHttpClient client,
        [FromBody] TriggerIndexRequest? body,
        CancellationToken ct)
        => Results.Ok(await client.TriggerIndexAsync(body, ct));

    public static async Task<IResult> GetIndexConfig(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetIndexConfigAsync(ct));

    public static async Task<IResult> UpdateIndexConfig(
        [FromServices] IIntelligenceHttpClient client,
        [FromBody] UpdateIndexConfigRequest body,
        CancellationToken ct)
        => Results.Ok(await client.UpdateIndexConfigAsync(body, ct));

    public static async Task<IResult> GetIndexStats(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetIndexStatsAsync(ct));

    public static async Task<IResult> ClearIndex(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.ClearIndexAsync(ct));

    // ── Vector DB (6) ────────────────────────────────────────────────────

    public static async Task<IResult> GetVectorDbStatus(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetVectorDbStatusAsync(ct));

    public static async Task<IResult> SearchVectors(
        [FromServices] IIntelligenceHttpClient client,
        [FromServices] ITenantContext tenant,
        [FromBody] VectorSearchRequest body,
        CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty) return NoTenant();
        return Results.Ok(await client.SearchVectorsAsync(
            body with { Collection = KbTenantCollection.For(tenantId) }, ct));
    }

    public static async Task<IResult> UpsertVectors(
        [FromServices] IIntelligenceHttpClient client,
        [FromServices] ITenantContext tenant,
        [FromBody] VectorUpsertRequest body,
        CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty) return NoTenant();
        return Results.Ok(await client.UpsertVectorsAsync(
            body with { Collection = KbTenantCollection.For(tenantId) }, ct));
    }

    public static async Task<IResult> DeleteVectors(
        [FromServices] IIntelligenceHttpClient client,
        [FromServices] ITenantContext tenant,
        [FromBody] VectorDeleteRequest body,
        CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty) return NoTenant();
        return Results.Ok(await client.DeleteVectorsAsync(
            body with { Collection = KbTenantCollection.For(tenantId) }, ct));
    }

    private static IResult NoTenant()
        => Results.Problem(
            title: "No active organization",
            detail: "Knowledge-base vectors are scoped to an organization; sign in to one first.",
            statusCode: StatusCodes.Status403Forbidden);

    public static async Task<IResult> GetVectorCollections(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetVectorCollectionsAsync(ct));

    public static async Task<IResult> GetVectorStats(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetVectorStatsAsync(ct));

    // ── RAG (4) ──────────────────────────────────────────────────────────

    public static async Task<IResult> GetRagConfig(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetRagConfigAsync(ct));

    public static async Task<IResult> UpdateRagConfig(
        [FromServices] IIntelligenceHttpClient client,
        [FromBody] UpdateRagConfigRequest body,
        CancellationToken ct)
        => Results.Ok(await client.UpdateRagConfigAsync(body, ct));

    public static async Task<IResult> QueryRag(
        [FromServices] IIntelligenceHttpClient client,
        [FromBody] RagQueryRequest body,
        CancellationToken ct)
        => Results.Ok(await client.QueryRagAsync(body, ct));

    public static async Task<IResult> GetRagMetrics(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetRagMetricsAsync(ct));

    // ── MCP (6 — sidecar KB admin only; tool routes retired by Story 42-6 Part A) ──

    public static async Task<IResult> ListMcpServers(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.ListMcpServersAsync(ct));

    public static async Task<IResult> GetMcpServer(
        [FromServices] IIntelligenceHttpClient client,
        string id,
        CancellationToken ct)
        => Results.Ok(await client.GetMcpServerAsync(id, ct));

    public static async Task<IResult> StartMcpServer(
        [FromServices] IIntelligenceHttpClient client,
        string id,
        CancellationToken ct)
        => Results.Ok(await client.StartMcpServerAsync(id, ct));

    public static async Task<IResult> StopMcpServer(
        [FromServices] IIntelligenceHttpClient client,
        string id,
        CancellationToken ct)
        => Results.Ok(await client.StopMcpServerAsync(id, ct));

    public static async Task<IResult> GetMcpConfig(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetMcpConfigAsync(ct));

    public static async Task<IResult> UpdateMcpConfig(
        [FromServices] IIntelligenceHttpClient client,
        [FromBody] UpdateMcpConfigRequest body,
        CancellationToken ct)
        => Results.Ok(await client.UpdateMcpConfigAsync(body, ct));

    // ── Context (3) ──────────────────────────────────────────────────────

    public static async Task<IResult> GetContextHistory(
        [FromServices] IIntelligenceHttpClient client,
        [FromQuery(Name = "limit")] int? limit,
        CancellationToken ct)
        => Results.Ok(await client.GetContextHistoryAsync(limit, ct));

    public static async Task<IResult> PostContextFeedback(
        [FromServices] IIntelligenceHttpClient client,
        [FromBody] ContextFeedbackRequest body,
        CancellationToken ct)
        => Results.Ok(await client.PostContextFeedbackAsync(body, ct));

    public static async Task<IResult> GetContextConfig(
        [FromServices] IIntelligenceHttpClient client,
        CancellationToken ct)
        => Results.Ok(await client.GetContextConfigAsync(ct));

    // ── Analytics (3) ────────────────────────────────────────────────────

    public static async Task<IResult> GetKbAnalytics(
        [FromServices] IIntelligenceHttpClient client,
        [FromQuery(Name = "start")] string? start,
        [FromQuery(Name = "end")] string? end,
        CancellationToken ct)
        => Results.Ok(await client.GetAnalyticsAsync(start, end, ct));

    public static async Task<IResult> GetKbUsage(
        [FromServices] IIntelligenceHttpClient client,
        [FromQuery(Name = "start")] string? start,
        [FromQuery(Name = "end")] string? end,
        CancellationToken ct)
        => Results.Ok(await client.GetUsageAsync(start, end, ct));

    public static async Task<IResult> GetKbCosts(
        [FromServices] IIntelligenceHttpClient client,
        [FromQuery(Name = "start")] string? start,
        [FromQuery(Name = "end")] string? end,
        CancellationToken ct)
        => Results.Ok(await client.GetCostsAsync(start, end, ct));
}
