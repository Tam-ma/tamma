using Microsoft.AspNetCore.Http;

namespace Tamma.Api.Middleware;

/// <summary>
/// The rate-limit partition of a person's request: their active tenant, so one tenant's
/// requests never use up another's window. The limiter runs before
/// <see cref="TenantContextMiddleware"/>, so the tenant is read from the token's claims
/// (the same claims it resolves first); a token with none falls back to the user, then to one
/// shared partition.
/// </summary>
public static class TenantRateLimitPartition
{
    public static string KeyFor(HttpContext http)
    {
        var user = http.User;
        var tenant = user.FindFirst("active_tenant_id")?.Value
            ?? user.FindFirst("tenantId")?.Value
            ?? user.FindFirst("tid")?.Value;
        if (!string.IsNullOrWhiteSpace(tenant)) return "tenant:" + tenant;
        var id = Tamma.Api.Auth.ClaimsPrincipalExtensions.GetUserIdString(user);
        return string.IsNullOrWhiteSpace(id) ? "anonymous" : "user:" + id;
    }
}
