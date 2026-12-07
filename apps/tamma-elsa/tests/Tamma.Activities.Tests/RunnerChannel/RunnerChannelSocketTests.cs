using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Api.Services.RunnerChannel;

namespace Tamma.Activities.Tests.RunnerChannel;

/// <summary>
/// The runner channel's socket host, over a real socket: the run token authenticates the
/// socket in its first message, every message is answered by its type's handler, a resent
/// message gets the same answer, and every message is a tenant event that never holds the token.
/// </summary>
[TestFixture]
[NonParallelizable]
public class RunnerChannelSocketTests
{
    private static readonly Guid Tenant = RunnerChannelSessionTests.Tenant;

    private RunnerChannelSocketHost _host = null!;
    private RunnerChannelSessions _sessions = null!;
    private RunnerChannelRegistry _registry = null!;
    private RunnerChannelSessionTests.RecordedEvents _events = null!;
    private CountingHandler _counting = null!;
    private RunnerChannelSessionTests.ManualClock _clock = null!;
    private readonly List<IDisposable> _open = new();
    private CancellationTokenSource _stop = null!;
    private FakeLiveness _liveness = null!;

    [SetUp]
    public void SetUp()
    {
        _clock = new RunnerChannelSessionTests.ManualClock(DateTimeOffset.UtcNow);
        _sessions = new RunnerChannelSessions(_clock);
        _registry = new RunnerChannelRegistry();
        _events = new RunnerChannelSessionTests.RecordedEvents();
        _counting = new CountingHandler();
        _stop = new CancellationTokenSource();
        _liveness = new FakeLiveness();
        var options = new RunnerChannelOptions { PublicUrl = "https://api.tamma.test", AuthTimeout = TimeSpan.FromSeconds(2), MaxMessageBytes = 4096 };
        _host = new RunnerChannelSocketHost(options, _sessions, _registry,
            new IRunnerMessageHandler[] { new RunnerPingHandler(), new RunnerProgressHandler(), _counting },
            _events.Channel(), _liveness, NullLogger<RunnerChannelSocketHost>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _stop.Cancel();
        foreach (var d in _open) d.Dispose();
        _open.Clear();
        _stop.Dispose();
    }

    private string Token(string session = "sess-1")
        => _sessions.Issue(new RunnerChannelSession(Tenant, session, "acme/app", 42, _clock.Now.UtcDateTime.AddHours(1)));

    /// <summary>A runner socket wired to the host over a loopback TCP pair (the HTTP upgrade is
    /// the endpoint's one line, <c>AcceptWebSocketAsync</c>).</summary>
    private async Task<WebSocket> ConnectAsync(string? token)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, ((IPEndPoint)listener.LocalEndpoint).Port);
        var server = await listener.AcceptTcpClientAsync();
        listener.Stop();
        _open.Add(client);
        _open.Add(server);
        var serverSocket = WebSocket.CreateFromStream(server.GetStream(), isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
        var runnerSocket = WebSocket.CreateFromStream(client.GetStream(), isServer: false, subProtocol: null, keepAliveInterval: TimeSpan.Zero);
        _open.Add(serverSocket);
        _open.Add(runnerSocket);
        _ = Task.Run(() => _host.RunAsync(serverSocket, _stop.Token));
        if (token is not null)
        {
            await SendAsync(runnerSocket, "auth-1", "auth", new JsonObject { ["token"] = token });
            (await ReceiveAsync(runnerSocket))!["type"]!.GetValue<string>().Should().Be("welcome");
        }
        return runnerSocket;
    }

    private static Task SendAsync(WebSocket socket, string id, string type, JsonObject? data = null)
        => socket.SendAsync(Encoding.UTF8.GetBytes(new JsonObject
        {
            ["v"] = 1, ["id"] = id, ["type"] = type, ["data"] = data ?? new JsonObject(),
        }.ToJsonString()), WebSocketMessageType.Text, true, CancellationToken.None);

