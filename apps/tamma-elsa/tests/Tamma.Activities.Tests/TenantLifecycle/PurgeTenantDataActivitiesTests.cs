using System.Net;
using System.Text.Json;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.State;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.TenantLifecycle;

namespace Tamma.Activities.Tests.TenantLifecycle;

/// <summary>GDPR audit B5 — the purge steps for tenant data outside the schema.</summary>
[TestFixture]
public class PurgeTenantDataActivitiesTests
{
    private static readonly Guid Tenant = Guid.Parse("11111111-2222-3333-4444-555555555555");

    private static WorkflowInstance Instance(
        string? correlationId = null,
        Dictionary<string, object>? input = null,
        Dictionary<string, object>? properties = null)
        => new()
        {
            Id = Guid.NewGuid().ToString("N"),
            CorrelationId = correlationId,
            WorkflowState = new WorkflowState
            {
                Input = input ?? new Dictionary<string, object>(),
                Properties = properties ?? new Dictionary<string, object>(),
            },
        };

    [Test]
    public void BelongsToTenant_MatchesStructuredTenantKeys_AndCorrelationSegments()
    {
        PurgeTenantElsaHistoryActivity.BelongsToTenant(
            Instance(correlationId: $"project-setup:{Tenant:D}:owner/repo"), Tenant).Should().BeTrue();
        PurgeTenantElsaHistoryActivity.BelongsToTenant(
            Instance(input: new() { ["tenantId"] = Tenant.ToString("D") }), Tenant).Should().BeTrue();
        PurgeTenantElsaHistoryActivity.BelongsToTenant(
            Instance(input: new() { ["TenantId"] = Tenant }), Tenant).Should().BeTrue();
        PurgeTenantElsaHistoryActivity.BelongsToTenant(
            Instance(properties: new() { ["Tamma:BrainCell:TenantId"] = JsonSerializer.SerializeToElement(Tenant.ToString("N")) }), Tenant)
            .Should().BeTrue();
    }

    [Test]
    public void BelongsToTenant_IgnoresFreeTextMentions()
    {
        // Another tenant's issue body or diff that mentions this tenant id
        // must never make the instance this tenant's.
        var other = Guid.NewGuid();
        PurgeTenantElsaHistoryActivity.BelongsToTenant(
            Instance(input: new()
            {
                ["tenantId"] = other.ToString(),
                ["issueJson"] = $"{{\"body\":\"see tenant {Tenant}\"}}",
            }), Tenant).Should().BeFalse();
        PurgeTenantElsaHistoryActivity.BelongsToTenant(
            Instance(properties: new() { ["notes"] = $"mentions {Tenant:N}" }), Tenant).Should().BeFalse();
        PurgeTenantElsaHistoryActivity.BelongsToTenant(
            Instance(correlationId: $"issue-{Tenant}"), Tenant).Should().BeFalse();
    }

    [Test]
    public void BelongsToTenant_TenantKeyWinsOverCorrelation()
    {
        var other = Guid.NewGuid();
        PurgeTenantElsaHistoryActivity.BelongsToTenant(
            Instance(correlationId: Tenant.ToString(), input: new() { ["tenantId"] = other.ToString() }), Tenant)
            .Should().BeFalse();
        PurgeTenantElsaHistoryActivity.BelongsToTenant(new WorkflowInstance { Id = "x" }, Tenant).Should().BeFalse();
    }

    [Test]
    public void LifecycleWorkflowsAreKept()
    {
        PurgeTenantElsaHistoryActivity.KeptDefinitions.Should()
            .Contain(new[] { "delete-tenant", "create-tenant", "clean-up-failed-tenant" });
    }

    [Test]
    public void VectorCollection_MatchesTheApisTenantCollection()
    {
        DeleteTenantVectorCollectionActivity.CollectionFor(Tenant)
            .Should().Be("tenant_11111111222233334444555555555555");
    }

    [Test]
    public async Task VectorDelete_CallsTheSidecarWithTheServiceToken()
    {
        var handler = new Recorder(HttpStatusCode.OK);
        using var http = new HttpClient(handler);

        await DeleteTenantVectorCollectionActivity.DeleteAsync(
            http, "http://intelligence-server:4100", "svc-token", Tenant, CancellationToken.None);

        handler.Last!.Method.Should().Be(HttpMethod.Delete);
        handler.Last.RequestUri!.ToString().Should()
            .Be("http://intelligence-server:4100/kb/vector-db/collections/tenant_11111111222233334444555555555555");
        handler.Last.Headers.Authorization!.ToString().Should().Be("Bearer svc-token");
    }

    [Test]
    public async Task VectorDelete_FailsTheStep_WhenTheSidecarRefuses()
    {
        using var http = new HttpClient(new Recorder(HttpStatusCode.Unauthorized));

        var act = () => DeleteTenantVectorCollectionActivity.DeleteAsync(
            http, "http://intelligence-server:4100", "wrong", Tenant, CancellationToken.None);

        await act.Should().ThrowAsync<InvalidOperationException>().WithMessage("*401*");
    }

    private sealed class Recorder(HttpStatusCode status) : HttpMessageHandler
    {
        public HttpRequestMessage? Last { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Last = request;
            return Task.FromResult(new HttpResponseMessage(status) { Content = new StringContent("{}") });
        }
    }
}
