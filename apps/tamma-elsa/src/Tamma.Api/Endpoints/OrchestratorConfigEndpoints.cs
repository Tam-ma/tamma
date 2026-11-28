using System.Security.Claims;
using System.Text.Json;
using Tamma.Api.Auth;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.PromptStore;
using Tamma.Core;
using Tamma.Data;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Story 39-17 (AC6 / D8) — minimal-API handlers for <c>/api/orchestrator/config</c>.
/// Reads require <c>AuthenticatedAny</c>; writes require <c>OrchestratorManage</c>
/// (<c>orchestrator:manage</c> for a tenant administrator or owner).
/// </summary>
public static class OrchestratorConfigEndpoints
{
    public static IResult GetDefaults() => Results.Ok(OrchestratorAgentDefaults.Config);

    public static async Task<IResult> GetEffective(
        IOrchestratorConfigService service,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        CancellationToken ct)
    {
        try
        {
            if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
                return Results.NotFound(new { error = "no_active_tenant" });
            return Results.Ok(await service.ResolveForTenantAsync(tenantId, ct));
        }
        catch (TammaError te)
        {
            return Results.BadRequest(new { error = te.Message, code = te.Code });
        }
        catch (JsonException jx)
        {
            return Results.BadRequest(new
            {
                error = "Stored orchestrator configuration JSON is malformed. DELETE /api/orchestrator/config to reset.",
                code = "ORCHESTRATOR.CONFIG.CORRUPT",
                detail = jx.Message,
            });
        }
    }

    public static async Task<IResult> Upsert(
        OrchestratorAgentConfig request,
        IOrchestratorConfigService service,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        CancellationToken ct)
    {
        if (request is null)
            return Results.BadRequest(new { error = "Configuration payload is required.", code = "ORCHESTRATOR.CONFIG.INVALID" });

        var userId = principal.GetUserId();
        try
        {
            if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
                return Results.NotFound(new { error = "no_active_tenant" });
            return Results.Ok(await service.UpsertForTenantAsync(tenantId, userId, request, ct));
        }
        catch (TammaError te)
        {
            return Results.BadRequest(new { error = te.Message, code = te.Code });
        }
    }

    public static async Task<IResult> Delete(
        IOrchestratorConfigService service,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        CancellationToken ct)
    {
        var userId = principal.GetUserId();
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        var deleted = await service.DeleteForTenantAsync(tenantId, userId, ct);
        return deleted
            ? Results.Ok(new { message = "Orchestrator configuration reset to defaults." })
            : Results.NotFound(new { error = "Orchestrator configuration override not found." });
    }
}
