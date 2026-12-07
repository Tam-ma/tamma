using Tamma.Api.Services.Legal;
using Tamma.Data.Abstractions;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json.Serialization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.IdentityModel.Tokens;
using System.IdentityModel.Tokens.Jwt;
using System.Text;
using Tamma.Api.Auth;
using Tamma.Api.Services.Audit;
using Tamma.Core.Audit;
using Tamma.Core.Logging;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Middleware;

/// <summary>
/// Bridges an oauth2-proxy session into a Tamma <c>tamma_session</c> JWT.
///
/// Why this exists: oauth2-proxy is the OAuth gateway for elsa.tamma.dev
/// and logs.tamma.dev (which can't run their own OAuth) and for the
/// dashboard. After a user signs in through GitHub, oauth2-proxy sets the
/// <c>_oauth2_proxy</c> cookie. But Tamma.Api's authentication is JWT-only
/// (<c>tamma_session</c>), and there is no GitHub callback inside Tamma.Api
/// that mints that JWT — the prior <c>/api/auth/github*</c> path was
/// retired because the OAuth App's single registered callback is owned by
/// oauth2-proxy.
///
/// The bridge runs AFTER <c>UseAuthentication</c> (so JWT-bearing requests
/// short-circuit) and BEFORE <c>UseAuthorization</c>. When a request
/// arrives unauthenticated but with a <c>_oauth2_proxy</c> cookie, the
/// middleware:
///   1. Calls oauth2-proxy <c>/oauth2/auth</c> with the cookie. The proxy
///      answers with the session's GitHub access token
///      (<c>set_xauthrequest</c> + <c>pass_access_token</c> in
///      <c>docker/oauth2-proxy.cfg</c>).
///   2. Asks GitHub directly who that token belongs to: the numeric user
///      id, the login, and the primary email GitHub has verified. The
///      proxy's own email/user claims are not used.
///   3. Finds the Tamma account for that identity (rules below) or creates
///      one.
///   4. Mints a <c>tamma_session</c> JWT and sets it as a cookie on the
///      response so subsequent requests skip the bridge entirely.
///   5. Builds a <see cref="ClaimsPrincipal"/> on
///      <see cref="HttpContext.User"/> so the current request also sees
///      the authenticated identity.
///
/// Account matching — an email match alone never signs anyone in:
///   • An account that stores this GitHub id is the user's account.
///   • Otherwise the account with the same email is considered. If it
///     stores a different GitHub id, or (rows from before the id was
///     stored) a different GitHub login, the sign-in is refused.
///   • An email/password account whose email was verified is linked to
///     the GitHub identity (<c>auth_method = both</c>).
///   • An email/password account whose email was never verified was set up
///     by someone who did not prove they own the address. GitHub has now
///     proven who does, so the account is handed over first: password,
///     pending tokens and sessions are discarded, then the user signs in.
///   • No verified primary email on GitHub, or no way to ask GitHub:
///     refused.
/// Every outcome emits an audit event (never a token, cookie or hash).
///
/// Failure mode: any error (oauth2-proxy or GitHub unreachable, bad response,
/// DB error) is swallowed and the request continues unauthenticated. The
/// downstream <c>RequireAuthorization</c> policy then either lets the
/// request through (anonymous endpoint) or 401s (the same behavior as if
/// the cookie was never present).
///
/// Because the bridge fires only when a <c>_oauth2_proxy</c> cookie is
/// present, CLI clients that never authenticate via oauth2-proxy pass
/// through immediately to JWT/API-key auth — the "optional" mode the user
/// asked for.
/// </summary>
public class ProxyHeaderAuthMiddleware : IMiddleware
{
    private const string ProxyCookieName = "_oauth2_proxy";
    private const string SessionCookieName = "tamma_session";
    private const string ProxyAuthPath = "/oauth2/auth";
    private const string ProxyAccessTokenHeader = "X-Auth-Request-Access-Token";
    private const string DefaultGitHubApiUrl = "https://api.github.com";
    private const int SessionCookieMaxAgeSeconds = 900;

    private readonly IHttpClientFactory _httpClientFactory;
    private readonly IConfiguration _config;
    private readonly IUserRepository _userRepo;
    private readonly ITenantMembershipRepository _membershipRepo;
    private readonly IPlatformBootstrapRepository _bootstrapRepo;
    private readonly IJwtService _jwt;
    private readonly ILogger<ProxyHeaderAuthMiddleware> _log;

