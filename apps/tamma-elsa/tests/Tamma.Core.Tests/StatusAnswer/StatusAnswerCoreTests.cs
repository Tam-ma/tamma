using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.StatusAnswer;

namespace Tamma.Core.Tests.StatusAnswer;

[TestFixture]
public sealed class StatusAnswerCoreTests
{
    // ── Flow-selection rule ────────────────────────────────────────────────

    [TestCase("is D15 done?")]
    [TestCase("Is PR #42 merged?")]
    [TestCase("what's waiting on me?")]
    [TestCase("What is waiting for my approval?")]
    [TestCase("did we decide split-team?")]
    [TestCase("Did we decide Y?")]
    [TestCase("why did the run stop?")]
    [TestCase("Why did workflow wf-99 fail?")]
    [TestCase("what's the status of acme/shop#12?")]
    [TestCase("status?")]
    [TestCase("who are we waiting on?")]
    [TestCase("what comes next?")]
    [TestCase("where are we on epic D15?")]
    [TestCase("was the ADR approved?")]
    [TestCase("Give me a status update on TAM-42")]
    [TestCase("Has acme/shop#12 been merged")]
    public void FlowSelector_RoutesAllStatusShapedQuestions_ToStatusAnswer(string question)
    {
        StatusAnswerFlowSelector.IsStatusQuestion(question)
            .Should().BeTrue($"'{question}' is status-shaped and must route to status-answer");
    }

    [TestCase("hi")]
    [TestCase("Can you check whether PR #42 is merged?")]
    [TestCase("Is this function ready?")]
    [TestCase("hello")]
    [TestCase("Are you there?")]
    [TestCase("Summarize acme/secret-repo")]
    [TestCase("Implement issue #12")]
    [TestCase("Refactor UserService to use DI")]
    [TestCase("Start research on caching strategies")]
    [TestCase("Create an ADR for Postgres partitioning")]
    [TestCase("Show me the secret plan.")]
    [TestCase("Postgres; we already run it.")]
    [TestCase("please run the tests")]
    [TestCase("close issue 5")]
    [TestCase("The tests are failing on main, can you fix them?")]
    [TestCase("This PR is ready for review, take a look")]
    [TestCase("Is there a way to make the button green?")]
    [TestCase("Can you close issue 5 now that it is done?")]
    [TestCase("I think the login page is broken and the form is stuck")]
    [TestCase("Add a status update endpoint to the API")]
    [TestCase("Write a status report generator")]
    [TestCase("Run the tests and tell me what's next")]
    [TestCase("")]
    [TestCase("   ")]
    public void FlowSelector_DoesNotRouteNonStatusMessages_ToStatusAnswer(string message)
    {
        StatusAnswerFlowSelector.IsStatusQuestion(message)
            .Should().BeFalse($"'{message}' is not a status-shaped question");
    }

    [Test]
    public void Classify_ExtractsRepositoryPrIssueWorkflowAndLiveSources()
    {
        var c = StatusAnswerFlowSelector.Classify(
            "Is acme/shop PR #42 for TAM-108 done or why did wf-abc123 stop?");

        c.Repository.Should().Be("acme/shop");
        c.PullRequestNumber.Should().Be(42);
        c.IssueId.Should().Be("TAM-108");
        c.WorkflowInstanceId.Should().Be("wf-abc123");
        c.TargetSources.Should().Contain(new[]
        {
            StatusSourceKind.EventStore,
            StatusSourceKind.DecisionBoard,
            StatusSourceKind.WorkflowRun,
            StatusSourceKind.PullRequest,
            StatusSourceKind.TrackerIssue,
            StatusSourceKind.ApprovalHistory,
        });
    }

    // ── Reconcile precedence ───────────────────────────────────────────────

