using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Services.Alerts.Rules;
using Tamma.Api.Services.Secrets;
using Tamma.Data;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Secrets;

/// <summary>
/// GDPR audit B8: secret access must be written to the event store, not dropped.
/// Runs against the real API host and Postgres.
/// </summary>
[TestFixture]
public class EventStoreSecretAccessAuditorTests
{
    [SetUp]
    public Task SetUp() => ApiTestFixture.ResetDatabaseAsync();

    [Test]
    public void ApiHost_UsesTheEventStoreAuditor()
    {
        ApiTestFixture.Factory.Services.GetRequiredService<ISecretAccessAuditor>()
            .Should().BeOfType<EventStoreSecretAccessAuditor>();
    }

    [Test]
    public async Task TenantSecretReveal_IsWrittenToTheTenantStream_WithoutAValue()
    {
        var tenantId = Guid.NewGuid();
        var actor = Guid.NewGuid();
        await TenantTestSession.EnsureTenantAsync(ApiTestFixture.Factory.Services, tenantId);
        var auditor = ApiTestFixture.Factory.Services.GetRequiredService<ISecretAccessAuditor>();

        await auditor.EmitAsync(new SecretAuditEvent(
            SecretAuditEventTypes.Reveal, SecretRef.ForTenant(tenantId, "github-token"), actor,
            3, SecretAuditOutcome.Success, null, DateTimeOffset.UtcNow));

        using var scope = ApiTestFixture.Factory.Services.CreateScope();
        var events = await scope.ServiceProvider.GetRequiredService<IEventRepository>()
            .QueryAsync(tenantId, SecretAuditEventTypes.Reveal, null, 10);
        events.Should().ContainSingle();
        var evt = events[0];
        using var data = System.Text.Json.JsonDocument.Parse(evt.Data);
        data.RootElement.GetProperty("secretName").GetString().Should().Be("github-token");
        data.RootElement.GetProperty("version").GetInt32().Should().Be(3);
        data.RootElement.EnumerateObject().Select(p => p.Name).Should()
            .BeEquivalentTo(new[] { "secretName", "version", "outcome", "detail", "occurredAt" });
        evt.Tags.Should().Contain(actor.ToString("D")).And.Contain($"tenant:{tenantId}:github-token");
    }

    [Test]
    public async Task PlatformSecretRead_IsWrittenToPlatformEvents()
    {
        var auditor = ApiTestFixture.Factory.Services.GetRequiredService<ISecretAccessAuditor>();
        var name = $"platform-key-{Guid.NewGuid():N}";

        await auditor.EmitAsync(new SecretAuditEvent(
            SecretAuditEventTypes.Read, SecretRef.ForPlatform(name), Guid.Empty,
            1, SecretAuditOutcome.Success, null, DateTimeOffset.UtcNow));

        using var scope = ApiTestFixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var rows = await db.PlatformEvents
            .Where(e => e.Type == SecretAuditEventTypes.Read)
            .ToListAsync();
        var row = rows.Single(e => e.Data.Contains(name));
        row.Tags.Should().Contain($"platform:{name}").And.Contain("\"secretScope\"");
    }

    [Test]
    public async Task StoreOutage_IsLogged_NotThrown()
    {
        var services = new ServiceCollection().BuildServiceProvider(); // no event repository
        var logger = new Moq.Mock<Microsoft.Extensions.Logging.ILogger<EventStoreSecretAccessAuditor>>();
        var auditor = new EventStoreSecretAccessAuditor(
            services.GetRequiredService<IServiceScopeFactory>(),
            new Moq.Mock<Tamma.Data.Abstractions.IPlatformEventPublisher>().Object,
            TimeProvider.System,
            logger.Object);

        var act = () => auditor.EmitAsync(new SecretAuditEvent(
            SecretAuditEventTypes.Write, SecretRef.ForTenant(Guid.NewGuid(), "x"), Guid.Empty,
            1, SecretAuditOutcome.Success, null, DateTimeOffset.UtcNow));

        await act.Should().NotThrowAsync();
        logger.Verify(l => l.Log(
            Microsoft.Extensions.Logging.LogLevel.Error,
            Moq.It.IsAny<Microsoft.Extensions.Logging.EventId>(),
            Moq.It.IsAny<Moq.It.IsAnyType>(),
            Moq.It.IsAny<Exception>(),
            Moq.It.IsAny<Func<Moq.It.IsAnyType, Exception?, string>>()), Moq.Times.Once);
    }

    [Test]
    public async Task Detail_IsRedacted_AndTargetIdIsTheSecret()
    {
        var tenantId = Guid.NewGuid();
        await TenantTestSession.EnsureTenantAsync(ApiTestFixture.Factory.Services, tenantId);
        var auditor = ApiTestFixture.Factory.Services.GetRequiredService<ISecretAccessAuditor>();

        await auditor.EmitAsync(new SecretAuditEvent(
            SecretAuditEventTypes.Write, SecretRef.ForTenant(tenantId, "stripe"), Guid.Empty,
            1, SecretAuditOutcome.Failure, "unexpected: key sk_live_abcdefghijklmnop rejected", DateTimeOffset.UtcNow));

        using var scope = ApiTestFixture.Factory.Services.CreateScope();
        var evt = (await scope.ServiceProvider.GetRequiredService<IEventRepository>()
            .QueryAsync(tenantId, SecretAuditEventTypes.Write, null, 10)).Single();
        evt.Data.Should().NotContain("sk_live_abcdefghijklmnop").And.Contain("[REDACTED]");
        using var tags = System.Text.Json.JsonDocument.Parse(evt.Tags);
        tags.RootElement.GetProperty("targetId").GetString().Should().Be($"tenant:{tenantId}:stripe");
    }

    [Test]
    public async Task SuccessfulReads_AreWrittenOncePerWindow_OtherTypesAlways()
    {
        var tenantId = Guid.NewGuid();
        await TenantTestSession.EnsureTenantAsync(ApiTestFixture.Factory.Services, tenantId);
        var auditor = ApiTestFixture.Factory.Services.GetRequiredService<ISecretAccessAuditor>();
        var secret = SecretRef.ForTenant(tenantId, "hot-token");
        SecretAuditEvent E(string type, SecretAuditOutcome outcome) =>
            new(type, secret, Guid.Empty, 1, outcome, null, DateTimeOffset.UtcNow);

        for (var i = 0; i < 3; i++) await auditor.EmitAsync(E(SecretAuditEventTypes.Read, SecretAuditOutcome.Success));
        await auditor.EmitAsync(E(SecretAuditEventTypes.Read, SecretAuditOutcome.Failure));
        for (var i = 0; i < 2; i++) await auditor.EmitAsync(E(SecretAuditEventTypes.Reveal, SecretAuditOutcome.Success));

        using var scope = ApiTestFixture.Factory.Services.CreateScope();
        var repo = scope.ServiceProvider.GetRequiredService<IEventRepository>();
        (await repo.QueryAsync(tenantId, SecretAuditEventTypes.Read, null, 10)).Should().HaveCount(2, "one success + one failure");
        (await repo.QueryAsync(tenantId, SecretAuditEventTypes.Reveal, null, 10)).Should().HaveCount(2, "reveals are never throttled");
    }

    [Test]
    public void RevealAlertRule_IsBuiltIn()
    {
        BuiltInAlertRules.All.Should().Contain(r =>
            r.BuiltInKey == "secret-revealed" && r.EventType == SecretAuditEventTypes.Reveal);
    }
}
