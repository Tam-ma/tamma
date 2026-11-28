using System.Collections.Concurrent;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.Security;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.Secrets.Stopgap;
using Tamma.Core;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Providers;

/// <summary>
/// Story 32-3 — the canonical BYOK→platform provider-credential resolver.
///
/// <para>Resolution order for <c>(tenantId, provider)</c>:</para>
/// <list type="number">
///   <item><description>Tenant BYOK cabinet key
///     (<see cref="ITenantProviderKeyReader"/>) for a required, non-empty tenant.
///     In-process cached by <c>(tenantId, provider)</c> for a short TTL
///     (AC9).</description></item>
///   <item><description>Platform-provided key via
///     <see cref="IRuntimeSecretResolver"/> (the one platform-key source of
///     truth, AC2), gated by <see cref="IPlatformFallbackPolicy"/>.</description></item>
///   <item><description>Otherwise fail-closed: emit
///     <c>AGENT.CREDENTIAL.DENIED</c> and throw
///     <c>TammaError("PROVIDER_CREDENTIAL_UNAVAILABLE")</c> — never a silent
///     wrong/empty key (AC6).</description></item>
/// </list>
///
/// <para><b>Credential safety (AC5):</b> the plaintext key lives only on the
/// returned <see cref="ProviderCredential.ApiKey"/> and is never serialized
/// into a <c>DomainEvent</c>, log line, or exception. Only the tag-safe
/// projection (<see cref="ProviderCredential.ToTag"/>) reaches events / logs.</para>
/// </summary>
public sealed class DefaultProviderCredentialResolver : IProviderCredentialResolver
{
    /// <summary>Default cache TTL — 60s, matching <see cref="RuntimeSecretResolver.DefaultCacheTtl"/>.</summary>
    public static readonly TimeSpan DefaultCacheTtl = RuntimeSecretResolver.DefaultCacheTtl;

    private readonly ITenantProviderKeyReader _byokReader;
    private readonly IRuntimeSecretResolver? _platformKeys;
    private readonly IPlatformFallbackPolicy _fallbackPolicy;
    private readonly IEventRepository _events;

    private readonly ProviderAllowlist _allowlist;
    private readonly ILogger<DefaultProviderCredentialResolver> _logger;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _cacheTtl;

    private readonly ConcurrentDictionary<(Guid TenantId, string Provider), CacheEntry> _cache = new();

    public DefaultProviderCredentialResolver(
        ITenantProviderKeyReader byokReader,
        IRuntimeSecretResolver? platformKeys,
        IPlatformFallbackPolicy fallbackPolicy,
        IEventRepository events,
        ProviderAllowlist allowlist,
        ILogger<DefaultProviderCredentialResolver> logger,
        TimeProvider? timeProvider = null,
        TimeSpan? cacheTtl = null)
    {
        ArgumentNullException.ThrowIfNull(byokReader);
        ArgumentNullException.ThrowIfNull(fallbackPolicy);
        ArgumentNullException.ThrowIfNull(events);
        ArgumentNullException.ThrowIfNull(allowlist);
        ArgumentNullException.ThrowIfNull(logger);

        _byokReader = byokReader;
        _platformKeys = platformKeys;
        _fallbackPolicy = fallbackPolicy;
        _events = events;

        _allowlist = allowlist;
        _logger = logger;
        _timeProvider = timeProvider ?? TimeProvider.System;
        _cacheTtl = cacheTtl ?? DefaultCacheTtl;
    }

