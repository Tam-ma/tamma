using System.Net;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.LlmCall;
using Tamma.Api.Endpoints;
using Tamma.Api.Services;
using Tamma.Data;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// A document lifecycle started without rules uses the tenant's own rules for its document type,
/// whatever started it (an incident stage, chat, another workflow). Given rules still win. When the
/// tenant has no rule of its own, or the rules can't be read, the shipped defaults apply as before.
/// </summary>
[TestFixture]
public sealed class LifecycleTenantRulesTests
{
    private const string Tenant = "11111111-1111-1111-1111-111111111111";

    private static AcceptanceRules TightProse() =>
        AcceptanceDefaults.For(DocumentTypeKey.Prose) with { MaxRevisionRounds = 1, AcceptorRequirement = AcceptorRequirement.Human };

    private static (TammaApiClient Client, RulesHandler Handler) Api(HttpStatusCode status, object? body)
    {
        var handler = new RulesHandler(status, body);
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" }).Build();
        return (new TammaApiClient(new HttpClient(handler), NullLogger<TammaApiClient>.Instance, config), handler);
    }

    [Test]
    public async Task With_no_rules_given_the_tenants_own_rules_for_the_type_apply()
    {
        var (api, handler) = Api(HttpStatusCode.OK, new { source = "type-override", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None);

        resolved.Rules.MaxRevisionRounds.Should().Be(1);
        resolved.Rules.AcceptorRequirement.Should().Be(AcceptorRequirement.Human);
        resolved.Source.Should().Be(AcceptanceRulesSource.TypeOverride);
        handler.Paths.Should().Equal("/api/engine/acceptance-rules/prose");
        handler.Tenants.Should().Equal(Tenant);
    }

    [Test]
    public async Task Given_rules_win_and_nothing_is_read()
    {
        var (api, handler) = Api(HttpStatusCode.OK, new { source = "type-override", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });
        var given = AcceptanceRulesJson.Serialize(AcceptanceDefaults.For(DocumentTypeKey.Prose) with { MaxRevisionRounds = 4 });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(given, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None);

        resolved.Rules.MaxRevisionRounds.Should().Be(4);
        handler.Paths.Should().BeEmpty();
    }

    [Test]
    public async Task A_tenant_with_no_rule_of_its_own_gets_the_shipped_default()
    {
        var (api, _) = Api(HttpStatusCode.OK, new { source = "system-default", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None);

        resolved.Should().BeEquivalentTo(DocumentLifecycleHelper.ResolveRules(null, "prose", resolved.ResolvedAt));
    }

    // A short budget, so a read that keeps failing gives up quickly.
    private static readonly RulesReadRetry Quick = new(TimeSpan.FromMilliseconds(300), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80));

    private static void ShouldBeFallback(ResolvedAcceptanceRules resolved, string reasonPart)
    {
        resolved.Source.Should().Be(AcceptanceRulesSource.Fallback);
        resolved.FallbackReason.Should().Contain(reasonPart);
        resolved.Rules.AcceptorRequirement.Should().Be(AcceptorRequirement.Human, "a person accepts when the tenant's rules were not applied");
        resolved.Rules.DecisionGuidance.Should().StartWith("The tenant's own acceptance rules were not applied");
        resolved.Rules.DecisionGuidance.Should().Contain(reasonPart, "the acceptor is told why");
        // Everything else is the shipped default for the type.
        var shipped = DocumentLifecycleHelper.ResolveRules(null, "prose", resolved.ResolvedAt).Rules;
        resolved.Rules.MaxRevisionRounds.Should().Be(shipped.MaxRevisionRounds);
        resolved.Rules.AutonomyLevel.Should().Be(shipped.AutonomyLevel);
    }

    [TestCase(HttpStatusCode.ServiceUnavailable)]
    [TestCase(HttpStatusCode.InternalServerError)]
    [TestCase(HttpStatusCode.RequestTimeout)]
    [TestCase(HttpStatusCode.TooManyRequests)]
    public async Task Rules_that_cannot_be_read_are_retried_then_fall_back_with_a_person_accepting(HttpStatusCode status)
    {
        var (api, handler) = Api(status, new { error = "x" });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None, Quick);

        ShouldBeFallback(resolved, "could not be read");
        handler.Paths.Count.Should().BeGreaterThan(1, "a failed read is retried within the time budget");
    }

