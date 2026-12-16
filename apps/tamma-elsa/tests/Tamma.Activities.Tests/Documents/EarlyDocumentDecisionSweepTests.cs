using Elsa.Common.Services;
using Elsa.KeyValues.Contracts;
using Elsa.KeyValues.Entities;
using Elsa.KeyValues.Stores;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.ElsaServer.Handlers;

namespace Tamma.Activities.Tests.Documents;

/// <summary>
/// Review of #758 round 4: the sweep delivers a saved answer only when exactly one gate with that name
/// is stored. With none, the gate is not stored yet (or was answered); with two, it can't tell which
/// gate the answer is for. In both cases it queues nothing and keeps the answer.
/// </summary>
[TestFixture]
public class EarlyDocumentDecisionSweepTests
{
    private const string Gate = "document-decision-t-s";

    private static readonly Dictionary<string, string> Answer = new()
    {
        ["DecisionJson"] = "{\"kind\":\"accept\"}", ["Feedback"] = "", ["DeciderId"] = "someone", ["Channel"] = "orchestrator",
    };

    private Mock<IBookmarkStore> _bookmarks = null!;
    private Mock<IBookmarkQueue> _queue = null!;
    private ServiceProvider _services = null!;
    private EarlyDocumentDecisions _early = null!;

    [SetUp]
    public async Task SetUp()
    {
        var store = new MemoryKeyValueStore(new MemoryStore<SerializedKeyValuePair>());
        _bookmarks = new Mock<IBookmarkStore>();
        _queue = new Mock<IBookmarkQueue>();
        _services = new ServiceCollection()
            .AddSingleton<IKeyValueStore>(store)
            .AddSingleton(_bookmarks.Object)
            .AddSingleton(_queue.Object)
            .BuildServiceProvider();

        _early = new EarlyDocumentDecisions(store);
        await _early.ExpectAsync(Gate, 0, CancellationToken.None);
        await using (await _early.LockAsync(Gate, CancellationToken.None))
            (await _early.SaveFirstAnswerAsync(Gate, Answer, CancellationToken.None))
                .Should().Be(EarlyDocumentDecisions.AnswerCheck.First);
    }

    [TearDown]
    public async Task TearDown() => await _services.DisposeAsync();

    private void Stored(params string[] ids)
        => _bookmarks.Setup(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.Name == Gate), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ids.Select(id => new StoredBookmark
            {
                Id = id, Name = Gate, WorkflowInstanceId = "wf-" + id, CreatedAt = DateTimeOffset.UtcNow,
            }).ToList());

    [Test]
    public async Task WithNoGateStored_NothingIsQueued_AndTheAnswerIsKept()
    {
        Stored();

        (await EarlyDocumentDecisionSweep.SweepOnceAsync(_services, CancellationToken.None)).Should().Be(0);

        _queue.Verify(q => q.EnqueueAsync(It.IsAny<NewBookmarkQueueItem>(), It.IsAny<CancellationToken>()), Times.Never);
        (await _early.FindAnswerAsync(Gate, CancellationToken.None)).Should().NotBeNull("the handler delivers it once the gate is stored");
    }

    [Test]
    public async Task WithTwoGatesOfTheSameName_NothingIsQueued_AndTheAnswerIsKept()
    {
        Stored("b1", "b2");

        (await EarlyDocumentDecisionSweep.SweepOnceAsync(_services, CancellationToken.None)).Should().Be(0);

        _queue.Verify(q => q.EnqueueAsync(It.IsAny<NewBookmarkQueueItem>(), It.IsAny<CancellationToken>()), Times.Never);
        (await _early.FindAnswerAsync(Gate, CancellationToken.None)).Should().NotBeNull();
    }

    [Test]
    public async Task WithOneGateStored_TheAnswerIsQueuedForIt()
    {
        Stored("b1");

        (await EarlyDocumentDecisionSweep.SweepOnceAsync(_services, CancellationToken.None)).Should().Be(1);

        _queue.Verify(q => q.EnqueueAsync(It.Is<NewBookmarkQueueItem>(i => i.BookmarkId == "b1"), It.IsAny<CancellationToken>()), Times.Once);
    }
}
