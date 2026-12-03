using System.Globalization;
using Microsoft.Extensions.Logging;
using Tamma.Core.Logging;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;

namespace Tamma.Api.Services.Runner;

/// <summary>
/// The platform driver for one tenant repository: the repo's own GitHub App installation
/// first, the tenant-primary installation second. The same resolution
/// <c>AgentDispatchMediationService</c> uses, so the runner scaffold, project setup and the
/// later dispatch all speak to the repo through the same installation.
/// </summary>
public static class RepoDriverResolver
{
    public static async Task<IGitPlatformDriver?> ResolveAsync(
        IInstallationRepository installations, IPlatformResolver platformResolver, ILogger logger,
        Guid? tenantId, string repo, CancellationToken ct)
    {
        if (tenantId is { } tid && tid != Guid.Empty)
        {
            try
            {
                var install = await installations.GetByRepoFullNameAsync(repo).ConfigureAwait(false);
                if (install?.TenantId == tid)
                {
                    var perRepo = await platformResolver.ResolveForRepoInstallationAsync(
                        tid, PlatformKind.GitHub,
                        install.InstallationId.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                    if (perRepo is not null) return perRepo;
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Per-repo installation resolution failed for {Repo}; falling back to tenant-primary",
                    LogSanitizer.Clean(repo));
            }
        }

        var resolution = await platformResolver.ResolveForMediationAsync(tenantId, ct).ConfigureAwait(false);
        return resolution?.Driver;
    }
}
