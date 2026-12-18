using System.Net.Http.Json;
using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Tamma.Data;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>
/// <c>POST /api/adl/rollback-approval/resume</c> (Story 41-31): a tenant owner or admin answers an
/// <c>emergency-rollback</c> run that is waiting for approval, with <c>approve</c> or
/// <c>reject</c>. The tenant and the approver come from the caller, never from the body. The API
/// forwards to the engine's internal resume route (<c>/elsa/api/adl/rollback-approval/resume</c>),
/// which the public proxy does not expose.
///
/// <para>The <c>approvalId</c> is the run's workflow instance id; it is in the run's
/// <c>DEPLOY.ROLLBACK.APPROVAL_REQUESTED</c> event and in the start response.</para>
/// </summary>
public static class RollbackEndpoints
{
    internal const string ElsaClientName = Services.Ci.CiCompletionPollerService.ElsaClientName;
    internal const string ResumePath = "/elsa/api/adl/rollback-approval/resume";

    public sealed record ApprovalRequest(string? ApprovalId, string? Decision, string? Feedback);

    public static async Task<IResult> ResumeApproval(
        [FromBody] ApprovalRequest request,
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
        var approvalId = request.ApprovalId?.Trim() ?? "";
        if (approvalId.Length == 0 || approvalId.Length > 64)
            return Results.BadRequest(new { error = "approvalId is required" });

        // Only a known tenant owner or admin answers; a caller with no user id (a service key)
        // or another role is refused.
        var approverUserId = AdlEndpoints.ResolveApproverUserId(principal);
        if (approverUserId == Guid.Empty)
            return Results.Json(new { error = "a tenant owner or admin must answer" }, statusCode: StatusCodes.Status403Forbidden);
        var role = await memberships.GetRoleAsync(tenantId, approverUserId).ConfigureAwait(false);
        if (role is not (Authorization.TenantRoleHierarchy.Owner or Authorization.TenantRoleHierarchy.Admin))
            return Results.Json(new { error = "a tenant owner or admin must answer" }, statusCode: StatusCodes.Status403Forbidden);

        var engine = httpClientFactory.CreateClient(ElsaClientName);
        using var response = await engine.PostAsJsonAsync(ResumePath, new
        {
            tenantId = tenantId.ToString(),
            approvalId,
            decision,
            feedback = request.Feedback ?? "",
            approver = AdlEndpoints.ResolveApprover(principal),
        }, ct).ConfigureAwait(false);
        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        return Results.Content(body, "application/json", statusCode: (int)response.StatusCode);
    }
}
