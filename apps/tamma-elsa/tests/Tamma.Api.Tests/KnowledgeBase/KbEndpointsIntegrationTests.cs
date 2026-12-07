using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Microsoft.AspNetCore.Http.HttpResults;
using Microsoft.AspNetCore.Http;
using Tamma.Api.Dtos.KnowledgeBase;
using Tamma.Api.Endpoints;
using Tamma.Api.Extensions;
using Tamma.Api.Services.KnowledgeBase;

namespace Tamma.Api.Tests.KnowledgeBase;

/// <summary>
/// End-to-end integration tests for the 30 /api/kb/* routes.
///
/// Uses the shared <see cref="ApiTestFixture"/> (real Postgres container,
/// real Program.cs, auth enabled in permissive-dev mode), but replaces the
/// primary <c>HttpMessageHandler</c> of the typed intelligence HttpClient
/// with an in-process recorder. Each test issues a real HTTP request to the
/// Tamma API, which delegates to the typed client, which writes to the
/// recorder instead of hitting a real sidecar.
/// </summary>
[TestFixture]
public class KbEndpointsIntegrationTests
{
    private WebApplicationFactory<Program> _factory = null!;
    private HttpClient _client = null!;
    private SharedSidecarHandler _handler = null!;
    private HttpClient _memberClient = null!;
    private Guid _tenantId;
    private const string ServiceToken = "kb-test-service-token-0123456789";

