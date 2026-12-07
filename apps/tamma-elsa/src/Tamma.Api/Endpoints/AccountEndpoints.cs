using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Auth;
using Tamma.Api.Authorization;
using Tamma.Api.Middleware;
using Tamma.Api.Services.Accounts;
using Tamma.Core.Identity;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>Body of <c>DELETE /api/auth/me</c>: the account's email, typed to confirm.</summary>
public sealed record DeleteAccountRequest(string? ConfirmEmail);

/// <summary>
/// Self-service account deletion and data export (GDPR audit B3/B4).
/// </summary>
public static class AccountEndpoints
{
    /// <summary>
    /// <c>DELETE /api/auth/me</c> — erase the caller's own account. Signed-in
    /// users only (no API keys, no impersonation). The body must repeat the
    /// account email. Platform admins are refused. 409 when the caller is
    /// the only owner of an organization that still has other members.
    /// Organizations where the caller is the only member are purged.
    /// </summary>
    public static async Task<IResult> DeleteMe(
        [FromBody] DeleteAccountRequest? body,
        ClaimsPrincipal principal,
        HttpContext httpContext,
        IUserRepository users,
        IAccountErasureService erasure)
    {
        var userId = principal.GetUserId();
        if (userId is null) return Results.Unauthorized();
        if (principal.FindFirst(ImpersonationContextMiddleware.ImpersonationClaim) is not null)
            return Results.Json(new { error = "impersonation_not_allowed" }, statusCode: StatusCodes.Status403Forbidden);

        var user = await users.GetByIdAsync(userId.Value);
        if (user is null) return Results.NotFound(new { error = "User not found" });

        if (string.Equals(user.PlatformRole, "platform_admin", StringComparison.Ordinal))
            return Results.Json(
                new { error = "platform_admin_delete_blocked", message = "Demote the platform admin role before deleting this account." },
                statusCode: StatusCodes.Status403Forbidden);

        if (string.IsNullOrWhiteSpace(body?.ConfirmEmail)
            || !string.Equals(body.ConfirmEmail.Trim(), user.Email, StringComparison.OrdinalIgnoreCase))
            return Results.BadRequest(new { error = "confirmation_mismatch", message = "Type your account email to confirm." });

        var result = await erasure.EraseAsync(userId.Value, userId.Value, "self-service", httpContext.RequestAborted);
        if (!result.Erased)
            return SoleOwnerConflict(result);

        // Sign this browser out too.
        var config = httpContext.RequestServices?.GetService<IConfiguration>();
        var cookie = new CookieOptions { Path = "/" };
        if (!string.IsNullOrEmpty(config?["Cookie:Domain"])) cookie.Domain = config["Cookie:Domain"];
        httpContext.Response.Cookies.Delete("tamma_session", cookie);

        return Results.Ok(new { ok = true, organizationsDeleted = result.TenantsQueuedForDeletion });
    }

    /// <summary><c>GET /api/auth/me/export</c> — the caller's own data as JSON.</summary>
    public static async Task<IResult> ExportMe(
        ClaimsPrincipal principal,
        HttpContext httpContext,
        IAccountExportService exports)
    {
        var userId = principal.GetUserId();
        if (userId is null) return Results.Unauthorized();
        if (principal.FindFirst(ImpersonationContextMiddleware.ImpersonationClaim) is not null)
            return Results.Json(new { error = "impersonation_not_allowed" }, statusCode: StatusCodes.Status403Forbidden);
        var doc = await exports.ExportUserAsync(userId.Value, httpContext.RequestAborted);
        if (doc is null) return Results.NotFound(new { error = "User not found" });
        return Download(httpContext, doc, $"tamma-account-{userId.Value:N}.json");
    }

    /// <summary>
    /// <c>GET /api/v1/orgs/{tenantId}/export</c> — an organization's data as
    /// JSON. Owner or admin only (membership filter runs first).
    /// </summary>
    public static async Task<IResult> ExportOrg(
        Guid tenantId,
        HttpContext httpContext,
        IAccountExportService exports)
    {
        var role = httpContext.Items[RequireTenantMembershipFilter.TenantRoleItemKey] as string;
        if (!TenantRoleHierarchy.IsAtLeast(role, TenantRoleHierarchy.Admin))
            return Results.Json(new { error = "Requires admin role or higher" }, statusCode: StatusCodes.Status403Forbidden);
        var doc = await exports.ExportTenantAsync(tenantId, httpContext.RequestAborted);
        if (doc is null) return Results.NotFound(new { error = "Organization not found" });
        return Download(httpContext, doc, $"tamma-organization-{tenantId:N}.json");
    }

    internal static IResult SoleOwnerConflict(AccountErasureResult result) => Results.Json(
        new
        {
            error = "user_is_sole_owner",
            message = "You are the only owner of organizations that still have other members. "
                + "Transfer ownership or remove the other members first.",
            soleOwnedTenants = result.BlockingTenants.Select(t => new { tenantId = t.TenantId, name = t.Name, slug = t.Slug }).ToList(),
        },
        statusCode: StatusCodes.Status409Conflict);

    private static IResult Download(HttpContext httpContext, System.Text.Json.Nodes.JsonObject doc, string fileName)
    {
        httpContext.Response.Headers.CacheControl = "no-store";
        httpContext.Response.Headers.ContentDisposition = $"attachment; filename=\"{fileName}\"";
        return Results.Text(doc.ToJsonString(), "application/json");
    }
}
