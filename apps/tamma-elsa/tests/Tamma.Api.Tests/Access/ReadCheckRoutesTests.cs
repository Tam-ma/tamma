using System.Reflection;
using FluentAssertions;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Services.Access;
using Tamma.Api.Tests.Infrastructure;

namespace Tamma.Api.Tests.Access;

/// <summary>The routes the server really has: each that shows events, runs or a named repository checks the caller.</summary>
[TestFixture]
public sealed class ReadCheckRoutesTests
{
    [TestCase("/api/engine/history")]
    [TestCase("/api/engine/events/query")]
    [TestCase("/api/engine/events/state")]
    [TestCase("/api/engine/events/logs")]
    [TestCase("/api/engine/cycle-results")]
    [TestCase("/api/engine/context/{issueNumber}")]
    [TestCase("/api/engine/query-context")]
    [TestCase("/api/engine/runs/{correlationId}/replay", "correlationId")]
    [TestCase("/api/engine/issues/{issueNumber:int}/task-resume", "repository")]
    [TestCase("/api/engine/repo-config", "repo")]
    [TestCase("/api/engine/issues", "repo")]
    [TestCase("/api/engine/issues/{issueNumber:int}", "repo")]
    [TestCase("/api/engine/installation-settings", "repo")]
    [TestCase("/api/engine/security-alerts", "repo")]
    [TestCase("/api/v1/repos/{owner}/{repo}/runner", "owner/repo")]
    [TestCase("/api/v1/runs")]
    [TestCase("/api/v1/runs/{runId:guid}", "runId")]
    [TestCase("/api/v1/llm/runs/{correlationId}/stream", "correlationId")]
    [TestCase("/api/workflows/instances")]
    [TestCase("/api/workflows/instances/{id}/events", "id")]
    [TestCase("/api/dashboard/summary")]
    [TestCase("/api/v1/orgs/{tenantId:guid}/dashboard/summary")]
    [TestCase("/api/v1/orgs/{tenantId:guid}/dashboard/runs")]
    [TestCase("/api/v1/orgs/{tenantId:guid}/analytics/usage")]
    [TestCase("/api/v1/orgs/{tenantId:guid}/analytics/usage/breakdown")]
    [TestCase("/api/v1/orgs/{tenantId:guid}/alerts")]
    [TestCase("/api/v1/orgs/{tenantId:guid}/alerts/{id:guid}")]
    [TestCase("/api/v1/orgs/{tenantId:guid}/agents/{agentId:guid}/runs")]
    [TestCase("/api/v1/orgs/{tenantId:guid}/agents/{agentId:guid}/trail")]
    [TestCase("/api/v1/onboarding/status")]
    [TestCase("/api/actions/authorizations")]
    public void The_route_checks_what_the_caller_may_read(string route, string? key = null)
    {
        using var _ = ApiTestFixture.Factory.CreateClient();
        var services = ApiTestFixture.Factory.Services;
        var endpoints = services.GetServices<EndpointDataSource>().SelectMany(s => s.Endpoints).OfType<RouteEndpoint>()
            .Where(e => "/" + e.RoutePattern.RawText?.Trim('/') == route
                && (e.Metadata.GetMetadata<HttpMethodMetadata>()?.HttpMethods is not { } methods || methods.Contains(route.EndsWith("query-context") ? "POST" : "GET")))
            .ToList();

        endpoints.Should().NotBeEmpty();
        foreach (var endpoint in endpoints)
        {
            if (key is not null)
                endpoint.Metadata.GetMetadata<ReadCheck>()!.Key.Should().Be(key);
            else
                endpoint.Metadata.GetMetadata<MethodInfo>()!.GetParameters().Should().Contain(p => p.ParameterType == typeof(CallerAccess));
        }
    }
}
