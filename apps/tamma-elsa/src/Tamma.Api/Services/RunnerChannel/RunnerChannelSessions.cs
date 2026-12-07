using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>One run's channel session: the tenant, the dispatched session id and the Actions run it is bound to.</summary>
public sealed record RunnerChannelSession(
    Guid TenantId, string SessionId, string Repository, long RunId, DateTime ExpiresAt);

/// <summary>The two kinds of signed token the channel uses.</summary>
public enum RunnerTokenKind
{
    /// <summary>
    /// What the session route returns: single use and short-lived. It travels from the
    /// <c>tamma-channel</c> job to the agent's job as a job output, and GitHub shows a step's
    /// inputs in the job log, so it is good for one socket <c>auth</c> only.
    /// </summary>
    Ticket,

    /// <summary>What the socket hands back in <c>welcome</c>, over TLS: the runner keeps it in
    /// memory to reconnect. It never appears in a log.</summary>
    Run,
}

/// <summary>
/// The channel's tokens. A token is the session (tenant, session id, repository, run id, expiry)
/// and its kind, signed with HMAC-SHA256 under a server key, so any API process validates it and
/// it survives a restart without being stored anywhere. It holds no secret of its own and is
/// never logged. Whether the run is still going is checked separately, each time a socket
/// authenticates (<see cref="IRunnerRunLiveness"/>). A ticket is redeemed once
/// (<see cref="TryRedeem"/>). A dispatch binds to the first Actions run that proves it.
/// </summary>
public sealed class RunnerChannelSessions
{
    private const int KeySize = 32;
    private static readonly byte[] DerivationInfo = Encoding.UTF8.GetBytes("tamma.runner-channel.token.v1");

    /// <summary>A binding older than this is dropped: no run token outlives it.</summary>
    private static readonly TimeSpan BindingKept = TimeSpan.FromHours(7);

    private readonly ConcurrentDictionary<(Guid Tenant, string Session, long Dispatch), (long RunId, DateTime At)> _boundRuns = new();
    private readonly ConcurrentDictionary<string, DateTime> _redeemed = new(StringComparer.Ordinal);
    private readonly TimeProvider _clock;
    private readonly byte[] _key;

    /// <param name="clock">The clock; the system clock when null.</param>
    /// <param name="key">The 32-byte signing key; a random one (tokens die with the process) when null.</param>
    public RunnerChannelSessions(TimeProvider? clock = null, byte[]? key = null)
    {
        if (key is not null && key.Length != KeySize)
            throw new ArgumentException($"The runner channel key must be {KeySize} bytes.", nameof(key));
        _clock = clock ?? TimeProvider.System;
        _key = key ?? RandomNumberGenerator.GetBytes(KeySize);
    }

    /// <summary>
    /// The signing key: <c>RunnerChannel:TokenKey</c> (base64, 32 bytes), else derived (HKDF) from
    /// <c>Cranl:EncryptionKey</c>, which every deployment that stores tenant connection strings
    /// sets, else null (a random key; tokens then do not survive a restart).
    /// </summary>
    public static byte[]? KeyFrom(IConfiguration configuration)
    {
        var own = configuration["RunnerChannel:TokenKey"];
        if (!string.IsNullOrWhiteSpace(own))
        {
            var bytes = Convert.FromBase64String(own);
            if (bytes.Length != KeySize) throw new InvalidOperationException($"RunnerChannel:TokenKey must decode to {KeySize} bytes.");
            return bytes;
        }
        var shared = configuration["Cranl:EncryptionKey"];
        if (string.IsNullOrWhiteSpace(shared)) return null;
        return HKDF.DeriveKey(HashAlgorithmName.SHA256, Convert.FromBase64String(shared), KeySize, salt: null, info: DerivationInfo);
    }

    /// <summary>
    /// Binds one dispatch of <paramref name="sessionId"/> (its wait's <paramref name="dispatchedAt"/>,
    /// so a re-dispatched session binds afresh) to <paramref name="runId"/>. True when the dispatch
    /// was free or is already bound to the same run.
    /// </summary>
    public bool TryBind(Guid tenantId, string sessionId, DateTime dispatchedAt, long runId)
    {
        var now = Now;
        foreach (var (key, bound) in _boundRuns)
            if (now - bound.At > BindingKept) _boundRuns.TryRemove(key, out _);
        return _boundRuns.GetOrAdd((tenantId, sessionId, dispatchedAt.Ticks), (runId, now)).RunId == runId;
    }