    public ProxyHeaderAuthMiddleware(
        IHttpClientFactory httpClientFactory,
        IConfiguration config,
        IUserRepository userRepo,
        ITenantMembershipRepository membershipRepo,
        IPlatformBootstrapRepository bootstrapRepo,
        IJwtService jwt,
        ILogger<ProxyHeaderAuthMiddleware> log)
    {
        _httpClientFactory = httpClientFactory;
        _config = config;
        _userRepo = userRepo;
        _membershipRepo = membershipRepo;
        _bootstrapRepo = bootstrapRepo;
        _jwt = jwt;
        _log = log;
    }

    public async Task InvokeAsync(HttpContext context, RequestDelegate next)
    {
        // Already authenticated by JWT or API-key — let it through.
        if (context.User.Identity?.IsAuthenticated == true || context.Request.Headers.ContainsKey("Authorization"))
        {
            await next(context);
            return;
        }

        // No oauth2-proxy session — nothing to bridge. CLI/anonymous path.
        var proxyCookie = context.Request.Cookies[ProxyCookieName];
        if (string.IsNullOrEmpty(proxyCookie))
        {
            await next(context);
            return;
        }

        // Visible-by-default tracing during the rollout. Once the bridge is
        // proven stable in prod, downgrade these to LogDebug.
        _log.LogInformation(
            "Proxy bridge: invoked for {Path} — cookie present, user not yet authenticated",
            LogSanitizer.Clean(context.Request.Path.Value));

        try
        {
            await TryBridgeAsync(context, proxyCookie);
        }
        catch (Exception ex)
        {
            // Swallow — let the request continue as anonymous so RequireAuth
            // returns its normal 401 / lets-through-anonymous response. Log
            // for diagnosis but do not surface to the caller.
            _log.LogError(ex, "Proxy bridge failed; continuing as anonymous");
        }

        await next(context);
    }

    /// <summary>
    /// Authenticates the request from the proxy session, or leaves it
    /// anonymous. Never calls the rest of the pipeline.
    /// </summary>
    private async Task TryBridgeAsync(HttpContext context, string proxyCookie)
    {
        var proxy = await FetchProxySessionAsync(proxyCookie, context.RequestAborted);
        if (!proxy.SessionValid)
        {
            // Expired or forged cookie — not a sign-in attempt worth auditing.
            _log.LogInformation("Proxy bridge: oauth2-proxy did not accept the cookie; passing through anonymous");
            return;
        }

        // Hosts that gate every request through an nginx auth_request
        // (elsa, logs) drop our Set-Cookie, so the bridge can run on every
        // asset request. Remember a confirmed identity briefly so that does
        // not become two GitHub calls and an audit event per request.
        var cache = TryResolveCache(context);
        var cacheKey = proxy.AccessToken is null ? null : IdentityCacheKey(proxy.AccessToken);
        var repeat = false;
        GitHubIdentity? github = null;
        if (cache is not null && cacheKey is not null && cache.TryGetValue(cacheKey, out GitHubIdentity? cached))
        {
            github = cached;
            repeat = github is not null;
        }
        github ??= await FetchGitHubIdentityAsync(proxy.AccessToken, context.RequestAborted);
        if (github.RejectReason is not null)
        {
            await RejectAsync(context, github.RejectReason, github.Login, email: null, userId: null);
            return;
        }
        if (!repeat && cache is not null && cacheKey is not null)
            cache.Set(cacheKey, github, IdentityCacheTtl);

        var match = await ResolveUserAsync(github);
        if (match.RejectReason is not null)
        {
            await RejectAsync(context, match.RejectReason, github.Login, github.Email, match.User?.Id);
            return;
        }

        var user = match.User!;
        _log.LogInformation(
            "Proxy bridge: user resolved id={UserId} resolution={Resolution} tenantId={TenantId}",
            user.Id, match.Resolution, user.TenantId);

        // GDPR audit: a GitHub sign-up accepts the Terms/Privacy shown next to
        // the "Sign up with GitHub" button; record the versions and time.
        if (match.Resolution == ResolutionAccountCreated)
        {
            var publisher = context.RequestServices?.GetService<IPlatformEventPublisher>();
            if (publisher is not null)
                await publisher.AppendAndPublishAsync(
                    LegalAcceptance.BuildEvent(user.Id, LegalAcceptance.MethodGitHub, _config, DateTime.UtcNow),
                    CancellationToken.None);
        }

        var memberships = await _membershipRepo.GetUserTenantsAsync(user.Id);
        var selected = Tamma.Api.Endpoints.AuthEndpoints.ReadActiveTenantId(user);
        var active = memberships.FirstOrDefault(m => m.TenantId == selected);
        var tenantClaims = memberships
            .Where(m => m.TenantId != Guid.Empty)
            .Select(m => new TenantClaim(m.TenantId, m.Role))
            .ToList();

        var jwt = _jwt.GenerateAccessToken(
            user,
            active?.TenantId,
            active?.Role ?? "member",
            tenantClaims);

        context.Response.Cookies.Append(SessionCookieName, jwt, BuildSessionCookie());
        context.User = BuildPrincipalFromJwt(jwt);
        _log.LogInformation(
            "Proxy bridge: JWT minted + tamma_session cookie set for user {UserId}",
            user.Id);

        await _userRepo.UpdateLastActiveAsync(user.Id);
        // A repeat within the cache window that changed nothing is the same
        // sign-in, already recorded.
        if (!(repeat && match.Resolution == ResolutionIdMatch))
            await EmitSignedInAsync(context, user, active?.TenantId, match);
    }

