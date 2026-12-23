using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Billing;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>
/// Story 18-4 — onboarding wizard backing endpoints.
///
/// The wizard in the dashboard polls <c>GET /api/v1/onboarding/status</c> to
/// figure out which step to show: email-verified, org-created,
/// installation-linked, or "all done". When the user clicks
/// <c>Connect GitHub</c> it hits <c>GET /api/v1/onboarding/install-github</c>
/// which 302s to the GitHub App install page. After GitHub bounces the
/// user back to <c>GET /api/github/callback</c> (handled by
/// <see cref="GitHubEndpoints.Callback"/>), the dashboard wizard sees a
/// non-empty <c>installations</c> array on its next poll and advances
/// to the success step.
///
/// The read + redirect stay tight — the bulk of the install flow lives in
/// <see cref="Services.GitHub.InstallationRouterService"/> (already
/// implemented). Two NON-MIGRATION write slices land here on top of that:
/// <list type="bullet">
///   <item><see cref="SetRepoActive"/> (AC4) — flip the EXISTING
///     <c>IsActive</c> flag on one connected repo (activate / deactivate).</item>
///   <item><see cref="CompleteOnboarding"/> (AC6/AC7) — record the
///     onboarding-complete milestone by emitting the
///     <c>ONBOARDING.COMPLETED.SUCCESS</c> DCB event.</item>
/// </list>
/// Installation settings (AC5) live in <see cref="InstallationSettingsEndpoints"/>.
/// </summary>
public static class OnboardingEndpoints
{
    /// <summary>
    /// Default GitHub App install URL when <c>GitHubApp:InstallUrl</c> is not
    /// configured. The dev/test fallback points at a placeholder slug; deploy
    /// must override via configuration before any user-facing rollout.
    /// </summary>
    private const string DefaultInstallUrl =
        "https://github.com/apps/tamma-dev/installations/new";

    public static async Task<IResult> GetStatus(
        ClaimsPrincipal principal,
        IUserRepository userRepo,
        ITenantMembershipRepository membershipRepo,
        IInstallationRepository installations,
        IEventRepository events,
        CallerAccess access)
    {
        var userId = ResolveUserId(principal);
        if (userId is null) return Results.Unauthorized();

        var user = await userRepo.GetByIdAsync(userId.Value);
        if (user is null) return Results.Unauthorized();

        // ── 1. Email verification ─────────────────────────────────────────
        // GitHub-OAuth users come in pre-verified (no email click); the
        // password-auth flow gates this on User.EmailVerified being set by
        // the verify-email handler.
        var emailVerified = user.EmailVerified
            || string.Equals(user.AuthMethod, "github", StringComparison.OrdinalIgnoreCase);

        // ── 2. Org / tenant ───────────────────────────────────────────────
        // Active tenant on the user wins; if absent, fall through to
        // membership lookup (covers the "user accepted an invite but never
        // switched into it" edge). Personal tenants from /auth/register
        // count as a "has org" — the wizard skips org creation for them.
        var activeTenantId = user.TenantId;
        if (activeTenantId is null)
        {
            var memberships = await membershipRepo.GetUserTenantsAsync(user.Id);
            if (memberships.Count > 0)
                activeTenantId = memberships[0].TenantId;
        }
        var hasOrg = activeTenantId is not null;

        // ── 3. Installation links ─────────────────────────────────────────
        // We only count installations bound to the user's active tenant —
        // an orphan install (tenant_id null) does NOT satisfy the wizard.
        // The dashboard surfaces orphans separately via the success page's
        // claim-installation flow.
        var installationDtos = new List<OnboardingInstallationDto>();
        if (activeTenantId is not null)
        {
            var rows = await installations.ListByTenantAsync(activeTenantId.Value);
            foreach (var row in rows)
            {
                var repos = new List<OnboardingRepoDto>();
                foreach (var repo in row.Repos.Where(r => r.IsActive).OrderBy(r => r.RepoFullName))
                {
                    if (repos.Count == 20) break; // wizard only renders a preview; cap to keep payload small
                    if (await access.CanReadStoredRepositoryAsync(activeTenantId.Value, repo.RepoFullName))
                        repos.Add(new OnboardingRepoDto(repo.RepoId, repo.RepoFullName));
                }
                installationDtos.Add(new OnboardingInstallationDto(
                    InstallationId: row.InstallationId,
                    AccountLogin: row.AccountLogin,
                    AccountType: row.AccountType,
                    Suspended: row.SuspendedAt is not null,
                    RepoCount: row.Repos.Count(r => r.IsActive),
                    Repos: repos));
            }
        }
        var hasInstallation = installationDtos.Any(d => !d.Suspended);

        // ── 4. First run ──────────────────────────────────────────────────
        // The guided first run records ONBOARDING.COMPLETED.SUCCESS once a run
        // starts; that event is the "first run done" record (no column).
        var hasFirstRun = false;
        if (activeTenantId is { } tid)
        {
            try
            {
                hasFirstRun = await events.GetLastByTypeAsync(tid, OnboardingCompletedEventType) is not null;
            }
            catch (Exception ex) when (ex is Tamma.Data.Abstractions.TenantNotProvisionedException
                or Tamma.Data.Abstractions.TenantNotFoundException
                or Tamma.Data.Abstractions.TenantConnectionStringMissingException)
            {
                // The tenant's schema is not ready yet: no run can have started.
            }
        }

        return Results.Ok(new OnboardingStatusResponse(
            EmailVerified: emailVerified,
            HasOrg: hasOrg,
            TenantId: activeTenantId,
            HasInstallation: hasInstallation,
            InstallationCount: installationDtos.Count,
            Installations: installationDtos,
            HasFirstRun: hasFirstRun));
    }

