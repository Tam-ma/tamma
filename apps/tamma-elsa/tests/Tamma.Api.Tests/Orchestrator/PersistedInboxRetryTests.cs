using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Channels;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>
/// The sweeper publishes every unacked row again and again. A running subscriber gets an item a second time only after its
/// handling failed and the delay is over.
/// </summary>
[TestFixture]
public class PersistedInboxRetryTests
{
    private sealed class Clock : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = DateTimeOffset.UnixEpoch;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    [Test]
    public async Task AFailedItem_IsDeliveredAgain_ByTheSweepersNextPublish_AfterTheDelay()
    {
        var tenant = Guid.NewGuid();
        var failing = Item(tenant);
        var others = new[] { Item(tenant), Item(tenant), Item(tenant) };
        var repository = new Mock<IChannelOutboxRepository>();
        repository.Setup(r => r.ListUnackedAsync(tenant, It.IsAny<string>(), null, It.IsAny<int>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync([Row(failing)]);
        await using var services = new ServiceCollection().AddScoped(_ => repository.Object).BuildServiceProvider();
        var clock = new Clock();
        var inbox = new PersistedOrchestratorInbox(
            services.GetRequiredService<IServiceScopeFactory>(), NullLogger<PersistedOrchestratorInbox>.Instance, clock);
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var items = inbox.SubscribeAsync(tenant, stop.Token).GetAsyncEnumerator(stop.Token);
        async Task<Guid> Next()
        {
            (await items.MoveNextAsync()).Should().BeTrue();
            return items.Current.ItemId;
        }

        (await Next()).Should().Be(failing.ItemId);

        inbox.NotifyPersisted(failing);
        inbox.NotifyPersisted(others[0]);
        (await Next()).Should().Be(others[0].ItemId, "the first delivery is still being handled");

        inbox.RetryLater(tenant, failing.ItemId);
        inbox.NotifyPersisted(failing);
        inbox.NotifyPersisted(others[1]);
        (await Next()).Should().Be(others[1].ItemId, "it rests first");

        clock.Now += PersistedOrchestratorInbox.RetryDelay;
        inbox.NotifyPersisted(failing);
        inbox.NotifyPersisted(failing);
        inbox.NotifyPersisted(others[2]);
        (await Next()).Should().Be(failing.ItemId);
        (await Next()).Should().Be(others[2].ItemId, "it is given once per failure");
        repository.Verify(r => r.AckAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private static OrchestratorInboxItem Item(Guid tenant)
        => new(Guid.NewGuid(), tenant, new EscalationRaised("corr", "escalated", "What next?", "acme/shop#7", null), DateTimeOffset.UnixEpoch);

    private static ChannelOutboxMessage Row(OrchestratorInboxItem item) => new()
    {
        Id = item.ItemId,
        TenantId = item.TenantId,
        PayloadJson = JsonSerializer.Serialize(
            new ChannelEnvelope(item.ItemId, item.TenantId, ChannelAudience.Orchestrator, null, item.Message, item.EnqueuedAt), DocumentJson.Options),
    };
}