    private static readonly TimeSpan IdentityCacheTtl = TimeSpan.FromMinutes(5);
    private const string ResolutionIdMatch = "github_id_match";
    private const string ResolutionAccountCreated = "account_created";

    private static IMemoryCache? TryResolveCache(HttpContext context)
    {
        try { return context.RequestServices?.GetService<IMemoryCache>(); }
        catch { return null; }
    }

    /// <summary>Keyed by a hash so the token itself is never held as a cache key.</summary>
    private static string IdentityCacheKey(string accessToken) =>
        "proxy-bridge:gh:" + Convert.ToHexString(
            System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(accessToken)));

    /// <summary>
    /// Asks oauth2-proxy whether the cookie is a live session and, if so,
    /// for the GitHub access token it holds.
    /// </summary>
    private async Task<(bool SessionValid, string? AccessToken)> FetchProxySessionAsync(
        string proxyCookie, CancellationToken ct)
    {
        var baseUrl = _config["OAuth2Proxy:Url"] ?? "http://oauth2-proxy:4180";
        var client = _httpClientFactory.CreateClient("oauth2-proxy");
        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + ProxyAuthPath);
        // Forward the proxy session cookie so oauth2-proxy can validate.
        // Without validation: a rejected value would be quoted in the exception.
        if (!IsPlainHeaderValue(proxyCookie)) return (false, null);
        req.Headers.TryAddWithoutValidation("Cookie", $"{ProxyCookieName}={proxyCookie}");
        using var res = await client.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode) return (false, null);
        var token = res.Headers.TryGetValues(ProxyAccessTokenHeader, out var values)
            ? values.FirstOrDefault()
            : null;
        return (true, token is not null && IsPlainHeaderValue(token) ? token : null);
    }

    /// <summary>Non-empty, printable ASCII, no spaces or separators that could split a header.</summary>
    private static bool IsPlainHeaderValue(string value) =>
        value.Length is > 0 and <= 4096 && value.All(c => c is > ' ' and < (char)127 and not (',' or ';'));

    /// <summary>
    /// Reads the caller's identity from GitHub with their own access token:
    /// numeric id + login (<c>/user</c>) and the primary email GitHub has
    /// verified (<c>/user/emails</c>). Any gap is a rejection, never a
    /// fallback to something weaker.
    /// </summary>
    private async Task<GitHubIdentity> FetchGitHubIdentityAsync(string? accessToken, CancellationToken ct)
    {
        if (accessToken is null)
        {
            _log.LogWarning(
                "Proxy bridge: oauth2-proxy returned no access token " +
                "(needs set_xauthrequest + pass_access_token); refusing sign-in");
            return GitHubIdentity.Rejected(ReasonIdentityUnavailable);
        }

        GitHubUserResponse? ghUser;
        List<GitHubEmailResponse>? ghEmails;
        try
        {
            ghUser = await GetFromGitHubAsync<GitHubUserResponse>("/user", accessToken, ct);
            ghEmails = await GetFromGitHubAsync<List<GitHubEmailResponse>>("/user/emails?per_page=100", accessToken, ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or System.Text.Json.JsonException
            || (ex is OperationCanceledException && !ct.IsCancellationRequested))
        {
            // Message only: the exception carries no token, but keep the log small.
            _log.LogWarning("Proxy bridge: GitHub identity lookup failed ({Error}); refusing sign-in", ex.Message);
            return GitHubIdentity.Rejected(ReasonIdentityUnavailable);
        }

        if (ghUser is null || ghUser.Id <= 0 || string.IsNullOrWhiteSpace(ghUser.Login) || ghEmails is null)
            return GitHubIdentity.Rejected(ReasonIdentityUnavailable);

        var email = ghEmails
            .FirstOrDefault(e => e.Primary && e.Verified && !string.IsNullOrWhiteSpace(e.Email))?.Email;
        if (email is null || !Tamma.Core.Identity.EmailNormalizer.TryNormalize(email, out var normalizedEmail))
            return GitHubIdentity.Rejected(ReasonEmailUnverified, ghUser.Login);

        return new GitHubIdentity(ghUser.Id, ghUser.Login, normalizedEmail, null);
    }

    private async Task<T?> GetFromGitHubAsync<T>(string path, string accessToken, CancellationToken ct)
    {
        var baseUrl = _config["OAuth2Proxy:GitHubApiUrl"] ?? DefaultGitHubApiUrl;
        var client = _httpClientFactory.CreateClient("github-identity");
        using var req = new HttpRequestMessage(HttpMethod.Get, baseUrl.TrimEnd('/') + path);
        req.Headers.TryAddWithoutValidation("Authorization", "Bearer " + accessToken);
        req.Headers.UserAgent.ParseAdd("tamma-api");
        req.Headers.Accept.ParseAdd("application/vnd.github+json");
        using var res = await client.SendAsync(req, ct);
        if (!res.IsSuccessStatusCode)
            throw new HttpRequestException($"GitHub {path.Split('?')[0]} returned {(int)res.StatusCode}");
        return await res.Content.ReadFromJsonAsync<T>(cancellationToken: ct);
    }

    /// <summary>
    /// Applies the account-matching rules in the class summary. Returns
    /// either the account to sign in to or the reason for refusing.
    /// </summary>
    private async Task<AccountMatch> ResolveUserAsync(GitHubIdentity github)
    {
        var login = github.Login!;
        var email = github.Email!;

        // 1. The stored GitHub id is the identity. Email plays no part.
        var byId = await _userRepo.GetByGitHubIdAsync(github.Id);
        if (byId is not null)
        {
            if (!byId.IsActive) return AccountMatch.Reject(ReasonDeactivated, byId);
            if (!string.Equals(byId.GitHubLogin, login, StringComparison.Ordinal))
                await _userRepo.SetGitHubIdAsync(byId.Id, github.Id, login); // renamed on GitHub
            return AccountMatch.SignIn(byId, ResolutionIdMatch);
        }

        var byEmail = await _userRepo.GetByEmailAsync(email);
        if (byEmail is null)
            return AccountMatch.SignIn(await CreateUserAsync(github), ResolutionAccountCreated);

        if (!byEmail.IsActive) return AccountMatch.Reject(ReasonDeactivated, byEmail);

        // 2. The account already belongs to a GitHub user, and it is not this one.
        if (byEmail.GitHubId is not null)
            return AccountMatch.Reject(ReasonIdentityMismatch, byEmail);

        // 3. Row from before the id was stored: the login is all it has.
        if (byEmail.AuthMethod is "github" or "both" || !string.IsNullOrEmpty(byEmail.GitHubLogin))
        {
            if (!string.Equals(byEmail.GitHubLogin, login, StringComparison.OrdinalIgnoreCase))
                return AccountMatch.Reject(ReasonIdentityMismatch, byEmail);
            await _userRepo.SetGitHubIdAsync(byEmail.Id, github.Id, login);
            return AccountMatch.SignIn(await ReloadAsync(byEmail), "github_login_match");
        }

        // 4. Email/password account, email verified by its owner: same person.
        if (byEmail.EmailVerified)
        {
            await _userRepo.SetGitHubIdAsync(byEmail.Id, github.Id, login);
            await _userRepo.UpdateAuthMethodAsync(byEmail.Id, "both");
            return AccountMatch.SignIn(await ReloadAsync(byEmail), "linked_verified_account", linked: true);
        }

        // 5. Email/password account, email never verified: whoever set the
        //    password did not prove they own the address. Hand it over.
        var revoked = await _userRepo.ReclaimUnverifiedAccountForGitHubAsync(byEmail.Id, github.Id, login);
        var reclaimed = await _userRepo.GetByIdAsync(byEmail.Id);
        if (revoked is null || reclaimed is null || !reclaimed.IsActive
            || reclaimed.GitHubId != github.Id || reclaimed.PasswordHash is not null)
        {
            // The row changed underneath us (verified or removed meanwhile).
            // Refuse this attempt; the next one re-evaluates from scratch.
            return AccountMatch.Reject(ReasonAccountChanged, byEmail);
        }
        return AccountMatch.SignIn(reclaimed, "unverified_account_reclaimed", revokedSessions: revoked ?? 0);
    }

    private async Task<User> ReloadAsync(User user) => await _userRepo.GetByIdAsync(user.Id) ?? user;

    private async Task<User> CreateUserAsync(GitHubIdentity github)
    {
        var created = await _userRepo.CreateAsync(new User
        {
            Email = github.Email!,
            DisplayName = github.Login,
            GitHubId = github.Id,
            GitHubLogin = github.Login,
            AuthMethod = "github",
            EmailVerified = true,
            Role = "member",
            PlatformRole = "user",
        });

        // PF-S9 — first-user-via-bridge races for the bootstrap sentinel
        // the same way the email Register and (deleted) GitHub callback
        // paths do. Failure here never breaks login; the user just stays
        // a regular member until an operator promotes them.
        try
        {
            var won = await _bootstrapRepo.TryClaimAsync(created.Id);
            if (won)
            {
                await _userRepo.SetPlatformRoleAsync(created.Id, "platform_admin");
                _log.LogInformation(
                    "USER.BOOTSTRAP_ADMIN.SUCCESS userId={UserId} email={Email}",
                    created.Id, created.Email);
            }
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "Bootstrap-superadmin promotion failed for userId={UserId}", created.Id);
        }

        return await _userRepo.GetByIdAsync(created.Id) ?? created;
    }

    // ─── Audit events ────────────────────────────────────────────────────
    // Only ids, the GitHub login, the email and a machine-readable outcome.
    // Never the access token, the proxy cookie or a password hash.

    private const string EventSource = "oauth2-proxy-bridge";
    private const string ReasonIdentityUnavailable = "github_identity_unavailable";
    private const string ReasonEmailUnverified = "github_email_unverified";
    private const string ReasonIdentityMismatch = "github_identity_mismatch";
    private const string ReasonDeactivated = "account_deactivated";
    private const string ReasonAccountChanged = "account_changed_during_sign_in";

    private static ISensitiveActionEmitter? TryResolveEmitter(HttpContext context)
    {
        try { return context.RequestServices?.GetService<ISensitiveActionEmitter>(); }
        catch { return null; }
    }

    private async Task RejectAsync(
        HttpContext context, string reason, string? githubLogin, string? email, Guid? userId)
    {
        _log.LogWarning(
            "Proxy bridge: sign-in refused reason={Reason} githubLogin={GitHubLogin} userId={UserId}",
            reason, LogSanitizer.Clean(githubLogin), userId);

        var emitter = TryResolveEmitter(context);
        if (emitter is null) return;

        var tags = new Dictionary<string, string?>
        {
            ["reason"] = reason,
            ["method"] = "github",
            ["source"] = EventSource,
        };
        var data = new Dictionary<string, object?>
        {
            ["reason"] = reason,
            ["method"] = "github",
        };
        if (!string.IsNullOrEmpty(githubLogin)) { tags["githubLogin"] = githubLogin; data["githubLogin"] = githubLogin; }
        if (!string.IsNullOrEmpty(email)) { tags["actorEmail"] = email; data["actorEmail"] = email; }
        if (userId is not null) { tags["userId"] = userId.Value.ToString("D"); data["userId"] = userId.Value.ToString("D"); }

        // actorUserId stays null: nobody was authenticated.
        await emitter.EmitAsync(
            SensitiveAction.ForPlatform(SensitiveActionCatalog.LoginFailure, tenantId: null, actorUserId: null, tags, data),
            context.RequestAborted);
    }

    private async Task EmitSignedInAsync(HttpContext context, User user, Guid? tenantId, AccountMatch match)
    {
        var emitter = TryResolveEmitter(context);
        if (emitter is null) return;

        var tags = new Dictionary<string, string?>
        {
            ["actorUserId"] = user.Id.ToString("D"),
            ["actorEmail"] = user.Email,
            ["method"] = "github",
            ["resolution"] = match.Resolution,
            ["source"] = EventSource,
        };
        var data = new Dictionary<string, object?>
        {
            ["userId"] = user.Id.ToString("D"),
            ["actorEmail"] = user.Email,
            ["method"] = "github",
            ["resolution"] = match.Resolution,
            ["githubId"] = user.GitHubId,
            ["githubLogin"] = user.GitHubLogin,
        };

        if (match.Linked)
        {
            await emitter.EmitAsync(
                SensitiveAction.ForPlatform(SensitiveActionCatalog.GitHubIdentityLinked, tenantId, user.Id, tags, data),
                context.RequestAborted);
        }

        if (match.RevokedSessions is not null)
        {
            var reclaimData = new Dictionary<string, object?>(data)
            {
                ["passwordCleared"] = true,
                ["revokedSessions"] = match.RevokedSessions.Value,
            };
            await emitter.EmitAsync(
                SensitiveAction.ForPlatform(SensitiveActionCatalog.AccountReclaimed, tenantId, user.Id, tags, reclaimData),
                context.RequestAborted);
        }

        await emitter.EmitAsync(
            SensitiveAction.ForPlatform(SensitiveActionCatalog.LoginSuccess, tenantId, user.Id, tags, data),
            context.RequestAborted);
    }

    private CookieOptions BuildSessionCookie()
    {
        var domain = _config["Cookie:Domain"];
        var options = new CookieOptions
        {
            HttpOnly = true,
            Secure = true,
            SameSite = SameSiteMode.Lax,
            Path = "/",
            MaxAge = TimeSpan.FromSeconds(SessionCookieMaxAgeSeconds),
        };
        if (!string.IsNullOrEmpty(domain)) options.Domain = domain;
        return options;
    }

    private ClaimsPrincipal BuildPrincipalFromJwt(string token)
    {
        // Decode the JWT we just minted and turn its claims into a
        // ClaimsPrincipal for HttpContext.User. We can't use IJwtService's
        // ValidateToken easily here without re-doing signature work, but
        // since we just minted this token ourselves a non-validating read
        // is safe and avoids a redundant verification round-trip.
        var handler = new JwtSecurityTokenHandler();
        var jwt = handler.ReadJwtToken(token);
        // ReadJwtToken yields RAW claim types (bare "sub"/"role" — the shape
        // JwtService mints), so the identity must declare the SAME name/role
        // claim types the production JwtBearer options use. With the
        // ClaimsIdentity defaults (ClaimTypes.Role), Identity.Name and
        // IsInRole would silently miss on this first bridged request — same
        // claim-shape mismatch class as
        // .dev/bugs/2026-07-29-permission-handler-role-claim-mismatch.md.
        var identity = new ClaimsIdentity(
            jwt.Claims,
            JwtBearerDefaults.AuthenticationScheme,
            nameType: JwtRegisteredClaimNames.Sub,
            roleType: "role");
        return new ClaimsPrincipal(identity);
    }

    private sealed record GitHubIdentity(long Id, string? Login, string? Email, string? RejectReason)
    {
        public static GitHubIdentity Rejected(string reason, string? login = null) => new(0, login, null, reason);
    }

    private sealed record AccountMatch(
        User? User, string? Resolution, string? RejectReason, bool Linked, int? RevokedSessions)
    {
        public static AccountMatch SignIn(User user, string resolution, bool linked = false, int? revokedSessions = null)
            => new(user, resolution, null, linked, revokedSessions);

        public static AccountMatch Reject(string reason, User? user) => new(user, null, reason, false, null);
    }

    private sealed record GitHubUserResponse(
        [property: JsonPropertyName("id")] long Id,
        [property: JsonPropertyName("login")] string? Login);

    private sealed record GitHubEmailResponse(
        [property: JsonPropertyName("email")] string? Email,
        [property: JsonPropertyName("primary")] bool Primary,
        [property: JsonPropertyName("verified")] bool Verified);
}
