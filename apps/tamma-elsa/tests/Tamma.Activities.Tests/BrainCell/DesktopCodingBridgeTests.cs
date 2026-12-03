using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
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
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);

        await new WorkflowSeeder(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<IConfiguration>(),
            NullLogger<WorkflowSeeder>.Instance,
            _provider.GetRequiredService<BrainCellOptions>(),
            _provider.GetRequiredService<WorkflowSeedReadiness>()).SeedAllAsync();
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public void Desktop_coding_is_registered_as_a_desktop_only_root_and_a_child_and_is_seeded_everywhere()
    {
        ElsaBrainCellBridgeService.RootWorkflows.Should().ContainKey(P.WorkflowId);
        ElsaBrainCellBridgeService.DesktopOnlyRoots.Should().Contain(P.WorkflowId);
        ElsaBrainCellBridgeService.ChildWorkflows.Should().ContainKey(P.WorkflowId);
        WorkflowSeeder.SeededWorkflowsFor(desktopCell: false).Should().ContainSingle(w => w is DesktopCodingWorkflow);
        WorkflowSeeder.SeededWorkflowsFor(desktopCell: true).Should().ContainSingle(w => w is DesktopCodingWorkflow);
        WorkflowSeeder.CodeSeededWorkflowTypes.Should().Contain(typeof(DesktopCodingWorkflow));
        DesktopRunRetention.DefinitionIds.Should().Contain(P.WorkflowId);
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
    public async Task A_coding_child_that_needs_debug_escalates_and_the_parent_reports_the_child_did_not_complete()
    {
        var start = await Bridge(b => b.StartAsync(Start(C.RootWorkflowId), default));
        var r = await NextAsync(start.Value!, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        var c = Child(child);
        c = await NextAsync(c, P.Design, Ok(P.Design));
        c = await NextAsync(c, P.Red, Red());
        for (var i = 0; i < P.DefaultMaxGreenAttempts; i++)
            c = await NextAsync(c, P.Green, new StepReceipt { Status = ReceiptStatus.Failed });
        c.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("needs_debug");

        var fanIn = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            StepSeq = 2, StageId = C.Implement, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            Children = new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Escalated } },
        }, default));
        fanIn.Value!.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("child_not_completed");
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static RunContext Context() => new() { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", Origin = RunOrigin.Chat };

    private static InternalCaller Caller() => new() { TenantId = Tenant, SeatId = Seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest Start(
        string workflowId, RunContext? context = null, string protocol = "v2", string title = "Add CSV export", List<string>? labels = null) => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = title, Summary = "Export the orders list as CSV.", Labels = labels ?? new() },
        ProtocolVersion = protocol,
        RunContext = context,
    };

    private async Task<InternalCellDirectiveResponse> StartAsync()
    {
        var result = await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context()), default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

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

    private static StepReceipt Verify() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Verify) },
    };
}
