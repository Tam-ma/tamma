using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Tamma.Data;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>
/// <c>POST /api/access/requests/{requestId}/decision</c>: a tenant owner or admin answers a
/// <c>server-access</c> or <c>user-data-access</c> request with <c>approve</c> or
/// <c>reject</c>. The tenant and the approver come from the caller, never from the body; the
/// org's member count is read here so the workflow can require a second person for prod user
/// data. The API forwards to the engine's internal resume route
/// (<c>/elsa/api/adl/access-approval/resume</c>), which the public proxy does not expose.
/// </summary>
public static class AccessEndpoints
{
    internal const string ElsaClientName = Services.Ci.CiCompletionPollerService.ElsaClientName;
    internal const string ResumePath = "/elsa/api/adl/access-approval/resume";

    public sealed record DecisionRequest(string? Decision);

    public static async Task<IResult> Decide(
        [FromRoute] string requestId,
        [FromBody] DecisionRequest request,
        [FromServices] ITenantContext tenantContext,
        [FromServices] ITenantMembershipRepository memberships,
        [FromServices] IHttpClientFactory httpClientFactory,
        ClaimsPrincipal principal,
        CancellationToken ct)
    {
        if (tenantContext.TenantId is not { } tenantId)
            return Results.BadRequest(new { error = "a tenant is required" });
        var decision = request.Decision?.Trim().ToLowerInvariant();
        if (decision is not ("approve" or "reject"))
            return Results.BadRequest(new { error = "decision must be approve or reject" });
        if (string.IsNullOrWhiteSpace(requestId) || requestId.Length > 64)
            return Results.BadRequest(new { error = "requestId is required" });

        // Only a known tenant owner or admin answers; a caller with no user id (a service key)
        // or another role is refused.
        var approverUserId = AdlEndpoints.ResolveApproverUserId(principal);
        if (approverUserId == Guid.Empty)
            return Results.Json(new { error = "a tenant owner or admin must answer" }, statusCode: StatusCodes.Status403Forbidden);
        var role = await memberships.GetRoleAsync(tenantId, approverUserId).ConfigureAwait(false);
        if (role is not (Authorization.TenantRoleHierarchy.Owner or Authorization.TenantRoleHierarchy.Admin))
            return Results.Json(new { error = "a tenant owner or admin must answer" }, statusCode: StatusCodes.Status403Forbidden);

        var (_, memberCount) = await memberships.ListByTenantAsync(tenantId, 1, 0).ConfigureAwait(false);

        var engine = httpClientFactory.CreateClient(ElsaClientName);
        using var response = await engine.PostAsJsonAsync(ResumePath, new
        {
            tenantId = tenantId.ToString(),
            requestId = requestId.Trim(),
            decision,
            approver = AdlEndpoints.ResolveApprover(principal),
            approverUserId = approverUserId.ToString(),
            memberCount,
        }, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
    }
}