    [Test]
    public void Reconcile_LiveDecisionBoardDecided_BeatsStalePrBodyAwaitingApproval_AndFlagsFixStale()
    {
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;

        var stalePrBody = new StatusSourceRecord(
            SourceId: "pr-body:acme/shop#42",
            Kind: StatusSourceKind.DocOrPrBody,
            Title: "PR #42 body (acme/shop)",
            Link: "https://github.com/acme/shop/pull/42",
            SubjectKey: "decision:plans-approval",
            State: "awaiting_approval",
            Summary: "the plans are waiting on your answers",
            ObservedAt: now.AddMinutes(-5),
            ReadInRunId: runId,
            Repository: "acme/shop",
            PullRequestNumber: 42,
            ArtifactKind: "pr-body");

        var liveDecisionBoard = new StatusSourceRecord(
            SourceId: "decision:lawh-D-1",
            Kind: StatusSourceKind.DecisionBoard,
            Title: "Lawh decision D-1 (plans-approval)",
            Link: "https://lawh.tamma.dev/decisions/D-1",
            SubjectKey: "decision:plans-approval",
            State: "decided",
            Summary: "Owner decided Option A: proceed with implementation",
            ObservedAt: now.AddMinutes(-10), // Even if PR body was touched more recently, live decision wins over PR body!
            ReadInRunId: runId,
            Repository: "acme/shop",
            PullRequestNumber: 42);

        var reconciled = StatusAnswerReconciler.Reconcile(
            new[] { stalePrBody, liveDecisionBoard },
            new[] { StatusSourceKind.DecisionBoard, StatusSourceKind.PullRequest });

        reconciled.Facts.Should().ContainSingle();
        var fact = reconciled.Facts[0];
        fact.WinningSource.SourceId.Should().Be("decision:lawh-D-1");
        fact.WinningSource.State.Should().Be("decided");
        fact.Section.Should().Be("done");

        reconciled.StaleArtifacts.Should().ContainSingle();
        var stale = reconciled.StaleArtifacts[0];
        stale.ArtifactSourceId.Should().Be("pr-body:acme/shop#42");
        stale.ArtifactKind.Should().Be("pr-body");
        stale.AuthoritativeSourceId.Should().Be("decision:lawh-D-1");
        stale.AuthoritativeState.Should().Be("decided");
        stale.RecommendedAction.Should().Be("update-pr-body");
    }

    [Test]
    public void Reconcile_NewestEventWins_OverOlderEventForSameSubject()
    {
        var runId = Guid.NewGuid();
        var t0 = DateTimeOffset.UtcNow.AddMinutes(-20);

        var older = new StatusSourceRecord(
            SourceId: "event:1",
            Kind: StatusSourceKind.EventStore,
            Title: "APPROVAL.REQUESTED",
            Link: "/api/engine/history?eventId=1",
            SubjectKey: "issue:acme/shop#7",
            State: "awaiting_approval",
            Summary: "Waiting on PO approval",
            ObservedAt: t0,
            ReadInRunId: runId,
            SequenceNumber: 101,
            WaitingOn: "product_owner");

        var newer = new StatusSourceRecord(
            SourceId: "event:2",
            Kind: StatusSourceKind.EventStore,
            Title: "APPROVAL.PROVIDED",
            Link: "/api/engine/history?eventId=2",
            SubjectKey: "issue:acme/shop#7",
            State: "decided",
            Summary: "Approved by owner",
            ObservedAt: t0.AddMinutes(5),
            ReadInRunId: runId,
            SequenceNumber: 102);

        var reconciled = StatusAnswerReconciler.Reconcile(
            new[] { older, newer },
            new[] { StatusSourceKind.EventStore });

        reconciled.Facts.Should().ContainSingle();
        reconciled.Facts[0].WinningSource.SourceId.Should().Be("event:2");
        reconciled.Facts[0].WinningSource.State.Should().Be("decided");
        reconciled.Facts[0].Section.Should().Be("done");
    }

    // ── Computed Done Check (deterministic, NOT model-judged) ──────────────

