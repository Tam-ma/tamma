using System.Net;
using System.Text;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Data;

namespace Tamma.Api.Tests.Releases;

[TestFixture]
public class ReleaseEndpointsTests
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
                Content = new StringContent("{\"started\":true}", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static (IHttpClientFactory Factory, CaptureHandler Handler) Engine()
    {
        var handler = new CaptureHandler();
        var factory = new Mock<IHttpClientFactory>();
        factory.Setup(f => f.CreateClient(ReleaseEndpoints.ElsaClientName))
            .Returns(new HttpClient(handler) { BaseAddress = new Uri("http://elsa") });
        return (factory.Object, handler);
    }

    private static ITenantContext Tenant(Guid? id)
    {
        var tc = new Mock<ITenantContext>();
        tc.SetupGet(t => t.TenantId).Returns(id);
        return tc.Object;
    }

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
    public async Task Start_ForwardsToTheEngine_WithTheCallersTenant()
    {
        var tenant = Guid.NewGuid();
        var (factory, handler) = Engine();
        var result = await ReleaseEndpoints.Start(
            new ReleaseEndpoints.StartReleaseRequest("acme/web", "main", "minor"), Tenant(tenant), factory, CancellationToken.None);

        (await StatusOf(result)).Should().Be(200);
        handler.Path.Should().Be(ReleaseEndpoints.StartPath);
        handler.Body.Should().Contain(tenant.ToString()).And.Contain("acme/web").And.Contain("minor");
    }

    [TestCase(null, "acme/web", null)]
    [TestCase("t", "acme", null)]
    [TestCase("t", "", null)]
    [TestCase("t", "acme/web", "huge")]
    public async Task Start_RejectsBadInput_WithoutCallingTheEngine(string? tenant, string repo, string? bump)
    {
        var (factory, handler) = Engine();
        var result = await ReleaseEndpoints.Start(
            new ReleaseEndpoints.StartReleaseRequest(repo, null, bump),
            Tenant(tenant is null ? null : Guid.NewGuid()), factory, CancellationToken.None);

        (await StatusOf(result)).Should().Be(400);
        handler.Path.Should().BeNull();
    }
}
