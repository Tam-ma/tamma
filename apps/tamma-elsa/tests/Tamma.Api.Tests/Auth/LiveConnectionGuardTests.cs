using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Services.Audit;
using Tamma.Core.Audit;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Auth;

/// <summary>
/// A SignalR connection that only receives never calls a hub method, so the
/// per-call account check never runs for it. These pin the periodic check
/// that closes the open connections of a deactivated or deleted account
/// within the same window the access-token check uses. In-memory provider,
/// no shared host.
/// </summary>
[TestFixture]
public class LiveConnectionGuardTests
{
    private ControlPlaneDbContext _db = null!;
    private UserRepository _users = null!;
    private CapturingEmitter _emitter = null!;
    private MemoryCache _cache = null!;
    private ServiceProvider _services = null!;
    private AccountStatusGate _gate = null!;
    private LiveConnectionRegistry _registry = null!;

    [SetUp]
    public void SetUp()
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .Options;
        _db = new ControlPlaneDbContext(options);
        _users = new UserRepository(_db);
        _emitter = new CapturingEmitter();
        _cache = new MemoryCache(new MemoryCacheOptions());
        _services = new ServiceCollection()
            // Registered as an instance so a scope ending does not dispose it.
            .AddSingleton(_db)
            .AddScoped<IUserRepository>(_ => _users)
            .AddSingleton<ISensitiveActionEmitter>(_emitter)
            .BuildServiceProvider();
        _gate = new AccountStatusGate(_services.GetRequiredService<IServiceScopeFactory>(), _cache);
        _registry = new LiveConnectionRegistry();
    }

    [TearDown]
    public void TearDown()
    {
        _services.Dispose();
        _cache.Dispose();
        _db.Dispose();
    }

    [Test]
    public void TheCheckRunsWellInsideTheAccessTokenWindow()
    {
        // Worst case is one interval plus one read; it must fit in the 30 seconds.
        (LiveConnectionGuard.Interval + LiveConnectionGuard.Interval)
            .Should().BeLessThanOrEqualTo(AccountStatusGate.CacheFor);
    }

    [Test]
    public async Task ADeactivatedAccountsOpenConnections_AreClosed_AndOthersAreLeftAlone()
    {
        var gone = await SeedAsync("gone@example.com");
        var stays = await SeedAsync("stays@example.com");
        var goneA = Connection(gone.Id);
        var goneB = Connection(gone.Id);
        var staying = Connection(stays.Id);
        foreach (var c in new[] { goneA, goneB, staying }) _registry.Track(c.Object);

        await Guard().SweepOnceAsync();
        goneA.Verify(c => c.Abort(), Times.Never, "an active account keeps its connection");

        await DeactivateAsync(gone.Id);
        await Guard().SweepOnceAsync();

        goneA.Verify(c => c.Abort(), Times.Once);
        goneB.Verify(c => c.Abort(), Times.Once);
        staying.Verify(c => c.Abort(), Times.Never);
        _registry.Count.Should().Be(1);

        var refused = _emitter.Single(SensitiveActionCatalog.CredentialRefused);
        refused.Tags["path"].Should().Be("hub_connection");
        refused.Tags["reason"].Should().Be("account_deactivated");
        refused.Tags["userId"].Should().Be(gone.Id.ToString("D"));
    }

    [Test]
    public async Task ADeletedAccountsOpenConnection_IsClosed()
    {
        var user = await SeedAsync("deleted@example.com");
        var connection = Connection(user.Id);
        _registry.Track(connection.Object);

        await _users.SoftDeleteAsync(user.Id);
        _db.ChangeTracker.Clear();
        await Guard().SweepOnceAsync();

        connection.Verify(c => c.Abort(), Times.Once);
        _registry.Count.Should().Be(0);
    }

    [Test]
    public async Task TheCheckReadsTheDatabase_NotTheRememberedAnswer()
    {
        var user = await SeedAsync("alice@example.com");
        (await _gate.CheckAsync(user.Id)).Refused.Should().BeFalse("remembered as allowed for 30 seconds");
        var connection = Connection(user.Id);
        _registry.Track(connection.Object);

        await DeactivateAsync(user.Id);
        await Guard().SweepOnceAsync();

        connection.Verify(c => c.Abort(), Times.Once);
        (await _gate.CheckAsync(user.Id)).Refused.Should().BeTrue(
            "a reconnect must be refused straight away, not when the remembered answer expires");
    }

    [Test]
    public async Task OneEventPerAccount_NotPerConnectionOrPerCheck()
    {
        var user = await SeedAsync("alice@example.com");
        _registry.Track(Connection(user.Id).Object);
        _registry.Track(Connection(user.Id).Object);
        await DeactivateAsync(user.Id);

        await Guard().SweepOnceAsync();
        await Guard().SweepOnceAsync();

        _emitter.Actions.Should().ContainSingle();
    }

    [Test]
    public async Task WhenAccountsCannotBeChecked_EveryTrackedConnectionIsClosed()
    {
        var user = await SeedAsync("alice@example.com");
        var connection = Connection(user.Id);
        _registry.Track(connection.Object);
        // No database registered: the read fails.
        using var broken = new ServiceCollection()
            .AddSingleton<ISensitiveActionEmitter>(_emitter)
            .BuildServiceProvider();
        var guard = new LiveConnectionGuard(
            _registry, broken.GetRequiredService<IServiceScopeFactory>(), _gate,
            NullLogger<LiveConnectionGuard>.Instance);

        await guard.SweepOnceAsync();

        connection.Verify(c => c.Abort(), Times.Once);
        _registry.Count.Should().Be(0);
        var refused = _emitter.Single(SensitiveActionCatalog.CredentialRefused);
        refused.Tags["path"].Should().Be("hub_connection");
        refused.Tags["reason"].Should().Be("account_status_unavailable");
    }

    [Test]
    public async Task WhenAccountsCannotBeChecked_ARememberedAllowedAnswerIsDropped()
    {
        var user = await SeedAsync("alice@example.com");
        (await _gate.CheckAsync(user.Id)).FromCache.Should().BeFalse();
        (await _gate.CheckAsync(user.Id)).FromCache.Should().BeTrue("remembered as allowed");
        _registry.Track(Connection(user.Id).Object);
        using var broken = new ServiceCollection().BuildServiceProvider();
        var guard = new LiveConnectionGuard(
            _registry, broken.GetRequiredService<IServiceScopeFactory>(), _gate,
            NullLogger<LiveConnectionGuard>.Instance);

        await guard.SweepOnceAsync();

        (await _gate.CheckAsync(user.Id)).FromCache.Should().BeFalse(
            "the reconnect must read the account again, not ride on the remembered answer");
    }

    [Test]
    public async Task ASlowAuditSink_CannotHoldTheNextCheckBack()
    {
        var users = new List<User>();
        for (var i = 0; i < 5; i++) users.Add(await SeedAsync($"user{i}@example.com"));
        var connections = users.Select(u => Connection(u.Id)).ToList();
        foreach (var c in connections) _registry.Track(c.Object);
        foreach (var u in users) await DeactivateAsync(u.Id);
        using var stuck = new ServiceCollection()
            .AddSingleton(_db)
            .AddSingleton<ISensitiveActionEmitter>(new NeverReturningEmitter())
            .BuildServiceProvider();
        var guard = new LiveConnectionGuard(
            _registry, stuck.GetRequiredService<IServiceScopeFactory>(), _gate,
            NullLogger<LiveConnectionGuard>.Instance);

        var watch = System.Diagnostics.Stopwatch.StartNew();
        await guard.SweepOnceAsync();

        watch.Elapsed.Should().BeLessThan(LiveConnectionGuard.AuditBudget + TimeSpan.FromSeconds(3),
            "the events of one check share one time limit, whatever the number of accounts");
        foreach (var c in connections) c.Verify(x => x.Abort(), Times.Once);
    }

    [Test]
    public void TheReadAndAuditLimits_LeaveTheWholeCheckInsideTheWindow()
    {
        (LiveConnectionGuard.Interval + LiveConnectionGuard.ReadTimeout + LiveConnectionGuard.AuditBudget
                + LiveConnectionGuard.Interval)
            .Should().BeLessThanOrEqualTo(AccountStatusGate.CacheFor);
    }

    [TestCase("service")]
    [TestCase("installation")]
    public void AnApiKeyThatIsNotAUsersKey_IsNotTracked_EvenWhenItsOwnerIdLooksLikeAnAccountId(string scope)
    {
        var key = new Mock<HubCallerContext>();
        key.SetupGet(c => c.ConnectionId).Returns("key");
        key.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(
            new[]
            {
                new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()),
                new Claim("scope", scope),
            }, "Test")));

        _registry.Track(key.Object);

        _registry.Count.Should().Be(0);
    }

    [Test]
    public async Task AConnectionThatAlreadyClosed_IsForgotten()
    {
        var user = await SeedAsync("alice@example.com");
        using var closed = new CancellationTokenSource();
        var connection = Connection(user.Id, closed.Token);
        _registry.Track(connection.Object);

        closed.Cancel();
        await Guard().SweepOnceAsync();

        _registry.Count.Should().Be(0);
        connection.Verify(c => c.Abort(), Times.Never);
    }

    [Test]
    public void AConnectionWithNoAccountBehindIt_IsNotTracked()
    {
        var service = new Mock<HubCallerContext>();
        service.SetupGet(c => c.ConnectionId).Returns("svc");
        service.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, "service:engine") }, "Test")));

        _registry.Track(service.Object);

        _registry.Count.Should().Be(0);
    }

    [Test]
    public async Task TheHubFilter_TracksAConnectionWhileItIsOpen()
    {
        var user = await SeedAsync("alice@example.com");
        var connection = Connection(user.Id);
        var filter = new AccountStatusHubFilter(_gate, _registry);
        var lifetime = new HubLifetimeContext(connection.Object, _services, new Mock<Hub>().Object);

        await filter.OnConnectedAsync(lifetime, _ => Task.CompletedTask);
        _registry.Count.Should().Be(1);

        await filter.OnDisconnectedAsync(lifetime, null, (_, _) => Task.CompletedTask);
        _registry.Count.Should().Be(0);
    }

    [Test]
    public async Task TheHubFilter_ForgetsAConnectionThatFailedToOpen()
    {
        var user = await SeedAsync("alice@example.com");
        var connection = Connection(user.Id);
        var filter = new AccountStatusHubFilter(_gate, _registry);
        var lifetime = new HubLifetimeContext(connection.Object, _services, new Mock<Hub>().Object);

        var act = async () => await filter.OnConnectedAsync(
            lifetime, _ => throw new InvalidOperationException("hub refused"));

        await act.Should().ThrowAsync<InvalidOperationException>();
        _registry.Count.Should().Be(0);
    }

    [Test]
    public async Task TheHubFilter_DoesNotTrackARefusedConnection()
    {
        var user = await SeedAsync("alice@example.com");
        await DeactivateAsync(user.Id);
        var connection = Connection(user.Id);
        var filter = new AccountStatusHubFilter(_gate, _registry);
        var lifetime = new HubLifetimeContext(connection.Object, _services, new Mock<Hub>().Object);

        var act = async () => await filter.OnConnectedAsync(lifetime, _ => Task.CompletedTask);

        await act.Should().ThrowAsync<HubException>();
        _registry.Count.Should().Be(0);
    }

    [Test]
    public async Task EventsCarryIdsAndOutcomesOnly()
    {
        var user = await SeedAsync("alice@example.com");
        _registry.Track(Connection(user.Id).Object);
        await DeactivateAsync(user.Id);

        await Guard().SweepOnceAsync();

        var dump = JsonSerializer.Serialize(_emitter.Actions);
        dump.Should().NotContain("alice@example.com");
        dump.Should().NotContain("conn-", "connection ids are not account ids and stay out of the audit trail");
    }

    // ── helpers ──────────────────────────────────────────────────────────

    private LiveConnectionGuard Guard() => new(
        _registry, _services.GetRequiredService<IServiceScopeFactory>(), _gate,
        NullLogger<LiveConnectionGuard>.Instance);

    private async Task<User> SeedAsync(string email)
    {
        var user = await _users.CreateAsync(new User { Email = email, DisplayName = "Test", EmailVerified = true });
        _db.ChangeTracker.Clear();
        return user;
    }

    private async Task DeactivateAsync(Guid userId)
    {
        (await _db.Users.FirstAsync(u => u.Id == userId)).IsActive = false;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private static Mock<HubCallerContext> Connection(Guid userId, CancellationToken aborted = default)
    {
        var caller = new Mock<HubCallerContext>();
        caller.SetupGet(c => c.ConnectionId).Returns("conn-" + Guid.NewGuid().ToString("N"));
        caller.SetupGet(c => c.User).Returns(new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, userId.ToString()) }, "Test")));
        caller.SetupGet(c => c.Features).Returns(new FeatureCollection());
        caller.SetupGet(c => c.ConnectionAborted).Returns(aborted);
        return caller;
    }

    private sealed class NeverReturningEmitter : ISensitiveActionEmitter
    {
        // Ignores cancellation, like a sink stuck on a dead connection.
        public Task EmitAsync(SensitiveAction action, CancellationToken ct = default) =>
            new TaskCompletionSource().Task;
    }

    private sealed class CapturingEmitter : ISensitiveActionEmitter
    {
        public List<SensitiveAction> Actions { get; } = new();

        public Task EmitAsync(SensitiveAction action, CancellationToken ct = default)
        {
            Actions.Add(action);
            return Task.CompletedTask;
        }

        public SensitiveAction Single(string type) =>
            Actions.Should().ContainSingle(a => a.Type == type).Subject;
    }
}
