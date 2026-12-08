using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Moq;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Endpoints;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Onboarding;

/// <summary>
/// Story 18-4 AC5 — GitHub App installation settings: read by any member, changed by
/// tenant owners/admins, scoped to the caller's own tenant, audited with a DCB event.
/// </summary>
[TestFixture]
public class InstallationSettingsEndpointsTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherTenant = Guid.Parse("22222222-2222-2222-2222-222222222222");
    private const long InstallId = 4242;

    private GitHubInstallation _install = null!;
    private Mock<IInstallationRepository> _repo = null!;
    private List<DomainEvent> _events = null!;
    private Mock<IEventRepository> _eventRepo = null!;

    [SetUp]
    public void SetUp()
    {
        _install = new GitHubInstallation
        {
            Id = Guid.NewGuid(), InstallationId = InstallId, AccountLogin = "acme",
            AccountType = "Organization", TenantId = Tenant,
        };
        _repo = new Mock<IInstallationRepository>();
        _repo.Setup(r => r.GetByInstallationIdAsync(InstallId)).ReturnsAsync(() => _install);
        _repo.Setup(r => r.SetSettingsAsync(InstallId, It.IsAny<string>()))
            .Callback<long, string>((_, json) => _install.Settings = json)
            .ReturnsAsync(true);
        _repo.Setup(r => r.GetByRepoFullNameAsync("acme/app")).ReturnsAsync(() => _install);

        _events = new List<DomainEvent>();
        _eventRepo = new Mock<IEventRepository>();
        _eventRepo.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .Callback<DomainEvent>(_events.Add)
            .ReturnsAsync((DomainEvent e) => e);
    }

    private static ITenantContext Ctx(Guid? tenant)
    {
        var tc = new TenantContext();
        if (tenant is Guid g) tc.SetTenantId(g);
        return tc;
    }

    private static ClaimsPrincipal User() =>
        new(new ClaimsIdentity(new[] { new Claim(ClaimTypes.NameIdentifier, Guid.NewGuid().ToString()) }, "Test"));

    private Task<IResult> Put(InstallationSettingsRequest? body, Guid? tenant = null) =>
        InstallationSettingsEndpoints.Put(InstallId, body, _repo.Object, _eventRepo.Object, Ctx(tenant ?? Tenant), User());

    private static int StatusOf(IResult r) => r is IStatusCodeHttpResult s ? s.StatusCode ?? 0 : 0;

    private static InstallationSettingsResponse Body(IResult r) =>
        ((Ok<InstallationSettingsResponse>)r).Value!;

    [Test]
    public async Task Get_NewInstallation_ReturnsDefaults()
    {
        var result = await InstallationSettingsEndpoints.Get(InstallId, _repo.Object, Ctx(Tenant));

        var body = Body(result);
        body.DefaultBranch.Should().BeNull();
        body.AutoRun.Should().BeTrue();
        body.TriggerLabels.Should().BeEmpty();
        body.AccountLogin.Should().Be("acme");
    }

    [Test]
    public async Task Get_OtherTenantsInstallation_Is404()
    {
        var result = await InstallationSettingsEndpoints.Get(InstallId, _repo.Object, Ctx(OtherTenant));
        StatusOf(result).Should().Be(StatusCodes.Status404NotFound);
    }

    [Test]
    public async Task Get_NoTenant_Is404()
    {
        var result = await InstallationSettingsEndpoints.Get(InstallId, _repo.Object, Ctx(null));
        StatusOf(result).Should().Be(StatusCodes.Status404NotFound);
    }

    [Test]
    public async Task Put_SavesNormalizedSettings_AndEmitsEvent()
    {
        var result = await Put(new(" develop ", false, new[] { "tamma", " ", "Tamma", "ready-for-ai" }));

        var body = Body(result);
        body.DefaultBranch.Should().Be("develop");
        body.AutoRun.Should().BeFalse();
        body.TriggerLabels.Should().Equal("tamma", "ready-for-ai");

        var stored = InstallationSettings.Parse(_install.Settings);
        stored.DefaultBranch.Should().Be("develop");
        stored.AutoRun.Should().BeFalse();
        stored.TriggerLabels.Should().Equal("tamma", "ready-for-ai");

        _events.Should().ContainSingle();
        _events[0].Type.Should().Be(InstallationSettingsEndpoints.UpdatedEventType);
        _events[0].TenantId.Should().Be(Tenant);
        using var data = JsonDocument.Parse(_events[0].Data);
        data.RootElement.GetProperty("defaultBranch").GetString().Should().Be("develop");
    }

    [Test]
    public async Task Put_SameValuesTwice_EmitsOneEvent()
    {
        await Put(new("main", true, new[] { "tamma" }));
        await Put(new("main", true, new[] { "tamma" }));

        _events.Should().ContainSingle();
        _repo.Verify(r => r.SetSettingsAsync(InstallId, It.IsAny<string>()), Times.Once);
    }

    [Test]
    public async Task Put_OmittedAutoRun_KeepsCurrent()
    {
        _install.Settings = """{"autoRun":false}""";

        var result = await Put(new(null, null, null));

        Body(result).AutoRun.Should().BeFalse();
    }

    [TestCase("bad branch")]
    [TestCase("-x")]
    [TestCase("a..b")]
    [TestCase("feature/")]
    [TestCase("x.lock")]
    [TestCase(".hidden")]
    [TestCase("foo/.bar")]
    [TestCase("foo.lock/bar")]
    [TestCase("HEAD")]
    [TestCase("@")]
    public async Task Put_InvalidBranch_Is400(string branch)
    {
        var result = await Put(new(branch, true, null));

        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
        _events.Should().BeEmpty();
    }

    [TestCase("main")]
    [TestCase("release/2026.12")]
    [TestCase("feature/x-1_y")]
    public async Task Put_ValidBranch_IsSaved(string branch)
    {
        var result = await Put(new(branch, true, null));
        Body(result).DefaultBranch.Should().Be(branch);
    }

    [Test]
    public async Task List_ReturnsTheActiveTenantsInstallations()
    {
        _install.Settings = """{"defaultBranch":"develop"}""";
        _repo.Setup(r => r.ListByTenantAsync(Tenant)).ReturnsAsync(new List<GitHubInstallation> { _install });
        _repo.Setup(r => r.ListByTenantAsync(OtherTenant)).ReturnsAsync(new List<GitHubInstallation>());

        var mine = await InstallationSettingsEndpoints.List(_repo.Object, Ctx(Tenant));
        var theirs = await InstallationSettingsEndpoints.List(_repo.Object, Ctx(OtherTenant));

        JsonSerializer.Serialize(((IValueHttpResult)mine).Value).Should().Contain("develop");
        JsonSerializer.Serialize(((IValueHttpResult)theirs).Value).Should().NotContain("develop");
        StatusOf(await InstallationSettingsEndpoints.List(_repo.Object, Ctx(null))).Should().Be(404);
    }

    [Test]
    public async Task Put_TooLongLabel_Is400()
    {
        var result = await Put(new(null, true, new[] { new string('x', 51) }));
        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task Put_TooManyLabels_Is400()
    {
        var labels = Enumerable.Range(0, 21).Select(i => $"l{i}").ToArray();
        var result = await Put(new(null, true, labels));
        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task Put_OtherTenantsInstallation_Is404_AndChangesNothing()
    {
        var result = await Put(new("develop", true, null), OtherTenant);

        StatusOf(result).Should().Be(StatusCodes.Status404NotFound);
        _repo.Verify(r => r.SetSettingsAsync(It.IsAny<long>(), It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task Put_MissingBody_Is400()
    {
        var result = await Put(null);
        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task Engine_ReturnsTenantSettingsForRepo()
    {
        _install.Settings = """{"defaultBranch":"develop","autoRun":false,"triggerLabels":["go"]}""";

        var settings = await InstallationSettingsEndpoints.ResolveForRepoAsync(_repo.Object, Tenant, "acme/app");

        settings.DefaultBranch.Should().Be("develop");
        settings.AutoRun.Should().BeFalse();
        settings.TriggerLabels.Should().Equal("go");
    }

    [Test]
    public async Task Engine_OtherTenantOrUnknownRepo_GetsDefaults()
    {
        _install.Settings = """{"autoRun":false}""";

        (await InstallationSettingsEndpoints.ResolveForRepoAsync(_repo.Object, OtherTenant, "acme/app"))
            .Should().Be(InstallationSettings.Default);
        (await InstallationSettingsEndpoints.ResolveForRepoAsync(_repo.Object, Tenant, "acme/other"))
            .Should().Be(InstallationSettings.Default);
    }

    [Test]
    public void Parse_UnreadableJson_IsDefault()
    {
        InstallationSettings.Parse("not json").Should().Be(InstallationSettings.Default);
        InstallationSettings.Parse(null).Should().Be(InstallationSettings.Default);
    }

    [Test]
    public void Settings_WriteNeedsPlatformsManage_MemberDenied()
    {
        // The PUT route is gated by the PlatformsManage policy (Program.cs).
        Permissions.HasPermission("member", "platforms:manage").Should().BeFalse();
        Permissions.HasPermission("admin", "platforms:manage").Should().BeTrue();
        Permissions.HasPermission("owner", "platforms:manage").Should().BeTrue();
    }
}
