using System.Text.Json;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Hubs;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Channels;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Activities.Tests.Actions;

/// <summary>
/// Review of #758 round 2 (finding 4) — <c>POST /api/engine/channel/outbox/acceptance-request</c> is
/// exempt from the autonomy gate, so it must carry acceptance requests and nothing else. Any other
/// message kind is refused before anything is stored; those go through the gated outbox route.
/// </summary>
[TestFixture]
public class AcceptanceRequestRouteTests
{
    private static readonly Guid Tenant = Guid.Parse("7e7e7e7e-0000-4000-8000-000000000003");

    [Test]
    public async Task AnotherMessageKind_IsRefused_AndNothingIsStored()
    {
        var store = new Mock<IChannelOutboxRepository>(MockBehavior.Strict);
        var guidance = new ChannelEnvelope(
            UuidV7.NewGuid(), Tenant, ChannelAudience.Orchestrator, null,
            new GuidanceQuery(Guid.NewGuid(), "acme/shop#7", "Which store?", null), DateTimeOffset.UtcNow);

        var (status, body) = await Post(store.Object, guidance);

        status.Should().Be(StatusCodes.Status400BadRequest);
        body.Should().Contain("acceptance-request");
        store.VerifyNoOtherCalls();
    }

    private static async Task<(int Status, string Body)> Post(IChannelOutboxRepository store, ChannelEnvelope envelope)
    {
        var services = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        var tenantContext = new TenantContext();
        tenantContext.SetTenantId(Tenant);
        var service = new ChannelOutboxService(
            store, Mock.Of<IEventRepository>(), Mock.Of<ITaskAudienceResolver>(),
            new Mock<IHubContext<OrchestratorChannelHub, IOrchestratorChannelClient>> { DefaultValue = DefaultValue.Mock }.Object,
            new Mock<IHubContext<UserChannelHub, IUserChannelClient>> { DefaultValue = DefaultValue.Mock }.Object,
            NullLogger<ChannelOutboxService>.Instance, Mock.Of<IOrchestratorInboxNotifier>());

        var result = await ChannelEndpoints.EnqueueAcceptanceRequestFromEngine(
            new ChannelEndpoints.EnqueueRequest(JsonSerializer.Serialize(envelope, DocumentJson.Options)),
            service, tenantContext, services.GetRequiredService<ILoggerFactory>());
        var http = new DefaultHttpContext { RequestServices = services, Response = { Body = new MemoryStream() } };
        await result.ExecuteAsync(http);
        http.Response.Body.Position = 0;
        return (http.Response.StatusCode, await new StreamReader(http.Response.Body).ReadToEndAsync());
    }
}
