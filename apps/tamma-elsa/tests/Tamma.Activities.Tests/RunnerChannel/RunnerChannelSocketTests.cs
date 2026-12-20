using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Api.Services.RunnerChannel;

namespace Tamma.Activities.Tests.RunnerChannel;

/// <summary>
/// The runner channel's socket host, over a real socket: the run's single-use ticket (or the run
/// token it is traded for) authenticates the socket in its first message, every message is
/// answered by its type's handler, a resent message gets the same answer, and every message is a
/// tenant event that never holds a token.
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
    private SlowHandler _slow = null!;
    private FailsOnceHandler _failsOnce = null!;
    private ClearAllowHandler _clearAllow = null!;
    private RequiredAllowHandler _requiredAllow = null!;
    private RunnerRecordHealth _health = null!;
    private JsonObject? _welcome;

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
        _slow = new SlowHandler();
        _failsOnce = new FailsOnceHandler();
        _health = new RunnerRecordHealth();
        _clearAllow = new ClearAllowHandler(_health);
        _requiredAllow = new RequiredAllowHandler();
        _welcome = null;
        var options = new RunnerChannelOptions
        {
            PublicUrl = "https://api.tamma.test", AuthTimeout = TimeSpan.FromSeconds(1), MaxMessageBytes = 4096,
            RecordRetryInterval = TimeSpan.FromMilliseconds(20),
        };
        _host = new RunnerChannelSocketHost(options, _sessions, _registry,
            new IRunnerMessageHandler[] { new RunnerPingHandler(), new RunnerProgressHandler(), _counting, _slow, _failsOnce, _clearAllow, _requiredAllow },
            _events.Channel(), _liveness, _health, NullLogger<RunnerChannelSocketHost>.Instance);
    }

    [TearDown]
    public void TearDown()
    {
        _stop.Cancel();
        foreach (var d in _open) d.Dispose();
        _open.Clear();
        _stop.Dispose();
    }

    private string Token(string session = "sess-1", Guid? tenant = null)
        => _sessions.Issue(new RunnerChannelSession(tenant ?? Tenant, session, "acme/app", 42, _clock.Now.UtcDateTime.AddHours(1)), RunnerTokenKind.Run);

    private string Ticket(string session = "sess-1")
        => _sessions.Issue(new RunnerChannelSession(Tenant, session, "acme/app", 42, _clock.Now.UtcDateTime.AddMinutes(15)), RunnerTokenKind.Ticket);

    /// <summary>A runner socket wired to the host over a loopback TCP pair (the HTTP upgrade is
    /// the endpoint's one line, <c>AcceptWebSocketAsync</c>).</summary>
    private async Task<WebSocket> ConnectAsync(string? token, string field = "token")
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
            await SendAsync(runnerSocket, "auth-1", "auth", new JsonObject { [field] = token });
            _welcome = await ReceiveAsync(runnerSocket);
            _welcome!["type"]!.GetValue<string>().Should().Be("welcome");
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
    public async Task ATicket_OpensOneSocket_AndTheWelcomeCarriesTheRunTokenForReconnecting()
    {
        var ticket = Ticket();
        using (var first = await ConnectAsync(ticket, "ticket"))
        {
            var runToken = _welcome!["data"]!["token"]!.GetValue<string>();
            _sessions.Validate(runToken, RunnerTokenKind.Run)!.Value.Session.SessionId.Should().Be("sess-1");
            await first.CloseAsync(WebSocketCloseStatus.NormalClosure, "done", CancellationToken.None);

            using var again = await ConnectAsync(runToken);
            _welcome!["data"]!["token"].Should().BeNull("a run token is not traded for another");
        }

        // The ticket is in the job log (GitHub shows a step's inputs): it opens nothing more.
        using var spent = await ConnectAsync(null);
        await SendAsync(spent, "a1", "auth", new JsonObject { ["ticket"] = ticket });
        (await ReceiveAsync(spent))!["data"]!["code"]!.GetValue<string>().Should().Be("unauthorized");
        _events.All.Should().NotContain(e => e.Data.Contains(ticket) || e.Data.Contains("\"token\":\"ey"), "no token is recorded");
    }

    [Test]
    public async Task ARunTokenIsNotATicket_AndATicketIsNotARunToken()
    {
        using var asTicket = await ConnectAsync(null);
        await SendAsync(asTicket, "a1", "auth", new JsonObject { ["ticket"] = Token() });
        (await ReceiveAsync(asTicket))!["data"]!["code"]!.GetValue<string>().Should().Be("unauthorized");

        using var asToken = await ConnectAsync(null);
        await SendAsync(asToken, "a1", "auth", new JsonObject { ["token"] = Ticket() });
        (await ReceiveAsync(asToken))!["data"]!["code"]!.GetValue<string>().Should().Be("unauthorized");
    }

    [Test]
    public async Task NoAuthInTime_OrAnAuthOverTheLimit_ClosesWithACode()
    {
        using var silent = await ConnectAsync(null);
        (await ReceiveAsync(silent)).Should().BeNull();
        silent.CloseStatus.Should().Be((WebSocketCloseStatus)RunnerChannelSocketHost.CloseUnauthorized);

        using var big = await ConnectAsync(null);
        await SendAsync(big, "a1", "auth", new JsonObject { ["token"] = new string('x', 5000) });
        (await ReceiveAsync(big)).Should().BeNull();
        big.CloseStatus.Should().Be(WebSocketCloseStatus.MessageTooBig);
    }

    [Test]
    public async Task AVersionThatIsNotAWholeNumber_IsABadMessage_NotAFailure()
    {
        using var preAuth = await ConnectAsync(null);
        await preAuth.SendAsync(Encoding.UTF8.GetBytes("{\"v\":1.5,\"id\":\"a\",\"type\":\"auth\"}"), WebSocketMessageType.Text, true, CancellationToken.None);
        (await ReceiveAsync(preAuth))!["data"]!["code"]!.GetValue<string>().Should().Be("unauthorized");

        using var socket = await ConnectAsync(Token());
        foreach (var v in new[] { "1.5", "9999999999999", "\"1\"" })
        {
            await socket.SendAsync(Encoding.UTF8.GetBytes($"{{\"v\":{v},\"id\":\"m\",\"type\":\"ping\"}}"), WebSocketMessageType.Text, true, CancellationToken.None);
            (await ReceiveAsync(socket))!["data"]!["code"]!.GetValue<string>().Should().Be("bad_message");
        }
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
    public async Task AMessageResentWhileItIsStillBeingDecided_WaitsForThatAnswer_AndOthersAreNotHeldUp()
    {
        var token = Token();
        var first = await ConnectAsync(token);
        await SendAsync(first, "ask-1", "slow");
        await WaitForAsync(() => _slow.Calls == 1);

        await SendAsync(first, "p1", "ping");
        (await ReceiveAsync(first))!["type"]!.GetValue<string>().Should().Be("pong", "a slow message does not hold up the next");

        first.Abort(); // the socket dropped mid-decision
        using var second = await ConnectAsync(token);
        await SendAsync(second, "ask-1", "slow");
        await Task.Delay(200);
        _slow.Release.SetResult();

        (await ReceiveAsync(second))!["type"]!.GetValue<string>().Should().Be("slow.done");
        _slow.Calls.Should().Be(1, "the resend joined the decision already under way");
    }

    [Test]
    public async Task AFailedAnswer_IsNotKept_SoAResendTriesAgain()
    {
        using var socket = await ConnectAsync(Token());
        await SendAsync(socket, "ask-1", "fails.once");
        (await ReceiveAsync(socket))!["data"]!["code"]!.GetValue<string>().Should().Be("handler_failed");

        await SendAsync(socket, "ask-1", "fails.once");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("ok");
        _failsOnce.Calls.Should().Be(2);
    }

    [Test]
    public async Task ANewerSocket_ReplacesTheOlder_AndServerPushesReachIt()
    {
        var token = Token();
        using var older = await ConnectAsync(token);
        using var newer = await ConnectAsync(token);

        (await ReceiveAsync(older)).Should().BeNull();
        older.CloseStatus.Should().Be((WebSocketCloseStatus)RunnerChannelSocketHost.CloseReplaced);

        (await _host.PushAsync(Tenant, "sess-1", RunnerMessage.Push("answer", new { ok = true }), CancellationToken.None))
            .Should().BeTrue();
        (await ReceiveAsync(newer))!["type"]!.GetValue<string>().Should().Be("answer");
        _events.All.Should().Contain(e => e.Type == RunnerChannelEventTypes.MessageSent && e.Data.Contains("\"type\":\"answer\""),
            "a push is recorded like every other message");
        (await _host.PushAsync(Tenant, "other", RunnerMessage.Push("answer"), CancellationToken.None))
            .Should().BeFalse("no runner is connected for that session");
    }

    [Test]
    public async Task ATokenThatRanOut_ClosesTheSocket()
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

    [Test]
    public async Task TheSocketRoute_IsOffWhileTheChannelIsOff_AndTakesOnlyWebSockets()
    {
        var off = new DefaultHttpContext();
        await Tamma.Api.Endpoints.RunnerChannelEndpoints.Connect(off, new RunnerChannelOptions(), _host);
        off.Response.StatusCode.Should().Be(StatusCodes.Status503ServiceUnavailable);

        var plain = new DefaultHttpContext();
        await Tamma.Api.Endpoints.RunnerChannelEndpoints.Connect(plain, new RunnerChannelOptions { PublicUrl = "https://api.tamma.test" }, _host);
        plain.Response.StatusCode.Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task AClearAllow_IsAnsweredBeforeItsRecord_AndAnyOtherAnswerAfterItsRecord()
    {
        using var socket = await ConnectAsync(Token());
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.Before = e => e.Type == RunnerChannelEventTypes.MessageReceived ? hold.Task : Task.CompletedTask;

        await SendAsync(socket, "c1", "clear.allow");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("allowed", "a clear allow waits on no write");
        _events.All.Should().NotContain(e => e.Type == RunnerChannelEventTypes.MessageReceived);
        _clearAllow.AfterReplies.Should().Be(0, "its own records follow the received event");

        await SendAsync(socket, "n1", "count");
        var counted = ReceiveAsync(socket);
        await Task.Delay(300);
        counted.IsCompleted.Should().BeFalse("any other answer is recorded before it is sent");

        hold.SetResult();
        (await counted)!["type"]!.GetValue<string>().Should().Be("counted");
        await WaitForAsync(() => _events.All.Count(e => e.Type == RunnerChannelEventTypes.MessageReceived) == 2);
        _events.All.Should().Contain(e => e.Type == RunnerChannelEventTypes.MessageReceived && e.Data.Contains("\"decision\":\"allow\""),
            "the clear allow's record is still written, after its answer");
        await WaitForAsync(() => _clearAllow.AfterReplies == 1);
        _host.RecordsFailing.Should().BeFalse();
    }

    [Test]
    public async Task ARecordThatCannotBeSaved_StopsAutomaticAllows_UntilTheTenantsRecordsAreSavedAgain()
    {
        using var socket = await ConnectAsync(Token());
        var health = new RunnerApprovalRecordsHealthCheck(_health);
        (await health.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy);
        var failing = true;
        _events.Before = e => failing && e.Type == RunnerChannelEventTypes.MessageReceived
            ? Task.FromException(new InvalidOperationException("event store down"))
            : Task.CompletedTask;

        // Answered before its record, which then fails: the tenant's records are failing.
        await SendAsync(socket, "c1", "clear.allow");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("allowed");
        await WaitForAsync(() => _host.RecordsFailingFor(Tenant));

        // Monitoring sees the outage: the API's health is unhealthy, naming no tenant or session.
        var down = await health.CheckHealthAsync(new HealthCheckContext());
        down.Status.Should().Be(HealthStatus.Unhealthy);
        down.Description.Should().Contain("automatically");
        var shown = down.Description + string.Join(",", down.Data.Select(d => $"{d.Key}={d.Value}"));
        shown.Should().NotContain(Tenant.ToString()).And.NotContain("sess-1").And.NotContain("acme/app");

        // Later tool calls are still decided (the handler asks a person), and their answers go out
        // although their records wait.
        foreach (var id in new[] { "c2", "c3" })
        {
            await SendAsync(socket, id, "clear.allow");
            (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("asked");
        }
        _clearAllow.AfterReplies.Should().Be(0, "nothing is recorded while records fail");

        // Recovered: the waiting records are saved in the background, c1's own records with them.
        failing = false;
        await WaitForAsync(() => !_host.RecordsFailingFor(Tenant));
        (await health.CheckHealthAsync(new HealthCheckContext())).Status.Should().Be(HealthStatus.Healthy, "healthy again on recovery");
        await WaitForAsync(() => _clearAllow.AfterReplies == 1);
        var received = _events.All.Where(e => e.Type == RunnerChannelEventTypes.MessageReceived).Select(e => e.Data).ToList();
        received.Should().HaveCount(3, "c1 and the two asks, each saved once");
        received[0].Should().Contain("\"id\":\"c1\"").And.Contain("\"decision\":\"allow\"");
        var stream = _events.All.ToList();
        foreach (var id in new[] { "c1", "c2", "c3" })
            stream.FindIndex(e => e.Type == RunnerChannelEventTypes.MessageSent && e.Data.Contains($"\"replyTo\":\"{id}\""))
                .Should().BeGreaterThan(stream.FindIndex(e => e.Type == RunnerChannelEventTypes.MessageReceived && e.Data.Contains($"\"id\":\"{id}\"")),
                    "a reply's record waits behind the message it answers");

        // Clear allows are answered first again.
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.Before = e => e.Type == RunnerChannelEventTypes.MessageReceived ? hold.Task : Task.CompletedTask;
        await SendAsync(socket, "c4", "clear.allow");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("allowed");
        hold.SetResult();
        await WaitForAsync(() => _clearAllow.AfterReplies == 2);
    }

    [Test]
    public async Task OneTenantsFailingRecords_NeverStopAnotherTenantsCalls()
    {
        var other = Guid.NewGuid();
        using var failingSocket = await ConnectAsync(Token("sess-a"));
        using var otherSocket = await ConnectAsync(Token("sess-b", other));
        _events.Before = e => e.Type == RunnerChannelEventTypes.MessageReceived && e.TenantId == Tenant
            ? Task.FromException(new InvalidOperationException("event store down"))
            : Task.CompletedTask;

        await SendAsync(failingSocket, "a1", "clear.allow");
        (await ReceiveAsync(failingSocket))!["type"]!.GetValue<string>().Should().Be("allowed");
        await WaitForAsync(() => _host.RecordsFailingFor(Tenant));

        await SendAsync(otherSocket, "b1", "clear.allow");
        (await ReceiveAsync(otherSocket))!["type"]!.GetValue<string>().Should().Be("allowed", "another tenant's records are saved");
        await SendAsync(failingSocket, "a2", "clear.allow");
        (await ReceiveAsync(failingSocket))!["type"]!.GetValue<string>().Should().Be("asked");
        _host.RecordsFailingFor(other).Should().BeFalse();
        _host.RecordsFailing.Should().BeTrue("the API's health reports any tenant's outage");
    }

    [Test]
    public async Task AnAllowThatNeedsItsRecord_IsRefused_WhenTheRecordCannotBeSaved()
    {
        using var socket = await ConnectAsync(Token());
        var failing = true;
        _events.Before = e => failing && e.Type == RunnerChannelEventTypes.MessageReceived
            ? Task.FromException(new InvalidOperationException("event store down"))
            : Task.CompletedTask;

        await SendAsync(socket, "r1", "required.allow");
        var refused = await ReceiveAsync(socket);
        refused!["type"]!.GetValue<string>().Should().Be("error", "a break-glass or remembered allow never runs unrecorded");
        refused["data"]!["code"]!.GetValue<string>().Should().Be("record_failed");
        _requiredAllow.AfterReplies.Should().Be(0);
        _host.RecordsFailingFor(Tenant).Should().BeTrue();

        failing = false;
        await WaitForAsync(() => !_host.RecordsFailingFor(Tenant));
        _events.All.Where(e => e.Type == RunnerChannelEventTypes.MessageReceived).Should().ContainSingle()
            .Which.Data.Should().Contain("\"failed\":true", "what is saved is the refusal that was sent, not the allow");

        await SendAsync(socket, "r1", "required.allow");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("allowed", "the resend is decided again once records are saved");
        _requiredAllow.AfterReplies.Should().Be(1);
    }

    [Test]
    public async Task AClearAllowsOwnRecords_AreRetried_WhenTheyFail()
    {
        using var socket = await ConnectAsync(Token());
        _clearAllow.FailAfterReplies = 2;

        await SendAsync(socket, "c1", "clear.allow");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("allowed");
        await WaitForAsync(() => _clearAllow.AfterReplies == 1);
        _clearAllow.AfterReplyAttempts.Should().Be(3, "two failures, then saved");
        await WaitForAsync(() => !_host.RecordsFailingFor(Tenant));
    }

    [Test]
    public async Task AResentClearAllow_IsAnsweredWithoutWaitingOnItsRecord()
    {
        using var socket = await ConnectAsync(Token());
        await SendAsync(socket, "c1", "clear.allow");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("allowed");
        await WaitForAsync(() => _events.All.Any(e => e.Type == RunnerChannelEventTypes.MessageSent && e.Data.Contains("\"replyTo\":\"c1\"")));

        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _events.Before = e => e.Type == RunnerChannelEventTypes.MessageReceived ? hold.Task : Task.CompletedTask;
        await SendAsync(socket, "c1", "clear.allow");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("allowed", "a resend waits on no write");
        _clearAllow.Calls.Should().Be(1, "not decided again");
        hold.SetResult();
        await WaitForAsync(() => _events.All.Any(e => e.Type == RunnerChannelEventTypes.MessageReceived && e.Data.Contains("\"resent\":true")));
    }

    [Test]
    public async Task AClearAllowsStream_HasWhatWasReceived_BeforeWhatWasSent()
    {
        using var socket = await ConnectAsync(Token());
        await SendAsync(socket, "c1", "clear.allow");
        (await ReceiveAsync(socket))!["type"]!.GetValue<string>().Should().Be("allowed");
        await WaitForAsync(() => _events.All.Any(e => e.Type == RunnerChannelEventTypes.MessageSent && e.Data.Contains("\"replyTo\":\"c1\"")));

        var all = _events.All.ToList();
        var received = all.FindIndex(e => e.Type == RunnerChannelEventTypes.MessageReceived && e.Data.Contains("\"id\":\"c1\""));
        var sent = all.FindIndex(e => e.Type == RunnerChannelEventTypes.MessageSent && e.Data.Contains("\"replyTo\":\"c1\""));
        received.Should().BeGreaterThanOrEqualTo(0);
        received.Should().BeLessThan(sent, "the answer goes out first, but the stream records the message before the reply");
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

    private sealed class SlowHandler : IRunnerMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        public TaskCompletionSource Release { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public string Type => "slow";

        public async Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            await Release.Task.WaitAsync(ct);
            return new RunnerHandled(RunnerMessage.Reply(message, "slow.done"));
        }
    }

    private sealed class FailsOnceHandler : IRunnerMessageHandler
    {
        private int _calls;
        public int Calls => _calls;
        public string Type => "fails.once";

        public Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
            => Interlocked.Increment(ref _calls) == 1
                ? throw new InvalidOperationException("transient")
                : Task.FromResult(new RunnerHandled(RunnerMessage.Reply(message, "ok")));
    }

    /// <summary>A clear allow: answered before its record is written. While the tenant's records
    /// fail it asks instead, as the tool approval handler does.</summary>
    private sealed class ClearAllowHandler(RunnerRecordHealth health) : IRunnerMessageHandler
    {
        private int _afterReplies;
        private int _attempts;
        private int _calls;
        public int AfterReplies => Volatile.Read(ref _afterReplies);
        public int AfterReplyAttempts => Volatile.Read(ref _attempts);
        public int Calls => Volatile.Read(ref _calls);

        /// <summary>The next this many runs of its own records fail.</summary>
        public int FailAfterReplies { get; set; }
        public string Type => "clear.allow";

        public Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            if (health.IsFailing(session.TenantId))
                return Task.FromResult(new RunnerHandled(RunnerMessage.Reply(message, "asked"), new { decision = "deny" }));
            return Task.FromResult(new RunnerHandled(RunnerMessage.Reply(message, "allowed"), new { decision = "allow" })
            {
                RecordAfterReply = true,
                AfterReply = () =>
                {
                    Interlocked.Increment(ref _attempts);
                    if (FailAfterReplies > 0)
                    {
                        FailAfterReplies--;
                        throw new InvalidOperationException("authorized event not saved");
                    }
                    Interlocked.Increment(ref _afterReplies);
                    return Task.CompletedTask;
                },
            });
        }
    }

    /// <summary>An allow that is not clear (a remembered answer, break glass): sent only once recorded.</summary>
    private sealed class RequiredAllowHandler : IRunnerMessageHandler
    {
        private int _afterReplies;
        public int AfterReplies => Volatile.Read(ref _afterReplies);
        public string Type => "required.allow";

        public Task<RunnerHandled> HandleAsync(RunnerChannelSession session, RunnerMessage message, CancellationToken ct)
            => Task.FromResult(new RunnerHandled(RunnerMessage.Reply(message, "allowed"), new { decision = "allow" })
            {
                RequiresRecord = true,
                AfterReply = () => { Interlocked.Increment(ref _afterReplies); return Task.CompletedTask; },
            });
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
