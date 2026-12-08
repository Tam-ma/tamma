using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Auth;
using Tamma.Api.Dtos.Admin;
using Tamma.Api.Dtos.Audit;
using Tamma.Api.Services;
using Tamma.Api.Services.Accounts;
using Tamma.Api.Services.Audit;
using Tamma.Core.Audit;
using Tamma.Api.Services.PromptStore;
using Microsoft.EntityFrameworkCore;
using Tamma.Api.Services.Provisioning;
using Tamma.Api.Services.Provisioning.Cranl;
using Tamma.Api.Services.Provisioning.V2;
using Tamma.Api.Services.Provisioning.V2.Cranl;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

public static class AdminEndpoints
{
    private static readonly string[] AllowedRoles = { "owner", "admin", "member" };

    /// <summary>
    /// Aggregates infrastructure health probes (Postgres + 4 HTTP services) in
    /// parallel. Mirrors the TS <c>/api/admin/health</c> envelope shape:
    /// <c>{ services: ServiceCheck[], checkedAt: string }</c>.
    /// </summary>
    public static async Task<IResult> GetHealth(IAdminHealthService healthService, CancellationToken ct)
    {
        var result = await healthService.GetHealthAsync(ct);
        return Results.Ok(result);
    }

    /// <summary>
    /// Service-key creator. Uses centralized <see cref="ApiKeyHasher"/> so
    /// service / user / installation keys share the <c>tamma_sk_</c> prefix +
    /// base64url + SHA-256 hash format. Audit findings 003 / 020.
    /// </summary>
    public static async Task<IResult> CreateServiceKey(
        CreateServiceKeyRequest req,
        IApiKeyRepository apiKeyRepo)
    {
        if (string.IsNullOrWhiteSpace(req.ServiceName))
            return Results.BadRequest(new { error = "serviceName is required" });

        var rawKey = ApiKeyHasher.NewKey();
        var keyHash = ApiKeyHasher.Hash(rawKey);
        var prefix = ApiKeyHasher.Prefix(rawKey);

        var apiKey = await apiKeyRepo.CreateAsync(new ApiKey
        {
            Scope = "service",
            OwnerId = req.ServiceName,
            KeyHash = keyHash,
            KeyPrefix = prefix,
            Label = req.Label,
            Permissions = req.Permissions,
            TenantId = null // service keys are not tenant-scoped at creation
        });

        return Results.Created($"/api/admin/service-keys/{apiKey.Id}",
            new ServiceKeyResponse(
                apiKey.Id,
                apiKey.OwnerId,
                apiKey.Label,
                apiKey.KeyPrefix,
                apiKey.Permissions,
                apiKey.CreatedAt,
                apiKey.LastUsedAt,
                apiKey.RevokedAt,
                apiKey.RotatedFromId,
                rawKey));
    }

    public static async Task<IResult> ListServiceKeys(IApiKeyRepository apiKeyRepo)
    {
        var keys = await apiKeyRepo.ListByScopeAsync("service");
        var response = keys.Select(k =>
            new ServiceKeyResponse(
                k.Id,
                k.OwnerId,
                k.Label,
                k.KeyPrefix,
                k.Permissions,
                k.CreatedAt,
                k.LastUsedAt,
                k.RevokedAt,
                k.RotatedFromId)).ToList();
        return Results.Ok(response);
    }

    public static async Task<IResult> RotateServiceKey(Guid id, IApiKeyRepository apiKeyRepo)
    {
        var existing = await apiKeyRepo.GetByIdAsync(id);
        if (existing is null)
            return Results.NotFound(new { error = "Service key not found" });

        var rawKey = ApiKeyHasher.NewKey();
        var keyHash = ApiKeyHasher.Hash(rawKey);
        var prefix = ApiKeyHasher.Prefix(rawKey);
        var newKey = await apiKeyRepo.RotateAsync(id, keyHash, prefix);
        return Results.Ok(new ServiceKeyResponse(
            newKey.Id,
            newKey.OwnerId,
            newKey.Label,
            newKey.KeyPrefix,
            newKey.Permissions,
            newKey.CreatedAt,
            newKey.LastUsedAt,
            newKey.RevokedAt,
            newKey.RotatedFromId,
            rawKey,
            "Store this key securely. It cannot be retrieved again. Old key is valid for 24h."));
    }