    /// <summary>
    /// Sends an owner or admin to GitHub's install page with a signed <c>state</c>: ten minutes, one use, for
    /// this person and organization. <see cref="GitHubEndpoints.Callback"/> links an installation only with it.
    /// With <paramref name="installation_id"/>, for an installation that exists but is not linked yet, it goes
    /// straight to the callback, which makes the same checks.
    /// </summary>
    public static async Task<IResult> InstallGitHub(
        ClaimsPrincipal principal,
        [FromServices] IConfiguration config,
        [FromServices] ITenantMembershipRepository memberships,
        long? installation_id = null)
    {
        var userId = ResolveUserId(principal);
        if (userId is null) return Results.Unauthorized();

        var tenantId = ResolveTenantId(principal);
        if (tenantId is null || !Tamma.Api.Auth.Permissions.HasPermission(
                await memberships.GetRoleAsync(tenantId.Value, userId.Value), "platforms:manage"))
            return Results.Redirect(
                $"{DashboardUrls.CustomerBase(config)}/onboarding/error?reason={(tenantId is null ? "no_active_tenant" : "not_allowed")}");

        var state = Uri.EscapeDataString(IssueStateToken(config, userId.Value, tenantId));
        if (installation_id is long existing)
            return Results.Redirect($"/api/github/callback?installation_id={existing}&state={state}");

        var installUrl = (config["GitHubApp:InstallUrl"]
            ?? config["GitHub:InstallUrl"]
            ?? DefaultInstallUrl).TrimEnd('/');
        return Results.Redirect($"{installUrl}{(installUrl.Contains('?') ? '&' : '?')}state={state}");
    }

    // ─── Repo activate / deactivate (Story 18-4 AC4) ─────────────────────────

