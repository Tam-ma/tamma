using System.Reflection;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Moq;
using NUnit.Framework;
using Tamma.Api.Dtos.Admin;
using Tamma.Api.Endpoints;
using Tamma.Data;
using Tamma.Data.Abstractions;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Auth;

/// <summary>
/// Pins the Story 16.2 response contract for the per-user API-key handlers
/// at <see cref="AdminEndpoints.CreateUserApiKey"/>,
/// <see cref="AdminEndpoints.ListUserApiKeys"/>, and
/// <see cref="AdminEndpoints.DeleteUserApiKey"/>.
///
/// The dashboard's <c>apiKeysApi</c> client at
/// <c>packages/dashboard/src/services/admin/admin-api-client.ts</c> reads
/// these specific shapes:
///   • GET  → <c>{ apiKeys: ApiKeyEntry[] }</c>
///   • POST → <c>{ id, key, prefix, label, createdAt }</c> (raw key once)
///   • DELETE → <c>{ ok: true }</c>
///
/// Earlier in this PR the GET handler returned a bare array with the wider
/// <c>ServiceKeyResponse</c> shape, which broke <c>MyApiKeysPage</c> at
/// runtime ("Cannot convert undefined or null to object" — the page tried
/// to read <c>data.keys</c> on what was actually <c>data[]</c>). These
/// tests fail loudly if anyone re-introduces that drift.
/// </summary>
[TestFixture]
public class UserApiKeysEndpointsTests
{
    private Mock<IApiKeyRepository> _apiKeyRepo = null!;
    private Mock<ITenantContext> _tenantContext = null!;
    private Mock<ITenantMembershipRepository> _membershipRepo = null!;
    private Mock<IAuthorizationService> _authorization = null!;
    private ClaimsPrincipal _principal = null!;
    private Guid _callerId;
    private Guid _tenantId;

    [SetUp]
    public void SetUp()
    {
        _tenantId = Guid.NewGuid();
        _callerId = Guid.NewGuid();
        _principal = new ClaimsPrincipal(new ClaimsIdentity(
            new[] { new Claim(ClaimTypes.NameIdentifier, _callerId.ToString()) }, "Test"));
        _apiKeyRepo = new Mock<IApiKeyRepository>(MockBehavior.Strict);
        _tenantContext = new Mock<ITenantContext>(MockBehavior.Loose);
        _tenantContext.SetupGet(t => t.TenantId).Returns(_tenantId);
        // Default: every target user is a member of the caller's tenant.
        _membershipRepo = new Mock<ITenantMembershipRepository>(MockBehavior.Loose);
        _membershipRepo.Setup(m => m.GetRoleAsync(_tenantId, It.IsAny<Guid>())).ReturnsAsync("member");
        _authorization = new Mock<IAuthorizationService>();
        SetPlatformOwner(false);
    }

    private void SetPlatformOwner(bool isPlatformOwner) =>
        _authorization
            .Setup(a => a.AuthorizeAsync(It.IsAny<ClaimsPrincipal>(), It.IsAny<object?>(), "PlatformOwnerAccess"))
            .ReturnsAsync(isPlatformOwner ? AuthorizationResult.Success() : AuthorizationResult.Failed());

    private void SetNotMember(Guid userId) =>
        _membershipRepo.Setup(m => m.GetRoleAsync(_tenantId, userId)).ReturnsAsync((string?)null);

    private Task<IResult> List(Guid id) => AdminEndpoints.ListUserApiKeys(
        id, _apiKeyRepo.Object, _tenantContext.Object, _membershipRepo.Object, _principal, _authorization.Object);

    private Task<IResult> Create(Guid id, string label = "dev box") => AdminEndpoints.CreateUserApiKey(
        id, new CreateUserApiKeyRequest(label), _apiKeyRepo.Object, _tenantContext.Object,
        _membershipRepo.Object, _principal, _authorization.Object);

