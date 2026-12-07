using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Dtos.Auth;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Audit;
using Tamma.Api.Services.Auth;
using Tamma.Api.Services.Email;
using Tamma.Api.Services.RateLimit;
using Tamma.Core.Audit;
using Tamma.Core.Identity;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Auth;

/// <summary>
/// Pins the account-verification hardening: a verification link never leaves
/// behind a password the verifier did not set; the first-user platform-admin
/// claim waits for a verified email; a deactivated account is refused on every
/// path that mints or accepts a credential; password reset does nothing useful
/// for a never-verified account and says nothing about whether one exists;
/// and every entry point treats a padded or mixed-case address as the same
/// account. Runs on the in-memory provider with real repositories, so it needs
/// no shared host.
/// </summary>
[TestFixture]
public class AuthVerificationHardeningTests
{
    private const string Password = "Sup3rSecure!pw";
    private const string OtherPassword = "An0ther-Secure!pw";
    private const string JwtSecret = "test-secret-at-least-32-characters-long-x";

    private ControlPlaneDbContext _db = null!;
    private UserRepository _users = null!;
    private PasswordResetRepository _resets = null!;
    private RefreshTokenRepository _refreshTokens = null!;
    private FakePasswordService _passwords = null!;
    private RecordingEmailService _email = null!;
    private CapturingEmitter _emitter = null!;
    private Mock<IPlatformBootstrapRepository> _bootstrap = null!;
    private Mock<ITenantMembershipRepository> _memberships = null!;
    private IConfiguration _config = null!;
    private ILoggerFactory _loggers = null!;
    private IRateLimitService _rateLimit = null!;
    private ServiceProvider _services = null!;

    [SetUp]
    public void SetUp()
    {
        var options = new DbContextOptionsBuilder<ControlPlaneDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString())
            .ConfigureWarnings(w => w.Ignore(
                Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;
        _db = new ControlPlaneDbContext(options);
        _users = new UserRepository(_db);
        _resets = new PasswordResetRepository(_db);
        _refreshTokens = new RefreshTokenRepository(_db);
        _passwords = new FakePasswordService();
        _email = new RecordingEmailService();
        _emitter = new CapturingEmitter();
        _bootstrap = new Mock<IPlatformBootstrapRepository>();
        _bootstrap.Setup(r => r.TryClaimAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(false);
        _memberships = new Mock<ITenantMembershipRepository>();
        _memberships.Setup(m => m.GetUserTenantsAsync(It.IsAny<Guid>()))
            .ReturnsAsync(new List<TenantMembership>());
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Jwt:Secret"] = JwtSecret,
                ["Jwt:Issuer"] = "tamma",
                ["Jwt:Audience"] = "tamma-api",
                ["Dashboard:Url"] = "https://dash.test.tamma.dev",
            })
            .Build();
        _loggers = NullLoggerFactory.Instance;
        _rateLimit = new InMemoryRateLimitService();
        _services = new ServiceCollection()
            .AddLogging()
            .AddSingleton<ISensitiveActionEmitter>(_emitter)
            .BuildServiceProvider();
    }

    [TearDown]
    public void TearDown()
    {
        _services.Dispose();
        _db.Dispose();
    }

    // ── 1. Verification never confirms a password the verifier did not set ──

    [Test]
    public async Task Verify_InTheBrowserThatRegistered_KeepsThePassword()
    {
        var (user, token, binding) = await RegisterAsync("alice@example.com");
        _email.Sent.Clear();

        var (status, body) = await VerifyAsync(token, binding);

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("passwordResetRequired").GetBoolean().Should().BeFalse();
        var after = await ReloadAsync(user.Id);
        after.EmailVerified.Should().BeTrue();
        after.PasswordHash.Should().Be(_passwords.HashPassword(Password));
        after.EmailVerificationTokenHash.Should().BeNull();
        _email.Sent.Should().BeEmpty("nothing more to do for a normal sign-up");
        _emitter.Single(SensitiveActionCatalog.EmailVerified).Tags["outcome"].Should().Be("password_kept");
        (await LoginStatusAsync("alice@example.com", Password)).Should().Be(StatusCodes.Status200OK);
    }

