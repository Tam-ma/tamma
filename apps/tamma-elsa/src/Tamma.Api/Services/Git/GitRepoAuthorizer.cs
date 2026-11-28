using Microsoft.Extensions.Logging;
using Tamma.Core.Logging;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Git;

/// <summary>
/// Story 38-1 (AC2) — resolves the GitHub installation that grants access to
/// <c>{repo}</c> (via the Epic 18/28 tenant↔repo registry,
/// <see cref="IInstallationRepository.GetByRepoFullNameAsync"/>) and asserts the
/// installation's tenant equals the acting tenant. Fail-closed:
/// <list type="bullet">
///   <item>no installation for the repo ⇒ denied;</item>
///   <item>the installation belongs to a DIFFERENT tenant ⇒ denied (the
///     cross-tenant write/merge this story exists to prevent).</item>
/// </list>
/// A denial NEVER resolves a token or reaches the platform.
///
/// <para>Both tenant IDs must be present. An unlinked installation or a
/// request without an acting tenant has no repository grant.</para>
/// </summary>
public sealed class GitRepoAuthorizer : IGitRepoAuthorizer
{
    private readonly IInstallationRepository _installations;

    private readonly ILogger<GitRepoAuthorizer> _logger;

    public GitRepoAuthorizer(
        IInstallationRepository installations,
        ILogger<GitRepoAuthorizer> logger)
    {
        _installations = installations ?? throw new ArgumentNullException(nameof(installations));

        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<GitRepoAuthorization> AuthorizeAsync(Guid? tenantId, string repo, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(repo))
        {
            return GitRepoAuthorization.Deny("repo is required");
        }

        var installation = await _installations.GetByRepoFullNameAsync(repo).ConfigureAwait(false);
        if (installation is null)
        {
            _logger.LogWarning(
                "git-mediation guard DENIED: no installation grants access to repo {Repo} (tenant {TenantId})",
                LogSanitizer.Clean(repo), tenantId);
            return GitRepoAuthorization.Deny("no installation grants access to this repository");
        }

        var authorized = tenantId is { } actingTenant
                && installation.TenantId is { } installTenant
                && installTenant == actingTenant;

        if (!authorized)
        {
            _logger.LogWarning(
                "git-mediation guard DENIED (cross-tenant): repo {Repo} is not owned by the acting tenant {TenantId}",
                LogSanitizer.Clean(repo), tenantId);
            return GitRepoAuthorization.Deny("the acting tenant is not authorized for this repository");
        }

        return GitRepoAuthorization.Allow();
    }
}