    /// <summary>A <paramref name="kind"/> token for <paramref name="session"/>. The caller hands it to the runner and never logs it.</summary>
    public string Issue(RunnerChannelSession session, RunnerTokenKind kind)
    {
        var payload = Base64Url(JsonSerializer.SerializeToUtf8Bytes(new Payload(
            1, kind == RunnerTokenKind.Ticket ? "ticket" : "run", Guid.NewGuid().ToString("N"),
            session.TenantId, session.SessionId, session.Repository, session.RunId,
            new DateTimeOffset(DateTime.SpecifyKind(session.ExpiresAt, DateTimeKind.Utc)).ToUnixTimeSeconds())));
        return $"{payload}.{Base64Url(Sign(payload))}";
    }

    /// <summary>The session a <paramref name="kind"/> <paramref name="token"/> was issued for, and
    /// the token's own id; null when it is not one of this server's tokens of that kind or ran out.</summary>
    public (RunnerChannelSession Session, string TokenId)? Validate(string? token, RunnerTokenKind kind)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Length > 2048) return null;
        var dot = token.IndexOf('.');
        if (dot <= 0 || dot != token.LastIndexOf('.')) return null;
        var payload = token[..dot];
        var signature = FromBase64Url(token[(dot + 1)..]);
        if (signature is null || !CryptographicOperations.FixedTimeEquals(signature, Sign(payload))) return null;

        Payload? body;
        try { body = JsonSerializer.Deserialize<Payload>(FromBase64Url(payload) ?? []); }
        catch (JsonException) { return null; }
        if (body is null || body.V != 1 || body.TenantId == Guid.Empty || string.IsNullOrEmpty(body.SessionId)
            || string.IsNullOrEmpty(body.Id)
            || body.Kind != (kind == RunnerTokenKind.Ticket ? "ticket" : "run")) return null;
        var expires = DateTimeOffset.FromUnixTimeSeconds(body.Exp).UtcDateTime;
        if (expires <= Now) return null;
        return (new RunnerChannelSession(body.TenantId, body.SessionId, body.Repository ?? "", body.RunId, expires), body.Id);
    }

    /// <summary>
    /// Spends a ticket: true the first time for <paramref name="ticketId"/>, false after. A spent
    /// ticket is remembered until it would have run out anyway.
    /// </summary>
    public bool TryRedeem(string ticketId, DateTime expiresAt)
    {
        var now = Now;
        foreach (var (id, until) in _redeemed)
            if (until <= now) _redeemed.TryRemove(id, out _);
        return _redeemed.TryAdd(ticketId, expiresAt);
    }

    public DateTime Now => _clock.GetUtcNow().UtcDateTime;

    private byte[] Sign(string payload) => HMACSHA256.HashData(_key, Encoding.ASCII.GetBytes(payload));

    private static string Base64Url(byte[] bytes)
        => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private static byte[]? FromBase64Url(string text)
    {
        var s = text.Replace('-', '+').Replace('_', '/');
        s = s.PadRight(s.Length + (4 - s.Length % 4) % 4, '=');
        try { return Convert.FromBase64String(s); }
        catch (FormatException) { return null; }
    }

    private sealed record Payload(
        [property: JsonPropertyName("v")] int V,
        [property: JsonPropertyName("k")] string? Kind,
        [property: JsonPropertyName("n")] string? Id,
        [property: JsonPropertyName("t")] Guid TenantId,
        [property: JsonPropertyName("s")] string SessionId,
        [property: JsonPropertyName("repo")] string? Repository,
        [property: JsonPropertyName("r")] long RunId,
        [property: JsonPropertyName("exp")] long Exp);
}

/// <summary>Whether the run a session belongs to is still going (its wait is pending).</summary>
public interface IRunnerRunLiveness
{
    Task<bool> IsLiveAsync(RunnerChannelSession session, CancellationToken ct);
}

/// <summary>
/// A run is live while Tamma's wait for it is pending in the tenant's database: once the run's
/// result is in, its token opens no socket. A failed lookup counts as not live (fail closed).
/// </summary>
public sealed class AgentRunWaitLiveness(IServiceScopeFactory scopes, ILogger<AgentRunWaitLiveness> logger) : IRunnerRunLiveness
{
    public async Task<bool> IsLiveAsync(RunnerChannelSession session, CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var waits = scope.ServiceProvider.GetRequiredService<Tamma.Data.Repositories.IAgentRunWaitRepository>();
            var wait = await waits.FindPendingBySessionByTenantAsync(session.TenantId, session.SessionId, ct).ConfigureAwait(false);
            return wait is not null && string.Equals(wait.Repository, session.Repository, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "Could not check that a runner's run is still going; the socket is refused.");
            return false;
        }
    }
}
