using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Standup;
using Tamma.Core;

namespace Tamma.Activities.Tests.Standup;

/// <summary>
/// Story 41-7 — the standup window read over the engine → API hop
/// (<c>GET /api/engine/events/query</c>), the same hop and headers as 41-31's deploy history reader.
/// The read is bounded by the window in the query itself, sends the verified tenant, pages by cursor,
/// keeps only the repository's events, says when it was cut short, and never turns a failed read
/// into an empty window.
/// </summary>
[TestFixture]
public class HttpEventWindowReaderTests
{
    private static readonly Guid Tenant = Guid.Parse("41074107-4107-4107-4107-410741074107");
    private static readonly DateTimeOffset From = new(2026, 12, 14, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset To = new(2026, 12, 15, 0, 0, 0, TimeSpan.Zero);

    private static string Event(long seq, string type, string repo, string? issueId = null, string detail = "d") =>
        $$"""{"id":"0193c0de-0000-7000-8000-{{seq:D12}}","type":"{{type}}","tags":{"repository":"{{repo}}"{{(issueId is null ? "" : $",\"issueId\":\"{issueId}\"")}}},"data":{"detail":"{{detail}}"},"createdAt":"2026-12-14T10:00:{{seq % 60:D2}}Z","sequenceNumber":{{seq}}}""";

    private static string Page(long? next, params string[] events) =>
        $$"""{"events":[{{string.Join(",", events)}}],"nextCursor":{{(next is null ? "null" : next.ToString())}}}""";

    private sealed class Api : HttpMessageHandler
    {
        public readonly List<HttpRequestMessage> Requests = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Respond = _ => Ok(Page(null));

        public static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK)
        { Content = new StringContent(body, Encoding.UTF8, "application/json") };

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests.Add(request);
            return Task.FromResult(Respond(request));
        }
    }

    private sealed class Factory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    private static HttpEventWindowReader Reader(Api api, int maxEvents = HttpEventWindowReader.DefaultMaxEvents) =>
        new(new Factory(api), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tamma:ApiUrl"] = "http://tamma.test",
            ["Tamma:ApiToken"] = "service-token",
        }).Build(), NullLogger<HttpEventWindowReader>.Instance, maxEvents);

    [Test]
    public async Task EachFamily_IsReadInsideTheWindow_WithTheTenantAndTheServiceToken()
    {
        var api = new Api();

        await Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        api.Requests.Should().HaveCount(StandupWindow.Families.Count);
        foreach (var (request, family) in api.Requests.Zip(StandupWindow.Families))
        {
            var url = request.RequestUri!.ToString();
            url.Should().StartWith("http://tamma.test/api/engine/events/query?")
                .And.Contain("type=" + Uri.EscapeDataString(family)).And.Contain("prefix=true")
                .And.Contain("from=" + Uri.EscapeDataString(From.ToString("O")))
                .And.Contain("to=" + Uri.EscapeDataString(To.ToString("O")));
            request.Headers.GetValues("X-Tenant-Id").Single().Should().Be(Tenant.ToString());
            request.Headers.Authorization!.Parameter.Should().Be("service-token");
        }
    }

    [Test]
    public async Task OnlyTheRepositorysEvents_AreKept_InStreamOrder()
    {
        var api = new Api
        {
            Respond = r => r.RequestUri!.Query.Contains("type=CYCLE.")
                ? Api.Ok(Page(null, Event(9, "CYCLE.STARTED", "https://github.com/Acme/Shop"), Event(8, "CYCLE.STARTED", "acme/other")))
                : r.RequestUri!.Query.Contains("type=PR.")
                    ? Api.Ok(Page(null, Event(3, "PR.CREATED.SUCCESS", "acme/shop", "acme/shop#7")))
                    : Api.Ok(Page(null)),
        };

        var window = await Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Events.Select(e => e.Sequence).Should().Equal(3, 9);
        window.Events.First().IssueId.Should().Be("acme/shop#7");
        window.Truncated.Should().BeFalse();
    }

    [Test]
    public async Task AFamily_IsPagedByCursor_UntilAShortPage()
    {
        var api = new Api
        {
            Respond = r => !r.RequestUri!.Query.Contains("type=CYCLE.") ? Api.Ok(Page(null))
                : r.RequestUri.Query.Contains("cursor=5") ? Api.Ok(Page(null, Event(4, "CYCLE.ENDED", "acme/shop")))
                : Api.Ok(Page(5, Event(6, "CYCLE.STARTED", "acme/shop"))),
        };

        var window = await Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Events.Select(e => e.Sequence).Should().Equal(4, 6);
    }

    [Test]
    public async Task MoreEventsThanTheCap_KeepsTheNewest_AndSaysItWasCutShort()
    {
        var api = new Api
        {
            Respond = r => r.RequestUri!.Query.Contains("type=CYCLE.")
                ? Api.Ok(Page(null, Event(30, "CYCLE.STARTED", "acme/shop"), Event(20, "CYCLE.STARTED", "acme/shop"), Event(10, "CYCLE.STARTED", "acme/shop")))
                : Api.Ok(Page(null)),
        };

        var window = await Reader(api, maxEvents: 2).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Events.Select(e => e.Sequence).Should().Equal(20, 30);
        window.Truncated.Should().BeTrue();
    }

    [Test]
    public async Task AFamilyWithPagesLeft_AtThePageLimit_IsCutShort()
    {
        var api = new Api
        {
            Respond = r => r.RequestUri!.Query.Contains("type=CYCLE.")
                ? Api.Ok(Page(1, Event(2, "CYCLE.STARTED", "acme/shop")))
                : Api.Ok(Page(null)),
        };

        var window = await Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Truncated.Should().BeTrue();
        api.Requests.Count(r => r.RequestUri!.Query.Contains("type=CYCLE.")).Should().Be(HttpEventWindowReader.MaxPagesPerFamily);
    }

    [Test]
    public async Task AnErrorStatus_IsAFailedRead_NeverAnEmptyWindow()
    {
        var api = new Api { Respond = _ => new HttpResponseMessage(HttpStatusCode.InternalServerError) };

        var act = () => Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        (await act.Should().ThrowAsync<TammaError>()).Which.Code.Should().Be("STANDUP.WINDOW.READ_FAILED");
    }

    [Test]
    public async Task AnUnreadableBody_IsAFailedRead()
    {
        var api = new Api { Respond = _ => Api.Ok("<html>") };

        var act = () => Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        await act.Should().ThrowAsync<TammaError>();
    }

    [Test]
    public async Task ATransportFailure_IsAFailedRead()
    {
        var api = new Api { Respond = _ => throw new HttpRequestException("connection refused") };

        var act = () => Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        (await act.Should().ThrowAsync<TammaError>()).Which.Code.Should().Be("STANDUP.WINDOW.READ_FAILED");
    }

    [Test]
    public async Task NoTenant_IsAFailedRead_BecauseTheApiWouldAnswerAnEmptyPage()
    {
        var api = new Api();

        var act = () => Reader(api).ReadAsync(Guid.Empty, "acme/shop", From, To, CancellationToken.None);

        (await act.Should().ThrowAsync<TammaError>()).Which.Code.Should().Be("STANDUP.WINDOW.NO_TENANT");
        api.Requests.Should().BeEmpty();
    }
}
