using System.Net;
using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Moq.Protected;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Middleware;
using Tamma.Api.Services.Audit;
using Tamma.Core.Audit;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Middleware;

/// <summary>
/// Pins the contract for <see cref="ProxyHeaderAuthMiddleware"/>: the
/// bridge from oauth2-proxy session → tamma_session JWT.
///
/// Critically, includes the regression test for the bug that shipped
/// when the legacy /api/auth/github flow was retired:
///   • A user signed in at oauth2-proxy lands on app.tamma.dev with
///     _oauth2_proxy cookie set, but no tamma_session.
///   • The dashboard polls /api/auth/me which requires AuthenticatedAny.
///   • Without this middleware, every poll returns 401 and the dashboard
///     loops back to the login page → "Sign in does nothing."
/// The "MintsJwtFromProxyCookie" test asserts that the bridge fires and
/// produces a tamma_session response cookie + an authenticated User.
/// </summary>
[TestFixture]
public class ProxyHeaderAuthMiddlewareTests
{
    private const string ValidProxyCookieValue = "fake-proxy-cookie-value";
    private const long AliceGitHubId = 4242;
    private const string FakeAccessToken = "gho_fake-access-token";

    private Mock<IUserRepository> _userRepo = null!;
    private Mock<ITenantMembershipRepository> _membershipRepo = null!;
    private Mock<IPlatformBootstrapRepository> _bootstrapRepo = null!;
    private Mock<IJwtService> _jwt = null!;
    private FakeHttpMessageHandler _handler = null!;
    private IHttpClientFactory _clientFactory = null!;
    private CapturingEmitter _emitter = null!;

    [SetUp]
    public void Setup()
    {
        _platformEvents.Clear();
        _userRepo = new Mock<IUserRepository>(MockBehavior.Loose);
        _membershipRepo = new Mock<ITenantMembershipRepository>(MockBehavior.Loose);
        _bootstrapRepo = new Mock<IPlatformBootstrapRepository>(MockBehavior.Loose);
        _jwt = new Mock<IJwtService>(MockBehavior.Loose);
        _handler = new FakeHttpMessageHandler();
        _clientFactory = new SingleHandlerClientFactory(_handler);
        _emitter = new CapturingEmitter();

        _membershipRepo
            .Setup(m => m.GetUserTenantsAsync(It.IsAny<Guid>()))
            .ReturnsAsync(new List<TenantMembership>());
    }

    [TearDown]
    public void TearDown() => _handler.Dispose();

    /// <summary>
    /// The bridge is for unauthenticated requests only — JWT and API-key
    /// callers must short-circuit so the middleware adds zero overhead and
    /// does not double-mint cookies.
    /// </summary>
    [Test]
    public async Task SkipsWhenAlreadyAuthenticated()
    {
        var ctx = BuildContext(authenticated: true, proxyCookie: ValidProxyCookieValue);
        var middleware = BuildMiddleware();
        var nextCalled = false;

        await middleware.InvokeAsync(ctx, _ => { nextCalled = true; return Task.CompletedTask; });

        nextCalled.Should().BeTrue();
        ctx.Response.Headers.SetCookie.ToString().Should().NotContain("tamma_session=",
            "the bridge must not mint a JWT for already-authenticated callers");
        _jwt.VerifyNoOtherCalls();
    }

