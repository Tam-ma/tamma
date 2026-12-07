using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Moq;
using NUnit.Framework;
using Tamma.Api.Dtos.Admin;
using Tamma.Api.Endpoints;
using Tamma.Api.Middleware;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Auth;

/// <summary>
/// Issue #438 — the self-service routes the tenant-facing dashboard uses:
/// <c>PATCH /api/auth/me</c> and <c>/api/v1/me/keys</c>. The owner and the
/// tenant come from the session, so the tests pin that a caller only ever
/// sees, mints in, and revokes their own keys in their active organization.
/// </summary>
[TestFixture]
public class AccountSelfServiceEndpointsTests
{
    private static readonly Guid UserId = Guid.NewGuid();
    private static readonly Guid TenantId = Guid.NewGuid();

    private Mock<IApiKeyRepository> _apiKeys = null!;
    private Mock<IUserRepository> _users = null!;
    private Mock<ITenantContext> _tenant = null!;

    [SetUp]
    public void SetUp()
    {
        _apiKeys = new Mock<IApiKeyRepository>(MockBehavior.Strict);
        _users = new Mock<IUserRepository>(MockBehavior.Strict);
        _tenant = new Mock<ITenantContext>();
        _tenant.SetupGet(t => t.TenantId).Returns(TenantId);
    }

    private static ClaimsPrincipal Caller(bool impersonating = false)
    {
        var claims = new List<Claim> { new(JwtRegisteredClaimNames.Sub, UserId.ToString()) };
        if (impersonating) claims.Add(new Claim(ImpersonationContextMiddleware.ImpersonationClaim, Guid.NewGuid().ToString()));
        return new ClaimsPrincipal(new ClaimsIdentity(claims, "test"));
    }

    private static int? Status(IResult r) => (r as IStatusCodeHttpResult)?.StatusCode;

    private static T Body<T>(IResult r) where T : class =>
        (T)r.GetType().GetProperty("Value")!.GetValue(r)!;

    private static ApiKey Key(Guid? owner = null, Guid? tenant = null, string scope = "user") => new()
    {
        Id = Guid.NewGuid(),
        Scope = scope,
        OwnerId = (owner ?? UserId).ToString(),
        TenantId = tenant ?? TenantId,
        KeyHash = "argon2id$x",
        KeyPrefix = "tamma_sk_us_abcd",
        Label = "ci",
        CreatedAt = DateTime.UtcNow,
    };

    // ── PATCH /api/auth/me ──

    [Test]
    public async Task UpdateMe_TrimsAndSavesDisplayName()
    {
        var user = new User { Id = UserId, Email = "a@b.dev", DisplayName = "Old" };
        _users.Setup(u => u.GetByIdAsync(UserId)).ReturnsAsync(user);
        _users.Setup(u => u.UpdateAsync(user)).ReturnsAsync(user);

        var result = await AccountEndpoints.UpdateMe(new UpdateMeRequest("  New Name  "), Caller(), _users.Object);

        Status(result).Should().Be(StatusCodes.Status200OK);
        user.DisplayName.Should().Be("New Name");
        _users.Verify(u => u.UpdateAsync(user), Times.Once);
    }

