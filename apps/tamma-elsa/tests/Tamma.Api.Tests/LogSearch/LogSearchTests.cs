using System.Net;
using System.Text;
using System.Text.Json.Nodes;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.LogSearch;
using Tamma.Api.Tests.Documents;

namespace Tamma.Api.Tests.LogSearch;

[TestFixture]
public class LogSearchServiceTests
{
    private static readonly Guid Tenant = Guid.Parse("aaaaaaaa-bbbb-cccc-dddd-eeeeeeeeeeee");
    private static readonly DateTime Now = new(2026, 12, 7, 12, 0, 0, DateTimeKind.Utc);

    private static LogSearchQuery Q(string? text = null, LogCursor? after = null, int size = 2, string? correlationId = null, params string[] levels)
        => new(text, levels, Now.AddHours(-1), Now, null, correlationId, after, size);

    [Test]
    public void Every_query_is_filtered_to_the_callers_tenant()
    {
        var body = LogSearchService.BuildQuery(Tenant, Q("boom", levels: ["Error"]));

        var filters = body["query"]!["bool"]!["filter"]!.AsArray();
        filters[0]!["term"]!["fields.tenantId"]!.GetValue<string>().Should().Be(Tenant.ToString("D"));
        filters.Should().Contain(f => f!["terms"] != null);
        body["query"]!["bool"]!["must"]![0]!["match"]!["message"]!["query"]!.GetValue<string>().Should().Be("boom");
    }

    [Test]
    public void Paging_continues_after_the_last_line_without_widening_the_window()
    {
        var body = LogSearchService.BuildQuery(Tenant, Q(after: new LogCursor(123, 7)));
        body["search_after"]!.AsArray().Select(n => n!.GetValue<long>()).Should().Equal(123, 7);
        var range = body["query"]!["bool"]!["filter"]![1]!["range"]!["@timestamp"]!;
        range["lte"]!.GetValue<long>().Should().Be(new DateTimeOffset(Now).ToUnixTimeMilliseconds());
    }

    [Test]
    public void A_run_id_matches_either_spelling_of_the_workflow_field()
    {
        var json = LogSearchService.BuildQuery(Tenant, Q(correlationId: "wf-1")).ToJsonString();
        json.Should().Contain("fields.WorkflowInstanceId").And.Contain("fields.workflowInstanceId");
    }

    [Test]
    public async Task Sends_the_tenant_filter_and_redacts_secrets_in_results()
    {
        var handler = new FakeOpenSearch("""
            {"hits":{"hits":[
              {"_source":{"@timestamp":"2026-12-07T11:59:00.000Z","level":"Error","message":"call failed with key sk-ant-api03-AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA",
                "fields":{"SourceContext":"Tamma.Api.X","RequestId":"r1","correlationId":"c1"},
                "exceptions":[{"ClassName":"System.Exception","Message":"token ghp_BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB"}]},"sort":[1796644740000,5]},
              {"_source":{"@timestamp":"2026-12-07T11:58:00.000Z","level":"Warning","message":"slow; mail bob.jones@example.com","exceptions":[{"Message":"-----BEGIN PRIVATE KEY-----\\nabcSECRET\\n-----END PRIVATE KEY-----"}]},"sort":[1796644680000,4]}
            ]}}
            """);
        var sut = Sut(handler);

        var result = await sut.SearchAsync(Tenant, Q());

        handler.Body!["query"]!["bool"]!["filter"]![0]!["term"]!["fields.tenantId"]!.GetValue<string>().Should().Be(Tenant.ToString("D"));
        handler.Path.Should().Be("/tamma-api-dotnet-*,tamma-elsa-*/_search");
        result!.Entries.Should().HaveCount(2);
        result.Entries[0].Message.Should().NotContain("sk-ant-api03");
        result.Entries[0].ExceptionMessage.Should().NotContain("ghp_");
        result.Entries[0].CorrelationId.Should().Be("c1");
        result.Entries[1].Message.Should().NotContain("bob.jones");
        result.Entries[1].ExceptionMessage.Should().NotContain("abcSECRET");
        result.NextAfter.Should().Be("1796644680000:4", "a full page offers the next one");
    }

