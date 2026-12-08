using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Accounts;
using Tamma.Api.Services.Compliance;
using Tamma.Data.Abstractions;
using Tamma.Data.Crypto;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Compliance;

/// <summary>Issue #440 — masked, tenant-key-sealed prompt/response storage.</summary>
[TestFixture]
public class TranscriptStoreTests
{
    private const string Secret = "sk-ant-api03-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
    private const string Email = "bob.jones@example.com";

    private IServiceScope _scope = null!;
    private ManualClock _clock = null!;

    [SetUp]
    public async Task Setup()
    {
        await ApiTestFixture.ResetDatabaseAsync();
        _scope = ApiTestFixture.Factory.Services.CreateScope();
        _clock = new ManualClock(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
    }

    [TearDown]
    public void TearDown() => _scope?.Dispose();

    private ITenantDbContextFactory TenantDbs => _scope.ServiceProvider.GetRequiredService<ITenantDbContextFactory>();

    private TranscriptStore Store() => new(TenantDbs, NullLogger<TranscriptStore>.Instance, _clock);

    private static TranscriptCapture Call(Guid tenant, string text = "hello") => new(
        tenant, "corr-1", "developer", "implement-feature", "anthropic", "claude-x",
        "You are a developer.", $"{text} key={Secret} mail {Email}", $"done; reach me at {Email}");

    [Test]
    public async Task Off_by_default_stores_nothing()
    {
        var tenant = await NewProvisionedTenantAsync();
        var store = Store();

        (await store.GetPolicyAsync(tenant)).Should().Be(new TranscriptPolicyView(false, TranscriptStore.DefaultRetentionDays));
        await store.CaptureAsync(Call(tenant));

        await using var db = await TenantDbs.CreateAsync(tenant);
        (await db.LlmTranscripts.CountAsync()).Should().Be(0);
    }

    [Test]
    public async Task When_on_the_text_is_masked_and_sealed_with_the_tenant_key()
    {
        var tenant = await NewProvisionedTenantAsync();
        var store = Store();
        await store.SetPolicyAsync(tenant, true, 7, null);

        await store.CaptureAsync(Call(tenant));

        await using (var db = await TenantDbs.CreateAsync(tenant))
        {
            var row = await db.LlmTranscripts.AsNoTracking().SingleAsync();
            row.Body.Should().StartWith("tde1").And.NotContain("hello").And.NotContain(Email);
            row.ExpiresAt.Should().Be(_clock.GetUtcNow().UtcDateTime.AddDays(7));
        }

        var exported = (await store.ExportAsync(tenant, 100)).Single();
        exported.Prompt.Should().Contain("hello").And.NotContain(Secret).And.NotContain(Email);
        exported.Response.Should().NotContain(Email);
        exported.SystemPrompt.Should().Be("You are a developer.");
    }

    [Test]
    public async Task Expired_rows_are_not_exported_and_are_deleted()
    {
        var tenant = await NewProvisionedTenantAsync();
        var store = Store();
        await store.SetPolicyAsync(tenant, true, 1, null);
        await store.CaptureAsync(Call(tenant, "old"));

        _clock.Advance(TimeSpan.FromDays(2));
        (await store.ExportAsync(tenant, 100)).Should().BeEmpty();

        await store.CaptureAsync(Call(tenant, "new"));
        await using var db = await TenantDbs.CreateAsync(tenant);
        (await db.LlmTranscripts.CountAsync()).Should().Be(1, "the expired row is removed on the next capture");
    }

    [Test]
    public async Task Destroying_the_tenant_key_shreds_stored_transcripts()
    {
        var tenant = await NewProvisionedTenantAsync();
        var store = Store();
        await store.SetPolicyAsync(tenant, true, 30, null);
        await store.CaptureAsync(Call(tenant));

        await _scope.ServiceProvider.GetRequiredService<IDataKeyRing>().DestroyAsync(DataKeyScope.Tenant(tenant));

        (await Store().ExportAsync(tenant, 100)).Should().BeEmpty();
        await Store().CaptureAsync(Call(tenant));
        await using var db = await TenantDbs.CreateAsync(tenant);
        (await db.LlmTranscripts.CountAsync()).Should().Be(1, "nothing new is stored without a key");
    }

    [Test]
    public async Task Lowering_retention_shortens_what_is_already_stored()
    {
        var tenant = await NewProvisionedTenantAsync();
        var store = Store();
        await store.SetPolicyAsync(tenant, true, 365, null);
        await store.CaptureAsync(Call(tenant));

        _clock.Advance(TimeSpan.FromDays(10));
        await store.SetPolicyAsync(tenant, true, 7, null);

        await using var db = await TenantDbs.CreateAsync(tenant);
        (await db.LlmTranscripts.CountAsync()).Should().Be(0, "the row is now past the 7-day retention");
    }

    [Test]
    public async Task Expired_rows_go_on_the_next_call_even_with_storage_off()
    {
        var tenant = await NewProvisionedTenantAsync();
        var store = Store();
        await store.SetPolicyAsync(tenant, true, 1, null);
        await store.CaptureAsync(Call(tenant));
        await store.SetPolicyAsync(tenant, false, 1, null);

        _clock.Advance(TimeSpan.FromDays(2));
        await store.CaptureAsync(Call(tenant));

        await using var db = await TenantDbs.CreateAsync(tenant);
        (await db.LlmTranscripts.CountAsync()).Should().Be(0);
    }

    [Test]
    public async Task One_tenants_setting_and_rows_never_reach_another()
    {
        var a = await NewProvisionedTenantAsync();
        var b = await NewProvisionedTenantAsync();
        var store = Store();
        await store.SetPolicyAsync(a, true, 30, null);

        await store.CaptureAsync(Call(a));
        await store.CaptureAsync(Call(b));

        (await store.ExportAsync(a, 100)).Should().HaveCount(1);
        (await store.ExportAsync(b, 100)).Should().BeEmpty("B never turned storage on");
    }

    [Test]
    public void Masking_keeps_code_and_hides_whole_private_keys_and_personal_data()
    {
        var masked = TranscriptStore.MaskAndCut(
            "for (int i = 0; i < count; i++) { Task<IResult> r; }\n" +
            "-----BEGIN RSA PRIVATE KEY-----\nMIIEowIBAAKCAQEAsecretbody\n-----END RSA PRIVATE KEY-----\n" +
            "ssn 123-45-6789 card 4111 1111 1111 1111 mail " + Email);

        masked.Should().Contain("i < count").And.Contain("Task<IResult>");
        masked.Should().NotContain("secretbody").And.NotContain("123-45-6789").And.NotContain("4111 1111").And.NotContain(Email);
    }

    [Test]
    public void Long_text_is_masked_before_it_is_cut()
    {
        var text = new string('a', TranscriptStore.MaxFieldChars - 5) + " " + Email;
        TranscriptStore.MaskAndCut(text).Should().NotContain("bob.jo");
    }

    [TestCase(0)]
    [TestCase(3651)]
    public async Task Retention_outside_the_range_is_refused(int days)
    {
        var tenant = await NewProvisionedTenantAsync();
        await FluentActions.Awaiting(() => Store().SetPolicyAsync(tenant, true, days, null))
            .Should().ThrowAsync<ArgumentOutOfRangeException>();
    }

    [Test]
    public async Task The_organization_export_includes_the_transcripts()
    {
        var tenant = await NewProvisionedTenantAsync();
        var store = Store();
        await store.SetPolicyAsync(tenant, true, 30, null);
        await store.CaptureAsync(Call(tenant));

        var export = await ActivatorUtilities.CreateInstance<AccountExportService>(
            _scope.ServiceProvider, (ITranscriptStore)store).ExportTenantAsync(tenant);

        var rows = export!["llmTranscripts"]!.AsArray();
        rows.Should().HaveCount(1);
        rows[0]!["prompt"]!.GetValue<string>().Should().NotContain(Secret);
    }

    private async Task<Guid> NewProvisionedTenantAsync()
    {
        var owner = await _scope.ServiceProvider.GetRequiredService<IUserRepository>().CreateAsync(new User
        {
            Email = $"owner-{Guid.NewGuid():N}@example.com", DisplayName = "Owner",
        });
        var tenant = await _scope.ServiceProvider.GetRequiredService<ITenantRepository>().CreateAsync(new Tenant
        {
            Name = "Org", Slug = $"t-{Guid.NewGuid():N}"[..12], Type = "org", OwnerId = owner.Id,
        });
        await ApiTestFixture.ProvisionTenantAsync(tenant.Id);
        return tenant.Id;
    }

    private sealed class ManualClock(DateTimeOffset now) : TimeProvider
    {
        private DateTimeOffset _now = now;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan by) => _now += by;
    }
}

