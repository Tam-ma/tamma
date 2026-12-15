using Elsa.Extensions;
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
using F = Tamma.ElsaServer.BrainCell.DesktopFileIssue;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// <c>file_issue</c> on the real Elsa runtime: a stuck self-review deferred as tech debt (fix next)
/// is filed by the client, the run completes with the deferral and a follow-up run id, and starting
/// that follow-up links it back and replays on a second start.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopFileIssueBridgeTests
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
    public async Task A_filed_fix_next_deferral_completes_with_a_follow_up_and_the_follow_up_links_back_once()
    {
        var start = Start(capabilities: new() { BrainCellCapabilities.FileIssue });
        var r = await StuckAtSettleAsync(start);
        r = await NextAsync(r, P.SettleOrchestrator, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = "tech_debt", Reason = "because", When = "fix_next", SuggestedFix = "Share one accumulator", Rationale = "the reason",
                Assessment = new() { DesktopReviewProgressTests.Assess("sum_order", "degraded", "rare", "minor") },
            },
        });
        if (r.Decision is InternalCellDecision.AwaitHuman approval)
            r = await RespondAsync(r, approval.Wait.WaitId, "approve");

        var call = Execute(r, F.Stage).ExactCalls.Should().ContainSingle().Which.Should().BeOfType<ExactCall.FileIssue>().Subject;
        call.Labels.Should().Equal(F.TechDebtLabel, "tamma:p2");
        call.When.Should().Be("fix_next");
        (await ActiveAsync()).Runs.Should().ContainSingle(a => a.ElsaInstanceId == r.ElsaInstanceId)
            .Which.StageLabel.Should().Be("Filing the deferred issue");

        r = await NextAsync(r, F.Stage, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done,
            FiledIssue = new FiledIssueReceipt { Number = 42, Url = "https://github.com/acme/app/issues/42", Reused = false, DocLocation = "dev_bugs" },
        });

        var body = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!;
        body.Coding!.DeferredAs.Should().Be("tech_debt");
        var deferral = body.Deferral!;
        (deferral.Kind, deferral.When, deferral.By, deferral.Filed, deferral.IssueNumber).Should().Be(("tech_debt", "fix_next", "orchestrator", true, 42L));
        deferral.Summary.Should().Be("Deferred as tech debt #42 (fix queued next).");
        deferral.FollowUp!.RunId.Should().Be(F.FollowUpRunId(start.RunId, 42));
        deferral.FollowUp.When.Should().Be("after_delivery");

        var events = await EventsAsync(r.ElsaInstanceId);
        events.Should().Contain(e => e.Kind == F.FiledLedgerKind && e.Outcome == "tech_debt");
        events.Should().ContainSingle(e => e.Kind == F.FollowUpScheduledLedgerKind).Which.Outcome.Should().Be(deferral.FollowUp.RunId);
        BrainCellWire.Serialize(events).Should().NotContain("Share one accumulator", "the ledger holds closed values and ids, never text");

        // The client starts the follow-up after delivery, with the run id the deferral handed out.
        var followUp = Start(runId: deferral.FollowUp.RunId, followUpOf: new FollowUpOf { RunId = start.RunId, IssueNumber = 42 });
        var first = await StartAsync(followUp);
        var again = await StartAsync(followUp);
        again.ElsaInstanceId.Should().Be(first.ElsaInstanceId, "a second start replays the first follow-up");
        var started = (await EventsAsync(first.ElsaInstanceId)).Where(e => e.Kind == F.FollowUpStartedLedgerKind).ToList();
        started.Should().ContainSingle().Which.Outcome.Should().Be(start.RunId, "the follow-up links back to the run that deferred it");
    }

    [Test]
    public async Task A_follow_up_with_another_run_id_is_refused()
    {
        var bad = Start(runId: "run-x.follow-up.7", followUpOf: new FollowUpOf { RunId = "run-x", IssueNumber = 8 });
        (await Bridge(b => b.StartAsync(bad, default))).StatusCode.Should().Be(400);
        var zero = Start(runId: "run-x.follow-up.0", followUpOf: new FollowUpOf { RunId = "run-x", IssueNumber = 0 });
        (await Bridge(b => b.StartAsync(zero, default))).StatusCode.Should().Be(400);
    }

    [Test]
    public async Task Without_the_capability_the_run_completes_as_deferred_not_filed_with_no_follow_up()
    {
        var r = await StuckAtSettleAsync(Start());
        r = await NextAsync(r, P.SettleOrchestrator, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = "tech_debt", Reason = "because", When = "fix_next", SuggestedFix = "Share one accumulator", Rationale = "the reason",
                Assessment = new() { DesktopReviewProgressTests.Assess("sum_order", "degraded", "rare", "minor") },
            },
        });
        if (r.Decision is InternalCellDecision.AwaitHuman approval)
            r = await RespondAsync(r, approval.Wait.WaitId, "approve");

        var deferral = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!.Deferral!;
        deferral.Filed.Should().BeFalse();
        deferral.NotFiledReason.Should().Be(F.Unsupported);
        deferral.FollowUp.Should().BeNull();
        deferral.Summary.Should().Contain("not filed (unsupported)");
        var events = await EventsAsync(r.ElsaInstanceId);
        events.Should().Contain(e => e.Kind == F.NotFiledLedgerKind && e.ReasonCode == F.Unsupported);
        events.Should().NotContain(e => e.Kind == F.FollowUpScheduledLedgerKind);
    }

    [TestCase(true, "true")]
    [TestCase(false, "")]
    public async Task Coding_children_of_the_issue_cycle_inherit_the_capability(bool declared, string expected)
    {
        var start = Start(capabilities: declared ? new() { BrainCellCapabilities.FileIssue } : null,
            workflowId: DesktopCyclePolicy.RootWorkflowId, labels: new() { "tamma:feature" });
        var parent = await NextAsync(await StartAsync(start), DesktopCyclePolicy.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>().CreateClientAsync(child.ElsaInstanceId);
        var state = await client.ExportStateAsync();
        (state.Properties.TryGetValue(ElsaBrainCellBridgeService.PropFileIssue, out var v) ? v?.ToString() : null).Should().Be(expected);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    /// <summary>Design to self-review, then the same finding rejected until the Orchestrator settles.</summary>
    private async Task<InternalCellDirectiveResponse> StuckAtSettleAsync(InternalCellStartRequest start)
    {
        var r = await StartAsync(start);
        r = await NextAsync(r, P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        r = await NextAsync(r, P.Green, Green(40, Sha('0')));
        r = await NextAsync(r, P.Refactor, Refactor());
        r = await NextAsync(r, P.Verify, Verify(40));
        for (var i = 0; i < 6; i++)
        {
            r = await NextAsync(r, P.SelfReview, Rejected(40, Sha((char)('1' + i))));
            if (StageOf(r) != P.Green) break;
            r = await NextAsync(r, P.Green, Green(40, Sha((char)('a' + i))));
            r = await NextAsync(r, P.Verify, Verify(40));
        }
        StageOf(r).Should().Be(P.SettleOrchestrator);
        return r;
    }

    private static string? StageOf(InternalCellDirectiveResponse r)
        => r.Decision is InternalCellDecision.Execute e ? e.Step.StageId : null;

    private static string Sha(char c) => new(c, 64);

    private static InternalCaller Caller() => new() { TenantId = Tenant, SeatId = Seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest Start(
        List<string>? capabilities = null, string? runId = null, FollowUpOf? followUpOf = null,
        string workflowId = P.WorkflowId, List<string>? labels = null) => new()
    {
        RunId = runId ?? "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = "Add CSV export", Summary = "Export the orders list as CSV.", Labels = labels ?? new() },
        ProtocolVersion = "v2",
        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", Origin = RunOrigin.Chat },
        Capabilities = capabilities,
        FollowUpOf = followUpOf,
    };

    private async Task<InternalCellDirectiveResponse> StartAsync(InternalCellStartRequest start)
    {
        var result = await Bridge(b => b.StartAsync(start, default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private async Task<ActiveRunsResponse> ActiveAsync()
    {
        var result = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default));
        result.Ok.Should().BeTrue(result.Error);
        return result.Value!;
    }

    private async Task<List<RunEventDto>> EventsAsync(string instanceId)
    {
        var result = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = instanceId }, default));
        result.Ok.Should().BeTrue(result.Error);
        return result.Value!.Events;
    }

    private async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, StepReceipt receipt)
    {
        StageOf(current).Should().Be(stage);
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
        result.Ok.Should().BeTrue(result.Error);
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

    private static StepReceipt Ok(string stage) => new()
    {
        Status = ReceiptStatus.Succeeded,
        Coding = new CodingReceipt { Checks = AllDone(stage) },
    };

    private static StepReceipt Red() => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = false,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
        Coding = new CodingReceipt { Checks = AllDone(P.Red), TestsWritten = 40, TestsFailed = 40, FailReason = P.FailAssertion, RedTestsSha256 = RedSha },
    };

    private static StepReceipt Green(int total, string sha) => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = RedSha, TestsTotal = total, ChangeSha256 = sha },
    };

    private static StepReceipt Refactor() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Refactor), RedTestsSha256 = RedSha },
    };

    private static StepReceipt Verify(int total) => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Verify), TestsTotal = total },
    };

    private static StepReceipt Rejected(int total, string sha) => new()
    {
        Status = ReceiptStatus.Succeeded,
        ReviewApproved = false,
        TestsPassed = true,
        ReviewIssues = new() { new ReviewIssueRef { Id = "sum_order", Severity = "medium", Category = "plan" } },
        Coding = new CodingReceipt { Checks = AllDone(P.SelfReview), TestsTotal = total, ChangeSha256 = sha },
    };
}