    [Test]
    public async Task A_short_page_has_no_next_and_a_failure_is_null()
    {
        (await Sut(new FakeOpenSearch("""{"hits":{"hits":[]}}""")).SearchAsync(Tenant, Q())).Should()
            .Match<LogSearchResult>(r => r.Entries.Count == 0 && r.NextAfter == null);
        (await Sut(new FakeOpenSearch("x", HttpStatusCode.InternalServerError)).SearchAsync(Tenant, Q())).Should().BeNull();
    }

    private static LogSearchService Sut(HttpMessageHandler handler)
    {
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(LogSearchService.HttpClientName)).Returns(() => new HttpClient(handler, false));
        return new LogSearchService(factory.Object,
            new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["OpenSearch:Url"] = "http://os.test" }).Build(),
            NullLogger<LogSearchService>.Instance);
    }

    private sealed class FakeOpenSearch(string response, HttpStatusCode status = HttpStatusCode.OK) : HttpMessageHandler
    {
        public JsonNode? Body { get; private set; }
        public string? Path { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = JsonNode.Parse(await request.Content!.ReadAsStringAsync(ct));
            return new HttpResponseMessage(status) { Content = new StringContent(response, Encoding.UTF8, "application/json") };
        }
    }
}

[TestFixture]
public class LogEndpointsTests
{
    private readonly Guid _tenant = Guid.NewGuid();

    private Task<IResult> Call(Mock<ILogSearchService> logs, Guid? tenant, string? level = null, int? size = null,
        string? from = null, string? to = null, string? q = null, string? after = null, string? correlationId = null)
        => LogEndpoints.Search(q, level, from, to, null, correlationId, after, size,
            new DocumentTestData.FakeTenantContext(tenant), logs.Object, TimeProvider.System, default);

    private static Mock<ILogSearchService> Logs(bool available = true)
    {
        var m = new Mock<ILogSearchService>(MockBehavior.Strict);
        m.SetupGet(l => l.IsAvailable).Returns(available);
        return m;
    }

    private static int? Status(IResult r) => (r as IStatusCodeHttpResult)?.StatusCode;

    [Test]
    public async Task No_tenant_is_a_404_without_searching()
        => Status(await Call(new Mock<ILogSearchService>(MockBehavior.Strict), null)).Should().Be(404);

    [Test]
    public async Task Search_off_is_a_503()
        => Status(await Call(Logs(available: false), _tenant)).Should().Be(503);

    [Test]
    public async Task Bad_inputs_are_400s()
    {
        Status(await Call(Logs(), _tenant, level: "Loud")).Should().Be(400);
        Status(await Call(Logs(), _tenant, size: 500)).Should().Be(400);
        Status(await Call(Logs(), _tenant, from: "2026-10-01T00:00:00Z", to: "2026-12-01T00:00:00Z")).Should().Be(400);
        Status(await Call(Logs(), _tenant, to: "0001-01-01T00:00:00Z")).Should().Be(400);
        Status(await Call(Logs(), _tenant, after: "-1:2")).Should().Be(400);
        Status(await Call(Logs(), _tenant, correlationId: new string('x', 300))).Should().Be(400);
        Status(await Call(Logs(), _tenant, from: "2026-12-02T00:00:00Z", to: "2026-12-01T00:00:00Z")).Should().Be(400);
        Status(await Call(Logs(), _tenant, q: new string('x', 300))).Should().Be(400);
    }

    [Test]
    public async Task Searches_only_the_resolved_tenant_with_normalised_levels()
    {
        var logs = Logs();
        logs.Setup(l => l.SearchAsync(_tenant, It.Is<LogSearchQuery>(q => q.Levels.SequenceEqual(new[] { "Error", "Warning" }) && q.Size == 50
                && q.From == new DateTime(2026, 12, 7, 10, 0, 0, DateTimeKind.Utc)),
                It.IsAny<CancellationToken>()))
            .ReturnsAsync(new LogSearchResult([], null));

        Status(await Call(logs, _tenant, level: "error, warning,Error", from: "2026-12-07T10:00:00", to: "2026-12-07T12:00:00")).Should().Be(200);
        logs.VerifyAll();
    }
}
