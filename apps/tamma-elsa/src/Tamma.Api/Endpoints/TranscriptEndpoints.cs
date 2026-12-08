using System.Security.Claims;
using Tamma.Api.Services.Compliance;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Issue #440 — the tenant's setting for keeping model prompts and responses.
/// <list type="bullet">
///   <item><c>GET /api/v1/compliance/transcripts/policy</c> (<c>SettingsView</c>) — the current setting;
///     off with 30-day retention when never set.</item>
///   <item><c>PUT /api/v1/compliance/transcripts/policy</c> (<c>SettingsManage</c>: owner/admin) —
///     <c>{ "enabled": bool, "retentionDays": 1–3650 }</c>.</item>
/// </list>
/// Stored transcripts are masked and sealed with the tenant's key; they are read only through
/// the organization data export.
/// </summary>
public static class TranscriptEndpoints
{
    public sealed record PolicyRequest(bool? Enabled, int? RetentionDays);

    public static async Task<IResult> GetPolicy(ITenantContext tenant, ITranscriptStore store, CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        return Results.Ok(await store.GetPolicyAsync(tenantId, ct).ConfigureAwait(false));
    }

    public static async Task<IResult> PutPolicy(
        PolicyRequest? body, ITenantContext tenant, ITranscriptStore store, ClaimsPrincipal user, CancellationToken ct)
    {
        if (tenant.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        if (body?.Enabled is not bool enabled)
            return Results.BadRequest(new { error = "enabled_required" });
        var days = body.RetentionDays ?? TranscriptStore.DefaultRetentionDays;
        if (days is < 1 or > TranscriptStore.MaxRetentionDays)
            return Results.BadRequest(new { error = "retention_days_out_of_range", min = 1, max = TranscriptStore.MaxRetentionDays });

        Guid? by = Guid.TryParse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub"), out var id) ? id : null;
        return Results.Ok(await store.SetPolicyAsync(tenantId, enabled, days, by, ct).ConfigureAwait(false));
    }
}