    [TestCase(null)]
    [TestCase("   ")]
    public async Task UpdateMe_MissingOrBlankName_Returns400(string? name)
    {
        var result = await AccountEndpoints.UpdateMe(new UpdateMeRequest(name), Caller(), _users.Object);
        Status(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task UpdateMe_TooLongName_Returns400()
    {
        var name = new string('x', AccountEndpoints.MaxDisplayNameLength + 1);
        var result = await AccountEndpoints.UpdateMe(new UpdateMeRequest(name), Caller(), _users.Object);
        Status(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task UpdateMe_Impersonating_Returns403()
    {
        var result = await AccountEndpoints.UpdateMe(new UpdateMeRequest("x"), Caller(impersonating: true), _users.Object);
        Status(result).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Test]
    public async Task UpdateMe_Anonymous_Returns401()
    {
        var result = await AccountEndpoints.UpdateMe(new UpdateMeRequest("x"), new ClaimsPrincipal(), _users.Object);
        Status(result).Should().Be(StatusCodes.Status401Unauthorized);
    }

    // ── tenant binding ──

    [TestCase("/api/v1/me/keys")]
    [TestCase("/api/v1/me/keys/00000000-0000-0000-0000-000000000001")]
    public void KeyRoutes_AreTenantBound_NotOnTheTenantFreeList(string path)
    {
        // The handlers read ITenantContext.TenantId, which TenantContextMiddleware
        // only sets (after a membership check) for paths NOT on its bypass list.
        // /api/auth/* IS on that list — keys mounted there would always see null.
        TenantContextMiddleware.IsTenantFreePath(path).Should().BeFalse();
    }

    // ── GET /api/v1/me/keys ──

    [Test]
    public async Task ListMyApiKeys_ReturnsOnlyOwnUserKeysInActiveTenant()
    {
        var mine = Key();
        var otherTenant = Key(tenant: Guid.NewGuid());
        var serviceScope = Key(scope: "service");
        _apiKeys.Setup(r => r.ListByOwnerAsync(UserId.ToString()))
            .ReturnsAsync([mine, otherTenant, serviceScope]);

        var result = await AccountEndpoints.ListMyApiKeys(Caller(), _tenant.Object, _apiKeys.Object);

        Status(result).Should().Be(StatusCodes.Status200OK);
        Body<UserApiKeyListResponse>(result).ApiKeys.Select(k => k.Id).Should().Equal(mine.Id);
    }

    [Test]
    public async Task ListMyApiKeys_NoActiveTenant_Returns400()
    {
        _tenant.SetupGet(t => t.TenantId).Returns((Guid?)null);
        var result = await AccountEndpoints.ListMyApiKeys(Caller(), _tenant.Object, _apiKeys.Object);
        Status(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    // ── POST /api/v1/me/keys ──

    [Test]
    public async Task CreateMyApiKey_MintsReadOnlyUserKey_ForCallerInActiveTenant()
    {
        ApiKey? saved = null;
        _apiKeys.Setup(r => r.CreateAsync(It.IsAny<ApiKey>()))
            .Callback<ApiKey>(k => saved = k)
            .ReturnsAsync((ApiKey k) => { k.Id = Guid.NewGuid(); k.CreatedAt = DateTime.UtcNow; return k; });

        var result = await AccountEndpoints.CreateMyApiKey(new CreateMyApiKeyRequest(" CI "), Caller(), _tenant.Object, _apiKeys.Object);

        Status(result).Should().Be(StatusCodes.Status201Created);
        saved.Should().NotBeNull();
        saved!.Scope.Should().Be("user");
        saved.OwnerId.Should().Be(UserId.ToString());
        saved.TenantId.Should().Be(TenantId);
        saved.Label.Should().Be("CI");
        saved.Permissions.Should().BeEquivalentTo(["dashboard:view", "workflows:view"]);
        var body = Body<CreateUserApiKeyResponse>(result);
        body.Key.Should().StartWith(body.Prefix);
    }

    [TestCase(null)]
    [TestCase("  ")]
    public async Task CreateMyApiKey_BlankLabel_Returns400(string? label)
    {
        var result = await AccountEndpoints.CreateMyApiKey(new CreateMyApiKeyRequest(label), Caller(), _tenant.Object, _apiKeys.Object);
        Status(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task CreateMyApiKey_Impersonating_Returns403()
    {
        var result = await AccountEndpoints.CreateMyApiKey(new CreateMyApiKeyRequest("ci"), Caller(impersonating: true), _tenant.Object, _apiKeys.Object);
        Status(result).Should().Be(StatusCodes.Status403Forbidden);
    }

    // ── DELETE /api/v1/me/keys/{keyId} ──

    [Test]
    public async Task RevokeMyApiKey_OwnKey_Revokes()
    {
        var key = Key();
        _apiKeys.Setup(r => r.GetByIdAsync(key.Id)).ReturnsAsync(key);
        _apiKeys.Setup(r => r.RevokeAsync(key.Id)).Returns(Task.CompletedTask);

        var result = await AccountEndpoints.RevokeMyApiKey(key.Id, Caller(), _tenant.Object, _apiKeys.Object);

        Status(result).Should().Be(StatusCodes.Status200OK);
        _apiKeys.Verify(r => r.RevokeAsync(key.Id), Times.Once);
    }

    [Test]
    public async Task RevokeMyApiKey_SomeoneElsesKey_Returns404_AndDoesNotRevoke()
    {
        var key = Key(owner: Guid.NewGuid());
        _apiKeys.Setup(r => r.GetByIdAsync(key.Id)).ReturnsAsync(key);

        var result = await AccountEndpoints.RevokeMyApiKey(key.Id, Caller(), _tenant.Object, _apiKeys.Object);

        Status(result).Should().Be(StatusCodes.Status404NotFound);
        _apiKeys.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Test]
    public async Task RevokeMyApiKey_OwnKeyInAnotherTenant_Returns404_AndDoesNotRevoke()
    {
        var key = Key(tenant: Guid.NewGuid());
        _apiKeys.Setup(r => r.GetByIdAsync(key.Id)).ReturnsAsync(key);

        var result = await AccountEndpoints.RevokeMyApiKey(key.Id, Caller(), _tenant.Object, _apiKeys.Object);

        Status(result).Should().Be(StatusCodes.Status404NotFound);
        _apiKeys.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Test]
    public async Task RevokeMyApiKey_UnknownKey_Returns404()
    {
        var keyId = Guid.NewGuid();
        _apiKeys.Setup(r => r.GetByIdAsync(keyId)).ReturnsAsync((ApiKey?)null);

        var result = await AccountEndpoints.RevokeMyApiKey(keyId, Caller(), _tenant.Object, _apiKeys.Object);

        Status(result).Should().Be(StatusCodes.Status404NotFound);
    }

    [Test]
    public async Task CreateMyApiKey_TooLongLabel_Returns400()
    {
        var label = new string('x', AccountEndpoints.MaxApiKeyLabelLength + 1);
        var result = await AccountEndpoints.CreateMyApiKey(new CreateMyApiKeyRequest(label), Caller(), _tenant.Object, _apiKeys.Object);
        Status(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task CreateMyApiKey_NoActiveTenant_Returns400()
    {
        _tenant.SetupGet(t => t.TenantId).Returns((Guid?)null);
        var result = await AccountEndpoints.CreateMyApiKey(new CreateMyApiKeyRequest("ci"), Caller(), _tenant.Object, _apiKeys.Object);
        Status(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task RevokeMyApiKey_Impersonating_Returns403()
    {
        var result = await AccountEndpoints.RevokeMyApiKey(Guid.NewGuid(), Caller(impersonating: true), _tenant.Object, _apiKeys.Object);
        Status(result).Should().Be(StatusCodes.Status403Forbidden);
    }

    [Test]
    public async Task RevokeMyApiKey_NoActiveTenant_Returns400()
    {
        _tenant.SetupGet(t => t.TenantId).Returns((Guid?)null);
        var result = await AccountEndpoints.RevokeMyApiKey(Guid.NewGuid(), Caller(), _tenant.Object, _apiKeys.Object);
        Status(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task RevokeMyApiKey_NonUserScopeKey_Returns404_AndDoesNotRevoke()
    {
        var key = Key(scope: "service");
        _apiKeys.Setup(r => r.GetByIdAsync(key.Id)).ReturnsAsync(key);

        var result = await AccountEndpoints.RevokeMyApiKey(key.Id, Caller(), _tenant.Object, _apiKeys.Object);

        Status(result).Should().Be(StatusCodes.Status404NotFound);
        _apiKeys.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
    }
}
