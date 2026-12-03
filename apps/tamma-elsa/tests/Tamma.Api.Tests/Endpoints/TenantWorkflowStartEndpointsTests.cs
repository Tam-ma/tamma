using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.HttpResults;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services;
using Tamma.Data;

namespace Tamma.Api.Tests.Endpoints;

/// <summary>
/// POST /api/workflows/definitions/{definitionId}/start — the tenant is the
/// caller's verified membership, the definition must be on the closed
/// allowlist, and a body tenantId for another tenant is refused.
/// </summary>
[TestFixture]
public class TenantWorkflowStartEndpointsTests
{
    private static readonly Guid CallerTenant = Guid.Parse("11111111-1111-1111-1111-111111111111");
    private static readonly Guid OtherTenant = Guid.Parse("22222222-2222-2222-2222-222222222222");

    private Mock<IElsaWorkflowService> _elsa = null!;
    private Dictionary<string, object>? _startedInput;
    private string? _startedDefinition;

    [SetUp]
    public void SetUp()
    {
        _startedInput = null;
        _startedDefinition = null;
        _elsa = new Mock<IElsaWorkflowService>(MockBehavior.Strict);
        _elsa.Setup(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()))
            .Callback<string, Dictionary<string, object>>((d, i) => { _startedDefinition = d; _startedInput = i; })
            .ReturnsAsync("instance-1");
    }

    private static ITenantContext Tenant(Guid? id)
    {
        var tc = new TenantContext();
        if (id is Guid g) tc.SetTenantId(g);
        return tc;
    }

    private static TenantWorkflowStartRequest Body(object input) =>
        new(JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(JsonSerializer.Serialize(input)));

    private static int StatusOf(IResult result) => result switch
    {
        IStatusCodeHttpResult s => s.StatusCode ?? 0,
        _ => throw new InvalidOperationException(result.GetType().Name),
    };

    [Test]
    public async Task AllowedWorkflow_StartsWithCallerTenantForced()
    {
        var result = await TenantWorkflowStartEndpoints.Start(
            "issue-triage", Body(new { issueNumber = 7, repository = "acme/app" }), Tenant(CallerTenant), _elsa.Object);

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        ((Accepted<TenantWorkflowStartResponse>)result).Value!.InstanceId.Should().Be("instance-1");
        _startedDefinition.Should().Be("issue-triage");
        _startedInput!["tenantId"].Should().Be(CallerTenant.ToString("D"));
        _startedInput.Should().ContainKeys("issueNumber", "repository");
    }

    [Test]
    public async Task MatchingTenantIdInBody_IsAccepted()
    {
        var result = await TenantWorkflowStartEndpoints.Start(
            "issue-triage", Body(new { tenantId = CallerTenant.ToString().ToUpperInvariant() }), Tenant(CallerTenant), _elsa.Object);

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        _startedInput!["tenantId"].Should().Be(CallerTenant.ToString("D"));
    }

    [Test]
    public async Task NoBody_StartsWithCallerTenant()
    {
        var result = await TenantWorkflowStartEndpoints.Start("research", null, Tenant(CallerTenant), _elsa.Object);

        StatusOf(result).Should().Be(StatusCodes.Status202Accepted);
        _startedInput!["tenantId"].Should().Be(CallerTenant.ToString("D"));
    }

    [TestCase("tenantId")]
    [TestCase("TenantId")]
    [TestCase("TENANTID")]
    public async Task MismatchedTenantIdInBody_Returns403AndDoesNotStart(string key)
    {
        var input = new Dictionary<string, object> { [key] = OtherTenant.ToString() };
        var result = await TenantWorkflowStartEndpoints.Start("issue-triage", Body(input), Tenant(CallerTenant), _elsa.Object);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        _elsa.Verify(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()), Times.Never);
    }

    [Test]
    public async Task NonStringTenantIdInBody_Returns403()
    {
        var result = await TenantWorkflowStartEndpoints.Start(
            "issue-triage", Body(new { tenantId = 42 }), Tenant(CallerTenant), _elsa.Object);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        _elsa.Verify(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()), Times.Never);
    }

    [TestCase("create-tenant")]
    [TestCase("delete-tenant")]
    [TestCase("clean-up-failed-tenant")]
    [TestCase("rotate-secret")]
    [TestCase("hourly-analytics-rollup")]
    [TestCase("llm-call")]
    [TestCase("merge")]
    public async Task ControlPlaneOrInternalWorkflow_Returns403(string definitionId)
    {
        var result = await TenantWorkflowStartEndpoints.Start(
            definitionId, Body(new { tenantId = CallerTenant.ToString() }), Tenant(CallerTenant), _elsa.Object);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        _elsa.Verify(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()), Times.Never);
    }

    [TestCase("no-such-workflow")]
    [TestCase("Issue-Triage")]
    [TestCase("issue-triage/../create-tenant")]
    [TestCase("")]
    public async Task UnknownDefinition_Returns403(string definitionId)
    {
        var result = await TenantWorkflowStartEndpoints.Start(definitionId, null, Tenant(CallerTenant), _elsa.Object);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        _elsa.Verify(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()), Times.Never);
    }

    [Test]
    public async Task NoBoundTenant_Returns403()
    {
        var result = await TenantWorkflowStartEndpoints.Start("issue-triage", null, Tenant(null), _elsa.Object);

        StatusOf(result).Should().Be(StatusCodes.Status403Forbidden);
        _elsa.Verify(e => e.StartWorkflowAsync(It.IsAny<string>(), It.IsAny<Dictionary<string, object>>()), Times.Never);
    }

    [Test]
    public void Allowlist_ExcludesControlPlaneWorkflows()
    {
        TenantStartableWorkflows.Allowed.Should().NotContain(new[]
        {
            "create-tenant", "delete-tenant", "clean-up-failed-tenant", "rotate-secret", "hourly-analytics-rollup",
        });
    }
}
