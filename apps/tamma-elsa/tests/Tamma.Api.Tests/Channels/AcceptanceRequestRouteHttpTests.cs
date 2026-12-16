using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Encodings.Web;
using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Authentication;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Options;
using NUnit.Framework;
using Tamma.Api.Auth;
using Tamma.Api.Tests.Infrastructure;
using Tamma.Api.Tests.Orchestrator;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Channels;

/// <summary>
/// Review of #758 round 2 (finding 5): the acceptance-request write, sent over real HTTP to the
/// real API host with the real route table, the real autonomy gate, the production
/// <c>EngineServiceOnly</c> policy and the engine's service credential, at the default policy
/// (a fresh tenant with no policy rows).
///
/// <para>The acceptance request has its own route that never needs a human; any other message
/// sent to the general outbox route still needs its autonomy level, so at the default it is
/// refused with 409.</para>
///
/// <para>Needs Docker (the shared <see cref="ApiTestFixture"/> starts a Postgres container), so it
/// runs in CI. Only the outbox store is replaced, by an in-memory one, so the test can count rows.</para>
/// </summary>
[TestFixture]
public class AcceptanceRequestRouteHttpTests
{
    private const string EngineBearer = "engine-callback-token";
    private const string AcceptanceRoute = "/api/engine/channel/outbox/acceptance-request";
    private const string OutboxRoute = "/api/engine/channel/outbox";

    private WebApplicationFactory<Program> _factory = null!;
    private CountingOutbox _outbox = null!;
    private Guid _tenantId;

    [SetUp]
    public void SetUp()
    {
        _outbox = new CountingOutbox();
        _tenantId = Guid.NewGuid();

        _factory = ApiTestFixture.Factory.WithWebHostBuilder(builder =>
        {
            builder.UseEnvironment("Development");
            builder.DisableAlertHostedServices();
            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IChannelOutboxRepository>();
                services.AddSingleton<IChannelOutboxRepository>(_outbox);

                services.AddScoped(_ => new ServiceAuthPrincipal(
                    Guid.NewGuid(), "tamma-engine", Array.Empty<string>(), _tenantId));

                services.AddAuthentication(EngineAuthHandler.SchemeName)
                    .AddScheme<AuthenticationSchemeOptions, EngineAuthHandler>(EngineAuthHandler.SchemeName, _ => { });
                services.AddHttpContextAccessor();
                services.AddSingleton<IAuthorizationHandler, ServicePrincipalHandler>();
                services.AddAuthorization(options =>
                {
                    options.DefaultPolicy = new AuthorizationPolicyBuilder()
                        .AddAuthenticationSchemes(EngineAuthHandler.SchemeName)
                        .RequireAuthenticatedUser()
                        .Build();
                    options.AddPolicy("EngineServiceOnly", p =>
                    {
                        p.AddAuthenticationSchemes(EngineAuthHandler.SchemeName);
                        p.RequireAuthenticatedUser();
                        p.AddRequirements(new ServicePrincipalRequirement());
                    });
                });
            });
        });
    }

    [TearDown]
    public void TearDown() => _factory?.Dispose();

    private async Task<HttpClient> EngineClientAsync()
    {
        await TenantTestSession.EnsureTenantAsync(_factory.Services, _tenantId);
        var client = _factory.CreateClient();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", EngineBearer);
        client.DefaultRequestHeaders.Add("X-Tenant-Id", _tenantId.ToString());
        return client;
    }

    private object Body(ChannelMessage message, ChannelAudience audience) => new
    {
        envelopeJson = JsonSerializer.Serialize(
            new ChannelEnvelope(Guid.NewGuid(), _tenantId, audience, null, message, DateTimeOffset.UtcNow),
            DocumentJson.Options),
    };

    [Test]
    public async Task AnAcceptanceRequest_IsStored_AtTheDefaultPolicy()
    {
        using var client = await EngineClientAsync();
        var request = OrchestratorTestHarness.MakeRequest(DocumentTypeKey.Plan);

        var response = await client.PostAsJsonAsync(AcceptanceRoute,
            Body(new AcceptanceRequested(request), ChannelAudience.Orchestrator));

        response.StatusCode.Should().Be(HttpStatusCode.Accepted, await response.Content.ReadAsStringAsync());
        _outbox.RowsFor(_tenantId).Should().ContainSingle();
    }

    [Test]
    public async Task AnotherMessage_OnTheAcceptanceRoute_IsRefused()
    {
        using var client = await EngineClientAsync();

        var response = await client.PostAsJsonAsync(AcceptanceRoute,
            Body(new GuidanceQuery(Guid.NewGuid(), "acme/shop#7", "Which store?", null), ChannelAudience.Orchestrator));

        response.StatusCode.Should().Be(HttpStatusCode.BadRequest);
        _outbox.RowsFor(_tenantId).Should().BeEmpty();
    }

    [Test]
    public async Task AnotherMessage_OnTheGeneralOutbox_StillNeedsItsLevel_AtTheDefaultPolicy()
    {
        using var client = await EngineClientAsync();

        var response = await client.PostAsJsonAsync(OutboxRoute,
            Body(new GuidanceQuery(Guid.NewGuid(), "acme/shop#7", "Which store?", null), ChannelAudience.Orchestrator));

        response.StatusCode.Should().Be(HttpStatusCode.Conflict, await response.Content.ReadAsStringAsync());
        _outbox.RowsFor(_tenantId).Should().BeEmpty();
    }

    private sealed class CountingOutbox : IChannelOutboxRepository
    {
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

    private sealed class EngineAuthHandler : AuthenticationHandler<AuthenticationSchemeOptions>
    {
        public const string SchemeName = "TestEngineAcceptance";

        public EngineAuthHandler(
            IOptionsMonitor<AuthenticationSchemeOptions> options,
            Microsoft.Extensions.Logging.ILoggerFactory logger,
            UrlEncoder encoder)
            : base(options, logger, encoder) { }

        protected override Task<AuthenticateResult> HandleAuthenticateAsync()
        {
            var header = Request.Headers.Authorization.ToString();
            if (!header.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
                return Task.FromResult(AuthenticateResult.NoResult());
            if (!string.Equals(header["Bearer ".Length..].Trim(), EngineBearer, StringComparison.Ordinal))
                return Task.FromResult(AuthenticateResult.Fail("Invalid token"));

            Context.SetAuthPrincipal(Context.RequestServices.GetRequiredService<ServiceAuthPrincipal>());
            var identity = new ClaimsIdentity(
                new[] { new Claim(ClaimTypes.NameIdentifier, "tamma-engine"), new Claim("scope", "service") },
                SchemeName);
            return Task.FromResult(AuthenticateResult.Success(
                new AuthenticationTicket(new ClaimsPrincipal(identity), SchemeName)));
        }
    }
}
