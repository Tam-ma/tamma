using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>The <c>BrainCell:ParkedRunHours</c> option and the deadline rule (audit item 12).</summary>
[TestFixture]
public class BrainCellParkedRunRuleTests
{
    private static IConfiguration Config(string pool, params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["CELL_POOL"] = pool,
            ["CELL_ID"] = "cell-1",
            ["TAMMA_BRAIN_CELL_KEY"] = Convert.ToBase64String(new byte[32]),
        };
        foreach (var (k, v) in extra) values[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Test]
    public void Options_DefaultTo24Hours_BelowTheDesktopRetentionWindow()
    {
        var o = BrainCellOptions.FromConfiguration(Config("saas"));
        o.ParkedRunHours.Should().Be(24);
        o.ParkedRunHours.Should().BeLessThan(o.RunRetentionHours, "a Desktop run gets its typed end before retention deletes it");
    }

    [Test]
    public void Options_ReadTheSection_AndTheEnvVarWins()
    {
        BrainCellOptions.FromConfiguration(Config("saas", ("BrainCell:ParkedRunHours", "72"))).ParkedRunHours.Should().Be(72);
        BrainCellOptions.FromConfiguration(Config("saas", ("BrainCell:ParkedRunHours", "72"), ("TAMMA_BRAIN_CELL_PARKED_RUN_HOURS", "6")))
            .ParkedRunHours.Should().Be(6);
    }

    [TestCase("0")]
    [TestCase("-1")]
    [TestCase("x")]
    [TestCase("8761")]
    public void Options_RejectInvalidHours(string raw)
        => FluentActions.Invoking(() => BrainCellOptions.FromConfiguration(Config("saas", ("BrainCell:ParkedRunHours", raw))))
            .Should().Throw<InvalidOperationException>().WithMessage("*ParkedRunHours*");

    [Test]
    public void AppliesToEveryEnabledPool()
    {
        BrainCellParkedRunService.AppliesTo(new BrainCellOptions { Enabled = true, Pool = CellPool.Saas }).Should().BeTrue();
        BrainCellParkedRunService.AppliesTo(new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop }).Should().BeTrue();
        BrainCellParkedRunService.AppliesTo(new BrainCellOptions { Enabled = false }).Should().BeFalse();
    }

    [Test]
    public void IdleBefore_IsNowMinusTheDeadline_AndRejectsLessThanAnHour()
    {
        var now = new DateTimeOffset(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);
        BrainCellParkedRunService.IdleBefore(now, 24).Should().Be(now.AddHours(-24));
        FluentActions.Invoking(() => BrainCellParkedRunService.IdleBefore(now, 0)).Should().Throw<ArgumentOutOfRangeException>();
    }

    [Test]
    public void DefinitionIds_CoverEveryBridgeRootAndTheSubtaskChild()
        => BrainCellParkedRunService.DefinitionIds.Should()
            .Contain(ElsaBrainCellBridgeService.RootWorkflows.Values)
            .And.Contain(Tamma.ElsaServer.Workflows.DesktopSubtaskWorkflow.WorkflowDefinitionId);
}

