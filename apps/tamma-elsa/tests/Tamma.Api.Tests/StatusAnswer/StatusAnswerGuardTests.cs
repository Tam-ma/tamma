using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Core.StatusAnswer;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.Platforms.Abstractions;
using Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Tests.StatusAnswer;

/// <summary>
/// Story D15-26 — the guards around status-answer's reads and writes: a failed read is never
/// "checked", a workflow id from outside the tenant is never inspected, and a stale PR body is
/// edited only for a person who could edit that repository.
/// </summary>
[TestFixture]
public sealed class StatusAnswerGuardTests
{
    private static readonly Guid TenantId = Guid.NewGuid();
    private static readonly Guid UserId = Guid.NewGuid();

    private static StatusAnswerRequest Request(string question) =>
        new(TenantId, UserId, Guid.NewGuid(), question);

    private static Mock<IEventRepository> Events(int ownedWorkflowEvents = 0, string? ownedWorkflowId = null)
    {
        var events = new Mock<IEventRepository>();
        events.Setup(e => e.QueryEventsAsync(
                It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<bool>(), It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync((Guid _, string? type, bool _, string? correlationId, string? _, DateTimeOffset? _,
                DateTimeOffset? _, long? _, int _, bool _) =>
            {
                IReadOnlyList<DomainEvent> rows = type is null && correlationId == ownedWorkflowId && ownedWorkflowId is not null
                    ? Enumerable.Range(0, ownedWorkflowEvents)
                        .Select(_ => new DomainEvent { Id = Guid.NewGuid(), Type = "WORKFLOW.STARTED", TenantId = TenantId, Tags = "{}", Data = "{}" })
                        .ToList()
                    : Array.Empty<DomainEvent>();
                return (rows, (int?)null);
            });
        events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent>());
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>())).ReturnsAsync((DomainEvent e) => e);
        return events;
    }

    private static LiveStatusAnswerSourceGatherer Gatherer(
        Mock<IEventRepository> events, Mock<IElsaWorkflowService> elsa, Mock<IPlatformResolver> platforms) =>
        new(events.Object, elsa.Object, new Mock<IDocumentInstanceRepository>().Object, platforms.Object,
            NullLogger<LiveStatusAnswerSourceGatherer>.Instance);

    [Test]
    public async Task A_source_whose_read_fails_is_not_counted_as_checked()
    {
        var platforms = new Mock<IPlatformResolver>();
        platforms.Setup(p => p.ResolveForTenantAsync(TenantId, It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("forge down"));
        var gatherer = Gatherer(Events(), new Mock<IElsaWorkflowService>(), platforms);
        var question = "Is acme/shop PR #42 merged?";

        var (_, checkedKinds) = await gatherer.GatherAsync(
            Guid.NewGuid(), Request(question), StatusAnswerFlowSelector.Classify(question), null, attempt: 1);

        checkedKinds.Should().Contain(StatusSourceKind.EventStore);
        checkedKinds.Should().NotContain(StatusSourceKind.PullRequest,
            "the forge could not be read, so the answer must not say 'not found in PRs'");
    }

    [Test]
    public async Task A_workflow_id_the_tenant_has_no_events_for_is_never_inspected()
    {
        var elsa = new Mock<IElsaWorkflowService>();
        var gatherer = Gatherer(Events(), elsa, new Mock<IPlatformResolver>());
        var question = "Why did the run wf-othertenant stop?";

        await gatherer.GatherAsync(
            Guid.NewGuid(), Request(question), StatusAnswerFlowSelector.Classify(question), null, attempt: 1);

        elsa.Verify(e => e.GetWorkflowStatusAsync("wf-othertenant"), Times.Never);
    }

    [Test]
    public async Task A_workflow_id_the_tenant_owns_is_inspected()
    {
        var elsa = new Mock<IElsaWorkflowService>();
        elsa.Setup(e => e.GetWorkflowStatusAsync("wf-mine"))
            .ReturnsAsync(new WorkflowStatus { InstanceId = "wf-mine", WorkflowName = "single-issue-cycle", Status = "Suspended" });
        var gatherer = Gatherer(Events(ownedWorkflowEvents: 1, ownedWorkflowId: "wf-mine"), elsa, new Mock<IPlatformResolver>());
        var question = "Why did the run wf-mine stop?";

        var (sources, _) = await gatherer.GatherAsync(
            Guid.NewGuid(), Request(question), StatusAnswerFlowSelector.Classify(question), null, attempt: 1);

        sources.Should().Contain(s => s.SourceId == "workflow:wf-mine" && s.State == "suspended"
            && s.Link.StartsWith("https://", StringComparison.Ordinal));
    }

    [Test]
    public async Task Another_members_events_and_untagged_events_are_never_read()
    {
        var other = Guid.NewGuid();
        DomainEvent Evt(string tags) => new()
        {
            Id = Guid.NewGuid(), Type = "ORCHESTRATOR.DECISION.MADE", TenantId = TenantId,
            Tags = tags, Data = "{\"reasoningSummary\":\"private reply\"}", CreatedAt = DateTime.UtcNow,
        };
        var mine = Evt($"{{\"userId\":\"{UserId:D}\"}}");
        var theirs = Evt($"{{\"userId\":\"{other:D}\",\"repository\":\"acme/shop\"}}");
        var untagged = Evt("{}");

        var events = Events();
        events.Setup(e => e.QueryEventsAsync(
                It.IsAny<Guid>(), "ORCHESTRATOR.", true, It.IsAny<string?>(), It.IsAny<string?>(),
                It.IsAny<DateTimeOffset?>(), It.IsAny<DateTimeOffset?>(), It.IsAny<long?>(), It.IsAny<int>(), It.IsAny<bool>()))
            .ReturnsAsync(((IReadOnlyList<DomainEvent>)new[] { mine, theirs, untagged }, (int?)null));
        var gatherer = Gatherer(events, new Mock<IElsaWorkflowService>(), new Mock<IPlatformResolver>());
        var question = "what's the status?";

        var (sources, _) = await gatherer.GatherAsync(
            Guid.NewGuid(), Request(question), StatusAnswerFlowSelector.Classify(question), null, attempt: 1);

        sources.Select(s => s.SourceId).Should().Contain($"event:{mine.Id:D}")
            .And.NotContain($"event:{theirs.Id:D}")
            .And.NotContain($"event:{untagged.Id:D}");
    }

    [TestCase("view", false)]
    [TestCase(null, false)]
    [TestCase("contribute", true)]
    public async Task A_stale_PR_body_is_edited_only_for_a_person_who_can_change_the_repository(string? level, bool edits)
    {
        var git = new Mock<IGitPlatformClient>();
        git.Setup(c => c.GetPullRequestAsync("acme", "shop", "42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<PullRequest>.FromOk(Pr("Status: awaiting approval")));
        git.Setup(c => c.UpdatePullRequestAsync(It.IsAny<UpdatePullRequestRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<PullRequest>.FromOk(Pr("updated")));
        var driver = new Mock<IGitPlatformDriver>();
        driver.SetupGet(d => d.Client).Returns(git.Object);
        var platforms = new Mock<IPlatformResolver>();
        platforms.Setup(p => p.ResolveForTenantAsync(TenantId, It.IsAny<CancellationToken>())).ReturnsAsync(driver.Object);
        var access = new Mock<IRepoAccessEvaluator>();
        access.Setup(a => a.GetEffectiveAccessLevelAsync(UserId, TenantId, null, "acme/shop", It.IsAny<CancellationToken>()))
            .ReturnsAsync(level);
        var fixer = new StatusAnswerStaleFixer(Events().Object, NullLogger<StatusAnswerStaleFixer>.Instance,
            platforms.Object, access.Object);

        var fixes = await fixer.FixStaleAsync(Guid.NewGuid(), Request("is PR 42 done?"), new[]
        {
            new StaleArtifact("pr-body:acme/shop#42", "pr-body", "PR #42 body", "https://github.com/acme/shop/pull/42",
                "awaiting_approval", "decision:1", "https://lawh.tamma.dev/d/1", "decided", "update-pr-body",
                Repository: "acme/shop", PullRequestNumber: 42),
        });

        fixes.Should().ContainSingle().Which.ActionTaken.Should().Be(edits ? "updated_pr_body" : "flagged_followup");
        git.Verify(c => c.UpdatePullRequestAsync(It.IsAny<UpdatePullRequestRequest>(), It.IsAny<CancellationToken>()),
            edits ? Times.Once() : Times.Never());
    }

    private static PullRequest Pr(string body) => new(
        Number: "42", Title: "Plans", Body: body, SourceBranch: "feat", TargetBranch: "main",
        State: PullRequestState.Open, IsDraft: false, HtmlUrl: "https://github.com/acme/shop/pull/42",
        AuthorLogin: "dev", CreatedAt: DateTimeOffset.UtcNow, UpdatedAt: DateTimeOffset.UtcNow);
}