    [Test]
    public void ComputedClaimCheck_Passes_WhenEveryClaimMatchesSourceReadInThisRun()
    {
        var runId = Guid.NewGuid();
        var src = new StatusSourceRecord(
            SourceId: "decision:D-1",
            Kind: StatusSourceKind.DecisionBoard,
            Title: "Decision D-1",
            Link: "https://lawh.tamma.dev/decisions/D-1",
            SubjectKey: "decision:D-1",
            State: "decided",
            Summary: "Option A chosen",
            ObservedAt: DateTimeOffset.UtcNow,
            ReadInRunId: runId);

        var classification = StatusAnswerFlowSelector.Classify("Did we decide D-1?");
        var reconciled = StatusAnswerReconciler.Reconcile(new[] { src }, new[] { StatusSourceKind.DecisionBoard });
        var draft = StatusAnswerFormatter.BuildDraft(runId, classification, reconciled);

        var check = StatusAnswerClaimChecker.Verify(draft, new[] { src }, reconciled);

        check.Passed.Should().BeTrue();
        check.Violations.Should().BeEmpty();
        draft.RenderedReply.Should().Contain("https://lawh.tamma.dev/decisions/D-1");
    }

    [Test]
    public void ComputedClaimCheck_Fails_WhenClaimIsUnsourcedOrFromPriorRun()
    {
        var currentRunId = Guid.NewGuid();
        var priorRunId = Guid.NewGuid();

        var cachedPriorSource = new StatusSourceRecord(
            SourceId: "decision:old",
            Kind: StatusSourceKind.DecisionBoard,
            Title: "Cached decision",
            Link: "https://lawh.tamma.dev/decisions/old",
            SubjectKey: "decision:old",
            State: "awaiting_approval",
            Summary: "from an earlier run",
            ObservedAt: DateTimeOffset.UtcNow.AddHours(-2),
            ReadInRunId: priorRunId);

        var reconciled = StatusAnswerReconciler.Reconcile(
            Array.Empty<StatusSourceRecord>(),
            new[] { StatusSourceKind.EventStore });

        var unsourcedDraft = new StatusAnswerDraft(
            RunId: currentRunId,
            Claims: new[]
            {
                new StatusClaim("waiting", "Plans are waiting on your answers", SourceId: null, SourceLink: null),
                new StatusClaim("waiting", "Cached decision is pending", SourceId: "decision:old", SourceLink: "https://lawh.tamma.dev/decisions/old"),
            },
            RenderedReply: "The plans are waiting on your answers.");

        var check = StatusAnswerClaimChecker.Verify(unsourcedDraft, new[] { cachedPriorSource }, reconciled);

        check.Passed.Should().BeFalse("unsourced and prior-run claims must fail the computed done check");
        check.Violations.Should().HaveCount(2);
        check.SuggestedMissingSources.Should().NotBeEmpty();
    }

    [Test]
    public void ComputedClaimCheck_Passes_ForExplicitNotFoundInCheckedSources_NeverGuesses()
    {
        var runId = Guid.NewGuid();
        var checkedKinds = new[] { StatusSourceKind.EventStore, StatusSourceKind.DecisionBoard };
        var classification = StatusAnswerFlowSelector.Classify("Is feature-xyz done?");
        var reconciled = StatusAnswerReconciler.Reconcile(Array.Empty<StatusSourceRecord>(), checkedKinds);

        var draft = StatusAnswerFormatter.BuildDraft(runId, classification, reconciled);
        var check = StatusAnswerClaimChecker.Verify(draft, Array.Empty<StatusSourceRecord>(), reconciled);

        check.Passed.Should().BeTrue();
        draft.RenderedReply.Should().Contain("not found in event store, decision board");
    }

    // ── Forbidden Actions Policy ───────────────────────────────────────────

