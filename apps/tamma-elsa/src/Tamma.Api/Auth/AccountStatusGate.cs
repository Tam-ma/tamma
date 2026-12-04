using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.Extensions.Caching.Memory;
using Tamma.Api.Services.Audit;
using Tamma.Core.Audit;
using Tamma.Data.Repositories;

namespace Tamma.Api.Auth;

/// <summary>Answer from <see cref="IAccountStatusGate"/>.</summary>
/// <param name="Refused">The account is deactivated or deleted.</param>
/// <param name="FromCache">The answer was remembered from a recent check.</param>
public readonly record struct AccountStatus(bool Refused, bool FromCache);

/// <summary>
/// Says whether the account behind an already-valid credential may still use
/// it. An access JWT lives for 15 minutes and carries no account state, so
/// without this a deactivated account keeps working until the token expires.
/// </summary>
public interface IAccountStatusGate
{
    Task<AccountStatus> CheckAsync(Guid userId, CancellationToken ct = default);
}

/// <summary>
/// Reads the account row, remembering each answer for a short time so the
/// per-request cost is one cache lookup. A deactivation therefore takes effect
/// on every path within <see cref="CacheFor"/>. A failed read is not caught
/// here: the caller refuses the credential.
/// </summary>
public sealed class AccountStatusGate(IServiceScopeFactory scopes, IMemoryCache cache) : IAccountStatusGate
{
    public static readonly TimeSpan CacheFor = TimeSpan.FromSeconds(30);

    public async Task<AccountStatus> CheckAsync(Guid userId, CancellationToken ct = default)
    {
        var key = "account-status:" + userId.ToString("N");
        if (cache.TryGetValue(key, out bool remembered))
            return new AccountStatus(remembered, FromCache: true);

        using var scope = scopes.CreateScope();
        var refused = await scope.ServiceProvider.GetRequiredService<IUserRepository>().IsRefusedAsync(userId);
        cache.Set(key, refused, CacheFor);
        return new AccountStatus(refused, FromCache: false);
    }
}

/// <summary>
/// JWT bearer hook: after the signature and lifetime checks pass, refuse the
/// token if its account has been deactivated.
/// </summary>
public static class AccountStatusJwtEvents
{
    public const string Reason = "account_deactivated";

    public static async Task OnTokenValidated(TokenValidatedContext ctx)
    {
        var sub = ctx.Principal?.FindFirst(System.IdentityModel.Tokens.Jwt.JwtRegisteredClaimNames.Sub)?.Value
            ?? ctx.Principal?.FindFirst(System.Security.Claims.ClaimTypes.NameIdentifier)?.Value;
        // Tokens whose subject is not an account id are not account credentials.
        if (!Guid.TryParse(sub, out var userId)) return;

        var gate = ctx.HttpContext.RequestServices.GetService<IAccountStatusGate>();
        if (gate is null) return;

        AccountStatus status;
        try
        {
            status = await gate.CheckAsync(userId, ctx.HttpContext.RequestAborted);
        }
        catch (Exception)
        {
            // Could not confirm the account is still allowed: refuse.
            ctx.Fail("Account status unavailable");
            return;
        }

        if (!status.Refused) return;

        ctx.Fail("Account deactivated");
        // One event per fresh check, not one per request.
        if (!status.FromCache)
        {
            await AccountAudit.EmitCredentialRefusedAsync(
                AccountAudit.TryResolveEmitter(ctx.HttpContext), userId, "session", Reason,
                ctx.HttpContext.RequestAborted);
        }
    }
}

/// <summary>
/// Audit helpers shared by every place that refuses a credential because of
/// the account behind it. Events carry ids and a machine-readable outcome
/// only: no email, no token, no key material.
/// </summary>
public static class AccountAudit
{
    public static ISensitiveActionEmitter? TryResolveEmitter(HttpContext? context)
    {
        try { return context?.RequestServices?.GetService<ISensitiveActionEmitter>(); }
        catch { return null; }
    }

    public static async Task EmitCredentialRefusedAsync(
        ISensitiveActionEmitter? emitter, Guid userId, string path, string reason,
        CancellationToken ct = default, Guid? apiKeyId = null)
    {
        if (emitter is null) return;

        var tags = new Dictionary<string, string?>
        {
            ["userId"] = userId.ToString("D"),
            ["path"] = path,
            ["reason"] = reason,
            ["source"] = "auth",
        };
        var data = new Dictionary<string, object?>
        {
            ["userId"] = userId.ToString("D"),
            ["path"] = path,
            ["reason"] = reason,
        };
        if (apiKeyId is { } keyId)
        {
            tags["apiKeyId"] = keyId.ToString("D");
            data["apiKeyId"] = keyId.ToString("D");
        }

        await emitter.EmitAsync(
            SensitiveAction.ForPlatform(SensitiveActionCatalog.CredentialRefused, tenantId: null, userId, tags, data),
            ct);
    }
}
