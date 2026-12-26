using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;
using P = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using R = Tamma.ElsaServer.BrainCell.DesktopRequirementsPolicy;
using T = Tamma.Activities.Tests.BrainCell.DesktopDebugPolicyTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// <c>desktop-debug</c> on the real Elsa runtime (in-memory stores, definitions seeded exactly as
/// production does): start, resume through <c>/workflows/active</c> after a restart, cancel, and the
/// hand-off from <c>desktop-requirements</c>.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopDebugBridgeTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";
    private ServiceProvider _provider = null!;

    [SetUp]
    public async Task SetUp()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);

        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public async Task Debug_needs_a_run_context_and_protocol_v2_and_a_saas_cell_refuses_it()
    {
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, null), default))).StatusCode.Should().Be(400);
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(), protocol: "v1"), default))).StatusCode.Should().Be(422);

        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        var saas = new ElsaBrainCellBridgeService(
            sp.GetRequiredService<IWorkflowRuntime>(), sp.GetRequiredService<IBookmarkStore>(),
            sp.GetRequiredService<IWorkflowInstanceStore>(),
            sp.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionStore>(), sp.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>(),
            new BrainCellOptions { Enabled = true, Pool = CellPool.Saas, CellId = "saas-cell-1", Key = new byte[32], PackVersion = "x" },
            new BrainCellInstanceLocks(), NullLogger<ElsaBrainCellBridgeService>.Instance);
        (await saas.StartAsync(Start(P.WorkflowId, Context()), default)).StatusCode.Should().Be(404);
    }

    [Test]
    public async Task Start_runs_intake_and_keeps_the_bug_report_on_the_computer()
    {
        var r = await StartAsync(Context(thread: "thread-1"));
        var step = Execute(r, P.Intake);
        step.Brief.Should().NotContain("private-request");
        r.RunContext!.ThreadId.Should().Be("thread-1");

        var stored = await StoredStateAsync(r.ElsaInstanceId);
        stored.Properties[ElsaBrainCellBridgeService.PropIssueJson].ToString().Should().NotContain("private-request");

        // A receipt with an unknown value is refused before it reaches the workflow.
        var refused = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            StepSeq = 1, StageId = P.Intake,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Debug = new DebugReceipt { Environment = "mars" } },
        }, default));
        refused.StatusCode.Should().Be(400);
        refused.Error.Should().Be("invalid_receipt");
    }

    /// <summary>The Orchestrator hands the question over: the run waits on, and from then on only the person answers, whatever the client can do.</summary>
    [TestCase(true)]
    [TestCase(false)]
    public async Task An_automatic_escalate_keeps_the_wait_open_for_the_person(bool marked)
    {
        var r = await StartAsync(Context(thread: "thread-9"), marked);
        r = await NextAsync(r, P.Intake, T.Intake(P.VerdictReady, P.EnvTargetRuntime));
        r = await NextAsync(r, P.Gather, T.Gathered(P.EvidenceEnough));
        r = await NextAsync(r, P.Reproduce, T.Repro(false));
        r = await NextAsync(r, P.Reproduce, T.Repro(false));
        var asked = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        asked.Options.Single(o => o.Id == P.ChoiceEscalate).Orchestrator.Should().Be(marked);

        async Task<BrainCellResult<InternalCellDirectiveResponse>> Say(string choice, AnsweredBy? by) => await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = asked.WaitId, Choice = choice, AnsweredBy = by,
        }, default));

        var handed = await Say(P.ChoiceEscalate, AnsweredBy.Auto);
        handed.Ok.Should().BeTrue(handed.Error);
        r = handed.Value!;
        var open = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        (open.WaitId, open.ReasonCode, open.Question).Should().Be((asked.WaitId, asked.ReasonCode, asked.Question));
        open.Options.Should().NotContain(o => o.Orchestrator);

        foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
        foreach (var choice in new[] { P.ChoiceEscalate, P.ChoiceNoRepro })
            (await Say(choice, by)).Error.Should().Be("approval_requires_user");
        var answered = await Say(P.ChoiceNoRepro, AnsweredBy.User);
        answered.Ok.Should().BeTrue(answered.Error);
        Execute(answered.Value!, P.Hypothesize);
    }

    [Test]
    public async Task A_run_resumes_through_active_after_a_restart_and_completes_with_the_root_cause_fix_and_regression_test()
    {
        var r = await StartAsync(Context(thread: "thread-9"));
        r = await NextAsync(r, P.Intake, T.Intake(P.VerdictReady, P.EnvTargetRuntime));
        r = await NextAsync(r, P.Gather, T.Gathered(P.EvidenceEnough));
        r = await NextAsync(r, P.Reproduce, T.Repro(false));
        r = await NextAsync(r, P.Reproduce, T.Repro(false));
        var notReproduced = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        notReproduced.Purpose.Should().Be("technical_stop");
        notReproduced.ReasonCode.Should().Be("not_reproduced");

        // The Desktop app restarts: a fresh client knows only its device and thread.
        var run = (await ActiveAsync(Caller(), deviceId: "dev-1", threadId: "thread-9")).Runs.Should().ContainSingle().Subject;
        run.WorkflowId.Should().Be(P.WorkflowId);
        run.StageId.Should().Be(P.Reproduce);
        run.StageLabel.Should().Be("Could not reproduce: waiting for you");
        run.WaitingFor.Should().Be("human");
        run.BookmarkToken.Should().Be(r.BookmarkToken);
        var wait = run.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Options.Select(o => o.Id).Should().Equal(P.ChoiceMoreInfo, P.ChoiceNoRepro, P.ChoiceEscalate);

        // Resume from what /active returned. The added information stays on the computer.
        var resumed = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = run.RunId, Caller = Caller(), ElsaInstanceId = run.ElsaInstanceId, BookmarkToken = run.BookmarkToken,
            WaitId = wait.WaitId, Choice = P.ChoiceMoreInfo, Answer = "private-answer: only on POST", AnsweredBy = AnsweredBy.User,
        }, default));
        resumed.Ok.Should().BeTrue(resumed.Error);
        r = resumed.Value!;
        Execute(r, P.Reproduce).Brief.Should().NotContain("private-answer");

        r = await NextAsync(r, P.Reproduce, T.Repro(true));
        r = await NextAsync(r, P.Hypothesize, T.Hypotheses("h1", "h2"));
        Execute(r, P.Experiment);

        // A second restart mid-investigation: /active shows the step and the hypothesis round.
        var mid = (await ActiveAsync(Caller(), threadId: "thread-9")).Runs.Should().ContainSingle().Subject;
        mid.WaitingFor.Should().Be("step");
        mid.StageId.Should().Be(P.Experiment);
        mid.StageLabel.Should().Be("Testing the causes");
        mid.Round.Should().Be(1);
        mid.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(P.Experiment);
        r = new InternalCellDirectiveResponse
        {
            ElsaInstanceId = mid.ElsaInstanceId, BookmarkToken = mid.BookmarkToken,
            WorkflowVersion = r.WorkflowVersion, PackVersion = r.PackVersion, Decision = mid.Decision!, RunContext = mid.RunContext,
        };

        r = await NextAsync(r, P.Experiment, T.Results(("h1", P.RuledOutResult), ("h2", P.Confirmed)));
        r = await NextAsync(r, P.RootCauseStage, T.RootCauseDoc());
        Execute(r, P.RootCauseReview).Role.Should().Be(BrainRole.Reviewer);
        r = await NextAsync(r, P.RootCauseReview, T.Approved(true));
        r = await NextAsync(r, P.Fix, T.FixReceipt());
        r = await NextAsync(r, P.Verify, T.VerifyReceipt(masking: new() { "catch_all" }));
        Execute(r, P.Fix).Brief.Should().Contain("masking:catch_all");
        r = await NextAsync(r, P.Fix, T.FixReceipt());
        r = await NextAsync(r, P.Verify, T.VerifyReceipt());
        r = await NextAsync(r, P.Review, T.Approved(true));

        var body = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!;
        body.Document!.Sha256.Should().Be(T.Sha('d'));
        body.Fix!.Kind.Should().Be(DocumentKind.Patch);
        body.RegressionTest!.Kind.Should().Be(DocumentKind.TestReport);
        body.NextWorkflowId.Should().BeNull();
        BrainCellWire.Serialize(r).Should().NotContain("private-");

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId,
        }, default));
        events.Value!.Events.Select(e => e.Kind).Should().Contain(DesktopRunEventKinds.StageChanged).And.Contain(DesktopRunEventKinds.RunFinished);
        System.Text.Json.JsonSerializer.Serialize(events.Value).Should().NotContain("private-");
        (await ActiveAsync(Caller())).Runs.Should().BeEmpty("a finished run is not active");
    }

    [Test]
    public async Task Reviewer_rejections_reopen_the_investigation_or_send_the_fix_back_through_the_real_step_routing()
    {
        var r = await StartAsync(Context());
        r = await NextAsync(r, P.Intake, T.Intake(P.VerdictReady, P.EnvLocal));
        r = await NextAsync(r, P.Gather, T.Gathered(P.EvidenceEnough));
        r = await NextAsync(r, P.Reproduce, T.Repro(true));
        r = await NextAsync(r, P.Hypothesize, T.Hypotheses("h1"));
        r = await NextAsync(r, P.Experiment, T.Results(("h1", P.Confirmed)));
        r = await NextAsync(r, P.RootCauseStage, T.RootCauseDoc());
        r = await NextAsync(r, P.RootCauseReview, T.Approved(false));
        Execute(r, P.Hypothesize).Brief.Should().Contain("did not accept the last root cause");

        r = await NextAsync(r, P.Hypothesize, T.Hypotheses("h2"));
        r = await NextAsync(r, P.Experiment, T.Results(("h2", P.Confirmed)));
        r = await NextAsync(r, P.RootCauseStage, T.RootCauseDoc());
        r = await NextAsync(r, P.RootCauseReview, T.Approved(true));
        r = await NextAsync(r, P.Fix, T.FixReceipt());
        r = await NextAsync(r, P.Verify, T.VerifyReceipt());
        r = await NextAsync(r, P.Review, T.Approved(false));
        Execute(r, P.Fix).Brief.Should().Contain("review_changes");
    }

    [Test]
    public async Task Verify_on_a_project_without_a_linter_passes_and_a_failed_lint_sends_the_fix_back()
    {
        // The Desktop client sends lint_passed only when lint ran (driver.rs, debug verify).
        var r = await StartAsync(Context());
        r = await NextAsync(r, P.Intake, T.Intake(P.VerdictReady, P.EnvLocal));
        r = await NextAsync(r, P.Gather, T.Gathered(P.EvidenceEnough));
        r = await NextAsync(r, P.Reproduce, T.Repro(true));
        r = await NextAsync(r, P.Hypothesize, T.Hypotheses("h1"));
        r = await NextAsync(r, P.Experiment, T.Results(("h1", P.Confirmed)));
        r = await NextAsync(r, P.RootCauseStage, T.RootCauseDoc());
        r = await NextAsync(r, P.RootCauseReview, T.Approved(true));
        r = await NextAsync(r, P.Fix, T.FixReceipt());

        var lintFailed = await NextAsync(r, P.Verify, T.VerifyReceipt(lint: false));
        Execute(lintFailed, P.Fix);

        r = await NextAsync(lintFailed, P.Fix, T.FixReceipt());
        r = await NextAsync(r, P.Verify, T.VerifyReceipt(lint: null));
        Execute(r, P.Review);
    }

    [Test]
    public async Task A_stuck_fix_review_goes_to_the_orchestrator_and_is_recorded_without_text()
    {
        var r = await StuckAsync();

        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
        wait.Options.Where(o => o.Orchestrator).Select(o => o.Id).Should().Equal(DesktopLoopSettle.ChoiceRetry);
        r = await RespondAsync(r, wait.WaitId, DesktopLoopSettle.ChoiceKnownIssue);
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId,
        }, default));
        var settled = events.Value!.Events.Should().ContainSingle(e => e.Kind == DesktopSettleEvents.LedgerKind).Subject;
        settled.Outcome.Should().Be(DesktopReviewSettle.Person);
        var resolved = events.Value.Events.Should().ContainSingle(e => e.Kind == DesktopSettleEvents.LoopLedgerKind).Subject;
        (resolved.Outcome, resolved.ReasonCode).Should().Be((DesktopFindingRisk.KnownIssue, DesktopLoopSettle.ByPerson));
        events.Value.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.RunFinished && e.ReasonCode == DesktopFindingRisk.KnownIssue);
        System.Text.Json.JsonSerializer.Serialize(events.Value).Should().NotContain("private-");
        var stored = await StoredStateAsync(r.ElsaInstanceId);
        System.Text.Json.JsonSerializer.Serialize(stored).Should().NotContain("private-acct").And.NotContain("private-reason");
    }

    /// <summary>A client without <c>marked_answers</c>: the wait stays open under the same id, and the person's answer is taken.</summary>
    [TestCase(AnsweredBy.Auto)]
    [TestCase(null)]
    public async Task A_deferral_that_does_not_name_the_person_stays_open_for_the_person(AnsweredBy? by)
    {
        var r = await StuckAsync(marked: false);
        var asked = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        async Task<BrainCellResult<InternalCellDirectiveResponse>> Unnamed() => await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = asked.WaitId, Choice = DesktopLoopSettle.ChoiceTechDebt, AnsweredBy = by,
        }, default));

        var handed = await Unnamed();
        handed.Ok.Should().BeTrue(handed.Error);
        r = handed.Value!;
        var open = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        (open.WaitId, open.ReasonCode, open.Question).Should().Be((asked.WaitId, asked.ReasonCode, asked.Question));
        (await Unnamed()).Error.Should().Be("approval_requires_user");

        r = await RespondAsync(r, open.WaitId, DesktopLoopSettle.ChoiceTechDebt);
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    /// <summary>The words of a direction stay on the computer, but the run knows that there was one and goes on.
    /// Automatic directions must use the closed <c>direction document sha256:&lt;64 lowercase hex&gt;</c> form.</summary>
    [TestCase(AnsweredBy.Auto)]
    [TestCase(AnsweredBy.User)]
    public async Task A_direction_for_a_stuck_fix_review_is_taken_without_its_words(AnsweredBy by)
    {
        const string hash = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
        var r = await StuckAsync();
        var waitId = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId;
        if (by == AnsweredBy.Auto)
        {
            var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
                WaitId = waitId, Choice = DesktopLoopSettle.ChoiceRetry, Answer = "private-direction", AnsweredBy = by,
            }, default));
            refused.StatusCode.Should().Be(400);
            refused.Error.Should().Be("invalid_direction_answer");
        }
        var sent = by == AnsweredBy.Auto ? $"direction document sha256:{hash}" : "private-direction";
        var secret = by == AnsweredBy.Auto ? hash : "private-direction";
        r = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = waitId, Choice = DesktopLoopSettle.ChoiceRetry, Answer = sent, AnsweredBy = by,
        }, default))).Value!;
        Execute(r, P.Fix).Brief.Should().Contain(DesktopLoopSettle.DirectionIsLocal).And.NotContain(secret);
        System.Text.Json.JsonSerializer.Serialize(await StoredStateAsync(r.ElsaInstanceId)).Should().NotContain(secret);
        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId }, default));
        System.Text.Json.JsonSerializer.Serialize(events.Value).Should().NotContain(secret);
    }

    /// <summary>A stuck fix review whose decision the Orchestrator left to the person.</summary>
    private async Task<InternalCellDirectiveResponse> StuckAsync(bool marked = true)
    {
        var r = await StartAsync(Context(), marked);
        r = await NextAsync(r, P.Intake, T.Intake(P.VerdictReady, P.EnvLocal));
        r = await NextAsync(r, P.Gather, T.Gathered(P.EvidenceEnough));
        r = await NextAsync(r, P.Reproduce, T.Repro(true));
        r = await NextAsync(r, P.Hypothesize, T.Hypotheses("h1"));
        r = await NextAsync(r, P.Experiment, T.Results(("h1", P.Confirmed)));
        r = await NextAsync(r, P.RootCauseStage, T.RootCauseDoc());
        r = await NextAsync(r, P.RootCauseReview, T.Approved(true));
        r = await NextAsync(r, P.Fix, T.FixReceipt());
        // The review reports no issue list: progress cannot be tracked, so the fix-round budget applies;
        // past it the Orchestrator settles.
        for (var i = 0; i <= P.DefaultMaxFixRounds; i++)
        {
            r = await NextAsync(r, P.Verify, T.VerifyReceipt());
            r = await NextAsync(r, P.Review, T.Approved(false));
            if (i < P.DefaultMaxFixRounds) r = await NextAsync(r, P.Fix, T.FixReceipt());
        }

        // Stuck: the Orchestrator decides first. Without finding ids it cannot defer; it hands to the person.
        Execute(r, P.SettleOrchestrator).ExactCalls.Should().HaveCount(1);
        return await NextAsync(r, P.SettleOrchestrator, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, Settle = new SettleReceipt { Decision = "person", Reason = "private-reason" },
        });
    }

    /// <summary>Coding hands a task to debugging as a run of its own: the cell starts no debug child.</summary>
    [Test]
    public async Task Only_the_person_stops_a_debug_run_with_marked_answers()
    {
        var r = await NextAsync(await StartAsync(Context(), marked: true), P.Intake, new StepReceipt { Status = ReceiptStatus.Blocked });
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Options.Select(o => (o.Id, o.Orchestrator)).Should().Equal((P.ChoiceRetry, true), (P.ChoiceStop, false));

        var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = wait.WaitId, Choice = P.ChoiceStop, AnsweredBy = AnsweredBy.Auto,
        }, default));
        (refused.StatusCode, refused.Error).Should().Be((400, "approval_requires_user"));

        (await RespondAsync(r, wait.WaitId, P.ChoiceStop)).Decision.Should().BeOfType<InternalCellDecision.Escalate>();
    }

    [Test]
    public async Task Cancel_ends_the_run_for_the_owning_seat_only()
    {
        var r = await StartAsync(Context());
        r = await NextAsync(r, P.Intake, T.Intake(P.VerdictReady, P.EnvLocal));
        r = await NextAsync(r, P.Gather, T.Gathered(P.EvidenceEnough));

        (await Bridge(b => b.CancelAsync(Cancel(r, Caller(seat: "seat-2")), default))).StatusCode.Should().Be(404);

        var cancelled = await Bridge(b => b.CancelAsync(Cancel(r, Caller()), default));
        cancelled.Ok.Should().BeTrue(cancelled.Error);
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        (await ActiveAsync(Caller())).Runs.Should().BeEmpty();

        var late = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            StepSeq = 1, StageId = P.Reproduce, Receipt = BrainCellWire.Deserialize<StepReceipt>(T.Repro(true)),
        }, default));
        late.StatusCode.Should().Be(409);
    }

    [Test]
    public async Task Requirements_hand_a_bug_with_an_unknown_cause_to_desktop_debug()
    {
        var req = await Bridge(b => b.StartAsync(Start(R.WorkflowId, Context(thread: "thread-r")), default));
        req.Ok.Should().BeTrue(req.Error);
        var r = await NextAsync(req.Value!, R.Assess, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Requirements = new RequirementsReceipt { Verdict = R.VerdictProceed, CauseUnknown = true },
        });
        r = await NextAsync(r, R.Write, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = T.Sha('c'), ByteLen = 9 } },
        });
        var approve = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        r = await RespondAsync(r, approve.WaitId, R.ChoiceApprove);
        var body = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!;
        body.NextWorkflowId.Should().Be(P.WorkflowId);

        // The client starts the named workflow with the same run_context.
        var debug = await Bridge(b => b.StartAsync(Start(body.NextWorkflowId!, Context(thread: "thread-r")), default));
        debug.Ok.Should().BeTrue(debug.Error);
        Execute(debug.Value!, P.Intake);
        (await ActiveAsync(Caller(), threadId: "thread-r")).Runs.Should().ContainSingle().Which.WorkflowId.Should().Be(P.WorkflowId);
    }

    [TestCase("v2")]
    [TestCase("v3")]
    public async Task Root_cause_review_settle_without_votes_advances_through_orchestrator_to_person(string protocol)
    {
        var started = await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(thread: $"thread-settle-{protocol}"), protocol: protocol), default));
        started.Ok.Should().BeTrue(started.Error);
        var r = started.Value!;
        r = await NextAsync(r, P.Intake, T.Intake(P.VerdictReady, P.EnvLocal));
        r = await NextAsync(r, P.Gather, T.Gathered(P.EvidenceEnough));
        r = await NextAsync(r, P.Reproduce, T.Repro(true));

        for (var round = 1; round <= P.DefaultMaxRounds; round++)
        {
            r = await NextAsync(r, P.Hypothesize, T.Hypotheses($"h{round}"));
            r = await NextAsync(r, P.Experiment, T.Results(($"h{round}", P.Confirmed)));
            r = await NextAsync(r, P.RootCauseStage, T.RootCauseDoc());
            r = await NextAsync(r, P.RootCauseReview, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                ReviewApproved = false,
                ReviewIssues = new() { new ReviewIssueRef { Id = "rc1", Severity = "minor", Category = "style" } },
            });
        }
        Execute(r, P.Settle);

        // Exhaust settle without votes -> advances to settle_orchestrator.
        for (var i = 0; i <= P.MaxRetries; i++)
            r = await NextAsync(r, P.Settle, new StepReceipt { Status = ReceiptStatus.Succeeded });
        Execute(r, P.SettleOrchestrator);

        // Without a settle answer at settle_orchestrator -> review_settle_person (extra round left).
        r = await NextAsync(r, P.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var wait1 = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait1.StageId.Should().Be(P.SettleOrchestrator);
        wait1.Kind.Should().Be(HumanWaitKind.Escalation);
        wait1.ReasonCode.Should().Be(DesktopReviewSettle.ReasonPerson);
        wait1.Options.Select(o => o.Id).Should().Equal(
            DesktopReviewSettle.ChoiceAccept, DesktopReviewSettle.ChoiceRevise, DesktopReviewSettle.ChoiceEscalate);

        // Spend the extra revision round and hit the cap again -> review_settle_person without revise.
        r = await RespondAsync(r, wait1.WaitId, DesktopReviewSettle.ChoiceRevise);
        Execute(r, P.Hypothesize);
        r = await NextAsync(r, P.Hypothesize, T.Hypotheses("h5"));
        r = await NextAsync(r, P.Experiment, T.Results(("h5", P.Confirmed)));
        r = await NextAsync(r, P.RootCauseStage, T.RootCauseDoc());
        r = await NextAsync(r, P.RootCauseReview, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ReviewApproved = false,
            ReviewIssues = new() { new ReviewIssueRef { Id = "rc1", Severity = "minor", Category = "style" } },
        });
        Execute(r, P.Settle);

        for (var i = 0; i <= P.MaxRetries; i++)
            r = await NextAsync(r, P.Settle, new StepReceipt { Status = ReceiptStatus.Succeeded });
        Execute(r, P.SettleOrchestrator);

        r = await NextAsync(r, P.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var wait2 = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.StageId.Should().Be(P.SettleOrchestrator);
        wait2.Kind.Should().Be(HumanWaitKind.Escalation);
        wait2.ReasonCode.Should().Be(DesktopReviewSettle.ReasonPerson);
        wait2.Options.Select(o => o.Id).Should().Equal(
            DesktopReviewSettle.ChoiceAccept, DesktopReviewSettle.ChoiceEscalate);

        r = await RespondAsync(r, wait2.WaitId, DesktopReviewSettle.ChoiceAccept);
        Execute(r, P.Fix);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static RunContext Context(string thread = "thread-1", string? project = "prj-1", RunOrigin origin = RunOrigin.Chat)
        => new() { DeviceId = "dev-1", ThreadId = thread, ProjectId = project, RequestId = "msg-42", Origin = origin };

    private static InternalCaller Caller(string tenant = Tenant, string seat = Seat)
        => new() { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest Start(string workflowId, RunContext? context, string protocol = "v2", bool marked = false) => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = "private-request: works locally, 500 on Cloudflare Workers" },
        ProtocolVersion = protocol,
        RunContext = context,
        Capabilities = marked ? new() { BrainCellCapabilities.MarkedAnswers } : null,
    };

    private static InternalCellCancelRequest Cancel(InternalCellDirectiveResponse r, InternalCaller caller)
        => new() { RunId = "run", Caller = caller, ElsaInstanceId = r.ElsaInstanceId };

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(RunContext context, bool marked = false)
    {
        var result = await Bridge(b => b.StartAsync(Start(P.WorkflowId, context, marked: marked), default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<ActiveRunsResponse> ActiveAsync(InternalCaller caller, string? deviceId = null, string? threadId = null)
    {
        var result = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest
        {
            Caller = caller, DeviceId = deviceId, ThreadId = threadId,
        }, default));
        result.Ok.Should().BeTrue($"active failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, string receiptJson)
        => NextAsync(current, stage, BrainCellWire.Deserialize<StepReceipt>(receiptJson));

    private async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, StepReceipt receipt)
    {
        var result = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = current.ElsaInstanceId, BookmarkToken = current.BookmarkToken,
            StepSeq = 1, StageId = stage, Receipt = receipt,
        }, default));
        result.Ok.Should().BeTrue($"next-step at '{stage}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> RespondAsync(InternalCellDirectiveResponse current, string waitId, string choice)
    {
        var result = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = current.ElsaInstanceId, BookmarkToken = current.BookmarkToken,
            WaitId = waitId, Choice = choice, AnsweredBy = AnsweredBy.User,
        }, default));
        result.Ok.Should().BeTrue($"respond failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<Elsa.Workflows.State.WorkflowState> StoredStateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        return await client.ExportStateAsync();
    }

    private static InternalStep Execute(InternalCellDirectiveResponse r, string stage)
    {
        var step = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }
}