    public static async Task<IResult> DeleteServiceKey(Guid id, IApiKeyRepository apiKeyRepo)
    {
        var existing = await apiKeyRepo.GetByIdAsync(id);
        if (existing is null)
            return Results.NotFound(new { error = "Service key not found" });
        await apiKeyRepo.RevokeAsync(id);
        return Results.NoContent();
    }

    public static async Task<IResult> ListUsers(
        IUserRepository userRepo,
        int? limit,
        int? offset,
        string? role)
    {
        var (users, total) = await userRepo.ListAsync(limit ?? 50, offset ?? 0, role);
        var response = users.Select(u =>
            new AdminUserResponse(u.Id, u.Email, u.DisplayName, u.Role, u.IsActive, u.CreatedAt)).ToList();
        return Results.Ok(new { users = response, total });
    }

    public static async Task<IResult> GetUser(Guid id, IUserRepository userRepo)
    {
        var user = await userRepo.GetByIdAsync(id);
        if (user is null) return Results.NotFound(new { error = "User not found" });
        return Results.Ok(new AdminUserResponse(user.Id, user.Email, user.DisplayName, user.Role, user.IsActive, user.CreatedAt));
    }

    public static async Task<IResult> UpdateUserRole(
        Guid id,
        UpdateUserRoleRequest req,
        IUserRepository userRepo,
        ITenantMembershipRepository membershipRepo,
        ITenantContext tenantContext,
        ClaimsPrincipal principal,
        [FromServices] ILoggerFactory loggerFactory)
    {
        // Audit finding 018: full guard set.
        if (string.IsNullOrEmpty(req.Role) || !AllowedRoles.Contains(req.Role))
            return Results.BadRequest(new
            {
                error = "Invalid role. Must be one of: owner, admin, member"
            });

        var callerSub = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (Guid.TryParse(callerSub, out var callerId) && callerId == id)
            return Results.BadRequest(new { error = "Cannot change your own role" });

        var callerRole = principal.FindFirst("role")?.Value
            ?? principal.FindFirst(ClaimTypes.Role)?.Value
            ?? "member";

        // Owner-only promotions: route is gated PlatformOwnerAccess in
        // Program.cs (Story 28-R2 / PF-S1) so this is mostly defense-in-
        // depth — but it makes the policy explicit for readers. Note: the
        // per-tenant `role` claim is still consulted here because per-
        // tenant role assignments (owner/admin/member) flow through this
        // route too; the platform-admin gate at the route layer keeps
        // non-platform users out altogether.
        if ((req.Role == "owner" || req.Role == "admin") && callerRole != "owner")
            return Results.Json(
                new { error = "Only owners can promote to admin or owner" },
                statusCode: 403);

        var user = await userRepo.GetByIdAsync(id);
        if (user is null) return Results.NotFound(new { error = "User not found" });

        // Story 28-R2 / PF-S1 — defense-in-depth: refuse to demote another
        // platform admin via this surface. The route is gated
        // PlatformOwnerAccess so the caller IS a platform admin; without
        // this guard one platform admin could strip the per-tenant role
        // of another platform admin (the platform_role column itself is
        // not editable from this endpoint, but combined with future
        // `platformRole` editing this becomes a privilege-escalation
        // primitive). Self-demotion is allowed; cross-platform-admin
        // demotion is not.
        if (string.Equals(user.PlatformRole, "platform_admin", StringComparison.Ordinal)
            && Guid.TryParse(callerSub, out var actor) && actor != id)
        {
            loggerFactory.CreateLogger(typeof(AdminEndpoints).FullName!)
                .LogWarning(
                    "USER.ROLE_CHANGE.BLOCKED targetUserId={TargetUserId} targetPlatformRole={TargetPlatformRole} actor={Actor} reason=cross_platform_admin_demote",
                    id, user.PlatformRole, callerSub ?? "(unknown)");
            return Results.Json(
                new
                {
                    error = "cross_platform_admin_demote_blocked",
                    message = "Cannot change the per-tenant role of another platform admin via this endpoint."
                },
                statusCode: 403);
        }

        var oldRole = user.Role;
        if (tenantContext.TenantId.HasValue)
            await membershipRepo.UpdateRoleAsync(tenantContext.TenantId.Value, id, req.Role);

        user.Role = req.Role;
        await userRepo.UpdateAsync(user);

        // Story 28-R2 / PF-S1 — structured audit log for the platform-
        // admin-scoped mutation. Includes the actor's principal id, the
        // actor's email (if present in the JWT), the target user, both
        // roles. Audit log search-friendly key is USER.ROLE_CHANGED.SUCCESS.
        var actorEmail = principal.FindFirst(JwtRegisteredClaimNames.Email)?.Value
            ?? principal.FindFirst(ClaimTypes.Email)?.Value
            ?? "(unknown)";
        loggerFactory.CreateLogger(typeof(AdminEndpoints).FullName!)
            .LogInformation(
                "USER.ROLE_CHANGED.SUCCESS targetUserId={TargetUserId} targetPlatformRole={TargetPlatformRole} oldRole={OldRole} newRole={NewRole} actorUserId={ActorUserId} actorEmail={ActorEmail}",
                id, user.PlatformRole, oldRole, req.Role, callerSub ?? "(unknown)", actorEmail);

        return Results.Ok(new { message = "Role updated" });
    }