    /// <summary>
    /// Flip the <c>IsActive</c> flag on ONE repo connected through a GitHub
    /// App installation. Active repos are the ones Tamma watches for issues
    /// and runs workflows on — GitHub App permission grants access; this
    /// endpoint decides which of the granted repos Tamma actually monitors.
    /// The WRITE counterpart to the Story 21-4 <c>GET /api/v1/repos</c> read.
    ///
    /// <para><b>Tenant is resolved strictly from
    /// <see cref="ITenantContext"/></b> (populated per-request from the
    /// caller's principal), never from a route/body value — no IDOR surface.
    /// A null / empty ambient tenant <b>FAILS CLOSED</b> with
    /// <c>404 no_active_tenant</c> BEFORE any repository call, mirroring the
    /// Story 23-6 (#283) fix. An installation that does not belong to the
    /// caller's OWN tenant returns <c>404 installation_not_found</c> — a
    /// foreign installation is indistinguishable from a non-existent one.</para>
    ///
    /// <para><b>Idempotent.</b> We only FLIP an EXISTING repo row's flag; we
    /// never create a schema column or a repo row here. Re-issuing the same
    /// state is a no-op (<c>changed:false</c>, no duplicate DCB event). A
    /// state change emits <c>REPO.ACTIVATED.SUCCESS</c> /
    /// <c>REPO.DEACTIVATED.SUCCESS</c> for the audit trail.</para>
    /// </summary>
    public static async Task<IResult> SetRepoActive(
        long installationId,
        long repoId,
        SetRepoActiveRequest? request,
        IInstallationRepository installations,
        IEventRepository events,
        ITenantContext tenantContext,
        ClaimsPrincipal principal,
        IQuotaService? quota = null,
        RepoAccessService? repoAccess = null,
        CancellationToken ct = default)
    {
        // Fail closed (Story 23-6 / #283): a null-or-empty ambient tenant on
        // this tenant-scoped write must NOT touch another tenant's installs.
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
        {
            return Results.NotFound(new { error = "no_active_tenant" });
        }

        if (request is null)
        {
            return Results.BadRequest(new { error = "missing_body" });
        }
        var active = request.Active;

        // A foreign / unknown installation is a 404 — never leak that a given
        // installation id exists under a different tenant.
        var install = await installations.GetByInstallationIdAsync(installationId);
        if (install is null || install.TenantId != tenantId)
        {
            return Results.NotFound(new { error = "installation_not_found" });
        }

        // We FLIP the flag on a repo that is ALREADY connected through this
        // installation — we do not synthesize new repo rows from a bare id.
        var repo = install.Repos.FirstOrDefault(r => r.RepoId == repoId);
        if (repo is null)
        {
            return Results.NotFound(new { error = "repo_not_found" });
        }

        var changed = repo.IsActive != active;
        if (changed)
        {
            if (active)
            {
                // Story 35-6 (AC5): enforce the connected-repo cap before activating
                // another repository for this tenant.
                if (quota is not null)
                {
                    var quotaDecision = await quota.CheckConnectedRepoQuotaAsync(tenantId, ct);
                    if (!quotaDecision.Allowed)
                    {
                        return Results.Json(
                            QuotaResponse.From(quotaDecision),
                            statusCode: quotaDecision.HttpStatus);
                    }
                }

                // Registered before it is active, so its access rules exist first.
                if (repoAccess is not null)
                {
                    await repoAccess.ConnectReposAsync(tenantId, "github",
                        [new ConnectedRepo(repoId.ToString(System.Globalization.CultureInfo.InvariantCulture), repo.RepoFullName)], ct);
                }

                // AddRepoAsync reactivates the existing row (IsActive = true);
                // idempotent and preserves the stored full name.
                await installations.AddRepoAsync(install.Id, repoId, repo.RepoFullName);
            }
            else
            {
                // RemoveRepoAsync is a soft-flip to IsActive = false.
                await installations.RemoveRepoAsync(install.Id, repoId);
            }

            await EmitRepoStateEvent(
                events,
                tenantId,
                ResolveUserId(principal),
                active ? "REPO.ACTIVATED.SUCCESS" : "REPO.DEACTIVATED.SUCCESS",
                installationId,
                repoId,
                repo.RepoFullName,
                active);
        }

        return Results.Ok(new
        {
            installationId,
            repoId,
            repoFullName = repo.RepoFullName,
            active,
            changed,
        });
    }

    // ─── First-run / onboarding-complete (Story 18-4 AC6/AC7) ────────────────

    /// <summary>
    /// Record that the caller's tenant has finished onboarding and emit the
    /// <c>ONBOARDING.COMPLETED.SUCCESS</c> DCB event (AC7). There is NO
    /// persisted "onboarding complete" column — the append-only event stream
    /// IS the record of the milestone (non-migration slice). The event's
    /// <c>data</c> captures what was set up (linked installation + active-repo
    /// counts) so the audit trail explains the completion.
    ///
    /// <para><b>Tenant from <see cref="ITenantContext"/></b>; a null / empty
    /// ambient tenant fails closed with <c>404 no_active_tenant</c>.</para>
    ///
    /// <para><b>Idempotent.</b> If the tenant already has an
    /// <c>ONBOARDING.COMPLETED.SUCCESS</c> event we return the prior
    /// completion timestamp WITHOUT appending a duplicate — re-running the
    /// wizard's "finish" button never double-emits.</para>
    /// </summary>
    public static async Task<IResult> CompleteOnboarding(
        IInstallationRepository installations,
        IEventRepository events,
        ITenantContext tenantContext,
        ClaimsPrincipal principal)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
        {
            return Results.NotFound(new { error = "no_active_tenant" });
        }

