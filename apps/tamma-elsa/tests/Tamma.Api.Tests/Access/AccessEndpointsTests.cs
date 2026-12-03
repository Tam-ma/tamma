using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Access;

[TestFixture]
public class AccessEndpointsTests
{
    private sealed class CaptureHandler : HttpMessageHandler
    {
        public string? Path;
        public string? Body;
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri!.AbsolutePath;
            Body = await request.Content!.ReadAsStringAsync(ct);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"resumed\":true}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static (IHttpClientFactory Factory, CaptureHandler Handler) Engine()
    {
        var handler = new CaptureHandler();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(AccessEndpoints.ElsaClientName))
            .Returns(new HttpClient(handler) { BaseAddress = new Uri("http://elsa") });
        return (factory.Object, handler);
    }

    private static ITenantContext Tenant(Guid? id)
    {
        var tc = new Mock<ITenantContext>();
        tc.SetupGet(t => t.TenantId).Returns(id);
        return tc.Object;
    }

    private static ITenantMembershipRepository Members(int count, string? role = "admin")
    {
        var repo = new Mock<ITenantMembershipRepository>();
        repo.Setup(r => r.GetRoleAsync(It.IsAny<Guid>(), It.IsAny<Guid>())).ReturnsAsync(role);
        repo.Setup(r => r.ListByTenantAsync(It.IsAny<Guid>(), It.IsAny<int>(), It.IsAny<int>()))
            .ReturnsAsync((new List<TenantMembership>(), count));
        return repo.Object;
    }

    private static ClaimsPrincipal Caller(Guid userId)
        => new(new ClaimsIdentity(new[]
        {
            new Claim(JwtRegisteredClaimNames.Sub, userId.ToString()),
            new Claim(JwtRegisteredClaimNames.Email, "admin@acme.test"),
        }, "test"));

    private static async Task<int> StatusOf(IResult result)
    {
        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider(),
        };
        http.Response.Body = new MemoryStream();
        await result.ExecuteAsync(http);
        return http.Response.StatusCode;
    }

    [Test]
    public async Task Decide_ForwardsTheCallersTenant_Approver_AndMemberCount()
    {
        var tenant = Guid.NewGuid();
        var user = Guid.NewGuid();
        var (factory, handler) = Engine();

        var result = await AccessEndpoints.Decide("abc123", new AccessEndpoints.DecisionRequest(" Approve "),
            Tenant(tenant), Members(3), factory, Caller(user), CancellationToken.None);

        (await StatusOf(result)).Should().Be(200);
        handler.Path.Should().Be(AccessEndpoints.ResumePath);
        var body = JsonDocument.Parse(handler.Body!).RootElement;
        body.GetProperty("tenantId").GetString().Should().Be(tenant.ToString());
        body.GetProperty("requestId").GetString().Should().Be("abc123");
        body.GetProperty("decision").GetString().Should().Be("approve");
        body.GetProperty("approverUserId").GetString().Should().Be(user.ToString());
        body.GetProperty("memberCount").GetInt32().Should().Be(3);
    }

    [TestCase("member")]
    [TestCase(null)]
    public async Task Decide_RefusesAnyoneButAnOwnerOrAdmin(string? role)
    {
        var (factory, handler) = Engine();
        var result = await AccessEndpoints.Decide("abc", new AccessEndpoints.DecisionRequest("approve"),
            Tenant(Guid.NewGuid()), Members(2, role), factory, Caller(Guid.NewGuid()), CancellationToken.None);

        (await StatusOf(result)).Should().Be(403);
        handler.Path.Should().BeNull();
    }

    [Test]
    public async Task Decide_RefusesACallerWithNoUserId()
    {
        var (factory, handler) = Engine();
        var keyOnly = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("scope", "workflows:manage") }, "ApiKey"));
        var result = await AccessEndpoints.Decide("abc", new AccessEndpoints.DecisionRequest("approve"),
            Tenant(Guid.NewGuid()), Members(2), factory, keyOnly, CancellationToken.None);

        (await StatusOf(result)).Should().Be(403);
        handler.Path.Should().BeNull();
    }

    [TestCase(true, "maybe", "abc")]
    [TestCase(true, "", "abc")]
    [TestCase(true, "approve", " ")]
    [TestCase(false, "approve", "abc")]
    public async Task Decide_RejectsBadInput_WithoutCallingTheEngine(bool hasTenant, string decision, string requestId)
    {
        var (factory, handler) = Engine();
        var result = await AccessEndpoints.Decide(requestId, new AccessEndpoints.DecisionRequest(decision),
            Tenant(hasTenant ? Guid.NewGuid() : null), Members(1), factory, Caller(Guid.NewGuid()), CancellationToken.None);

        (await StatusOf(result)).Should().Be(400);
        handler.Path.Should().BeNull();
    }
}
