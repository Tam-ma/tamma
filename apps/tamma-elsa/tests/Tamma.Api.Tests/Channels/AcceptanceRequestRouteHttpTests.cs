using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Api.Tests.Orchestrator;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Channels;

/// <summary>
/// Review of #758 (rounds 2 and 3): the acceptance-request write over real HTTP to the API host as
/// production runs it — the Production environment, the real route table and authentication, the
/// real <c>WorkflowsView</c> and <c>EngineServiceOnly</c> policies, the real autonomy gate, and a real
/// engine service key stored in the control-plane database and checked by <c>ApiKeyAuthHandler</c>.
/// The tenant is fresh, so the default policy applies.
///
/// <para>An acceptance request has its own route that never needs a human; that route takes nothing
/// else; any other message on the general outbox route still needs its autonomy level, so at the
/// default it is refused with 409.</para>
///
/// <para>Needs Docker (the shared Postgres container), so it runs in CI. Only the outbox store is
/// replaced, by an in-memory one, so the test can count rows.</para>
/// </summary>
[TestFixture]
public class AcceptanceRequestRouteHttpTests
{
    // The host needs a JWT signing value to start; this test signs in with an API key, so any
    // random value will do (made per run, so no fixed value sits in the source).
    private static readonly string JwtSecret = Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(32));
    private const string AcceptanceRoute = "/api/engine/channel/outbox/acceptance-request";
    private const string OutboxRoute = "/api/engine/channel/outbox";

    private WebApplicationFactory<Program> _factory = null!;
    private CountingOutbox _outbox = null!;
    private Guid _tenantId;
    private string _engineKey = null!;

    [OneTimeSetUp]
    public void OneTimeSetUp()
    {
        Environment.SetEnvironmentVariable("Jwt__Secret", JwtSecret);
        Environment.SetEnvironmentVariable("Jwt__Issuer", "tamma");
        Environment.SetEnvironmentVariable("Jwt__Audience", "tamma-api");
        Environment.SetEnvironmentVariable("Cranl__ApiKey", null);
        Environment.SetEnvironmentVariable("ConnectionStrings__DefaultConnection", ApiTestFixture.Postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("ConnectionStrings__TammaDb", ApiTestFixture.Postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("ConnectionStrings__ControlPlane", ApiTestFixture.Postgres.GetConnectionString());
        Environment.SetEnvironmentVariable("Cranl__EncryptionKey", SaasTestFactory.TestEncryptionKey);
        Environment.SetEnvironmentVariable("TAMMA_PRESERVE_DB", "1");

        _outbox = new CountingOutbox();
        _factory = new SaasTestFactory().WithWebHostBuilder(b =>
        {
            b.UseEnvironment("Production");
            b.DisableAlertHostedServices();
            b.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChannelOutboxRepository>();
                services.AddSingleton<IChannelOutboxRepository>(_outbox);
            });
        });
    }

    [OneTimeTearDown]
    public void OneTimeTearDown()
    {
        _factory?.Dispose();
        Environment.SetEnvironmentVariable("Jwt__Secret", null);
        Environment.SetEnvironmentVariable("Jwt__Issuer", null);
        Environment.SetEnvironmentVariable("Jwt__Audience", null);
        Environment.SetEnvironmentVariable("ConnectionStrings__ControlPlane", null);
        Environment.SetEnvironmentVariable("Cranl__EncryptionKey", null);
        Environment.SetEnvironmentVariable("TAMMA_PRESERVE_DB", null);
    }

    [SetUp]
    public async Task SetUp()
    {
        await ApiTestFixture.ResetDatabaseAsync();
        _tenantId = Guid.NewGuid();
        await TenantTestSession.EnsureTenantAsync(_factory.Services, _tenantId);

        // The engine's key, as an operator mints it (AdminEndpoints.CreateServiceKey): service
        // scope, not tenant-scoped, the platform's "*" permission.
        _engineKey = ApiKeyHasher.NewKey();
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ControlPlaneDbContext>();
        db.ApiKeys.Add(new ApiKey
        {
            Id = Guid.NewGuid(),
            Scope = "service",
            OwnerId = "tamma-engine",
            Label = "engine",
            KeyHash = ApiKeyHasher.Hash(_engineKey),
            KeyPrefix = ApiKeyHasher.Prefix(_engineKey),
            Permissions = ["*"],
            TenantId = null,
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
    }

    private HttpClient EngineClient()
    {
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", _engineKey);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", _tenantId.ToString());
        return client;
    }

    private object Body(ChannelMessage message) => new
    {
        envelopeJson = JsonSerializer.Serialize(
            new ChannelEnvelope(Guid.NewGuid(), _tenantId, ChannelAudience.Orchestrator, null, message, DateTimeOffset.UtcNow),
            DocumentJson.Options),
    };

    private static EscalationRaised Escalated() => new("esc-7", "escalated", "[]", "acme/shop#7", null);

    [Test]
    public async Task AnAcceptanceRequest_IsStored_AtTheDefaultPolicy()
    {
        using var client = EngineClient();

        var response = await client.PostAsJsonAsync(AcceptanceRoute,
            Body(new AcceptanceRequested(OrchestratorTestHarness.MakeRequest(DocumentTypeKey.Plan))));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        _outbox.RowsFor(_tenantId).Should().ContainSingle();
    }

    [Test]
    public async Task AnotherMessage_OnTheAcceptanceRoute_IsRefused()
    {
        using var client = EngineClient();

        var response = await client.PostAsJsonAsync(AcceptanceRoute, Body(Escalated()));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, await response.Content.ReadAsStringAsync());
        _outbox.RowsFor(_tenantId).Should().BeEmpty();
    }

    /// <summary>
    /// Review of #758 round 3 (finding 6): another message relabelled as an acceptance request. It
    /// deserializes as an acceptance request with no request inside.
    /// </summary>
    private object RelabelledBody()
    {
        var envelope = System.Text.Json.Nodes.JsonNode.Parse(JsonSerializer.Serialize(
            new ChannelEnvelope(Guid.NewGuid(), _tenantId, ChannelAudience.Orchestrator, null, Escalated(), DateTimeOffset.UtcNow),
            DocumentJson.Options))!.AsObject();
        var key = envelope.Select(p => p.Key).Single(k => string.Equals(k, "message", StringComparison.OrdinalIgnoreCase));
        envelope[key] = new System.Text.Json.Nodes.JsonObject { ["kind"] = ChannelMessageKinds.AcceptanceRequest };
        return new { envelopeJson = envelope.ToJsonString() };
    }

    [Test]
    public async Task ARelabelledMessage_WithNoRequest_IsRefused_OnTheAcceptanceRoute()
    {
        using var client = EngineClient();

        var response = await client.PostAsJsonAsync(AcceptanceRoute, RelabelledBody());

        var body = await response.Content.ReadAsStringAsync();
        response.StatusCode.Should().Be(HttpStatusCode.BadRequest, body);
        body.Should().Contain("channel_message_invalid", "the outbox service refuses it, not a check in the route");
        _outbox.RowsFor(_tenantId).Should().BeEmpty();
    }

    [Test]
    public async Task ARelabelledMessage_WithNoRequest_IsRefused_OnTheGeneralOutbox()
    {
        // At the default policy the general outbox's autonomy gate refuses first (409). With the level
        // granted, the outbox service refuses it (ChannelOutboxServiceTests covers that check alone).
        using var client = EngineClient();

        var response = await client.PostAsJsonAsync(OutboxRoute, RelabelledBody());

        response.StatusCode.Should().BeOneOf(new[] { HttpStatusCode.Conflict, HttpStatusCode.BadRequest }, await response.Content.ReadAsStringAsync());
        _outbox.RowsFor(_tenantId).Should().BeEmpty();
    }

    [Test]
    public async Task AnotherMessage_OnTheGeneralOutbox_StillNeedsItsLevel_AtTheDefaultPolicy()
    {
        using var client = EngineClient();

        var response = await client.PostAsJsonAsync(OutboxRoute, Body(Escalated()));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        _outbox.RowsFor(_tenantId).Should().BeEmpty();
    }

    [Test]
    public async Task WithoutTheEngineKey_TheRouteIsClosed()
    {
        using var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Add("X-Tenant-Id", _tenantId.ToString());

        var response = await client.PostAsJsonAsync(AcceptanceRoute,
            Body(new AcceptanceRequested(OrchestratorTestHarness.MakeRequest(DocumentTypeKey.Plan))));

        response.StatusCode.Should().Be(HttpStatusCode.Unauthorized);
        _outbox.RowsFor(_tenantId).Should().BeEmpty();
    }

    private sealed class CountingOutbox : IChannelOutboxRepository
    {
        public Task<string?> GetUnfinishedDecisionAsync(Guid tenantId, Guid messageId, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<bool> SaveDecisionAsync(Guid tenantId, Guid messageId, string kind, string? reasoning, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task FinishDecisionAsync(Guid tenantId, Guid messageId, bool applied, CancellationToken ct = default) =>
            AckAsync(tenantId, messageId, null, ct);

        public Task<IReadOnlyDictionary<string, string>> GetDecisionReasonsAsync(
            Guid tenantId, IReadOnlyCollection<string> decisionIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

        private readonly ConcurrentDictionary<Guid, ChannelOutboxMessage> _rows = new();

        public IReadOnlyList<ChannelOutboxMessage> RowsFor(Guid tenantId) =>
            _rows.Values.Where(r => r.TenantId == tenantId).ToList();

        public Task<ChannelOutboxMessage> EnqueueAsync(ChannelOutboxMessage msg, CancellationToken ct = default)
        {
            msg.Status = "pending";
            _rows[msg.Id] = msg;
            return Task.FromResult(msg);
        }

        public Task<List<ChannelOutboxMessage>> ListUnackedAsync(
            Guid tenantId, string audience, Guid? recipientUserId, int limit, CancellationToken ct = default)
            => Task.FromResult(new List<ChannelOutboxMessage>());

        public Task MarkDeliveredAsync(Guid tenantId, Guid messageId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<bool> AckAsync(Guid tenantId, Guid messageId, Guid? recipientUserId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<List<ChannelOutboxMessage>> ListStaleAsync(Guid tenantId, DateTime staleBefore, int limit, CancellationToken ct = default)
            => Task.FromResult(new List<ChannelOutboxMessage>());

        public Task<IReadOnlyList<Guid>> ListTenantsWithPendingAsync(CancellationToken ct = default)
            => Task.FromResult((IReadOnlyList<Guid>)Array.Empty<Guid>());
    }
}
