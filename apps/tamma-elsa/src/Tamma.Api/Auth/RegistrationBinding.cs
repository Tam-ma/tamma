using System.Security.Cryptography;
using System.Text;

namespace Tamma.Api.Auth;

/// <summary>
/// Ties an email verification to the browser that set the account's password.
///
/// <para><c>Register</c> hands the registering browser an HttpOnly cookie whose
/// value is a keyed hash of the new account's id and password hash. When a
/// verification link is opened, the cookie is recomputed from the row: a match
/// means "this browser set the password this account still has", so the
/// password is kept. No cookie, or one that does not match, means the person
/// verifying has not shown they chose the password, and it is discarded.</para>
///
/// <para>The value carries no secret a browser could use elsewhere: it is only
/// ever compared against a fresh computation, and it stops matching the moment
/// the password changes. Nothing is stored server-side.</para>
/// </summary>
public static class RegistrationBinding
{
    public const string CookieName = "tamma_reg";

    /// <summary>The auth route group; the cookie is sent nowhere else.</summary>
    public const string CookiePath = "/api/v1/auth";

    private const string KeyLabel = "tamma.registration-binding.v1";

    /// <summary>
    /// The binding value for this account, or <c>null</c> when it cannot be
    /// computed (no signing secret, or the account has no password). A null
    /// binding never matches anything.
    /// </summary>
    public static string? Compute(IConfiguration config, Guid userId, string? passwordHash)
    {
        var secret = config["Jwt:Secret"];
        if (string.IsNullOrEmpty(secret) || Encoding.UTF8.GetByteCount(secret) < 32) return null;
        if (userId == Guid.Empty || string.IsNullOrEmpty(passwordHash)) return null;

        // Derive a key that is only ever used for this purpose, so the value
        // cannot be confused with anything else signed with the JWT secret.
        var key = HMACSHA256.HashData(Encoding.UTF8.GetBytes(secret), Encoding.UTF8.GetBytes(KeyLabel));
        try
        {
            var mac = HMACSHA256.HashData(
                key, Encoding.UTF8.GetBytes($"{userId:N}|{passwordHash}"));
            return Convert.ToBase64String(mac).TrimEnd('=').Replace('+', '-').Replace('/', '_');
        }
        finally
        {
            CryptographicOperations.ZeroMemory(key);
        }
    }

    /// <summary>Constant-time check of a presented cookie value. Fails closed.</summary>
    public static bool Matches(IConfiguration config, Guid userId, string? passwordHash, string? presented)
    {
        if (string.IsNullOrEmpty(presented) || presented.Length > 128) return false;
        var expected = Compute(config, userId, passwordHash);
        if (expected is null) return false;
        return CryptographicOperations.FixedTimeEquals(
            Encoding.UTF8.GetBytes(expected), Encoding.UTF8.GetBytes(presented));
    }

    /// <summary>
    /// HttpOnly, Secure, and scoped to the auth routes. The Domain follows the
    /// session cookie's (<c>Cookie:Domain</c>, else <c>Auth:CookieDomain</c>):
    /// the dashboard is served on more than one host and the emailed link
    /// always points at one of them, so a host-only cookie would not come
    /// back and every sign-up started on the other host would lose its
    /// password. With no domain configured the cookie is host-only.
    /// </summary>
    public static CookieOptions BuildCookieOptions(IConfiguration config, TimeSpan maxAge)
    {
        var options = BuildDeleteOptions(config);
        options.HttpOnly = true;
        options.Secure = true;
        options.SameSite = SameSiteMode.Lax;
        options.MaxAge = maxAge;
        return options;
    }

    /// <summary>Path and Domain must match the set for the browser to drop it.</summary>
    public static CookieOptions BuildDeleteOptions(IConfiguration config)
    {
        var options = new CookieOptions { Path = CookiePath, Secure = true, HttpOnly = true };
        var domain = config["Cookie:Domain"];
        if (string.IsNullOrWhiteSpace(domain)) domain = config["Auth:CookieDomain"];
        if (!string.IsNullOrWhiteSpace(domain)) options.Domain = domain;
        return options;
    }
}
