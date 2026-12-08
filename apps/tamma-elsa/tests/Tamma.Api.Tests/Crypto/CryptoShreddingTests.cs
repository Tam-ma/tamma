using System.Security.Cryptography;
using System.Text.RegularExpressions;
using FluentAssertions;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.TenantLifecycle;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Crypto;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Crypto;

/// <summary>
/// GDPR audit item 8 — per-tenant and per-user data keys. Destroying a key makes the data it
/// encrypted unreadable (crypto-shredding), without breaking the audit hash chain.
/// </summary>
[TestFixture]
public class CryptoShreddingTests
{
    private IServiceScope _scope = null!;

    [SetUp]
    public async Task Setup()
    {
        await ApiTestFixture.ResetDatabaseAsync();
        _scope = ApiTestFixture.Factory.Services.CreateScope();
    }

    [TearDown]
    public void TearDown() => _scope?.Dispose();

    private IDataKeyRing Keys => _scope.ServiceProvider.GetRequiredService<IDataKeyRing>();
    private ITenantDbContextFactory TenantDbs => _scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();

    [Test]
    public void FieldCipher_RoundTrips_AndRefusesAnotherScope()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var scope = DataKeyScope.User(Guid.NewGuid());
        var envelope = FieldCipher.Encrypt("alice@example.com", key, scope);

        envelope.Should().StartWith("tde1.u.").And.NotContain("alice");
        FieldCipher.Decrypt(envelope, key).Should().Be("alice@example.com");
        FieldCipher.TryGetScope(envelope, out var parsed).Should().BeTrue();
        parsed.Should().Be(scope);