    /// <inheritdoc />
    public async Task<ProviderCredential> ResolveAsync(
        Guid? tenantId, string providerName, CancellationToken ct = default)
    {
        var provider = Normalize(providerName);
        if (tenantId is not Guid tid || tid == Guid.Empty)
        {
            const string reason = "missing_tenant_context";
            await EmitDeniedAsync(null, provider, reason, ct).ConfigureAwait(false);
            _logger.LogError(
                "Provider credential denied without tenant context: provider={Provider}, reason={Reason}.",
                provider, reason);
            throw Unavailable(
                null, provider, reason, "Tenant context is required for provider credentials.");
        }

        var key = (tid, provider);
        var now = _timeProvider.GetUtcNow();
        if (_cache.TryGetValue(key, out var cached) && cached.ExpiresAt > now)
        {
            _logger.LogDebug(
                "BYOK cache hit for tenant {TenantId} provider {Provider}.",
                tid, provider);
            return await EmitResolvedAsync(tid, provider, cached.Credential, ct)
                .ConfigureAwait(false);
        }

        var byok = await _byokReader
            .TryReadAsync(tid, ProviderCabinetNames.Byok(provider), ct)
            .ConfigureAwait(false);
        if (byok is not null)
        {
            var cred = new ProviderCredential(
                byok.Plaintext,
                CredentialSource.Byok,
                $"tenant:{tid}:{ProviderCabinetNames.Byok(provider)}",
                byok.VersionNumber);
            _cache[key] = new CacheEntry(cred, now.Add(_cacheTtl));
            _logger.LogDebug(
                "BYOK resolved for tenant {TenantId} provider {Provider} (version {Version}).",
                tid, provider, byok.VersionNumber);
            return await EmitResolvedAsync(tid, provider, cred, ct).ConfigureAwait(false);
        }

        _logger.LogDebug(
            "No BYOK key for tenant {TenantId} provider {Provider}; evaluating platform fallback.",
            tid, provider);

        if (_fallbackPolicy.IsPlatformFallbackAllowed(tid, provider))
        {
            var platformCredential = await TryResolvePlatformCredentialAsync(tid, provider, ct)
                .ConfigureAwait(false);
            if (platformCredential is not null)
            {
                return platformCredential;
            }

            _logger.LogWarning(
                "Platform fallback allowed for provider {Provider} (tenant {TenantId}) " +
                "but the platform key is unset.", provider, tid);
        }

        const string unavailableReason = "no_byok_and_platform_fallback_unavailable";
        await EmitDeniedAsync(tid, provider, unavailableReason, ct).ConfigureAwait(false);
        _logger.LogError(
            "Provider credential unavailable: provider={Provider}, tenant={TenantId}, reason={Reason}.",
            provider, tid, unavailableReason);
        throw Unavailable(
            tid, provider, unavailableReason,
            $"No usable credential for provider '{provider}' (no tenant BYOK key and platform fallback unavailable).");
    }

    /// <inheritdoc />
    public async Task<ProviderCredential> ResolvePlatformAsync(
        string providerName, CancellationToken ct = default)
    {
        var provider = Normalize(providerName);
        var credential = await TryResolvePlatformCredentialAsync(null, provider, ct)
            .ConfigureAwait(false);
        if (credential is not null)
        {
            return credential;
        }

        const string reason = "platform_key_unset";
        await EmitDeniedAsync(null, provider, reason, ct).ConfigureAwait(false);
        _logger.LogError(
            "Platform provider credential unavailable: provider={Provider}, reason={Reason}.",
            provider, reason);
        throw Unavailable(
            null, provider, reason, $"No platform credential for provider '{provider}'.");
    }

    private async Task<ProviderCredential?> TryResolvePlatformCredentialAsync(
        Guid? tenantId, string provider, CancellationToken ct)
    {
        var platformKey = await TryReadPlatformKeyAsync(provider, ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(platformKey))
        {
            return null;
        }

        var cred = new ProviderCredential(
            platformKey,
            CredentialSource.Platform,
            $"platform:{ProviderCabinetNames.Platform(provider)}",
            VersionNumber: null);
        _logger.LogDebug(
            "Platform key resolved for provider {Provider} (tenant {TenantId}).",
            provider, tenantId);
        return await EmitResolvedAsync(tenantId, provider, cred, ct).ConfigureAwait(false);
    }

    private static TammaError Unavailable(
        Guid? tenantId, string provider, string reason, string message) =>
        new(
            "PROVIDER_CREDENTIAL_UNAVAILABLE",
            message,
            new Dictionary<string, object?>
            {
                ["tenantId"] = tenantId,
                ["provider"] = provider,
                ["reason"] = reason,
            },
            retryable: false,
            severity: TammaErrorSeverity.High);

