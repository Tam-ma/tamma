using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>One runner's open socket. Sends are one at a time.</summary>
public sealed class RunnerChannelConnection(WebSocket socket, RunnerChannelSession session)
{
    private static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);
    private readonly SemaphoreSlim _send = new(1, 1);

    public RunnerChannelSession Session { get; } = session;

    public async Task SendAsync(string json, CancellationToken ct)
    {
        await _send.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes(json), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        finally
        {
            _send.Release();
        }
    }

    public Task CloseAsync(int code, string reason) => CloseSocketAsync(socket, code, reason);

    /// <summary>Closes the socket; a runner that does not answer the close within five seconds is dropped.</summary>
    internal static async Task CloseSocketAsync(WebSocket socket, int code, string reason)
    {
        using var wait = new CancellationTokenSource(CloseWait);
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseAsync((WebSocketCloseStatus)code, reason, wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Already gone.
        }
    }
}

/// <summary>
/// The live sockets, one per run session, and each session's recent replies. A newer socket for
/// the same session replaces the older one (the runner reconnected). The reply cache lets a
/// runner resend a message it got no answer to and get the same answer, so an ask is never
/// decided twice.
/// </summary>
public sealed class RunnerChannelRegistry
{
    private const int RepliesKept = 256;

    private readonly ConcurrentDictionary<(Guid, string), RunnerChannelConnection> _live = new();
    private readonly ConcurrentDictionary<(Guid, string), ReplyCache> _replies = new();

    /// <summary>Makes <paramref name="connection"/> the session's socket; returns the one it replaced.</summary>
    public RunnerChannelConnection? Swap(RunnerChannelConnection connection)
    {
        RunnerChannelConnection? old = null;
        _live.AddOrUpdate(Key(connection.Session), connection, (_, existing) => { old = existing; return connection; });
        return old;
    }

    public void Remove(RunnerChannelConnection connection)
        => _live.TryRemove(new KeyValuePair<(Guid, string), RunnerChannelConnection>(Key(connection.Session), connection));

    public bool IsConnected(Guid tenantId, string sessionId) => _live.ContainsKey((tenantId, sessionId));

    /// <summary>Sends a server-initiated message to the session's runner. False when it is not connected.</summary>
    public async Task<bool> PushAsync(Guid tenantId, string sessionId, RunnerMessage message, CancellationToken ct)
    {
        if (!_live.TryGetValue((tenantId, sessionId), out var connection)) return false;
        try
        {
            await connection.SendAsync(message.ToJson(), ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException)
        {
            return false;
        }
    }

    internal ReplyCache Replies(RunnerChannelSession session) => _replies.GetOrAdd(Key(session), _ => new ReplyCache(RepliesKept));

    private static (Guid, string) Key(RunnerChannelSession s) => (s.TenantId, s.SessionId);

    internal sealed class ReplyCache(int capacity)
    {
        private readonly Dictionary<string, RunnerMessage> _byId = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();
        private readonly object _gate = new();

        public bool TryGet(string id, out RunnerMessage reply)
        {
            lock (_gate) return _byId.TryGetValue(id, out reply!);
        }

        public void Add(string id, RunnerMessage reply)
        {
            lock (_gate)
            {
                if (!_byId.TryAdd(id, reply)) return;
                _order.Enqueue(id);
                while (_order.Count > capacity) _byId.Remove(_order.Dequeue());
            }
        }
    }
}

/// <summary>
/// Runs one runner socket: the first message must be <c>auth</c> with the run token (never in the
/// URL, which proxies log), then each message is handled by its type's handler and answered.
/// Every message in either direction is a DCB event tagged with the tenant, session and run;
/// events and logs carry the message's id, type and size, and what its handler chose to record,
/// never its raw payload or the token.
/// </summary>
public sealed class RunnerChannelSocketHost
{
    /// <summary>Close codes the runner acts on: 4401 the token is not valid or the run has ended
    /// (the runner retries a few times, then stops), 4409 a newer socket took over.</summary>
    public const int CloseUnauthorized = 4401;
    public const int CloseReplaced = 4409;

    private readonly RunnerChannelOptions _options;
    private readonly RunnerChannelSessions _sessions;
    private readonly RunnerChannelRegistry _registry;
    private readonly Dictionary<string, IRunnerMessageHandler> _handlers;
    private readonly RunnerChannelEvents _events;
    private readonly IRunnerRunLiveness _liveness;
    private readonly ILogger<RunnerChannelSocketHost> _logger;

    public RunnerChannelSocketHost(
        RunnerChannelOptions options,
        RunnerChannelSessions sessions,
        RunnerChannelRegistry registry,
        IEnumerable<IRunnerMessageHandler> handlers,
        RunnerChannelEvents events,
        IRunnerRunLiveness liveness,
        ILogger<RunnerChannelSocketHost> logger)
    {
        _options = options;
        _sessions = sessions;
        _registry = registry;
        _handlers = handlers.ToDictionary(h => h.Type, StringComparer.Ordinal);
        _events = events;
        _liveness = liveness;
        _logger = logger;
    }

