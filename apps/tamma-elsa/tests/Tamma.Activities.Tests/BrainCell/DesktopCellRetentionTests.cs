using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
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

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>The pure retention rules and the <c>BrainCell:RunRetentionHours</c> option.</summary>
[TestFixture]
public class DesktopRunRetentionTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 1, 12, 0, 0, TimeSpan.Zero);
    private static readonly RetentionCutoffs Cutoffs = DesktopRunRetention.Cutoffs(Now, 47, 168);

    /// <summary>An instance of run <paramref name="root"/> created 50h ago, last updated <paramref name="hoursAgo"/>.</summary>
    private static RetentionInstance I(string id, string root, double hoursAgo, double createdHoursAgo = 50)
        => new(id, root, Now.AddHours(-createdHoursAgo), Now.AddHours(-hoursAgo));

    private static IEnumerable<string> Ids(IEnumerable<ExpiredRun> runs) => runs.SelectMany(r => r.InstanceIds);

    [Test]
    public void Cutoffs_AreNowMinusTheWindowAndTheMaxAge()
    {
        var c = DesktopRunRetention.Cutoffs(Now, 47, 168);
        c.Idle.Should().Be(Now.AddHours(-47));
        c.MaxAge.Should().Be(Now.AddHours(-168));
    }

    [TestCase(0, 168)]
    [TestCase(-5, 168)]
    [TestCase(47, 0)]
    public void Cutoffs_RejectWindowsBelowOneHour(int hours, int maxAge)
        => FluentActions.Invoking(() => DesktopRunRetention.Cutoffs(Now, hours, maxAge))
            .Should().Throw<ArgumentOutOfRangeException>();

    [Test]
    public void SelectExpired_DeletesOnlyRunsIdleLongerThanTheWindow()
    {
        var members = new[] { I("a", "a", 48), I("b", "b", 100, 120), I("c", "c", 46) };
        Ids(DesktopRunRetention.SelectExpired(members, Cutoffs)).Should().BeEquivalentTo("a", "b");
    }

    [Test]
    public void SelectExpired_ExactlyAtTheCutoff_IsKept()
    {
        var atCutoff = new RetentionInstance("a", "a", Now.AddHours(-50), Cutoffs.Idle);
        DesktopRunRetention.SelectExpired(new[] { atCutoff }, Cutoffs).Should().BeEmpty();
    }

    [Test]
    public void SelectExpired_KeepsTheWholeRun_WhileAnyInstanceInItIsRecent()
    {
        // Parent parked at fan-in for 60h; one child still moving 1h ago.
        var members = new[] { I("parent", "parent", 60, 70), I("child-1", "parent", 55), I("child-2", "parent", 1) };
        DesktopRunRetention.SelectExpired(members, Cutoffs).Should().BeEmpty();
    }

    [Test]
    public void SelectExpired_DeletesEveryInstanceOfAnExpiredRun()
    {
        var members = new[] { I("parent", "parent", 60, 70), I("child-1", "parent", 50), I("child-2", "parent", 48) };
        DesktopRunRetention.SelectExpired(members, Cutoffs).Should().ContainSingle()
            .Which.Should().BeEquivalentTo(new ExpiredRun("parent", new[] { "child-1", "child-2", "parent" }));
    }

    [Test]
    public void SelectExpired_GroupsByRoot_NotByRunId()
    {
        // Two tenants started run "run-1"; the roots differ, so the runs are judged apart.
        var members = new[]
        {
            I("tenant-a-root", "tenant-a-root", 60), I("tenant-a-child", "tenant-a-root", 49),
            I("tenant-b-root", "tenant-b-root", 1),
        };
        Ids(DesktopRunRetention.SelectExpired(members, Cutoffs)).Should().BeEquivalentTo("tenant-a-root", "tenant-a-child");
    }

    [Test]
    public void SelectExpired_HardCap_DeletesAnOldRunEvenWhileItIsFresh()
    {
        var members = new[]
        {
            I("stuck", "stuck", hoursAgo: 0.1, createdHoursAgo: 169), I("stuck-child", "stuck", 0.1, 100),
            I("young", "young", 0.1, createdHoursAgo: 167),
        };
        Ids(DesktopRunRetention.SelectExpired(members, Cutoffs)).Should().BeEquivalentTo("stuck", "stuck-child");
    }

    [Test]
    public void SelectExpired_IgnoresDuplicateRows()
    {
        var members = new[] { I("a", "a", 48), I("a", "a", 48) };
        DesktopRunRetention.SelectExpired(members, Cutoffs).Single().InstanceIds.Should().Equal("a");
    }

    [Test]
    public void SelectExpired_NeverDeletesAnUnfinishedRun()
    {
        var running = new[] { I("live", "live", hoursAgo: 200, createdHoursAgo: 300) with { IsFinished = false } };
        DesktopRunRetention.SelectExpired(running, Cutoffs).Should().BeEmpty();
    }

    [Test]
    public void EffectiveBounds_WithTheDefaults_KeepThePolicyWithHeadroom()
    {
        var o = new BrainCellOptions();
        // Window plus two sweeps (one to notice, one more if the run is busy then).
        DesktopCellRetentionService.EffectiveBound(o).Should().Be(TimeSpan.FromHours(47));
        DesktopCellRetentionService.EffectiveMaxAge(o).Should().Be(TimeSpan.FromHours(167));
        DesktopCellRetentionService.EffectiveBound(new BrainCellOptions { RunRetentionHours = 48 })
            .Should().BeGreaterThan(TimeSpan.FromHours(48));
        DesktopCellRetentionService.EffectiveMaxAge(new BrainCellOptions { RunMaxAgeHours = 168 })
            .Should().BeGreaterThan(TimeSpan.FromHours(168));
    }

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
    public void Options_DefaultTo46Hours30MinuteSweepsAnd166HourCap()
    {
        var o = BrainCellOptions.FromConfiguration(Config());
        o.RunRetentionHours.Should().Be(46);
        o.RetentionSweepMinutes.Should().Be(30);
        o.RunMaxAgeHours.Should().Be(166);
    }

    [Test]
    public void Options_ReadRunMaxAgeHours()
    {
        BrainCellOptions.FromConfiguration(Config(("BrainCell:RunMaxAgeHours", "72"))).RunMaxAgeHours.Should().Be(72);
        BrainCellOptions.FromConfiguration(Config(("BrainCell:RunMaxAgeHours", "72"), ("TAMMA_BRAIN_CELL_RUN_MAX_AGE_HOURS", "24")))
            .RunMaxAgeHours.Should().Be(24);
    }

    [TestCase("0")]
    [TestCase("x")]
    [TestCase("8761")]
    public void Options_RejectInvalidRunMaxAgeHours(string raw)
        => FluentActions.Invoking(() => BrainCellOptions.FromConfiguration(Config(("BrainCell:RunMaxAgeHours", raw))))
            .Should().Throw<InvalidOperationException>().WithMessage("*RunMaxAgeHours*");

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
    private ElsaRuntimeHarness.Host _provider = null!;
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
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddSingleton<DesktopCellRetentionMetrics>();
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);

        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public async Task Sweep_DeletesAnIdleFinishedRun_AndItsBookmarksAndLogs_KeepsRunningAndRecentRuns()
    {
        var old = await StartAsync("Old run");
        var liveOld = await StartAsync("Old running run");
        var recent = await StartAsync("Recent run");
        (await ActivityRecordCountAsync(old.ElsaInstanceId)).Should().BeGreaterThan(0);

        // End "old" and "recent" so they are finished; leave "liveOld" running.
        await CancelAsync(old.ElsaInstanceId);
        await CancelAsync(recent.ElsaInstanceId);

        await BackdateAsync(old.ElsaInstanceId, TimeSpan.FromHours(49));
        await BackdateAsync(liveOld.ElsaInstanceId, TimeSpan.FromHours(49));

        (await Sweep()).Should().Be(1);

        (await InstanceExistsAsync(old.ElsaInstanceId)).Should().BeFalse();
        (await BookmarkCountAsync(old.ElsaInstanceId)).Should().Be(0);
        (await ActivityRecordCountAsync(old.ElsaInstanceId)).Should().Be(0);
        (await ExecutionLogCountAsync(old.ElsaInstanceId)).Should().Be(0);

        (await InstanceExistsAsync(liveOld.ElsaInstanceId)).Should().BeTrue("unfinished runs are never deleted by retention");
        (await InstanceExistsAsync(recent.ElsaInstanceId)).Should().BeTrue();

        (await Sweep()).Should().Be(0, "a second sweep finds nothing left to delete");
    }

    [Test]
    public async Task Sweep_KeepsARunPinnedToAFlowVersionThatNeedsANewerCell()
    {
        var pinned = await StartAsync("Pinned to a newer flow");
        await CancelAsync(pinned.ElsaInstanceId);
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = pinned.ElsaInstanceId }))!;
            instance.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] = "99";
            await store.SaveAsync(instance);
        }
        await BackdateAsync(pinned.ElsaInstanceId, TimeSpan.FromHours(60));

        (await Sweep()).Should().Be(0, "a run a newer cell must finish is left whole for that cell");
        (await InstanceExistsAsync(pinned.ElsaInstanceId)).Should().BeTrue();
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
        await CancelAsync(start.ElsaInstanceId);

        await BackdateAsync(start.ElsaInstanceId, TimeSpan.FromHours(60));
        await BackdateAsync(children[0].ElsaInstanceId, TimeSpan.FromHours(50));

        (await Sweep()).Should().Be(0, "child 1 was updated recently, so the run is still within retention");
        (await InstanceExistsAsync(start.ElsaInstanceId)).Should().BeTrue();

        await BackdateAsync(children[1].ElsaInstanceId, TimeSpan.FromHours(49));

        (await Sweep()).Should().Be(3);
        (await InstanceExistsAsync(start.ElsaInstanceId)).Should().BeFalse();
        (await InstanceExistsAsync(children[0].ElsaInstanceId)).Should().BeFalse();
        (await InstanceExistsAsync(children[1].ElsaInstanceId)).Should().BeFalse();
    }

    [Test]
    public async Task Sweep_TwoTenantsWithTheSameRunId_AreJudgedSeparately()
    {
        var tenantA = await StartAsync("Tenant A", runId: "run-shared", tenantId: "tenant-a");
        var tenantB = await StartAsync("Tenant B", runId: "run-shared", tenantId: "tenant-b");
        tenantA.ElsaInstanceId.Should().NotBe(tenantB.ElsaInstanceId);
        await CancelAsync(tenantA.ElsaInstanceId, "tenant-a");
        await CancelAsync(tenantB.ElsaInstanceId, "tenant-b");

        await BackdateAsync(tenantA.ElsaInstanceId, TimeSpan.FromHours(49));

        (await Sweep()).Should().Be(1, "tenant B's recent run must not keep tenant A's finished run alive");
        (await InstanceExistsAsync(tenantA.ElsaInstanceId)).Should().BeFalse();
        (await BookmarkCountAsync(tenantA.ElsaInstanceId)).Should().Be(0);
        (await InstanceExistsAsync(tenantB.ElsaInstanceId)).Should().BeTrue();

        await BackdateAsync(tenantB.ElsaInstanceId, TimeSpan.FromHours(49));
        (await Sweep()).Should().Be(1);
        (await InstanceExistsAsync(tenantB.ElsaInstanceId)).Should().BeFalse();
    }

    [Test]
    public async Task Sweep_HardCap_DeletesAFinishedRunStartedOverSevenDaysAgo_EvenThoughItWasJustUpdated()
    {
        var stuck = await StartAsync("Stuck run");
        var young = await StartAsync("Young run");
        await CancelAsync(stuck.ElsaInstanceId);
        await CancelAsync(young.ElsaInstanceId);
        // The cap is 166 h, so with the sweep a finished run never reaches 7 days (168 h).
        await SetCreatedAsync(stuck.ElsaInstanceId, TimeSpan.FromHours(166.5));
        await SetCreatedAsync(young.ElsaInstanceId, TimeSpan.FromHours(165.5));

        (await Sweep()).Should().Be(1);
        (await InstanceExistsAsync(stuck.ElsaInstanceId)).Should().BeFalse();
        (await BookmarkCountAsync(stuck.ElsaInstanceId)).Should().Be(0);
        (await InstanceExistsAsync(young.ElsaInstanceId)).Should().BeTrue();
    }

    // ── a question to a person never expires ────────────────────────────

    [Test]
    public async Task Sweep_KeepsAnIssueCycleWhileRunning_AndDeletesOnceFinishedAndPastWindow()
    {
        var (start, wait) = await AskAsync("Waits for a plan decision");
        await SetCreatedAsync(start.ElsaInstanceId, TimeSpan.FromDays(60));
        await BackdateAsync(start.ElsaInstanceId, TimeSpan.FromDays(59));
        (await Sweep()).Should().Be(0, "running runs are never deleted by retention");

        var body = (InternalCellDecision.AwaitHuman)wait.Decision;
        var answered = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = wait.ElsaInstanceId, BookmarkToken = wait.BookmarkToken,
            WaitId = body.Wait.WaitId, Choice = "approve", AnsweredBy = AnsweredBy.User,
        }, default));
        answered.Ok.Should().BeTrue($"{answered.StatusCode} {answered.Error}");
        (await Sweep()).Should().Be(0);

        _clock.Shift = TimeSpan.FromHours(47);
        (await Sweep()).Should().Be(0, "still running");

        await CancelAsync(start.ElsaInstanceId);
        await BackdateAsync(start.ElsaInstanceId, TimeSpan.FromHours(47));
        (await Sweep()).Should().Be(1, "once finished and past retention window, it is deleted");
        (await InstanceExistsAsync(start.ElsaInstanceId)).Should().BeFalse();
    }

    [Test]
    public async Task Sweep_AWaitingRunThatWasCancelled_IsCleanedUpAsUsual()
    {
        var (start, _) = await AskAsync("Cancelled while it waits");
        (await Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId,
        }, default))).Ok.Should().BeTrue();
        (await Sweep()).Should().Be(0);

        _clock.Shift = TimeSpan.FromHours(47);
        (await Sweep()).Should().Be(1);
        (await InstanceExistsAsync(start.ElsaInstanceId)).Should().BeFalse();
    }

    [Test]
    public async Task Sweep_KeepsAWaitForAPerson_WhereverItIsInTheRun_ButNotWhenTheRunHasEnded()
    {
        var old = _clock.GetUtcNow().AddDays(-60);
        await SaveInstanceAsync("tbr-asks", "desktop-coding", null, old, old, finished: false, directive: Asks());
        await SaveInstanceAsync("tbr-root", "desktop-issue-cycle", null, old, old, finished: false);
        await SaveInstanceAsync("tbr-child", "desktop-coding", "tbr-root", old, old, finished: false, directive: Asks());
        await SaveInstanceAsync("tbr-finished", "desktop-coding", null, old, old, finished: true, directive: Asks());
        // The parent failed and left its child behind: nobody can get to that question.
        await SaveInstanceAsync("tbr-failed", "desktop-issue-cycle", null, old, old, finished: true);
        await SaveInstanceAsync("tbr-left-behind", "desktop-coding", "tbr-failed", old, old, finished: true, directive: Asks());

        (await Sweep()).Should().Be(3);
        foreach (var id in new[] { "tbr-asks", "tbr-root", "tbr-child" }) (await InstanceExistsAsync(id)).Should().BeTrue(id);
    }

    private static DesktopStepDirective Asks() => new() { Kind = DesktopDirectiveKinds.AwaitHuman, StageId = "review", WaitId = "w-1", BookmarkId = "b-1" };

    private async Task<(InternalCellDirectiveResponse Start, InternalCellDirectiveResponse Wait)> AskAsync(string title)
    {
        var start = await StartAsync(title, labels: new() { "plan-approval", "tamma:chore" });
        var wait = await Bridge(b => b.NextStepAsync(Next(start, "plan"), default));
        wait.Ok.Should().BeTrue($"{wait.StatusCode} {wait.Error}");
        wait.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        return (start, wait.Value);
    }

    /// <summary>No index here has <c>sample-gone</c>: a run is known by who owns it, not by its flow.</summary>
    [TestCase(true, 50, 50, TestName = "Finished idle")]
    [TestCase(true, 167, 1, TestName = "Finished past the maximum age")]
    public async Task Sweep_DeletesAFinishedRunOfAnyFlow_WithEveryLevelBelowIt_AndNothingElse(bool finished, int createdHoursAgo, int updatedHoursAgo)
    {
        DateTimeOffset now = _clock.GetUtcNow(), created = now.AddHours(-createdHoursAgo), updated = now.AddHours(-updatedHoursAgo);
        await SaveInstanceAsync("tbr-root", "sample-gone", null, created, updated, finished: finished);
        await SaveInstanceAsync("tbr-child", "sample-gone-child", "tbr-root", created, updated, finished: finished);
        await SaveInstanceAsync("tbr-grandchild", "sample-gone-leaf", "tbr-child", created, updated, finished: finished);
        await SaveInstanceAsync("tbr-still-running", "sample-gone", null, created, updated, finished: false);
        await SaveInstanceAsync("not-a-brain-run", "other-workflow", null, created, updated, pool: null, finished: finished);
        await SaveInstanceAsync("tbr-other-pool", "sample-gone", null, created, updated, pool: "saas", finished: finished);

        (await Sweep()).Should().Be(3);
        foreach (var id in new[] { "tbr-root", "tbr-child", "tbr-grandchild" }) (await InstanceExistsAsync(id)).Should().BeFalse(id);
        foreach (var id in new[] { "tbr-still-running", "not-a-brain-run", "tbr-other-pool" }) (await InstanceExistsAsync(id)).Should().BeTrue(id);
    }

    [Test]
    public async Task Sweep_KeepsTheWholeRunWhileAGrandchildIsRecent()
    {
        var now = _clock.GetUtcNow();
        await SaveInstanceAsync("tbr-root", "sample-gone", null, now.AddHours(-60), now.AddHours(-60), finished: true);
        await SaveInstanceAsync("tbr-child", "sample-gone-child", "tbr-root", now.AddHours(-60), now.AddHours(-60), finished: true);
        await SaveInstanceAsync("tbr-grandchild", "sample-gone-leaf", "tbr-child", now.AddHours(-60), now.AddHours(-1), finished: true);
        (await Sweep()).Should().Be(0);
        (await InstanceExistsAsync("tbr-root")).Should().BeTrue();
    }

    [Test]
    public async Task Sweep_MoreThanOneBatchOfCandidates_WithKeptRuns_DeletesEveryExpiredRun()
    {
        // 120 finished roots, all with the same timestamp (ties); every fourth has a recent child, so
        // 30 runs are kept and 90 deleted across two batches.
        const int roots = 120;
        var idle = _clock.GetUtcNow().AddHours(-50);
        var kept = new List<string>();
        var gone = new List<string>();
        for (var i = 0; i < roots; i++)
        {
            var rootId = $"tbr-r{i:000}";
            await SaveInstanceAsync(rootId, DesktopCyclePolicy.RootWorkflowId, parentId: null, idle, idle, finished: true);
            if (i % 4 == 0)
            {
                var childId = $"tbr-c{i:000}";
                await SaveInstanceAsync(childId, DesktopCyclePolicy.ChildWorkflowId, rootId, idle, _clock.GetUtcNow().AddHours(-1), finished: true);
                kept.Add(rootId);
                kept.Add(childId);
            }
            else
            {
                gone.Add(rootId);
            }
        }
        roots.Should().BeGreaterThan(DesktopCellRetentionService.BatchSize);

        (await Sweep()).Should().Be(gone.Count);
        foreach (var id in gone) (await InstanceExistsAsync(id)).Should().BeFalse(id);
        foreach (var id in kept) (await InstanceExistsAsync(id)).Should().BeTrue(id);
        (await Sweep()).Should().Be(0);
    }

    [Test]
    public async Task Sweep_ARunThatCannotBeDeleted_DoesNotBlockTheRunsAfterIt()
    {
        var now = _clock.GetUtcNow();
        // The poisoned run is the oldest, so it comes first in every sweep.
        await SaveInstanceAsync("tbr-poison", DesktopCyclePolicy.RootWorkflowId, parentId: null, now.AddHours(-60), now.AddHours(-60), finished: true);
        await SaveInstanceAsync("tbr-later", DesktopCyclePolicy.RootWorkflowId, parentId: null, now.AddHours(-50), now.AddHours(-50), finished: true);

        var real = _provider.GetRequiredService<IServiceScopeFactory>();
        var failing = new FailingDeleteScopeFactory(real, "tbr-poison");
        var service = new DesktopCellRetentionService(
            failing,
            _provider.GetRequiredService<BrainCellOptions>(),
            _clock,
            _provider.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);

        (await service.SweepOnceAsync(CancellationToken.None)).Should().Be(1);
        (await InstanceExistsAsync("tbr-later")).Should().BeFalse("a failing run is skipped, not a stop");
        (await InstanceExistsAsync("tbr-poison")).Should().BeTrue();
    }

    [Test]
    public async Task Sweep_ARunThatCannotBeRead_DoesNotBlockTheRunsInItsBatch()
    {
        var now = _clock.GetUtcNow();
        await SaveInstanceAsync("tbr-poison", DesktopCyclePolicy.RootWorkflowId, parentId: null, now.AddHours(-60), now.AddHours(-60), finished: true);
        await SaveInstanceAsync("tbr-later", DesktopCyclePolicy.RootWorkflowId, parentId: null, now.AddHours(-50), now.AddHours(-50), finished: true);

        var reads = 0;
        var service = WithFailingReads(f =>
        {
            Interlocked.Increment(ref reads);
            return Mentions(f, "tbr-poison");
        });

        (await service.SweepOnceAsync(CancellationToken.None)).Should().Be(1);
        (await InstanceExistsAsync("tbr-later")).Should().BeFalse("the batch is retried one id at a time");
        (await InstanceExistsAsync("tbr-poison")).Should().BeTrue();
    }

    [Test]
    public async Task Sweep_AWholeUnreadableBatch_DoesNotBlockTheRunsBehindIt()
    {
        var now = _clock.GetUtcNow();
        var size = DesktopCellRetentionService.BatchSize;
        // The oldest full batch cannot be read; the run behind it can.
        for (var i = 0; i < size; i++)
            await SaveInstanceAsync($"tbr-bad-{i:D4}", DesktopCyclePolicy.RootWorkflowId, parentId: null, now.AddHours(-90), now.AddHours(-90), finished: true);
        await SaveInstanceAsync("tbr-good", DesktopCyclePolicy.RootWorkflowId, parentId: null, now.AddHours(-50), now.AddHours(-50), finished: true);

        var service = WithFailingReads(f =>
            (f.Ids?.Any(id => id.StartsWith("tbr-bad-", StringComparison.Ordinal)) ?? false)
            || (f.ParentWorkflowInstanceIds?.Any(id => id.StartsWith("tbr-bad-", StringComparison.Ordinal)) ?? false));

        (await service.SweepOnceAsync(CancellationToken.None)).Should().Be(1);
        (await InstanceExistsAsync("tbr-good")).Should().BeFalse();
    }

    [Test]
    public async Task Sweep_StopsWhenBatchesInARowCannotBeRead()
    {
        var now = _clock.GetUtcNow();
        var size = DesktopCellRetentionService.BatchSize;
        var batches = DesktopCellRetentionService.MaxUnreadableBatchesInARow + 1;
        for (var i = 0; i < size * batches; i++)
            await SaveInstanceAsync($"tbr-run-{i:D4}", DesktopCyclePolicy.RootWorkflowId, parentId: null, now.AddHours(-60), now.AddHours(-60), finished: true);

        var reads = 0;
        var service = WithFailingReads(_ =>
        {
            Interlocked.Increment(ref reads);
            return true;
        });

        (await service.SweepOnceAsync(CancellationToken.None)).Should().Be(0);
        // Each failed batch costs one batch read plus one read per id; the batch after the
        // limit is never tried.
        reads.Should().Be(DesktopCellRetentionService.MaxUnreadableBatchesInARow * (1 + size));
    }

    private static bool Mentions(WorkflowInstanceFilter f, string id)
        => (f.Ids?.Contains(id) ?? false) || (f.ParentWorkflowInstanceIds?.Contains(id) ?? false) || f.Id == id;

    /// <summary>A service whose instance store throws on <c>FindManyAsync</c> when <paramref name="fails"/> says so.</summary>
    private DesktopCellRetentionService WithFailingReads(Func<WorkflowInstanceFilter, bool> fails) => new(
        new FailingReadScopeFactory(_provider.GetRequiredService<IServiceScopeFactory>(), fails),
        _provider.GetRequiredService<BrainCellOptions>(),
        _clock,
        _provider.GetRequiredService<DesktopCellRetentionMetrics>(),
        NullLogger<DesktopCellRetentionService>.Instance);

    /// <summary>Scopes whose <see cref="IWorkflowInstanceStore"/> fails <c>FindManyAsync</c> for chosen filters.</summary>
    private sealed class FailingReadScopeFactory(IServiceScopeFactory inner, Func<WorkflowInstanceFilter, bool> fails) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), fails);

        private sealed class Scope(IServiceScope inner, Func<WorkflowInstanceFilter, bool> fails) : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;
            public object? GetService(Type serviceType)
            {
                var service = inner.ServiceProvider.GetService(serviceType);
                if (serviceType != typeof(IWorkflowInstanceStore) || service is not IWorkflowInstanceStore real)
                    return service;
                var proxy = System.Reflection.DispatchProxy.Create<IWorkflowInstanceStore, FailingStoreProxy>();
                ((FailingStoreProxy)(object)proxy).Init(real, fails);
                return proxy;
            }
            public void Dispose() => inner.Dispose();
        }
    }

    /// <summary>Forwards every call to the real store, except a matching <c>FindManyAsync</c>, which throws.</summary>
    public class FailingStoreProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowInstanceStore _real = null!;
        private Func<WorkflowInstanceFilter, bool> _fails = null!;

        internal void Init(IWorkflowInstanceStore real, Func<WorkflowInstanceFilter, bool> fails)
        {
            _real = real;
            _fails = fails;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
        {
            if (method!.Name == nameof(IWorkflowInstanceStore.FindManyAsync)
                && args is { Length: > 0 } && args[0] is WorkflowInstanceFilter f && _fails(f))
                throw new InvalidOperationException("simulated read failure");
            try { return method.Invoke(_real, args); }
            catch (System.Reflection.TargetInvocationException e) when (e.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(e.InnerException).Throw();
                throw;
            }
        }
    }

    /// <summary>Scopes whose <see cref="IWorkflowInstanceManager"/> fails to delete one instance id.</summary>
    private sealed class FailingDeleteScopeFactory(IServiceScopeFactory inner, string poisonId) : IServiceScopeFactory
    {
        public IServiceScope CreateScope() => new Scope(inner.CreateScope(), poisonId);

        private sealed class Scope(IServiceScope inner, string poisonId) : IServiceScope, IServiceProvider
        {
            public IServiceProvider ServiceProvider => this;
            public object? GetService(Type serviceType)
            {
                var service = inner.ServiceProvider.GetService(serviceType);
                if (serviceType != typeof(IWorkflowInstanceManager) || service is not IWorkflowInstanceManager real)
                    return service;
                var mock = new Moq.Mock<IWorkflowInstanceManager>();
                mock.Setup(m => m.BulkDeleteAsync(Moq.It.IsAny<WorkflowInstanceFilter>(), Moq.It.IsAny<CancellationToken>()))
                    .Returns((WorkflowInstanceFilter f, CancellationToken ct) =>
                        f.Ids is not null && f.Ids.Contains(poisonId)
                            ? throw new InvalidOperationException("simulated delete failure")
                            : real.BulkDeleteAsync(f, ct));
                return mock.Object;
            }
            public void Dispose() => inner.Dispose();
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task CancelAsync(string instanceId, string tenantId = "tenant-a")
    {
        var res = await Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-1", Caller = Caller(tenantId), ElsaInstanceId = instanceId,
        }, default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
    }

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
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var target = _clock.GetUtcNow() - age;
        var instance = await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId });
        if (instance?.WorkflowState?.Properties is not null
            && instance.WorkflowState.Properties.ContainsKey(ElsaBrainCellBridgeService.PropAnsweredAt))
        {
            instance.WorkflowState.Properties[ElsaBrainCellBridgeService.PropAnsweredAt] =
                target.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            instance.UpdatedAt = target;
            await store.SaveAsync(instance);
            return;
        }
        await store.UpdateUpdatedTimestampAsync(instanceId, target);
    }

    private async Task SetCreatedAsync(string instanceId, TimeSpan age)
    {
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        var created = _clock.GetUtcNow() - age;
        instance.CreatedAt = created;
        instance.UpdatedAt = _clock.GetUtcNow();
        if (instance.WorkflowState?.Properties is not null
            && instance.WorkflowState.Properties.ContainsKey(ElsaBrainCellBridgeService.PropAnsweredAt))
        {
            instance.WorkflowState.Properties[ElsaBrainCellBridgeService.PropAnsweredAt] =
                created.ToUnixTimeMilliseconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        await store.SaveAsync(instance);
    }

    private async Task SaveInstanceAsync(string id, string definitionId, string? parentId, DateTimeOffset created, DateTimeOffset updated,
        string? pool = "desktop", bool finished = false, DesktopStepDirective? directive = null)
    {
        using var scope = _provider.CreateScope();
        var instance = new WorkflowInstance
        {
            Id = id,
            DefinitionId = definitionId,
            DefinitionVersionId = definitionId + ":1",
            Version = 1,
            ParentWorkflowInstanceId = parentId,
            CorrelationId = "run-" + id,
            Status = finished ? Elsa.Workflows.WorkflowStatus.Finished : Elsa.Workflows.WorkflowStatus.Running,
            SubStatus = finished ? Elsa.Workflows.WorkflowSubStatus.Finished : Elsa.Workflows.WorkflowSubStatus.Suspended,
            WorkflowState = new Elsa.Workflows.State.WorkflowState
            {
                Id = id, DefinitionId = definitionId, DefinitionVersionId = definitionId + ":1", DefinitionVersion = 1,
                Properties = pool is null ? new Dictionary<string, object>() : new Dictionary<string, object>
                {
                    [ElsaBrainCellBridgeService.PropTenant] = "tenant-a", [ElsaBrainCellBridgeService.PropPool] = pool,
                },
            },
            CreatedAt = created,
            UpdatedAt = updated,
        };
        instance.WorkflowState.Status = instance.Status;
        if (directive is not null)
            instance.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = JsonSerializer.Serialize(directive, DesktopStepMailbox.Json);
        await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().SaveAsync(instance);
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

    private async Task<InternalCellDirectiveResponse> StartAsync(
        string title, List<string>? labels = null, string? runId = null, string tenantId = "tenant-a")
    {
        var result = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId ?? "run-" + Guid.NewGuid().ToString("N")[..8],
            Caller = Caller(tenantId),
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

    private static InternalCaller Caller(string tenantId = "tenant-a")
        => new() { TenantId = tenantId, SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        public TimeSpan Shift { get; set; }
        public override DateTimeOffset GetUtcNow() => start + Shift;
    }
}