    public static async Task<IResult> DeleteUser(
        Guid id,
        IUserRepository userRepo,
        IApiKeyRepository apiKeyRepo,
        ITenantMembershipRepository membershipRepo,
        IRefreshTokenRepository refreshTokenRepo,
        IAccountErasureService erasure,
        ClaimsPrincipal principal,
        [FromServices] ILoggerFactory loggerFactory)
    {
        // Audit finding 019: cascade + self-protection + audit log +
        // sole-owner guard.
        var callerSub = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        if (Guid.TryParse(callerSub, out var callerId) && callerId == id)
            return Results.BadRequest(new { error = "Cannot delete yourself" });

        var user = await userRepo.GetByIdAsync(id);
        if (user is null)
            return Results.NotFound(new { error = "User not found" });

        // Story 28-R2 / PF-S1 — defense-in-depth: refuse to delete another
        // platform admin via this surface. The route is gated
        // PlatformOwnerAccess so the caller IS a platform admin; that
        // does not authorise one platform admin to nuke another. Removing
        // a platform admin requires an explicit DB-side update of
        // users.platform_role first (or running this endpoint against the
        // same caller — self-deletion is already refused above for other
        // reasons). Self-deletion of one's own platform-admin role would
        // never reach this guard.
        if (string.Equals(user.PlatformRole, "platform_admin", StringComparison.Ordinal))
        {
            loggerFactory.CreateLogger(typeof(AdminEndpoints).FullName!)
                .LogWarning(
                    "USER.DELETE.BLOCKED targetUserId={TargetUserId} targetPlatformRole={TargetPlatformRole} actor={Actor} reason=cross_platform_admin_delete",
                    id, user.PlatformRole, callerSub ?? "(unknown)");
            return Results.Json(
                new
                {
                    error = "cross_platform_admin_delete_blocked",
                    message = "Cannot delete a platform admin via this endpoint. "
                        + "Demote the user (set users.platform_role = 'user') first."
                },
                statusCode: 403);
        }

        // Sole-owner guard (audit finding auth/019 follow-up). If this user
        // is the only owner of ANY tenant, refuse the delete with a 409 +
        // remediation hint — the caller must first promote another member
        // or invoke POST /api/v1/orgs/{tenantId}/transfer-ownership.
        // Otherwise the cascade below would orphan those tenants.
        var soleOwned = await membershipRepo.ListSoleOwnedTenantsAsync(id);
        if (soleOwned.Count > 0)
        {
            return Results.Json(
                new
                {
                    error = "user_is_sole_owner",
                    message = "Cannot delete a user who is the sole owner of one or more organizations. "
                        + "Promote another member to owner first, or transfer ownership to an existing member.",
                    soleOwnedTenants = soleOwned.Select(t => new
                    {
                        tenantId = t.TenantId,
                        name = t.Name,
                        slug = t.Slug,
                    }).ToList(),
                },
                statusCode: StatusCodes.Status409Conflict);
        }

        // GDPR audit B3: erase, not just soft-delete — the email, name,
        // GitHub id and password hash are removed; sessions, API keys and
        // memberships end. The sole-owner guard above means no
        // organization is deleted from here.
        var erased = await erasure.EraseAsync(id, Guid.TryParse(callerSub, out var actor) ? actor : Guid.Empty, "admin", CancellationToken.None);
        if (!erased.Erased)
            return AccountEndpoints.SoleOwnerConflict(erased);

        // Story 28-R2 / PF-S1 — structured audit log for the platform-
        // admin-scoped mutation.
        var actorEmail = principal.FindFirst(JwtRegisteredClaimNames.Email)?.Value
            ?? principal.FindFirst(ClaimTypes.Email)?.Value
            ?? "(unknown)";
        loggerFactory.CreateLogger(typeof(AdminEndpoints).FullName!)
            .LogInformation(
                "USER.DELETED.SUCCESS targetUserId={TargetUserId} actorUserId={ActorUserId} actorEmail={ActorEmail}",
                id, callerSub ?? "(unknown)", actorEmail);

        return Results.Ok(new { ok = true });
    }

