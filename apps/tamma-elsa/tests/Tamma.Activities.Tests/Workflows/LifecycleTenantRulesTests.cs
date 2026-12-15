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

    [TestCase(HttpStatusCode.NotFound)]
    [TestCase(HttpStatusCode.ServiceUnavailable)]
    public async Task Rules_that_cannot_be_read_fall_back_to_the_shipped_default(HttpStatusCode status)
    {
        var (api, _) = Api(status, new { error = "x" });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", Tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None);

        resolved.Source.Should().Be(AcceptanceRulesSource.SystemDefault);
    }

    [TestCase("")]
    [TestCase("not-a-tenant")]
    public async Task Without_a_tenant_nothing_is_read(string tenant)
    {
        var (api, handler) = Api(HttpStatusCode.OK, new { source = "type-override", rulesJson = AcceptanceRulesJson.Serialize(TightProse()) });

        var resolved = await DocumentLifecycleHelper.ResolveRulesAsync(null, "prose", tenant, api, DateTimeOffset.UtcNow, null, CancellationToken.None);

        resolved.Source.Should().Be(AcceptanceRulesSource.SystemDefault);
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

        StatusOf(await EngineEndpoints.AcceptanceRulesForType("prose", TenantOf(Guid.Parse(Tenant)), resolver.Object, CancellationToken.None))
            .Should().Be(StatusCodes.Status503ServiceUnavailable);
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
