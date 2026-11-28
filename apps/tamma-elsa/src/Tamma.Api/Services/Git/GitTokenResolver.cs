using Microsoft.Extensions.Logging;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Services.Git;

public sealed class GitTokenResolver : IGitTokenResolver
{
    private readonly ITenantPlatformInstallationRepository _installations;
    private readonly IPlatformCredentialReader _credentialReader;
    private readonly ILogger<GitTokenResolver> _logger;

    public GitTokenResolver(
        ITenantPlatformInstallationRepository installations,
        IPlatformCredentialReader credentialReader,
        ILogger<GitTokenResolver> logger)
    {
        _installations = installations ?? throw new ArgumentNullException(nameof(installations));
        _credentialReader = credentialReader ?? throw new ArgumentNullException(nameof(credentialReader));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    public async Task<GitTokenResolution?> ResolveAsync(Guid? tenantId, string repo, CancellationToken ct = default)
    {
        if (tenantId is not { } tid || tid == Guid.Empty)
        {
            _logger.LogWarning("Refusing raw-git credential resolution without a verified tenant");
            return null;
        }

        var installation = await _installations.GetByTenantPrimaryAsync(tid, ct).ConfigureAwait(false);
        if (installation is null || string.IsNullOrWhiteSpace(installation.CredentialSecretName))
        {
            _logger.LogWarning("No persisted platform installation for tenant {TenantId}", tid);
            return null;
        }

        var token = await _credentialReader.ReadActivePlaintextAsync(
            installation.CredentialSecretScope,
            installation.CredentialSecretScope == "tenant" ? tid : null,
            installation.CredentialSecretName,
            ct).ConfigureAwait(false);

        if (string.IsNullOrWhiteSpace(token) || token.TrimStart().StartsWith('{'))
        {
            _logger.LogWarning(
                "Installation {InstallationId} for tenant {TenantId} has no raw-git bearer credential; failing closed",
                installation.Id, tid);
            return null;
        }

        return new GitTokenResolution(token, GitCredentialSources.Byok);
    }
}
