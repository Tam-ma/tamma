using System.Security.Claims;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Auth;
using Tamma.Api.Authorization;
using Tamma.Api.Middleware;
using Tamma.Api.Services.Accounts;
using Tamma.Api.Dtos.Admin;
using Tamma.Core.Identity;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>Body of <c>DELETE /api/auth/me</c>: the account's email, typed to confirm.</summary>
public sealed record DeleteAccountRequest(string? ConfirmEmail);

/// <summary>Body of <c>PATCH /api/auth/me</c>: the fields the caller may change on their own profile.</summary>
public sealed record UpdateMeRequest(string? DisplayName);

/// <summary>Body of <c>POST /api/auth/me/keys</c>.</summary>
public sealed record CreateMyApiKeyRequest(string? Label);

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

    internal const int MaxDisplayNameLength = 100;
    internal const int MaxApiKeyLabelLength = 100;

    /// <summary>
    /// <c>PATCH /api/auth/me</c> — change the caller's own display name.
    /// Signed-in users only (no API keys, no impersonation). Email is not
    /// editable here (it is the sign-in identity).
    /// </summary>
    public static async Task<IResult> UpdateMe(
        [FromBody] UpdateMeRequest? body,
        ClaimsPrincipal principal,
        IUserRepository users)
    {
        var userId = principal.GetUserId();
        if (userId is null) return Results.Unauthorized();
        if (IsImpersonating(principal)) return ImpersonationRefused();

        if (body?.DisplayName is null)
            return Results.BadRequest(new { error = "No fields to update" });
        var displayName = body.DisplayName.Trim();
        if (displayName.Length == 0 || displayName.Length > MaxDisplayNameLength)
            return Results.BadRequest(new { error = $"Display name must be between 1 and {MaxDisplayNameLength} characters" });

        var user = await users.GetByIdAsync(userId.Value);
        if (user is null) return Results.NotFound(new { error = "User not found" });

        user.DisplayName = displayName;
        await users.UpdateAsync(user);
        return Results.Ok(new { id = user.Id, email = user.Email, displayName = user.DisplayName });
    }

    /// <summary>
    /// <c>GET /api/auth/me/keys</c> — the caller's own personal API keys in
    /// the active organization. Same <c>{ apiKeys: [...] }</c> shape as the
    /// admin route, but the owner and tenant come from the session, never the
    /// path, so a member can use it and cannot see anyone else's keys.
    /// </summary>
    public static async Task<IResult> ListMyApiKeys(
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        IApiKeyRepository apiKeys)
    {
        var userId = principal.GetUserId();
        if (userId is null) return Results.Unauthorized();
        if (tenantContext.TenantId is not { } tenantId) return NoActiveOrganization();

        var keys = await apiKeys.ListByOwnerAsync(userId.Value.ToString());
        return Results.Ok(new UserApiKeyListResponse(
            keys.Where(k => IsOwnKeyInTenant(k, userId.Value, tenantId))
                .Select(k => new UserApiKeyEntry(
                    k.Id, k.KeyPrefix, k.Label, k.OwnerId, k.LastUsedAt, k.CreatedAt, k.RevokedAt))
                .ToList()));
    }

    /// <summary>
    /// <c>POST /api/auth/me/keys</c> — mint a personal key for the caller in
    /// the active organization. The raw key is returned once.
    /// </summary>
    public static async Task<IResult> CreateMyApiKey(
        [FromBody] CreateMyApiKeyRequest? body,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        IApiKeyRepository apiKeys)
    {
        var userId = principal.GetUserId();
        if (userId is null) return Results.Unauthorized();
        if (IsImpersonating(principal)) return ImpersonationRefused();
        if (tenantContext.TenantId is not { } tenantId) return NoActiveOrganization();

        var label = body?.Label?.Trim() ?? "";
        if (label.Length == 0 || label.Length > MaxApiKeyLabelLength)
            return Results.BadRequest(new { error = $"Label must be between 1 and {MaxApiKeyLabelLength} characters" });

        var rawKey = ApiKeyHasher.NewKey();
        var apiKey = await apiKeys.CreateAsync(new ApiKey
        {
            Scope = "user",
            OwnerId = userId.Value.ToString(),
            KeyHash = ApiKeyHasher.Hash(rawKey),
            KeyPrefix = ApiKeyHasher.Prefix(rawKey),
            Label = label,
            Permissions = ["dashboard:view", "workflows:view"],
            TenantId = tenantId,
        });

        return Results.Created($"/api/auth/me/keys/{apiKey.Id}",
            new CreateUserApiKeyResponse(apiKey.Id, rawKey, apiKey.KeyPrefix, apiKey.Label, apiKey.CreatedAt));
    }

    /// <summary>
    /// <c>DELETE /api/auth/me/keys/{keyId}</c> — revoke one of the caller's own
    /// keys. A key owned by someone else, or minted in another organization,
    /// is reported as not found.
    /// </summary>
    public static async Task<IResult> RevokeMyApiKey(
        Guid keyId,
        ClaimsPrincipal principal,
        ITenantContext tenantContext,
        IApiKeyRepository apiKeys)
    {
        var userId = principal.GetUserId();
        if (userId is null) return Results.Unauthorized();
        if (IsImpersonating(principal)) return ImpersonationRefused();
        if (tenantContext.TenantId is not { } tenantId) return NoActiveOrganization();

        var key = await apiKeys.GetByIdAsync(keyId);
        if (key is null || !IsOwnKeyInTenant(key, userId.Value, tenantId))
            return Results.NotFound(new { error = "API key not found" });

        await apiKeys.RevokeAsync(keyId);
        return Results.Ok(new { ok = true });
    }

    private static bool IsOwnKeyInTenant(ApiKey key, Guid userId, Guid tenantId) =>
        string.Equals(key.Scope, "user", StringComparison.Ordinal)
        && string.Equals(key.OwnerId, userId.ToString(), StringComparison.OrdinalIgnoreCase)
        && key.TenantId == tenantId;

    private static bool IsImpersonating(ClaimsPrincipal principal) =>
        principal.FindFirst(ImpersonationContextMiddleware.ImpersonationClaim) is not null;

    private static IResult ImpersonationRefused() =>
        Results.Json(new { error = "impersonation_not_allowed" }, statusCode: StatusCodes.Status403Forbidden);

    private static IResult NoActiveOrganization() =>
        Results.BadRequest(new { error = "no_active_organization" });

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
