using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Security.Claims;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Data;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Endpoints;

/// <summary>
/// Story 41-31 — <c>POST /api/adl/rollback-approval/resume</c>: only a tenant owner or admin
/// answers an emergency rollback; the tenant and approver come from the caller, and a bad
/// request never reaches the engine.
/// </summary>
[TestFixture]
public class RollbackEndpointsTests
{
    private static readonly Guid Tenant = Guid.Parse("41314131-4131-4131-4131-413141314131");
    private static readonly Guid User = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private CapturingHandler _engine = null!;
    private Mock<IHttpClientFactory> _factory = null!;
    private Mock<ITenantMembershipRepository> _memberships = null!;

    [SetUp]
    public void SetUp()
    {
        _engine = new CapturingHandler();
        _factory = new Mock<IHttpClientFactory>();
        _factory.Setup(f => f.CreateClient(RollbackEndpoints.ElsaClientName))
            .Returns(() => new HttpClient(_engine) { BaseAddress = new Uri("http://engine.test") });
        _memberships = new Mock<ITenantMembershipRepository>();
    }

    [TearDown]
    public void TearDown() => _engine.Dispose();

    [TestCase("owner")]
    [TestCase("admin")]
    public async Task AnOwnerOrAdmin_IsForwarded_WithTheirTenantAndName(string role)
    {
        _memberships.Setup(m => m.GetRoleAsync(Tenant, User)).ReturnsAsync(role);

        var result = await CallAsync(new("run-1", " Approve ", "looks right"));

        StatusOf(result).Should().Be(StatusCodes.Status200OK);
        _engine.Path.Should().Be(RollbackEndpoints.ResumePath);
        using var body = JsonDocument.Parse(_engine.Body!);
        body.RootElement.GetProperty("tenantId").GetString().Should().Be(Tenant.ToString());
        body.RootElement.GetProperty("approvalId").GetString().Should().Be("run-1");
        body.RootElement.GetProperty("decision").GetString().Should().Be("approve");
        body.RootElement.GetProperty("feedback").GetString().Should().Be("looks right");
        body.RootElement.GetProperty("approver").GetString().Should().Be("owner@acme.test");
    }

    [TestCase("member")]
    [TestCase(null)]
    public async Task AnyoneElse_Is403_AndNeverForwarded(string? role)
    {
        _memberships.Setup(m => m.GetRoleAsync(Tenant, User)).ReturnsAsync(role);

        StatusOf(await CallAsync(new("run-1", "approve", null))).Should().Be(StatusCodes.Status403Forbidden);
        _engine.Path.Should().BeNull();
    }

    [Test]
    public async Task ACallerWithNoUserId_Is403()
    {
        var result = await RollbackEndpoints.ResumeApproval(
            new("run-1", "approve", null), TenantContext(Tenant), _memberships.Object, _factory.Object,
            new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim(JwtRegisteredClaimNames.Email, "svc@acme.test") }, "test")),
            CancellationToken.None);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        _engine.Path.Should().BeNull();
    }

    [TestCase("merge")]
    [TestCase("")]
    [TestCase(null)]
    public async Task AnUnknownDecision_Is400(string? decision)
    {
        StatusOf(await CallAsync(new("run-1", decision, null))).Should().Be(StatusCodes.Status400BadRequest);
        _engine.Path.Should().BeNull();
    }

    [Test]
    public async Task AMissingOrOverlongApprovalId_Is400()
    {
        StatusOf(await CallAsync(new(" ", "approve", null))).Should().Be(StatusCodes.Status400BadRequest);
        StatusOf(await CallAsync(new(new string('x', 65), "approve", null))).Should().Be(StatusCodes.Status400BadRequest);
        _engine.Path.Should().BeNull();
    }

    [Test]
    public async Task NoTenant_Is400()
    {
        var result = await RollbackEndpoints.ResumeApproval(
            new("run-1", "approve", null), TenantContext(null), _memberships.Object, _factory.Object, Owner(), CancellationToken.None);
        StatusOf(result).Should().Be(StatusCodes.Status400BadRequest);
    }

    [Test]
    public async Task TheEnginesAnswer_IsPassedBack()
    {
        _memberships.Setup(m => m.GetRoleAsync(Tenant, User)).ReturnsAsync("owner");
        _engine.Status = HttpStatusCode.NotFound;

        StatusOf(await CallAsync(new("run-1", "reject", null))).Should().Be(StatusCodes.Status404NotFound,
            "a run that is not waiting is a 404 from the engine, not a success");
    }

    private Task<IResult> CallAsync(RollbackEndpoints.ApprovalRequest request)
        => RollbackEndpoints.ResumeApproval(request, TenantContext(Tenant), _memberships.Object, _factory.Object, Owner(), CancellationToken.None);

    private static ClaimsPrincipal Owner() => new(new ClaimsIdentity(new[]
    {
        new Claim(JwtRegisteredClaimNames.Email, "owner@acme.test"),
        new Claim(JwtRegisteredClaimNames.Sub, User.ToString()),
    }, "test"));

    private static ITenantContext TenantContext(Guid? tenantId)
    {
        var ctx = new Mock<ITenantContext>();
        ctx.SetupGet(c => c.TenantId).Returns(tenantId);
        return ctx.Object;
    }

    private static int? StatusOf(IResult result) => (result as IStatusCodeHttpResult)?.StatusCode;

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public string? Path { get; private set; }
        public string? Body { get; private set; }
        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Path = request.RequestUri?.AbsolutePath;
            Body = request.Content is null ? null : await request.Content.ReadAsStringAsync(ct);
            return new HttpResponseMessage(Status) { Content = new StringContent("{\"ok\":true}") };
        }
    }
}