    private Task<IResult> Delete(Guid id, Guid keyId) => AdminEndpoints.DeleteUserApiKey(
        id, keyId, _apiKeyRepo.Object, _tenantContext.Object, _membershipRepo.Object, _principal, _authorization.Object);

    private static T Unwrap<T>(IResult result) where T : class
    {
        var valueProp = result.GetType()
            .GetProperty("Value", BindingFlags.Instance | BindingFlags.Public);
        return valueProp!.GetValue(result) as T
            ?? throw new InvalidOperationException("Missing response body");
    }

    [Test]
    public async Task ListUserApiKeys_ReturnsApiKeysWrapper_WithEntryShape()
    {
        var userId = Guid.NewGuid();
        var keyId = Guid.NewGuid();
        var createdAt = DateTime.UtcNow.AddDays(-1);
        _apiKeyRepo.Setup(r => r.ListByOwnerAsync(userId.ToString()))
            .ReturnsAsync(new List<ApiKey>
            {
                new()
                {
                    Id = keyId,
                    Scope = "user",
                    OwnerId = userId.ToString(),
                    KeyHash = "argon2id$abc",
                    KeyPrefix = "tamma_sk_us_abcd1234",
                    Label = "ci pipeline",
                    Permissions = ["dashboard:view"],
                    CreatedAt = createdAt,
                    LastUsedAt = null,
                    RevokedAt = null,
                    TenantId = _tenantId,
                },
            });

        var result = await List(userId);

        result.Should().BeOfType<Ok<UserApiKeyListResponse>>(
            "the dashboard apiKeysApi client unwraps r.apiKeys");
        var body = Unwrap<UserApiKeyListResponse>(result);
        body.ApiKeys.Should().HaveCount(1);
        var entry = body.ApiKeys[0];
        entry.Id.Should().Be(keyId);
        entry.KeyPrefix.Should().Be("tamma_sk_us_abcd1234");
        entry.Label.Should().Be("ci pipeline");
        entry.UserId.Should().Be(userId.ToString());
        entry.LastUsedAt.Should().BeNull();
        entry.CreatedAt.Should().Be(createdAt);
        entry.RevokedAt.Should().BeNull();
    }

    [Test]
    public async Task CreateUserApiKey_ReturnsCreatedResponse_WithRawKeyOnce()
    {
        var userId = _callerId;
        var assignedId = Guid.NewGuid();
        ApiKey? captured = null;
        _apiKeyRepo.Setup(r => r.CreateAsync(It.IsAny<ApiKey>()))
            .Callback<ApiKey>(k => captured = k)
            .ReturnsAsync((ApiKey k) =>
            {
                k.Id = assignedId;
                k.CreatedAt = DateTime.UtcNow;
                return k;
            });

        var result = await Create(userId);

        result.Should().BeOfType<Created<CreateUserApiKeyResponse>>();
        var body = Unwrap<CreateUserApiKeyResponse>(result);
        body.Id.Should().Be(assignedId);
        body.Label.Should().Be("dev box");
        body.Key.Should().NotBeNullOrEmpty(
            "the raw key is returned ONCE so the dashboard can show it to the user");
        body.Prefix.Should().NotBeNullOrEmpty();
        // The repository never sees the raw key — only the hash. This is a
        // critical invariant: a leaked key column would defeat the whole
        // scheme.
        captured!.KeyHash.Should().NotContain(body.Key);
    }