    /// <inheritdoc />
    public void Invalidate(Guid? tenantId, string providerName)
    {
        if (tenantId is not { } tid)
        {
            return; // platform credentials have no per-tenant BYOK cache entry
        }
        var provider = Normalize(providerName);
        _cache.TryRemove((tid, provider), out _);
        _logger.LogInformation(
            "BYOK cache invalidated for tenant {TenantId} provider {Provider}.",
            tid, provider);
    }

    private async Task<string?> TryReadPlatformKeyAsync(string provider, CancellationToken ct)
    {
        if (_platformKeys is null)
        {
            return null;
        }

        try
        {
            return await _platformKeys
                .GetAsync(ProviderCabinetNames.Platform(provider), ct)
                .ConfigureAwait(false);
        }
        catch (MissingSecretException)
        {
            // Story 29-10 fail-fast mode: no cabinet row. Treat as unset for the
            // platform leg — the resolver's own fail-closed path handles it.
            return null;
        }
    }

    private string Normalize(string providerName)
    {
        if (string.IsNullOrWhiteSpace(providerName))
        {
            throw new TammaError(
                "PROVIDER_CREDENTIAL_UNAVAILABLE",
                "Provider name must be non-empty.",
                retryable: false,
                severity: TammaErrorSeverity.High);
        }

        // F5 — catalogue aliases ("kimi", "z.ai", "zai", …) are lookup
        // spellings, not allowlist entries: normalize to the canonical key
        // BEFORE the allowlist check so aliases resolve credentials under the
        // same cabinet rows as their canonical provider.
        var spelled = providerName.Trim().ToLowerInvariant();
        var provider = ProviderCatalog.Resolve(spelled)?.Key
            ?? ProviderCatalog.ResolveNonHttp(spelled)?.Key
            ?? spelled;
        if (!_allowlist.IsAllowed(provider))
        {
            throw new TammaError(
                "PROVIDER_CREDENTIAL_UNAVAILABLE",
                $"Provider '{provider}' is not in the allowlist.",
                new Dictionary<string, object?> { ["provider"] = provider },
                retryable: false,
                severity: TammaErrorSeverity.High);
        }
        return provider;
    }

    private async Task<ProviderCredential> EmitResolvedAsync(
        Guid? tenantId, string provider, ProviderCredential cred, CancellationToken ct)
    {
        var tag = cred.ToTag(); // tag-safe — NEVER the ApiKey
        await _events.AppendAsync(new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = "AGENT.CREDENTIAL_RESOLVED.SUCCESS",
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(new
            {
                tenantId = tenantId?.ToString(),
                provider,
                source = tag.Source,
                secretRef = tag.SecretRef,
                mode = "SaaS",
            }),
            Metadata = JsonSerializer.Serialize(new
            {
                workflowVersion = "1.0.0",
                eventSource = "system",
            }),
            // Data carries only the version — NEVER the key.
            Data = JsonSerializer.Serialize(new { version = tag.Version }),
            CreatedAt = DateTime.UtcNow,
        }).ConfigureAwait(false);

        return cred;
    }

    private async Task EmitDeniedAsync(
        Guid? tenantId, string provider, string reason, CancellationToken ct)
    {
        await _events.AppendAsync(new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = "AGENT.CREDENTIAL.DENIED",
            TenantId = tenantId,
            Tags = JsonSerializer.Serialize(new
            {
                tenantId = tenantId?.ToString(),
                provider,
                reason,
                mode = "SaaS",
            }),
            Metadata = JsonSerializer.Serialize(new
            {
                workflowVersion = "1.0.0",
                eventSource = "system",
            }),
            Data = "{}",
            CreatedAt = DateTime.UtcNow,
        }).ConfigureAwait(false);
    }

    private readonly record struct CacheEntry(ProviderCredential Credential, DateTimeOffset ExpiresAt);
}
