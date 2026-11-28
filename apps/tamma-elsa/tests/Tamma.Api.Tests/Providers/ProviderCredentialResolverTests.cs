using System.Collections.Concurrent;
using FluentAssertions;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.Security;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.Providers;
using Tamma.Api.Services.Secrets.Stopgap;
using Tamma.Core;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Providers;

/// <summary>
/// Story 32-3 Phase 2 — the resolver algorithm (AC1/2/5/6/9/10/11/13). Uses
/// plain in-memory fakes for the cabinet read, platform key, events, and
/// fallback policy so the precedence / cache / fail-closed / redaction logic is
/// exercised without a Postgres container.
/// </summary>
[TestFixture]
public class ProviderCredentialResolverTests
{
    private const string Sentinel = "SENTINEL-BYOK-XYZ";
    private static readonly Guid TenantA = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid TenantB = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private FakeByokReader _byok = null!;
    private FakePlatformKeys _platform = null!;
    private FakeFallbackPolicy _policy = null!;
    private RecordingEventRepository _events = null!;

    [SetUp]
    public void SetUp()
    {
        _byok = new FakeByokReader();
        _platform = new FakePlatformKeys();
        _policy = new FakeFallbackPolicy(true);
        _events = new RecordingEventRepository();
    }

    private DefaultProviderCredentialResolver Resolver(
        TimeProvider? clock = null,
        TimeSpan? ttl = null,
        ILogger<DefaultProviderCredentialResolver>? logger = null) =>
        new(
            _byok, _platform, _policy, _events,
            new ProviderAllowlist(), logger ?? NullLogger<DefaultProviderCredentialResolver>.Instance,
            clock, ttl);

    // ── AC1/AC13: BYOK present → tenant key, source=byok ──────────────────

    [Test]
    public async Task ByokPresent_ReturnsTenantKey_SourceByok()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", Sentinel, version: 1);

        var cred = await Resolver().ResolveAsync(TenantA, "anthropic");

