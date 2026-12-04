using System.Collections.Concurrent;
using Microsoft.AspNetCore.SignalR;
using Microsoft.EntityFrameworkCore;
using Tamma.Api.Services.Audit;
using Tamma.Data;

namespace Tamma.Api.Auth;

/// <summary>
/// The SignalR connections currently open on this process that belong to a
/// user account, so they can be closed from outside a hub call. Connections
/// whose subject is not an account id (service principals) are not tracked:
/// there is no account behind them to deactivate.
/// </summary>
public sealed class LiveConnectionRegistry
{
    private readonly ConcurrentDictionary<string, (Guid UserId, HubCallerContext Caller)> _open = new();

    public int Count => _open.Count;

    /// <summary>The account id behind a connection, or null when its subject
    /// is not an account id. Service and installation API keys carry an owner
    /// id that can look like one but is not a row in <c>users</c>.</summary>
    public static Guid? AccountIdOf(HubCallerContext caller)
    {
        var user = caller.User;
        if (user is null) return null;
        if (user.FindFirst("scope")?.Value is "service" or "installation") return null;
        return user.GetUserId();
    }

    public void Track(HubCallerContext caller)
    {
        if (AccountIdOf(caller) is not { } userId) return;
        _open[caller.ConnectionId] = (userId, caller);
    }

    public void Untrack(string connectionId) => _open.TryRemove(connectionId, out _);

    /// <summary>Forgets connections that have already ended and returns the
    /// distinct accounts behind the rest.</summary>
    public IReadOnlyCollection<Guid> AccountsWithOpenConnections()
    {
        var accounts = new HashSet<Guid>();
        foreach (var (connectionId, entry) in _open)
        {
            if (entry.Caller.ConnectionAborted.IsCancellationRequested)
                _open.TryRemove(connectionId, out _);
            else
                accounts.Add(entry.UserId);
        }
        return accounts;
    }

    /// <summary>Closes and forgets every open connection of one account.
    /// Returns how many were closed.</summary>
    public int Close(Guid userId)
    {
        var closed = 0;
        foreach (var (connectionId, entry) in _open)
        {
            if (entry.UserId != userId) continue;
            if (!_open.TryRemove(connectionId, out _)) continue;
            try { entry.Caller.Abort(); }
            catch (Exception) { /* already gone */ }
            closed++;
        }
        return closed;
    }
}

/// <summary>
/// Closes the open SignalR connections of a deactivated or deleted account.
/// A connection that only receives never calls a hub method, so the per-call
/// check in <see cref="AccountStatusHubFilter"/> never runs for it. Every
/// <see cref="Interval"/> this reads the current state of each account that
/// has an open connection here, straight from the database (not the
/// remembered answer), and closes the refused ones. A deactivation therefore
/// stops delivery within the same 30 seconds as the access-token check,
/// however the account was deactivated and whichever process did it. If the
/// accounts cannot be read, every tracked connection is closed: clients
/// reconnect, and the reconnect is checked like any other request.
/// </summary>
public sealed class LiveConnectionGuard(
    LiveConnectionRegistry connections,
    IServiceScopeFactory scopes,
    IAccountStatusGate gate,
    ILogger<LiveConnectionGuard> logger) : BackgroundService
{
    public static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    /// <summary>Longest one read of the accounts may take before it counts as failed.</summary>
    public static readonly TimeSpan ReadTimeout = TimeSpan.FromSeconds(5);

    /// <summary>Longest the audit events of one check may take in total.</summary>
    public static readonly TimeSpan AuditBudget = TimeSpan.FromSeconds(2);

    public const string Path = "hub_connection";
    public const string UnavailableReason = "account_status_unavailable";

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(Interval);
        try
        {
            while (await timer.WaitForNextTickAsync(stoppingToken))
            {
                try
                {
                    await SweepOnceAsync(stoppingToken);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !stoppingToken.IsCancellationRequested)
                {
                    logger.LogError(ex, "Live connection check failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
    }

    public async Task SweepOnceAsync(CancellationToken ct = default)
    {
        var accounts = connections.AccountsWithOpenConnections();
        if (accounts.Count == 0) return;

        IReadOnlyCollection<Guid> refused;
        var reason = AccountStatusJwtEvents.Reason;
        using var scope = scopes.CreateScope();
        try
        {
            // A stalled database must not hold the next check back.
            using var readLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            readLimit.CancelAfter(ReadTimeout);
            var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
            // Soft-deleted rows are hidden by the query filter; look past it.
            refused = await db.Users
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(u => accounts.Contains(u.Id) && (!u.IsActive || u.DeletedAt != null))
                .Select(u => u.Id)
                .ToListAsync(readLimit.Token)
                .WaitAsync(readLimit.Token);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // Could not confirm these accounts are still allowed: close them all.
            logger.LogWarning(
                ex, "Could not check accounts behind {Count} open connection(s); closing them", accounts.Count);
            refused = accounts;
            reason = UnavailableReason;
        }
        if (refused.Count == 0) return;

        ISensitiveActionEmitter? emitter = null;
        try { emitter = scope.ServiceProvider.GetService<ISensitiveActionEmitter>(); }
        catch (Exception) { /* audit is best-effort; the close is not */ }

        // Close first, then audit: a slow audit sink must not delay the close.
        var closedFor = new List<Guid>();
        foreach (var userId in refused)
        {
            // Refused: remember it, so the client's reconnect is refused at
            // once. Unknown: drop any remembered "allowed", so the reconnect
            // has to read the account again and is refused while that fails.
            if (reason == AccountStatusJwtEvents.Reason) gate.MarkRefused(userId);
            else gate.Forget(userId);
            if (connections.Close(userId) > 0) closedFor.Add(userId);
        }
        foreach (var userId in closedFor)
        {
            logger.LogInformation(
                "Closed open connections for account {UserId}: {Reason}", userId, reason);
        }

        // One time limit for all of this check's events, so a slow or
        // unreachable audit sink cannot delay the next check.
        using var auditLimit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        auditLimit.CancelAfter(AuditBudget);
        try
        {
            foreach (var userId in closedFor)
            {
                await AccountAudit.EmitBoundedAsync(emitter, userId, Path, reason, auditLimit.Token)
                    .WaitAsync(auditLimit.Token);
            }
        }
        catch (OperationCanceledException)
        {
            logger.LogWarning(
                "Audit events for {Count} closed account(s) did not finish in time", closedFor.Count);
        }
    }
}
