using Elsa.Extensions;
using Elsa.Workflows;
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
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Workflows;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// <c>desktop-coding</c> on the real Elsa runtime (in-memory stores, definitions seeded as in
/// production): the stage flow, the debug hand-off, resume through <c>/workflows/active</c>, and
/// <c>desktop-issue-cycle</c> delegating each code task to it.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopCodingBridgeTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";
    private const string RedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private ElsaRuntimeHarness.Host _provider = null!;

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
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);

        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public void Desktop_coding_is_registered_as_a_desktop_only_root_and_a_child()
    {
        ElsaBrainCellBridgeService.RootWorkflows.Should().ContainKey(P.WorkflowId);
        ElsaBrainCellBridgeService.DesktopOnlyRoots.Should().Contain(P.WorkflowId);
        ElsaBrainCellBridgeService.ChildWorkflows.Should().ContainKey(P.WorkflowId);
    }

    [Test]
    public async Task Verify_on_a_project_without_a_linter_passes_and_a_failed_lint_goes_back_to_green()
    {
        var r = await StartAsync();
        r = await NextAsync(r, P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        r = await NextAsync(r, P.Green, Green());
        r = await NextAsync(r, P.Refactor, Refactor());

        var lintFailed = await NextAsync(r, P.Verify, Verify(lint: false));
        Execute(lintFailed, P.Green);

        r = await NextAsync(lintFailed, P.Green, Green());
        r = await NextAsync(r, P.Verify, Verify(lint: null)); // the refactor is done once
        Execute(r, P.SelfReview);
    }

    [Test]
    public async Task Root_run_goes_design_red_green_refactor_verify_self_review_and_completes_with_the_result()
    {
        var r = await StartAsync();
        r.RunContext!.ThreadId.Should().Be("thread-1");
        Execute(r, P.Design).Brief.Should().Contain("developer `plan-implementation`");

        r = await NextAsync(r, P.Design, Ok(P.Design));
        Execute(r, P.Red).Role.Should().Be(BrainRole.Tester);
        r = await NextAsync(r, P.Red, Red());
        Execute(r, P.Green);
        r = await NextAsync(r, P.Green, Green());
        Execute(r, P.Refactor);
        r = await NextAsync(r, P.Refactor, Refactor());
        Execute(r, P.Verify).ExactCalls.Should().Contain(c => c is ExactCall.VerifyGate);
        r = await NextAsync(r, P.Verify, Verify());
        Execute(r, P.SelfReview);
        r = await NextAsync(r, P.SelfReview, Ok(P.SelfReview, approved: true, docs: DocumentKind.Summary));

        var body = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!;
        body.Coding!.TestsWritten.Should().Be(3);
        body.Coding.RedTestsFailed.Should().Be(3);
        body.Coding.Checks.Should().Contain(c => c.StageId == P.Verify && c.Id == "traces");
        body.Coding.Documents.Select(d => d.Kind).Should().Contain(new[] { DocumentKind.TestReport, DocumentKind.Summary });
        BrainCellWire.Serialize(r).Should().NotContain("evidence", "the evidence stays in the receipts and the run folder");

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId }, default));
        events.Value!.Events.Where(e => e.Kind == DesktopRunEventKinds.StageChanged).Select(e => e.ToStage)
            .Should().ContainInOrder(P.Design, P.Red, P.Green, P.Refactor, P.Verify, P.SelfReview);
        events.Value.Events.Last().Outcome.Should().Be("completed");
    }

    [Test]
    public async Task Red_tests_that_already_pass_are_sent_back_through_the_bridge()
    {
        var r = await NextAsync(await StartAsync(), P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red(failed: 1));
        Execute(r, P.Red).Brief.Should().Contain("2 of the 3 new tests already pass");
    }

    [Test]
    public async Task Green_failing_three_times_reports_needs_debug_then_retries_green_with_the_root_cause()
    {
        var r = await NextAsync(await StartAsync(), P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        for (var i = 0; i < P.DefaultMaxGreenAttempts; i++)
            r = await NextAsync(r, P.Green, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false, Notes = "TC2 still fails" });

        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be("needs_debug");
        wait.Options.Select(o => o.Id).Should().Equal("retry", "abort");

        var active = (await ActiveAsync()).Runs.Should().ContainSingle().Subject;
        active.StageLabel.Should().Be("Waiting for a root cause");

        var resumed = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = wait.WaitId, Choice = "retry", Answer = "Totals are rounded before tax", AnsweredBy = AnsweredBy.Auto,
        }, default));
        resumed.Ok.Should().BeTrue(resumed.Error);
        Execute(resumed.Value!, P.Green).Brief.Should().Contain("Root cause: Totals are rounded before tax");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_debug_run_without_a_root_cause_stops_the_run_by_itself_only_for_a_client_without_marked_answers(bool marked)
    {
        var start = Start(P.WorkflowId, Context(), marked: marked);
        var r = await NextAsync((await Bridge(b => b.StartAsync(start, default))).Value!, P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        for (var i = 0; i < P.DefaultMaxGreenAttempts; i++)
            r = await NextAsync(r, P.Green, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false });
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Options.Select(o => (o.Id, o.Orchestrator)).Should().Equal(("retry", marked), ("abort", false));

        Task<BrainCellResult<InternalCellDirectiveResponse>> Abort(AnsweredBy by) => Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = wait.WaitId, Choice = "abort", AnsweredBy = by,
        }, default));
        if (marked)
        {
            (await Abort(AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
            (await ActiveAsync()).Runs.Single().WaitingFor.Should().Be("human", "the wait stays open");
        }
        (await Abort(marked ? AnsweredBy.User : AnsweredBy.Auto)).Value!.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
    }

    /// <summary>An automatic retry that brings nothing new is asked again once. The second time the question is the person's.</summary>
    [TestCase(null)]
    [TestCase("Totals are rounded before tax")]
    public async Task An_automatic_root_cause_that_brings_nothing_new_is_the_persons_the_second_time(string? cause)
    {
        var r = await NextAsync((await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(), marked: true), default))).Value!, P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        r = await FailAsync(r);
        if (cause is not null) r = await FailAsync((await AnswerAsync(r, "retry", AnsweredBy.Auto, cause)).Value!);

        r = (await AnswerAsync(r, "retry", AnsweredBy.Auto, cause)).Value!;
        WaitOf(r).ReasonCode.Should().Be("needs_debug");
        WaitOf(r).Options.Select(o => (o.Id, o.Orchestrator)).Should().Equal(("retry", true), ("abort", false));
        r = (await AnswerAsync(r, "retry", AnsweredBy.Auto, cause)).Value!;
        (WaitOf(r).ReasonCode, WaitOf(r).Purpose).Should().Be((P.SameResultAfterAnswer, "technical_stop"));
        WaitOf(r).Options.Should().NotContain(o => o.Orchestrator);
        (await AnswerAsync(r, "retry", AnsweredBy.Auto, "Something new")).Error.Should().Be("approval_requires_user");

        // The person's answer needs no text, and the next question may go to the Orchestrator again.
        r = (await AnswerAsync(r, "retry", AnsweredBy.User)).Value!;
        Execute(r, P.Green);
        r = await FailAsync(r);
        if (r.Decision is InternalCellDecision.AwaitHuman) WaitOf(r).Options.Should().Contain(o => o.Orchestrator);

        async Task<InternalCellDirectiveResponse> FailAsync(InternalCellDirectiveResponse at)
        {
            for (var i = 0; i < P.DefaultMaxGreenAttempts; i++)
                at = await NextAsync(at, P.Green, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false });
            return at;
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task An_automatic_direction_without_a_text_is_the_persons_the_second_time(bool decided)
    {
        var r = await StuckAsync((await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(), marked: true), default))).Value!);
        if (decided)
            r = await NextAsync(r, P.SettleOrchestrator, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Settle = new SettleReceipt { Decision = "revise", Reason = "because", Direction = "Sort by the raw value.", Rationale = "the reason" },
            });
        else for (var i = 0; i < 3; i++) r = await NextAsync(r, P.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Failed });
        WaitOf(r).ReasonCode.Should().Be(decided ? "review_settle" : DesktopReviewProgress.StuckReason);
        for (var i = 0; i < 2; i++)
        {
            WaitOf(r).Options.Where(o => o.Orchestrator).Select(o => o.Id).Should().Contain("retry");
            r = (await AnswerAsync(r, "retry", AnsweredBy.Auto)).Value!;
        }
        WaitOf(r).Options.Should().NotContain(o => o.Orchestrator);
        WaitOf(r).Options.Any(o => o.Id == DesktopReviewSettle.ChoiceApprove).Should().Be(decided, "the Orchestrator's own choice stays on offer");
        (await AnswerAsync(r, "retry", AnsweredBy.Auto, "Something new")).Error.Should().Be("approval_requires_user");
        if (decided) (await AnswerAsync(r, DesktopReviewSettle.ChoiceApprove, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        Execute((await AnswerAsync(r, decided ? DesktopReviewSettle.ChoiceApprove : "retry", AnsweredBy.User)).Value!, P.Green);
    }

    /// <summary>"Cancel the run" at a part's question ends the issue, and the record says that the person did it.</summary>
    [Test]
    public async Task Cancelling_at_a_parts_question_ends_the_issue_as_cancelled_by_the_person()
    {
        var (parent, child) = await SpawnCodingChildAsync();
        var c = await StuckAsync(Child(child));
        c = await NextAsync(c, P.SettleOrchestrator, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt { Decision = "revise", Reason = "because", Direction = "Sort by the raw value.", Rationale = "the reason" },
        });
        WaitOf(c).Options.Single(o => o.Id == "abort").Label.Should().Be("Stop the whole issue");
        c = (await AnswerAsync(c, "abort", AnsweredBy.User)).Value!;
        c.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);

        var ended = (await FanInAsync(parent, child, ChildOutcome.Halted)).Value!;
        var reason = ended.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason;
        reason.Code.Should().Be(HaltCode.Cancelled);
        reason.Message.Should().StartWith("The person cancelled");
        var finished = (await EventsAsync(parent.ElsaInstanceId)).Single(e => e.Kind == DesktopRunEventKinds.RunFinished);
        (finished.Outcome, finished.ReasonCode).Should().Be(("halted", "cancelled"));
    }

    private static InternalAwaitHuman WaitOf(InternalCellDirectiveResponse r) => r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    /// <summary>The same finding three rounds in a row, with the tests green: the self-review is stuck.</summary>
    private async Task<InternalCellDirectiveResponse> StuckAsync(InternalCellDirectiveResponse r)
    {
        r = await NextAsync(await NextAsync(r, P.Design, Ok(P.Design)), P.Red, Red());
        for (var i = 0; i < 3; i++)
        {
            r = await NextAsync(r, P.Green, Green());
            if (i == 0) r = await NextAsync(r, P.Refactor, Refactor());
            r = await NextAsync(r, P.Verify, Verify());
            r = await NextAsync(r, P.SelfReview, new StepReceipt
            {
                Status = ReceiptStatus.NeedsRevision, ReviewApproved = false, TestsPassed = true,
                ReviewIssues = new() { new ReviewIssueRef { Id = "sum_order", Severity = "major", Category = "acceptance" } },
                Coding = new CodingReceipt { Checks = AllDone(P.SelfReview) },
            });
        }
        Execute(r, P.SettleOrchestrator);
        return r;
    }

    /// <summary>An automatic retry at a blocked step keeps the attempts for every client (#910); only the person's retry starts them over.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task An_automatic_retry_at_a_blocked_step_keeps_the_attempts_for_a_client_with_marked_answers(bool marked)
    {
        var start = Start(P.WorkflowId, Context(), marked: marked);
        var r = await NextAsync((await Bridge(b => b.StartAsync(start, default))).Value!, P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        for (var i = 1; i < P.DefaultMaxGreenAttempts; i++)
            r = await NextAsync(r, P.Green, new StepReceipt { Status = ReceiptStatus.Failed, TestsPassed = false });
        r = await NextAsync(r, P.Green, new StepReceipt { Status = ReceiptStatus.Blocked });

        r = (await AnswerAsync(r, "retry", AnsweredBy.Auto)).Value!;
        Execute(r, P.Green);
        r = await NextAsync(r, P.Green, new StepReceipt { Status = ReceiptStatus.Failed, TestsPassed = false });
        r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.ReasonCode.Should().Be("needs_debug");
    }

    /// <summary>A step that stays blocked must not go round for ever (neither with marked_answers nor on released Desktops).</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_step_blocked_again_after_an_automatic_retry_needs_the_person(bool marked)
    {
        var r = await BlockAsync((await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(), marked: marked), default))).Value!);
        r = await BlockAsync((await AnswerAsync(r, "retry", AnsweredBy.Auto)).Value!);
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be("blocked");
        wait.Options.Should().NotContain(o => o.Orchestrator);
        if (marked)
        {
            (await AnswerAsync(r, "retry", AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
            Execute((await AnswerAsync(r, "retry", AnsweredBy.User)).Value!, P.Design);
        }
        else
        {
            // Released Desktop without marked_answers: first automatic retry hands the wait over (200 AwaitHuman, same wait_id)
            // instead of 400 so Desktop leaves RESPOND and shows the card; the person's retry then proceeds.
            var handed = (await AnswerAsync(r, "retry", AnsweredBy.Auto)).Value!;
            handed.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.WaitId.Should().Be(wait.WaitId);
            (await AnswerAsync(handed, "retry", AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
            Execute((await AnswerAsync(handed, "retry", AnsweredBy.User)).Value!, P.Design);
        }

        Task<InternalCellDirectiveResponse> BlockAsync(InternalCellDirectiveResponse at) => NextAsync(at, P.Design, new StepReceipt { Status = ReceiptStatus.Blocked });
    }

    /// <summary>With and without <c>marked_answers</c>, only the person decides about a test change that was refused twice.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task A_test_change_refused_twice_is_the_persons_to_approve(bool marked)
    {
        var changed = new string('b', 64);
        var r = await NextAsync((await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(), marked: marked), default))).Value!, P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        r = await NextAsync(r, P.Green, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = true,
            Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = changed, RedChangeReason = "the criterion says otherwise" },
        });
        Execute(r, P.RedReview);
        r = await NextAsync(r, P.RedReview, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ReviewApproved = false, Coding = new CodingReceipt { RedChangeRepeat = P.RedChangeCriterionBacked },
        });

        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        (wait.Kind, wait.ReasonCode, wait.StageId).Should().Be((HumanWaitKind.Escalation, P.RedTestsEdited, P.Green));
        wait.Options.Should().HaveCount(3).And.NotContain(o => o.Orchestrator);
        (await ActiveAsync()).Runs.Single().StageLabel.Should().Be("A test change was refused: waiting for you");
        foreach (var choice in wait.Options.Select(o => o.Id))
        foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
            (await AnswerAsync(r, choice, by)).Error.Should().Be("approval_requires_user", $"{choice} answered by {by?.ToString() ?? "nobody named"}");

        r = (await AnswerAsync(r, P.ChoiceApproveRedEdit, AnsweredBy.User)).Value!;
        Execute(r, P.Refactor);
        (await EventsAsync(r.ElsaInstanceId)).Should().ContainSingle(e => e.Choice == P.ChoiceApproveRedEdit).Which.AnsweredBy.Should().Be(AnsweredBy.User);
    }

    /// <summary>A client that can answer <c>red_tests_edited</c> gets it for a change nobody explained; another one gets a question it knows.</summary>
    [TestCase(false)]
    [TestCase(true)]
    public async Task Passing_tests_with_an_unexplained_change_are_asked_about(bool declared)
    {
        var start = Start(P.WorkflowId, Context(), capability: declared ? BrainCellCapabilities.RedTestsEdited : null);
        var r = await NextAsync((await Bridge(b => b.StartAsync(start, default))).Value!, P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        for (var i = 0; i < P.DefaultMaxGreenAttempts; i++)
            r = await NextAsync(r, P.Green, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, TestsPassed = true,
                Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = new string('b', 64) },
            });

        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(declared ? P.RedTestsEdited : "retries_exhausted");
        (await ActiveAsync()).Runs.Single().StageLabel.Should().Be(declared
            ? "A test change was refused: waiting for you" : "Out of attempts: waiting for you");
        if (declared)
        {
            foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
                (await AnswerAsync(r, P.ChoiceApproveRedEdit, by)).Error.Should().Be("approval_requires_user");
            Execute((await AnswerAsync(r, P.ChoiceApproveRedEdit, AnsweredBy.User)).Value!, P.Refactor);
        }
        else Execute((await AnswerAsync(r, "retry", AnsweredBy.User)).Value!, P.Green).Brief.Should().Contain("Restore them");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_coding_child_has_the_rule_of_its_parent(bool marked)
    {
        var start = Start(C.RootWorkflowId, Context(), labels: new() { "tamma:feature" }, marked: marked);
        var parent = await NextAsync((await Bridge(b => b.StartAsync(start, default))).Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        (await StoredStateAsync(child.ElsaInstanceId)).Properties.ContainsKey(ElsaBrainCellBridgeService.PropMarkedAnswers).Should().Be(marked);
    }

    [Test]
    public async Task A_restarted_client_resumes_the_run_from_active()
    {
        var r = await NextAsync(await StartAsync(), P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());

        // The app restarts and knows only its thread.
        var run = (await ActiveAsync(threadId: "thread-1")).Runs.Should().ContainSingle().Subject;
        run.WorkflowId.Should().Be(P.WorkflowId);
        run.StageId.Should().Be(P.Green);
        run.StageLabel.Should().Be("Making the tests pass");
        run.WaitingFor.Should().Be("step");
        run.BookmarkToken.Should().Be(r.BookmarkToken);
        run.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(P.Green);

        var next = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = run.RunId, Caller = Caller(), ElsaInstanceId = run.ElsaInstanceId, BookmarkToken = run.BookmarkToken,
            StepSeq = 1, StageId = P.Green, Receipt = Green(),
        }, default));
        next.Ok.Should().BeTrue(next.Error);
        Execute(next.Value!, P.Refactor);
    }

    [Test]
    public async Task A_root_coding_run_needs_a_run_context_and_v2()
    {
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, context: null), default))).StatusCode.Should().Be(400);
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(), protocol: "v1"), default))).StatusCode.Should().Be(422);
    }

    [Test]
    public async Task A_receipt_outside_the_limits_is_refused()
    {
        var r = await StartAsync();
        var result = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken, StepSeq = 1, StageId = P.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { Checks = new() { new CodingCheck { Id = "logs", Status = "maybe" } } } },
        }, default));
        result.StatusCode.Should().Be(400);
        result.Error.Should().Be("invalid_receipt");
    }

    [Test]
    public async Task Issue_cycle_delegates_each_code_task_to_a_desktop_coding_child_and_continues_after_fan_in()
    {
        var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, title: "Add CSV export", labels: new() { "tamma:feature" }), default));
        start.Ok.Should().BeTrue(start.Error);
        var r = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });

        var spawn = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        spawn.StageId.Should().Be(C.Implement);
        var child = spawn.Children.Should().ContainSingle().Subject;
        child.WorkflowId.Should().Be(P.WorkflowId);
        child.Step.StageId.Should().Be(P.Design);
        child.Step.Brief.Should().Contain("Add CSV export").And.Contain("tamma:feature");

        // The child runs the whole coding flow on its own instance.
        var c = Child(child);
        c = await NextAsync(c, P.Design, Ok(P.Design));
        c = await NextAsync(c, P.Red, Red());
        c = await NextAsync(c, P.Green, Green());
        c = await NextAsync(c, P.Refactor, Refactor());
        c = await NextAsync(c, P.Verify, Verify());
        c = await NextAsync(c, P.SelfReview, Ok(P.SelfReview, approved: true));
        c.Decision.Should().BeOfType<InternalCellDecision.Complete>().Which.Body!.Coding.Should().NotBeNull();

        // Fan-in: the parent goes on to verify the integrated change.
        var fanIn = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            StepSeq = 2, StageId = C.Implement, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Children = new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Completed } },
        }, default));
        fanIn.Ok.Should().BeTrue(fanIn.Error);
        Execute(fanIn.Value!, C.Verify);
    }

    [Test]
    public async Task Issue_cycle_spawns_one_coding_child_per_fan_out_part_and_one_with_the_findings_on_revision()
    {
        var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, labels: new() { "fanout:3" }), default));
        var r = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var children = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(3).And.OnlyContain(ch => ch.WorkflowId == P.WorkflowId);
        children[1].Step.Brief.Should().Contain("Part 2/3");

        // Policy: after a review sends the work back, one coding child carries the findings.
        var state = C.Initial(BrainCellWire.Serialize(new IssueContext { Title = "t", Labels = new() { "fanout:3" } }), isChild: false)
            with { Stage = C.Implement, FannedOut = true, IsRevision = true, LastNotes = "Handle empty orders" };
        var revision = System.Text.Json.JsonSerializer.Deserialize<List<DesktopChildRequest>>(C.FanOutJsonFor(state)!, DesktopStepMailbox.Json)!;
        revision.Should().ContainSingle().Which.IssueJson.Should().Contain("Handle empty orders").And.Contain(P.RevisionLabel);
    }

    /// <summary>A sub-flow written as a catalog spec keeps the request on the computer, as a root one does.</summary>
    [Test]
    public async Task A_catalog_version_of_the_coding_child_never_stores_the_request()
    {
        var coding = BrainFlowCatalog.Parse(CatalogFlowPolicy.BuildFlowDefinitionJson(P.WorkflowId, "Coding", new[] { "desktop" }, new CatalogFlowSpec
        {
            Stages = new List<CatalogStageSpec> { new() { StageId = "write", Title = "Write it", Role = "developer", Kind = CatalogStageKinds.Work } },
        }), $"{P.WorkflowId}/1.0.0.json");
        await SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Where(f => f.FlowId != P.WorkflowId).Append(coding).ToArray());

        var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, labels: new() { "private-label" }), default));
        var r = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        child.Step.StageId.Should().Be("write");

        async Task<string> StoredAsync(string instanceId)
        {
            using var scope = _provider.CreateScope();
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
            return System.Text.Json.JsonSerializer.Serialize(await client.ExportStateAsync());
        }
        (await StoredAsync(start.Value!.ElsaInstanceId)).Should().Contain("private-label", "the coded parent still keeps its request");
        (await StoredAsync(child.ElsaInstanceId)).Should().NotContain("private-label");

        var end = await NextAsync(Child(child), "write", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer });
        end.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task Non_code_tasks_keep_the_single_implement_step()
    {
        foreach (var kind in new[] { "tamma:docs", "tamma:chore" })
        {
            var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, labels: new() { kind }), default));
            var r = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
            Execute(r, C.Implement).Role.Should().Be(BrainRole.Implementer);
        }
    }

    [Test]
    public async Task A_coding_child_that_needs_debug_escalates_and_the_parent_asks_then_implements_again()
    {
        var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId), default));
        var r = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        var c = Child(child);
        c = await NextAsync(c, P.Design, Ok(P.Design));
        c = await NextAsync(c, P.Red, Red());
        for (var i = 0; i < P.DefaultMaxGreenAttempts; i++)
            c = await NextAsync(c, P.Green, new StepReceipt { Status = ReceiptStatus.Failed, TestsPassed = false });
        c.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("needs_debug");

        var fanIn = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            StepSeq = 2, StageId = C.Implement, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Children = new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Escalated } },
        }, default));
        // The child escalated; the parent does not end, and does not start the coding flow again on
        // its own: it asks the person with the child's reason, then runs it again as a revision.
        fanIn.Ok.Should().BeTrue(fanIn.Error);
        var paused = fanIn.Value!;
        var wait = paused.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be("child_escalated");
        wait.Question.Should().Contain("green").And.Contain("needs_debug");

        var resumed = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = paused.ElsaInstanceId, BookmarkToken = paused.BookmarkToken,
            WaitId = wait.WaitId, Choice = "retry", Answer = "Totals are rounded before tax", AnsweredBy = AnsweredBy.User,
        }, default));
        resumed.Ok.Should().BeTrue(resumed.Error);
        var again = resumed.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        again.Should().ContainSingle().Which.WorkflowId.Should().Be(P.WorkflowId);
    }

    // ── cancel a child run ──────────────────────────────────────────────

    [Test]
    public async Task The_owning_seat_cancels_a_coding_child_and_gets_the_cancelled_halt()
    {
        var (parent, child) = await SpawnCodingChildAsync();

        var cancelled = await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId), default));

        cancelled.Ok.Should().BeTrue(cancelled.Error);
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        cancelled.Value.BookmarkToken.Should().Be("done:" + child.ElsaInstanceId);
        cancelled.Value.RunContext.Should().BeEquivalentTo(Context());
        (await StoredStateAsync(child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        // Only the child ended: the parent still waits for its fan-in.
        (await StoredStateAsync(parent.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        var events = await EventsAsync(child.ElsaInstanceId);
        events.Select(e => e.Kind).Should().ContainInOrder(DesktopRunEventKinds.Cancelled, DesktopRunEventKinds.RunFinished);
        events.Single(e => e.Kind == DesktopRunEventKinds.Cancelled).ReasonCode.Should().Be("cancelled");
        events.Last().Outcome.Should().Be("cancelled");

        // The old step can no longer be answered.
        var late = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken,
            StepSeq = 1, StageId = P.Design, Receipt = Ok(P.Design),
        }, default));
        late.StatusCode.Should().Be(409);
    }

    [Test]
    public async Task Another_tenant_seat_or_pool_gets_404_for_a_child_and_the_child_keeps_running()
    {
        var (_, child) = await SpawnCodingChildAsync();

        foreach (var caller in new[] { Caller(tenant: "tenant-b"), Caller(seat: "seat-2") })
        {
            var refused = await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId, caller), default));
            refused.StatusCode.Should().Be(404);
            refused.Error.Should().Be("unknown_instance");
        }

        using (var scope = _provider.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var saas = new ElsaBrainCellBridgeService(
                sp.GetRequiredService<IWorkflowRuntime>(), sp.GetRequiredService<IBookmarkStore>(),
                sp.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>(),
                sp.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionStore>(), sp.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>(),
                new BrainCellOptions { Enabled = true, Pool = CellPool.Saas, CellId = "saas-cell-1", Key = new byte[32], PackVersion = "x" },
                new BrainCellInstanceLocks(), NullLogger<ElsaBrainCellBridgeService>.Instance);
            (await saas.CancelAsync(Cancel(child.ElsaInstanceId), default)).StatusCode.Should().Be(404);
        }

        (await Bridge(b => b.CancelAsync(Cancel("no-such-instance"), default))).StatusCode.Should().Be(404);
        (await StoredStateAsync(child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        Child(child).Decision.Should().BeOfType<InternalCellDecision.Execute>();
        (await NextAsync(Child(child), P.Design, Ok(P.Design))).Decision.Should().BeOfType<InternalCellDecision.Execute>();
    }

    [Test]
    public async Task Cancelling_a_child_twice_answers_the_same_halt_and_records_one_cancel()
    {
        var (_, child) = await SpawnCodingChildAsync();

        var first = await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId), default));
        var second = await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId), default));

        second.Ok.Should().BeTrue(second.Error);
        second.Value!.Decision.Should().BeEquivalentTo(first.Value!.Decision);
        second.Value.BookmarkToken.Should().Be(first.Value.BookmarkToken);
        (await EventsAsync(child.ElsaInstanceId)).Count(e => e.Kind == DesktopRunEventKinds.Cancelled).Should().Be(1);
    }

    [Test]
    public async Task Cancelling_a_child_that_already_completed_answers_its_final_state()
    {
        var (_, child) = await SpawnCodingChildAsync();
        var c = await RunCodingChildToCompleteAsync(child);
        var done = c.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject;

        var cancel = await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId), default));

        cancel.Ok.Should().BeTrue(cancel.Error);
        cancel.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>().Which.Should().BeEquivalentTo(done);
        cancel.Value.BookmarkToken.Should().Be(c.BookmarkToken);
        (await EventsAsync(child.ElsaInstanceId)).Should().NotContain(e => e.Kind == DesktopRunEventKinds.Cancelled);
    }

    [Test]
    public async Task A_coding_child_whose_commit_was_denied_pauses_the_parent_with_that_question_instead_of_starting_again_at_design()
    {
        var (parent, child) = await SpawnCodingChildAsync();
        var c = Child(child);
        c = await NextAsync(c, P.Design, Ok(P.Design));
        c = await NextAsync(c, P.Red, Red());
        // The green step's commit is denied: the child ends escalated at green.
        c = await NextAsync(c, P.Green, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = true, ActionOutcome = ActionOutcome.Denied,
            Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = RedSha },
        });
        c.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("action_denied");

        var fanIn = await FanInAsync(parent, child, ChildOutcome.Escalated);

        fanIn.Ok.Should().BeTrue(fanIn.Error);
        var wait = fanIn.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>(
            "an escalated child must not silently restart the coding work at design").Subject.Wait;
        (wait.Kind, wait.ReasonCode, wait.ActionKey).Should().Be((HumanWaitKind.ActionApproval, "action_denied", "commit"));
        wait.Options.Select(o => o.Id).Should().Equal("approve", "retry", "abort");
        foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
            (await AnswerAsync(fanIn.Value!, "approve", by)).Error.Should().Be("approval_requires_user", "also without marked_answers");
        (await StoredStateAsync(parent.ElsaInstanceId)).Status.Should().NotBe(WorkflowStatus.Finished);
    }

    [Test]
    public async Task After_a_child_is_cancelled_the_parent_fan_in_takes_it_as_halted_and_does_not_hang()
    {
        var (parent, child) = await SpawnCodingChildAsync();
        (await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId), default))).Ok.Should().BeTrue();

        // Claiming any other outcome for the cancelled child is refused.
        (await FanInAsync(parent, child, ChildOutcome.Completed)).Error.Should().Be("child_outcome_mismatch");

        var fanIn = await FanInAsync(parent, child, ChildOutcome.Halted);
        fanIn.Ok.Should().BeTrue(fanIn.Error);
        var reason = fanIn.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason;
        (reason.Code, reason.Message).Should().Be((HaltCode.Cancelled, "Cancelled by the user. That stopped the whole issue."));
        (await StoredStateAsync(parent.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task Cancelling_the_parent_cancels_its_unfinished_children_and_both_answer_cancelled_after()
    {
        var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, Context(), labels: new() { "fanout:2" }), default));
        var parent = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var children = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(2);
        // One child already finished on its own: the cascade leaves it as it ended.
        var completed = await RunCodingChildToCompleteAsync(children[0]);

        var cancelled = await Bridge(b => b.CancelAsync(Cancel(parent.ElsaInstanceId), default));

        cancelled.Ok.Should().BeTrue(cancelled.Error);
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        (await StoredStateAsync(parent.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);

        var open = children[1];
        (await StoredStateAsync(open.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        (await EventsAsync(open.ElsaInstanceId)).Single(e => e.Kind == DesktopRunEventKinds.Cancelled)
            .ReasonCode.Should().Be("parent_cancelled");
        (await EventsAsync(children[0].ElsaInstanceId)).Should().NotContain(e => e.Kind == DesktopRunEventKinds.Cancelled);

        // Desktop then cancels each child it held (orphan clean-up): each answers its final state.
        (await Bridge(b => b.CancelAsync(Cancel(open.ElsaInstanceId), default))).Value!.Decision
            .Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        (await Bridge(b => b.CancelAsync(Cancel(children[0].ElsaInstanceId), default))).Value!.Decision
            .Should().BeOfType<InternalCellDecision.Complete>();
        completed.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        (await Bridge(b => b.CancelAsync(Cancel(parent.ElsaInstanceId), default))).Value!.Decision
            .Should().BeOfType<InternalCellDecision.Halt>();
        (await ActiveAsync()).Runs.Should().BeEmpty();
    }

    [Test]
    public async Task Active_says_what_each_child_of_a_fan_out_is_doing()
    {
        var (parent, child) = await SpawnCodingChildAsync();

        var run = (await ActiveAsync()).Runs.Should().ContainSingle("a child is listed under its parent, not on its own").Subject;
        run.ElsaInstanceId.Should().Be(parent.ElsaInstanceId);
        run.WaitingFor.Should().Be("children");
        run.ChildInstanceIds.Should().Equal(child.ElsaInstanceId);
        run.ChildStates.Should().ContainSingle().Which.Should()
            .BeEquivalentTo(new { ChildRunId = child.ElsaInstanceId, State = ChildRunState.Running, Target = (string?)null });
        var listed = run.Children.Should().ContainSingle().Subject;
        (listed.ElsaInstanceId, listed.BookmarkToken, listed.StageId).Should().Be((child.ElsaInstanceId, child.BookmarkToken, P.Design));

        await RunCodingChildToCompleteAsync(child);
        run = (await ActiveAsync()).Runs.Single();
        run.ChildInstanceIds.Should().Equal(child.ElsaInstanceId);
        run.ChildStates.Should().BeEmpty("the child has finished");
    }

    [Test]
    public async Task Cancelling_a_root_that_already_finished_answers_its_final_state()
    {
        var (parent, child) = await SpawnCodingChildAsync();
        (await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId), default))).Ok.Should().BeTrue();
        var escalated = (await FanInAsync(parent, child, ChildOutcome.Halted)).Value!;

        var cancel = await Bridge(b => b.CancelAsync(Cancel(parent.ElsaInstanceId), default));

        cancel.Ok.Should().BeTrue(cancel.Error);
        cancel.Value!.Decision.Should().BeEquivalentTo(escalated.Decision);
        cancel.Value.BookmarkToken.Should().Be(escalated.BookmarkToken);
    }

    [Test]
    public async Task A_child_whose_cancel_stopped_half_way_counts_as_halted_at_fan_in()
    {
        var (parent, child) = await SpawnCodingChildAsync();
        await ElsaCancelOnlyAsync(child.ElsaInstanceId);

        var fanIn = await FanInAsync(parent, child, ChildOutcome.Halted);

        fanIn.Ok.Should().BeTrue(fanIn.Error);
        var reason = fanIn.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>("it was stopped, as after a whole cancel").Which.Reason;
        (reason.Code, reason.Message).Should().Be((HaltCode.Cancelled, "A part was cancelled. That stopped the whole issue."));
    }

    /// <summary>A success whose fixed words say otherwise, or that carries one nobody knows here, moves nothing on.</summary>
    [TestCase("step.failed", false)]
    [TestCase("git_action.commit_lost", false)]
    [TestCase("git_action.no_remote; step.failed", false)]
    [TestCase("git_action.a_new_word", false)]
    [TestCase("cancelled", false)]
    [TestCase("unsupported; pushed", false)]
    [TestCase("The design is done.; skipped", false)]
    [TestCase("git_action.no_remote", true)]
    [TestCase("git_action.local_branch_ready; output_invalid", true)]
    [TestCase("The design is in step.failed form.", true)]
    public async Task A_success_that_its_own_words_deny_is_none(string notes, bool goesOn)
    {
        var coding = await StartAsync();
        coding = await NextAsync(coding, P.Design, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, Notes = notes, Coding = new CodingReceipt { Checks = AllDone(P.Design) },
        });
        GoesOn(coding, P.Design, P.Red);

        var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, Context(), labels: new() { "tamma:docs" }), default));
        var cycle = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded, Notes = notes });
        GoesOn(cycle, C.Plan, C.Implement);

        // Not on means the same step again, or a question to the person about it.
        void GoesOn(InternalCellDirectiveResponse r, string stage, string following)
        {
            if (!goesOn && r.Decision is InternalCellDecision.AwaitHuman asked) asked.Wait.WaitId.Should().StartWith($"wait-{stage}-");
            else Execute(r, goesOn ? following : stage);
        }
    }

    [Test]
    public async Task A_parent_cancel_finishes_a_child_whose_cancel_stopped_half_way()
    {
        var (parent, child) = await SpawnCodingChildAsync();
        await ElsaCancelOnlyAsync(child.ElsaInstanceId);

        (await Bridge(b => b.CancelAsync(Cancel(parent.ElsaInstanceId), default))).Ok.Should().BeTrue();

        (await EventsAsync(child.ElsaInstanceId)).Single(e => e.Kind == DesktopRunEventKinds.Cancelled)
            .ReasonCode.Should().Be("parent_cancelled");
        (await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId), default))).Value!.Decision
            .Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
    }

    [Test]
    public async Task A_child_with_no_recorded_seat_cannot_be_cancelled_by_an_empty_seat()
    {
        var (_, child) = await SpawnCodingChildAsync();
        using (var scope = _provider.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(child.ElsaInstanceId);
            var state = await client.ExportStateAsync();
            state.Properties[ElsaBrainCellBridgeService.PropSeat] = string.Empty;
            await client.ImportStateAsync(state);
        }

        var refused = await Bridge(b => b.CancelAsync(Cancel(child.ElsaInstanceId, Caller(seat: "")), default));

        refused.StatusCode.Should().Be(404);
        (await StoredStateAsync(child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    /// <summary>What a cancel leaves when it stops after Elsa cancelled the instance, before the bridge marked it.</summary>
    private async Task ElsaCancelOnlyAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        await client.CancelAsync();
        var state = await client.ExportStateAsync();
        state.Status.Should().Be(WorkflowStatus.Finished);
        state.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
    }

    private async Task<(InternalCellDirectiveResponse Parent, InternalChildSpawn Child)> SpawnCodingChildAsync()
    {
        var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, Context(), labels: new() { "tamma:feature" }), default));
        start.Ok.Should().BeTrue(start.Error);
        var parent = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        child.WorkflowId.Should().Be(P.WorkflowId);
        return (parent, child);
    }

    private async Task<InternalCellDirectiveResponse> RunCodingChildToCompleteAsync(InternalChildSpawn child)
    {
        var c = Child(child);
        c = await NextAsync(c, P.Design, Ok(P.Design));
        c = await NextAsync(c, P.Red, Red());
        c = await NextAsync(c, P.Green, Green());
        c = await NextAsync(c, P.Refactor, Refactor());
        c = await NextAsync(c, P.Verify, Verify());
        return await NextAsync(c, P.SelfReview, Ok(P.SelfReview, approved: true));
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> FanInAsync(
        InternalCellDirectiveResponse parent, InternalChildSpawn child, ChildOutcome outcome)
        => Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = parent.ElsaInstanceId, BookmarkToken = parent.BookmarkToken,
            StepSeq = 2, StageId = C.Implement, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Children = new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = outcome } },
        }, default));

    private async Task<List<RunEventDto>> EventsAsync(string instanceId)
    {
        var result = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = instanceId,
        }, default));
        result.Ok.Should().BeTrue(result.Error);
        return result.Value!.Events;
    }

    private async Task<Elsa.Workflows.State.WorkflowState> StoredStateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        return await client.ExportStateAsync();
    }

    private static InternalCellCancelRequest Cancel(string instanceId, InternalCaller? caller = null)
        => new() { RunId = "run", Caller = caller ?? Caller(), ElsaInstanceId = instanceId };

    // ── helpers ─────────────────────────────────────────────────────────

    private static RunContext Context() => new() { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", Origin = RunOrigin.Chat };

    private static InternalCaller Caller(string tenant = Tenant, string seat = Seat)
        => new() { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest Start(
        string workflowId, RunContext? context = null, string protocol = "v2", string title = "Add CSV export", List<string>? labels = null, bool marked = false, string? capability = null) => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = title, Summary = "Export the orders list as CSV.", Labels = labels ?? new() },
        ProtocolVersion = protocol,
        RunContext = context,
        Capabilities = marked ? new() { BrainCellCapabilities.MarkedAnswers } : capability is null ? null : new() { capability },
    };

    private async Task<InternalCellDirectiveResponse> StartAsync()
    {
        var result = await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context()), default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    /// <summary>Answers the question <paramref name="asked"/> is waiting on.</summary>
    private Task<BrainCellResult<InternalCellDirectiveResponse>> AnswerAsync(InternalCellDirectiveResponse asked, string choice, AnsweredBy? by, string? answer = null)
        => Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = asked.ElsaInstanceId, BookmarkToken = asked.BookmarkToken,
            WaitId = asked.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId, Choice = choice, Answer = answer, AnsweredBy = by,
        }, default));

    private static InternalCellDirectiveResponse Child(InternalChildSpawn child) => new()
    {
        ElsaInstanceId = child.ElsaInstanceId,
        BookmarkToken = child.BookmarkToken,
        WorkflowVersion = "x",
        PackVersion = "x",
        Decision = new InternalCellDecision.Execute(child.Step),
    };

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private async Task<ActiveRunsResponse> ActiveAsync(string? threadId = null)
    {
        var result = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(), ThreadId = threadId }, default));
        result.Ok.Should().BeTrue($"active failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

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

    private static InternalStep Execute(InternalCellDirectiveResponse r, string stage)
    {
        var step = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = $"ran the project's command for {id}: ok" }).ToList();

    private static StepReceipt Ok(string stage, bool? approved = null, DocumentKind? docs = null) => new()
    {
        Status = ReceiptStatus.Succeeded,
        ReviewApproved = approved,
        Documents = docs is { } k ? new() { new DocumentSummary { Kind = k, Sha256 = new string('e', 64), ByteLen = 5 } } : new(),
        Coding = new CodingReceipt { Checks = AllDone(stage) },
    };

    private static StepReceipt Red(int written = 3, int? failed = null) => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = false,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
        Coding = new CodingReceipt
        {
            Checks = AllDone(P.Red), TestsWritten = written, TestsFailed = failed ?? written,
            FailReason = P.FailAssertion, RedTestsSha256 = RedSha,
        },
    };

    private static StepReceipt Green() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = RedSha },
    };

    private static StepReceipt Refactor() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Refactor), RedTestsSha256 = RedSha },
    };

    /// <summary>
    /// A verify receipt. <paramref name="lint"/> <c>null</c> is what the Desktop client sends on a
    /// project with no confirmed lint command: no lint_passed, and the lint check marked n/a.
    /// </summary>
    private static StepReceipt Verify(bool? lint = true) => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = lint,
        Coding = new CodingReceipt
        {
            Checks = AllDone(P.Verify).Select(c => c.Id != "lint" ? c
                : lint is null ? new CodingCheck { Id = "lint", Status = P.StatusNotApplicable, Evidence = "no confirmed lint command" }
                : lint == false ? new CodingCheck { Id = "lint", Status = P.StatusFailed, Evidence = "lint failed" }
                : c).ToList(),
        },
    };
}
