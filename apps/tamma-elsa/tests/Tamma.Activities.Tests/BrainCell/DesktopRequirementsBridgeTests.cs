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
using P = Tamma.ElsaServer.BrainCell.DesktopRequirementsPolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// <c>desktop-requirements</c>, <c>run_context</c>, <c>/workflows/active</c> and <c>/workflows/cancel</c>
/// on the real Elsa runtime (in-memory stores, definitions seeded exactly as production does).
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopRequirementsBridgeTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";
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
    public async Task Start_binds_the_run_context_and_returns_it_on_every_directive_and_event()
    {
        var r = await StartAsync(Context(thread: "thread-1"));
        Execute(r, P.Assess);
        r.RunContext.Should().BeEquivalentTo(Context(thread: "thread-1"));

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId,
        }, default));
        events.Value!.RunContext!.ThreadId.Should().Be("thread-1");
        events.Value.Events.Select(e => e.Kind).Should().ContainInOrder(
            DesktopRunEventKinds.RunStarted, DesktopRunEventKinds.ContextBound, DesktopRunEventKinds.StageChanged);
        events.Value.Events.Single(e => e.Kind == DesktopRunEventKinds.ContextBound).Origin.Should().Be("chat");

        // The cell keeps a fixed marker, not the request.
        var stored = await StoredStateAsync(r.ElsaInstanceId);
        stored.Properties[ElsaBrainCellBridgeService.PropIssueJson].ToString().Should().NotContain("private-request");

        r = await NextAsync(r, P.Assess, Verdict(P.VerdictProceed));
        r.RunContext!.DeviceId.Should().Be("dev-1");
    }

    [Test]
    public async Task Issue_cycle_also_carries_the_run_context()
    {
        var start = await Bridge(b => b.StartAsync(Start(DesktopCyclePolicy.RootWorkflowId, Context(origin: RunOrigin.Issue)), default));
        start.Ok.Should().BeTrue(start.Error);
        start.Value!.RunContext!.Origin.Should().Be(RunOrigin.Issue);

        var active = await ActiveAsync(Caller());
        active.Runs.Should().ContainSingle().Which.StageLabel.Should().Be("Planning");
    }

    [Test]
    public async Task Active_returns_the_waiting_run_with_the_same_questions_after_a_restart_and_the_run_resumes()
    {
        var r = await StartAsync(Context(thread: "thread-7"));
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictClarify));
        r = await NextAsync(r, P.Ask, Questions(("Which users can export?", new[] { "Admins", "Everyone" })));
        var asked = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        asked.ActionKey.Should().BeNull();
        asked.Questions!.Should().ContainSingle().Which.Options.Should().Equal("Admins", "Everyone");

        // The Desktop app restarts: a fresh client, same seat, knows only its device and thread.
        var active = await ActiveAsync(Caller(), deviceId: "dev-1", threadId: "thread-7");
        var run = active.Runs.Should().ContainSingle().Subject;
        run.ElsaInstanceId.Should().Be(r.ElsaInstanceId);
        run.WorkflowId.Should().Be(P.WorkflowId);
        run.StageId.Should().Be(P.Ask);
        run.StageLabel.Should().Be("Waiting for your answers");
        run.WaitingFor.Should().Be("human");
        run.Round.Should().Be(1);
        run.BookmarkToken.Should().Be(r.BookmarkToken);
        run.RunContext!.ThreadId.Should().Be("thread-7");
        run.StartedAtMs.Should().BePositive();
        run.UpdatedAtMs.Should().BeGreaterThanOrEqualTo(run.StartedAtMs);
        var wait = run.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.WaitId.Should().Be(asked.WaitId);
        wait.Questions!.Select(q => (q.Id, q.Text)).Should().Equal(asked.Questions!.Select(q => (q.Id, q.Text)));
        wait.Options.Select(o => o.Id).Should().Equal(P.ChoiceAnswer, P.ChoiceProceed, P.ChoiceEscalate);

        // Other threads see nothing; the run did not restart.
        (await ActiveAsync(Caller(), threadId: "thread-8")).Runs.Should().BeEmpty();

        // Resume from what /active returned. The answer text stays on the computer.
        var resumed = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = run.RunId, Caller = Caller(), ElsaInstanceId = run.ElsaInstanceId, BookmarkToken = run.BookmarkToken,
            WaitId = wait.WaitId, Choice = P.ChoiceAnswer, Answer = "private-answer", AnsweredBy = AnsweredBy.User,
        }, default));
        resumed.Ok.Should().BeTrue(resumed.Error);
        r = resumed.Value!;
        Execute(r, P.Incorporate).Brief.Should().NotContain("private-answer");

        r = await NextAsync(r, P.Incorporate, NewQuestions(false));
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictClarify)); // no new question → write on assumptions
        Execute(r, P.Write).Brief.Should().Contain("assumption");
        r = await NextAsync(r, P.Write, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('c', 64), ByteLen = 99, Summary = "private-doc" } },
        });
        var approve = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        approve.StageId.Should().Be(P.Approve);
        approve.ActionKey.Should().Be("doc.accept.acceptance_criteria");
        approve.Assumed.Should().BeTrue();
        approve.AssumptionReason.Should().Be("no_new_questions");
        var approveWire = BrainCellWire.Serialize(r);
        approveWire.Should().Contain("\"action_key\":\"doc.accept.acceptance_criteria\"");
        approveWire.Should().Contain("\"assumed\":true");
        approveWire.Should().Contain("\"assumption_reason\":\"no_new_questions\"");

        var activeApprove = (await ActiveAsync(Caller(), deviceId: "dev-1", threadId: "thread-7")).Runs.Should().ContainSingle().Subject;
        var activeWait = activeApprove.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        activeWait.ActionKey.Should().Be("doc.accept.acceptance_criteria");
        activeWait.Assumed.Should().BeTrue();
        activeWait.AssumptionReason.Should().Be("no_new_questions");

        r = await RespondAsync(r, approve.WaitId, P.ChoiceApprove);
        var body = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!;
        body.Document!.Sha256.Should().Be(new string('c', 64));
        body.Document.Summary.Should().BeEmpty();
        body.Assumed.Should().BeTrue();
        body.NextWorkflowId.Should().Be(DesktopCyclePolicy.RootWorkflowId);
        BrainCellWire.Serialize(r).Should().NotContain("private-");

        (await ActiveAsync(Caller())).Runs.Should().BeEmpty("a finished run is not active");
    }

    [Test]
    public async Task Approve_answered_by_auto_records_auto_in_run_events()
    {
        var r = await StartAsync(Context(thread: "thread-auto"));
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictProceed));
        r = await NextAsync(r, P.Write, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 42 } },
        });
        var approve = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        approve.StageId.Should().Be(P.Approve);
        approve.ActionKey.Should().Be("doc.accept.acceptance_criteria");
        approve.Assumed.Should().BeNull();
        approve.AssumptionReason.Should().BeNull();

        r = await RespondAsync(r, approve.WaitId, P.ChoiceApprove, AnsweredBy.Auto);
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId,
        }, default));
        events.Ok.Should().BeTrue(events.Error);
        var resumed = events.Value!.Events.Single(e => e.Kind == DesktopRunEventKinds.Resumed);
        resumed.Choice.Should().Be(P.ChoiceApprove);
        resumed.AnsweredBy.Should().Be(AnsweredBy.Auto);
    }

    [TestCase(true, "auto")]
    [TestCase(false, null)]
    public async Task A_client_with_marked_answers_leaves_a_risky_approval_to_the_person(bool keepsExisting, string? approves)
    {
        var started = await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(thread: "thread-m"), marked: true), default));
        var r = await NextAsync(started.Value!, P.Assess, Verdict(P.VerdictProceed));
        r = await NextAsync(r, P.Write, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 42 } },
            Assumptions = new() { new Assumption { Description = "Sorts by date", KeepsExisting = keepsExisting } },
        });
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Options.Select(o => (o.Id, o.Orchestrator)).Should().Equal((P.ChoiceApprove, keepsExisting), (P.ChoiceChange, true));
        (await ActiveAsync(Caller(), threadId: "thread-m")).Runs.Single().Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Which.Wait.Options.Should().BeEquivalentTo(wait.Options);

        Task<BrainCellResult<InternalCellDirectiveResponse>> Try(AnsweredBy? by) => Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = wait.WaitId, Choice = P.ChoiceApprove, AnsweredBy = by,
        }, default));
        (await Try(null)).Error.Should().Be("approval_requires_user", "nobody said who answered");
        if (approves is null) (await Try(AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        (await Try(approves is null ? AnsweredBy.User : AnsweredBy.Auto)).Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task Escalate_with_no_rounds_left_marks_approve_wait_as_assumed_on_wire_and_active()
    {
        var r = await StartAsync(Context(thread: "thread-esc"));
        for (var round = 1; round <= P.DefaultMaxRounds; round++)
        {
            r = await NextAsync(r, P.Assess, Verdict(P.VerdictClarify));
            r = await NextAsync(r, P.Ask, Questions(($"Question {round}?", new[] { "A", "B" })));
            var asked = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            r = await RespondAsync(r, asked.WaitId, P.ChoiceAnswer);
            r = await NextAsync(r, P.Incorporate, NewQuestions(true));
        }

        // Round cap reached: VerdictEscalate routes to write on stated assumptions.
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictEscalate));
        Execute(r, P.Write).Brief.Should().Contain("assumption");
        r = await NextAsync(r, P.Write, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('e', 64), ByteLen = 50 } },
        });

        var approve = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        approve.StageId.Should().Be(P.Approve);
        approve.ActionKey.Should().BeNull("a person was needed and none has answered, so no automation level covers it");
        approve.Assumed.Should().BeTrue();
        approve.AssumptionReason.Should().Be("round_cap");

        var active = (await ActiveAsync(Caller(), deviceId: "dev-1", threadId: "thread-esc")).Runs.Should().ContainSingle().Subject;
        var activeWait = active.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        activeWait.Assumed.Should().BeTrue();
        activeWait.AssumptionReason.Should().Be("round_cap");
    }

    [Test]
    public async Task Active_from_another_seat_or_tenant_gets_nothing()
    {
        await StartAsync(Context());
        (await ActiveAsync(Caller())).Runs.Should().ContainSingle();
        (await ActiveAsync(Caller(seat: "seat-2"))).Runs.Should().BeEmpty();
        (await ActiveAsync(Caller(tenant: "tenant-b"))).Runs.Should().BeEmpty();
    }

    [Test]
    public async Task Automated_proceed_is_refused_on_requirements_ask_wait()
    {
        var r = await StartAsync(Context());
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictClarify));
        r = await NextAsync(r, P.Ask, Questions(("Which output format?", new[] { "CSV", "JSON" })));
        var askWait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Automation / orchestrator must not skip questions and grant itself user_skipped.
        var autoProceed = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = askWait.WaitId, Choice = P.ChoiceProceed, AnsweredBy = AnsweredBy.Auto,
        }, default));
        autoProceed.Ok.Should().BeFalse();
        autoProceed.StatusCode.Should().Be(400);
        autoProceed.Error.Should().Be("proceed_requires_user");

        // The wait stays open for the person, who can still choose proceed and get user_skipped.
        r = await RespondAsync(r, askWait.WaitId, P.ChoiceProceed, AnsweredBy.User);
        Execute(r, P.Write);
        r = await NextAsync(r, P.Write, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Plan, Sha256 = new string('c', 64), ByteLen = 512 } },
        });
        var approveWait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        approveWait.Assumed.Should().BeTrue();
        approveWait.AssumptionReason.Should().Be("user_skipped");
    }

    [Test]
    public async Task Cancel_ends_the_run_for_the_owning_seat_only()
    {
        var r = await StartAsync(Context());
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictClarify));
        r = await NextAsync(r, P.Ask, Questions(("What should it do?", Array.Empty<string>())));

        var other = await Bridge(b => b.CancelAsync(Cancel(r, Caller(seat: "seat-2")), default));
        other.StatusCode.Should().Be(404);

        var cancelled = await Bridge(b => b.CancelAsync(Cancel(r, Caller()), default));
        cancelled.Ok.Should().BeTrue(cancelled.Error);
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        cancelled.Value.BookmarkToken.Should().Be("done:" + r.ElsaInstanceId);

        // Idempotent, gone from /active, and a late answer to the old wait only hears how the run ended.
        (await Bridge(b => b.CancelAsync(Cancel(r, Caller()), default))).Value!.Decision
            .Should().BeOfType<InternalCellDecision.Halt>();
        (await ActiveAsync(Caller())).Runs.Should().BeEmpty();
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var late = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            WaitId = wait.WaitId, Choice = P.ChoiceAnswer,
        }, default));
        late.Ok.Should().BeTrue(late.Error);
        late.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        late.Value.EndedByCell.Should().BeTrue();

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId,
        }, default));
        events.Value!.Events.Select(e => e.Kind).Should().ContainInOrder(DesktopRunEventKinds.Cancelled, DesktopRunEventKinds.RunFinished);
        events.Value.Events.Last().Outcome.Should().Be("cancelled");
        events.Value.Events.Should().NotContain(e => e.Choice == P.ChoiceAnswer, "the late answer changes nothing");
    }

    [TestCase("/Users/me/code/app")]
    [TestCase("C:\\code\\app")]
    [TestCase("~/code")]
    [TestCase("../app")]
    [TestCase(".hidden")]
    [TestCase("file:app")]
    public async Task Path_like_project_id_is_refused(string projectId)
    {
        var result = await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(project: projectId)), default));
        result.StatusCode.Should().Be(400);
        result.Error.Should().Be(RunContextRules.InvalidCode);

        var active = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(), ProjectId = projectId }, default));
        active.StatusCode.Should().Be(400);
    }

    [Test]
    public async Task Requirements_needs_a_valid_run_context_and_protocol_v2()
    {
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, null), default))).StatusCode.Should().Be(400);
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(thread: "bad thread")), default))).StatusCode.Should().Be(400);
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(thread: new string('t', 129))), default))).StatusCode.Should().Be(400);
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(), protocol: "v1"), default))).StatusCode.Should().Be(422);
        // An opaque project id is fine.
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, Context(project: "prj_01HX-app.v2")), default))).Ok.Should().BeTrue();
    }

    [Test]
    public async Task A_saas_cell_refuses_desktop_requirements()
    {
        using var scope = _provider.CreateScope();
        var sp = scope.ServiceProvider;
        var saas = new ElsaBrainCellBridgeService(
            sp.GetRequiredService<IWorkflowRuntime>(), sp.GetRequiredService<IBookmarkStore>(),
            sp.GetRequiredService<IWorkflowInstanceStore>(),
            sp.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionStore>(), sp.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>(),
            new BrainCellOptions { Enabled = true, Pool = CellPool.Saas, CellId = "saas-cell-1", Key = new byte[32], PackVersion = "x" },
            new BrainCellInstanceLocks(), NullLogger<ElsaBrainCellBridgeService>.Instance);
        var result = await saas.StartAsync(Start(P.WorkflowId, Context()), default);
        result.StatusCode.Should().Be(404);
        result.Error.Should().Be("unknown_workflow");
    }

    [Test]
    public async Task A_start_replay_from_another_seat_is_a_conflict_not_a_replay()
    {
        var request = Start(P.WorkflowId, Context());
        (await Bridge(b => b.StartAsync(request, default))).Ok.Should().BeTrue();
        var other = new InternalCellStartRequest
        {
            RunId = request.RunId, Caller = Caller(seat: "seat-2"), WorkflowId = request.WorkflowId,
            Issue = request.Issue, ProtocolVersion = "v2", RunContext = Context(),
        };
        var replay = await Bridge(b => b.StartAsync(other, default));
        replay.StatusCode.Should().Be(409);
        replay.Error.Should().Be("run_id_conflict");
    }

    [Test]
    public async Task Active_lists_fan_out_children_with_their_steps_and_cancel_stops_them()
    {
        var start = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-fan", Caller = Caller(), WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = "Fan out", Labels = new() { "fanout:2" } },
            ProtocolVersion = "v2", RunContext = Context(),
        }, default));
        start.Ok.Should().BeTrue(start.Error);
        var spawned = await NextAsync(start.Value!, "plan", new StepReceipt { Status = ReceiptStatus.Succeeded });
        spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>();

        // The client lost that response and restarted: /active still names each child's step.
        var run = (await ActiveAsync(Caller())).Runs.Should().ContainSingle().Subject;
        run.WaitingFor.Should().Be("children");
        run.Children.Should().HaveCount(2).And.OnlyContain(c => c.WaitingFor == "step" && c.Decision is InternalCellDecision.Execute);

        var cancelled = await Bridge(b => b.CancelAsync(Cancel(spawned, Caller()), default));
        cancelled.Ok.Should().BeTrue(cancelled.Error);
        foreach (var child in run.Children!)
            (await StoredStateAsync(child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    /// <summary>
    /// The person says "no preference" to a question: Tamma's choice is an assumption from there to the
    /// reviewer, never an answer. JSON on the wire, as a client sends it.
    /// </summary>
    [Test]
    public async Task A_no_preference_answer_is_an_assumption_from_the_requirements_to_the_reviewer()
    {
        var r = await StartAsync(Context(thread: "thread-np"));
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictClarify));
        r = await NextAsync(r, P.Ask, Questions(("Which separator?", new[] { "Comma", "No preference" })));
        var asked = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        BrainCellWire.Serialize(r).Should().NotContain("\"assumptions\"", "nothing was assumed yet");
        System.Text.Json.Nodes.JsonNode.Parse(BrainCellWire.Serialize(r))!["decision"]!["body"]!["questions"]!.AsArray().Single()!.AsObject()
            .Select(k => k.Key).Should().BeEquivalentTo("id", "text", "options");
        r = await RespondAsync(r, asked.WaitId, P.ChoiceAnswer);
        r = await NextAsync(r, P.Incorporate, Wire("""
            {"status":"succeeded","requirements":{"new_questions":false},"assumptions":[
              {"about":"separator","ask_id":"r1q1","chose":"comma","keeps_existing":true,"why":"today's exports use it"},
              {"about":"header row","chose":"add one","keeps_existing":false,"changes":"exports had no header","why":"the importer needs it"}]}
            """));
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictProceed));
        r = await NextAsync(r, P.Write, Document());

        var approve = System.Text.Json.Nodes.JsonNode.Parse(BrainCellWire.Serialize(r))!["decision"]!["body"]!;
        approve["stage_id"]!.GetValue<string>().Should().Be(P.Approve);
        approve["assumptions"]!.AsArray().Select(a => a!["about"]!.GetValue<string>()).Should().Equal("separator", "header row");
        approve["question"]!.GetValue<string>().Should().Contain("header row").And.NotContain("separator", "only a change of existing behaviour is called out");
        approve["questions"].Should().BeNull("an assumption is not an answer to a question");

        // A restarted client gets the same approval.
        var active = (await ActiveAsync(Caller(), threadId: "thread-np")).Runs.Should().ContainSingle().Subject;
        BrainCellWire.Serialize(active.Decision!).Should().Contain("\"about\":\"header row\"");

        r = await RespondAsync(r, approve["wait_id"]!.GetValue<string>(), P.ChoiceApprove);
        var accepted = System.Text.Json.Nodes.JsonNode.Parse(BrainCellWire.Serialize(r))!["decision"]!["body"]!["assumptions"]!;
        accepted.AsArray().Should().HaveCount(2);

        // The client starts the work with the request and what was assumed.
        var issue = new System.Text.Json.Nodes.JsonObject
        {
            ["title"] = "CSV export", ["summary"] = "ORIGINAL-REQUEST export orders as CSV",
            ["labels"] = new System.Text.Json.Nodes.JsonArray("tamma:docs"), ["assumptions"] = accepted.DeepClone(),
        };
        var start = Start(DesktopCyclePolicy.RootWorkflowId, Context(thread: "thread-np"));
        var cycle = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = start.RunId, Caller = start.Caller, WorkflowId = start.WorkflowId, ProtocolVersion = "v2", RunContext = start.RunContext,
            Issue = BrainCellWire.Deserialize<IssueContext>(issue.ToJsonString()),
        }, default));
        cycle.Ok.Should().BeTrue(cycle.Error);
        r = await NextAsync(cycle.Value!, DesktopCyclePolicy.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        r = await NextAsync(r, DesktopCyclePolicy.Implement, new StepReceipt { Status = ReceiptStatus.Succeeded });
        Execute(r, DesktopCyclePolicy.Verify).Brief.Should().Contain("ORIGINAL-REQUEST").And.Contain("header row").And.Contain("exports had no header");
        r = await NextAsync(r, DesktopCyclePolicy.Verify, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true });
        r = await NextAsync(r, DesktopCyclePolicy.Sync, new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false });
        Execute(r, DesktopCyclePolicy.Review).Brief.Should().Contain("ORIGINAL-REQUEST").And.Contain("separator").And.Contain("header row")
            .And.Contain("Tamma chose these").And.Contain("is a finding");

        // Assumption text is work content: it is in no event.
        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId }, default));
        BrainCellWire.Serialize(events.Value!).Should().NotContain("header row");
    }

    /// <summary>The Orchestrator answering for the person is not the person: the next step is told who it was.</summary>
    [Test]
    public async Task The_author_of_an_answer_and_of_a_requested_change_reaches_the_next_steps()
    {
        var r = await StartAsync(Context(thread: "thread-who"));
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictClarify));
        r = await NextAsync(r, P.Ask, Questions(("Which separator?", new[] { "Comma" })));
        r = await RespondAsync(r, r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId, P.ChoiceAnswer, AnsweredBy.Auto);
        Execute(r, P.Incorporate).Brief.Should().Contain("answers to r1q1: the Orchestrator");
        r = await NextAsync(r, P.Incorporate, NewQuestions(false));
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictProceed));
        r = await NextAsync(r, P.Write, Document());
        r = await RespondAsync(r, r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId, P.ChoiceChange);
        Execute(r, P.Incorporate).Brief.Should().Contain("answers to r1q1: the Orchestrator").And.Contain("requested change 1: the person");
    }

    /// <summary>
    /// A response without <c>answered_by</c>, as an older or another client may send it: nobody becomes the
    /// person, in the next brief or in the events.
    /// </summary>
    [Test]
    public async Task An_answer_without_an_author_is_never_the_persons()
    {
        var r = await StartAsync(Context(thread: "thread-unknown"));
        r = await NextAsync(r, P.Assess, Verdict(P.VerdictClarify));
        r = await NextAsync(r, P.Ask, Questions(("Which separator?", new[] { "Comma" })));
        r = await RespondAsync(r, r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId, P.ChoiceAnswer, null);
        Execute(r, P.Incorporate).Brief.Should().Contain("answers to r1q1: the unknown author").And.NotContain("answers to r1q1: the person");

        var events = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId }, default));
        events.Value!.Events.Should().ContainSingle(e => e.Kind == DesktopRunEventKinds.Resumed && e.Choice == P.ChoiceAnswer).Which.AnsweredBy.Should().BeNull();
    }

    /// <summary>The issue cycle's plan approval carries the list and names the changes, on the wire.</summary>
    [Test]
    public async Task The_plan_approval_of_the_cycle_carries_what_the_plan_assumed()
    {
        var start = Start(DesktopCyclePolicy.RootWorkflowId, Context(thread: "thread-plan"));
        var cycle = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = start.RunId, Caller = start.Caller, WorkflowId = start.WorkflowId, ProtocolVersion = "v2", RunContext = start.RunContext,
            Issue = new IssueContext { Title = "CSV export", Summary = "Export orders as CSV", Labels = new() { "tamma:docs", "plan-approval" } },
        }, default));
        cycle.Ok.Should().BeTrue(cycle.Error);
        var r = await NextAsync(cycle.Value!, DesktopCyclePolicy.Plan, Wire("""
            {"status":"succeeded","assumptions":[{"description":"Exports get a header row.","keeps_existing":false},{"description":"Commas stay.","keeps_existing":true}]}
            """));
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Assumptions.Should().HaveCount(2);
        wait.Question.Should().Contain("Exports get a header row.").And.NotContain("Commas stay.");
        r = await RespondAsync(r, wait.WaitId, "approve");
        Execute(r, DesktopCyclePolicy.Implement);
        r = await NextAsync(r, DesktopCyclePolicy.Implement, new StepReceipt { Status = ReceiptStatus.Blocked });
        r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.Assumptions.Should().BeNull("only an approval shows the list");
    }

    private static StepReceipt Wire(string json) => BrainCellWire.Deserialize<StepReceipt>(json);

    private static StepReceipt Document() => new()
    {
        Status = ReceiptStatus.Succeeded,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Plan, Sha256 = new string('c', 64), ByteLen = 99 } },
    };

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
        Issue = new IssueContext { Title = "private-request: add CSV export" },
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

    private async Task<InternalCellDirectiveResponse> StartAsync(RunContext context)
    {
        var result = await Bridge(b => b.StartAsync(Start(P.WorkflowId, context), default));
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

    private async Task<InternalCellDirectiveResponse> RespondAsync(
        InternalCellDirectiveResponse current, string waitId, string choice, AnsweredBy? answeredBy = AnsweredBy.User)
    {
        var result = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = current.ElsaInstanceId, BookmarkToken = current.BookmarkToken,
            WaitId = waitId, Choice = choice, AnsweredBy = answeredBy,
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

    private static StepReceipt Verdict(string verdict)
        => new() { Status = ReceiptStatus.Succeeded, Requirements = new RequirementsReceipt { Verdict = verdict } };

    private static StepReceipt NewQuestions(bool value)
        => new() { Status = ReceiptStatus.Succeeded, Requirements = new RequirementsReceipt { NewQuestions = value } };

    private static StepReceipt Questions(params (string Text, string[] Options)[] qs) => new()
    {
        Status = ReceiptStatus.Succeeded,
        Requirements = new RequirementsReceipt
        {
            Questions = qs.Select(q => new WaitQuestion { Text = q.Text, Options = q.Options.ToList() }).ToList(),
        },
    };
}
