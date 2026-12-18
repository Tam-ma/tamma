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

    private static HttpEventWindowReader Reader(
        Api api, int maxEvents = HttpEventWindowReader.DefaultMaxEvents, int maxPages = HttpEventWindowReader.DefaultMaxPagesPerFamily) =>
        new(new Factory(api), new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tamma:ApiUrl"] = "http://tamma.test",
            ["Tamma:ApiToken"] = "service-token",
        }).Build(), NullLogger<HttpEventWindowReader>.Instance, maxEvents, maxPages);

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
    public async Task AnotherRepositorysEvents_FillingManyPages_DoNotHideThisRepositorys()
    {
        // Review of #757: three pages of another repository's events used up the read, so this
        // repository's events were never reached and the day read as quiet.
        var api = new Api
        {
            Respond = r =>
            {
                if (!r.RequestUri!.Query.Contains("type=CYCLE.")) return Api.Ok(Page(null));
                var q = r.RequestUri.Query;
                var cursor = q.Contains("cursor=") ? int.Parse(q[(q.IndexOf("cursor=", StringComparison.Ordinal) + 7)..].Split('&')[0]) : 10;
                return cursor > 1
                    ? Api.Ok(Page(cursor - 1, Event(cursor, "CYCLE.STARTED", "acme/other")))
                    : Api.Ok(Page(null, Event(1, "CYCLE.STARTED", "acme/shop")));
            },
        };

        var window = await Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Events.Select(e => e.Sequence).Should().Equal(1);
        window.Truncated.Should().BeFalse();
    }

    [Test]
    public async Task AnEventWithNoId_IsDropped_SoEveryKeptEventCanBeCited()
    {
        var noId = Event(5, "CYCLE.STARTED", "acme/shop").Replace("\"id\":\"0193c0de-0000-7000-8000-000000000005\",", "");
        var api = new Api
        {
            Respond = r => r.RequestUri!.Query.Contains("type=CYCLE.")
                ? Api.Ok(Page(null, noId, Event(6, "CYCLE.STARTED", "acme/shop")))
                : Api.Ok(Page(null)),
        };

        var window = await Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Events.Select(e => e.Sequence).Should().Equal(6);
        window.Events.Should().OnlyContain(e => e.EventId.Length > 0);
    }

    [TestCase("2026-12-13T23:59:59Z")]
    [TestCase("2026-12-15T00:00:01Z")]
    [TestCase(null)]
    public async Task AnEventOutsideTheWindow_OrWithNoTime_IsAFailedRead(string? createdAt)
    {
        var bad = Event(5, "CYCLE.STARTED", "acme/shop").Replace(
            "\"createdAt\":\"2026-12-14T10:00:05Z\"",
            createdAt is null ? "\"createdAt\":null" : $"\"createdAt\":\"{createdAt}\"");
        var api = new Api
        {
            Respond = r => r.RequestUri!.Query.Contains("type=CYCLE.") ? Api.Ok(Page(null, bad)) : Api.Ok(Page(null)),
        };

        var read = () => Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        (await read.Should().ThrowAsync<Tamma.Core.TammaError>()).Which.Message.Should().Contain("event");
    }

    [Test]
    public async Task AnEventAtTheEnd_BelongsToTheNextWindow()
    {
        var atEnd = Event(5, "CYCLE.STARTED", "acme/shop").Replace("2026-12-14T10:00:05Z", "2026-12-15T00:00:00Z");
        var api = new Api
        {
            Respond = r => r.RequestUri!.Query.Contains("type=CYCLE.") ? Api.Ok(Page(null, atEnd)) : Api.Ok(Page(null)),
        };

        var window = await Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Events.Should().BeEmpty();
    }

    [Test]
    public async Task ABlockerEvent_AsTheRealProducerTagsIt_IsReadForItsRepository()
    {
        // Review of #757: the reader keeps events by tags.repository, and the blocker producer did not
        // write one, so no blocker ever reached a digest.
        var produced = Tamma.Activities.Blocker.EmitBlockerEventActivity.BuildTammaEvent(
            "BLOCKER.ESCALATED", "s-1", "story-7", "junior-1", Tenant, "TechnicalKnowledgeGap", "High",
            "Escalation", 0, 0d, null, 0d, repository: "https://github.com/Acme/Shop");
        var tags = System.Text.Json.JsonSerializer.Serialize(produced.Tags);
        var row = $$"""{"id":"0193c0de-0000-7000-8000-000000000042","type":"BLOCKER.ESCALATED","tags":{{tags}},"data":{},"createdAt":"2026-12-14T10:00:00Z","sequenceNumber":42}""";
        var api = new Api
        {
            Respond = r => r.RequestUri!.Query.Contains("type=BLOCKER.") ? Api.Ok(Page(null, row)) : Api.Ok(Page(null)),
        };

        var window = await Reader(api).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Events.Select(e => e.Type).Should().Equal("BLOCKER.ESCALATED");
    }

    private static string Approval(long seq, string type, string session) =>
        $$"""{"id":"0193c0de-0000-7000-8000-{{seq:D12}}","type":"{{type}}","tags":{"sessionId":"{{session}}","correlationId":"k"},"data":{},"createdAt":"2026-12-14T10:00:00Z","sequenceNumber":{{seq}}}""";

    [Test]
    public async Task ARequestWithNoAnswerYet_IsTheOpenDecision()
    {
        var api = new Api { Respond = _ => Api.Ok(Page(null, Approval(3, "APPROVAL.REMINDER.SENT", "s2"), Approval(2, "APPROVAL.REQUESTED", "s2"))) };

        var open = await Reader(api).FindOpenDecisionAsync(Tenant, "acme/shop#standup@k", CancellationToken.None);

        open.Should().Be("s2");
        var url = api.Requests.Single().RequestUri!.ToString();
        url.Should().Contain("type=APPROVAL.").And.Contain("correlationId=" + Uri.EscapeDataString("acme/shop#standup@k"));
        api.Requests.Single().Headers.GetValues("X-Tenant-Id").Single().Should().Be(Tenant.ToString());
    }

    [TestCase("APPROVAL.PROVIDED")]
    [TestCase("APPROVAL.DECISION.EXPIRED")]
    [TestCase("APPROVAL.REQUEST.FAILED")]
    public async Task AnAnsweredRejectedOrClosedRequest_IsNotOpen_SoARerunIsANewAttempt(string closing)
    {
        var api = new Api { Respond = _ => Api.Ok(Page(null, Approval(2, closing, "s1"), Approval(1, "APPROVAL.REQUESTED", "s1"))) };

        (await Reader(api).FindOpenDecisionAsync(Tenant, "k", CancellationToken.None)).Should().BeNull();
    }

    [Test]
    public async Task ARevisedDocument_AskedAgainUnderTheSameSession_IsOpenAgain()
    {
        // Review of #757: the lifecycle keeps the session across revise rounds. A session that was
        // ever closed read as closed for good, so a rerun sent a second digest while the revised
        // one was still waiting.
        var api = new Api
        {
            Respond = _ => Api.Ok(Page(null,
                Approval(1, "APPROVAL.REQUESTED", "s1"), Approval(2, "APPROVAL.PROVIDED", "s1"),
                Approval(3, "APPROVAL.REQUESTED", "s1"))),
        };

        (await Reader(api).FindOpenDecisionAsync(Tenant, "k", CancellationToken.None)).Should().Be("s1");
    }

    [Test]
    public async Task RevisionRounds_SplitAcrossPages_UseTheLatestRequestAndTheLatestClose()
    {
        // Round 1 asked and revised on page 1; round 2 asked on page 2 and answered on page 3.
        var pages = new Queue<string>(new[]
        {
            Page(10, Approval(1, "APPROVAL.REQUESTED", "s1"), Approval(2, "APPROVAL.PROVIDED", "s1")),
            Page(20, Approval(3, "APPROVAL.REQUESTED", "s1")),
            Page(null, Approval(4, "APPROVAL.PROVIDED", "s1")),
        });
        var closedApi = new Api { Respond = _ => Api.Ok(pages.Dequeue()) };
        (await Reader(closedApi).FindOpenDecisionAsync(Tenant, "k", CancellationToken.None)).Should().BeNull();
        closedApi.Requests.Should().HaveCount(3);

        var open = new Queue<string>(new[]
        {
            Page(10, Approval(1, "APPROVAL.REQUESTED", "s1"), Approval(2, "APPROVAL.PROVIDED", "s1")),
            Page(null, Approval(3, "APPROVAL.REQUESTED", "s1")),
        });
        var openApi = new Api { Respond = _ => Api.Ok(open.Dequeue()) };
        (await Reader(openApi).FindOpenDecisionAsync(Tenant, "k", CancellationToken.None)).Should().Be("s1");
    }

    [Test]
    public async Task AnOpenDecisionRead_ThatFails_Throws_NeverReadsAsNothingPending()
    {
        var api = new Api { Respond = _ => new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) };

        var read = () => Reader(api).FindOpenDecisionAsync(Tenant, "k", CancellationToken.None);

        await read.Should().ThrowAsync<Tamma.Core.TammaError>();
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

        var window = await Reader(api, maxPages: 3).ReadAsync(Tenant, "acme/shop", From, To, CancellationToken.None);

        window.Truncated.Should().BeTrue();
        api.Requests.Count(r => r.RequestUri!.Query.Contains("type=CYCLE.")).Should().Be(3);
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
