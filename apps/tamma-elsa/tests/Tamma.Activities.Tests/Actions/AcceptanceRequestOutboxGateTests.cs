using System.Security.Claims;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Infrastructure;
using Tamma.Api.Services.Actions;
using Tamma.Core.Actions;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// The engine writes an acceptance request to <c>POST /api/engine/channel/outbox</c>. Sending that
/// request is asking for a decision, not taking an action: the Orchestrator's acceptance guardrails
/// govern the decision itself. So the write must never need a human, at any autonomy setting.
///
/// <para>Before the fix the outbox action needed autonomy 75 while the shipped default is 70, so
/// the real gate answered 409 (requires a human) and every default tenant's acceptance request
/// escalated as undelivered.</para>
///
/// <para>Harness: the real <see cref="AutonomyGateEndpointFilter"/> and the real
/// <see cref="AutonomyGateService"/> over the production route's binding, with the default policy
/// (no assignment rows) and the engine's service credential. Only the policy and rules reads are
/// stubbed.</para>
/// </summary>
[TestFixture]
public class AcceptanceRequestOutboxGateTests
{
    private static readonly ActionKey Outbox =
        new(ActionNamespace.Effect, ExternalEffect.EngineChannelOutboxEnqueue.ToWire());

    // Review of #758 round 2 (finding 4): the exemption covers acceptance requests only.
    private static readonly ActionKey AcceptanceRequest =
        new(ActionNamespace.Effect, ExternalEffect.EngineAcceptanceRequestEnqueue.ToWire());

    [Test]
    public void TheAcceptanceRequestWrite_HasItsOwnRoute_AndAction()
    {
        ActionCatalog.ByKey[AcceptanceRequest].SiteKey
            .Should().StartWith("POST /api/engine/channel/outbox/acceptance-request ");
        ActionCatalog.ByKey[AcceptanceRequest].IsMachinery.Should().BeTrue();
        ActionCatalog.ByKey[Outbox].SiteKey.Should().StartWith("POST /api/engine/channel/outbox ");
        ActionCatalog.ByKey[Outbox].IsMachinery.Should().BeFalse("other outbox messages keep the normal gate");
    }

    [Test]
    public async Task TheEngine_WritesAnAcceptanceRequest_AtTheDefaultAutonomy()
    {
        var (status, handlerRan) = await PostAsEngine(AcceptanceDefaults.Rules.AutonomyLevel, AcceptanceRequest);

        status.Should().Be(StatusCodes.Status200OK, "asking for a decision never needs a human");
        handlerRan.Should().BeTrue();
    }

    [Test]
    public async Task TheEngine_WritesAnAcceptanceRequest_AtEveryAutonomy()
    {
        var blocked = new List<int>();
        for (var dial = AutonomyDial.Min; dial <= AutonomyDial.Max; dial++)
        {
            var (_, handlerRan) = await PostAsEngine(dial, AcceptanceRequest);
            if (!handlerRan) blocked.Add(dial);
        }

        blocked.Should().BeEmpty("the acceptance-request write is plumbing for a decision, not a decision");
    }

    [Test]
    public async Task OtherOutboxMessages_StayUnderTheGate()
    {
        var (status, handlerRan) = await PostAsEngine(AcceptanceDefaults.Rules.AutonomyLevel, Outbox);
        handlerRan.Should().BeFalse("a task assignment, guidance or agent question still needs its level");
        status.Should().Be(StatusCodes.Status409Conflict);

        (await PostAsEngine(ActionCatalog.ByKey[Outbox].DefaultMinAutonomy, Outbox)).HandlerRan
            .Should().BeTrue("at its level the gate lets it through");
    }

    private static async Task<(int Status, bool HandlerRan)> PostAsEngine(int dial, ActionKey action)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddScoped(_ => new ActionGateEventsService(new NoEvents()));
        services.AddScoped<IGovernancePrincipalResolver, TenantPrincipal>();
        services.AddScoped<IAutonomyGate>(sp => new AutonomyGateService(
            sp.GetRequiredService<IGovernancePrincipalResolver>(),
            new DefaultPolicy(),
            new DialRules(dial),
            sp.GetRequiredService<ActionGateEventsService>()));

