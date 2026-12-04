using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.SignalR;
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

    /// <summary>
    /// Records that a fresh read found the account refused, so the next check
    /// refuses at once instead of when a remembered "allowed" expires.
    /// </summary>
    void MarkRefused(Guid userId) { }

    /// <summary>
    /// Drops any remembered answer for the account, so the next check reads
    /// the account again (and refuses if it cannot).
    /// </summary>
    void Forget(Guid userId) { }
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

    public void MarkRefused(Guid userId) => cache.Set(KeyFor(userId), true, CacheFor);

    public void Forget(Guid userId) => cache.Remove(KeyFor(userId));

    private static string KeyFor(Guid userId) => "account-status:" + userId.ToString("N");

    public async Task<AccountStatus> CheckAsync(Guid userId, CancellationToken ct = default)
    {
        var key = KeyFor(userId);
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

        AccountStatus status;
        try
        {
            // A missing registration throws here and is refused like any
            // other failure to check.
            var gate = ctx.HttpContext.RequestServices.GetRequiredService<IAccountStatusGate>();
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
            await AccountAudit.EmitBoundedAsync(
                AccountAudit.TryResolveEmitter(ctx.HttpContext), userId, "session", Reason,
                ctx.HttpContext.RequestAborted);
        }
    }
}

/// <summary>
/// SignalR: the access token is only validated when a connection is opened,
/// so a socket opened before a deactivation would keep working. This re-checks
/// the account on every hub method call and drops the connection on refusal
/// or when the account cannot be checked. It also records each open
/// connection in <see cref="LiveConnectionRegistry"/> so
/// <see cref="LiveConnectionGuard"/> can close one that only receives and
/// never calls a hub method.
/// </summary>
public sealed class AccountStatusHubFilter(IAccountStatusGate gate, LiveConnectionRegistry connections)
    : Microsoft.AspNetCore.SignalR.IHubFilter
{
    public async ValueTask<object?> InvokeMethodAsync(
        Microsoft.AspNetCore.SignalR.HubInvocationContext invocationContext,
        Func<Microsoft.AspNetCore.SignalR.HubInvocationContext, ValueTask<object?>> next)
    {
        await EnsureAllowedAsync(invocationContext.Context);
        return await next(invocationContext);
    }

    public async Task OnConnectedAsync(
        Microsoft.AspNetCore.SignalR.HubLifetimeContext context,
        Func<Microsoft.AspNetCore.SignalR.HubLifetimeContext, Task> next)
    {
        await EnsureAllowedAsync(context.Context);
        // Tracked before the hub joins it to any group, so there is no moment
        // where it can receive without being covered by the periodic check.
        connections.Track(context.Context);
        try
        {
            await next(context);
        }
        catch
        {
            // SignalR does not run OnDisconnectedAsync for a connection whose
            // OnConnectedAsync threw.
            connections.Untrack(context.Context.ConnectionId);
            throw;
        }
    }

    public async Task OnDisconnectedAsync(
        Microsoft.AspNetCore.SignalR.HubLifetimeContext context,
        Exception? exception,
        Func<Microsoft.AspNetCore.SignalR.HubLifetimeContext, Exception?, Task> next)
    {
        connections.Untrack(context.Context.ConnectionId);
        await next(context, exception);
    }

    private async Task EnsureAllowedAsync(Microsoft.AspNetCore.SignalR.HubCallerContext caller)
    {
        if (LiveConnectionRegistry.AccountIdOf(caller) is not { } userId) return;

        bool refused;
        AccountStatus status = default;
        try
        {
            status = await gate.CheckAsync(userId, caller.ConnectionAborted);
            refused = status.Refused;
        }
        catch (Exception)
        {
            refused = true;
        }
        if (!refused) return;

        if (!status.FromCache)
        {
            await AccountAudit.EmitBoundedAsync(
                AccountAudit.TryResolveEmitter(caller.GetHttpContext()), userId, "hub",
                AccountStatusJwtEvents.Reason, caller.ConnectionAborted);
        }
        caller.Abort();
        throw new Microsoft.AspNetCore.SignalR.HubException("Unauthorized");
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

    /// <summary>
    /// For hot authentication paths: gives the audit sink two seconds and
    /// never throws. The refusal has already happened either way.
    /// </summary>
    public static async Task EmitBoundedAsync(
        ISensitiveActionEmitter? emitter, Guid userId, string path, string reason,
        CancellationToken ct = default, Guid? apiKeyId = null)
    {
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(TimeSpan.FromSeconds(2));
            await EmitCredentialRefusedAsync(emitter, userId, path, reason, cts.Token, apiKeyId);
        }
        catch (Exception)
        {
            // Best-effort.
        }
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
