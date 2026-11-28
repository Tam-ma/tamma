using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.Providers;

namespace Tamma.Api.Services.Integrations;

/// <summary>
/// Cabinet-backed <see cref="IEmailCredentialResolver"/>. A valid tenant bundle
/// resolves from <c>integration/email/config</c>; every other case returns null so
/// mediation fails with <c>EMAIL_CREDENTIAL_UNAVAILABLE</c>. No process
/// configuration is read.
/// </summary>
public sealed class EmailCredentialResolver : IEmailCredentialResolver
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
    private readonly ILogger<EmailCredentialResolver> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheTtl;

    private readonly ConcurrentDictionary<Guid, CacheEntry> _cache = new();

    public EmailCredentialResolver(
        ITenantProviderKeyReader cabinet,
        ILogger<EmailCredentialResolver> logger,
        TimeProvider? timeProvider = null,
        TimeSpan? cacheTtl = null)
    {
        _cabinet = cabinet ?? throw new ArgumentNullException(nameof(cabinet));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    /// <inheritdoc />
    public async Task<EmailCredentialResolution?> ResolveAsync(
        Guid? tenantId, CancellationToken ct = default)
    {
        if (tenantId is Guid tid && tid != Guid.Empty)
        {
            var now = _timeProvider.GetUtcNow();
            if (_cache.TryGetValue(tid, out var cached) && cached.ExpiresAt > now)
            {
                return new EmailCredentialResolution(cached.Credential, IntegrationCredentialSource.Tenant);
            }

            var byok = await TryReadTenantAsync(tid, ct).ConfigureAwait(false);
            if (byok is not null)
            {
                _cache[tid] = new CacheEntry(byok, now.Add(_cacheTtl));
                return new EmailCredentialResolution(byok, IntegrationCredentialSource.Tenant);
            }
        }

        _logger.LogWarning(
            "Email credential unresolvable for tenant {TenantId}: no complete tenant BYOK bundle; " +
            "failing loud (EMAIL_CREDENTIAL_UNAVAILABLE).",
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

    private async Task<EmailCredential?> TryReadTenantAsync(Guid tenantId, CancellationToken ct)
    {
        var row = await _cabinet
            .TryReadAsync(tenantId, IntegrationCabinetNames.EmailConfig, ct)
            .ConfigureAwait(false);
        return row is null ? null : EmailCredentialCodec.TryDeserialize(row.Plaintext);
    }

    private readonly record struct CacheEntry(EmailCredential Credential, DateTimeOffset ExpiresAt);
}