        // Idempotency: onboarding is completed once. A prior completion event
        // short-circuits so we never append a duplicate milestone.
        var existing = await events.GetLastByTypeAsync(tenantId, OnboardingCompletedEventType);
        if (existing is not null)
        {
            return Results.Ok(new
            {
                completed = true,
                alreadyCompleted = true,
                completedAt = existing.CreatedAt,
            });
        }

        // Summarize what was set up for the event payload — a record of the
        // milestone, not a new persisted column.
        var installs = await installations.ListByTenantAsync(tenantId);
        var installationCount = installs.Count(i => i.SuspendedAt is null);
        var activeRepoCount = installs.Sum(i => i.Repos.Count(r => r.IsActive));

        var completedAt = DateTime.UtcNow;
        var userId = ResolveUserId(principal);
        await EmitOnboardingCompleted(
            events, tenantId, userId, installationCount, activeRepoCount, completedAt);

        return Results.Ok(new
        {
            completed = true,
            alreadyCompleted = false,
            installationCount,
            activeRepoCount,
            completedAt,
        });
    }

    // ─── DCB event emission ──────────────────────────────────────────────────

    /// <summary>Canonical event type for the onboarding-complete milestone (AC7).</summary>
    public const string OnboardingCompletedEventType = "ONBOARDING.COMPLETED.SUCCESS";

    private static async Task EmitRepoStateEvent(
        IEventRepository events,
        Guid tenantId,
        Guid? userId,
        string type,
        long installationId,
        long repoId,
        string repoFullName,
        bool active)
    {
        await events.AppendAsync(new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = type,
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(new
            {
                tenantId = tenantId.ToString(),
                userId = userId?.ToString(),
            }),
            Metadata = JsonSerializer.Serialize(new
            {
                workflowVersion = "1.0.0",
                eventSource = "system",
            }),
            Data = JsonSerializer.Serialize(new
            {
                installationId,
                repoId,
                repoFullName,
                active,
            }),
            CreatedAt = DateTime.UtcNow,
        });
    }

    private static async Task EmitOnboardingCompleted(
        IEventRepository events,
        Guid tenantId,
        Guid? userId,
        int installationCount,
        int activeRepoCount,
        DateTime completedAt)
    {
        await events.AppendAsync(new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = OnboardingCompletedEventType,
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(new
            {
                tenantId = tenantId.ToString(),
                userId = userId?.ToString(),
            }),
            Metadata = JsonSerializer.Serialize(new
            {
                workflowVersion = "1.0.0",
                eventSource = "system",
            }),
            Data = JsonSerializer.Serialize(new
            {
                installationCount,
                activeRepoCount,
                completedAt,
            }),
            CreatedAt = completedAt,
        });
    }

    // ─── Helpers ────────────────────────────────────────────────────────────

    private static Guid? ResolveUserId(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }

    /// <summary>
    /// Mints a short-lived HS256 JWT to carry (userId, tenantId, nonce)
    /// across the GitHub redirect hop. We use the same <c>Jwt:Secret</c>
    /// the session cookie does so there is a single rotation surface.
    ///
    /// Public so tests can verify the round-trip semantics without
    /// invoking the full HTTP stack.
    /// </summary>
    public static string IssueStateToken(IConfiguration config, Guid userId, Guid? tenantId)
    {
        var secret = config["Jwt:Secret"];
        if (string.IsNullOrEmpty(secret) || secret.Length < 32)
        {
            // Fail loudly in dev; production deploys must set Jwt:Secret to
            // the same 32+ char value used by IJwtService.
            throw new InvalidOperationException(
                "Jwt:Secret must be set (>= 32 chars) to mint onboarding state tokens.");
        }

        var nonce = Convert.ToHexString(RandomNumberGenerator.GetBytes(16))
            .ToLowerInvariant();
        var now = DateTimeOffset.UtcNow;
        var exp = now.AddMinutes(10).ToUnixTimeSeconds();

        var header = Base64UrlEncode("{\"alg\":\"HS256\",\"typ\":\"JWT\"}"u8.ToArray());
        var payloadJson = System.Text.Json.JsonSerializer.Serialize(
            new Dictionary<string, object?>
            {
                ["sub"] = userId.ToString(),
                ["tid"] = tenantId?.ToString(),
                ["nonce"] = nonce,
                ["exp"] = exp,
                ["iat"] = now.ToUnixTimeSeconds(),
                ["typ"] = StateTokenType,
            });
        var payload = Base64UrlEncode(System.Text.Encoding.UTF8.GetBytes(payloadJson));

        var signingInput = $"{header}.{payload}";
        using var hmac = new HMACSHA256(System.Text.Encoding.UTF8.GetBytes(secret));
        var sig = hmac.ComputeHash(System.Text.Encoding.UTF8.GetBytes(signingInput));
        var signature = Base64UrlEncode(sig);

        return $"{signingInput}.{signature}";
    }

    /// <summary>Reads a state <see cref="IssueStateToken"/> made; null when it is missing, changed or expired.</summary>
    public static InstallState? ReadStateToken(IConfiguration config, string? token)
    {
        if (config["Jwt:Secret"] is not { Length: >= 32 } secret || token?.Split('.') is not { Length: 3 } parts) return null;
        try
        {
            var signature = Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(parts[2]);
            var expected = HMACSHA256.HashData(
                System.Text.Encoding.UTF8.GetBytes(secret), System.Text.Encoding.UTF8.GetBytes($"{parts[0]}.{parts[1]}"));
            if (!CryptographicOperations.FixedTimeEquals(signature, expected)) return null;

            using var body = JsonDocument.Parse(Microsoft.AspNetCore.WebUtilities.WebEncoders.Base64UrlDecode(parts[1]));
            var root = body.RootElement;
            var expiresAt = DateTimeOffset.FromUnixTimeSeconds(root.GetProperty("exp").GetInt64());
            // Sessions are signed with the same key.
            return root.GetProperty("typ").GetString() == StateTokenType && expiresAt > DateTimeOffset.UtcNow
                && root.GetProperty("nonce").GetString() is { Length: > 0 and <= 64 } nonce
                && Guid.TryParse(root.GetProperty("sub").GetString(), out var userId)
                && Guid.TryParse(root.GetProperty("tid").GetString(), out var tenantId)
                ? new InstallState(userId, tenantId, nonce, expiresAt.UtcDateTime)
                : null;
        }
        catch (Exception ex) when (ex is FormatException or JsonException or KeyNotFoundException or InvalidOperationException or ArgumentException)
        {
            return null;
        }
    }

    private const string StateTokenType = "github-install-state";

    internal static Guid? ResolveTenantId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirst("tenantId")?.Value ?? principal.FindFirst("tid")?.Value, out var id) ? id : null;

    private static string Base64UrlEncode(byte[] data)
        => Convert.ToBase64String(data)
            .TrimEnd('=')
            .Replace('+', '-')
            .Replace('/', '_');
}