    [Test]
    public async Task FirstProxyLogin_MintsTenantlessSessionWithoutAddingMembership()
    {
        var id = Guid.NewGuid();
        _userRepo.Setup(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<Func<Guid, PlatformEvent>>())).ReturnsAsync((User user, Func<Guid, PlatformEvent> first) =>
        {
            user.Id = id;
            _platformEvents.Add(first(id));
            return user;
        });
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        _jwt.Setup(j => j.GenerateAccessToken(It.Is<User>(u => u.Id == id && u.TenantId == null),
            null, "member", It.Is<IEnumerable<TenantClaim>?>(t => t != null && !t.Any()), null))
            .Returns(BuildFakeJwt());
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.User.Identity!.IsAuthenticated.Should().BeTrue();
        _membershipRepo.Verify(m => m.AddAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<string>()), Times.Never);
        _userRepo.Verify(r => r.UpdateActiveTenantAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
    }

    /// <summary>
    /// A CLI / public-endpoint call that has neither tamma_session nor the
    /// proxy cookie should pass through untouched. This is the "optional"
    /// mode — anonymous endpoints stay anonymous, authenticated endpoints
    /// 401 from the downstream RequireAuthorization filter.
    /// </summary>
    [Test]
    public async Task PassesThroughWhenNoProxyCookie()
    {
        var ctx = BuildContext(authenticated: false, proxyCookie: null);
        var middleware = BuildMiddleware();
        var nextCalled = false;

        await middleware.InvokeAsync(ctx, _ => { nextCalled = true; return Task.CompletedTask; });

        nextCalled.Should().BeTrue();
        ctx.User.Identity?.IsAuthenticated.Should().BeFalse();
        _handler.RequestCount.Should().Be(0, "no proxy cookie ⇒ no proxy round-trip");
    }

    /// <summary>
    /// The headline regression test. With a _oauth2_proxy cookie present
    /// and oauth2-proxy returning a valid userinfo response, the
    /// middleware MUST:
    ///   1. Look up (or create) the user by email
    ///   2. Generate a tamma_session JWT
    ///   3. Set the cookie on the response so the next request skips here
    ///   4. Authenticate the current request so the immediately-following
    ///      MapGet("/api/auth/me").RequireAuthorization succeeds
    /// If any of these steps fail this test fails — and the prod symptom
    /// is "Sign in with GitHub does nothing" / 401 loop.
    /// </summary>
    [Test]
    public async Task MintsJwtFromProxyCookie_ForExistingUser()
    {
        var existingUser = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            DisplayName = "alice",
            AuthMethod = "github",
            GitHubId = AliceGitHubId,
            GitHubLogin = "alice",
            EmailVerified = true,
            Role = "member",
            PlatformRole = "user",
        };
        _userRepo.Setup(r => r.GetByGitHubIdAsync(AliceGitHubId)).ReturnsAsync(existingUser);
        _jwt.Setup(j => j.GenerateAccessToken(
                It.IsAny<User>(), It.IsAny<Guid?>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<TenantClaim>?>(), It.IsAny<Guid?>()))
            .Returns(BuildFakeJwt());

        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");

        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);
        var middleware = BuildMiddleware();
        var nextCalled = false;

        await middleware.InvokeAsync(ctx, _ => { nextCalled = true; return Task.CompletedTask; });

        nextCalled.Should().BeTrue();
        ctx.Response.Headers.SetCookie.ToString().Should().Contain("tamma_session=",
            "bridge must mint a session cookie for the next request");
        ctx.User.Identity?.IsAuthenticated.Should().BeTrue(
            "the current request must see the authenticated identity so RequireAuthorization passes");
        _userRepo.Verify(r => r.UpdateLastActiveAsync(existingUser.Id), Times.Once);
        // No new tenant should be created for an existing user.
    }

    /// <summary>
    /// When oauth2-proxy rejects the cookie (401 / 403), the bridge must
    /// swallow and continue — the request stays anonymous and the
    /// downstream filter handles authorization. We don't want a transient
    /// proxy-side error to surface as a Tamma.Api 5xx.
    /// </summary>
    [Test]
    public async Task PassesThroughWhenProxyRejectsCookie()
    {
        _handler.ProxyStatus = HttpStatusCode.Unauthorized;

        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);
        var middleware = BuildMiddleware();
        var nextCalled = false;

        await middleware.InvokeAsync(ctx, _ => { nextCalled = true; return Task.CompletedTask; });

        nextCalled.Should().BeTrue();
        ctx.User.Identity?.IsAuthenticated.Should().BeFalse();
        ctx.Response.Headers.SetCookie.ToString().Should().NotContain("tamma_session=");
    }

    /// <summary>
    /// Network-level failures (oauth2-proxy unreachable, timeout, malformed
    /// JSON, etc.) get swallowed too. Same rationale as the 401 case: the
    /// downstream filter is the source of truth for "is this request
    /// authorized," and a transient proxy hiccup must not 500 user
    /// requests.
    /// </summary>
    [Test]
    public async Task SwallowsNetworkErrorAndPassesThrough()
    {
        _handler.ThrowOnRequest = new HttpRequestException("connection refused");

        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);
        var middleware = BuildMiddleware();
        var nextCalled = false;

        await middleware.InvokeAsync(ctx, _ => { nextCalled = true; return Task.CompletedTask; });

        nextCalled.Should().BeTrue();
        ctx.User.Identity?.IsAuthenticated.Should().BeFalse();
    }

    /// <summary>
    /// CodeQL #104 — ProxyHeaderAuthMiddleware.cs:108 logs the
    /// attacker-controlled <c>context.Request.Path</c>. <c>PathString</c>
    /// URI-encodes CR/LF so raw injection is already blocked, but the
    /// codebase convention is to route user input through
    /// <see cref="Tamma.Core.Logging.LogSanitizer"/> for defense-in-depth
    /// and to clear the static-analysis finding. The observable,
    /// non-fakeable signal that the sanitizer is actually applied is its
    /// 200-char truncation marker, which <c>PathString.ToUriComponent()</c>
    /// does not produce.
    /// </summary>
    [Test]
    public async Task LogsSanitizedRequestPath_TruncatesOverlongUserPath()
    {
        _handler.ProxyStatus = HttpStatusCode.Unauthorized;

        var log = new CapturingLogger();
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);
        ctx.Request.Path = new PathString("/" + new string('a', 400));

        var middleware = BuildMiddleware(log);

        await middleware.InvokeAsync(ctx, _ => Task.CompletedTask);

        var pathLog = log.Messages.Should().ContainSingle(
            m => m.Contains("Proxy bridge: invoked for")).Subject;
        pathLog.Should().Contain("…[truncated]",
            "the request path is user-controlled and must pass through LogSanitizer.Clean before logging (CWE-117)");
    }

    // ─── Account matching (the security contract) ────────────────────────

    /// <summary>
    /// Someone registered this email with a password but never verified it.
    /// The GitHub sign-in proves who owns the email, so the bridge must not
    /// sign in to the account as it stands: the password and any sessions
    /// set by the registrant are dropped first.
    /// </summary>
    [Test]
    public async Task UnverifiedPasswordAccount_IsReclaimedBeforeSignIn()
    {
        var squatted = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            PasswordHash = "hash-set-by-someone-else",
            AuthMethod = "email",
            EmailVerified = false,
        };
        _userRepo.Setup(r => r.GetByEmailAsync("alice@example.com")).ReturnsAsync(squatted);
        _userRepo.Setup(r => r.ReclaimUnverifiedAccountForGitHubAsync(squatted.Id, AliceGitHubId, "alice", It.IsAny<PlatformEvent>()))
            .Callback((Guid _, long _, string _, PlatformEvent e) => _platformEvents.Add(e))
            .ReturnsAsync(2);
        _userRepo.Setup(r => r.GetByIdAsync(squatted.Id)).ReturnsAsync(new User
        {
            Id = squatted.Id,
            Email = "alice@example.com",
            AuthMethod = "github",
            GitHubId = AliceGitHubId,
            GitHubLogin = "alice",
            EmailVerified = true,
        });
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        SetupJwt();
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        _userRepo.Verify(r => r.ReclaimUnverifiedAccountForGitHubAsync(squatted.Id, AliceGitHubId, "alice", It.IsAny<PlatformEvent>()), Times.Once);
        _platformEvents.Should().ContainSingle(e => e.Type == "USER.TERMS_ACCEPTED.SUCCESS" && e.UserId == squatted.Id,
            "the new owner's acceptance is recorded with the reclaim");
        _jwt.Verify(j => j.GenerateAccessToken(
            It.Is<User>(u => u.PasswordHash == null && u.EmailVerified && u.AuthMethod == "github"),
            It.IsAny<Guid?>(), It.IsAny<string>(), It.IsAny<IEnumerable<TenantClaim>?>(), It.IsAny<Guid?>()),
            Times.Once, "the session must be minted for the reclaimed account, not the stale row");
        ctx.User.Identity!.IsAuthenticated.Should().BeTrue("the real owner must not be locked out");

        var reclaimed = _emitter.Single(SensitiveActionCatalog.AccountReclaimed);
        reclaimed.ActorUserId.Should().Be(squatted.Id);
        reclaimed.Data["revokedSessions"].Should().Be(2);
        _emitter.Single(SensitiveActionCatalog.LoginSuccess).Tags["resolution"]
            .Should().Be("unverified_account_reclaimed");
        _emitter.ShouldCarryNoSecrets(FakeAccessToken, ValidProxyCookieValue, "hash-set-by-someone-else");
    }

    /// <summary>
    /// The account's email was verified by its owner and GitHub vouches for
    /// the same email, so the two are the same person: link, keep the password.
    /// </summary>
    [Test]
    public async Task VerifiedEmailAccount_IsLinkedToGitHubIdentity()
    {
        var verified = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            PasswordHash = "owners-own-hash",
            AuthMethod = "email",
            EmailVerified = true,
        };
        _userRepo.Setup(r => r.GetByEmailAsync("alice@example.com")).ReturnsAsync(verified);
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        SetupJwt();
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.User.Identity!.IsAuthenticated.Should().BeTrue();
        _userRepo.Verify(r => r.SetGitHubIdAsync(verified.Id, AliceGitHubId, "alice"), Times.Once);
        _userRepo.Verify(r => r.UpdateAuthMethodAsync(verified.Id, "both"), Times.Once);
        _userRepo.Verify(r => r.ReclaimUnverifiedAccountForGitHubAsync(
            It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<PlatformEvent>()), Times.Never);
        _emitter.Single(SensitiveActionCatalog.GitHubIdentityLinked).ActorUserId.Should().Be(verified.Id);
        _emitter.Single(SensitiveActionCatalog.LoginSuccess).Tags["resolution"]
            .Should().Be("linked_verified_account");
    }

    /// <summary>
    /// The account with this email already belongs to a different GitHub
    /// user. Same email is not enough — refuse.
    /// </summary>
    [Test]
    public async Task DifferentGitHubIdOnAccount_IsRejected()
    {
        var owned = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            AuthMethod = "github",
            GitHubId = 1111,
            GitHubLogin = "alice",
            EmailVerified = true,
        };
        _userRepo.Setup(r => r.GetByEmailAsync("alice@example.com")).ReturnsAsync(owned);
        _handler.SignedInAs(9999, "alice", "alice@example.com");
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        AssertRejected(ctx, "github_identity_mismatch");
    }

    /// <summary>
    /// Rows written before the bridge stored the numeric id only carry the
    /// login. A different login on such a row is a different identity.
    /// </summary>
    [Test]
    public async Task DifferentGitHubLoginOnLegacyAccount_IsRejected()
    {
        var legacy = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            AuthMethod = "github",
            GitHubLogin = "alice",
            EmailVerified = true,
        };
        _userRepo.Setup(r => r.GetByEmailAsync("alice@example.com")).ReturnsAsync(legacy);
        _handler.SignedInAs(9999, "mallory", "alice@example.com");
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        AssertRejected(ctx, "github_identity_mismatch");
    }

    [Test]
    public async Task SameGitHubLoginOnLegacyAccount_SignsInAndStoresTheId()
    {
        var legacy = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            AuthMethod = "github",
            GitHubLogin = "Alice",
            EmailVerified = true,
        };
        _userRepo.Setup(r => r.GetByEmailAsync("alice@example.com")).ReturnsAsync(legacy);
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        SetupJwt();
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.User.Identity!.IsAuthenticated.Should().BeTrue();
        _userRepo.Verify(r => r.SetGitHubIdAsync(legacy.Id, AliceGitHubId, "alice"), Times.Once);
        _emitter.Single(SensitiveActionCatalog.LoginSuccess).Tags["resolution"]
            .Should().Be("github_login_match");
    }

    /// <summary>
    /// GitHub does not report a verified primary email for this user, so
    /// nothing proves they own any address. No lookup, no session.
    /// </summary>
    [Test]
    public async Task UnverifiedGitHubEmail_IsRejectedBeforeAnyAccountLookup()
    {
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com", emailVerified: false);
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        AssertRejected(ctx, "github_email_unverified");
        _userRepo.Verify(r => r.GetByEmailAsync(It.IsAny<string>()), Times.Never);
        _userRepo.Verify(r => r.GetByGitHubIdAsync(It.IsAny<long>()), Times.Never);
    }

    /// <summary>A verified but non-primary address is not the one GitHub signs the user in with.</summary>
    [Test]
    public async Task OnlyTheVerifiedPrimaryGitHubEmailIsUsed()
    {
        _handler.GitHubEmailsBody =
            """[{"email":"old@example.com","primary":false,"verified":true},{"email":"Alice@Example.com","primary":true,"verified":true}]""";
        _handler.GitHubUserBody = $$"""{"id":{{AliceGitHubId}},"login":"alice"}""";
        _handler.AccessToken = FakeAccessToken;
        _userRepo.Setup(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<Func<Guid, PlatformEvent>>())).ReturnsAsync((User u, Func<Guid, PlatformEvent> first) => { u.Id = Guid.NewGuid(); _platformEvents.Add(first(u.Id)); return u; });
        SetupJwt();
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        _userRepo.Verify(r => r.CreateAsync(It.Is<User>(u =>
            u.Email == "alice@example.com" && u.GitHubId == AliceGitHubId && u.GitHubLogin == "alice"
            && u.AuthMethod == "github" && u.EmailVerified && u.PasswordHash == null), It.IsAny<Func<Guid, PlatformEvent>>()), Times.Once);
        _emitter.Single(SensitiveActionCatalog.LoginSuccess).Tags["resolution"].Should().Be("account_created");

        // GitHub sign-up records the accepted Terms/Privacy versions and time.
        var accepted = _platformEvents.Should().ContainSingle(e => e.Type == "USER.TERMS_ACCEPTED.SUCCESS").Subject;
        accepted.Data.Should().Contain("terms-version-placeholder").And.Contain("github-signup");
    }

    /// <summary>
    /// Without the access token the bridge cannot ask GitHub who the user
    /// is. It must not fall back to trusting the proxy's email.
    /// </summary>
    [Test]
    public async Task MissingAccessToken_IsRejected()
    {
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        _handler.AccessToken = null;
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        AssertRejected(ctx, "github_identity_unavailable");
        _userRepo.Verify(r => r.GetByEmailAsync(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task GitHubApiFailure_IsRejected()
    {
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        _handler.GitHubStatus = HttpStatusCode.Unauthorized;
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        AssertRejected(ctx, "github_identity_unavailable");
    }

    [Test]
    public async Task DeactivatedAccount_IsRejected()
    {
        var deactivated = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            AuthMethod = "github",
            GitHubId = AliceGitHubId,
            GitHubLogin = "alice",
            EmailVerified = true,
            IsActive = false,
        };
        _userRepo.Setup(r => r.GetByGitHubIdAsync(AliceGitHubId)).ReturnsAsync(deactivated);
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        AssertRejected(ctx, "account_deactivated");
    }

    /// <summary>The stored GitHub id decides, even when the email has since changed on GitHub.</summary>
    [Test]
    public async Task StoredGitHubIdWins_OverEmail()
    {
        var mine = new User
        {
            Id = Guid.NewGuid(),
            Email = "old@example.com",
            AuthMethod = "github",
            GitHubId = AliceGitHubId,
            GitHubLogin = "alice",
            EmailVerified = true,
        };
        _userRepo.Setup(r => r.GetByGitHubIdAsync(AliceGitHubId)).ReturnsAsync(mine);
        _handler.SignedInAs(AliceGitHubId, "alice", "new@example.com");
        SetupJwt();
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.User.Identity!.IsAuthenticated.Should().BeTrue();
        _userRepo.Verify(r => r.GetByEmailAsync(It.IsAny<string>()), Times.Never);
        _emitter.Single(SensitiveActionCatalog.LoginSuccess).Tags["resolution"].Should().Be("github_id_match");
    }

    [Test]
    public async Task AccessTokenGoesOnlyToGitHub_AsBearer()
    {
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        _userRepo.Setup(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<Func<Guid, PlatformEvent>>())).ReturnsAsync((User u, Func<Guid, PlatformEvent> first) => { u.Id = Guid.NewGuid(); _platformEvents.Add(first(u.Id)); return u; });
        SetupJwt();
        var log = new CapturingLogger();
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware(log).InvokeAsync(ctx, _ => Task.CompletedTask);

        _handler.GitHubAuthorizationHeaders.Should().OnlyContain(h => h == "Bearer " + FakeAccessToken);
        _handler.GitHubAuthorizationHeaders.Should().HaveCount(2);
        log.Messages.Should().NotContain(m => m.Contains(FakeAccessToken) || m.Contains(ValidProxyCookieValue));
        ctx.Response.Headers.ToString().Should().NotContain(FakeAccessToken);
    }

    /// <summary>The account stopped being an unverified password account while we were deciding.</summary>
    [Test]
    public async Task UnverifiedAccountThatChangedMeanwhile_IsRejected()
    {
        var squatted = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            PasswordHash = "hash-set-by-someone-else",
            AuthMethod = "email",
            EmailVerified = false,
        };
        _userRepo.Setup(r => r.GetByEmailAsync("alice@example.com")).ReturnsAsync(squatted);
        _userRepo.Setup(r => r.ReclaimUnverifiedAccountForGitHubAsync(squatted.Id, AliceGitHubId, "alice", It.IsAny<PlatformEvent>()))
            .ReturnsAsync((int?)null);
        _userRepo.Setup(r => r.GetByIdAsync(squatted.Id)).ReturnsAsync(squatted);
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.User.Identity?.IsAuthenticated.Should().BeFalse();
        _jwt.VerifyNoOtherCalls();
        _emitter.Single(SensitiveActionCatalog.LoginFailure).Tags["reason"]
            .Should().Be("account_changed_during_sign_in");
    }

    [Test]
    public async Task DeactivatedAccountMatchedByEmail_IsRejected()
    {
        _userRepo.Setup(r => r.GetByEmailAsync("alice@example.com")).ReturnsAsync(new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            PasswordHash = "hash",
            AuthMethod = "email",
            EmailVerified = false,
            IsActive = false,
        });
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware().InvokeAsync(ctx, _ => Task.CompletedTask);

        AssertRejected(ctx, "account_deactivated");
    }

    /// <summary>A token that could not be a single header value is never sent or logged.</summary>
    [TestCase("gho_abc def")]
    [TestCase("gho_abc,gho_other")]
    [TestCase("gho_abcé")]
    public async Task MalformedAccessToken_IsRejectedWithoutBeingSentOrLogged(string token)
    {
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        _handler.AccessToken = token;
        var log = new CapturingLogger();
        var ctx = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue);

        await BuildMiddleware(log).InvokeAsync(ctx, _ => Task.CompletedTask);

        ctx.User.Identity?.IsAuthenticated.Should().BeFalse();
        _handler.GitHubAuthorizationHeaders.Should().BeEmpty();
        log.Messages.Should().NotContain(m => m.Contains("gho_abc"));
        _emitter.Single(SensitiveActionCatalog.LoginFailure).Tags["reason"]
            .Should().Be("github_identity_unavailable");
    }

    /// <summary>
    /// Some hosts run the bridge on every request. A second run with the same
    /// session inside the cache window must not call GitHub again or record
    /// a second sign-in — but must still check the account.
    /// </summary>
    [Test]
    public async Task RepeatBridgeRun_ReusesTheConfirmedIdentity()
    {
        var existing = new User
        {
            Id = Guid.NewGuid(),
            Email = "alice@example.com",
            AuthMethod = "github",
            GitHubId = AliceGitHubId,
            GitHubLogin = "alice",
            EmailVerified = true,
        };
        _userRepo.Setup(r => r.GetByGitHubIdAsync(AliceGitHubId)).ReturnsAsync(existing);
        _handler.SignedInAs(AliceGitHubId, "alice", "alice@example.com");
        SetupJwt();
        using var cache = new MemoryCache(new MemoryCacheOptions());
        var first = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue, cache);
        var second = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue, cache);
        var third = BuildContext(authenticated: false, proxyCookie: ValidProxyCookieValue, cache);

        await BuildMiddleware().InvokeAsync(first, _ => Task.CompletedTask);
        await BuildMiddleware().InvokeAsync(second, _ => Task.CompletedTask);
        existing.IsActive = false;
        await BuildMiddleware().InvokeAsync(third, _ => Task.CompletedTask);

        second.User.Identity!.IsAuthenticated.Should().BeTrue();
        third.User.Identity?.IsAuthenticated.Should().BeFalse("the account is re-checked on every run");
        _handler.GitHubAuthorizationHeaders.Should().HaveCount(2, "GitHub is asked once, not once per request");
        _emitter.Actions.Count(a => a.Type == SensitiveActionCatalog.LoginSuccess).Should().Be(1);
        _emitter.Single(SensitiveActionCatalog.LoginFailure).Tags["reason"].Should().Be("account_deactivated");
        System.Text.Json.JsonSerializer.Serialize(((MemoryCache)cache).Keys).Should().NotContain(FakeAccessToken);
    }

    private void SetupJwt() =>
        _jwt.Setup(j => j.GenerateAccessToken(
                It.IsAny<User>(), It.IsAny<Guid?>(), It.IsAny<string>(),
                It.IsAny<IEnumerable<TenantClaim>?>(), It.IsAny<Guid?>()))
            .Returns(BuildFakeJwt());

    private void AssertRejected(DefaultHttpContext ctx, string reason)
    {
        ctx.User.Identity?.IsAuthenticated.Should().BeFalse();
        ctx.Response.Headers.SetCookie.ToString().Should().NotContain("tamma_session=");
        _jwt.VerifyNoOtherCalls();
        _userRepo.Verify(r => r.CreateAsync(It.IsAny<User>(), It.IsAny<Func<Guid, PlatformEvent>>()), Times.Never);
        _userRepo.Verify(r => r.SetGitHubIdAsync(It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<string>()), Times.Never);
        _userRepo.Verify(r => r.ReclaimUnverifiedAccountForGitHubAsync(
            It.IsAny<Guid>(), It.IsAny<long>(), It.IsAny<string>(), It.IsAny<PlatformEvent>()), Times.Never);
        _emitter.Single(SensitiveActionCatalog.LoginFailure).Tags["reason"].Should().Be(reason);
        _emitter.Actions.Should().NotContain(a => a.Type == SensitiveActionCatalog.LoginSuccess);
        _emitter.ShouldCarryNoSecrets(FakeAccessToken, ValidProxyCookieValue);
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
            var dump = System.Text.Json.JsonSerializer.Serialize(Actions);
            foreach (var secret in secrets)
                dump.Should().NotContain(secret, "audit events must never carry tokens, cookies or hashes");
        }
    }

    private sealed class CapturingLogger : ILogger<ProxyHeaderAuthMiddleware>
    {
        public List<string> Messages { get; } = new();
        IDisposable ILogger.BeginScope<TState>(TState state) => NullScope.Instance;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(
            LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception));

        private sealed class NullScope : IDisposable
        {
            public static readonly NullScope Instance = new();
            public void Dispose() { }
        }
    }

    // ─── helpers ─────────────────────────────────────────────────────────

    private ProxyHeaderAuthMiddleware BuildMiddleware(
        ILogger<ProxyHeaderAuthMiddleware>? log = null)
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["OAuth2Proxy:Url"] = "http://oauth2-proxy:4180",
                ["OAuth2Proxy:GitHubApiUrl"] = "https://github.test",
                ["Cookie:Domain"] = ".tamma.dev",
            })
            .Build();
        return new ProxyHeaderAuthMiddleware(
            _clientFactory,
            config,
            _userRepo.Object,
            _membershipRepo.Object,
            _bootstrapRepo.Object,
            _jwt.Object,
            log ?? NullLogger<ProxyHeaderAuthMiddleware>.Instance);
    }

    private readonly List<PlatformEvent> _platformEvents = new();

    private DefaultHttpContext BuildContext(bool authenticated, string? proxyCookie, IMemoryCache? cache = null)
    {
        var ctx = new DefaultHttpContext { Response = { Body = new MemoryStream() } };
        var services = new ServiceCollection().AddSingleton<ISensitiveActionEmitter>(_emitter);
        if (cache is not null) services.AddSingleton(cache);
        ctx.RequestServices = services.BuildServiceProvider();
        if (proxyCookie is not null)
        {
            ctx.Request.Headers.Cookie = $"_oauth2_proxy={proxyCookie}";
        }
        if (authenticated)
        {
            var identity = new ClaimsIdentity(
                new[] { new Claim("sub", Guid.NewGuid().ToString()) },
                JwtBearerDefaults.AuthenticationScheme);
            ctx.User = new ClaimsPrincipal(identity);
        }
        return ctx;
    }

    private static string BuildFakeJwt()
    {
        // A minimal, syntactically-valid JWT: header.payload.sig (no real
        // signing). The middleware's BuildPrincipalFromJwt only does a
        // non-validating ReadJwtToken so this is enough.
        var header = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes("""{"alg":"none","typ":"JWT"}""")).TrimEnd('=');
        var payload = Convert.ToBase64String(System.Text.Encoding.UTF8.GetBytes(
            $$"""{"sub":"{{Guid.NewGuid()}}","email":"alice@example.com","exp":{{DateTimeOffset.UtcNow.AddMinutes(15).ToUnixTimeSeconds()}}}""")).TrimEnd('=');
        return $"{header}.{payload}.sig";
    }

    /// <summary>
    /// Plays both upstreams: oauth2-proxy <c>/oauth2/auth</c> (returns the
    /// session's access token as a response header) and the GitHub API
    /// (<c>/user</c>, <c>/user/emails</c>).
    /// </summary>
    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        public HttpStatusCode ProxyStatus { get; set; } = HttpStatusCode.Accepted;
        public string? AccessToken { get; set; }
        public HttpStatusCode GitHubStatus { get; set; } = HttpStatusCode.OK;
        public string GitHubUserBody { get; set; } = "{}";
        public string GitHubEmailsBody { get; set; } = "[]";
        public Exception? ThrowOnRequest { get; set; }
        public int RequestCount { get; private set; }
        public List<string?> GitHubAuthorizationHeaders { get; } = new();

        public void SignedInAs(long id, string login, string email, bool emailVerified = true)
        {
            AccessToken = FakeAccessToken;
            GitHubUserBody = $$"""{"id":{{id}},"login":"{{login}}"}""";
            GitHubEmailsBody =
                $$"""[{"email":"{{email}}","primary":true,"verified":{{(emailVerified ? "true" : "false")}}}]""";
        }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            if (ThrowOnRequest is not null) throw ThrowOnRequest;

            var uri = request.RequestUri!;
            if (uri.Host == "oauth2-proxy")
            {
                uri.AbsolutePath.Should().Be("/oauth2/auth");
                request.Headers.Contains("Authorization").Should().BeFalse();
                var res = new HttpResponseMessage(ProxyStatus);
                if (AccessToken is not null)
                    res.Headers.Add("X-Auth-Request-Access-Token", AccessToken);
                // The proxy's own claims must not be what the bridge trusts.
                res.Headers.Add("X-Auth-Request-Email", "proxy-claimed@example.com");
                res.Headers.Add("X-Auth-Request-User", "proxy-claimed");
                return Task.FromResult(res);
            }

            uri.Host.Should().Be("github.test");
            GitHubAuthorizationHeaders.Add(request.Headers.Authorization?.ToString());
            var body = uri.AbsolutePath switch
            {
                "/user" => GitHubUserBody,
                "/user/emails" => GitHubEmailsBody,
                _ => throw new InvalidOperationException("unexpected GitHub path " + uri.AbsolutePath),
            };
            return Task.FromResult(new HttpResponseMessage(GitHubStatus)
            {
                Content = new StringContent(body, System.Text.Encoding.UTF8, "application/json"),
            });
        }
    }

    private sealed class SingleHandlerClientFactory : IHttpClientFactory
    {
        private readonly HttpMessageHandler _handler;
        public SingleHandlerClientFactory(HttpMessageHandler handler) => _handler = handler;
        public HttpClient CreateClient(string name) => new(_handler, disposeHandler: false);
    }
}
