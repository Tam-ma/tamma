using System.Text.Json;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.Core;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Resume;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Review of #758 round 2 (finding 2). A run that crashes while waiting on a revision's decision is
/// rebuilt from the event stream. The events tag the zero-based revision round; the rebuilt state must
/// carry the same round, because the acceptance request's message id is derived from it and the outbox
/// stores a message id once. Before the fix the round was read as a one-based revision and one was
/// subtracted again, so round 1 came back as round 0, re-used the first request's id, and the revised
/// request was dropped as a duplicate.
/// </summary>
[TestFixture]
public class LifecycleReEntryRoundTests
{
    private static readonly Guid Tenant = Guid.Parse("7e7e7e7e-0000-4000-8000-000000000002");
    private const string IssueId = "acme/shop#9";
    private const string Type = "prose";

    [TestCase(1)]
    [TestCase(2)]
    public async Task AReEntryDuringARevisionRound_KeepsThatRound_AndSoItsOwnRequest(int round)
    {
        var state = NewState();
        var existing = Draft(state);
        var session = UuidV7.NewGuid();
        var service = new LifecycleReEntryService(
            Mock.Of<IDocumentInstanceRepository>(r =>
                r.GetLatestAcceptedAsync(Tenant, IssueId, It.IsAny<CancellationToken>())
                == Task.FromResult<IReadOnlyList<DocumentInstance>>(Array.Empty<DocumentInstance>())),
            Events(existing.Id, session, round),
            Mock.Of<ITenantContext>());

        var position = await service.ReconstructAsync(Tenant, IssueId, Type, CancellationToken.None);
        var rebuilt = DocumentLifecycleHelper.ApplyReEntry(state, position, existing);

        position.ResumeAt.Should().Be(LifecycleResumeStage.Accept);
        rebuilt.Round.Should().Be(round, "the events say the waiting draft is from this revision round");
        EngineChannelPublisher.AcceptanceRequestMessageId(Tenant, session, rebuilt.Round)
            .Should().NotBe(EngineChannelPublisher.AcceptanceRequestMessageId(Tenant, session, 0),
                "each round's request has its own message id, so the outbox does not drop it as a repeat");
    }

    [Test]
    public async Task AReEntryInTheFirstRound_StaysInTheFirstRound()
    {
        var state = NewState();
        var existing = Draft(state);
        var service = new LifecycleReEntryService(
            Mock.Of<IDocumentInstanceRepository>(r =>
                r.GetLatestAcceptedAsync(Tenant, IssueId, It.IsAny<CancellationToken>())
                == Task.FromResult<IReadOnlyList<DocumentInstance>>(Array.Empty<DocumentInstance>())),
            Events(existing.Id, UuidV7.NewGuid(), 0),
            Mock.Of<ITenantContext>());

        var position = await service.ReconstructAsync(Tenant, IssueId, Type, CancellationToken.None);

        DocumentLifecycleHelper.ApplyReEntry(state, position, existing).Round.Should().Be(0);
    }

    private static IEventRepository Events(Guid documentId, Guid session, int round)
    {
        var sequence = 0L;
        DomainEvent Row(string type, object tags) => new()
        {
            Id = UuidV7.NewGuid(),
            Type = type,
            TenantId = Tenant,
            Tags = JsonSerializer.Serialize(tags),
            CreatedAt = DateTime.UtcNow,
            SequenceNumber = ++sequence,
        };

        var document = new List<DomainEvent>();
        for (var r = 0; r <= round; r++)
        {
            var tags = new { issueId = IssueId, documentId = documentId.ToString(), documentType = Type, round = r };
            if (r > 0) document.Add(Row("DOCUMENT.REVISION_STARTED", tags));
            document.Add(Row("DOCUMENT.PRODUCED.SUCCESS", tags));
            document.Add(Row("DOCUMENT.VALIDATED.SUCCESS", tags));
            document.Add(Row("DOCUMENT.REVIEWED", tags));
        }
        var approval = new List<DomainEvent>
        {
            // As WaitForDocumentDecisionActivity tags it: the document and its type, no round.
            Row("APPROVAL.REQUESTED", new
            {
                issueId = IssueId, sessionId = session.ToString(), documentId = documentId.ToString(), documentType = Type,
            }),
        };

        var events = new Mock<IEventRepository>();
        events.Setup(e => e.QueryEventsAsync(Tenant, It.IsAny<string?>(), true, null, null, null, null, null,
                It.IsAny<int>(), It.IsAny<bool>()))
            .Returns((Guid _, string? type, bool _, string? _, string? _, DateTimeOffset? _, DateTimeOffset? _,
                    long? _, int _, bool _) =>
                Task.FromResult<(IReadOnlyList<DomainEvent>, int?)>(
                    (type == "APPROVAL." ? approval : document, null)));
        return events.Object;
    }

    private static DocumentLifecycleHelper.LifecycleState NewState()
    {
        var resolved = DocumentLifecycleHelper.ResolveRules(null, Type, DateTimeOffset.UtcNow);
        return DocumentLifecycleHelper.Init(
            "devops", "write-postmortem", "{}", Type, IssueId, IssueId, UuidV7.NewGuid(), "revisionFeedback", null, resolved);
    }

    private static DocumentEnvelope Draft(DocumentLifecycleHelper.LifecycleState state)
    {
        using var doc = JsonDocument.Parse("""{"kind":"adr","audience":"engineering","title":"ADR-001","body":"## Decision\nwords"}""");
        return DocumentLifecycleHelper.MintDraft(
            state, doc.RootElement.Clone(), DocumentProducer.Create("devops", "write-postmortem", "document-lifecycle"),
            null, DateTimeOffset.UtcNow);
    }
}
