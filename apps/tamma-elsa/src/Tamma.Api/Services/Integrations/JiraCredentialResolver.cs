using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.Providers;

namespace Tamma.Api.Services.Integrations;

/// <summary>
/// Cabinet-backed <see cref="IJiraCredentialResolver"/> — the JIRA sibling of
/// git BYOK's <c>GitTokenResolver</c>. Reuses the proven tenant-scoped cabinet
/// read seam (<see cref="ITenantProviderKeyReader"/> → a <c>Scope=tenant</c> row
/// → active-version plaintext), which honours the "<c>ISecretStore</c> never
/// surfaces plaintext" boundary by reading through the backend directly.
///
/// <para>Only a complete tenant BYOK bundle from
/// <c>integration/jira/config</c> resolves. Missing tenant context and absent or
/// partial bundles return null; process <c>Jira:*</c> configuration is never read.</para>
///
/// <para>A short-TTL in-process cache (keyed by tenant) mirrors the provider
/// resolver; the write endpoints call <see cref="Invalidate"/> after a mutation.
/// The plaintext token lives only on the returned credential — never logged.</para>
/// </summary>
public sealed class JiraCredentialResolver : IJiraCredentialResolver
{
    /// <summary>
    /// In-process cache TTL for a resolved tenant bundle. NOTE (same as provider
    /// BYOK): a positive entry lives up to this TTL and <see cref="Invalidate"/> only
    /// evicts the LOCAL process cache — in a multi-replica deployment a credential
    /// revoked/rotated on one replica may keep resolving on another for up to this
    /// window before its own entry expires. 60s bounds that revocation lag; we do NOT
    /// over-engineer distributed invalidation here.
    /// </summary>
    public static readonly TimeSpan DefaultCacheTtl = TimeSpan.FromSeconds(60);

    private readonly ITenantProviderKeyReader _cabinet;
    private readonly ILogger<JiraCredentialResolver> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheTtl;

    private readonly ConcurrentDictionary<Guid, CacheEntry> _cache = new();

    public JiraCredentialResolver(
        ITenantProviderKeyReader cabinet,
        ILogger<JiraCredentialResolver> logger,
        TimeProvider? timeProvider = null,
        TimeSpan? cacheTtl = null)
    {
        _cabinet = cabinet ?? throw new ArgumentNullException(nameof(cabinet));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    /// <inheritdoc />
    public async Task<JiraCredentialResolution?> ResolveAsync(
        Guid? tenantId, CancellationToken ct = default)
    {
        if (tenantId is Guid tid && tid != Guid.Empty)
        {
            var now = _timeProvider.GetUtcNow();
            if (_cache.TryGetValue(tid, out var cached) && cached.ExpiresAt > now)
            {
                return new JiraCredentialResolution(cached.Credential, IntegrationCredentialSource.Tenant);
            }

            var byok = await TryReadTenantAsync(tid, ct).ConfigureAwait(false);
            if (byok is not null)
            {
                _cache[tid] = new CacheEntry(byok, now.Add(_cacheTtl));
                return new JiraCredentialResolution(byok, IntegrationCredentialSource.Tenant);
            }
        }

        _logger.LogWarning(
            "JIRA credential unresolvable for tenant {TenantId}: no complete tenant BYOK bundle; " +
            "failing loud (JIRA_CREDENTIAL_UNAVAILABLE).",
            tenantId);
        return null;
    }

    /// <inheritdoc />
    public void Invalidate(Guid? tenantId)
    {
        if (tenantId is { } tid)
        {
            _cache.TryRemove(tid, out _);
        }
    }

    private async Task<JiraCredential?> TryReadTenantAsync(Guid tenantId, CancellationToken ct)
    {
        var row = await _cabinet
            .TryReadAsync(tenantId, IntegrationCabinetNames.JiraConfig, ct)
            .ConfigureAwait(false);
        // A malformed/partial stored bundle deserializes to null → treated as
        // absent (never a partial credential).
        return row is null ? null : JiraCredentialCodec.TryDeserialize(row.Plaintext);
    }

    private readonly record struct CacheEntry(JiraCredential Credential, DateTimeOffset ExpiresAt);
}