        cred.ApiKey.Should().Be(Sentinel);
        cred.Source.Should().Be(CredentialSource.Byok);
        cred.SecretRefStorageKey.Should().Be($"tenant:{TenantA}:provider/anthropic/api-key");
        cred.VersionNumber.Should().Be(1);
        _events.Types.Should().ContainSingle().Which.Should().Be("AGENT.CREDENTIAL_RESOLVED.SUCCESS");
    }

    // ── AC2/AC13: BYOK absent + platform present → source=platform ────────

    [Test]
    public async Task ByokAbsent_PlatformPresent_ReturnsPlatformKey_SourcePlatform()
    {
        _platform.Set("anthropic/api-key", "PLATFORM-KEY");

        var cred = await Resolver().ResolveAsync(TenantA, "anthropic");

        cred.ApiKey.Should().Be("PLATFORM-KEY");
        cred.Source.Should().Be(CredentialSource.Platform);
        cred.SecretRefStorageKey.Should().Be("platform:anthropic/api-key");
        cred.VersionNumber.Should().BeNull();
    }

    // ── AC6: SaaS + both absent + fallback disabled → fail-closed ─────────

    [Test]
    public async Task Saas_NoByok_FallbackDisabled_ThrowsAndEmitsDenied()
    {
        _policy = new FakeFallbackPolicy(false);

        var act = async () => await Resolver().ResolveAsync(TenantA, "anthropic");

        var ex = (await act.Should().ThrowAsync<TammaError>()).Which;
        ex.Code.Should().Be("PROVIDER_CREDENTIAL_UNAVAILABLE");
        ex.Retryable.Should().BeFalse();
        ex.Severity.Should().Be(TammaErrorSeverity.High);
        _events.Types.Should().ContainSingle().Which.Should().Be("AGENT.CREDENTIAL.DENIED");
        _events.Types.Should().NotContain("AGENT.CREDENTIAL_RESOLVED.SUCCESS");
    }

    [Test]
    public async Task Saas_NoByok_FallbackAllowedButPlatformUnset_ThrowsAndEmitsDenied()
    {
        // policy allows fallback, but no platform key is set → still loud.
        var act = async () => await Resolver().ResolveAsync(TenantA, "anthropic");

        await act.Should().ThrowAsync<TammaError>()
            .Where(e => e.Code == "PROVIDER_CREDENTIAL_UNAVAILABLE");
        _events.Types.Should().ContainSingle().Which.Should().Be("AGENT.CREDENTIAL.DENIED");
    }

    [TestCase(null)]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public async Task MissingTenant_FailsClosedWithoutAnyCredentialOrFallbackRead(string? rawTenant)
    {
        Guid? tenantId = rawTenant is null ? null : Guid.Parse(rawTenant);
        _byok.Seed(TenantA, "provider/anthropic/api-key", Sentinel, version: 1);
        _platform.Set("anthropic/api-key", "PLATFORM-KEY");

        var act = async () => await Resolver().ResolveAsync(tenantId, "anthropic");

        var ex = (await act.Should().ThrowAsync<TammaError>()).Which;
        ex.Code.Should().Be("PROVIDER_CREDENTIAL_UNAVAILABLE");
        ex.Message.Should().Contain("Tenant context is required");
        _byok.ReadCount.Should().Be(0);
        _platform.ReadCount.Should().Be(0);
        _policy.Calls.Should().Be(0);
        _events.Appended.Should().ContainSingle();
        _events.Appended[0].Type.Should().Be("AGENT.CREDENTIAL.DENIED");
        _events.Appended[0].Tags.Should().Contain("missing_tenant_context");
        _events.Appended[0].TenantId.Should().BeNull();
    }

    [Test]
    public async Task ExplicitPlatformCall_UsesPlatformKeyWithoutByokOrTenantFallbackPolicy()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", Sentinel, version: 1);
        _platform.Set("anthropic/api-key", "PLATFORM-KEY");

        var cred = await Resolver().ResolvePlatformAsync("anthropic");

        cred.ApiKey.Should().Be("PLATFORM-KEY");
        cred.Source.Should().Be(CredentialSource.Platform);
        cred.SecretRefStorageKey.Should().Be("platform:anthropic/api-key");
        _byok.ReadCount.Should().Be(0);
        _policy.Calls.Should().Be(0);
        _events.Appended.Should().ContainSingle();
        _events.Appended[0].TenantId.Should().BeNull();
        _events.Appended[0].Tags.Should().Contain("platform");
        _events.Appended[0].Data.Should().Contain("version");
        _events.Appended[0].Data.Should().NotContain("PLATFORM-KEY");
    }

    [Test]
    public async Task ExplicitPlatformCall_MissingKey_DeniesWithoutReadingTenantByok()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", Sentinel, version: 1);

        var act = async () => await Resolver().ResolvePlatformAsync("anthropic");

        await act.Should().ThrowAsync<TammaError>()
            .Where(e => e.Code == "PROVIDER_CREDENTIAL_UNAVAILABLE");
        _byok.ReadCount.Should().Be(0);
        _policy.Calls.Should().Be(0);
        _events.Appended.Should().ContainSingle().Which.Tags.Should().Contain("platform_key_unset");
    }

    // ── AC11: tenant isolation ────────────────────────────────────────────

    [Test]
    public async Task TenantIsolation_TenantBNeverGetsTenantAByokKey()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", Sentinel, version: 1);
        _platform.Set("anthropic/api-key", "PLATFORM-KEY");

        var a = await Resolver().ResolveAsync(TenantA, "anthropic");
        var b = await Resolver().ResolveAsync(TenantB, "anthropic");

        a.ApiKey.Should().Be(Sentinel);
        a.Source.Should().Be(CredentialSource.Byok);

        // Tenant B has no BYOK → platform key, NEVER tenant A's sentinel.
        b.ApiKey.Should().Be("PLATFORM-KEY");
        b.ApiKey.Should().NotBe(Sentinel);
        b.Source.Should().Be(CredentialSource.Platform);
    }

    // ── AC5: redaction — sentinel never reaches any emitted event ─────────

    [Test]
    public async Task Redaction_SentinelByokKeyNeverAppearsInAnyEvent()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", Sentinel, version: 3);

        await Resolver().ResolveAsync(TenantA, "anthropic");

        _events.Appended.Should().NotBeEmpty();
        foreach (var e in _events.Appended)
        {
            e.Tags.Should().NotContain(Sentinel);
            e.Data.Should().NotContain(Sentinel);
            e.Metadata.Should().NotContain(Sentinel);
            e.Type.Should().NotContain(Sentinel);
        }
        // The tag-safe projection carries source + ref + version, never the key.
        _events.Appended[0].Tags.Should().Contain("byok");
        _events.Appended[0].Data.Should().Contain("3");
    }

    [Test]
    public async Task Redaction_SentinelKeysNeverAppearInLogsOrProviderEvents()
    {
        const string platformSentinel = "SENTINEL-PLATFORM-XYZ";
        _byok.Seed(TenantA, "provider/anthropic/api-key", Sentinel, version: 7);
        _platform.Set("openai/api-key", platformSentinel);
        var logger = new RecordingLogger();
        var resolver = Resolver(logger: logger);

        await resolver.ResolveAsync(TenantA, "anthropic");
        await resolver.ResolvePlatformAsync("openai");

        logger.Messages.Should().NotBeEmpty();
        logger.Messages.Should().OnlyContain(m =>
            !m.Contains(Sentinel, StringComparison.Ordinal)
            && !m.Contains(platformSentinel, StringComparison.Ordinal));
        _events.Appended.Should().HaveCount(2);
        _events.Appended.Should().OnlyContain(e =>
            !e.Tags.Contains(Sentinel, StringComparison.Ordinal)
            && !e.Tags.Contains(platformSentinel, StringComparison.Ordinal)
            && !e.Data.Contains(Sentinel, StringComparison.Ordinal)
            && !e.Data.Contains(platformSentinel, StringComparison.Ordinal)
            && !e.Metadata.Contains(Sentinel, StringComparison.Ordinal)
            && !e.Metadata.Contains(platformSentinel, StringComparison.Ordinal));
        _events.Appended[0].Tags.Should().Contain("byok");
        _events.Appended[0].Data.Should().Contain("7");
        _events.Appended[1].Tags.Should().Contain("platform");
    }

    // ── AC9: cache + rotation invalidation ────────────────────────────────

    [Test]
    public async Task Cache_SecondResolveDoesNotReReadCabinet_UntilInvalidate()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", "KEY-V1", version: 1);
        var resolver = Resolver();

        var first = await resolver.ResolveAsync(TenantA, "anthropic");
        first.ApiKey.Should().Be("KEY-V1");
        _byok.ReadCount.Should().Be(1);

        // Rotate the underlying cabinet to v2 — but the cache still serves v1.
        _byok.Seed(TenantA, "provider/anthropic/api-key", "KEY-V2", version: 2);
        var cachedAgain = await resolver.ResolveAsync(TenantA, "anthropic");
        cachedAgain.ApiKey.Should().Be("KEY-V1"); // stale-but-cached
        _byok.ReadCount.Should().Be(1);

        // Invalidate (AC7 mutate path) → next resolve re-reads → v2.
        resolver.Invalidate(TenantA, "anthropic");
        var afterInvalidate = await resolver.ResolveAsync(TenantA, "anthropic");
        afterInvalidate.ApiKey.Should().Be("KEY-V2");
        afterInvalidate.VersionNumber.Should().Be(2);
        _byok.ReadCount.Should().Be(2);
    }

    [Test]
    public async Task Cache_IsolatedByTenantAndProvider_AndInvalidatesOnlyTheAffectedEntry()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", "A-V1", version: 1);
        _byok.Seed(TenantB, "provider/anthropic/api-key", "B-V1", version: 4);
        _byok.Seed(TenantA, "provider/openai/api-key", "A-OPENAI", version: 2);
        var resolver = Resolver();

        (await resolver.ResolveAsync(TenantA, "anthropic")).ApiKey.Should().Be("A-V1");
        (await resolver.ResolveAsync(TenantB, "anthropic")).ApiKey.Should().Be("B-V1");
        (await resolver.ResolveAsync(TenantA, "openai")).ApiKey.Should().Be("A-OPENAI");
        _byok.ReadCount.Should().Be(3);

        _byok.Seed(TenantA, "provider/anthropic/api-key", "A-V2", version: 2);
        resolver.Invalidate(TenantA, "anthropic");

        var rotated = await resolver.ResolveAsync(TenantA, "anthropic");
        var otherTenant = await resolver.ResolveAsync(TenantB, "anthropic");
        var otherProvider = await resolver.ResolveAsync(TenantA, "openai");

        rotated.ApiKey.Should().Be("A-V2");
        rotated.VersionNumber.Should().Be(2);
        otherTenant.ApiKey.Should().Be("B-V1");
        otherProvider.ApiKey.Should().Be("A-OPENAI");
        _byok.ReadCount.Should().Be(4, "only tenant A's anthropic entry was evicted");
    }

    [Test]
    public async Task Delete_AndInvalidate_StopsServingDeletedByok()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", "DELETE-ME", version: 1);
        _platform.Set("anthropic/api-key", "PLATFORM-AFTER-DELETE");
        var resolver = Resolver();
        (await resolver.ResolveAsync(TenantA, "anthropic")).Source.Should().Be(CredentialSource.Byok);

        _byok.Remove(TenantA, "provider/anthropic/api-key");
        resolver.Invalidate(TenantA, "anthropic");
        var resolved = await resolver.ResolveAsync(TenantA, "anthropic");

        resolved.Source.Should().Be(CredentialSource.Platform);
        resolved.ApiKey.Should().Be("PLATFORM-AFTER-DELETE");
    }

    [Test]
    public async Task Cache_TtlExpiry_ReReadsNewKey()
    {
        _byok.Seed(TenantA, "provider/anthropic/api-key", "KEY-V1", version: 1);
        var clock = new FakeClock(DateTimeOffset.UtcNow);
        var resolver = Resolver(clock: clock, ttl: TimeSpan.FromSeconds(60));

        (await resolver.ResolveAsync(TenantA, "anthropic")).ApiKey.Should().Be("KEY-V1");
        _byok.Seed(TenantA, "provider/anthropic/api-key", "KEY-V2", version: 2);

        clock.Advance(TimeSpan.FromSeconds(61)); // past TTL
        var afterTtl = await resolver.ResolveAsync(TenantA, "anthropic");
        afterTtl.ApiKey.Should().Be("KEY-V2");
    }

    // ── Edge: unknown provider rejected ──────────────────────────────────

    [Test]
    public async Task UnknownProvider_Throws()
    {
        var act = async () => await Resolver().ResolveAsync(TenantA, "not-a-provider");
        await act.Should().ThrowAsync<TammaError>()
            .Where(e => e.Code == "PROVIDER_CREDENTIAL_UNAVAILABLE");
    }

    // ── Edge: cabinet probe throws → degrade to platform fallback ────────

    [Test]
    public async Task CabinetProbeThrows_DegradesToPlatformFallback()
    {
        _byok.ThrowOnRead = true; // reader contract: it returns null on failure,
        _byok.SwallowToNull = true; // so model the degrade-to-absent behaviour
        _platform.Set("anthropic/api-key", "PLATFORM-KEY");

        var cred = await Resolver().ResolveAsync(TenantA, "anthropic");
        cred.Source.Should().Be(CredentialSource.Platform);
    }

    // ─────────────────────────────────────────────────────────────────────
    // Fakes
    // ─────────────────────────────────────────────────────────────────────

    private sealed class FakeByokReader : ITenantProviderKeyReader
    {
        private readonly ConcurrentDictionary<(Guid, string), TenantProviderKey> _store = new();
        public int ReadCount { get; private set; }
        public bool ThrowOnRead { get; set; }
        public bool SwallowToNull { get; set; }

        public void Seed(Guid tenantId, string cabinetName, string plaintext, int version) =>
            _store[(tenantId, cabinetName)] = new TenantProviderKey(plaintext, version);

        public void Remove(Guid tenantId, string cabinetName) =>
            _store.TryRemove((tenantId, cabinetName), out _);

        public Task<TenantProviderKey?> TryReadAsync(
            Guid tenantId, string cabinetName, CancellationToken ct = default)
        {
            ReadCount++;
            if (ThrowOnRead && !SwallowToNull)
                throw new InvalidOperationException("cabinet down");
            if (ThrowOnRead && SwallowToNull)
                return Task.FromResult<TenantProviderKey?>(null);
            _store.TryGetValue((tenantId, cabinetName), out var v);
            return Task.FromResult(v);
        }
    }

    private sealed class FakePlatformKeys : IRuntimeSecretResolver
    {
        private readonly Dictionary<string, string> _keys = new(StringComparer.Ordinal);
        public int ReadCount { get; private set; }
        public void Set(string cabinetName, string value) => _keys[cabinetName] = value;

        public Task<string?> GetAsync(string cabinetName, CancellationToken ct = default)
        {
            ReadCount++;
            return Task.FromResult(_keys.TryGetValue(cabinetName, out var v) ? v : null);
        }
    }

    private sealed class FakeFallbackPolicy(bool allowed) : IPlatformFallbackPolicy
    {
        public int Calls { get; private set; }

        public bool IsPlatformFallbackAllowed(Guid? tenantId, string providerName)
        {
            Calls++;
            return allowed;
        }
    }

    private sealed class RecordingEventRepository : IEventRepository
    {
        public List<DomainEvent> Appended { get; } = new();
        public IEnumerable<string> Types => Appended.Select(e => e.Type);

        public Task<DomainEvent> AppendAsync(DomainEvent evt)
        {
            Appended.Add(evt);
            return Task.FromResult(evt);
        }

        public Task<DomainEvent?> GetByIdAsync(Guid id) => Task.FromResult<DomainEvent?>(null);
        public Task<List<DomainEvent>> QueryAsync(Guid? tenantId, string? type, int? issueNumber, int limit) =>
            Task.FromResult(new List<DomainEvent>());
        public Task<DomainEvent?> GetLastByTypeAsync(Guid tenantId, string type) =>
            Task.FromResult<DomainEvent?>(null);
        public Task ClearAsync(Guid tenantId) => Task.CompletedTask;
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> QueryWithPaginationAsync(
            Guid? tenantId, string? type, int? issueNumber, int limit, int offset) =>
            Task.FromResult(((IReadOnlyList<DomainEvent>)new List<DomainEvent>(), 0));
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> ListByTenantAsync(
            Guid tenantId, string? typePrefix, int limit, int offset) =>
            Task.FromResult(((IReadOnlyList<DomainEvent>)new List<DomainEvent>(), 0));
    }

    private sealed class RecordingLogger : ILogger<DefaultProviderCredentialResolver>
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter) => Messages.Add(formatter(state, exception));
    }

    private sealed class FakeClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public void Advance(TimeSpan by) => _now = _now.Add(by);
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