    public static async Task<IResult> InviteUser(
        InviteUserRequest req,
        IInviteRepository inviteRepo,
        ITenantContext tenantContext,
        System.Security.Claims.ClaimsPrincipal principal)
    {
        if (!tenantContext.TenantId.HasValue)
            return Results.BadRequest(new { error = "No tenant context" });

        var userId = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? principal.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        if (string.IsNullOrEmpty(userId) || !Guid.TryParse(userId, out var inviterId))
            return Results.BadRequest(new { error = "Authenticated user identity required" });

        if (!Tamma.Core.Identity.EmailNormalizer.TryNormalize(req.Email, out var inviteEmail))
            return Results.BadRequest(new { error = "A valid email address is required" });

        var token = Guid.NewGuid().ToString("N");
        var tokenHash = Convert.ToHexString(System.Security.Cryptography.SHA256
            .HashData(System.Text.Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

        var invite = await inviteRepo.CreateAsync(new UserInvite
        {
            TenantId = tenantContext.TenantId.Value,
            Email = inviteEmail,
            Role = req.Role,
            InviteTokenHash = tokenHash,
            InvitedBy = inviterId,
            ExpiresAt = DateTime.UtcNow.AddDays(7)
        });

        return Results.Created($"/api/admin/users/invites/{invite.Id}",
            new { id = invite.Id, token, expiresAt = invite.ExpiresAt });
    }

    public static async Task<IResult> ListInvites(IInviteRepository inviteRepo, ITenantContext tenantContext)
    {
        if (!tenantContext.TenantId.HasValue)
            return Results.Ok(Array.Empty<object>());
        var invites = await inviteRepo.ListPendingByTenantAsync(tenantContext.TenantId.Value);
        return Results.Ok(invites.Select(i => new { i.Id, i.Email, i.Role, i.ExpiresAt, i.CreatedAt }));
    }

    /// <summary>
    /// Revoke a pending invite. Tenant-scoped: the delete only lands when the
    /// invite belongs to the CALLER's tenant. The previous
    /// <c>IInviteRepository.DeleteAsync(id)</c> call keyed off the invite id
    /// alone, so any admin who learned another tenant's invite id could revoke
    /// it. A miss — absent id, or an id owned by another tenant — answers 404
    /// with the same body either way, so the response cannot be used to probe
    /// for other tenants' invites. Mirrors <c>OrgEndpoints.DeleteInvite</c>.
    /// </summary>
    public static async Task<IResult> DeleteInvite(
        Guid id, IInviteRepository inviteRepo, ITenantContext tenantContext)
    {
        if (!tenantContext.TenantId.HasValue)
            return Results.NotFound(new { error = "Invite not found" });

        var deleted = await inviteRepo.DeleteScopedAsync(tenantContext.TenantId.Value, id);
        if (!deleted)
            return Results.NotFound(new { error = "Invite not found" });

        return Results.Ok(new { message = "Invite deleted" });
    }

    /// <summary>
    /// Scope gate for the admin per-user key routes. The SelfOrApiKeysManage
    /// policy checks the caller's role in their OWN tenant only, so without
    /// this an admin of one tenant could list or mint keys for any user id.
    /// A non-platform-owner caller may only act on users who are members of
    /// the caller's current tenant. Returns true when the caller is a platform
    /// owner (cross-tenant access kept for the admin app).
    /// </summary>
    private static async Task<(bool Allowed, bool PlatformOwner)> CanActOnUserKeysAsync(
        Guid targetUserId,
        ClaimsPrincipal principal,
        IAuthorizationService authorization,
        ITenantContext tenantContext,
        ITenantMembershipRepository membershipRepo)
    {
        if ((await authorization.AuthorizeAsync(principal, "PlatformOwnerAccess")).Succeeded)
            return (true, true);

        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return (false, false);

        var role = await membershipRepo.GetRoleAsync(tenantId, targetUserId);
        return (role is not null, false);
    }

    public static async Task<IResult> CreateUserApiKey(
        Guid id,
        CreateUserApiKeyRequest req,
        IApiKeyRepository apiKeyRepo,
        ITenantContext tenantContext,
        ITenantMembershipRepository membershipRepo,
        ClaimsPrincipal principal,
        IAuthorizationService authorization)
    {
        var (allowed, platformOwner) = await CanActOnUserKeysAsync(id, principal, authorization, tenantContext, membershipRepo);
        if (!allowed)
            return Results.NotFound(new { error = "User not found" });

        // A key acts AS its owner (their tenant role, not the key's listed
        // permissions, gates most routes). Minting one for someone else would
        // let a tenant admin act as the tenant owner, so only the user
        // themselves or a platform owner may mint it.
        if (!platformOwner && principal.GetUserId() != id)
            return Results.Json(
                new { error = "You can only create API keys for yourself" },
                statusCode: StatusCodes.Status403Forbidden);

        // Centralized via ApiKeyHasher — same prefix / encoding / hash as
        // service keys. Audit findings 003 / 020.
        var rawKey = ApiKeyHasher.NewKey();
        var keyHash = ApiKeyHasher.Hash(rawKey);
        var prefix = ApiKeyHasher.Prefix(rawKey);

        var apiKey = await apiKeyRepo.CreateAsync(new ApiKey
        {
            Scope = "user",
            OwnerId = id.ToString(),
            KeyHash = keyHash,
            KeyPrefix = prefix,
            Label = req.Label,
            Permissions = ["dashboard:view", "workflows:view"],
            TenantId = tenantContext.TenantId
        });

        // Story 16.2 contract — the dashboard's apiKeysApi.create reads
        // exactly these five fields. Don't include keyHash, ownerId, etc.
        // — the response leaks otherwise. The raw key is shown ONCE here
        // and never again; the dashboard surfaces it for the user to copy.
        return Results.Created($"/api/admin/users/{id}/keys/{apiKey.Id}",
            new CreateUserApiKeyResponse(
                apiKey.Id,
                rawKey,
                apiKey.KeyPrefix,
                apiKey.Label,
                apiKey.CreatedAt));
    }

    public static async Task<IResult> ListUserApiKeys(
        Guid id,
        IApiKeyRepository apiKeyRepo,
        ITenantContext tenantContext,
        ITenantMembershipRepository membershipRepo,
        ClaimsPrincipal principal,
        IAuthorizationService authorization)
    {
        var (allowed, platformOwner) = await CanActOnUserKeysAsync(id, principal, authorization, tenantContext, membershipRepo);
        if (!allowed)
            return Results.NotFound(new { error = "User not found" });

        var keys = (await apiKeyRepo.ListByOwnerAsync(id.ToString()))
            .Where(k => string.Equals(k.Scope, "user", StringComparison.Ordinal))
            .ToList();
        // A tenant admin sees only keys that work in their tenant: keys minted
        // there, plus tenant-less keys (usable in any of the user's tenants).
        // Keys minted in the user's other tenants stay private.
        if (!platformOwner)
            keys = keys.Where(k => k.TenantId is null || k.TenantId == tenantContext.TenantId).ToList();
        // Story 16.2 contract — { apiKeys: ApiKeyEntry[] }. The dashboard's
        // apiKeysApi.list does fetchJSON<{ apiKeys: ... }>(...).then(r => r.apiKeys)
        // and the per-item shape (ApiKeyEntry) is the seven fields below.
        return Results.Ok(new UserApiKeyListResponse(
            keys.Select(k => new UserApiKeyEntry(
                k.Id,
                k.KeyPrefix,
                k.Label,
                k.OwnerId,
                k.LastUsedAt,
                k.CreatedAt,
                k.RevokedAt)).ToList()));
    }

    public static async Task<IResult> DeleteUserApiKey(
        Guid id,
        Guid keyId,
        IApiKeyRepository apiKeyRepo,
        ITenantContext tenantContext,
        ITenantMembershipRepository membershipRepo,
        ClaimsPrincipal principal,
        IAuthorizationService authorization)
    {
        var (allowed, platformOwner) = await CanActOnUserKeysAsync(id, principal, authorization, tenantContext, membershipRepo);
        if (!allowed)
            return Results.NotFound(new { error = "API key not found" });

        // The SelfOrApiKeysManage gate checks the PATH user id only, so the key
        // must belong to that user — otherwise a caller passing their own id
        // could revoke any key by guessing its id (#438).
        var key = await apiKeyRepo.GetByIdAsync(keyId);
        if (key is null
            || !string.Equals(key.Scope, "user", StringComparison.Ordinal)
            || !string.Equals(key.OwnerId, id.ToString(), StringComparison.OrdinalIgnoreCase)
            || (!platformOwner && key.TenantId is not null && key.TenantId != tenantContext.TenantId))
            return Results.NotFound(new { error = "API key not found" });

        await apiKeyRepo.RevokeAsync(keyId);
        // Story 16.2 contract — apiKeysApi.revoke reads { ok: true }.
        return Results.Ok(new { ok = true });
    }

    // ─── Tenant provisioning (audit cranl/003) ─────────────────────────────
    //
    // Platform-owner-only endpoints that drive per-tenant provisioning via
    // the V2 dispatcher. ProvisionTenantV2Dispatcher is the single call-site:
    // the null seam short-circuits to Ready (shared infra, no external
    // resources minted); the Cranl provider enqueues a background task and
    // returns Pending. Phase B (Story 30-7) will replace ResolveDefaultBackend
    // with the persisted tenants.ProviderKey + an onboarding-driven topology.

    public static async Task<IResult> ProvisionTenant(
        Guid tenantId,
        ProvisionTenantRequest? req,
        ProvisionTenantV2Dispatcher dispatcher,
        TenantProviderRegistry registry,
        CranlOptions cranlOptions,
        CancellationToken ct)
    {
        var (providerKey, topology) = ResolveDefaultBackend(registry);
        var region = string.IsNullOrWhiteSpace(req?.Region) ? cranlOptions.DefaultRegion : req!.Region!;
        var request = new ProvisioningRequest(topology, region, Tier: null, req?.CustomName);

        var result = await dispatcher.DispatchAsync(tenantId, providerKey, request, invokingOrgId: null, ct);
        if (result.Status.FailureReason == ProvisioningFailureReasons.TenantNotFound)
            return Results.NotFound(new { error = "tenant_not_found", tenantId });

        return Results.Accepted(
            $"/api/admin/tenants/{tenantId}/provisioning",
            new TenantProvisioningResponse(
                tenantId,
                result.Status.State.ToStorageString(),
                result.Status.Detail,
                AppDefaultDomain: null,
                result.Status.UpdatedAt.UtcDateTime));
    }

    public static async Task<IResult> GetTenantProvisioning(
        Guid tenantId,
        ControlPlaneDbContext db,
        CancellationToken ct)
    {
        var tenant = await db.Tenants
            .IgnoreQueryFilters()
            .FirstOrDefaultAsync(t => t.Id == tenantId && t.DeletedAt == null, ct);
        if (tenant is null)
            return Results.NotFound(new { error = "tenant_not_found", tenantId });

        return Results.Ok(new TenantProvisioningResponse(
            tenantId,
            tenant.ProvisioningState,
            tenant.ProvisioningDetail,
            AppDefaultDomain: null,
            tenant.ProvisioningUpdatedAt ?? tenant.UpdatedAt));
    }

    public static async Task<IResult> DeprovisionTenant(
        Guid tenantId,
        ProvisionTenantV2Dispatcher dispatcher,
        TenantProviderRegistry registry,
        CancellationToken ct)
    {
        var (providerKey, _) = ResolveDefaultBackend(registry);
        var result = await dispatcher.DispatchDeprovisionAsync(tenantId, providerKey, reason: "admin_deprovision", ct);
        if (result.Status.FailureReason == ProvisioningFailureReasons.TenantNotFound)
            return Results.NotFound(new { error = "tenant_not_found", tenantId });

        return Results.Accepted(
            $"/api/admin/tenants/{tenantId}/provisioning",
            new TenantProvisioningResponse(
                tenantId,
                result.Status.State.ToStorageString(),
                result.Status.Detail,
                AppDefaultDomain: null,
                result.Status.UpdatedAt.UtcDateTime));
    }

    // Phase-A backend selection: one real backend (Cranl) or the null seam.
    // Phase B replaces this with the persisted tenants.ProviderKey + a topology
    // chosen at onboarding (Story 30-7).
    private static (string providerKey, ProvisioningTopology topology) ResolveDefaultBackend(
        TenantProviderRegistry registry)
    {
        if (registry.RegisteredKeys.Contains(CranlCapabilities.ProviderKey))
            return (CranlCapabilities.ProviderKey, ProvisioningTopology.DedicatedCompute);
        return (NullTenantProvider.Key, ProvisioningTopology.DatabaseOnly);
    }

    /// <summary>
    /// Story 37-3 (AC2) — platform-scope audit query over the control-plane
    /// <c>audit_records</c> rows (impersonation, tenant lifecycle, platform RBAC,
    /// platform-level BYOK). Same filter + keyset surface as the tenant endpoint;
    /// physically a DIFFERENT set of rows — this NEVER reads a tenant's audit and
    /// vice-versa. Gated <c>PlatformOwnerAccess</c> at the wiring site (AC7).
    /// </summary>
    public static async Task<IResult> ListPlatformAudit(
        IAuditQueryService auditQuery,
        ClaimsPrincipal principal,
        ILoggerFactory loggerFactory,
        [FromQuery] string? category,
        [FromQuery] string? action,
        [FromQuery] string? actorUserId,
        [FromQuery] string? targetType,
        [FromQuery] string? targetId,
        [FromQuery] string? severity,
        [FromQuery] string? outcome,
        [FromQuery] string? ipAddress,
        [FromQuery] DateTime? from,
        [FromQuery] DateTime? to,
        [FromQuery] string? q,
        [FromQuery] int? limit,
        [FromQuery] string? cursor,
        [FromQuery] string? type,
        [FromQuery] int? offset,
        CancellationToken ct)
    {
        var log = loggerFactory.CreateLogger("Tamma.Api.Endpoints.AdminEndpoints.ListPlatformAudit");

        var effectiveAction = string.IsNullOrWhiteSpace(action) ? type : action;
        if (offset is not null && offset != 0)
        {
            log.LogWarning(
                "Deprecated 'offset' param supplied to platform audit query (ignored — "
                    + "use keyset 'cursor').");
        }

        var (filter, error) = AuditQueryFilter.TryParse(
            category, effectiveAction, actorUserId, targetType, targetId, severity,
            outcome, ipAddress, from, to, q, limit, cursor);
        if (filter is null)
            return Results.BadRequest(new { error });

        var callerUserId = principal.GetUserId();
        var result = await auditQuery.QueryPlatformAsync(
            callerUserId, filter, ct);
        return Results.Ok(result);
    }

    /// <summary>
    /// Story 37-2 (AC8) — verify the platform audit hash-chain, or (with
    /// <c>?tenantId=</c>) any tenant's chain. Gated <c>PlatformOwnerAccess</c> at
    /// the wiring site. Without <c>tenantId</c> this reads ONLY the control-plane
    /// chain; with it, that tenant's schema-resident chain. Optional
    /// <c>from</c>/<c>to</c> bound the range.
    /// </summary>
    public static async Task<IResult> VerifyPlatformAudit(
        IAuditChainVerificationService verification,
        [FromQuery] Guid? tenantId,
        [FromQuery] long? from,
        [FromQuery] long? to,
        CancellationToken ct)
    {
        var scope = tenantId is Guid t ? AuditChainScope.ForTenant(t) : AuditChainScope.Platform;
        var result = await verification.VerifyAsync(scope, from, to, ct);
        return Results.Ok(AuditChainVerifyResponse.From(scope, result));
    }

    /// <summary>
    /// Story 37-2 (AC6) — on-demand: write a signed checkpoint anchoring the
    /// current head of the platform chain, or (with <c>?tenantId=</c>) a tenant's
    /// chain. Gated <c>PlatformOwnerAccess</c>. Returns 202 with the written
    /// checkpoint, or 200 with <c>written=false</c> when the chain is empty.
    /// </summary>
    public static async Task<IResult> CheckpointAudit(
        IAuditChainCheckpointService checkpoints,
        [FromQuery] Guid? tenantId,
        CancellationToken ct)
    {
        var scope = tenantId is Guid t ? AuditChainScope.ForTenant(t) : AuditChainScope.Platform;
        var written = await checkpoints.WriteCheckpointAsync(scope, ct);
        if (written is null)
        {
            return Results.Ok(new { written = false, scope = scope.Discriminator, tenantId });
        }
        return Results.Accepted(value: new AuditChainCheckpointDto(
            written.Id, written.HeadSequence, written.HeadHash, written.SignedAt, written.KeyVersion));
    }
}
