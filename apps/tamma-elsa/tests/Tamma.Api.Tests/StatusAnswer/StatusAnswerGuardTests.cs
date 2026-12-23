using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Api.Services.Tasks;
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

    private static Mock<IEventRepository> Events(int ownedWorkflowEvents = 0, string? ownedWorkflowId = null, string? ownedTags = null)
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
                        .Select(_ => new DomainEvent { Id = Guid.NewGuid(), Type = "WORKFLOW.STARTED", TenantId = TenantId, Tags = ownedTags ?? $"{{\"userId\":\"{UserId:D}\"}}", Data = "{}" })
                        .ToList()
                    : Array.Empty<DomainEvent>();
                return (rows, (int?)null);
            });
        events.Setup(e => e.ListByRunsAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyCollection<string>>(), It.IsAny<string[]>(), It.IsAny<CancellationToken>())).CallBase();
        events.Setup(e => e.ListByTagAsync(It.IsAny<Guid>(), "CHAT.WORKFLOW.INITIATED", "workflowInstanceId", It.IsAny<string>()))
            .ReturnsAsync((Guid _, string type, string _, string run) => ownedWorkflowEvents > 0 && run == ownedWorkflowId
                ? [Evt(type, ownedTags ?? $"{{\"userId\":\"{UserId:D}\"}}")] : []);
        Recent(events);
        events.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>()))
            .ReturnsAsync(new List<DomainEvent>());
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>())).ReturnsAsync((DomainEvent e) => e);
        return events;
    }

    private static void Recent(Mock<IEventRepository> events, params DomainEvent[] rows) =>
        events.Setup(e => e.QueryRecentExcludingTypePrefixesAsync(It.IsAny<Guid>(), It.IsAny<IReadOnlyList<string>>(), It.IsAny<int>()))
            .ReturnsAsync(rows);

    private static DomainEvent Evt(string type, string tags, string data = "{}", long sequence = 0) => new()
    {
        Id = Guid.NewGuid(), Type = type, TenantId = TenantId, Tags = tags, Data = data, SequenceNumber = sequence,
        CreatedAt = DateTime.UtcNow.AddMinutes(sequence),
    };

    private static LiveStatusAnswerSourceGatherer Gatherer(
        Mock<IEventRepository> events, Mock<IElsaWorkflowService> elsa, Mock<IPlatformResolver> platforms, IRepoAccessEvaluator? access = null,
        ITaskAudienceResolver? audience = null) =>
        new(events.Object, elsa.Object, new Mock<IDocumentInstanceRepository>().Object, platforms.Object,
            NullLogger<LiveStatusAnswerSourceGatherer>.Instance, repoAccess: access, audience: audience);

    private static Mock<IRepoAccessEvaluator> CanRead(string repo)
    {
        var access = new Mock<IRepoAccessEvaluator>();
        access.Setup(a => a.GetEffectiveAccessLevelAsync(UserId, TenantId, null, repo, It.IsAny<CancellationToken>())).ReturnsAsync("view");
        return access;
    }

    private static Task<(IReadOnlyList<StatusSourceRecord> Sources, IReadOnlyList<StatusSourceKind> Checked)> Gather(
        LiveStatusAnswerSourceGatherer gatherer, string question) =>
        gatherer.GatherAsync(Guid.NewGuid(), Request(question), StatusAnswerFlowSelector.Classify(question), null, attempt: 1);

    [Test]
    public async Task Events_of_one_run_are_one_subject_and_the_repository_access_is_asked_once()
    {
        const string Tags = "{\"repository\":\"acme/shop\",\"correlationId\":\"r1\"}";
        var events = Events();
        Recent(events,
            Evt("AGENT.RUN.SUCCESS", Tags, sequence: 2),
            Evt("AGENT.RUN.STARTED", Tags, "{\"issueId\":\"D15\"}", sequence: 1),
            Evt("WORKFLOW.FAILED", "{\"repository\":\"acme/shop\",\"correlationId\":\"r2\"}", sequence: 3));
        var access = CanRead("acme/shop");

        var (sources, _) = await Gather(Gatherer(events, new Mock<IElsaWorkflowService>(), new Mock<IPlatformResolver>(), access.Object), "Is D15 done?");

        sources.Should().HaveCount(2).And.OnlyContain(s => s.SubjectKey == "workflow:acme/shop:r1", "the other run does not name D15");
        StatusAnswerReconciler.Reconcile(sources, new[] { StatusSourceKind.EventStore }).Facts.Single().Section.Should().Be("done");
        access.Verify(a => a.GetEffectiveAccessLevelAsync(UserId, TenantId, null, "acme/shop", It.IsAny<CancellationToken>()), Times.Once);
    }

    [TestCase("acme/shop", true)]
    [TestCase("acme/unregistered", true)]
    [TestCase("acme/vault", false)]
    public async Task A_persons_own_event_is_a_source_unless_it_names_a_registered_repository_they_may_not_read(string repository, bool shown)
    {
        var events = Events();
        Recent(events, Evt("AGENT.RUN.SUCCESS", $"{{\"userId\":\"{UserId:D}\",\"repository\":\"{repository}\",\"correlationId\":\"r1\"}}", sequence: 1));
        var access = CanRead("acme/shop");
        access.Setup(a => a.GetReadScopeAsync(UserId, TenantId, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new RepositoryReadScope("member", false, ["acme/vault"]));

        var (sources, _) = await Gather(Gatherer(events, new Mock<IElsaWorkflowService>(), new Mock<IPlatformResolver>(), access.Object), "What happened lately?");

        sources.Should().HaveCount(shown ? 1 : 0);
    }

    private static ITaskAudienceResolver Audience(params Guid[] admins)
    {
        var audience = new Mock<ITaskAudienceResolver>();
        audience.Setup(a => a.EligibleAudienceAsync(It.IsAny<TaskRef>(), It.IsAny<string>()))
            .ReturnsAsync(admins.Select(id => new AudienceMember(id, "admin")).ToList());
        return audience.Object;
    }

    [Test]
    public async Task An_agents_question_is_shown_only_to_people_who_may_answer_it_and_only_while_its_run_goes_on()
    {
        var events = Events();
        Recent(events, Evt("AGENT_RUN.QUESTION.ASKED", "{\"repository\":\"acme/shop\",\"correlationId\":\"s1\"}",
            "{\"question\":\"Which database?\",\"workflowInstanceId\":\"i1\"}", sequence: 1));
        var elsa = new Mock<IElsaWorkflowService>();
        elsa.Setup(e => e.GetWorkflowStatusAsync("i1")).ReturnsAsync(new WorkflowStatus { InstanceId = "i1", Status = "Running", SubStatus = "Suspended" });
        async Task<int> ShownAsync(params Guid[] admins) => (await Gather(
            Gatherer(events, elsa, new Mock<IPlatformResolver>(), CanRead("acme/shop").Object, Audience(admins)), "What's waiting on me?")).Sources.Count;

        (await ShownAsync(Guid.NewGuid())).Should().Be(0, "the question is for admins and owners");
        (await ShownAsync(UserId)).Should().Be(1);
        elsa.Setup(e => e.GetWorkflowStatusAsync("i1")).ReturnsAsync(new WorkflowStatus { InstanceId = "i1", Status = "Finished", SubStatus = "Cancelled" });
        (await ShownAsync(UserId)).Should().Be(0, "a cancelled run waits for nobody");
    }

    [TestCase("Running", "Suspended", "waiting")]
    [TestCase("Finished", "Cancelled", "other")]
    [TestCase("Finished", "Finished", "done")]
    [TestCase("Running", "Executing", "next")]
    public async Task A_runs_finer_state_decides_where_it_is_listed(string status, string subStatus, string section)
    {
        var elsa = new Mock<IElsaWorkflowService>();
        elsa.Setup(e => e.GetWorkflowStatusAsync("wf-mine")).ReturnsAsync(new WorkflowStatus { InstanceId = "wf-mine", Status = status, SubStatus = subStatus });

        var (sources, _) = await Gather(Gatherer(Events(1, "wf-mine"), elsa, new Mock<IPlatformResolver>(), CanRead("acme/shop").Object), "Why did the run wf-mine stop?");

        StatusAnswerReconciler.ClassifySection(sources.Single(s => s.SourceId == "workflow:wf-mine")).Should().Be(section);
    }

    [Test]
    public async Task A_run_in_a_repository_the_person_cannot_read_is_never_inspected()
    {
        var elsa = new Mock<IElsaWorkflowService>();
        var events = Events(1, "wf-theirs", "{\"repository\":\"acme/secret\"}");

        await Gather(Gatherer(events, elsa, new Mock<IPlatformResolver>(), CanRead("acme/shop").Object), "Why did the run wf-theirs stop?");

        elsa.Verify(e => e.GetWorkflowStatusAsync(It.IsAny<string>()), Times.Never);
    }

    [Test]
    public async Task The_same_issue_number_in_another_repository_never_answers()
    {
        var events = Events();
        Recent(events,
            Evt("ISSUE.TRIAGE.REQUESTED", "{\"repository\":\"acme/shop\",\"issueNumber\":\"12\"}", sequence: 1),
            Evt("ISSUE.TRIAGE.COMPLETED", "{\"repository\":\"acme/billing\",\"issueNumber\":\"12\"}", sequence: 2));
        var access = CanRead("acme/shop");
        access.Setup(a => a.GetEffectiveAccessLevelAsync(UserId, TenantId, null, "acme/billing", It.IsAny<CancellationToken>())).ReturnsAsync("view");

        var (sources, _) = await Gather(Gatherer(events, new Mock<IElsaWorkflowService>(), new Mock<IPlatformResolver>(), access.Object), "Is acme/shop#12 done?");

        sources.Should().ContainSingle().Which.Repository.Should().Be("acme/shop");
    }

    [Test]
    public async Task A_PR_body_corrected_since_it_was_read_is_left_alone()
    {
        var git = new Mock<IGitPlatformClient>();
        git.Setup(c => c.GetPullRequestAsync("acme", "shop", "42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<PullRequest>.FromOk(Pr("Approved and merged.")));
        var driver = new Mock<IGitPlatformDriver>();
        driver.SetupGet(d => d.Client).Returns(git.Object);
        var platforms = new Mock<IPlatformResolver>();
        platforms.Setup(p => p.ResolveForTenantAsync(TenantId, It.IsAny<CancellationToken>())).ReturnsAsync(driver.Object);
        var access = new Mock<IRepoAccessEvaluator>();
        access.Setup(a => a.GetEffectiveAccessLevelAsync(UserId, TenantId, null, "acme/shop", It.IsAny<CancellationToken>())).ReturnsAsync("contribute");

        var fixes = await new StatusAnswerStaleFixer(NullLogger<StatusAnswerStaleFixer>.Instance, platforms.Object, access.Object)
            .FixStaleAsync(Guid.NewGuid(), Request("is PR 42 done?"), new[]
            {
                new StaleArtifact("pr-body:acme/shop#42", "pr-body", "PR #42 body", "https://github.com/acme/shop/pull/42",
                    "awaiting_approval", "decision:1", "https://lawh.tamma.dev/d/1", "decided", "update-pr-body",
                    Repository: "acme/shop", PullRequestNumber: 42),
            });

        fixes.Single().ActionTaken.Should().Be("already_corrected");
        git.Verify(c => c.UpdatePullRequestAsync(It.IsAny<UpdatePullRequestRequest>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task An_agents_question_that_was_answered_is_not_waiting()
    {
        const string Tags = "{\"repository\":\"acme/shop\",\"correlationId\":\"s1\"}";
        var events = Events();
        Recent(events);
        var asked = Evt("AGENT_RUN.QUESTION.ASKED", Tags, "{\"question\":\"Which database?\"}", sequence: 1);
        var answered = Evt("AGENT_RUN.QUESTION.ANSWERED", Tags, sequence: 2);
        events.Setup(e => e.QueryAsync(TenantId, "AGENT_RUN.QUESTION.ASKED", null, It.IsAny<int>())).ReturnsAsync(new List<DomainEvent> { asked });
        var gatherer = Gatherer(events, new Mock<IElsaWorkflowService>(), new Mock<IPlatformResolver>(), CanRead("acme/shop").Object, Audience(UserId));

        async Task<string> SectionAsync() => StatusAnswerReconciler.Reconcile(
            (await Gather(gatherer, "What's waiting on me?")).Sources, new[] { StatusSourceKind.WorkflowRun }).Facts.Single().Section;

        (await SectionAsync()).Should().Be("waiting");
        events.Setup(e => e.QueryAsync(TenantId, "AGENT_RUN.QUESTION.ANSWERED", null, It.IsAny<int>())).ReturnsAsync(new List<DomainEvent> { answered });
        (await SectionAsync()).Should().Be("done");
    }

    [Test]
    public async Task Earlier_status_replies_are_not_status()
    {
        var events = Events();
        Recent(events, Evt("ORCHESTRATOR.DECISION.MADE", $"{{\"userId\":\"{UserId:D}\",\"kind\":\"chat\"}}", "{\"routing\":\"status-answer\"}"));

        (await Gather(Gatherer(events, new Mock<IElsaWorkflowService>(), new Mock<IPlatformResolver>()), "What's the status?"))
            .Sources.Should().BeEmpty();
    }

    [Test]
    public async Task A_named_number_is_read_from_the_forge_and_one_that_is_no_PR_still_counts_as_read()
    {
        var git = new Mock<IGitPlatformClient>();
        git.Setup(c => c.GetPullRequestAsync("acme", "shop", "42", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<PullRequest>.FromOk(Pr("body")));
        git.Setup(c => c.GetPullRequestAsync("acme", "shop", "43", It.IsAny<CancellationToken>()))
            .ReturnsAsync(PlatformResult<PullRequest>.FromError(new PlatformError.NotFound()));
        var driver = new Mock<IGitPlatformDriver>();
        driver.SetupGet(d => d.Client).Returns(git.Object);
        var platforms = new Mock<IPlatformResolver>();
        platforms.Setup(p => p.ResolveForTenantAsync(TenantId, It.IsAny<CancellationToken>())).ReturnsAsync(driver.Object);
        var gatherer = Gatherer(Events(), new Mock<IElsaWorkflowService>(), platforms, CanRead("acme/shop").Object);

        var (sources, _) = await Gather(gatherer, "Has acme/shop#42 been merged?");
        sources.Should().ContainSingle(s => s.SourceId == "pr:acme/shop#42" && s.State == "open");

        var (none, checkedKinds) = await Gather(gatherer, "Has acme/shop#43 been merged?");
        none.Should().BeEmpty();
        checkedKinds.Should().Contain(StatusSourceKind.PullRequest);
    }

    [TestCase("WORKFLOW.FAILED", "failed")]
    [TestCase("WORKFLOW.RETRY_EXCEEDED", "failed")]
    [TestCase("AGENT_RUN.WAIT_SUSPENDED", "waiting")]
    [TestCase("AGENT_RUN.QUESTION.ASKED", "waiting")]
    [TestCase("APPROVAL.PROVIDED", "decided")]
    [TestCase("AGENT.RUN.SUCCESS", "completed")]
    [TestCase("AUTH.LOGIN.SUCCESS", "succeeded")]
    [TestCase("WORKFLOW.STEP_COMPLETED", "running")]
    [TestCase("WORKFLOW.CANCELLED", "cancelled")]
    [TestCase("CI.HEALTH.DIAGNOSED", "recorded")]
    public void The_last_part_of_an_events_type_says_its_state(string type, string state) =>
        LiveStatusAnswerSourceGatherer.StateOfType(type).Should().Be(state);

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
        var gatherer = Gatherer(Events(ownedWorkflowEvents: 1, ownedWorkflowId: "wf-mine"), elsa, new Mock<IPlatformResolver>(), CanRead("acme/shop").Object);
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
        static DomainEvent Made(string tags) => Evt("ORCHESTRATOR.DECISION.MADE", tags, "{\"reasoningSummary\":\"private reply\"}");
        var mine = Made($"{{\"userId\":\"{UserId:D}\"}}");
        var theirs = Made($"{{\"userId\":\"{other:D}\",\"repository\":\"acme/shop\"}}");
        var untagged = Made("{}");

        var events = Events();
        Recent(events, mine, theirs, untagged);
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
        var fixer = new StatusAnswerStaleFixer(NullLogger<StatusAnswerStaleFixer>.Instance,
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