    public async Task RunAsync(WebSocket socket, CancellationToken ct)
    {
        var session = await AuthenticateAsync(socket, ct).ConfigureAwait(false);
        if (session is null) return;

        var connection = new RunnerChannelConnection(socket, session.Value.Session);
        if (_registry.Swap(connection) is { } replaced)
            await replaced.CloseAsync(CloseReplaced, "replaced by a newer connection").ConfigureAwait(false);
        await _events.SessionAsync(RunnerChannelEventTypes.Connected, connection.Session, new { }).ConfigureAwait(false);
        await SendAsync(connection, RunnerMessage.Reply(session.Value.Auth, "welcome", new
        {
            sessionId = connection.Session.SessionId,
            runId = connection.Session.RunId,
            expiresAt = connection.Session.ExpiresAt,
        }), ct).ConfigureAwait(false);

        var reason = "closed by the runner";
        try
        {
            while (socket.State == WebSocketState.Open)
            {
                var text = await ReceiveTextAsync(socket, ct).ConfigureAwait(false);
                if (text is null) break;
                if (connection.Session.ExpiresAt <= _sessions.Now)
                {
                    await SendAsync(connection, RunnerMessage.Error(null, "token_expired", "The run token ran out; open a new session."), ct).ConfigureAwait(false);
                    await connection.CloseAsync(CloseUnauthorized, "token expired").ConfigureAwait(false);
                    reason = "token expired";
                    break;
                }
                await HandleAsync(connection, text, ct).ConfigureAwait(false);
            }
        }
        catch (MessageTooLargeException)
        {
            await connection.CloseAsync((int)WebSocketCloseStatus.MessageTooBig, "message too large").ConfigureAwait(false);
            reason = "message too large";
        }
        catch (WebSocketException)
        {
            reason = "connection lost";
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            reason = "server stopping";
        }
        finally
        {
            _registry.Remove(connection);
            await _events.SessionAsync(RunnerChannelEventTypes.Disconnected, connection.Session, new { reason }).ConfigureAwait(false);
        }
    }

    private async Task<(RunnerChannelSession Session, RunnerMessage Auth)?> AuthenticateAsync(WebSocket socket, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_options.AuthTimeout);
        string? text;
        try
        {
            text = await ReceiveTextAsync(socket, timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            text = null;
        }
        catch (Exception ex) when (ex is WebSocketException or MessageTooLargeException)
        {
            return null;
        }

        var auth = text is null ? null : RunnerMessage.TryParse(text, out _);
        var token = auth?.Type == "auth" && auth.Data["token"] is JsonValue v && v.GetValueKind() == JsonValueKind.String
            ? v.GetValue<string>() : null;
        var session = _sessions.Validate(token);
        if (session is not null && !await _liveness.IsLiveAsync(session, ct).ConfigureAwait(false))
            session = null; // the run's result is in: its token opens nothing
        if (auth is null || session is null)
        {
            _logger.LogInformation("A runner socket was refused: no valid auth message.");
            await SendRawAsync(socket, RunnerMessage.Error(auth, "unauthorized", "Send auth with a valid run token first."), ct).ConfigureAwait(false);
            await RunnerChannelConnection.CloseSocketAsync(socket, CloseUnauthorized, "unauthorized").ConfigureAwait(false);
            return null;
        }
        return (session, auth);
    }

    private async Task HandleAsync(RunnerChannelConnection connection, string text, CancellationToken ct)
    {
        var session = connection.Session;
        var message = RunnerMessage.TryParse(text, out var problem);
        if (message is null)
        {
            await SendAsync(connection, RunnerMessage.Error(null, "bad_message", problem!), ct).ConfigureAwait(false);
            return;
        }

        var replies = _registry.Replies(session);
        if (replies.TryGet(message.Id, out var earlier))
        {
            // A resend after a lost socket: same answer, not decided again.
            await _events.SessionAsync(RunnerChannelEventTypes.MessageReceived, session,
                new { id = message.Id, type = message.Type, bytes = text.Length, resent = true }, message.Type).ConfigureAwait(false);
            await SendAsync(connection, earlier, ct).ConfigureAwait(false);
            return;
        }

        RunnerHandled handled;
        if (!_handlers.TryGetValue(message.Type, out var handler))
        {
            handled = new RunnerHandled(RunnerMessage.Error(message, "unknown_type", $"No handler for '{message.Type}'."));
        }
        else
        {
            try
            {
                handled = await handler.HandleAsync(session, message, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogError(ex, "Runner message {Type} failed (tenant {TenantId}, session {SessionId}).",
                    message.Type, session.TenantId, session.SessionId);
                handled = new RunnerHandled(RunnerMessage.Error(message, "handler_failed", "The server could not handle this message."));
            }
        }

        await _events.SessionAsync(RunnerChannelEventTypes.MessageReceived, session,
            new { id = message.Id, type = message.Type, bytes = text.Length, record = handled.Record }, message.Type).ConfigureAwait(false);
        replies.Add(message.Id, handled.Reply);
        await SendAsync(connection, handled.Reply, ct).ConfigureAwait(false);
    }

    private async Task SendAsync(RunnerChannelConnection connection, RunnerMessage message, CancellationToken ct)
    {
        await connection.SendAsync(message.ToJson(), ct).ConfigureAwait(false);
        await _events.SessionAsync(RunnerChannelEventTypes.MessageSent, connection.Session,
            new { id = message.Id, type = message.Type, replyTo = message.ReplyTo }, message.Type).ConfigureAwait(false);
    }

    private static async Task SendRawAsync(WebSocket socket, RunnerMessage message, CancellationToken ct)
    {
        try
        {
            if (socket.State == WebSocketState.Open)
                await socket.SendAsync(Encoding.UTF8.GetBytes(message.ToJson()), WebSocketMessageType.Text, true, ct).ConfigureAwait(false);
        }
        catch (WebSocketException)
        {
            // Gone already.
        }
    }

    /// <summary>The next text message, or null when the runner closed the socket.</summary>
    private async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "closed", CancellationToken.None).ConfigureAwait(false);
                return null;
            }
            if (message.Length + result.Count > _options.MaxMessageBytes) throw new MessageTooLargeException();
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            if (result.MessageType != WebSocketMessageType.Text) { message.SetLength(0); continue; }
            return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    private sealed class MessageTooLargeException : Exception;
}