    // A client error other than 408/429 will not change on a retry, so the lifecycle falls back at once.
    [TestCase(HttpStatusCode.BadRequest)]
    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.Forbidden)]
    public async Task A_lasting_client_error_falls_back_at_once_without_retrying(HttpStatusCode status)
    {
        var (api, handler) = Api(status, new { error = "no_active_tenant" });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None,
            new RulesReadRetry(TimeSpan.FromSeconds(30), TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80)));

        ShouldBeFallback(resolved, "could not be read");
        resolved.FallbackReason.Should().Contain(((int)status).ToString());
        handler.Paths.Should().ContainSingle("a lasting client error is not retried");
    }

    [Test]
    public async Task An_attempt_that_never_answers_is_cut_off_at_the_budget()
    {
        var handler = new HangingHandler();
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" }).Build();
        var api = new TammaApiClient(new HttpClient(handler), NullLogger<TammaApiClient>.Instance, config);
        var watch = System.Diagnostics.Stopwatch.StartNew();

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None,
            new RulesReadRetry(TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)));

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3), "each attempt has its own timeout inside the budget, not HttpClient's 100s");
        ShouldBeFallback(resolved, "no answer");
        handler.Calls.Should().BeGreaterThan(0);
    }

    [Test]
    public async Task A_zero_budget_still_reads_the_rules_once()
    {
        var (api, handler) = Api(HttpStatusCode.OK, new { source = "type-override", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None,
            new RulesReadRetry(TimeSpan.Zero, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80)));

        resolved.Source.Should().Be(AcceptanceRulesSource.TypeOverride, "a budget of 0 means no retries, not no read");
        handler.Paths.Should().ContainSingle();
    }

    [Test]
    public async Task A_zero_budget_gives_the_one_read_at_least_its_minimum_time()
    {
        var handler = new SlowHandler(TimeSpan.FromMilliseconds(300), new { source = "type-override", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" }).Build();
        var api = new TammaApiClient(new HttpClient(handler), NullLogger<TammaApiClient>.Instance, config);

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None,
            new RulesReadRetry(TimeSpan.Zero, TimeSpan.FromMilliseconds(20), TimeSpan.FromMilliseconds(80)));

        resolved.Source.Should().Be(AcceptanceRulesSource.TypeOverride);
        RulesReadRetry.MinAttemptTimeout.Should().BeGreaterThanOrEqualTo(TimeSpan.FromSeconds(1));
    }

    [Test]
    public void The_default_wait_is_short_so_a_worker_is_not_held()
        => RulesReadRetry.Default.Budget.Should().BeLessThanOrEqualTo(TimeSpan.FromSeconds(5));

    [Test]
    public async Task The_retries_stop_at_the_time_budget()
    {
        var (api, handler) = Api(HttpStatusCode.ServiceUnavailable, new { error = "x" });
        var watch = System.Diagnostics.Stopwatch.StartNew();

        await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None,
            new RulesReadRetry(TimeSpan.FromMilliseconds(400), TimeSpan.FromMilliseconds(50), TimeSpan.FromMilliseconds(100)));

        watch.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(3));
        handler.Paths.Count.Should().BeInRange(2, 12, "the delay grows, and the budget bounds the reads");
    }

    [Test]
    public async Task A_read_that_succeeds_on_a_retry_applies_the_tenants_rules()
    {
        var handler = new FlakyHandler(failures: 2, new { source = "type-override", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" }).Build();
        var api = new TammaApiClient(new HttpClient(handler), NullLogger<TammaApiClient>.Instance, config);

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None,
            new RulesReadRetry(TimeSpan.FromSeconds(5), TimeSpan.FromMilliseconds(10), TimeSpan.FromMilliseconds(20)));

        resolved.Source.Should().Be(AcceptanceRulesSource.TypeOverride);
        resolved.Rules.MaxRevisionRounds.Should().Be(1);
        handler.Calls.Should().Be(3);
    }

    [Test]
    public async Task Without_an_api_client_a_tenants_lifecycle_falls_back_with_a_person_accepting()
    {
        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, null, DateTimeOffset.UtcNow, null, CancellationToken.None, Quick);

        ShouldBeFallback(resolved, "no API client");
    }

    [TestCase("mystery")]
    [TestCase(null)]
    [TestCase("fallback")]
    public async Task An_unknown_rules_source_falls_back_with_a_person_accepting(string? source)
    {
        var (api, handler) = Api(HttpStatusCode.OK, new { source, rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None, Quick);

        ShouldBeFallback(resolved, source is null ? "could not be read" : "unknown rules source");
        handler.Paths.Should().ContainSingle("an answer that is wrong will not change on a retry");
    }

    // An empty body is an answer without rules to the API client; a body that is not rules is unusable.
    [TestCase("", "could not be read")]
    [TestCase("{\"not\":\"rules\"}", "could not be used")]
    public async Task A_tenant_source_with_unusable_rules_falls_back_with_a_person_accepting(string rulesJson, string reason)
    {
        var (api, _) = Api(HttpStatusCode.OK, new { source = "type-override", rulesJson });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None, Quick);

        ShouldBeFallback(resolved, reason);
    }

    [Test]
    public void The_read_budget_comes_from_configuration()
    {
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Documents:RulesReadBudgetSeconds"] = "2.5" }).Build();
        RulesReadRetry.FromConfiguration(config).Budget.Should().Be(TimeSpan.FromSeconds(2.5));
        RulesReadRetry.FromConfiguration(null).Should().Be(RulesReadRetry.Default);
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase(null)]
    public async Task Without_a_tenant_nothing_is_read(string? tenant)
    {
        var (api, handler) = Api(HttpStatusCode.OK, new { source = "type-override", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None);

        resolved.Source.Should().Be(AcceptanceRulesSource.SystemDefault);
        handler.Paths.Should().BeEmpty();
    }

    [TestCase("not-a-tenant")]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public async Task A_tenant_id_that_is_not_valid_falls_back_with_a_person_accepting(string tenant)
    {
        var (api, handler) = Api(HttpStatusCode.OK, new { source = "type-override", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None, Quick);

        ShouldBeFallback(resolved, "tenant id is not valid");
        handler.Paths.Should().BeEmpty();
    }

    // ── the engine route the lifecycle reads ───────────────────────────────

    private static TenantContext TenantOf(Guid? id)
    {
        var tc = new TenantContext();
        if (id is Guid g) tc.SetTenantId(g);
        return tc;
    }

    private static int StatusOf(IResult r) => ((IStatusCodeHttpResult)r).StatusCode ?? 200;

    private static async Task<JsonElement> BodyOf(IResult result)
    {
        var context = new DefaultHttpContext { RequestServices = new Microsoft.Extensions.DependencyInjection.ServiceCollection()
            .AddLogging().BuildServiceProvider() };
        context.Response.Body = new MemoryStream();
        await result.ExecuteAsync(context);
        context.Response.Body.Position = 0;
        return (await JsonDocument.ParseAsync(context.Response.Body)).RootElement.Clone();
    }

    [Test]
    public async Task The_engine_route_returns_the_tenants_rules_for_the_type()
    {
        var resolver = new Mock<IAcceptanceRulesResolver>(MockBehavior.Strict);
        resolver.Setup(r => r.ResolveForTenantAsync(Guid.Parse(Tenant), DocumentTypeKey.Prose, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new ResolvedAcceptanceRules(TightProse(), AcceptanceRulesSource.TypeOverride, 2, "prose", DateTimeOffset.UtcNow));

        var result = await EngineEndpoints.AcceptanceRulesForType("prose", TenantOf(Guid.Parse(Tenant)), resolver.Object, CancellationToken.None);

        StatusOf(result).Should().Be(200);
        var body = await BodyOf(result);
        body.GetProperty("source").GetString().Should().Be("type-override");
        AcceptanceRulesJson.Deserialize(body.GetProperty("rulesJson").GetString()!).MaxRevisionRounds.Should().Be(1);
    }

    [Test]
    public async Task The_engine_route_needs_a_tenant_and_a_known_type()
    {
        var resolver = new Mock<IAcceptanceRulesResolver>(MockBehavior.Strict);
        StatusOf(await EngineEndpoints.AcceptanceRulesForType("prose", TenantOf(null), resolver.Object, CancellationToken.None))
            .Should().Be(StatusCodes.Status400BadRequest);
        StatusOf(await EngineEndpoints.AcceptanceRulesForType("not-a-type", TenantOf(Guid.Parse(Tenant)), resolver.Object, CancellationToken.None))
            .Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task The_engine_route_says_so_when_the_rules_cannot_be_read()
    {
        var resolver = new Mock<IAcceptanceRulesResolver>();
        resolver.Setup(r => r.ResolveForTenantAsync(It.IsAny<Guid>(), It.IsAny<DocumentTypeKey>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("db down"));

        var logger = new Mock<Microsoft.Extensions.Logging.ILogger>();
        logger.Setup(l => l.IsEnabled(It.IsAny<Microsoft.Extensions.Logging.LogLevel>())).Returns(true);
        var loggers = new Mock<Microsoft.Extensions.Logging.ILoggerFactory>();
        loggers.Setup(f => f.CreateLogger(It.IsAny<string>())).Returns(logger.Object);

        StatusOf(await EngineEndpoints.AcceptanceRulesForType("prose", TenantOf(Guid.Parse(Tenant)), resolver.Object, CancellationToken.None, loggers.Object))
            .Should().Be(StatusCodes.Status503ServiceUnavailable);
        logger.Verify(l => l.Log(Microsoft.Extensions.Logging.LogLevel.Error, It.IsAny<Microsoft.Extensions.Logging.EventId>(),
            It.IsAny<It.IsAnyType>(), It.Is<Exception>(e => e.Message == "db down"), It.IsAny<Func<It.IsAnyType, Exception?, string>>()),
            Times.Once, "the cause of a 503 is logged");
    }

    private sealed class SlowHandler(TimeSpan delay, object body) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(delay, cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class HangingHandler : HttpMessageHandler
    {
        public int Calls;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Interlocked.Increment(ref Calls);
            await Task.Delay(Timeout.Infinite, cancellationToken);
            throw new InvalidOperationException("unreachable");
        }
    }

    private sealed class FlakyHandler(int failures, object body) : HttpMessageHandler
    {
        public int Calls { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            return Task.FromResult(Calls <= failures
                ? new HttpResponseMessage(HttpStatusCode.ServiceUnavailable) { Content = new StringContent("{}") }
                : new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
                });
        }
    }

    private sealed class RulesHandler(HttpStatusCode status, object? body) : HttpMessageHandler
    {
        public List<string> Paths { get; } = new();
        public List<string> Tenants { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Paths.Add(request.RequestUri!.AbsolutePath);
            Tenants.Add(request.Headers.TryGetValues("X-Tenant-Id", out var v) ? v.Single() : "");
            return Task.FromResult(new HttpResponseMessage(status)
            {
                Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json"),
            });
        }
    }
}