        var moved = envelope.Replace(scope.Id.ToString("N"), Guid.NewGuid().ToString("N"));
        FluentActions.Invoking(() => FieldCipher.Decrypt(moved, key)).Should().Throw<CryptographicException>();
    }

    [Test]
    public async Task KeyRing_CreatesOnce_ThenDestroyIsFinal()
    {
        var scope = DataKeyScope.User(Guid.NewGuid());
        (await Keys.FindAsync(scope)).Should().BeNull("a lookup never creates a key");

        var first = await Keys.GetOrCreateAsync(scope);
        first.Should().HaveCount(32);
        (await Keys.GetOrCreateAsync(scope)).Should().Equal(first);

        await Keys.DestroyAsync(scope);
        (await Keys.FindAsync(scope)).Should().BeNull();
        (await Keys.GetOrCreateAsync(scope)).Should().BeNull("a destroyed scope never gets a new key");
        await Keys.DestroyAsync(scope); // idempotent

        var cp = _scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        var row = await cp.DataKeys.AsNoTracking().SingleAsync(k => k.ScopeId == scope.Id);
        row.WrappedKey.Should().BeNull();
        row.DestroyedAt.Should().NotBeNull();
    }

    [Test]
    public async Task DomainEventData_IsStoredEncrypted_ReadsPlain_AndIsErasedWithTheTenantKey()
    {
        var tenantId = await NewProvisionedTenantAsync();
        var evt = new DomainEvent
        {
            Id = Guid.NewGuid(),
            Type = "CODE.GENERATED.SUCCESS",
            TenantId = tenantId,
            Tags = $$"""{"issueId":"42"}""",
            Data = """{"prompt":"secret plan","email":"bob@example.com"}""",
            Metadata = "{}",
        };
        var events = _scope.ServiceProvider.GetRequiredService<IEventRepository>();
        await events.AppendAsync(evt);
        evt.Data.Should().Contain("secret plan", "the caller keeps the plaintext after the save");

        await using (var tdb = await TenantDbs.CreateAsync(tenantId))
        {
            var stored = await tdb.Database
                .SqlQueryRaw<string>("SELECT \"Data\"::text AS \"Value\" FROM domain_events WHERE \"Id\" = {0}", evt.Id)
                .SingleAsync();
            stored.Should().Contain("tde1").And.NotContain("secret plan").And.NotContain("bob@example.com");

            var read = await tdb.DomainEvents.AsNoTracking().SingleAsync(e => e.Id == evt.Id);
            read.Data.Should().Contain("secret plan");
            read.Tags.Should().Contain("issueId", "tags stay plaintext for lookups");
        }

        await Keys.DestroyAsync(DataKeyScope.Tenant(tenantId));

        await using (var tdb = await TenantDbs.CreateAsync(tenantId))
        {
            var read = await tdb.DomainEvents.AsNoTracking().SingleAsync(e => e.Id == evt.Id);
            read.Data.Should().Be(DomainEventCipherInterceptor.ErasedData);

            tdb.DomainEvents.Add(new DomainEvent { Id = Guid.NewGuid(), Type = "X.Y.SUCCESS", TenantId = tenantId, Data = "{\"a\":1}" });
            await FluentActions.Awaiting(() => tdb.SaveChangesAsync())
                .Should().ThrowAsync<InvalidOperationException>("an erased tenant's events cannot be written");
        }
    }

    private async Task<Guid> NewProvisionedTenantAsync()
    {
        var owner = await _scope.ServiceProvider.GetRequiredService<IUserRepository>().CreateAsync(new User
        {
            Email = $"owner-{Guid.NewGuid():N}@example.com", DisplayName = "Owner",
        });
        var tenant = await _scope.ServiceProvider.GetRequiredService<ITenantRepository>().CreateAsync(new Tenant
        {
            Name = "Org", Slug = $"c-{Guid.NewGuid():N}"[..12], Type = "org", OwnerId = owner.Id,
        });
        await ApiTestFixture.ProvisionTenantAsync(tenant.Id);
        return tenant.Id;
    }

    [Test]
    public async Task AuditSeal_HidesPersonalFields_AndUserKeyDestructionErasesOnlyThem()
    {
        var tenantId = Guid.NewGuid();
        var actorId = Guid.NewGuid();
        var record = new AuditRecord
        {
            Id = Guid.NewGuid(),
            ActionCode = "AUTH.LOGIN.SUCCESS",
            Category = "authentication",
            Severity = "info",
            ActorUserId = actorId,
            ActorEmailSnapshot = "carol@example.com",
            IpAddress = "203.0.113.7",
            UserAgent = "Browser/1.0",
            TenantId = tenantId,
            PayloadJson = """{"data":{"repo":"acme/app"}}""",
        };

        await AuditRecordSealer.SealAsync(record, Keys);

        record.ActorEmailSnapshot.Should().BeNull();
        record.IpAddress.Should().BeNull();
        record.UserAgent.Should().BeNull();
        record.PayloadJson.Should().StartWith("{\"tde1\":").And.NotContain("carol").And.NotContain("acme/app");
        var stored = record.PayloadJson;

        var open = await AuditRecordSealer.UnsealAsync(null, null, null, stored, Keys);
        open.Should().Be(new AuditPersonalFields("carol@example.com", "203.0.113.7", "Browser/1.0", """{"data":{"repo":"acme/app"}}"""));

        await Keys.DestroyAsync(DataKeyScope.User(actorId));
        var afterUser = await AuditRecordSealer.UnsealAsync(null, null, null, stored, Keys);
        afterUser.ActorEmail.Should().BeNull();
        afterUser.IpAddress.Should().BeNull();
        afterUser.PayloadJson.Should().Be(DomainEventCipherInterceptor.ErasedData, "the payload is sealed under the actor's key too");

        await Keys.DestroyAsync(DataKeyScope.Tenant(tenantId));
        (await AuditRecordSealer.UnsealAsync(null, null, null, stored, Keys)).PayloadJson
            .Should().Be(DomainEventCipherInterceptor.ErasedData);
    }

    [Test]
    public async Task AuditSeal_ForAnErasedActor_KeepsNoPersonalFields()
    {
        var actorId = Guid.NewGuid();
        await Keys.DestroyAsync(DataKeyScope.User(actorId));
        var record = new AuditRecord
        {
            ActionCode = "USER.ERASED.SUCCESS", Category = "account", Severity = "info",
            ActorUserId = actorId, ActorEmailSnapshot = "gone@example.com", IpAddress = "198.51.100.1",
            PayloadJson = """{"data":{"email":"gone@example.com","reason":"self_service"}}""",
        };

        await AuditRecordSealer.SealAsync(record, Keys);

        record.ActorEmailSnapshot.Should().BeNull();
        record.PayloadJson.Should().NotContain("gone@example.com").And.NotContain("198.51.100.1");
        var open = await AuditRecordSealer.UnsealAsync(null, null, null, record.PayloadJson, Keys);
        open.PayloadJson.Should().Contain("self_service", "the rest of the payload stays readable")
            .And.NotContain("gone@example.com");
    }

    [Test]
    public async Task AuditSeal_WithoutActor_KeepsPayloadUnderTheTenantKey()
    {
        var tenantId = Guid.NewGuid();
        var record = new AuditRecord
        {
            ActionCode = "TENANT.SETTINGS.UPDATED", Category = "tenant", Severity = "info",
            TenantId = tenantId, PayloadJson = """{"data":{"plan":"pro"}}""",
        };

        await AuditRecordSealer.SealAsync(record, Keys);

        record.PayloadJson.Should().NotContain("pro");
        (await AuditRecordSealer.UnsealAsync(null, null, null, record.PayloadJson, Keys)).PayloadJson
            .Should().Be("""{"data":{"plan":"pro"}}""");
    }

    [Test]
    public async Task ErasedTenant_TagsOnlyUpdate_StillSaves()
    {
        var tenantId = await NewProvisionedTenantAsync();
        var evt = new DomainEvent
        {
            Id = Guid.NewGuid(), Type = "X.Y.SUCCESS", TenantId = tenantId,
            Tags = """{"userId":"u1","email":"a@b.c"}""", Data = """{"a":1}""", Metadata = "{}",
        };
        await using (var tdb = await TenantDbs.CreateAsync(tenantId))
        {
            tdb.DomainEvents.Add(evt);
            await tdb.SaveChangesAsync();
        }
        await Keys.DestroyAsync(DataKeyScope.Tenant(tenantId));

        await using (var tdb = await TenantDbs.CreateAsync(tenantId))
        {
            var e = await tdb.DomainEvents.SingleAsync(x => x.Id == evt.Id);
            e.Tags = """{"userId":"u1"}""";
            await tdb.SaveChangesAsync();
        }
        await using (var tdb = await TenantDbs.CreateAsync(tenantId))
        {
            var e = await tdb.DomainEvents.AsNoTracking().SingleAsync(x => x.Id == evt.Id);
            e.Tags.Should().NotContain("a@b.c");
            e.Data.Should().Be(DomainEventCipherInterceptor.ErasedData);
        }
    }

    [Test]
    public void Unwrap_OnlyAcceptsTheExactEnvelopeShape()
    {
        var env = FieldCipher.Encrypt("{}", RandomNumberGenerator.GetBytes(32), DataKeyScope.Tenant(Guid.NewGuid()));
        DomainEventCipherInterceptor.TryUnwrap(DomainEventCipherInterceptor.Wrap(env), out _).Should().BeTrue();
        DomainEventCipherInterceptor.TryUnwrap($$"""{"tde1":"{{env}}","other":1}""", out _)
            .Should().BeFalse("user data that happens to have a tde1 field is not an envelope");
    }

    [Test]
    public async Task AccountErasure_DestroysTheUsersKey()
    {
        var user = await _scope.ServiceProvider.GetRequiredService<IUserRepository>().CreateAsync(new User
        {
            Email = $"shred-{Guid.NewGuid():N}@example.com", DisplayName = "Shred Me",
        });
        (await Keys.GetOrCreateAsync(DataKeyScope.User(user.Id))).Should().NotBeNull();

        var erasure = _scope.ServiceProvider.GetRequiredService<Tamma.Api.Services.Accounts.IAccountErasureService>();
        (await erasure.EraseAsync(user.Id, user.Id, "test")).Erased.Should().BeTrue();

        (await Keys.FindAsync(DataKeyScope.User(user.Id))).Should().BeNull();
    }

    [Test]
    public async Task TenantPurge_DestroysTheTenantKey()
    {
        var tenantId = Guid.NewGuid();
        (await Keys.GetOrCreateAsync(DataKeyScope.Tenant(tenantId))).Should().NotBeNull();
        var cp = _scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();

        await PurgeTenantControlPlaneEventsActivity.DestroyDataKeyAsync(cp, tenantId, DateTime.UtcNow, default);

        var row = await cp.DataKeys.AsNoTracking().SingleAsync(k => k.ScopeType == "tenant" && k.ScopeId == tenantId);
        row.WrappedKey.Should().BeNull();
        row.DestroyedAt.Should().NotBeNull();

        var never = Guid.NewGuid();
        await PurgeTenantControlPlaneEventsActivity.DestroyDataKeyAsync(cp, never, DateTime.UtcNow, default);
        (await cp.DataKeys.AsNoTracking().SingleAsync(k => k.ScopeId == never)).WrappedKey.Should().BeNull();
    }

    [Test]
    public void DataKeys_AreNotInTheDestructiveStartupDropList()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Tamma.Api", "Program.cs"))) dir = dir.Parent;
        dir.Should().NotBeNull();
        var text = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Tamma.Api", "Program.cs"));
        var match = Regex.Match(text, @"DROP TABLE IF EXISTS(?<tables>[\s\S]*?)CASCADE;", RegexOptions.IgnoreCase);
        match.Success.Should().BeTrue();
        match.Groups["tables"].Value.Should().NotContain("data_keys",
            "tenant schemas survive the wipe; dropping their keys would make them unreadable");
    }
}