/// <summary>
/// The parked-run deadline against the real Elsa runtime, in both pools: a run no client came
/// back to ends <c>run_expired</c> with its children; a live run, and a run waiting on a person,
/// are left alone.
/// </summary>
[TestFixture(CellPool.Saas)]
[TestFixture(CellPool.Desktop)]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellParkedRunExecutionTests(CellPool pool)
{
    private ServiceProvider _provider = null!;
    private MutableClock _clock = null!;
    private static readonly TimeSpan PastDeadline = TimeSpan.FromHours(BrainCellOptions.DefaultParkedRunHours + 1);
    private static readonly TimeSpan BeforeDeadline = TimeSpan.FromHours(BrainCellOptions.DefaultParkedRunHours - 1);

    [SetUp]
    public async Task SetUp()
    {
        _clock = new MutableClock(DateTimeOffset.UtcNow);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(pool == CellPool.Desktop ? CellCapabilityPolicy.Desktop : CellCapabilityPolicy.Saas);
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
            Enabled = true, Pool = pool, CellId = "cell-1", Key = new byte[32],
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
    public async Task AParkedFanOutRun_PastTheDeadline_EndsRunExpired_WithItsChildrenEnded()
    {
        var (root, children) = await FanOutAsync("Parked fan-out");
        await BackdateAsync(root.ElsaInstanceId, PastDeadline);
        foreach (var c in children) await BackdateAsync(c, PastDeadline);

        (await Sweep()).Should().Be(1);

        var rootState = await StateAsync(root.ElsaInstanceId);
        rootState.Status.Should().Be(WorkflowStatus.Finished);
        Directive(rootState).Should().Match<DesktopStepDirective>(d =>
            d.Kind == DesktopDirectiveKinds.Halt && d.ReasonCode == ElsaBrainCellBridgeService.RunExpiredCode);
        (await BookmarkCountAsync(root.ElsaInstanceId)).Should().Be(0);
        (await EventsAsync(root.ElsaInstanceId)).Should()
            .Contain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired && e.ReasonCode == ElsaBrainCellBridgeService.CellDeadlineCode)
            .And.Contain(e => e.Kind == DesktopRunEventKinds.RunFinished && e.ReasonCode == ElsaBrainCellBridgeService.RunExpiredCode);

        foreach (var child in children)
        {
            var childState = await StateAsync(child);
            childState.Status.Should().Be(WorkflowStatus.Finished, "the run's children end with it");
            Directive(childState)!.ReasonCode.Should().Be(ElsaBrainCellBridgeService.RunExpiredCode);
            (await BookmarkCountAsync(child)).Should().Be(0);
        }

        // A client that comes back gets the typed end, not an opaque error.
        var back = await Bridge(b => b.NextStepAsync(Next(root, "implement"), default));
        back.Ok.Should().BeFalse();
        var resumed = await Bridge(b => b.RespondAsync(Resume(root), default));
        resumed.Ok.Should().BeTrue($"{resumed.StatusCode} {resumed.Error}");
        resumed.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.RunExpired);

        (await Sweep()).Should().Be(0, "a closed run is not closed twice");

        var cancel = await Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        cancel.Ok.Should().BeTrue();
        cancel.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.RunExpired, "a cancel after the deadline answers how the run ended");
    }

    [Test]
    public async Task AParkedStep_PastTheDeadline_EndsRunExpired()
    {
        var run = await StartAsync("Parked plan step");
        await BackdateAsync(run.ElsaInstanceId, PastDeadline);

        (await Sweep()).Should().Be(1);
        Directive(await StateAsync(run.ElsaInstanceId))!.ReasonCode.Should().Be(ElsaBrainCellBridgeService.RunExpiredCode);
    }

    [Test]
    public async Task AnActiveRun_IsUntouched()
    {
        var active = await StartAsync("Active run");
        await BackdateAsync(active.ElsaInstanceId, BeforeDeadline);

        (await Sweep()).Should().Be(0);
        var state = await StateAsync(active.ElsaInstanceId);
        state.Status.Should().Be(WorkflowStatus.Running);
        (await BookmarkCountAsync(active.ElsaInstanceId)).Should().BeGreaterThan(0);
        (await Bridge(b => b.NextStepAsync(Next(active, "plan"), default))).Ok.Should().BeTrue("the run carries on");
    }

    [Test]
    public async Task AFanOutRun_WithARecentChild_IsUntouched()
    {
        var (root, children) = await FanOutAsync("Fan-out with a live child");
        await BackdateAsync(root.ElsaInstanceId, PastDeadline);
        await BackdateAsync(children[0], PastDeadline);
        await BackdateAsync(children[1], BeforeDeadline);

        (await Sweep()).Should().Be(0, "the parent waits at fan-in while a child is still moving");
        (await StateAsync(root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        foreach (var c in children) (await StateAsync(c)).Status.Should().Be(WorkflowStatus.Running);
    }

    [Test]
    public async Task ARunWaitingOnAPerson_IsUntouched()
    {
        var run = await StartAsync("Needs a plan decision", labels: new() { "plan-approval" });
        var wait = await Bridge(b => b.NextStepAsync(Next(run, "plan"), default));
        wait.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        await BackdateAsync(run.ElsaInstanceId, PastDeadline);

        (await Sweep()).Should().Be(0, "a question waits until it is answered");
        (await StateAsync(run.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<int> Sweep()
    {
        var service = new BrainCellParkedRunService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        return await service.SweepOnceAsync(CancellationToken.None);
    }

    private async Task<(InternalCellDirectiveResponse Root, List<string> Children)> FanOutAsync(string title)
    {
        var start = await StartAsync(title, labels: new() { "fanout:2" });
        var spawn = await Bridge(b => b.NextStepAsync(Next(start, "plan"), default));
        spawn.Ok.Should().BeTrue($"{spawn.StatusCode} {spawn.Error}");
        var body = spawn.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.Children.Should().HaveCount(2);
        return (spawn.Value, body.Children.Select(c => c.ElsaInstanceId).ToList());
    }

    private async Task BackdateAsync(string instanceId, TimeSpan age)
    {
        using var scope = _provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .UpdateUpdatedTimestampAsync(instanceId, _clock.GetUtcNow() - age);
    }

    private async Task<Elsa.Workflows.State.WorkflowState> StateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var instance = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId });
        return instance!.WorkflowState;
    }

    private static DesktopStepDirective? Directive(Elsa.Workflows.State.WorkflowState state)
        => state.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw) ? DesktopStepMailbox.Read(raw) : null;

    private async Task<int> BookmarkCountAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var found = await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId });
        return found.Count();
    }

    private async Task<List<RunEventDto>> EventsAsync(string instanceId)
    {
        var result = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = instanceId,
        }, default));
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        return result.Value!.Events;
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(string title, List<string>? labels = null)
    {
        var result = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
            Caller = Caller(),
            WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = title, Summary = string.Empty, Labels = (labels ?? new()).Append("tamma:chore").ToList(), Language = "csharp" },
            ProtocolVersion = "v2",
        }, default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private InternalCellNextStepRequest Next(InternalCellDirectiveResponse current, string stage) => new()
    {
        RunId = "run-1",
        Caller = Caller(),
        ElsaInstanceId = current.ElsaInstanceId,
        BookmarkToken = current.BookmarkToken,
        StepSeq = 1,
        StageId = stage,
        Receipt = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
        },
    };

    /// <summary>A client coming back after its suspension: it asks the cell where the run stands.</summary>
    private InternalCellRespondRequest Resume(InternalCellDirectiveResponse current) => new()
    {
        RunId = "run-1",
        Caller = Caller(),
        ElsaInstanceId = current.ElsaInstanceId,
        BookmarkToken = current.BookmarkToken,
        ResumeState = ResumeState.Suspended,
    };

    private InternalCaller Caller()
        => new() { TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = pool };

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private readonly DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
    }
}