        var http = new DefaultHttpContext
        {
            RequestServices = services.BuildServiceProvider(),
            User = new ClaimsPrincipal(new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, "tamma-engine"), new Claim("scope", "service") },
                authenticationType: "ApiKey")),
        };
        http.SetAuthPrincipal(new ServiceAuthPrincipal(Guid.NewGuid(), "tamma-engine", Array.Empty<string>(), null));
        http.Request.Method = "POST";
        http.Request.Path = "/api/engine/channel/outbox";
        http.Response.Body = new MemoryStream();
        http.Features.Set<IEndpointFeature>(new EndpointFeature
        {
            Endpoint = new Endpoint(
                _ => Task.CompletedTask,
                new EndpointMetadataCollection(new GovernanceEnforcementMetadata(), new ActionGateMetadata(action)),
                "acceptance-request-outbox"),
        });

        var handlerRan = false;
        var result = await new AutonomyGateEndpointFilter().InvokeAsync(
            new InvocationContext(http),
            _ => { handlerRan = true; return ValueTask.FromResult<object?>(Results.Ok()); });
        if (result is IResult r) await r.ExecuteAsync(http);
        return (http.Response.StatusCode, handlerRan);
    }

    private sealed class TenantPrincipal : IGovernancePrincipalResolver
    {
        private static readonly Guid Tenant = Guid.NewGuid();
        public Task<GovernancePrincipal> ResolveAsync(ClaimsPrincipal? caller = null, CancellationToken ct = default)
            => Task.FromResult(GovernancePrincipal.ForTenant(Tenant));
    }

    /// <summary>The default policy: no platform, tenant or principal rows.</summary>
    private sealed class DefaultPolicy : IGovernancePolicySnapshotProvider
    {
        private static Dictionary<string, ActionAssignmentValue> None() => new(StringComparer.Ordinal);
        private readonly GovernancePolicySnapshot _snapshot = GovernancePolicySnapshot.FromSuccessfulRead(None(), None(), None(), None());
        public GovernancePolicySnapshot GetSnapshot(GovernancePrincipal principal) => _snapshot;
        public GovernancePolicySnapshot GetSnapshotForAmbient(Guid? tenantId) => _snapshot;
        public Task RefreshAsync(CancellationToken ct = default) => Task.CompletedTask;
    }

    private sealed class DialRules(int dial) : IAcceptanceRulesResolver
    {
        private ResolvedAcceptanceRules Resolved => new(
            AcceptanceDefaults.Rules with { AutonomyLevel = dial }, AcceptanceRulesSource.SystemDefault, 1, "base",
            DateTimeOffset.UtcNow);
        public Task<ResolvedAcceptanceRules> ResolveAsync(Guid? userId, DocumentTypeKey documentType, CancellationToken ct = default)
            => Task.FromResult(Resolved);
        public Task<ResolvedAcceptanceRules> ResolveForTenantAsync(Guid tenantId, DocumentTypeKey documentType, CancellationToken ct = default)
            => Task.FromResult(Resolved);
        public Task<ResolvedAcceptanceRules> ResolveBaseAsync(Guid? userId, CancellationToken ct = default)
            => Task.FromResult(Resolved);
        public Task<ResolvedAcceptanceRules> ResolveBaseForTenantAsync(Guid tenantId, CancellationToken ct = default)
            => Task.FromResult(Resolved);
    }

    private sealed class EndpointFeature : IEndpointFeature
    {
        public Endpoint? Endpoint { get; set; }
    }

    private sealed class InvocationContext(HttpContext http) : EndpointFilterInvocationContext
    {
        public override HttpContext HttpContext { get; } = http;
        public override IList<object?> Arguments { get; } = new List<object?>();
        public override T GetArgument<T>(int index) => throw new NotSupportedException();
    }

    private sealed class NoEvents : IEventRepository
    {
        public Task<DomainEvent> AppendAsync(DomainEvent evt) => Task.FromResult(evt);
        public Task<DomainEvent?> GetByIdAsync(Guid id) => Task.FromResult<DomainEvent?>(null);
        public Task<List<DomainEvent>> QueryAsync(Guid? tenantId, string? type, int? issueNumber, int limit)
            => Task.FromResult(new List<DomainEvent>());
        public Task<DomainEvent?> GetLastByTypeAsync(Guid tenantId, string type) => Task.FromResult<DomainEvent?>(null);
        public Task ClearAsync(Guid tenantId) => Task.CompletedTask;
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> QueryWithPaginationAsync(
            Guid? tenantId, string? type, int? issueNumber, int limit, int offset)
            => Task.FromResult<(IReadOnlyList<DomainEvent>, int)>((Array.Empty<DomainEvent>(), 0));
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> ListByTenantAsync(
            Guid tenantId, string? typePrefix, int limit, int offset)
            => Task.FromResult<(IReadOnlyList<DomainEvent>, int)>((Array.Empty<DomainEvent>(), 0));
    }
}
