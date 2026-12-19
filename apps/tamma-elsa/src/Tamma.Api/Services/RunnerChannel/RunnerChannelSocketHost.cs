using System.Collections.Concurrent;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.Api.Services.RunnerChannel;

/// <summary>
/// One runner's open socket. Sends and closes go one at a time (a WebSocket allows one send at
/// a time); the socket's own loop is the only reader.
/// </summary>
public sealed class RunnerChannelConnection(WebSocket socket, RunnerChannelSession session)
{
    internal static readonly TimeSpan CloseWait = TimeSpan.FromSeconds(5);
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

    /// <summary>
    /// Sends the close frame (after any send in progress) and leaves the reading to the socket's
    /// loop, which ends when the runner answers. A runner that does not take the close within
    /// five seconds is dropped. Never throws.
    /// </summary>
    public async Task CloseAsync(int code, string reason)
    {
        using var wait = new CancellationTokenSource(CloseWait);
        var entered = false;
        try
        {
            await _send.WaitAsync(wait.Token).ConfigureAwait(false);
            entered = true;
            await CloseOutputAsync(socket, code, reason, wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            socket.Abort();
        }
        finally
        {
            if (entered) _send.Release();
        }
    }

    /// <summary>Sends the close frame on a socket nobody else is sending on. Never throws.</summary>
    internal static async Task CloseOutputAsync(WebSocket socket, int code, string reason, CancellationToken ct)
    {
        try
        {
            if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                await socket.CloseOutputAsync((WebSocketCloseStatus)code, reason, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            socket.Abort();
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            // Already gone.
        }
    }
}

/// <summary>
/// The live sockets, one per run session, and each session's recent replies. A newer socket for
/// the same session replaces the older one (the runner reconnected). The reply cache lets a
/// runner resend a message it got no answer to and get the same answer, so an ask is never
/// decided twice, including while the first copy is still being decided.
/// </summary>
public sealed class RunnerChannelRegistry(TimeProvider? clock = null)
{
    private const int RepliesKept = 256;

    /// <summary>A session's replies are dropped this long after its last message: no run token outlives it.</summary>
    private static readonly TimeSpan RepliesIdle = TimeSpan.FromHours(7);

    private readonly TimeProvider _clock = clock ?? TimeProvider.System;
    private readonly ConcurrentDictionary<(Guid, string), RunnerChannelConnection> _live = new();
    private readonly ConcurrentDictionary<(Guid, string), ReplyCache> _replies = new();
    private int _sweep;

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

    internal RunnerChannelConnection? Live(Guid tenantId, string sessionId)
        => _live.TryGetValue((tenantId, sessionId), out var connection) ? connection : null;

    internal ReplyCache Replies(RunnerChannelSession session)
    {
        var now = _clock.GetUtcNow().UtcDateTime;
        if (Interlocked.Increment(ref _sweep) % 64 == 0)
        {
            foreach (var (key, cache) in _replies)
                if (now - cache.LastUsed > RepliesIdle && !_live.ContainsKey(key)) _replies.TryRemove(key, out _);
        }
        var replies = _replies.GetOrAdd(Key(session), _ => new ReplyCache(RepliesKept));
        replies.LastUsed = now;
        return replies;
    }

    private static (Guid, string) Key(RunnerChannelSession s) => (s.TenantId, s.SessionId);

    internal sealed class ReplyCache(int capacity)
    {
        private readonly Dictionary<string, Task<RunnerHandled>> _byId = new(StringComparer.Ordinal);
        private readonly Queue<string> _order = new();
        private readonly object _gate = new();

        public DateTime LastUsed { get; set; }

        /// <summary>
        /// The answer to message <paramref name="id"/>: the one already given or being worked out,
        /// or a new one from <paramref name="start"/>. <c>Started</c> is true only for the call that
        /// started it. An answer that failed is forgotten, so a resend tries again.
        /// </summary>
        public (Task<RunnerHandled> Answer, bool Started) GetOrStart(string id, Func<Task<RunnerHandled>> start)
        {
            TaskCompletionSource<RunnerHandled> slot;
            lock (_gate)
            {
                if (_byId.TryGetValue(id, out var existing)) return (existing, false);
                slot = new TaskCompletionSource<RunnerHandled>(TaskCreationOptions.RunContinuationsAsynchronously);
                _byId[id] = slot.Task;
                _order.Enqueue(id);
                while (_order.Count > capacity) _byId.Remove(_order.Dequeue());
            }
            _ = RunAsync(id, slot, start);
            return (slot.Task, true);
        }

        private async Task RunAsync(string id, TaskCompletionSource<RunnerHandled> slot, Func<Task<RunnerHandled>> start)
        {
            try
            {
                var handled = await start().ConfigureAwait(false);
                if (handled.Failed) Forget(id, slot.Task);
                slot.SetResult(handled);
            }
            catch (Exception ex)
            {
                Forget(id, slot.Task);
                slot.SetException(ex);
            }
        }

        private void Forget(string id, Task<RunnerHandled> answer)
        {
            lock (_gate)
            {
                if (_byId.TryGetValue(id, out var current) && current == answer) _byId.Remove(id);
            }
        }
    }
}

/// <summary>
/// Runs one runner socket: the first message must be <c>auth</c> with the run's single-use
/// ticket (answered in <c>welcome</c> with a run token for reconnecting) or with that run token;
/// never in the URL, which proxies log. Then each message is handled by its type's handler and
/// answered; messages are handled side by side, each within <see cref="RunnerChannelOptions.HandlerTimeout"/>,
/// and a handler keeps running when the socket drops, so a resend gets its answer. Every message
/// in either direction is a DCB event tagged with the tenant, session and run; events and logs
/// carry the message's id, type and size, and what its handler chose to record, never its raw
/// payload or a token.
/// </summary>
public sealed class RunnerChannelSocketHost
{
    /// <summary>Close codes the runner acts on: 4401 the token is not valid or the run has ended
    /// (the runner retries a few times, then stops), 4409 a newer socket took over.</summary>
    public const int CloseUnauthorized = 4401;
    public const int CloseReplaced = 4409;

    /// <summary>Messages of one socket handled at the same time; the next waits.</summary>
    private const int InFlightPerSocket = 16;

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

    /// <summary>Sends a server-initiated message to the session's runner and records it. False when it is not connected.</summary>
    public async Task<bool> PushAsync(Guid tenantId, string sessionId, RunnerMessage message, CancellationToken ct)
    {
        if (_registry.Live(tenantId, sessionId) is not { } connection) return false;
        try
        {
            await SendAsync(connection, message, ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException)
        {
            return false;
        }
    }

    public async Task RunAsync(WebSocket socket, CancellationToken ct)
    {
        var auth = await AuthenticateAsync(socket, ct).ConfigureAwait(false);
        if (auth is null) return;

        var connection = new RunnerChannelConnection(socket, auth.Value.Session);
        var replaced = _registry.Swap(connection);
        var reason = "closed by the runner";
        // Not disposed: handlers still running after the socket ends release it.
        var inFlight = new SemaphoreSlim(InFlightPerSocket, InFlightPerSocket);
        try
        {
            // The old socket is often half-open (that is why the runner reconnected): close it
            // without making the new one wait.
            if (replaced is not null) _ = replaced.CloseAsync(CloseReplaced, "replaced by a newer connection");
            await _events.SessionAsync(RunnerChannelEventTypes.Connected, connection.Session,
                new { by = auth.Value.RunToken is null ? "run_token" : "ticket" }).ConfigureAwait(false);
            await SendAsync(connection, RunnerMessage.Reply(auth.Value.Auth, "welcome", new
            {
                sessionId = connection.Session.SessionId,
                runId = connection.Session.RunId,
                expiresAt = connection.Session.ExpiresAt,
                token = auth.Value.RunToken,
            }), ct).ConfigureAwait(false);

            while (socket.State == WebSocketState.Open)
            {
                var text = await ReceiveTextAsync(socket, ct).ConfigureAwait(false);
                if (text is null)
                {
                    await connection.CloseAsync((int)WebSocketCloseStatus.NormalClosure, "closed").ConfigureAwait(false);
                    break;
                }
                if (connection.Session.ExpiresAt <= _sessions.Now)
                {
                    await SendAsync(connection, RunnerMessage.Error(null, "token_expired",
                        "The run token ran out (it lasts as long as GitHub's longest job); the channel ends here."), ct).ConfigureAwait(false);
                    await connection.CloseAsync(CloseUnauthorized, "token expired").ConfigureAwait(false);
                    reason = "token expired";
                    break;
                }
                await inFlight.WaitAsync(ct).ConfigureAwait(false);
                _ = HandleAsync(connection, text, inFlight);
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

    private async Task<(RunnerChannelSession Session, RunnerMessage Auth, string? RunToken)?> AuthenticateAsync(WebSocket socket, CancellationToken ct)
    {
        string? text;
        var receive = ReceiveTextAsync(socket, ct);
        try
        {
            if (await Task.WhenAny(receive, Task.Delay(_options.AuthTimeout, ct)).ConfigureAwait(false) != receive)
            {
                // No auth in time. The receive is still pending, so only the close frame is sent.
                await RefuseAsync(socket, null, CloseUnauthorized, "auth timeout", ct).ConfigureAwait(false);
                socket.Abort();
                await IgnoreAsync(receive).ConfigureAwait(false);
                return null;
            }
            text = await receive.ConfigureAwait(false);
        }
        catch (MessageTooLargeException)
        {
            await RefuseAsync(socket, null, (int)WebSocketCloseStatus.MessageTooBig, "message too large", ct).ConfigureAwait(false);
            return null;
        }
        catch (WebSocketException)
        {
            return null;
        }

        var auth = text is null ? null : RunnerMessage.TryParse(text, out _);
        string? Field(string name) => auth?.Type == "auth" && auth.Data[name] is JsonValue v && v.GetValueKind() == JsonValueKind.String
            ? v.GetValue<string>() : null;

        RunnerChannelSession? session = null;
        string? runToken = null;
        if (Field("ticket") is { } ticket && _sessions.Validate(ticket, RunnerTokenKind.Ticket) is { } fromTicket
            && await _liveness.IsLiveAsync(fromTicket.Session, ct).ConfigureAwait(false)
            && _sessions.TryRedeem(fromTicket.TokenId, fromTicket.Session.ExpiresAt))
        {
            session = fromTicket.Session with { ExpiresAt = _sessions.Now + _options.TokenLifetime };
            runToken = _sessions.Issue(session, RunnerTokenKind.Run);
        }
        else if (Field("token") is { } token && _sessions.Validate(token, RunnerTokenKind.Run) is { } fromToken
            && await _liveness.IsLiveAsync(fromToken.Session, ct).ConfigureAwait(false))
        {
            session = fromToken.Session;
        }

        if (auth is null || session is null)
        {
            // A bad token, a spent ticket, or a run whose result is in.
            _logger.LogInformation("A runner socket was refused: no valid auth message.");
            if (text is not null)
                await RefuseAsync(socket, RunnerMessage.Error(auth, "unauthorized", "Send auth with the run's ticket or run token first."),
                    CloseUnauthorized, "unauthorized", ct).ConfigureAwait(false);
            return null;
        }
        return (session, auth, runToken);
    }

    private static async Task RefuseAsync(WebSocket socket, RunnerMessage? error, int code, string reason, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(RunnerChannelConnection.CloseWait);
        try
        {
            if (error is not null && socket.State == WebSocketState.Open)
                await socket.SendAsync(Encoding.UTF8.GetBytes(error.ToJson()), WebSocketMessageType.Text, true, wait.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or OperationCanceledException)
        {
            // Gone already.
        }
        await RunnerChannelConnection.CloseOutputAsync(socket, code, reason, wait.Token).ConfigureAwait(false);
    }

    private static async Task IgnoreAsync(Task task)
    {
        try { await task.ConfigureAwait(false); }
        catch (Exception ex) when (ex is WebSocketException or OperationCanceledException or ObjectDisposedException or MessageTooLargeException)
        {
            // The socket was dropped on purpose.
        }
    }

    private async Task HandleAsync(RunnerChannelConnection connection, string text, SemaphoreSlim inFlight)
    {
        var session = connection.Session;
        try
        {
            var message = RunnerMessage.TryParse(text, out var problem);
            if (message is null)
            {
                await SendAsync(connection, RunnerMessage.Error(null, "bad_message", problem!), CancellationToken.None).ConfigureAwait(false);
                return;
            }

            var (answer, started) = _registry.Replies(session).GetOrStart(message.Id, () => DecideAsync(session, message, text));
            if (!started)
            {
                // A resend after a lost socket: the same answer, not decided again (it may still be on its way).
                await _events.SessionAsync(RunnerChannelEventTypes.MessageReceived, session,
                    new { id = message.Id, type = message.Type, bytes = text.Length, resent = true }, message.Type).ConfigureAwait(false);
            }
            var handled = await answer.ConfigureAwait(false);
            try
            {
                await SendAsync(connection, handled.Reply, CancellationToken.None).ConfigureAwait(false);
            }
            finally
            {
                // A clear allow's record, written after its answer, once (by the call that decided it).
                if (started && handled.RecordAfterReply)
                    await RecordAsync(session, message, text, handled).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is WebSocketException or ObjectDisposedException or InvalidOperationException or OperationCanceledException)
        {
            // The socket went while this was being decided; the runner resends and gets the answer.
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "A runner message could not be answered (tenant {TenantId}, session {SessionId}).",
                session.TenantId, session.SessionId);
        }
        finally
        {
            inFlight.Release();
        }
    }

    /// <summary>Runs the message's handler, bounded by the handler timeout and not by the socket.</summary>
    private async Task<RunnerHandled> DecideAsync(RunnerChannelSession session, RunnerMessage message, string text)
    {
        RunnerHandled handled;
        if (!_handlers.TryGetValue(message.Type, out var handler))
        {
            handled = new RunnerHandled(RunnerMessage.Error(message, "unknown_type", $"No handler for '{message.Type}'."));
        }
        else
        {
            using var timeout = new CancellationTokenSource(_options.HandlerTimeout);
            try
            {
                handled = await handler.HandleAsync(session, message, timeout.Token).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Runner message {Type} failed (tenant {TenantId}, session {SessionId}).",
                    message.Type, session.TenantId, session.SessionId);
                handled = new RunnerHandled(RunnerMessage.Error(message, "handler_failed", "The server could not handle this message."))
                {
                    Failed = true,
                };
            }
        }

        if (handled.RecordAfterReply)
        {
            // A clear allow is answered first and recorded after (HandleAsync).
            if (!RecordsFailing) return handled;
            // Records are not being saved: this one is written before the answer, and the call is
            // refused (the runner allows only a decision of allow) when it cannot be. Not kept, so
            // a resend is decided again.
            if (await RecordAsync(session, message, text, handled).ConfigureAwait(false))
                return handled with { RecordAfterReply = false };
            return new RunnerHandled(RunnerMessage.Error(message, RecordFailedCode,
                "Tamma cannot save its records right now, so it allows nothing by itself until it can."))
            {
                Failed = true,
            };
        }

        await RecordAsync(session, message, text, handled).ConfigureAwait(false);
        return handled;
    }

    /// <summary>The error code of a clear allow refused because its record could not be saved.</summary>
    public const string RecordFailedCode = "record_failed";

    private int _recordsFailing;

    /// <summary>
    /// True from a received event that could not be saved until the next one that is. Meanwhile a
    /// clear allow is recorded before it is answered, and refused when that fails, so no call
    /// runs automatically without a record; nobody is asked about each call.
    /// </summary>
    public bool RecordsFailing => Volatile.Read(ref _recordsFailing) == 1;

    /// <summary>Writes the received event (then, once saved, the handler's own records) and keeps
    /// <see cref="RecordsFailing"/>: a saved event ends an outage, a failed one starts it.</summary>
    private async Task<bool> RecordAsync(RunnerChannelSession session, RunnerMessage message, string text, RunnerHandled handled)
    {
        var saved = await _events.SessionAsync(RunnerChannelEventTypes.MessageReceived, session,
            new { id = message.Id, type = message.Type, bytes = text.Length, record = handled.Record, failed = handled.Failed }, message.Type).ConfigureAwait(false);
        if (!saved)
        {
            if (Interlocked.Exchange(ref _recordsFailing, 1) == 0)
                _logger.LogError("Runner channel records cannot be saved (tenant {TenantId}, session {SessionId}): "
                    + "clear allows are refused until one is.", session.TenantId, session.SessionId);
            return false;
        }
        if (Interlocked.Exchange(ref _recordsFailing, 0) == 1)
            _logger.LogInformation("Runner channel records are saved again: clear allows are answered first again.");
        if (handled.AfterReply is { } after)
        {
            try
            {
                await after().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "A record of a runner message could not be written (tenant {TenantId}, session {SessionId}).",
                    session.TenantId, session.SessionId);
            }
        }
        return true;
    }

    private async Task SendAsync(RunnerChannelConnection connection, RunnerMessage message, CancellationToken ct)
    {
        await connection.SendAsync(message.ToJson(), ct).ConfigureAwait(false);
        await _events.SessionAsync(RunnerChannelEventTypes.MessageSent, connection.Session,
            new { id = message.Id, type = message.Type, replyTo = message.ReplyTo }, message.Type).ConfigureAwait(false);
    }

    /// <summary>The next text message, or null when the runner sent a close.</summary>
    private async Task<string?> ReceiveTextAsync(WebSocket socket, CancellationToken ct)
    {
        var buffer = new byte[8192];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, ct).ConfigureAwait(false);
            if (result.MessageType == WebSocketMessageType.Close) return null;
            if (message.Length + result.Count > _options.MaxMessageBytes) throw new MessageTooLargeException();
            message.Write(buffer, 0, result.Count);
            if (!result.EndOfMessage) continue;
            if (result.MessageType != WebSocketMessageType.Text) { message.SetLength(0); continue; }
            return Encoding.UTF8.GetString(message.GetBuffer(), 0, (int)message.Length);
        }
    }

    private sealed class MessageTooLargeException : Exception;
}
