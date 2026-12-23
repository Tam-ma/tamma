using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using NUnit.Framework;

namespace Tamma.Api.Tests.Auth;

/// <summary>The engine's key through the real routes and policies.</summary>
[TestFixture]
public sealed class EngineApiKeyRouteTests
{
    private static async Task<HttpStatusCode> Send(
        HttpMethod method, string path, string? key, Guid? tenant = null, object? body = null)
    {
        using var client = ApiTestFixture.Factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = key is null ? null : new("Bearer", key);
        using var request = new HttpRequestMessage(method, path);
        if (tenant is not null) request.Headers.Add("X-Tenant-Id", tenant.ToString());
        if (body is not null) request.Content = JsonContent.Create(body);
        using var response = await client.SendAsync(request);
        return response.StatusCode;
    }

    [Test]
    public async Task Only_the_exact_key_passes_the_service_check()
    {
        var key = SaasTestFactory.EngineKey;
        (await Send(HttpMethod.Get, "/api/engine/service-check", key)).Should().Be(HttpStatusCode.NoContent);
        foreach (var wrong in new[] { null, "tamma_sk_", key[..^1] + "z", "not-a-key" })
            (await Send(HttpMethod.Get, "/api/engine/service-check", wrong)).Should().Be(HttpStatusCode.Unauthorized);
    }

    [Test]
    public async Task It_reads_and_reports_for_an_organization_but_does_not_manage_it()
    {
        var tenant = Guid.NewGuid();
        var owner = await TenantTestSession.TokenAsync(ApiTestFixture.Factory.Services, tenant);
        var key = SaasTestFactory.EngineKey;

        foreach (var path in new[] { "/api/projects", "/api/providers/health", "/api/engine/state" })
            (await Send(HttpMethod.Get, path, key, tenant)).Should().Be(HttpStatusCode.OK, path);
        foreach (var report in new[] { "success", "failure" })
            (await Send(HttpMethod.Post, $"/api/providers/health/providers/made-up-provider/{report}", key, tenant, new { }))
                .Should().Be(HttpStatusCode.OK, report);
        (await Send(HttpMethod.Post, "/api/providers/diagnostics", key, tenant, Call)).Should().Be(HttpStatusCode.Created);

        (await Send(HttpMethod.Post, "/api/providers/health/providers/openai/reset", key, tenant, new { }))
            .Should().Be(HttpStatusCode.Forbidden);
        (await Send(HttpMethod.Put, "/api/prompts/developer/implement-feature", key, tenant, new { body = "x" }))
            .Should().Be(HttpStatusCode.Forbidden);
        (await Send(HttpMethod.Get, "/api/engine/service-check", owner)).Should().Be(HttpStatusCode.Forbidden);
    }

    private static readonly object Call = new
        { providerKey = "made-up-provider", durationMs = 1.0, tokensUsed = 1, cost = 0m, success = true };

    [Test]
    public async Task Without_an_organization_it_reaches_no_organization_route()
    {
        var key = SaasTestFactory.EngineKey;
        foreach (var path in new[] { "/api/projects", "/api/providers/health", "/api/engine/state" })
            (await Send(HttpMethod.Get, path, key)).Should().Be(HttpStatusCode.Forbidden, path);
        foreach (var path in new[] { "/api/providers/health/providers/made-up-provider/failure", "/api/providers/diagnostics" })
            (await Send(HttpMethod.Post, path, key, body: Call)).Should().Be(HttpStatusCode.Forbidden, path);
    }

    [TestCase("/api/admin/users")]
    [TestCase("/api/admin/service-keys")]
    [TestCase("/api/v1/tenants")]
    public async Task It_is_not_a_platform_owner_or_a_user(string path) =>
        (await Send(HttpMethod.Get, path, SaasTestFactory.EngineKey)).Should().Be(HttpStatusCode.Forbidden);

    [Test]
    public async Task It_cannot_read_a_persons_own_keys() =>
        (await Send(HttpMethod.Get, "/api/v1/me/keys", SaasTestFactory.EngineKey))
            .Should().BeOneOf(HttpStatusCode.Unauthorized, HttpStatusCode.Forbidden);
}
