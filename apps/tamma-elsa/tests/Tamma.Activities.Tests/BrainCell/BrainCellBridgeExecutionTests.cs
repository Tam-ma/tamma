using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Wave 15A — the bridge on the REAL Elsa runtime (in-memory stores, no Postgres): start →
/// genuine bookmark suspend → next-step resumes, including the revision loop, the fan-out /
/// fan-in of <c>desktop-subtask</c> children, escalation on retry exhaustion, and every
/// ownership / staleness refusal. Each step is a fresh DI scope, like separate HTTP requests.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellBridgeExecutionTests
{
    private const string Tenant = "tenant-a";
    private ServiceProvider _provider = null!;

    [SetUp]
    public async Task SetUp()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowRuntime();
            elsa.AddWorkflow<DesktopIssueCycleWorkflow>();
            elsa.AddWorkflow<DesktopSubtaskWorkflow>();
            elsa.AddActivity<WaitForDesktopStepActivity>();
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
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    // ── the happy path with a revision loop ─────────────────────────────

    [Test]
    public async Task Cycle_PlanImplementRevisionVerifyReview_Completes_OnARealSuspendedInstance()
    {
        var start = await StartAsync("Add a CSV export to the reports page");
        var step = ExpectExecute(start, "plan");
        step.Role.Should().Be(BrainRole.Planner);
        step.Brief.Should().Contain("Add a CSV export to the reports page");
        start.WorkflowVersion.Should().StartWith("desktop-issue-cycle@");
        start.PackVersion.Should().Be("tamma-elsa@9.9.9");

        // The instance is genuinely suspended in the store, on the bookmark the token names.
        var stored = await StoredStateAsync(start.ElsaInstanceId);
        stored.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        stored.Bookmarks.Select(b => b.Id).Should().Equal(start.BookmarkToken);

        var r = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "implement");

        r = await NextAsync(r, "implement", Receipt(ReceiptStatus.NeedsRevision, notes: "missing header row"));
        var revision = ExpectExecute(r, "implement");
        revision.Brief.Should().Contain("Revision").And.Contain("missing header row");

        r = await NextAsync(r, "implement", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "verify").ExactCalls.Should().ContainSingle().Which.Should().BeOfType<ExactCall.VerifyGate>();

        // A "succeeded" receipt with failing tests is a revision (verify → repair).
        r = await NextAsync(r, "verify", Receipt(ReceiptStatus.Succeeded, testsPassed: false));
        ExpectExecute(r, "repair").Role.Should().Be(BrainRole.Repairer);
        r = await NextAsync(r, "repair", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "verify");
        r = await NextAsync(r, "verify", Receipt(ReceiptStatus.Succeeded, testsPassed: true));
        ExpectExecute(r, "review").Role.Should().Be(BrainRole.Reviewer);

        r = await NextAsync(r, "review", Receipt(ReceiptStatus.Succeeded, reviewApproved: true));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        r.BookmarkToken.Should().Be("done:" + r.ElsaInstanceId);
        r.WorkflowVersion.Should().Be(start.WorkflowVersion, "the run stays pinned to its versions");
        r.PackVersion.Should().Be(start.PackVersion);

        (await StoredStateAsync(start.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task ReviewRevision_GoesBackToImplement()
    {
        var r = await DriveToAsync("Rename the settings menu entry to Preferences", "review");
        r = await NextAsync(r, "review", Receipt(ReceiptStatus.NeedsRevision, notes: "also update the docs"));
        ExpectExecute(r, "implement").Brief.Should().Contain("also update the docs");
    }

    // ── escalation and halt ─────────────────────────────────────────────

    [Test]
    public async Task RetryExhaustion_Escalates_WithRetriesExhausted()
    {
        var r = await StartAsync("Tighten the password policy for new accounts");
        for (var i = 0; i < DesktopCyclePolicy.MaxRetriesFor("plan"); i++)
        {
            r = await NextAsync(r, "plan", Receipt(ReceiptStatus.NeedsRevision));
            ExpectExecute(r, "plan");
        }
        r = await NextAsync(r, "plan", Receipt(ReceiptStatus.NeedsRevision));

        var escalate = r.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Subject.Directive;
        escalate.StageId.Should().Be("plan");
        escalate.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public async Task BlockedReceipt_EscalatesImmediately()
    {
        var r = await StartAsync("Migrate the billing cron to the new scheduler");
        r = await NextAsync(r, "plan", Receipt(ReceiptStatus.Blocked));
        r.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("blocked");
    }

    // ── fan-out / fan-in ────────────────────────────────────────────────

    [Test]
    public async Task FanOut_StartsRealChildInstances_AndFansInBeforeVerify()
    {
        var start = await StartAsync("Split the monolith settings page", labels: new() { "fanout:3" });
        var spawnResponse = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));

        var spawn = spawnResponse.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        spawn.StageId.Should().Be("implement");
        spawn.AwaitAll.Should().BeTrue();
        spawn.Children.Should().HaveCount(3);
        spawn.Children.Select(c => c.WorkflowId).Should().AllBe("desktop-subtask");
        spawn.Children.Select(c => c.Step.StageId).Should().AllBe("implement");
        spawnResponse.ElsaInstanceId.Should().Be(start.ElsaInstanceId);
        spawnResponse.BookmarkToken.Should().NotBe(start.BookmarkToken, "the parent now waits on its fan-in bookmark");

        // Each child is a real, suspended Elsa instance whose parent is the cycle.
        foreach (var child in spawn.Children)
        {
            var cs = await StoredStateAsync(child.ElsaInstanceId);
            cs.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
            cs.ParentWorkflowInstanceId.Should().Be(start.ElsaInstanceId);
        }

        // Fan-in before the children finish is refused.
        var early = await Bridge(b => b.NextStepAsync(NextRequest(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded),
            spawn.Children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList()), default));
        early.StatusCode.Should().Be(409);

        // Drive every child to completion; children report the PARENT's pinned versions.
        foreach (var child in spawn.Children)
        {
            var c = await NextAsync(ChildEnvelope(child, spawnResponse), "implement", Receipt(ReceiptStatus.Succeeded));
            c.WorkflowVersion.Should().Be(start.WorkflowVersion);
            c.PackVersion.Should().Be(start.PackVersion);
            c = await NextAsync(c, "verify", Receipt(ReceiptStatus.Succeeded, testsPassed: true));
            c.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        }

        // A lie about a child's outcome is refused.
        var lie = await Bridge(b => b.NextStepAsync(NextRequest(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded),
            spawn.Children.Select((c, i) => new InternalChildResult
            {
                ElsaInstanceId = c.ElsaInstanceId, Outcome = i == 0 ? ChildOutcome.Escalated : ChildOutcome.Completed,
            }).ToList()), default));
        lie.StatusCode.Should().Be(409);
        lie.Error.Should().Be("child_outcome_mismatch");

        // The verified fan-in advances the parent to verify, then on to completion.
        var r = await NextAsync(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded),
            spawn.Children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList());
        ExpectExecute(r, "verify");
        r = await NextAsync(r, "verify", Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, "review", Receipt(ReceiptStatus.Succeeded));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task FanIn_WithAnEscalatedChild_EscalatesTheParent()
    {
        var start = await StartAsync("Add dark mode to every screen", labels: new() { "fanout" });
        var spawnResponse = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        var children = ((InternalCellDecision.SpawnSubWorkflows)spawnResponse.Decision).Body.Children;
        children.Should().HaveCount(DesktopCyclePolicy.DefaultFanOutWidth);

        var outcomes = new List<InternalChildResult>();
        foreach (var child in children.Select((c, i) => (c, i)))
        {
            var env = ChildEnvelope(child.c, spawnResponse);
            InternalCellDirectiveResponse c;
            if (child.i == 0)
            {
                c = await NextAsync(env, "implement", Receipt(ReceiptStatus.Blocked));
                c.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
                outcomes.Add(new() { ElsaInstanceId = child.c.ElsaInstanceId, Outcome = ChildOutcome.Escalated });
            }
            else
            {
                c = await NextAsync(env, "implement", Receipt(ReceiptStatus.Succeeded));
                c = await NextAsync(c, "verify", Receipt(ReceiptStatus.Succeeded));
                c.Decision.Should().BeOfType<InternalCellDecision.Complete>();
                outcomes.Add(new() { ElsaInstanceId = child.c.ElsaInstanceId, Outcome = ChildOutcome.Completed });
            }
        }

        var r = await NextAsync(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded), outcomes);
        r.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("child_not_completed");
    }

    [Test]
    public async Task FanIn_NamingAForeignChild_IsRefused()
    {
        var start = await StartAsync("Add a CSV importer", labels: new() { "fanout" });
        var spawnResponse = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        var children = ((InternalCellDecision.SpawnSubWorkflows)spawnResponse.Decision).Body.Children;

        var other = await StartAsync("An unrelated issue for the same tenant");
        var bad = children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList();
        bad[0] = new InternalChildResult { ElsaInstanceId = other.ElsaInstanceId, Outcome = ChildOutcome.Completed };

        var result = await Bridge(b => b.NextStepAsync(NextRequest(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded), bad), default));
        result.StatusCode.Should().Be(409);
        result.Error.Should().Be("fan_in_mismatch");
    }

    // ── refusals ────────────────────────────────────────────────────────

    [Test]
    public async Task UnknownOrChildOnlyWorkflow_Is404()
    {
        (await Bridge(b => b.StartAsync(StartRequest("x", workflowId: "no-such-workflow"), default))).StatusCode.Should().Be(404);
        (await Bridge(b => b.StartAsync(StartRequest("x", workflowId: "desktop-subtask"), default))).StatusCode.Should().Be(404);
    }

    [Test]
    public async Task AnotherTenantsInstance_Is404_AndStaleTokensAre409()
    {
        var start = await StartAsync("Cache the dashboard query");

        var foreign = await Bridge(b => b.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded), tenant: "tenant-b"), default));
        foreign.StatusCode.Should().Be(404, "another tenant must not learn the instance exists");

        var unknown = await Bridge(b => b.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded), instanceId: "nope"), default));
        unknown.StatusCode.Should().Be(404);

        var wrongStage = await Bridge(b => b.NextStepAsync(NextRequest(start, "implement", Receipt(ReceiptStatus.Succeeded)), default));
        wrongStage.StatusCode.Should().Be(409);

        var advanced = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));

        // Replaying the first token (a duplicate delivery) never double-advances.
        var replay = await Bridge(b => b.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded)), default));
        replay.StatusCode.Should().Be(409);
        replay.Error.Should().Be("stale_bookmark");
        ExpectExecute(advanced, "implement");

        var children = await Bridge(b => b.NextStepAsync(NextRequest(advanced, "implement", Receipt(ReceiptStatus.Succeeded),
            new() { new InternalChildResult { ElsaInstanceId = "c", Outcome = ChildOutcome.Completed } }), default));
        children.StatusCode.Should().Be(400, "children are only valid at fan-in");
    }

    [Test]
    public async Task ConcurrentDuplicateDeliveries_AdvanceExactlyOnce()
    {
        var start = await StartAsync("Paginate the audit log");
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Bridge(b => b.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded)), default))));

        results.Count(r => r.Ok).Should().Be(1);
        results.Where(r => !r.Ok).Should().OnlyContain(r => r.StatusCode == 409);
    }

    [Test]
    public async Task ReplayedStart_ReturnsTheSameInstance_AndNeverCreatesASecond()
    {
        var request = StartRequest("Paginate the audit log");
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Bridge(b => b.StartAsync(request, default))));

        results.Should().OnlyContain(r => r.Ok);
        results.Select(r => r.Value!.ElsaInstanceId).Distinct().Should().ContainSingle();
        results.Select(r => r.Value!.BookmarkToken).Distinct().Should().ContainSingle();

        // After the run advances, a replay answers the current step, not the first.
        var advanced = await Bridge(b => b.NextStepAsync(NextRequest(results[0].Value!, "plan", Receipt(ReceiptStatus.Succeeded)), default));
        var replay = await Bridge(b => b.StartAsync(request, default));
        replay.Value!.ElsaInstanceId.Should().Be(advanced.Value!.ElsaInstanceId);
        replay.Value.BookmarkToken.Should().Be(advanced.Value.BookmarkToken);

        (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = request.RunId, Caller = Caller("tenant-b"), WorkflowId = request.WorkflowId, Issue = request.Issue,
        }, default))).Value!.ElsaInstanceId.Should().NotBe(advanced.Value.ElsaInstanceId, "run ids are tenant-scoped");
    }

    [Test]
    public async Task EvaluateAndOrc_RequireTheLiveToken_AndAnswerFromTheCurrentStep()
    {
        var start = await StartAsync("Add a CSV export to the reports page",
            summary: "Users must be able to download the report as CSV. Expected: a button on the page that downloads all rows.");

        var eval = await Bridge(b => b.EvaluateAsync(new InternalCellEvaluateRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
            Kind = EvaluateKind.Ambiguity, Autonomy = AutonomyLevel.Autonomous,
        }, default));
        eval.Value!.Verdict.Should().Be(GateVerdict.Pass);
        eval.Value.ProtocolVersion.Should().Be("v1");

        var orc = await Bridge(b => b.OrcDecideAsync(new InternalCellOrcRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
            Providers = new() { Offer("anthropic", ModelTier.Frontier) },
        }, default));
        orc.Value!.StageId.Should().Be("plan");
        orc.Value.Role.Should().Be(BrainRole.Planner);
        orc.Value.Selection!.Provider.Should().Be("anthropic");

        var stale = await Bridge(b => b.OrcDecideAsync(new InternalCellOrcRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = "bogus",
        }, default));
        stale.StatusCode.Should().Be(409);

        var noReceipt = await Bridge(b => b.EvaluateAsync(new InternalCellEvaluateRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
            Kind = EvaluateKind.Gate, Autonomy = AutonomyLevel.Guided,
        }, default));
        noReceipt.StatusCode.Should().Be(400);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(string title, List<string>? labels = null, string? summary = null)
    {
        var result = await Bridge(b => b.StartAsync(StartRequest(title, labels, summary), default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> NextAsync(
        InternalCellDirectiveResponse current, string stage, StepReceipt receipt, List<InternalChildResult>? children = null)
    {
        var result = await Bridge(b => b.NextStepAsync(NextRequest(current, stage, receipt, children), default));
        result.Ok.Should().BeTrue($"next-step at '{stage}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> DriveToAsync(string title, string stage)
    {
        var r = await StartAsync(title);
        foreach (var s in new[] { "plan", "implement", "verify", "review" })
        {
            if (s == stage) return r;
            r = await NextAsync(r, s, Receipt(ReceiptStatus.Succeeded));
        }
        return r;
    }

    private async Task<Elsa.Workflows.State.WorkflowState> StoredStateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        return await client.ExportStateAsync();
    }

    private static InternalStep ExpectExecute(InternalCellDirectiveResponse r, string stage)
    {
        var step = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    private static InternalCellDirectiveResponse ChildEnvelope(InternalChildSpawn child, InternalCellDirectiveResponse parent) => new()
    {
        ElsaInstanceId = child.ElsaInstanceId,
        BookmarkToken = child.BookmarkToken,
        WorkflowVersion = parent.WorkflowVersion,
        PackVersion = parent.PackVersion,
        Decision = new InternalCellDecision.Execute(child.Step),
    };

    private static InternalCaller Caller(string tenant = Tenant)
        => new() { TenantId = tenant, SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest StartRequest(
        string title, List<string>? labels = null, string? summary = null, string workflowId = DesktopCyclePolicy.RootWorkflowId) => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = title, Summary = summary ?? string.Empty, Labels = labels ?? new(), Language = "csharp" },
    };

    private static InternalCellNextStepRequest NextRequest(
        InternalCellDirectiveResponse current, string stage, StepReceipt receipt,
        List<InternalChildResult>? children = null, string tenant = Tenant, string? instanceId = null)
        => new()
        {
            RunId = "run-1",
            Caller = Caller(tenant),
            ElsaInstanceId = instanceId ?? current.ElsaInstanceId,
            BookmarkToken = current.BookmarkToken,
            StepSeq = 1,
            StageId = stage,
            Receipt = receipt,
            Children = children,
        };

    private static StepReceipt Receipt(
        ReceiptStatus status, bool? testsPassed = null, bool? reviewApproved = null, string? notes = null) => new()
    {
        Status = status,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
        TestsPassed = testsPassed,
        ReviewApproved = reviewApproved,
        Notes = notes,
    };

    private static ProviderOffer Offer(string provider, ModelTier tier)
        => new() { Provider = provider, Models = new() { new ModelOffer { ModelId = provider + "-" + tier, Tier = tier } } };
}