    private static async Task<JsonObject?> ReceiveAsync(WebSocket socket)
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var buffer = new byte[16384];
        using var message = new MemoryStream();
        while (true)
        {
            var result = await socket.ReceiveAsync(buffer, timeout.Token);
            if (result.MessageType == WebSocketMessageType.Close)
            {
                if (socket.State == WebSocketState.CloseReceived)
                    await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "ok", CancellationToken.None);
                return null;
            }
            message.Write(buffer, 0, result.Count);
            if (result.EndOfMessage) return JsonNode.Parse(Encoding.UTF8.GetString(message.ToArray())) as JsonObject;
        }
    }

    [Test]
    public async Task ASocketWithoutAValidToken_IsRefusedAndClosed()
    {
        using var socket = await ConnectAsync(null);
        await SendAsync(socket, "a1", "auth", new JsonObject { ["token"] = "made-up" });

        var refusal = await ReceiveAsync(socket);
        refusal!["type"]!.GetValue<string>().Should().Be("error");
        refusal["data"]!["code"]!.GetValue<string>().Should().Be("unauthorized");
        (await ReceiveAsync(socket)).Should().BeNull();
        socket.CloseStatus.Should().Be((WebSocketCloseStatus)RunnerChannelSocketHost.CloseUnauthorized);
        _events.All.Should().BeEmpty("an unauthenticated socket writes nothing into any tenant's stream");
    }

    [Test]
    public async Task AValidTokenForARunThatHasEnded_IsRefused()
    {
        _liveness.Live = false;
        using var socket = await ConnectAsync(null);
        await SendAsync(socket, "a1", "auth", new JsonObject { ["token"] = Token() });

        (await ReceiveAsync(socket))!["data"]!["code"]!.GetValue<string>().Should().Be("unauthorized");
        (await ReceiveAsync(socket)).Should().BeNull();
        socket.CloseStatus.Should().Be((WebSocketCloseStatus)RunnerChannelSocketHost.CloseUnauthorized);
        _liveness.Checked.Should().Be(1);
    }

    [Test]
    public async Task EachMessage_IsAnsweredByItsHandler_AndRecordedForTheTenant()
    {
        var token = Token();
        using var socket = await ConnectAsync(token);

        await SendAsync(socket, "m1", "ping");
        var pong = await ReceiveAsync(socket);
        pong!["type"]!.GetValue<string>().Should().Be("pong");
        pong["replyTo"]!.GetValue<string>().Should().Be("m1");

        await SendAsync(socket, "m2", "run.progress", new JsonObject { ["stage"] = "started" });
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("ack");

        await SendAsync(socket, "m3", "run.progress", new JsonObject { ["stage"] = "whatever" });
        (await ReceiveAsync(socket))!["data"]!["code"]!.GetValue<string>().Should().Be("bad_stage");

        await SendAsync(socket, "m4", "no.such.type");
        (await ReceiveAsync(socket))!["data"]!["code"]!.GetValue<string>().Should().Be("unknown_type");

        await socket.SendAsync(Encoding.UTF8.GetBytes("{\"v\":1}"), WebSocketMessageType.Text, true, CancellationToken.None);
        (await ReceiveAsync(socket))!["data"]!["code"]!.GetValue<string>().Should().Be("bad_message");

        await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);
        await WaitForAsync(() => _events.All.Any(e => e.Type == RunnerChannelEventTypes.Disconnected));

        var events = _events.All;
        events.Should().OnlyContain(e => e.TenantId == Tenant);
        events.Should().OnlyContain(e => e.Tags.Contains("\"sessionId\":\"sess-1\"") && e.Tags.Contains("\"runId\":\"42\""));
        events.Should().Contain(e => e.Type == RunnerChannelEventTypes.Connected);
        events.Where(e => e.Type == RunnerChannelEventTypes.MessageReceived).Should().HaveCount(4, "four valid messages");
        events.Should().Contain(e => e.Type == RunnerChannelEventTypes.MessageReceived && e.Data.Contains("\"stage\":\"started\""));
        events.Where(e => e.Type == RunnerChannelEventTypes.MessageSent).Should().HaveCount(6, "welcome, four answers and one bad_message");
        events.Should().NotContain(e => e.Data.Contains(token) || e.Tags.Contains(token), "the token is never recorded");
    }

    [Test]
    public async Task AResentMessage_GetsTheSameAnswer_AndIsNotHandledTwice()
    {
        var token = Token();
        using (var first = await ConnectAsync(token))
        {
            await SendAsync(first, "ask-1", "count");
            var answer = await ReceiveAsync(first);
            answer!["data"]!["n"]!.GetValue<int>().Should().Be(1);
        }

        // The runner lost its socket and resends on a new one.
        using var second = await ConnectAsync(token);
        await SendAsync(second, "ask-1", "count");
        var again = await ReceiveAsync(second);
        again!["data"]!["n"]!.GetValue<int>().Should().Be(1, "the same answer, not a second decision");
        _counting.Calls.Should().Be(1);
    }

    [Test]
    public async Task ANewerSocket_ReplacesTheOlder_AndServerPushesReachIt()
    {
        var token = Token();
        using var older = await ConnectAsync(token);
        using var newer = await ConnectAsync(token);

        (await ReceiveAsync(older)).Should().BeNull();
        older.CloseStatus.Should().Be((WebSocketCloseStatus)RunnerChannelSocketHost.CloseReplaced);

        (await _registry.PushAsync(Tenant, "sess-1", RunnerMessage.Push("answer", new { ok = true }), CancellationToken.None))
            .Should().BeTrue();
        (await ReceiveAsync(newer))!["type"]!.GetValue<string>().Should().Be("answer");
        (await _registry.PushAsync(Tenant, "other", RunnerMessage.Push("answer"), CancellationToken.None))
            .Should().BeFalse("no runner is connected for that session");
    }

    [Test]
    public async Task ATokenThatRanOut_ClosesTheSocket_SoTheRunnerOpensANewSession()
    {
        using var socket = await ConnectAsync(Token());
        _clock.Now = _clock.Now.AddHours(2);

        await SendAsync(socket, "m1", "ping");
        (await ReceiveAsync(socket))!["data"]!["code"]!.GetValue<string>().Should().Be("token_expired");
        (await ReceiveAsync(socket)).Should().BeNull();
        socket.CloseStatus.Should().Be((WebSocketCloseStatus)RunnerChannelSocketHost.CloseUnauthorized);
    }

    [Test]
    public async Task AMessageOverTheLimit_ClosesTheSocket()
    {
        using var socket = await ConnectAsync(Token());
        await SendAsync(socket, "big", "ping", new JsonObject { ["pad"] = new string('x', 5000) });
        (await ReceiveAsync(socket)).Should().BeNull();
        socket.CloseStatus.Should().Be(WebSocketCloseStatus.MessageTooBig);
    }

    [Test]
    public void TheDispatch_CarriesTheChannel_OnlyWhenItIsOn()
    {
        var on = new RunnerChannelOptions { PublicUrl = "https://api.tamma.test/" };
        var inputs = new Dictionary<string, string> { ["agent_config_json"] = "{\"conventions\":\"x\"}", ["task"] = "implement" };

        var withChannel = AgentDispatchMediationService.WithRunnerChannel(inputs, Tenant, on);
        var config = JsonNode.Parse(withChannel["agent_config_json"])!.AsObject();
        config["conventions"]!.GetValue<string>().Should().Be("x");
        config["channel"]!["url"]!.GetValue<string>().Should().Be("https://api.tamma.test");
        config["channel"]!["tenantId"]!.GetValue<string>().Should().Be(Tenant.ToString());
        config["channel"]!["audience"]!.GetValue<string>().Should().Be(on.Audience);
        inputs["agent_config_json"].Should().Be("{\"conventions\":\"x\"}", "the caller's inputs are not changed");

        AgentDispatchMediationService.WithRunnerChannel(inputs, Tenant, new RunnerChannelOptions())
            .Should().Equal(inputs, "the channel is off without a public URL");
        AgentDispatchMediationService.WithRunnerChannel(inputs, null, on).Should().Equal(inputs, "a run with no tenant has no channel");
        var bad = new Dictionary<string, string> { ["agent_config_json"] = "[1]" };
        AgentDispatchMediationService.WithRunnerChannel(bad, Tenant, on).Should().Equal(bad, "a config that is not an object is left alone");
        AgentDispatchMediationService.WithRunnerChannel(new Dictionary<string, string>(), Tenant, on)
            .Should().ContainKey("agent_config_json");
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        for (var i = 0; i < 100 && !condition(); i++) await Task.Delay(50);
        condition().Should().BeTrue();
    }

    private sealed class FakeLiveness : IRunnerRunLiveness
    {
        public bool Live { get; set; } = true;
        public int Checked { get; private set; }

        public Task<bool> IsLiveAsync(RunnerChannelSession session, CancellationToken ct)
        {
            Checked++;
            return Task.FromResult(Live);
        }
    }

    private sealed class CountingHandler : IRunnerMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        public string Type => "count";

        public Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
            => Task.FromResult(new RunnerHandled(RunnerMessage.Reply(message, "counted", new { n = Interlocked.Increment(ref _calls) })));
    }
}