[TestFixture]
public class TranscriptEndpointsTests
{
    private readonly Guid _tenant = Guid.NewGuid();

    [Test]
    public async Task No_tenant_is_a_404()
    {
        var store = new Mock<ITranscriptStore>(MockBehavior.Strict);
        var result = await TranscriptEndpoints.GetPolicy(new Tamma.Api.Tests.Documents.DocumentTestData.FakeTenantContext(null), store.Object, default);
        (result as IStatusCodeHttpResult)!.StatusCode.Should().Be(404);
    }

    [TestCase(null, 30)]
    [TestCase(true, 0)]
    [TestCase(true, 4000)]
    public async Task Bad_input_is_a_400_without_saving(bool? enabled, int days)
    {
        var store = new Mock<ITranscriptStore>(MockBehavior.Strict);
        var result = await TranscriptEndpoints.PutPolicy(
            new TranscriptEndpoints.PolicyRequest(enabled, days),
            new Tamma.Api.Tests.Documents.DocumentTestData.FakeTenantContext(_tenant), store.Object, new ClaimsPrincipal(), default);
        (result as IStatusCodeHttpResult)!.StatusCode.Should().Be(400);
    }

    [Test]
    public async Task Saves_for_the_callers_tenant()
    {
        var user = Guid.NewGuid();
        var store = new Mock<ITranscriptStore>();
        store.Setup(s => s.SetPolicyAsync(_tenant, true, 90, user, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new TranscriptPolicyView(true, 90));

        var result = await TranscriptEndpoints.PutPolicy(
            new TranscriptEndpoints.PolicyRequest(true, 90),
            new Tamma.Api.Tests.Documents.DocumentTestData.FakeTenantContext(_tenant), store.Object,
            new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier, user.ToString())])), default);

        (result as IStatusCodeHttpResult)!.StatusCode.Should().Be(200);
        store.VerifyAll();
    }
}