    [Test]
    public async Task Verify_FromAnyOtherBrowser_DiscardsTheRegistrationPassword()
    {
        // Someone registered this address and chose the password. The email
        // owner opens the link in their own browser: no registration cookie.
        var (user, token, _) = await RegisterAsync("victim@example.com", displayName: "Not Me");
        await _refreshTokens.CreateAsync(user.Id, "stale-session", DateTime.UtcNow.AddDays(1));
        await _resets.CreateAsync(user.Id, "stale-reset", DateTime.UtcNow.AddHours(1));
        _email.Sent.Clear();

        var (status, body) = await VerifyAsync(token, binding: null);

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("passwordResetRequired").GetBoolean().Should().BeTrue();

        var after = await ReloadAsync(user.Id);
        after.EmailVerified.Should().BeTrue();
        after.PasswordHash.Should().BeNull("the verifier did not set this password");
        after.DisplayName.Should().BeNull("the display name was chosen by whoever registered");
        (await _db.RefreshTokens.SingleAsync(t => t.TokenHash == "stale-session")).RevokedAt.Should().NotBeNull();
        (await _db.PasswordResetTokens.SingleAsync(t => t.TokenHash == "stale-reset")).ConsumedAt.Should().NotBeNull();

        // The owner gets a link to choose their own password.
        var mail = _email.Sent.Should().ContainSingle().Subject;
        mail.To.Should().Be("victim@example.com");
        mail.Template.Should().Be("password-reset");
        mail.Html.Should().Contain("/reset-password?token=");

        _emitter.Single(SensitiveActionCatalog.EmailVerified).Tags["outcome"].Should().Be("password_discarded");

        // The password chosen at registration no longer signs in.
        (await LoginStatusAsync("victim@example.com", Password)).Should().Be(StatusCodes.Status401Unauthorized);

        // The owner sets their own and signs in with it.
        var resetToken = ExtractToken(mail.Html, "reset-password");
        (await ConfirmResetAsync(resetToken, OtherPassword)).Should().Be(StatusCodes.Status200OK);
        (await LoginStatusAsync("victim@example.com", OtherPassword)).Should().Be(StatusCodes.Status200OK);
        (await LoginStatusAsync("victim@example.com", Password)).Should().Be(StatusCodes.Status401Unauthorized);

        _emitter.ShouldCarryNoSecrets(token, Hash(token), resetToken, Hash(resetToken), Password, OtherPassword);
        JsonSerializer.Serialize(_emitter.Actions.Where(a => a.Type != SensitiveActionCatalog.LoginFailure
                && a.Type != SensitiveActionCatalog.LoginSuccess))
            .Should().NotContain("victim@example.com", "the new events carry ids and outcomes only");
    }

    [Test]
    public async Task Verify_WithAnotherAccountsBinding_DiscardsThePassword()
    {
        var (_, _, otherBinding) = await RegisterAsync("mallory@example.com");
        var (user, token, _) = await RegisterAsync("victim@example.com");

        var (status, body) = await VerifyAsync(token, otherBinding);

        status.Should().Be(StatusCodes.Status200OK);
        body.GetProperty("passwordResetRequired").GetBoolean().Should().BeTrue();
        (await ReloadAsync(user.Id)).PasswordHash.Should().BeNull();
    }

    [Test]
    public async Task Verify_WithoutASigningSecret_FailsClosed_AndDiscardsThePassword()
    {
        var (user, token, binding) = await RegisterAsync("alice@example.com");
        _config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Dashboard:Url"] = "https://dash.test.tamma.dev" })
            .Build();

        var (status, _) = await VerifyAsync(token, binding);

        status.Should().Be(StatusCodes.Status200OK);
        (await ReloadAsync(user.Id)).PasswordHash.Should().BeNull(
            "a binding that cannot be checked is treated as absent");
    }