    [SetUp]
    public async Task SetUp()
    {
        await ApiTestFixture.ResetDatabaseAsync();
        _handler = new SharedSidecarHandler();

        _factory = ApiTestFixture.Factory.WithWebHostBuilder(b =>
            b.ConfigureTestServices(s =>
            {
                // Register the typed client with the test handler. This
                // replaces any previous wiring because AddHttpClient<T, TImpl>
                // with the same name overwrites the last TryAddTransient.
                var config = new ConfigurationBuilder()
                    .AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["IntelligenceServer:Url"] = "http://intelligence-server:4100",
                        ["IntelligenceServer:ServiceToken"] = ServiceToken,
                    })
                    .Build();
                s.AddKnowledgeBaseServices(config);
                s.AddHttpClient<IIntelligenceHttpClient, IntelligenceHttpClient>(
                        KnowledgeBaseServiceCollectionExtensions.HttpClientName,
                        client =>
                        {
                            client.BaseAddress = new Uri("http://intelligence-server:4100");
                        })
                    .ConfigurePrimaryHttpMessageHandler(() => _handler);
            }));

        _tenantId = Guid.NewGuid();
        // Shared sidecar routes are platform-admin only; the platform admin
        // still works inside an organization it belongs to.
        _client = _factory.CreateClient();
        _client.DefaultRequestHeaders.Authorization = new("Bearer",
            await TenantTestSession.TokenAsync(_factory.Services, _tenantId, platformRole: "platform_admin"));
        // An organization owner who is not a platform admin.
        _memberClient = _factory.CreateClient();
        _memberClient.DefaultRequestHeaders.Authorization = new("Bearer",
            await TenantTestSession.TokenAsync(_factory.Services, _tenantId));
    }

    [TearDown]
    public void TearDown()
    {
        _memberClient.Dispose();
        _client.Dispose();
        _factory.Dispose();
        _handler.Dispose();
    }

    // ── Happy paths for each endpoint group ──────────────────────────────

    [Test]
    public async Task GetIndexStatus_ForwardsToSidecar_AndReturnsPayload()
    {
        _handler.Respond("/kb/index/status", HttpStatusCode.OK, new { status = "idle", indexed = 7 });

        var resp = await _client.GetAsync("/api/kb/index/status");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("\"indexed\":7");
        _handler.LastPath.Should().Be("/kb/index/status");
    }

    [Test]
    public async Task TriggerIndex_ForwardsBody_ToSidecar()
    {
        _handler.Respond("/kb/index/trigger", HttpStatusCode.OK, new { message = "triggered" });

        var resp = await _client.PostAsJsonAsync(
            "/api/kb/index/trigger",
            new { fullReindex = true, repositoryPath = "/repo" });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        _handler.LastPath.Should().Be("/kb/index/trigger");
        _handler.LastBody.Should().Contain("fullReindex");
    }

    [Test]
    public async Task VectorSearch_ForwardsToSidecar()
    {
        _handler.Respond(
            "/kb/vector-db/search",
            HttpStatusCode.OK,
            new { results = new object[] { new { id = "d1", score = 0.9 } } });

        var resp = await _client.PostAsJsonAsync(
            "/api/kb/vector-db/search",
            new { collection = "codebase", query = "hello", topK = 3 });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("\"id\":\"d1\"");
    }

    [Test]
    public async Task RagQuery_ForwardsToSidecar()
    {
        _handler.Respond("/kb/rag/query", HttpStatusCode.OK, new { answer = "hi", sources = Array.Empty<object>() });

        var resp = await _client.PostAsJsonAsync(
            "/api/kb/rag/query",
            new { query = "what is x", topK = 5 });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("\"answer\":\"hi\"");
    }

    [Test]
    public async Task ListMcpServers_ForwardsToSidecar()
    {
        _handler.Respond(
            "/kb/mcp/servers",
            HttpStatusCode.OK,
            new object[] { new { name = "github", status = "connected", transport = "stdio" } });

        var resp = await _client.GetAsync("/api/kb/mcp/servers");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("github");
    }

    [Test]
    public async Task GetMcpServerById_ForwardsIdInPath()
    {
        _handler.Respond(
            "/kb/mcp/servers/github",
            HttpStatusCode.OK,
            new { name = "github", status = "connected" });

        var resp = await _client.GetAsync("/api/kb/mcp/servers/github");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        _handler.LastPath.Should().Be("/kb/mcp/servers/github");
    }

    [Test]
    public async Task GetContextHistory_IssuesGetWithLimit()
    {
        _handler.Respond(
            "/kb/context/history",
            HttpStatusCode.OK,
            new { history = Array.Empty<object>() });

        var resp = await _client.GetAsync("/api/kb/context/history?limit=10");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        _handler.LastUri!.Query.Should().Contain("limit=10");
    }

    [Test]
    public async Task GetKbAnalytics_PropagatesDateRange()
    {
        _handler.Respond(
            "/kb/analytics",
            HttpStatusCode.OK,
            new { queries = 0 });

        var resp = await _client.GetAsync(
            "/api/kb/analytics?start=2026-01-01T00:00:00.000Z&end=2026-01-02T00:00:00.000Z");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        _handler.LastUri!.Query.Should().Contain("start=");
        _handler.LastUri!.Query.Should().Contain("end=");
    }

    // ── Tenant isolation (GDPR audit B7) ─────────────────────────────────

    [Test]
    public async Task VectorRoutes_IgnoreCallerCollection_AndUseTheTenantCollection()
    {
        var expected = $"\"collection\":\"tenant_{_tenantId:N}\"";

        (await _memberClient.PostAsJsonAsync("/api/kb/vector-db/search",
            new { collection = "tenant_someoneelse", query = "q" })).StatusCode.Should().Be(HttpStatusCode.OK);
        _handler.LastBody.Should().Contain(expected).And.NotContain("someoneelse");

        (await _memberClient.PostAsJsonAsync("/api/kb/vector-db/upsert",
            new { collection = "tenant_someoneelse", documents = Array.Empty<object>() })).StatusCode.Should().Be(HttpStatusCode.OK);
        _handler.LastBody.Should().Contain(expected).And.NotContain("someoneelse");

        using var del = new HttpRequestMessage(HttpMethod.Delete, "/api/kb/vector-db/delete")
        {
            Content = JsonBody(new { collection = "tenant_someoneelse", ids = new[] { "a" } }),
        };
        (await _memberClient.SendAsync(del)).StatusCode.Should().Be(HttpStatusCode.OK);
        _handler.LastBody.Should().Contain(expected).And.NotContain("someoneelse");
    }

    [Test]
    public async Task SidecarCalls_CarryTheServiceToken()
    {
        await _memberClient.PostAsJsonAsync("/api/kb/vector-db/search", new { collection = "c", query = "q" });

        _handler.LastAuthorization.Should().Be($"Bearer {ServiceToken}");
    }

    private static readonly (string Verb, string Path)[] SharedRoutes =
    {
        ("GET", "/api/kb/index/status"), ("POST", "/api/kb/index/trigger"), ("GET", "/api/kb/index/config"),
        ("PUT", "/api/kb/index/config"), ("GET", "/api/kb/index/stats"), ("DELETE", "/api/kb/index"),
        ("GET", "/api/kb/vector-db/status"), ("GET", "/api/kb/vector-db/collections"), ("GET", "/api/kb/vector-db/stats"),
        ("GET", "/api/kb/rag/config"), ("PUT", "/api/kb/rag/config"), ("POST", "/api/kb/rag/query"), ("GET", "/api/kb/rag/metrics"),
        ("GET", "/api/kb/mcp/servers"), ("GET", "/api/kb/mcp/servers/github"), ("POST", "/api/kb/mcp/servers/github/start"),
        ("POST", "/api/kb/mcp/servers/github/stop"), ("GET", "/api/kb/mcp/config"), ("PUT", "/api/kb/mcp/config"),
        ("GET", "/api/kb/context/history"), ("POST", "/api/kb/context/feedback"), ("GET", "/api/kb/context/config"),
        ("GET", "/api/kb/analytics"), ("GET", "/api/kb/analytics/usage"), ("GET", "/api/kb/analytics/costs"),
    };

    [Test]
    public async Task EverySharedSidecarRoute_IsForbidden_ToOrganizationMembers()
    {
        SharedRoutes.Should().HaveCount(25, "28 KB routes minus the 3 tenant-scoped vector routes");
        foreach (var (verb, path) in SharedRoutes)
        {
            _handler.Reset();
            using var req = new HttpRequestMessage(new HttpMethod(verb), path);
            if (verb is "POST" or "PUT") req.Content = JsonBody(new { query = "q", requestId = "r", helpful = true });

            var resp = await _memberClient.SendAsync(req);

            resp.StatusCode.Should().Be(HttpStatusCode.Forbidden, because: $"{verb} {path} is platform-admin only");
            _handler.LastPath.Should().BeNull($"a forbidden {verb} {path} must never reach the sidecar");
        }
    }

    [Test]
    public async Task VectorRoutes_WithoutATenant_Return403_AndNeverReachTheSidecar()
    {
        var noTenant = new NoTenantContext();
        var calls = new Moq.Mock<IIntelligenceHttpClient>(Moq.MockBehavior.Strict);

        var search = await KbEndpoints.SearchVectors(calls.Object, noTenant, new("c", "q", null), CancellationToken.None);
        var upsert = await KbEndpoints.UpsertVectors(calls.Object, noTenant, new("c", Array.Empty<VectorDocument>()), CancellationToken.None);
        var delete = await KbEndpoints.DeleteVectors(calls.Object, noTenant, new("c", Array.Empty<string>()), CancellationToken.None);

        foreach (var r in new[] { search, upsert, delete })
            r.Should().BeAssignableTo<IStatusCodeHttpResult>().Which.StatusCode.Should().Be(403);
        calls.VerifyNoOtherCalls();
    }

    [Test]
    public async Task SidecarRejectingTheToken_IsReturnedAsDegraded_NotPassedThrough()
    {
        _handler.Respond("/kb/vector-db/search", HttpStatusCode.Unauthorized, new { error = "unauthorized" });

        var resp = await _memberClient.PostAsJsonAsync("/api/kb/vector-db/search", new { collection = "c", query = "q" });

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("\"degraded\":true").And.NotContain("unauthorized");
    }

    private sealed class NoTenantContext : Tamma.Data.ITenantContext
    {
        public Guid? TenantId => null;
        public void SetTenantId(Guid tenantId) { }
        public void ClearTenantId() { }
    }


    // ── Fault-tolerance: sidecar outage ──────────────────────────────────

    [Test]
    public async Task Endpoint_On5xx_ReturnsOkWithDegradedEnvelope()
    {
        _handler.Respond(
            "/kb/vector-db/collections",
            HttpStatusCode.InternalServerError,
            new { error = "oops" });

        var resp = await _client.GetAsync("/api/kb/vector-db/collections");

        // The public API still returns 200 because we don't want one sidecar
        // failure to cascade into a dashboard 500. The body carries a
        // `degraded: true` flag the UI can act on.
        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("\"degraded\":true");
    }

    [Test]
    public async Task Endpoint_OnNetworkError_ReturnsOkWithDegradedEnvelope()
    {
        _handler.ThrowOn("/kb/rag/config", new HttpRequestException("connection refused"));

        var resp = await _client.GetAsync("/api/kb/rag/config");

        resp.StatusCode.Should().Be(HttpStatusCode.OK);
        var body = await resp.Content.ReadAsStringAsync();
        body.Should().Contain("\"degraded\":true");
    }

    // ── Coverage sweep: every route is wired ─────────────────────────────

    [Test]
    public async Task EveryKbRoute_IsReachable_AndReachesTheSidecar()
    {
        // Smoke test: one call per route. Each must produce exactly one
        // sidecar request with the expected verb + path.
        var expectations = new (string Verb, string ApiPath, string SidecarPath, HttpContent? Body)[]
        {
            ("GET",    "/api/kb/index/status",        "/kb/index/status",        null),
            ("POST",   "/api/kb/index/trigger",       "/kb/index/trigger",       JsonBody(new { })),
            ("GET",    "/api/kb/index/config",        "/kb/index/config",        null),
            ("PUT",    "/api/kb/index/config",        "/kb/index/config",        JsonBody(new { })),
            ("GET",    "/api/kb/index/stats",         "/kb/index/stats",         null),
            ("DELETE", "/api/kb/index",               "/kb/index",               null),

            ("GET",    "/api/kb/vector-db/status",       "/kb/vector-db/status",       null),
            ("POST",   "/api/kb/vector-db/search",       "/kb/vector-db/search",       JsonBody(new { collection = "c", query = "q" })),
            ("POST",   "/api/kb/vector-db/upsert",       "/kb/vector-db/upsert",       JsonBody(new { collection = "c", documents = Array.Empty<object>() })),
            ("DELETE", "/api/kb/vector-db/delete",       "/kb/vector-db/delete",       JsonBody(new { collection = "c", ids = Array.Empty<string>() })),
            ("GET",    "/api/kb/vector-db/collections",  "/kb/vector-db/collections",  null),
            ("GET",    "/api/kb/vector-db/stats",        "/kb/vector-db/stats",        null),

            ("GET",    "/api/kb/rag/config",  "/kb/rag/config",  null),
            ("PUT",    "/api/kb/rag/config",  "/kb/rag/config",  JsonBody(new { })),
            ("POST",   "/api/kb/rag/query",   "/kb/rag/query",   JsonBody(new { query = "q" })),
            ("GET",    "/api/kb/rag/metrics", "/kb/rag/metrics", null),

            ("GET",    "/api/kb/mcp/servers",              "/kb/mcp/servers",              null),
            ("GET",    "/api/kb/mcp/servers/github",       "/kb/mcp/servers/github",       null),
            ("POST",   "/api/kb/mcp/servers/github/start", "/kb/mcp/servers/github/start", JsonBody(new { })),
            ("POST",   "/api/kb/mcp/servers/github/stop",  "/kb/mcp/servers/github/stop",  JsonBody(new { })),
            ("GET",    "/api/kb/mcp/config",               "/kb/mcp/config",               null),
            ("PUT",    "/api/kb/mcp/config",               "/kb/mcp/config",               JsonBody(new { })),

            ("GET",    "/api/kb/context/history",  "/kb/context/history",  null),
            ("POST",   "/api/kb/context/feedback", "/kb/context/feedback", JsonBody(new { requestId = "r", helpful = true })),
            ("GET",    "/api/kb/context/config",   "/kb/context/config",   null),

            ("GET",    "/api/kb/analytics",       "/kb/analytics",       null),
            ("GET",    "/api/kb/analytics/usage", "/kb/analytics/usage", null),
            ("GET",    "/api/kb/analytics/costs", "/kb/analytics/costs", null),
        };

        expectations.Length.Should().Be(28);

        foreach (var e in expectations)
        {
            _handler.Reset();
            _handler.Respond(e.SidecarPath, HttpStatusCode.OK, new { ok = true });

            using var req = new HttpRequestMessage(new HttpMethod(e.Verb), e.ApiPath);
            if (e.Body is not null) req.Content = e.Body;

            var resp = await _client.SendAsync(req);
            resp.StatusCode.Should().Be(HttpStatusCode.OK, because: $"{e.Verb} {e.ApiPath} must forward");
            _handler.LastPath.Should().Be(e.SidecarPath, because: $"{e.Verb} {e.ApiPath} must map to {e.SidecarPath}");
        }
    }

    private static HttpContent JsonBody(object payload)
        => new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json");

    /// <summary>
    /// In-process replacement for the sidecar. Records the last request and
    /// returns per-path canned responses; can be told to throw for a path.
    /// </summary>
    private sealed class SharedSidecarHandler : HttpMessageHandler
    {
        private readonly Dictionary<string, (HttpStatusCode Status, string Body)> _responses = new();
        private readonly Dictionary<string, Exception> _throwers = new();

        public Uri? LastUri { get; private set; }
        public string? LastPath { get; private set; }
        public string? LastBody { get; private set; }
        public string? LastAuthorization { get; private set; }

        public void Respond(string path, HttpStatusCode status, object payload)
        {
            _responses[path] = (status, JsonSerializer.Serialize(payload));
        }

        public void ThrowOn(string path, Exception exception)
        {
            _throwers[path] = exception;
        }

        public void Reset()
        {
            _responses.Clear();
            _throwers.Clear();
            LastUri = null;
            LastPath = null;
            LastBody = null;
            LastAuthorization = null;
        }

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request,
            CancellationToken cancellationToken)
        {
            LastUri = request.RequestUri;
            LastPath = request.RequestUri!.AbsolutePath;
            LastAuthorization = request.Headers.Authorization?.ToString();
            LastBody = request.Content is null
                ? null
                : await request.Content.ReadAsStringAsync(cancellationToken);

            if (_throwers.TryGetValue(LastPath, out var ex))
                throw ex;

            if (_responses.TryGetValue(LastPath, out var r))
            {
                return new HttpResponseMessage(r.Status)
                {
                    Content = new StringContent(r.Body, Encoding.UTF8, "application/json"),
                };
            }

            // Default: return an empty 200 so sweep tests that don't register
            // a specific body still succeed.
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{}", Encoding.UTF8, "application/json"),
            };
        }
    }
}
