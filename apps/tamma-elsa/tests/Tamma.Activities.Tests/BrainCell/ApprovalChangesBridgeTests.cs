using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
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
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary><c>approval_changes</c> on the real Elsa runtime: the change goes back and comes to the approval again, a subtask asks and waits as long as it takes, and no other client gets in the way.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class ApprovalChangesBridgeTests
{
    private static readonly List<string> Capable = new() { BrainCellCapabilities.ApprovalChanges, BrainCellCapabilities.MarkedAnswers };
    /// <summary>As the gateway says it, on every request.</summary>
    private static bool? Said(List<string>? capabilities) => capabilities?.Contains(BrainCellCapabilities.ApprovalChanges);
    private static readonly List<string> Older = new() { BrainCellCapabilities.MarkedAnswers };
    private ServiceProvider _provider = null!;
    private MovableClock _clock = null!;

    [SetUp]
    public async Task SetUp()
    {
        _clock = new MovableClock();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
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
        services.AddSingleton(new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32] });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddSingleton<DesktopCellRetentionMetrics>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);
        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public async Task A_push_goes_back_with_the_change_and_comes_to_the_approval_again()
    {
        var at = await StartAsync(Capable);
        (await PropertyAsync(at, ElsaBrainCellBridgeService.PropRequiresEngine)).Should().Be("26", "after a rollback an older cell must leave the run alone");
        foreach (var stage in new[] { C.Plan, C.Implement, C.Verify, C.Sync, C.Review }) at = await StepAsync(at, stage);
        var asked = await StepAsync(at, C.Push, Approval("push"));
        var wait = Wait(asked);
        wait.Options.Select(o => (o.Id, o.Orchestrator)).Should().Contain(("request_changes", false));

        foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
            (await Bridge(b => b.RespondAsync(Answer(asked, "request_changes", by), default))).Error.Should().Be("approval_requires_user");

        var back = await AnswerAsync(asked, "request_changes", "private-words");
        var step = Execute(back, C.Repair);
        step.Rework.Should().Be(new StepRework { Reason = "changes_requested", WaitId = wait.WaitId });
        System.Text.Json.JsonSerializer.Serialize((await StoredAsync(back.ElsaInstanceId)).WorkflowState).Should().NotContain("private-words");

        // Handed out again, it is still the same work.
        var again = await Ok(Bridge(b => b.RespondAsync(Resume(back, Capable), default)));
        Execute(again, C.Repair).Rework.Should().Be(step.Rework);
        var continued = await Ok(Bridge(b => b.ContinueAsync(new InternalCellContinueRequest { RunId = "run-1", Caller = Caller(), ElsaInstanceId = back.ElsaInstanceId, ApprovalChanges = true }, default)));
        Execute(continued, C.Repair).Rework.Should().Be(step.Rework);

        at = back;
        foreach (var stage in new[] { C.Repair, C.Verify, C.Sync, C.Review }) at = await StepAsync(at, stage);
        Execute(at, C.Push).Rework.Should().BeNull();
        var second = await StepAsync(at, C.Push, Approval("push"));
        Wait(second).WaitId.Should().NotBe(wait.WaitId);
        Execute(await AnswerAsync(second, "approve"), C.Push);
    }

    [Test]
    public async Task Work_without_a_change_comes_straight_back_to_the_approval()
    {
        var at = await StartAsync(Capable);
        foreach (var stage in new[] { C.Plan, C.Implement, C.Verify, C.Sync, C.Review }) at = await StepAsync(at, stage);
        at = await AnswerAsync(await StepAsync(at, C.Push, Approval("push")), "request_changes");
        at = await StepAsync(at, C.Repair, new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, Changed = false });
        Wait(at).Question.Should().StartWith("The work came back without a change.");
        Execute(await AnswerAsync(at, "approve"), C.Push);
    }

    [TestCase("tamma:chore", C.Implement)]
    [TestCase("tamma:feature", DesktopCodingPolicy.Design)]
    public async Task A_subtask_and_its_parent_wait_for_the_person_as_long_as_it_takes(string kind, string first)
    {
        var root = await StepAsync(await StartAsync(Capable, "fanout:2", kind), C.Plan);
        var children = root.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().OnlyContain(c => c.Step.StageId == first);
        var at = At(children[0]);
        var stage = first;
        if (kind == "tamma:feature")
        {
            at = await StepAsync(at, first, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.Plan, Sha256 = new string('a', 64), ByteLen = 9 } },
                Coding = new CodingReceipt { Checks = DesktopCodingPolicy.RequiredChecks(first).Select(id => new CodingCheck { Id = id, Status = "done", Evidence = $"ran the command for {id}: ok" }).ToList() },
            });
            stage = DesktopCodingPolicy.Red;
        }
        (await PropertyAsync(at, ElsaBrainCellBridgeService.PropRequiresEngine)).Should().Be("26");
        var asked = await StepAsync(at, stage, Approval("commit"));
        (Wait(asked).Kind, Wait(asked).ActionKey).Should().Be((HumanWaitKind.ActionApproval, "commit"));

        foreach (var hours in new[] { 1, 24, 25, 46, 47, 166, 169, 2000 })
        {
            _clock.To(hours);
            (await SweepAsync()).Should().Be((0, 0L), $"{hours} hours");
            foreach (var run in new[] { asked, root })
                (await Bridge(b => b.RespondAsync(Resume(run, Capable, expired: true), default))).StatusCode.Should().Be(409, "a client that gives up ends nothing");
        }
        (await StatusAsync(root)).Should().Be(WorkflowStatus.Running);
        (await OpenAsync()).WaitsForPerson.Should().BeTrue();

        var change = await AnswerAsync(asked, "request_changes");
        Execute(change, stage).Rework!.WaitId.Should().Be(Wait(asked).WaitId);
        var again = await StepAsync(change, stage, Approval("commit"));
        Execute(await AnswerAsync(again, "approve"), stage);
    }

    [Test]
    public async Task A_client_without_it_cannot_go_on_with_the_run_and_ends_nothing()
    {
        var start = StartRequest("run-old", Capable);
        var at = await Saved(await Bridge(b => b.StartAsync(start, default)));
        var before = (await StoredAsync(at.ElsaInstanceId)).UpdatedAt;

        async Task RefusedAsync(Task<BrainCellResult<InternalCellDirectiveResponse>> call)
        {
            var r = await call;
            (r.StatusCode, r.Error).Should().Be((422, "client_update_required"));
        }
        foreach (var older in new[] { Older, new List<string>() })
        {
            await RefusedAsync(Bridge(b => b.StartAsync(StartRequest("run-old", older), default)));
            await RefusedAsync(Bridge(b => b.NextStepAsync(Next(at, C.Plan, Good(C.Plan), older), default)));
            await RefusedAsync(Bridge(b => b.RespondAsync(Resume(at, older), default)));
            await RefusedAsync(Bridge(b => b.ContinueAsync(new InternalCellContinueRequest { RunId = "run-old", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, ApprovalChanges = Said(older) }, default)));
        }
        await RefusedAsync(Bridge(b => b.StartAsync(StartRequest("run-old", null), default)));
        (await StoredAsync(at.ElsaInstanceId)).UpdatedAt.Should().Be(before);

        // The newer client goes on where it was, and a cancel needs nothing.
        at = await StepAsync(at, C.Plan);
        Execute(at, C.Implement);
        (await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run-old", Caller = Caller() }, default))).Ok.Should().BeTrue();
    }

    [Test]
    public async Task A_run_of_an_older_client_has_nothing_of_it()
    {
        var at = await StartAsync(Older);
        (await PropertyAsync(at, ElsaBrainCellBridgeService.PropApprovalChanges)).Should().BeNull();
        (await PropertyAsync(at, ElsaBrainCellBridgeService.PropRequiresEngine)).Should().NotBe("26");
        foreach (var stage in new[] { C.Plan, C.Implement, C.Verify, C.Sync, C.Review }) at = await StepAsync(at, stage, capabilities: Older);
        var asked = await StepAsync(at, C.Push, Approval("push"), Older);
        Wait(asked).Options.Select(o => o.Id).Should().Equal("approve", "skip", "deny");
        (await Bridge(b => b.RespondAsync(Answer(asked, "request_changes", AnsweredBy.User, capabilities: Older), default))).Error.Should().Be("invalid_choice");
    }

    [Test]
    public async Task A_missing_approval_changes_flag_is_refused_for_an_opted_in_run_and_allowed_for_older_runs()
    {
        // Opted-in run at a step: missing flag (null, e.g. rolled-back gateway) is refused on next-step, respond (resume) and continue.
        var at = await StartAsync(Capable);
        async Task RefusedAsync(Task<BrainCellResult<InternalCellDirectiveResponse>> call)
        {
            var r = await call;
            (r.StatusCode, r.Error).Should().Be((422, "client_update_required"));
        }
        await RefusedAsync(Bridge(b => b.NextStepAsync(Next(at, C.Plan, Good(C.Plan), null), default)));
        await RefusedAsync(Bridge(b => b.RespondAsync(Resume(at, null), default)));
        await RefusedAsync(Bridge(b => b.ContinueAsync(new InternalCellContinueRequest { RunId = "run-1", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, ApprovalChanges = null }, default)));

        // Step stayed open and still works when approval_changes is explicitly true.
        foreach (var stage in new[] { C.Plan, C.Implement, C.Verify, C.Sync, C.Review }) at = await StepAsync(at, stage);
        var asked = await StepAsync(at, C.Push, Approval("push"));
        await RefusedAsync(Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = asked.ElsaInstanceId, BookmarkToken = asked.BookmarkToken,
            WaitId = Wait(asked).WaitId, Choice = "approve", AnsweredBy = AnsweredBy.User, ApprovalChanges = null,
        }, default)));
        // Question stayed open and can still be answered with approval_changes: true.
        Execute(await AnswerAsync(asked, "approve"), C.Push);

        // Older run that never opted in still accepts missing flag (null).
        var old = await StartAsync(Older);
        (await Bridge(b => b.RespondAsync(Resume(old, null), default))).Ok.Should().BeTrue();
        (await Bridge(b => b.ContinueAsync(new InternalCellContinueRequest { RunId = "run-1", Caller = Caller(), ElsaInstanceId = old.ElsaInstanceId, ApprovalChanges = null }, default))).Ok.Should().BeTrue();
        (await Bridge(b => b.NextStepAsync(Next(old, C.Plan, Good(C.Plan), null), default))).Ok.Should().BeTrue();
    }

    [Test]
    public async Task Start_reports_approval_changes_only_when_the_cell_opted_the_run_in()
    {
        var opted = await StartAsync(Capable);
        opted.ApprovalChanges.Should().BeTrue();
        var next = await StepAsync(opted, C.Plan);
        next.ApprovalChanges.Should().BeNull("only start answers report opt-in");

        var old = await StartAsync(Older);
        old.ApprovalChanges.Should().BeNull();

        var triage = await Saved(await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-triage-" + Guid.NewGuid().ToString("N")[..8],
            Caller = Caller(),
            WorkflowId = DesktopTriagePolicy.WorkflowId,
            ProtocolVersion = "v2",
            Capabilities = Capable,
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-1", Origin = RunOrigin.Chat },
            Issue = new IssueContext { Title = "t", Summary = string.Empty, Labels = new(), Language = "csharp" },
        }, default)));
        triage.ApprovalChanges.Should().BeNull("a non-opting flow never marks approval_changes");
    }

    [Test]
    public async Task Active_and_open_runs_hide_approval_changes_details_without_an_explicit_true()
    {
        // 1. Start both an opted-in run and a non-opted-in run, and bring both to push approval.
        var optedStart = StartRequest("run-opted-list", Capable);
        var opted = await Saved(await Bridge(b => b.StartAsync(optedStart, default)));
        foreach (var stage in new[] { C.Plan, C.Implement, C.Verify, C.Sync, C.Review }) opted = await StepAsync(opted, stage);
        var optedWait = await StepAsync(opted, C.Push, Approval("push"));

        var plainStart = StartRequest("run-plain-list", Older);
        var plain = await Saved(await Bridge(b => b.StartAsync(plainStart, default)));
        foreach (var stage in new[] { C.Plan, C.Implement, C.Verify, C.Sync, C.Review }) plain = await StepAsync(plain, stage, capabilities: Older);
        _ = await StepAsync(plain, C.Push, Approval("push"), Older);

        // ActiveAsync with null (rolled-back gateway) or false (older client):
        // opted-in run stays listed in a released-Desktop-readable form, without request_changes/wait/purpose.
        foreach (var declared in new bool?[] { null, false })
        {
            var active = (await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(), ApprovalChanges = declared }, default))).Value!;
            var optedEntry = active.Runs.Should().ContainSingle(r => r.RunId == "run-opted-list").Subject;
            optedEntry.WaitingFor.Should().Be("human");
            optedEntry.Decision.Should().BeNull($"declared={declared}");
            optedEntry.DecisionUnreadable.Should().BeNull();
            var optedJson = BrainCellWire.Serialize(optedEntry);
            optedJson.Should().NotContain("request_changes").And.NotContain("changes_requested").And.NotContain("\"purpose\"");

            var plainEntry = active.Runs.Should().ContainSingle(r => r.RunId == "run-plain-list").Subject;
            plainEntry.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();

            var open = (await Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller(), ApprovalChanges = declared }, default))).Value!;
            var openOpted = open.Runs.Should().ContainSingle(r => r.RunId == "run-opted-list").Subject;
            openOpted.WaitsForPerson.Should().BeTrue();
            openOpted.WaitKind.Should().BeNull();
            openOpted.ReasonCode.Should().BeNull();
            openOpted.ActionKey.Should().BeNull();
            openOpted.WaitId.Should().BeNull();

            var openPlain = open.Runs.Should().ContainSingle(r => r.RunId == "run-plain-list").Subject;
            openPlain.WaitKind.Should().Be("action_approval");
            openPlain.ActionKey.Should().Be("push");
        }

        // ActiveAsync and OpenRunsAsync with explicit true show the full wait and option.
        var activeCapable = (await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(), ApprovalChanges = true }, default))).Value!;
        var optedFull = activeCapable.Runs.Single(r => r.RunId == "run-opted-list");
        optedFull.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>()
            .Subject.Wait.Options.Select(o => o.Id).Should().Contain("request_changes");
        var openCapable = (await Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller(), ApprovalChanges = true }, default))).Value!;
        openCapable.Runs.Single(r => r.RunId == "run-opted-list").WaitKind.Should().Be("action_approval");

        // 2. Move opted-in run to rework step: active list without explicit true hides the rework decision too.
        _ = await AnswerAsync(optedWait, "request_changes");
        foreach (var declared in new bool?[] { null, false })
        {
            var active = (await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(), ApprovalChanges = declared }, default))).Value!;
            var entry = active.Runs.Single(r => r.RunId == "run-opted-list");
            entry.WaitingFor.Should().Be("step");
            entry.Decision.Should().BeNull();
            BrainCellWire.Serialize(entry).Should().NotContain("rework").And.NotContain("changes_requested");
        }
        var activeReworkCapable = (await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(), ApprovalChanges = true }, default))).Value!;
        activeReworkCapable.Runs.Single(r => r.RunId == "run-opted-list").Decision
            .Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.Rework.Should().NotBeNull();

        // 3. Opted-in fanned-out run with a child waiting at commit approval: child decision is also hidden without explicit true.
        var parentStart = StartRequest("run-parent-list", Capable, "fanout:2", "tamma:chore");
        var parent = await Saved(await Bridge(b => b.StartAsync(parentStart, default)));
        parent = await StepAsync(parent, C.Plan);
        var child = At(parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children[0]);
        _ = await StepAsync(child, C.Implement, Approval("commit"));

        foreach (var declared in new bool?[] { null, false })
        {
            var active = (await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(), ApprovalChanges = declared }, default))).Value!;
            var parentEntry = active.Runs.Single(r => r.RunId == "run-parent-list");
            parentEntry.WaitingFor.Should().Be("children");
            parentEntry.Children.Should().NotBeNullOrEmpty();
            parentEntry.Children!.Should().OnlyContain(ch => ch.Decision == null);
            BrainCellWire.Serialize(parentEntry).Should().NotContain("request_changes").And.NotContain("\"purpose\"");

            var open = (await Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller(), ApprovalChanges = declared }, default))).Value!;
            var openParent = open.Runs.Single(r => r.RunId == "run-parent-list");
            openParent.WaitsForPerson.Should().BeTrue();
            openParent.WaitKind.Should().BeNull();
            openParent.ActionKey.Should().BeNull();
        }
        var activeParentCapable = (await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller(), ApprovalChanges = true }, default))).Value!;
        activeParentCapable.Runs.Single(r => r.RunId == "run-parent-list").Children!
            .Should().Contain(ch => ch.Decision is InternalCellDecision.AwaitHuman);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static StepReceipt Good(string stage) => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = stage == C.Verify ? true : null, LintPassed = stage == C.Verify ? true : null, ReviewApproved = stage == C.Review ? true : null,
        ActionOutcome = C.ActionKeyForStage(stage) is null && stage != C.Sync ? null : ActionOutcome.Done,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
    };

    private static StepReceipt Approval(string action) => new() { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.NeedsApproval, ActionKey = action };

    private static InternalAwaitHuman Wait(InternalCellDirectiveResponse r) => r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    private static InternalStep Execute(InternalCellDirectiveResponse r, string stage)
    {
        var step = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    private static InternalCellDirectiveResponse At(InternalChildSpawn child) => new()
    {
        ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(child.Step),
    };

    private static InternalCellStartRequest StartRequest(string runId, List<string>? capabilities, params string[] labels) => new()
    {
        RunId = runId, Caller = Caller(), WorkflowId = C.RootWorkflowId, ProtocolVersion = "v2", Capabilities = capabilities,
        Issue = new IssueContext { Title = "t", Summary = string.Empty, Labels = labels.Length > 0 ? labels.ToList() : new() { "tamma:chore" }, Language = "csharp" },
    };

    private async Task<InternalCellDirectiveResponse> StartAsync(List<string>? capabilities, params string[] labels)
        => await Saved(await Bridge(b => b.StartAsync(StartRequest("run-" + Guid.NewGuid().ToString("N")[..8], capabilities, labels), default)));

    private static InternalCellNextStepRequest Next(InternalCellDirectiveResponse at, string stage, StepReceipt receipt, List<string>? capabilities) => new()
    {
        RunId = "run-1", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, StepSeq = 1, StageId = stage, Receipt = receipt, Capabilities = capabilities, ApprovalChanges = Said(capabilities),
    };

    private async Task<InternalCellDirectiveResponse> StepAsync(InternalCellDirectiveResponse at, string stage, StepReceipt? receipt = null, List<string>? capabilities = null)
        => await Saved(await Bridge(b => b.NextStepAsync(Next(at, stage, receipt ?? Good(stage), capabilities ?? Capable), default)));

    private static InternalCellRespondRequest Answer(InternalCellDirectiveResponse at, string choice, AnsweredBy? by, string? answer = null, List<string>? capabilities = null) => new()
    {
        RunId = "run-1", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, WaitId = Wait(at).WaitId, Choice = choice, Answer = answer, AnsweredBy = by, ApprovalChanges = Said(capabilities ?? Capable),
    };

    private async Task<InternalCellDirectiveResponse> AnswerAsync(InternalCellDirectiveResponse at, string choice, string? answer = null)
        => await Saved(await Bridge(b => b.RespondAsync(Answer(at, choice, AnsweredBy.User, answer), default)));

    private static async Task<InternalCellDirectiveResponse> Ok(Task<BrainCellResult<InternalCellDirectiveResponse>> call)
    {
        var result = await call;
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private static InternalCellRespondRequest Resume(InternalCellDirectiveResponse at, List<string>? capabilities, bool expired = false) => new()
    {
        RunId = "run-1", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, ResumeState = ResumeState.Suspended, Expired = expired, Capabilities = capabilities, ApprovalChanges = Said(capabilities),
    };

    /// <summary>A step that ran is stamped with the real time; the sweeps read the test's clock.</summary>
    private async Task<InternalCellDirectiveResponse> Saved(BrainCellResult<InternalCellDirectiveResponse> result)
    {
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        await store.UpdateUpdatedTimestampAsync(result.Value!.ElsaInstanceId, _clock.GetUtcNow());
        return result.Value;
    }

    private async Task<(int Closed, long Deleted)> SweepAsync()
    {
        var scopes = _provider.GetRequiredService<IServiceScopeFactory>();
        var options = _provider.GetRequiredService<BrainCellOptions>();
        var closed = await new BrainCellParkedRunService(scopes, options, _clock, NullLogger<BrainCellParkedRunService>.Instance).SweepOnceAsync(default);
        var deleted = await new DesktopCellRetentionService(scopes, options, _clock, _provider.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance).SweepOnceAsync(default);
        return (closed, deleted);
    }

    private async Task<OpenRunDto> OpenAsync()
        => (await Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller() }, default))).Value!.Runs.Single();

    private async Task<string?> PropertyAsync(InternalCellDirectiveResponse at, string name)
        => (await StoredAsync(at.ElsaInstanceId)).WorkflowState.Properties.TryGetValue(name, out var value) ? value?.ToString() : null;

    private async Task<WorkflowStatus> StatusAsync(InternalCellDirectiveResponse at) => (await StoredAsync(at.ElsaInstanceId)).Status;

    private async Task<Elsa.Workflows.Management.Entities.WorkflowInstance> StoredAsync(string id)
    {
        using var scope = _provider.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = id }))!;
    }

    private static InternalCaller Caller() => new() { TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private sealed class MovableClock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private double _hours;
        public void To(double hours) => _hours = hours;
        public override DateTimeOffset GetUtcNow() => _start.AddHours(_hours);
    }
}