    [Test]
    public async Task Verify_IsRefusedForADeactivatedAccount()
    {
        var (user, token, binding) = await RegisterAsync("alice@example.com");
        await DeactivateAsync(user.Id);

        var (status, _) = await VerifyAsync(token, binding);

        status.Should().Be(StatusCodes.Status400BadRequest);
        (await ReloadAsync(user.Id)).EmailVerified.Should().BeFalse();
        _emitter.Single(SensitiveActionCatalog.EmailVerificationRefused)
            .Tags["reason"].Should().Be("account_deactivated");
        _bootstrap.Verify(r => r.TryClaimAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Verify_LinkCannotBeUsedTwice()
    {
        var (_, token, binding) = await RegisterAsync("alice@example.com");
        (await VerifyAsync(token, binding)).Status.Should().Be(StatusCodes.Status200OK);

        (await VerifyAsync(token, binding)).Status.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public void RegistrationBinding_IsTiedToTheAccountAndItsCurrentPassword()
    {
        var id = Guid.NewGuid();
        var binding = RegistrationBinding.Compute(_config, id, "hash-1");

        binding.Should().NotBeNullOrEmpty();
        binding.Should().NotContain("hash-1");
        RegistrationBinding.Matches(_config, id, "hash-1", binding).Should().BeTrue();
        RegistrationBinding.Matches(_config, id, "hash-2", binding).Should().BeFalse("the password changed");
        RegistrationBinding.Matches(_config, Guid.NewGuid(), "hash-1", binding).Should().BeFalse();
        RegistrationBinding.Matches(_config, id, null, binding).Should().BeFalse();
        RegistrationBinding.Matches(_config, id, "hash-1", null).Should().BeFalse();
        RegistrationBinding.Matches(_config, id, "hash-1", "").Should().BeFalse();

        var options = RegistrationBinding.BuildCookieOptions(_config, TimeSpan.FromHours(24));
        options.HttpOnly.Should().BeTrue();
        options.Secure.Should().BeTrue();
        options.Domain.Should().BeNull("host-only when no cookie domain is configured");
        options.Path.Should().Be("/api/v1/auth");

        // The dashboard is served on more than one host; with the session
        // cookie's domain configured, the binding follows it so the link
        // still finds the cookie.
        var shared = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Cookie:Domain"] = ".tamma.dev" })
            .Build();
        RegistrationBinding.BuildCookieOptions(shared, TimeSpan.FromHours(24)).Domain.Should().Be(".tamma.dev");
        RegistrationBinding.BuildDeleteOptions(shared).Domain.Should().Be(".tamma.dev");
    }

    // ── 2. The platform-admin bootstrap claim waits for a verified email ────

    [Test]
    public async Task Register_NeverRunsTheBootstrapClaim()
    {
        _bootstrap.Setup(r => r.TryClaimAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var (user, _, _) = await RegisterAsync("first@example.com");

        _bootstrap.Verify(r => r.TryClaimAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        (await ReloadAsync(user.Id)).PlatformRole.Should().Be("user");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Verify_RunsTheBootstrapClaim_OnceTheEmailIsProven(bool sameBrowser)
    {
        var (user, token, binding) = await RegisterAsync("first@example.com");
        _bootstrap.Setup(r => r.TryClaimAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        (await VerifyAsync(token, sameBrowser ? binding : null)).Status.Should().Be(StatusCodes.Status200OK);

        (await ReloadAsync(user.Id)).PlatformRole.Should().Be("platform_admin");
        _emitter.Single(SensitiveActionCatalog.BootstrapAdminClaimed)
            .ActorUserId.Should().Be(user.Id);
    }

    [Test]
    public async Task Verify_RefusedLink_DoesNotRunTheBootstrapClaim()
    {
        await RegisterAsync("first@example.com");

        (await VerifyAsync("not-a-real-token", null)).Status.Should().Be(StatusCodes.Status400BadRequest);

        _bootstrap.Verify(r => r.TryClaimAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        _emitter.Single(SensitiveActionCatalog.EmailVerificationRefused)
            .Tags["reason"].Should().Be("unknown_token");
    }

    // ── 3. A deactivated account is refused wherever a credential is used ───

    [Test]
    public async Task Refresh_IsRefusedForADeactivatedAccount_AndItsTokensAreRevoked()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        var raw = "refresh-" + Guid.NewGuid().ToString("N");
        await _refreshTokens.CreateAsync(user.Id, Hash(raw), DateTime.UtcNow.AddDays(7));
        await _refreshTokens.CreateAsync(user.Id, "other-device", DateTime.UtcNow.AddDays(7));
        await DeactivateAsync(user.Id);

        var ctx = NewContext();
        var result = await AuthEndpoints.Refresh(
            new RefreshRequest(raw), _refreshTokens, new JwtService(_config), _users,
            _memberships.Object, _config, _loggers, ctx);
        await result.ExecuteAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        ctx.Response.Headers.SetCookie.ToString().Should().NotContain("tamma_session");
        (await _db.RefreshTokens.Where(t => t.UserId == user.Id).ToListAsync())
            .Should().OnlyContain(t => t.RevokedAt != null);
        (await _db.RefreshTokens.CountAsync(t => t.UserId == user.Id)).Should().Be(2, "no new token was minted");
        var refused = _emitter.Single(SensitiveActionCatalog.CredentialRefused);
        refused.Tags["path"].Should().Be("refresh");
        refused.Tags["reason"].Should().Be("account_deactivated");
        _emitter.Actions.Should().NotContain(a => a.Type == SensitiveActionCatalog.TokenRefreshed);
        _emitter.ShouldCarryNoSecrets(raw, Hash(raw));
    }

    [Test]
    public async Task Refresh_IsRefusedForASoftDeletedAccount_WithTheGenericAnswer()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        var raw = "refresh-" + Guid.NewGuid().ToString("N");
        await _refreshTokens.CreateAsync(user.Id, Hash(raw), DateTime.UtcNow.AddDays(7));
        await _users.SoftDeleteAsync(user.Id);
        _db.ChangeTracker.Clear();

        var ctx = NewContext();
        var result = await AuthEndpoints.Refresh(
            new RefreshRequest(raw), _refreshTokens, new JwtService(_config), _users,
            _memberships.Object, _config, _loggers, ctx);
        await result.ExecuteAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        ctx.Response.Body.Position = 0;
        (await new StreamReader(ctx.Response.Body).ReadToEndAsync())
            .Should().Contain("Invalid refresh token", "same answer as an unknown token");
        ctx.Response.Headers.SetCookie.ToString().Should().NotContain("tamma_session");
        _emitter.Actions.Should().NotContain(a => a.Type == SensitiveActionCatalog.TokenRefreshed);
    }

    [Test]
    public async Task AccessToken_IsRefused_WhenNoGateIsRegistered()
    {
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().BuildServiceProvider() };
        var context = new TokenValidatedContext(
            http,
            new AuthenticationScheme(JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler)),
            new JwtBearerOptions())
        {
            Principal = PrincipalFor(Guid.NewGuid()),
        };

        await AccountStatusJwtEvents.OnTokenValidated(context);

        context.Result!.Succeeded.Should().BeFalse("a missing check is not a pass");
    }

    [Test]
    public async Task ResetAndResend_OverTheRateLimit_AnswerExactlyAsUsual()
    {
        await SeedVerifiedAsync("verified@example.com");
        var normal = await RequestResetRawAsync("nobody@example.com");
        for (var i = 0; i < 6; i++) await RequestResetRawAsync("verified@example.com");
        _email.Sent.Clear();

        var limited = await RequestResetRawAsync("verified@example.com");

        limited.Should().Be(normal, "an over-limit answer must not single out addresses that have an account");
        _email.Sent.Should().BeEmpty("over the limit nothing is sent");

        await RegisterAsync("unverified@example.com");
        for (var i = 0; i < 6; i++) await ResendStatusAsync("unverified@example.com");
        _email.Sent.Clear();
        (await ResendStatusAsync("unverified@example.com")).Should().Be(StatusCodes.Status200OK);
        _email.Sent.Should().BeEmpty();
    }

    [Test]
    public async Task HubCall_IsRefusedForADeactivatedAccount_AndTheConnectionIsDropped()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var filter = new AccountStatusHubFilter(GateOver(cache), new LiveConnectionRegistry());
        var caller = new Mock<Microsoft.AspNetCore.SignalR.HubCallerContext>();
        caller.SetupGet(c => c.User).Returns(PrincipalFor(user.Id));
        caller.SetupGet(c => c.Features).Returns(new Microsoft.AspNetCore.Http.Features.FeatureCollection());
        var hub = new Mock<Microsoft.AspNetCore.SignalR.Hub>().Object;
        var invocation = new Microsoft.AspNetCore.SignalR.HubInvocationContext(
            caller.Object, _services, hub,
            typeof(object).GetMethod(nameof(ToString))!, Array.Empty<object?>());
        var ran = 0;
        ValueTask<object?> Next(Microsoft.AspNetCore.SignalR.HubInvocationContext _) { ran++; return new((object?)null); }

        await filter.InvokeMethodAsync(invocation, Next);
        ran.Should().Be(1, "an active account's call goes through");

        await DeactivateAsync(user.Id);
        using var freshCache = new MemoryCache(new MemoryCacheOptions());
        var act = async () => await new AccountStatusHubFilter(GateOver(freshCache), new LiveConnectionRegistry()).InvokeMethodAsync(invocation, Next);

        await act.Should().ThrowAsync<Microsoft.AspNetCore.SignalR.HubException>();
        ran.Should().Be(1, "the hub method did not run");
        caller.Verify(c => c.Abort(), Times.Once);
    }

    [Test]
    public async Task SwitchOrg_IsRefusedForADeactivatedAccount()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        await _refreshTokens.CreateAsync(user.Id, "existing", DateTime.UtcNow.AddDays(7));
        await DeactivateAsync(user.Id);
        var tenantId = Guid.NewGuid();
        _memberships.Setup(m => m.GetRoleAsync(tenantId, user.Id)).ReturnsAsync("member");
        var cookies = new Mock<ISessionCookieWriter>(MockBehavior.Strict);
        var publisher = new Mock<Tamma.Data.Abstractions.IPlatformEventPublisher>(MockBehavior.Strict);

        var ctx = NewContext();
        var result = await AuthEndpoints.SwitchOrg(
            new SwitchOrgRequest(tenantId), _users, _memberships.Object, new JwtService(_config),
            _refreshTokens, cookies.Object, publisher.Object, _db, PrincipalFor(user.Id), ctx);
        await result.ExecuteAsync(ctx);

        ctx.Response.StatusCode.Should().Be(StatusCodes.Status401Unauthorized);
        (await _db.RefreshTokens.Where(t => t.UserId == user.Id).ToListAsync())
            .Should().ContainSingle().Which.RevokedAt.Should().NotBeNull();
        _emitter.Single(SensitiveActionCatalog.CredentialRefused).Tags["path"].Should().Be("switch_org");
    }

    [Test]
    public async Task AccessToken_IsRefusedForADeactivatedAccount()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var gate = GateOver(cache);

        (await ValidateTokenAsync(gate, user.Id.ToString())).Result.Should().BeNull("an active account passes");

        await DeactivateAsync(user.Id);
        using var freshCache = new MemoryCache(new MemoryCacheOptions());
        var context = await ValidateTokenAsync(GateOver(freshCache), user.Id.ToString());

        context.Result.Should().NotBeNull();
        context.Result!.Succeeded.Should().BeFalse();
        context.Result.Failure.Should().NotBeNull();
        var refused = _emitter.Single(SensitiveActionCatalog.CredentialRefused);
        refused.Tags["path"].Should().Be("session");
        refused.Tags["userId"].Should().Be(user.Id.ToString("D"));
    }

    [Test]
    public async Task AccessToken_IsRefusedForASoftDeletedAccount()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        await _users.SoftDeleteAsync(user.Id);
        using var cache = new MemoryCache(new MemoryCacheOptions());

        var context = await ValidateTokenAsync(GateOver(cache), user.Id.ToString());

        context.Result!.Succeeded.Should().BeFalse();
    }

