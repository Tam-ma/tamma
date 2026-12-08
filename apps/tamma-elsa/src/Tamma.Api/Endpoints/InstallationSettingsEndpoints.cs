using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Endpoints;

/// <summary>Body of <c>PUT /api/v1/onboarding/installations/{installationId}/settings</c>.</summary>
public sealed record InstallationSettingsRequest(
    string? DefaultBranch,
    bool? AutoRun,
    string[]? TriggerLabels);

/// <summary>Installation settings as the API returns them.</summary>
public sealed record InstallationSettingsResponse(
    long InstallationId,
    string AccountLogin,
    string? DefaultBranch,
    bool AutoRun,
    IReadOnlyList<string> TriggerLabels)
{
    public static InstallationSettingsResponse From(GitHubInstallation install, InstallationSettings s) =>
        new(install.InstallationId, install.AccountLogin, s.DefaultBranch, s.AutoRun, s.TriggerLabels);
}

/// <summary>
/// Story 18-4 AC5 — GitHub App installation settings (default branch, auto-run, trigger
/// labels).
/// <list type="bullet">
///   <item>The tenant comes from <see cref="ITenantContext"/>; none bound ⇒ 404
///     <c>no_active_tenant</c>. An installation of another tenant is a 404
///     <c>installation_not_found</c>, the same as one that does not exist.</item>
///   <item>Any tenant member may read (<c>MemberAccess</c>). Only tenant owners and admins
///     may change them (<c>PlatformsManage</c>, the same policy as activating a repo).</item>
///   <item>A change emits <c>INSTALLATION.SETTINGS_UPDATED.SUCCESS</c>.</item>
/// </list>
/// The engine reads the settings through <c>GET /api/engine/installation-settings</c>
/// (<see cref="GetForEngine"/>); runs started by the ADL loop apply them on every pass.
/// </summary>
public static class InstallationSettingsEndpoints
{
    public const string UpdatedEventType = "INSTALLATION.SETTINGS_UPDATED.SUCCESS";

    /// <summary>
    /// <c>GET /api/v1/onboarding/installations/settings</c> — the settings of every GitHub App
    /// installation of the ACTIVE tenant (<see cref="ITenantContext"/>, so it follows an org
    /// switch). Suspended installations are included.
    /// </summary>
    public static async Task<IResult> List(
        IInstallationRepository installations,
        ITenantContext tenantContext)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });

        var installs = await installations.ListByTenantAsync(tenantId);
        return Results.Ok(new
        {
            items = installs
                .Select(i => InstallationSettingsResponse.From(i, InstallationSettings.Parse(i.Settings)))
                .ToList(),
        });
    }

    public static async Task<IResult> Get(
        long installationId,
        IInstallationRepository installations,
        ITenantContext tenantContext)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });

        var install = await installations.GetByInstallationIdAsync(installationId);
        if (install is null || install.TenantId != tenantId)
            return Results.NotFound(new { error = "installation_not_found" });

        return Results.Ok(InstallationSettingsResponse.From(install, InstallationSettings.Parse(install.Settings)));
    }

    public static async Task<IResult> Put(
        long installationId,
        InstallationSettingsRequest? request,
        IInstallationRepository installations,
        IEventRepository events,
        ITenantContext tenantContext,
        ClaimsPrincipal principal)
    {
        if (tenantContext.TenantId is not Guid tenantId || tenantId == Guid.Empty)
            return Results.NotFound(new { error = "no_active_tenant" });
        if (request is null)
            return Results.BadRequest(new { error = "missing_body" });

        var install = await installations.GetByInstallationIdAsync(installationId);
        if (install is null || install.TenantId != tenantId)
            return Results.NotFound(new { error = "installation_not_found" });

        var current = InstallationSettings.Parse(install.Settings);
        var (next, error) = InstallationSettings.Normalize(
            request.DefaultBranch,
            request.AutoRun ?? current.AutoRun,
            request.TriggerLabels);
        if (next is null)
            return Results.BadRequest(new { error });

        var changed = next.DefaultBranch != current.DefaultBranch
            || next.AutoRun != current.AutoRun
            || !next.TriggerLabels.SequenceEqual(current.TriggerLabels, StringComparer.Ordinal);
        if (changed)
        {
            await installations.SetSettingsAsync(installationId, next.ToJson());
            await events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = UpdatedEventType,
                TenantId = tenantId,
                Tags = JsonSerializer.Serialize(new
                {
                    tenantId = tenantId.ToString(),
                    userId = ResolveUserId(principal)?.ToString(),
                }),
                Metadata = JsonSerializer.Serialize(new { workflowVersion = "1.0.0", eventSource = "system" }),
                Data = JsonSerializer.Serialize(new
                {
                    installationId,
                    defaultBranch = next.DefaultBranch,
                    autoRun = next.AutoRun,
                    triggerLabels = next.TriggerLabels,
                }),
                CreatedAt = DateTime.UtcNow,
            });
        }

        return Results.Ok(InstallationSettingsResponse.From(install, next));
    }

    /// <summary>
    /// <c>GET /api/engine/installation-settings?repo=owner/name</c> — the settings of the
    /// caller tenant's installation that holds the repository. A repository with no
    /// installation of that tenant (a non-GitHub platform, a removed repo) gets the defaults,
    /// so the engine behaves as it did before settings existed.
    /// </summary>
    public static async Task<IResult> GetForEngine(
        IInstallationRepository installations,
        ITenantContext tc,
        [FromQuery] string? repo)
    {
        if (string.IsNullOrWhiteSpace(repo))
            return Results.BadRequest(new { error = "Missing required query parameter: repo" });
        var settings = await ResolveForRepoAsync(installations, tc.TenantId, repo);
        return Results.Ok(new
        {
            defaultBranch = settings.DefaultBranch,
            autoRun = settings.AutoRun,
            triggerLabels = settings.TriggerLabels,
        });
    }

    /// <summary>The settings for a tenant's repository, or the defaults when it has none.</summary>
    public static async Task<InstallationSettings> ResolveForRepoAsync(
        IInstallationRepository installations, Guid? tenantId, string repository)
    {
        if (tenantId is not Guid tenant || tenant == Guid.Empty || string.IsNullOrWhiteSpace(repository))
            return InstallationSettings.Default;
        var install = await installations.GetByRepoFullNameAsync(repository.Trim());
        return install is not null && install.TenantId == tenant
            ? InstallationSettings.Parse(install.Settings)
            : InstallationSettings.Default;
    }

    private static Guid? ResolveUserId(ClaimsPrincipal principal)
    {
        var raw = principal.FindFirst(JwtRegisteredClaimNames.Sub)?.Value
            ?? principal.FindFirst(ClaimTypes.NameIdentifier)?.Value;
        return Guid.TryParse(raw, out var id) ? id : null;
    }
}
