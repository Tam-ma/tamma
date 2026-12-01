using Elsa.Extensions;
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

/// <summary>The pure retention rules and the <c>BrainCell:RunRetentionHours</c> option.</summary>
[TestFixture]
public class DesktopRunRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Cutoff = DesktopRunRetention.Cutoff(Now, 48);

    private static RetentionInstance I(string id, string? run, double hoursAgo) => new(id, run, Now.AddHours(-hoursAgo));

    [Test]
    public void Cutoff_IsNowMinusRetentionHours()
    {
        DesktopRunRetention.Cutoff(Now, 48).Should().Be(Now.AddHours(-48));
        DesktopRunRetention.Cutoff(Now, 1).Should().Be(Now.AddHours(-1));
    }

    [TestCase(0)]
    [TestCase(-5)]
    public void Cutoff_RejectsRetentionBelowOneHour(int hours)
        => FluentActions.Invoking(() => DesktopRunRetention.Cutoff(Now, hours))
            .Should().Throw<ArgumentOutOfRangeException>();

    [Test]
    public void SelectExpired_DeletesOnlyRunsIdleLongerThanTheWindow()
    {
        var candidates = new[] { I("a", "run-a", 49), I("b", "run-b", 100) };
        DesktopRunRetention.SelectExpired(candidates, Array.Empty<RetentionInstance>(), Cutoff)
            .Should().BeEquivalentTo("a", "b");
    }

    [Test]
    public void SelectExpired_ExactlyAtTheCutoff_IsKept()
    {
        var atCutoff = new RetentionInstance("a", "run-a", Cutoff);
        DesktopRunRetention.SelectExpired(new[] { atCutoff }, Array.Empty<RetentionInstance>(), Cutoff)
            .Should().BeEmpty();
    }

    [Test]
    public void SelectExpired_KeepsTheWholeRun_WhileAnyInstanceInItIsRecent()
    {
        // Parent parked at fan-in for 60h; one child still moving 1h ago.
        var candidates = new[] { I("parent", "run-1", 60), I("child-1", "run-1", 55) };
        var members = new[] { I("parent", "run-1", 60), I("child-1", "run-1", 55), I("child-2", "run-1", 1) };

        DesktopRunRetention.SelectExpired(candidates, members, Cutoff).Should().BeEmpty();
    }

    [Test]
    public void SelectExpired_DeletesEveryInstanceOfAnExpiredRun_IncludingMembersOutsideThePage()
    {
        var candidates = new[] { I("parent", "run-1", 60) };
        var members = new[] { I("parent", "run-1", 60), I("child-1", "run-1", 50), I("child-2", "run-1", 49) };

        DesktopRunRetention.SelectExpired(candidates, members, Cutoff)
            .Should().BeEquivalentTo("parent", "child-1", "child-2");
    }

    [Test]
    public void SelectExpired_InstancesWithoutCorrelation_AreTheirOwnRun()
    {
        var candidates = new[] { I("x", null, 49), I("y", "", 49) };
        var members = new[] { I("z", null, 1) };

        DesktopRunRetention.SelectExpired(candidates, members, Cutoff).Should().BeEquivalentTo("x", "y");
    }

    [Test]
    public void SelectExpired_IgnoresRecentRunsThatAreNotCandidates()
    {
        var candidates = new[] { I("a", "run-a", 49) };
        var members = new[] { I("a", "run-a", 49), I("other", "run-b", 100) };

        DesktopRunRetention.SelectExpired(candidates, members, Cutoff).Should().Equal("a");
    }

    [Test]
    public void DefinitionIds_AreTheTwoDesktopWorkflows()
        => DesktopRunRetention.DefinitionIds.Should().BeEquivalentTo("desktop-issue-cycle", "desktop-subtask");

    // ── options ─────────────────────────────────────────────────────────

    private static IConfiguration Config(params (string Key, string Value)[] extra)
    {
        var values = new Dictionary<string, string?>
        {
            ["CELL_POOL"] = "desktop",
            ["CELL_ID"] = "desktop-cell-1",
            ["TAMMA_BRAIN_CELL_KEY"] = Convert.ToBase64String(new byte[32]),
        };
        foreach (var (k, v) in extra) values[k] = v;
        return new ConfigurationBuilder().AddInMemoryCollection(values).Build();
    }

    [Test]
    public void Options_DefaultTo48HoursAndHourlySweeps()
    {
        var o = BrainCellOptions.FromConfiguration(Config());
        o.RunRetentionHours.Should().Be(48);
        o.RetentionSweepMinutes.Should().Be(60);
    }

    [Test]
    public void Options_ReadTheBrainCellSection_AndEnvVarsWin()
    {
        BrainCellOptions.FromConfiguration(Config(("BrainCell:RunRetentionHours", "24"), ("BrainCell:RetentionSweepMinutes", "15")))
            .Should().Match<BrainCellOptions>(o => o.RunRetentionHours == 24 && o.RetentionSweepMinutes == 15);
        BrainCellOptions.FromConfiguration(Config(("BrainCell:RunRetentionHours", "24"), ("TAMMA_BRAIN_CELL_RUN_RETENTION_HOURS", "12")))
            .RunRetentionHours.Should().Be(12);
    }

    [TestCase("0")]
    [TestCase("-1")]
    [TestCase("abc")]
    [TestCase("1.5")]
    [TestCase("8761")]
    public void Options_RejectInvalidRetentionHours(string raw)
        => FluentActions.Invoking(() => BrainCellOptions.FromConfiguration(Config(("BrainCell:RunRetentionHours", raw))))
            .Should().Throw<InvalidOperationException>().WithMessage("*RunRetentionHours*");

    [TestCase("0")]
    [TestCase("1441")]
    public void Options_RejectInvalidSweepMinutes(string raw)
        => FluentActions.Invoking(() => BrainCellOptions.FromConfiguration(Config(("BrainCell:RetentionSweepMinutes", raw))))
            .Should().Throw<InvalidOperationException>().WithMessage("*RetentionSweepMinutes*");

    // ── pool gating ─────────────────────────────────────────────────────

    [Test]
    public void AppliesOnlyToEnabledDesktopCells()
    {
        DesktopCellRetentionService.AppliesTo(new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop }).Should().BeTrue();
        DesktopCellRetentionService.AppliesTo(new BrainCellOptions { Enabled = true, Pool = CellPool.Saas }).Should().BeFalse();
        DesktopCellRetentionService.AppliesTo(new BrainCellOptions { Enabled = false }).Should().BeFalse();
    }

    [Test]
    public async Task Service_InASaasPool_IsANoOp_AndNeverTouchesTheStores()
    {
        // No Elsa registered at all: any store access would throw.
        await using var sp = new ServiceCollection().BuildServiceProvider();
        using var metrics = new DesktopCellRetentionMetrics();
        var service = new DesktopCellRetentionService(
            sp.GetRequiredService<IServiceScopeFactory>(),
            new BrainCellOptions { Enabled = true, Pool = CellPool.Saas, CellId = "saas-cell-1" },
            TimeProvider.System, metrics, NullLogger<DesktopCellRetentionService>.Instance);

        (await service.SweepOnceAsync(CancellationToken.None)).Should().Be(0);

        await service.StartAsync(CancellationToken.None);
        await (service.ExecuteTask ?? Task.CompletedTask).WaitAsync(TimeSpan.FromSeconds(5));
        service.ExecuteTask!.IsCompletedSuccessfully.Should().BeTrue();
        await service.StopAsync(CancellationToken.None);
    }
}