    [Test]
    public async Task AccessToken_IsRefused_WhenTheAccountCannotBeChecked()
    {
        var gate = new Mock<IAccountStatusGate>();
        gate.Setup(g => g.CheckAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("database unavailable"));

        var context = await ValidateTokenAsync(gate.Object, Guid.NewGuid().ToString());

        context.Result!.Succeeded.Should().BeFalse("no answer is not a yes");
    }

    [Test]
    public async Task AccessToken_AuditsARefusalOncePerCheck_NotOncePerRequest()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        await DeactivateAsync(user.Id);
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var gate = GateOver(cache);

        (await ValidateTokenAsync(gate, user.Id.ToString())).Result!.Succeeded.Should().BeFalse();
        (await ValidateTokenAsync(gate, user.Id.ToString())).Result!.Succeeded.Should().BeFalse();
        (await ValidateTokenAsync(gate, user.Id.ToString())).Result!.Succeeded.Should().BeFalse();

        _emitter.Actions.Count(a => a.Type == SensitiveActionCatalog.CredentialRefused).Should().Be(1);
    }

    [Test]
    public async Task AccessToken_ForASubjectThatIsNotAnAccount_IsLeftAlone()
    {
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var gate = GateOver(cache);

        (await ValidateTokenAsync(gate, "service:worker")).Result.Should().BeNull();
        (await ValidateTokenAsync(gate, Guid.NewGuid().ToString())).Result.Should().BeNull(
            "an id with no account row has nothing to deactivate");
    }

    [Test]
    public async Task Impersonation_IsRefusedForADeactivatedOperator()
    {
        var op = await SeedVerifiedAsync("operator@example.com");
        await DeactivateAsync(op.Id);
        var service = new AdminImpersonationService(
            _db, new JwtService(_config), _config, TimeProvider.System, _emitter);
        var principal = new ClaimsPrincipal(new ClaimsIdentity(new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, op.Id.ToString()),
            new Claim(JwtRegisteredClaimNames.Email, op.Email),
        }, "Test"));

        var act = async () => await service.BeginImpersonationAsync(
            principal, Guid.NewGuid(), null, "support case 42", null, null);

        await act.Should().ThrowAsync<UnauthorizedAccessException>();
        (await _db.AdminImpersonations.CountAsync()).Should().Be(0, "no session row, no token");
        _emitter.Single(SensitiveActionCatalog.CredentialRefused).Tags["path"].Should().Be("impersonation");
    }

    // ── 4. Password reset and never-verified or deactivated accounts ────────

    [Test]
    public async Task ResetRequest_AnswersTheSame_WhateverTheStateOfTheAddress()
    {
        await SeedVerifiedAsync("verified@example.com");
        await RegisterAsync("unverified@example.com");
        var off = await SeedVerifiedAsync("deactivated@example.com");
        await DeactivateAsync(off.Id);
        await SeedVerifiedAsync("github@example.com", authMethod: "github", passwordHash: null);

        var answers = new List<(int Status, string Body)>();
        foreach (var address in new[]
                 {
                     "verified@example.com", "unverified@example.com", "deactivated@example.com",
                     "github@example.com", "nobody@example.com", "not-an-address",
                 })
        {
            answers.Add(await RequestResetRawAsync(address));
        }

        answers.Select(a => a.Status).Distinct().Should().ContainSingle().Which.Should().Be(StatusCodes.Status200OK);
        answers.Select(a => a.Body).Distinct().Should().ContainSingle(
            "the response must not say whether an account exists or what state it is in");
    }

    [Test]
    public async Task ResetRequest_ForANeverVerifiedAccount_SendsAVerificationLink_NotAResetLink()
    {
        var (user, _, _) = await RegisterAsync("unverified@example.com");
        _email.Sent.Clear();

        await RequestResetRawAsync("unverified@example.com");

        var mail = _email.Sent.Should().ContainSingle().Subject;
        mail.Template.Should().Be("verification");
        mail.Html.Should().Contain("/verify?token=").And.NotContain("reset-password");
        (await _db.PasswordResetTokens.CountAsync(t => t.UserId == user.Id)).Should().Be(0);
        _emitter.Single(SensitiveActionCatalog.PasswordResetRequested)
            .Tags["outcome"].Should().Be("verification_sent");
    }

    [TestCase("deactivated", "skipped_deactivated")]
    [TestCase("github", "skipped_github_only")]
    [TestCase("nobody", "skipped_no_account")]
    public async Task ResetRequest_SendsNothing_WhenThereIsNothingToReset(string kind, string outcome)
    {
        if (kind == "deactivated")
            await DeactivateAsync((await SeedVerifiedAsync("deactivated@example.com")).Id);
        if (kind == "github")
            await SeedVerifiedAsync("github@example.com", authMethod: "github", passwordHash: null);

        await RequestResetRawAsync($"{kind}@example.com");

        _email.Sent.Should().BeEmpty();
        (await _db.PasswordResetTokens.CountAsync()).Should().Be(0);
        _emitter.Single(SensitiveActionCatalog.PasswordResetRequested).Tags["outcome"].Should().Be(outcome);
    }

    [Test]
    public async Task ResetRequest_Events_CarryIdsAndOutcomeOnly()
    {
        var user = await SeedVerifiedAsync("verified@example.com");

        await RequestResetRawAsync("verified@example.com");

        var mail = _email.Sent.Should().ContainSingle().Subject;
        var token = ExtractToken(mail.Html, "reset-password");
        var requested = _emitter.Single(SensitiveActionCatalog.PasswordResetRequested);
        requested.Tags["outcome"].Should().Be("reset_sent");
        requested.Tags["userId"].Should().Be(user.Id.ToString("D"));
        _emitter.ShouldCarryNoSecrets(token, Hash(token), "verified@example.com");
    }

    [Test]
    public async Task ResetConfirm_IsRefusedForANeverVerifiedAccount_AndTheLinkIsSpent()
    {
        var (user, _, _) = await RegisterAsync("unverified@example.com");
        var raw = await SeedResetTokenAsync(user.Id);

        (await ConfirmResetAsync(raw, OtherPassword)).Should().Be(StatusCodes.Status400BadRequest);

        var after = await ReloadAsync(user.Id);
        after.PasswordHash.Should().Be(_passwords.HashPassword(Password), "nothing changed");
        after.EmailVerified.Should().BeFalse();
        (await _db.PasswordResetTokens.SingleAsync(t => t.UserId == user.Id)).ConsumedAt.Should().NotBeNull();
        _emitter.Single(SensitiveActionCatalog.PasswordResetRefused).Tags["reason"].Should().Be("email_unverified");
    }

    [Test]
    public async Task ResetConfirm_IsRefusedForADeactivatedAccount()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        var raw = await SeedResetTokenAsync(user.Id);
        await DeactivateAsync(user.Id);

        (await ConfirmResetAsync(raw, OtherPassword)).Should().Be(StatusCodes.Status400BadRequest);

        (await ReloadAsync(user.Id)).PasswordHash.Should().Be(_passwords.HashPassword(Password));
        _emitter.Single(SensitiveActionCatalog.PasswordResetRefused).Tags["reason"].Should().Be("account_deactivated");
    }

    [Test]
    public async Task ResetConfirm_IsRefusedForAGitHubOnlyAccount()
    {
        var user = await SeedVerifiedAsync("gh@example.com", authMethod: "github", passwordHash: null);
        var raw = await SeedResetTokenAsync(user.Id);

        (await ConfirmResetAsync(raw, OtherPassword)).Should().Be(StatusCodes.Status400BadRequest);

        (await ReloadAsync(user.Id)).PasswordHash.Should().BeNull("a reset link must not add a password login");
        _emitter.Single(SensitiveActionCatalog.PasswordResetRefused).Tags["reason"].Should().Be("github_only");
    }

    [Test]
    public async Task ResetConfirm_Success_SpendsEveryLink_AndEndsEverySession()
    {
        var user = await SeedVerifiedAsync("alice@example.com");
        var raw = await SeedResetTokenAsync(user.Id);
        var second = await SeedResetTokenAsync(user.Id);
        await _refreshTokens.CreateAsync(user.Id, "session", DateTime.UtcNow.AddDays(7));

        (await ConfirmResetAsync(raw, OtherPassword)).Should().Be(StatusCodes.Status200OK);

        (await ReloadAsync(user.Id)).PasswordHash.Should().Be(_passwords.HashPassword(OtherPassword));
        (await _db.PasswordResetTokens.Where(t => t.UserId == user.Id).ToListAsync())
            .Should().OnlyContain(t => t.ConsumedAt != null);
        (await _db.RefreshTokens.SingleAsync(t => t.UserId == user.Id)).RevokedAt.Should().NotBeNull();
        _emitter.Single(SensitiveActionCatalog.PasswordReset).ActorUserId.Should().Be(user.Id);

        (await ConfirmResetAsync(raw, Password)).Should().Be(StatusCodes.Status400BadRequest, "single use");
        (await ConfirmResetAsync(second, Password)).Should().Be(StatusCodes.Status400BadRequest,
            "the other outstanding link died with the first");
        _emitter.ShouldCarryNoSecrets(raw, second, Hash(raw), OtherPassword, Password);
    }

    // ── 5. One spelling of an email everywhere ──────────────────────────────

    [TestCase("  Alice@Example.COM  ", "alice@example.com")]
    [TestCase("\tbob@example.com\n", "bob@example.com")]
    [TestCase("carol@example.com", "carol@example.com")]
    public void Normalize_TrimsAndLowercases(string input, string expected)
    {
        EmailNormalizer.Normalize(input).Should().Be(expected);
        EmailNormalizer.TryNormalize(input, out var normalized).Should().BeTrue();
        normalized.Should().Be(expected);
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    [TestCase("no-at-sign")]
    [TestCase("@example.com")]
    [TestCase("alice@")]
    [TestCase("alice@@example.com")]
    [TestCase("ali ce@example.com")]
    [TestCase("alice@exa\u0000mple.com")]
    public void TryNormalize_RejectsWhatCannotBeAnAddress(string? input)
        => EmailNormalizer.TryNormalize(input, out _).Should().BeFalse();

    [Test]
    public async Task PaddedEmail_IsTheSameAccount_AtEveryEntryPoint()
    {
        // Register with padding and mixed case: stored trimmed + lowercase.
        var (user, token, binding) = await RegisterAsync("  Alice@Example.COM ");
        (await ReloadAsync(user.Id)).Email.Should().Be("alice@example.com");

        // A second registration under another spelling is the same address.
        (await RegisterStatusAsync("ALICE@example.com  ")).Should().Be(StatusCodes.Status409Conflict);
        (await _db.Users.CountAsync()).Should().Be(1);

        // Lookup.
        (await _users.GetByEmailAsync(" ALICE@EXAMPLE.COM\t"))!.Id.Should().Be(user.Id);

        // Resend verification.
        _email.Sent.Clear();
        var resendCtx = NewContext();
        await (await AuthEndpoints.ResendVerification(
            new ResendVerificationRequest("  Alice@Example.com  "), _users, _email, _config, _rateLimit, _loggers))
            .ExecuteAsync(resendCtx);
        var resent = _email.Sent.Should().ContainSingle().Subject;
        resent.To.Should().Be("alice@example.com");

        // The resend replaced the link; the registering browser still verifies.
        (await VerifyAsync(token, binding)).Status.Should().Be(StatusCodes.Status400BadRequest, "replaced by the resend");
        (await VerifyAsync(ExtractToken(resent.Html, "verify"), binding)).Status.Should().Be(StatusCodes.Status200OK);

        // Login.
        (await LoginStatusAsync("  ALICE@Example.com ", Password)).Should().Be(StatusCodes.Status200OK);

        // Password reset request.
        _email.Sent.Clear();
        await RequestResetRawAsync("\tAlice@EXAMPLE.com ");
        _email.Sent.Should().ContainSingle().Which.To.Should().Be("alice@example.com");
    }

    [Test]
    public async Task Lockout_CountsEverySpellingOfTheAddressTogether()
    {
        await SeedVerifiedAsync("alice@example.com");
        var lockout = new LoginLockoutService();

        foreach (var spelling in new[] { "alice@example.com", " Alice@example.com", "ALICE@EXAMPLE.COM ", "alice@example.com\t", "  alice@Example.com  " })
            (await LoginStatusAsync(spelling, "wrong-password", lockout)).Should().Be(StatusCodes.Status401Unauthorized);

        (await LoginStatusAsync("alice@example.com", Password, lockout))
            .Should().Be(StatusCodes.Status429TooManyRequests, "five failures across spellings lock the one account");
    }

    [Test]
    public async Task Register_RejectsAnAddressThatCannotBeNormalised()
        => (await RegisterStatusAsync("ali ce@example.com")).Should().Be(StatusCodes.Status400BadRequest);

    // ── Catalog ─────────────────────────────────────────────────────────────

    [Test]
    public void EveryNewEvent_IsInTheCatalog()
    {
        foreach (var code in new[]
                 {
                     SensitiveActionCatalog.EmailVerified, SensitiveActionCatalog.EmailVerificationRefused,
                     SensitiveActionCatalog.BootstrapAdminClaimed, SensitiveActionCatalog.CredentialRefused,
                     SensitiveActionCatalog.PasswordReset, SensitiveActionCatalog.PasswordResetRequested,
                     SensitiveActionCatalog.PasswordResetRefused,
                 })
        {
            SensitiveActionCatalog.ByCode.Should().ContainKey(code);
        }
    }

    // ── Helpers ─────────────────────────────────────────────────────────────

    private static string Hash(string token)
        => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(token))).ToLowerInvariant();

    private DefaultHttpContext NewContext(string? binding = null)
    {
        var ctx = new DefaultHttpContext { RequestServices = _services };
        ctx.Response.Body = new MemoryStream();
        if (binding is not null)
            ctx.Request.Headers.Cookie = $"{RegistrationBinding.CookieName}={binding}";
        return ctx;
    }

    private static ClaimsPrincipal PrincipalFor(Guid userId)
        => new(new ClaimsIdentity(new[] { new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()) }, "Test"));

    private async Task<User> ReloadAsync(Guid id)
    {
        _db.ChangeTracker.Clear();
        return await _db.Users.IgnoreQueryFilters().SingleAsync(u => u.Id == id);
    }

    private async Task DeactivateAsync(Guid id)
    {
        var user = await _db.Users.SingleAsync(u => u.Id == id);
        user.IsActive = false;
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
    }

    private async Task<User> SeedVerifiedAsync(
        string email, string authMethod = "email", string? passwordHash = "default")
    {
        var user = await _users.CreateAsync(new User
        {
            Email = email,
            PasswordHash = passwordHash == "default" ? _passwords.HashPassword(Password) : passwordHash,
            AuthMethod = authMethod,
            EmailVerified = true,
            Role = "member",
            PlatformRole = "user",
        });
        _db.ChangeTracker.Clear();
        return user;
    }

    private async Task<string> SeedResetTokenAsync(Guid userId)
    {
        var raw = "reset-" + Guid.NewGuid().ToString("N");
        await _resets.CreateAsync(userId, Hash(raw), DateTime.UtcNow.AddHours(1));
        _db.ChangeTracker.Clear();
        return raw;
    }

    private async Task<int> RegisterStatusAsync(string email)
    {
        var ctx = NewContext();
        var result = await AuthEndpoints.Register(
            new RegisterRequest(email, Password, "Display", AcceptTerms: true), _users, _passwords, _email, _config, _loggers, ctx,
            new Moq.Mock<Tamma.Data.Abstractions.IPlatformEventPublisher>().Object);
        await result.ExecuteAsync(ctx);
        return ctx.Response.StatusCode;
    }

    /// <summary>Registers and returns the row, the emailed verification token,
    /// and the binding cookie the registering browser was handed.</summary>
    private async Task<(User User, string Token, string Binding)> RegisterAsync(
        string email, string? displayName = "Display")
    {
        var before = _email.Sent.Count;
        var ctx = NewContext();
        var result = await AuthEndpoints.Register(
            new RegisterRequest(email, Password, displayName, AcceptTerms: true), _users, _passwords, _email, _config, _loggers, ctx,
            new Moq.Mock<Tamma.Data.Abstractions.IPlatformEventPublisher>().Object);
        await result.ExecuteAsync(ctx);
        ctx.Response.StatusCode.Should().Be(StatusCodes.Status201Created);

        var setCookie = ctx.Response.Headers.SetCookie.ToString();
        setCookie.Should().StartWith(RegistrationBinding.CookieName + "=");
        setCookie.ToLowerInvariant().Should().Contain("httponly").And.Contain("secure");
        var binding = setCookie[(RegistrationBinding.CookieName.Length + 1)..].Split(';')[0];

        var mail = _email.Sent.Skip(before).Should().ContainSingle().Subject;
        var token = ExtractToken(mail.Html, "verify");
        var user = await _db.Users.SingleAsync(u => u.Email == EmailNormalizer.Normalize(email));
        _db.ChangeTracker.Clear();
        return (user, token, binding);
    }

    private async Task<(int Status, JsonElement Body)> VerifyAsync(string token, string? binding)
    {
        var ctx = NewContext(binding);
        var result = await AuthEndpoints.VerifyEmail(
            new VerifyEmailRequest(token), _users, _bootstrap.Object, _resets, _email, _config, _loggers, ctx);
        await result.ExecuteAsync(ctx);
        _db.ChangeTracker.Clear();
        ctx.Response.Body.Position = 0;
        using var doc = await JsonDocument.ParseAsync(ctx.Response.Body);
        return (ctx.Response.StatusCode, doc.RootElement.Clone());
    }

    private async Task<int> LoginStatusAsync(string email, string password, ILoginLockoutService? lockout = null)
    {
        var ctx = NewContext();
        var result = await AuthEndpoints.Login(
            new LoginRequest(email, password), _users, _passwords, new JwtService(_config),
            lockout ?? new LoginLockoutService(), _refreshTokens, _memberships.Object, _config, ctx);
        await result.ExecuteAsync(ctx);
        _db.ChangeTracker.Clear();
        return ctx.Response.StatusCode;
    }

    private async Task<int> ResendStatusAsync(string email)
    {
        var ctx = NewContext();
        await (await AuthEndpoints.ResendVerification(
            new ResendVerificationRequest(email), _users, _email, _config, _rateLimit, _loggers))
            .ExecuteAsync(ctx);
        _db.ChangeTracker.Clear();
        return ctx.Response.StatusCode;
    }

    private async Task<(int Status, string Body)> RequestResetRawAsync(string email)
    {
        var ctx = NewContext();
        var result = await AuthEndpoints.PasswordResetRequest(
            new PasswordResetRequestDto(email), _resets, _users, _email, _config, _rateLimit, _loggers, ctx);
        await result.ExecuteAsync(ctx);
        _db.ChangeTracker.Clear();
        ctx.Response.Body.Position = 0;
        return (ctx.Response.StatusCode, await new StreamReader(ctx.Response.Body).ReadToEndAsync());
    }

    private async Task<int> ConfirmResetAsync(string token, string newPassword)
    {
        var ctx = NewContext();
        var result = await AuthEndpoints.PasswordResetConfirm(
            new PasswordResetConfirmDto(token, newPassword), _resets, _passwords, _users, ctx);
        await result.ExecuteAsync(ctx);
        _db.ChangeTracker.Clear();
        return ctx.Response.StatusCode;
    }

    private static string ExtractToken(string html, string page)
    {
        var marker = $"/{page}?token=";
        var start = html.IndexOf(marker, StringComparison.Ordinal);
        start.Should().BeGreaterThan(-1, $"the email must link to /{page}");
        start += marker.Length;
        var end = start;
        while (end < html.Length && (char.IsLetterOrDigit(html[end]) || html[end] is '-' or '_')) end++;
        return html[start..end];
    }

    private AccountStatusGate GateOver(IMemoryCache cache)
    {
        var services = new ServiceCollection()
            .AddScoped<IUserRepository>(_ => _users)
            .BuildServiceProvider();
        return new AccountStatusGate(services.GetRequiredService<IServiceScopeFactory>(), cache);
    }

    private async Task<TokenValidatedContext> ValidateTokenAsync(IAccountStatusGate gate, string subject)
    {
        var services = new ServiceCollection()
            .AddSingleton(gate)
            .AddSingleton<ISensitiveActionEmitter>(_emitter)
            .BuildServiceProvider();
        var http = new DefaultHttpContext { RequestServices = services };
        var scheme = new AuthenticationScheme(
            JwtBearerDefaults.AuthenticationScheme, null, typeof(JwtBearerHandler));
        var context = new TokenValidatedContext(http, scheme, new JwtBearerOptions())
        {
            Principal = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(JwtRegisteredClaimNames.Sub, subject) }, "Test")),
        };
        await AccountStatusJwtEvents.OnTokenValidated(context);
        _db.ChangeTracker.Clear();
        return context;
    }

    /// <summary>Deterministic stand-in: no Argon2 cost, and a hash that is
    /// visibly not the password so "no secrets in events" checks mean something.</summary>
    private sealed class FakePasswordService : IPasswordService
    {
        public string DummyHash => "hashed::dummy";
        public string HashPassword(string password) => "hashed::" + Hash(password);
        public bool VerifyPassword(string password, string hash) => hash == HashPassword(password);
        public bool NeedsRehash(string hash) => false;
    }

    private sealed class RecordingEmailService : IEmailService
    {
        public List<EmailMessage> Sent { get; } = new();

        public Task<Guid> SendAsync(EmailMessage message, CancellationToken ct = default)
        {
            Sent.Add(message);
            return Task.FromResult(Guid.NewGuid());
        }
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

        public void ShouldCarryNoSecrets(params string[] secrets)
        {
            var dump = JsonSerializer.Serialize(Actions);
            foreach (var secret in secrets)
                dump.Should().NotContain(secret, "audit events carry ids and outcomes only");
        }
    }
}