    [Test]
    public void Policy_ForbidsAgentAskPerson_AndWriteActionsDuringGather()
    {
        StatusAnswerPolicy.IsForbidden("agent.ask.person").Should().BeTrue();
        StatusAnswerPolicy.IsForbidden("effect:agent.ask.person").Should().BeTrue();
        StatusAnswerPolicy.IsForbidden("workflow.ask_person").Should().BeTrue();

        var askAct = () => StatusAnswerPolicy.EnsureActionAllowed("agent.ask.person", "answer");
        askAct.Should().Throw<InvalidOperationException>().WithMessage("*forbidden*");

        var writeInGatherAct = () => StatusAnswerPolicy.EnsureActionAllowed("forge.pr.merge.default", "gather");
        writeInGatherAct.Should().Throw<InvalidOperationException>().WithMessage("*not permitted*");

        StatusAnswerPolicy.IsAllowedInGather("fs.read").Should().BeTrue();
        StatusAnswerPolicy.IsAllowedInGather("git.read").Should().BeTrue();
        StatusAnswerPolicy.IsAllowedInGather("forge.read").Should().BeTrue();
        StatusAnswerPolicy.IsAllowedInGather("tracker.read").Should().BeTrue();
    }

    [Test]
    public void With_no_source_read_the_answer_says_unknown_and_the_claim_check_fails()
    {
        var classification = StatusAnswerFlowSelector.Classify("is PR #42 done?");
        var reconciliation = StatusAnswerReconciler.Reconcile(
            Array.Empty<StatusSourceRecord>(), Array.Empty<StatusSourceKind>());
        var runId = Guid.NewGuid();

        var draft = StatusAnswerFormatter.BuildDraft(runId, classification, reconciliation);
        var check = StatusAnswerClaimChecker.Verify(draft, Array.Empty<StatusSourceRecord>(), reconciliation);

        draft.RenderedReply.Should().Contain("no live source could be read");
        draft.RenderedReply.Should().NotContain("not found in");
        check.Passed.Should().BeFalse("an answer may only say 'not found in X' for sources it actually read");
    }

    [Test]
    public void An_open_PR_whose_body_says_waiting_for_review_is_not_stale()
    {
        var runId = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        var sources = new[]
        {
            new StatusSourceRecord("pr:acme/shop#7", StatusSourceKind.PullRequest, "PR #7", "https://github.com/acme/shop/pull/7",
                "pr:acme/shop#7", "open", "open", now, runId),
            new StatusSourceRecord("pr-body:acme/shop#7", StatusSourceKind.DocOrPrBody, "PR #7 body", "https://github.com/acme/shop/pull/7",
                "pr:acme/shop#7", "awaiting_approval", "Waiting for review", now.AddDays(-1), runId, ArtifactKind: "pr-body"),
        };

        StatusAnswerReconciler.Reconcile(sources, new[] { StatusSourceKind.PullRequest })
            .StaleArtifacts.Should().BeEmpty();
    }

    [Test]
    public void Every_model_the_workflow_stores_survives_a_JSON_round_trip()
    {
        var options = new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(System.Text.Json.JsonNamingPolicy.CamelCase) },
        };
        var runId = Guid.NewGuid();
        var classification = StatusAnswerFlowSelector.Classify("is acme/shop PR #42 merged?");
        var sources = new[]
        {
            new StatusSourceRecord("pr:acme/shop#42", StatusSourceKind.PullRequest, "PR #42", "https://github.com/acme/shop/pull/42",
                "pr:acme/shop#42", "merged", "merged", DateTimeOffset.UtcNow, runId),
        };
        var reconciliation = StatusAnswerReconciler.Reconcile(sources, new[] { StatusSourceKind.PullRequest });
        var draft = StatusAnswerFormatter.BuildDraft(runId, classification, reconciliation);

        T RoundTrip<T>(T value) => System.Text.Json.JsonSerializer.Deserialize<T>(
            System.Text.Json.JsonSerializer.Serialize(value, options), options)!;

        RoundTrip(classification).Question.Should().Be(classification.Question);
        RoundTrip(reconciliation).Facts.Should().ContainSingle();
        RoundTrip(reconciliation).ReadSourceIds.Should().Equal("pr:acme/shop#42");
        RoundTrip(draft).Claims.Should().NotBeEmpty();
    }
}