/// <summary>
/// Retention against the real Elsa runtime (in-memory management + runtime stores, Desktop
/// workflows seeded as production does): old runs and their bookmarks / activity execution
/// records / execution logs are deleted; recent runs and runs with a recent child are kept.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopCellRetentionExecutionTests
{
    private ServiceProvider _provider = null!;
    private MutableClock _clock = null!;

    [SetUp]
    public async Task SetUp()
    {
        _clock = new MutableClock(DateTimeOffset.UtcNow);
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
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32],
        });
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddSingleton<DesktopCellRetentionMetrics>();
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
    public async Task Sweep_DeletesAnIdleRun_AndItsBookmarksAndLogs_KeepsARecentRun()
    {
        var old = await StartAsync("Old run");
        var recent = await StartAsync("Recent run");
        (await BookmarkCountAsync(old.ElsaInstanceId)).Should().BeGreaterThan(0);
        (await ActivityRecordCountAsync(old.ElsaInstanceId)).Should().BeGreaterThan(0);

        await BackdateAsync(old.ElsaInstanceId, TimeSpan.FromHours(49));

        (await Sweep()).Should().Be(1);

        (await InstanceExistsAsync(old.ElsaInstanceId)).Should().BeFalse();
        (await BookmarkCountAsync(old.ElsaInstanceId)).Should().Be(0);
        (await ActivityRecordCountAsync(old.ElsaInstanceId)).Should().Be(0);
        (await ExecutionLogCountAsync(old.ElsaInstanceId)).Should().Be(0);

        (await InstanceExistsAsync(recent.ElsaInstanceId)).Should().BeTrue();
        (await BookmarkCountAsync(recent.ElsaInstanceId)).Should().BeGreaterThan(0);

        (await Sweep()).Should().Be(0, "a second sweep finds nothing left to delete");
    }

    [Test]
    public async Task Sweep_KeepsAFanOutRunWhileAChildIsRecent_ThenDeletesTheWholeRun()
    {
        var start = await StartAsync("Fan-out retention", labels: new() { "fanout:2" });
        var spawn = await Bridge(b => b.NextStepAsync(Next(start, "plan"), default));
        spawn.Ok.Should().BeTrue();
        var children = spawn.Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>()
            .Subject.Body.Children;
        children.Should().HaveCount(2);

        await BackdateAsync(start.ElsaInstanceId, TimeSpan.FromHours(60));
        await BackdateAsync(children[0].ElsaInstanceId, TimeSpan.FromHours(50));

        (await Sweep()).Should().Be(0, "child 1 was updated recently, so the run is still live");
        (await InstanceExistsAsync(start.ElsaInstanceId)).Should().BeTrue();

        await BackdateAsync(children[1].ElsaInstanceId, TimeSpan.FromHours(49));

        (await Sweep()).Should().Be(3);
        (await InstanceExistsAsync(start.ElsaInstanceId)).Should().BeFalse();
        (await InstanceExistsAsync(children[0].ElsaInstanceId)).Should().BeFalse();
        (await InstanceExistsAsync(children[1].ElsaInstanceId)).Should().BeFalse();
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<long> Sweep()
    {
        var service = new DesktopCellRetentionService(
            _provider.GetRequiredService<IServiceScopeFactory>(),
            _provider.GetRequiredService<BrainCellOptions>(),
            _clock,
            _provider.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);
        return await service.SweepOnceAsync(CancellationToken.None);
    }

    private async Task BackdateAsync(string instanceId, TimeSpan age)
    {
        using var scope = _provider.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .UpdateUpdatedTimestampAsync(instanceId, _clock.GetUtcNow() - age);
    }

    private async Task<bool> InstanceExistsAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }) is not null;
    }

    private async Task<int> BookmarkCountAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var found = await scope.ServiceProvider.GetRequiredService<IBookmarkStore>()
            .FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId });
        return found.Count();
    }

    private async Task<int> ActivityRecordCountAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var found = await scope.ServiceProvider.GetRequiredService<IActivityExecutionStore>()
            .FindManyAsync(new ActivityExecutionRecordFilter { WorkflowInstanceId = instanceId });
        return found.Count();
    }

    private async Task<long> ExecutionLogCountAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var page = await scope.ServiceProvider.GetRequiredService<IWorkflowExecutionLogStore>()
            .FindManyAsync(new WorkflowExecutionLogRecordFilter { WorkflowInstanceId = instanceId },
                Elsa.Common.Models.PageArgs.All);
        return page.TotalCount;
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(string title, List<string>? labels = null)
    {
        var result = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
            Caller = Caller(),
            WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = title, Summary = string.Empty, Labels = labels ?? new(), Language = "csharp" },
            ProtocolVersion = "v2",
        }, default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private static InternalCellNextStepRequest Next(InternalCellDirectiveResponse current, string stage) => new()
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

    private static InternalCaller Caller()
        => new() { TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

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