/// <summary>Who an install link was made for, and until when it works.</summary>
public sealed record InstallState(Guid UserId, Guid TenantId, string Nonce, DateTime ExpiresAt);

/// <summary>
/// DTO returned from <c>GET /api/v1/onboarding/status</c>. Field order +
/// names match the dashboard's <c>OnboardingStatus</c> TypeScript interface
/// in <c>packages/dashboard/src/services/onboarding/onboarding-api-client.ts</c>.
/// </summary>
public sealed record OnboardingStatusResponse(
    bool EmailVerified,
    bool HasOrg,
    Guid? TenantId,
    bool HasInstallation,
    int InstallationCount,
    IReadOnlyList<OnboardingInstallationDto> Installations,
    bool HasFirstRun);

public sealed record OnboardingInstallationDto(
    long InstallationId,
    string AccountLogin,
    string AccountType,
    bool Suspended,
    int RepoCount,
    IReadOnlyList<OnboardingRepoDto> Repos);

public sealed record OnboardingRepoDto(long RepoId, string FullName);

/// <summary>
/// Body for <c>PATCH /api/v1/onboarding/repos/{installationId}/{repoId}</c> —
/// the desired activation state for the repo. <c>true</c> = Tamma monitors it,
/// <c>false</c> = it stays connected on GitHub but Tamma ignores it.
/// </summary>
public sealed record SetRepoActiveRequest(bool Active);