    [Test]
    public async Task DeleteUserApiKey_ReturnsOkTrue()
    {
        var userId = Guid.NewGuid();
        var keyId = Guid.NewGuid();
        _apiKeyRepo.Setup(r => r.GetByIdAsync(keyId))
            .ReturnsAsync(new ApiKey { Id = keyId, Scope = "user", OwnerId = userId.ToString(), KeyHash = "h", KeyPrefix = "p", TenantId = _tenantId });
        _apiKeyRepo.Setup(r => r.RevokeAsync(keyId)).Returns(Task.CompletedTask);

        var result = await Delete(userId, keyId);

        // The handler returns Results.Ok(new { ok = true }) — an anonymous
        // type, so we introspect via reflection rather than assert a typed
        // shape. The dashboard client reads exactly { ok: true }.
        var valueProp = result.GetType().GetProperty("Value", BindingFlags.Instance | BindingFlags.Public);
        valueProp.Should().NotBeNull("the result must be an Ok-with-value, not bare Ok or 204");
        var raw = valueProp!.GetValue(result)!;
        var okProp = raw.GetType().GetProperty("ok");
        okProp.Should().NotBeNull("response must include an `ok` field");
        okProp!.GetValue(raw).Should().Be(true);

        _apiKeyRepo.Verify(r => r.RevokeAsync(keyId), Times.Once);
    }

    [Test]
    public async Task DeleteUserApiKey_KeyOwnedBySomeoneElse_Returns404_AndDoesNotRevoke()
    {
        var pathUserId = Guid.NewGuid();
        var keyId = Guid.NewGuid();
        _apiKeyRepo.Setup(r => r.GetByIdAsync(keyId))
            .ReturnsAsync(new ApiKey { Id = keyId, Scope = "user", OwnerId = Guid.NewGuid().ToString(), KeyHash = "h", KeyPrefix = "p", TenantId = _tenantId });

        var result = await Delete(pathUserId, keyId);

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _apiKeyRepo.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Test]
    public async Task DeleteUserApiKey_NonUserScopeKey_Returns404_AndDoesNotRevoke()
    {
        var userId = Guid.NewGuid();
        var keyId = Guid.NewGuid();
        _apiKeyRepo.Setup(r => r.GetByIdAsync(keyId))
            .ReturnsAsync(new ApiKey { Id = keyId, Scope = "service", OwnerId = userId.ToString(), KeyHash = "h", KeyPrefix = "p", TenantId = _tenantId });

        var result = await Delete(userId, keyId);

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _apiKeyRepo.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
    }

    // ── Tenant scope: a tenant admin may only act on members of their tenant ──

    private static ApiKey UserKey(Guid owner, Guid? tenantId) => new()
    {
        Id = Guid.NewGuid(), Scope = "user", OwnerId = owner.ToString(),
        KeyHash = "h", KeyPrefix = "p", TenantId = tenantId,
    };

    [Test]
    public async Task ListUserApiKeys_UserInAnotherTenant_Returns404()
    {
        var userId = Guid.NewGuid();
        SetNotMember(userId);

        var result = await List(userId);

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _apiKeyRepo.Verify(r => r.ListByOwnerAsync(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task ListUserApiKeys_SameTenant_ShowsOnlyUserKeysUsableInThisTenant()
    {
        var userId = Guid.NewGuid();
        var mine = UserKey(userId, _tenantId);
        var tenantless = UserKey(userId, null);
        var nonUser = UserKey(userId, _tenantId);
        nonUser.Scope = "tenant";
        _apiKeyRepo.Setup(r => r.ListByOwnerAsync(userId.ToString()))
            .ReturnsAsync(new List<ApiKey> { mine, tenantless, nonUser, UserKey(userId, Guid.NewGuid()) });

        var body = Unwrap<UserApiKeyListResponse>(await List(userId));

        body.ApiKeys.Select(k => k.Id).Should().Equal(mine.Id, tenantless.Id);
    }

    [Test]
    public async Task ListUserApiKeys_PlatformOwner_SeesAnyUsersKeys()
    {
        var userId = Guid.NewGuid();
        SetNotMember(userId);
        SetPlatformOwner(true);
        _apiKeyRepo.Setup(r => r.ListByOwnerAsync(userId.ToString()))
            .ReturnsAsync(new List<ApiKey> { UserKey(userId, Guid.NewGuid()), UserKey(userId, Guid.NewGuid()) });

        var body = Unwrap<UserApiKeyListResponse>(await List(userId));

        body.ApiKeys.Should().HaveCount(2);
    }

    [Test]
    public async Task ListUserApiKeys_NoTenantContext_Returns404()
    {
        _tenantContext.SetupGet(t => t.TenantId).Returns((Guid?)null);

        var result = await List(Guid.NewGuid());

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
    }

    [Test]
    public async Task CreateUserApiKey_UserInAnotherTenant_Returns404_AndMintsNothing()
    {
        var userId = Guid.NewGuid();
        SetNotMember(userId);

        var result = await Create(userId);

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _apiKeyRepo.Verify(r => r.CreateAsync(It.IsAny<ApiKey>()), Times.Never);
    }

    [Test]
    public async Task CreateUserApiKey_PlatformOwner_CanMintForAnyUser()
    {
        var userId = Guid.NewGuid();
        SetNotMember(userId);
        SetPlatformOwner(true);
        _apiKeyRepo.Setup(r => r.CreateAsync(It.IsAny<ApiKey>()))
            .ReturnsAsync((ApiKey k) => { k.Id = Guid.NewGuid(); k.CreatedAt = DateTime.UtcNow; return k; });

        var result = await Create(userId);

        result.Should().BeOfType<Created<CreateUserApiKeyResponse>>();
    }

    [Test]
    public async Task CreateUserApiKey_ForAnotherMemberOfSameTenant_Returns403_AndMintsNothing()
    {
        // A key acts as its owner, so an admin minting one for the tenant
        // owner would become the owner.
        var result = await Create(Guid.NewGuid());

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status403Forbidden);
        _apiKeyRepo.Verify(r => r.CreateAsync(It.IsAny<ApiKey>()), Times.Never);
    }

    [Test]
    public async Task DeleteUserApiKey_TenantlessKey_SameTenantMember_IsRevoked()
    {
        var userId = Guid.NewGuid();
        var key = UserKey(userId, null);
        _apiKeyRepo.Setup(r => r.GetByIdAsync(key.Id)).ReturnsAsync(key);
        _apiKeyRepo.Setup(r => r.RevokeAsync(key.Id)).Returns(Task.CompletedTask);

        await Delete(userId, key.Id);

        _apiKeyRepo.Verify(r => r.RevokeAsync(key.Id), Times.Once);
    }

    [Test]
    public async Task DeleteUserApiKey_UserInAnotherTenant_Returns404_AndDoesNotRevoke()
    {
        var userId = Guid.NewGuid();
        SetNotMember(userId);

        var result = await Delete(userId, Guid.NewGuid());

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _apiKeyRepo.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Test]
    public async Task DeleteUserApiKey_KeyMintedInAnotherTenant_Returns404_AndDoesNotRevoke()
    {
        var userId = Guid.NewGuid();
        var key = UserKey(userId, Guid.NewGuid());
        _apiKeyRepo.Setup(r => r.GetByIdAsync(key.Id)).ReturnsAsync(key);

        var result = await Delete(userId, key.Id);

        ((IStatusCodeHttpResult)result).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        _apiKeyRepo.Verify(r => r.RevokeAsync(It.IsAny<Guid>()), Times.Never);
    }

    [Test]
    public async Task DeleteUserApiKey_PlatformOwner_CanRevokeKeyInAnyTenant()
    {
        var userId = Guid.NewGuid();
        SetNotMember(userId);
        SetPlatformOwner(true);
        var key = UserKey(userId, Guid.NewGuid());
        _apiKeyRepo.Setup(r => r.GetByIdAsync(key.Id)).ReturnsAsync(key);
        _apiKeyRepo.Setup(r => r.RevokeAsync(key.Id)).Returns(Task.CompletedTask);

        await Delete(userId, key.Id);

        _apiKeyRepo.Verify(r => r.RevokeAsync(key.Id), Times.Once);
    }
}
