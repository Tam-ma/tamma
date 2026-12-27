using System.Collections.Concurrent;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
using Medallion.Threading;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Guarantees for idle sweep selection, parked-run expiry over the full linked tree,
/// unreadable check-wait protection, explicit cancel intent recovery, client-reported expiry,
/// explicit cancel through finished children, and Desktop retention quota accounting.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public sealed class BrainCellIdleRulesGuaranteeTests
{
    private const CellPool Pool = CellPool.Desktop;
    private static readonly DateTimeOffset BaseNow = new(2026, 6, 1, 12, 0, 0, TimeSpan.Zero);

    private sealed class MutableClock(DateTimeOffset initial) : TimeProvider
    {
        private DateTimeOffset _now = initial;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now += delta;
    }

    private sealed class LogSink : ILoggerProvider
    {
        public ConcurrentQueue<(LogLevel Level, string Category, string Message)> Entries { get; } = new();
        public ILogger CreateLogger(string categoryName) => new EntryLogger(categoryName, Entries);
        public void Dispose() { }

        private sealed class EntryLogger(string category, ConcurrentQueue<(LogLevel, string, string)> entries) : ILogger
        {
            public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
            public bool IsEnabled(LogLevel logLevel) => true;
            public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
                => entries.Enqueue((logLevel, category, formatter(state, exception)));
        }
    }

    private sealed class BlockingKeyLockProvider : IDistributedLockProvider
    {
        private readonly HashSet<string> _blocked = new(StringComparer.Ordinal);
        public void Block(string key) => _blocked.Add(key);

        public IDistributedLock CreateLock(string name) => new KeyLock(name, _blocked);

        private sealed class KeyLock(string name, HashSet<string> blocked) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => blocked.Contains(name) ? null : new Handle();
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => TryAcquire(timeout ?? default, cancellationToken) ?? throw new TimeoutException($"Lock '{name}' is held.");
            public ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => ValueTask.FromResult(TryAcquire(timeout, cancellationToken));
            public ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => ValueTask.FromResult(Acquire(timeout, cancellationToken));

            private sealed class Handle : IDistributedSynchronizationHandle
            {
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose() { }
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
        }
    }

    private static BrainFlowFile[] StandardFlows() => WithEngines(new[]
    {
        File("idle-single", Flow("", S("work"), S("after"))),
        File("idle-leaf", Flow("", S("leaf_work"), S("leaf_after")), NoInputs),
        File("idle-leaf-wait", Flow("", S("leaf_prep"), Gate("leaf_ask", """ "timeout": "none" """), S("leaf_after")), NoInputs),
        File("idle-mid", Flow("", S("m1"), Sub("call_leaf", "idle-leaf", Plain), S("m2")), NoInputs),
        File("idle-mid-wait", Flow("", S("m1"), Sub("call_leaf", "idle-leaf-wait", Plain), S("m2")), NoInputs),
        File("idle-root-2", Flow("", S("r1"), Sub("call_child", "idle-leaf", Plain), S("r2"))),
        File("idle-root-2-ask", Flow("", S("r1"),
            Sub("call_child", "idle-leaf", """ "routes": {"completed": "next", "escalated": "escalate", "halted": {"ask": {"answers": "orchestrator"}}} """),
            S("r2"))),
        File("idle-root-2-wait", Flow("", S("r1"), Sub("call_child", "idle-leaf-wait", Plain), S("r2"))),
        File("idle-root-3", Flow("", S("r1"), Sub("call_mid", "idle-mid", Plain), S("r2"))),
        File("idle-root-3-wait", Flow("", S("r1"), Sub("call_mid", "idle-mid-wait", Plain), S("r2"))),
        File("idle-fan3-leaf", Flow("", S("leaf_work")), NoInputs),
        File("idle-fan3-root", Flow("",
            S("f1_prep"),
            """{ "stage_id": "f1", "title": "F1", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f1_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "idle-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("f2_prep"),
            """{ "stage_id": "f2", "title": "F2", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f2_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "idle-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("f3_prep"),
            """{ "stage_id": "f3", "title": "F3", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f3_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "idle-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("park_here"))),
    });

    private static StepReceipt Done() => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    private static async Task<InternalCellDirectiveResponse> StartAsync(TestCell cell, string flowId, string runId, params string[] extraCaps)
    {
        var req = StartRequest(flowId, Pool);
        var caps = req.Capabilities!.Concat(extraCaps).Distinct(StringComparer.Ordinal).ToList();
        var res = await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = flowId, Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = caps, RunContext = req.RunContext,
        }, default));
        res.Ok.Should().BeTrue($"start {flowId} failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static async Task<InternalCellDirectiveResponse> NextAsync(
        TestCell cell, string runId, string instanceId, string bookmarkToken, string stageId,
        StepReceipt? receipt = null, List<InternalChildResult>? children = null, params string[] extraCaps)
    {
        var req = StartRequest("idle-single", Pool);
        var caps = req.Capabilities!.Concat(extraCaps).Distinct(StringComparer.Ordinal).ToList();
        var res = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = req.Caller, ElsaInstanceId = instanceId, BookmarkToken = bookmarkToken,
            StepSeq = 1, StageId = stageId, Receipt = receipt ?? Done(), Children = children, Capabilities = caps,
        }, default));
        res.Ok.Should().BeTrue($"next {stageId} failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static async Task MutateAsync(TestCell cell, string instanceId, Action<WorkflowInstance> mutate)
    {
        using var scope = cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
        mutate(inst);
        await store.SaveAsync(inst);
    }

    private static async Task SetAgeAsync(TestCell cell, string instanceId, MutableClock clock, TimeSpan age)
    {
        var ts = clock.GetUtcNow() - age;
        await MutateAsync(cell, instanceId, inst =>
        {
            inst.CreatedAt = ts;
            inst.UpdatedAt = ts;
            inst.WorkflowState.CreatedAt = ts;
            inst.WorkflowState.UpdatedAt = ts;
        });
    }

    private static async Task<WorkflowInstance> LoadAsync(TestCell cell, string instanceId)
    {
        using var scope = cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindAsync(new WorkflowInstanceFilter { Id = instanceId }))!;
    }

    // ── Point 1: Idle sweep selection, unreadable page abort + warning log, >500 candidates & equal timestamps ──

    [Test]
    public async Task Point1_IdleSweep_UnreadableRowInPage_AbortsIdlePhaseLogsIdAndErrorTypeAndLeavesHealthyIdleOpen()
    {
        var clock = new MutableClock(BaseNow);
        var logs = new LogSink();
        string? brokenId = null;

        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock, change: services =>
        {
            services.AddSingleton<ILoggerProvider>(logs);
            DecorateStore(services, filter =>
            {
                if (brokenId is not null
                    && (string.Equals(filter.Id, brokenId, StringComparison.Ordinal)
                        || (filter.Ids is { } ids && ids.Contains(brokenId))))
                    throw new InvalidOperationException("secret-tenant-payload-must-not-appear");
            });
        });

        var broken = await StartAsync(cell, "idle-single", "run-p1-broken");
        var healthy = await StartAsync(cell, "idle-single", "run-p1-healthy");
        var markedCancel = await StartAsync(cell, "idle-single", "run-p1-cancel");
        await SetAgeAsync(cell, broken.ElsaInstanceId, clock, TimeSpan.FromHours(30));
        await SetAgeAsync(cell, healthy.ElsaInstanceId, clock, TimeSpan.FromHours(28));
        await MutateAsync(cell, markedCancel.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
        });

        brokenId = broken.ElsaInstanceId;
        logs.Entries.Clear();

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<ILogger<BrainCellParkedRunService>>());
        var closed = await svc.SweepOnceAsync(default);

        // Cancel phase stays independent and finishes the marked cancel.
        closed.Should().Be(1);
        (await LoadAsync(cell, markedCancel.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);

        // Idle phase aborted on unreadable page: healthy idle run stays open.
        (await LoadAsync(cell, healthy.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            "an unreadable row in the idle page aborts the idle pass and closes nothing from it");

        // Warning log carries failure type and instance id, never content, owner, or tenant.
        var caller = Caller(Pool);
        var idleWarnings = logs.Entries
            .Where(e => e.Level == LogLevel.Warning && e.Category.Contains("BrainCellParkedRunService", StringComparison.Ordinal))
            .Select(e => e.Message)
            .ToList();
        idleWarnings.Should().Contain(m =>
            m.Contains(nameof(InvalidOperationException), StringComparison.Ordinal)
            && m.Contains(brokenId, StringComparison.Ordinal),
            "unreadable record must emit a warning naming the failure kind and instance id");
        idleWarnings.Should().NotContain(m =>
            m.Contains("secret-tenant-payload", StringComparison.Ordinal)
            || m.Contains(caller.TenantId, StringComparison.Ordinal)
            || m.Contains(caller.SeatId, StringComparison.Ordinal));
    }

    [Test]
    public async Task Point1_IdleSweep_Over500CandidatesAndEqualTimestamps_SelectsOldest500DeterministicallyWithNoRandomStart()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock, change: services =>
        {
            DecorateStore(services, _ => { });
        });

        var template = await StartAsync(cell, "idle-single", "run-p1-template");
        var past = clock.GetUtcNow().AddHours(-30);
        var equalTime = past.AddSeconds(495);

        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var src = (await store.FindAsync(new WorkflowInstanceFilter { Id = template.ElsaInstanceId }))!;
            var serializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();
            var json = serializer.Serialize(src.WorkflowState);
            await store.DeleteAsync(new WorkflowInstanceFilter { Id = template.ElsaInstanceId });

            // 505 eligible runs: 000..494 strictly ordered by timestamp, 495..504 sharing equalTime.
            for (var i = 0; i < 505; i++)
            {
                var id = $"idle-cand-{i:D4}";
                var st = serializer.Deserialize(json);
                st.Id = id;
                var ts = i < 495 ? past.AddSeconds(i) : equalTime;
                await store.SaveAsync(new WorkflowInstance
                {
                    Id = id, DefinitionId = src.DefinitionId, DefinitionVersionId = src.DefinitionVersionId,
                    Version = src.Version, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
                    CreatedAt = ts, UpdatedAt = ts, WorkflowState = st,
                });
            }
        }

        var svc = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);

        var closed = await svc.SweepOnceAsync(default);
        closed.Should().Be(500);

        // Oldest 500 (0000..0499) must be closed; 0500..0504 (after equal-timestamp tie-break) remain open.
        for (var i = 0; i < 500; i++)
            (await LoadAsync(cell, $"idle-cand-{i:D4}")).Status.Should().Be(WorkflowStatus.Finished, $"candidate {i:D4} is in the oldest 500");
        for (var i = 500; i < 505; i++)
            (await LoadAsync(cell, $"idle-cand-{i:D4}")).Status.Should().Be(WorkflowStatus.Running, $"candidate {i:D4} is beyond the 500 limit");
    }

    // ── Point 2: ExpireParkedRunAsync full linked tree + finished children locked/checked + no IsParkedExpiredRun shortcut ──

    [Test]
    public async Task Point2_ExpireParkedRun_RecentlyExpiredChildUnderOldRoot_KeepsRootOpen()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock);

        var root = await StartAsync(cell, "idle-root-2", "run-p2-recent-exp");
        var spawned = await NextAsync(cell, "run-p2-recent-exp", root.ElsaInstanceId, root.BookmarkToken, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();

        await MutateAsync(cell, child.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Halt,
                StageId = "leaf_work",
                ReasonCode = ElsaBrainCellBridgeService.RunExpiredCode,
                Message = "expired",
            });
        });
        await SetAgeAsync(cell, root.ElsaInstanceId, clock, TimeSpan.FromHours(30));
        await SetAgeAsync(cell, child.ElsaInstanceId, clock, TimeSpan.FromHours(1));

        using var scope = cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var closed = await bridge.ExpireParkedRunAsync(
            root.ElsaInstanceId, BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), 24), default);

        closed.Should().BeFalse("a recently expired child keeps the root open under the idle timestamp rule");
        (await LoadAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    [TestCase("other-seat", false, false)]
    [TestCase("", false, false)]
    [TestCase("other-seat", true, false)]
    [TestCase("", false, true)]
    public async Task Point2_ExpireParkedRun_DescendantWithOtherSeatOrMissingOwner_StopsClosingAndNeverChangesDescendant(
        string seatValue, bool recent, bool waiting)
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock);

        var flowId = waiting ? "idle-root-2-wait" : "idle-root-2";
        var runId = $"run-p2-own-{seatValue}-{recent}-{waiting}";
        var root = await StartAsync(cell, flowId, runId);
        var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
        if (waiting)
            await NextAsync(cell, runId, child.ElsaInstanceId, child.BookmarkToken, "leaf_prep");

        await MutateAsync(cell, child.ElsaInstanceId, inst =>
        {
            if (string.IsNullOrEmpty(seatValue))
                inst.WorkflowState.Properties.Remove(ElsaBrainCellBridgeService.PropSeat);
            else
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = seatValue;
        });
        await SetAgeAsync(cell, root.ElsaInstanceId, clock, TimeSpan.FromHours(30));
        await SetAgeAsync(cell, child.ElsaInstanceId, clock, recent ? TimeSpan.FromHours(1) : TimeSpan.FromHours(30));

        using var scope = cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var closed = await bridge.ExpireParkedRunAsync(
            root.ElsaInstanceId, BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), 24), default);

        closed.Should().BeFalse("any linked descendant whose ownership cannot be verified or that is recent/waiting stops closing");
        (await LoadAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    [Test]
    public async Task Point2_ExpireParkedRun_FinishedChildLockedElsewhere_StopsClosing()
    {
        var clock = new MutableClock(BaseNow);
        var locks = new BlockingKeyLockProvider();
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock, change: services =>
        {
            services.AddSingleton<IDistributedLockProvider>(locks);
        });

        var root = await StartAsync(cell, "idle-root-2", "run-p2-fin-locked");
        var spawned = await NextAsync(cell, "run-p2-fin-locked", root.ElsaInstanceId, root.BookmarkToken, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
        var child2 = await NextAsync(cell, "run-p2-fin-locked", child.ElsaInstanceId, child.BookmarkToken, "leaf_work");
        await NextAsync(cell, "run-p2-fin-locked", child2.ElsaInstanceId, child2.BookmarkToken, "leaf_after");
        (await LoadAsync(cell, child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);

        await SetAgeAsync(cell, root.ElsaInstanceId, clock, TimeSpan.FromHours(30));
        await SetAgeAsync(cell, child.ElsaInstanceId, clock, TimeSpan.FromHours(30));
        locks.Block(WorkflowInstanceLock.KeyForInstance(child.ElsaInstanceId));

        using var scope = cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        await FluentActions.Awaiting(() => bridge.ExpireParkedRunAsync(
                root.ElsaInstanceId, BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), 24), default))
            .Should().ThrowAsync<TimeoutException>("all descendants including finished ones must be locked");
        (await LoadAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    [Test]
    public async Task Point2_ExpireParkedRun_FinishedChildChangedDuringLocking_StopsClosing()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock);

        var root = await StartAsync(cell, "idle-root-2", "run-p2-fin-changed");
        var spawned = await NextAsync(cell, "run-p2-fin-changed", root.ElsaInstanceId, root.BookmarkToken, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
        var child2 = await NextAsync(cell, "run-p2-fin-changed", child.ElsaInstanceId, child.BookmarkToken, "leaf_work");
        await NextAsync(cell, "run-p2-fin-changed", child2.ElsaInstanceId, child2.BookmarkToken, "leaf_after");
        (await LoadAsync(cell, child.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);

        await SetAgeAsync(cell, root.ElsaInstanceId, clock, TimeSpan.FromHours(30));
        await SetAgeAsync(cell, child.ElsaInstanceId, clock, TimeSpan.FromHours(30));

        using var scope = cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        bridge.BeforeChildLocksForTesting = () => SetAgeAsync(cell, child.ElsaInstanceId, clock, TimeSpan.FromHours(29));

        var closed = await bridge.ExpireParkedRunAsync(
            root.ElsaInstanceId, BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), 24), default);

        closed.Should().BeFalse("a finished child that changes before all descendant locks are acquired stops closing");
        (await LoadAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    [Test]
    public async Task Point2_ExpireParkedRun_FinishedChildRequiringNewerEngine_StopsClosing()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock);

        var root = await StartAsync(cell, "idle-root-2", "run-p2-fin-engine");
        var spawned = await NextAsync(cell, "run-p2-fin-engine", root.ElsaInstanceId, root.BookmarkToken, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
        var child2 = await NextAsync(cell, "run-p2-fin-engine", child.ElsaInstanceId, child.BookmarkToken, "leaf_work");
        await NextAsync(cell, "run-p2-fin-engine", child2.ElsaInstanceId, child2.BookmarkToken, "leaf_after");

        await MutateAsync(cell, child.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropRequiresEngine] = (BrainEngine.ApiVersion + 1).ToString();
        });
        await SetAgeAsync(cell, root.ElsaInstanceId, clock, TimeSpan.FromHours(30));
        await SetAgeAsync(cell, child.ElsaInstanceId, clock, TimeSpan.FromHours(30));

        using var scope = cell.Services.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var closed = await bridge.ExpireParkedRunAsync(
            root.ElsaInstanceId, BrainCellParkedRunService.IdleBefore(clock.GetUtcNow(), 24), default);

        closed.Should().BeFalse("any descendant requiring a newer engine, including finished ones, stops closing");
        (await LoadAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    // ── Point 3: Truncated checks step JSON protects the run in sweep, retention, and client expiry ──

    [Test]
    public async Task Point3_TruncatedChecksStepJson_ProtectsRunInSweepRetentionAndClientExpiry()
    {
        var clock = new MutableClock(BaseNow);
        var logs = new LogSink();
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock, change: services =>
        {
            services.AddSingleton<DesktopCellRetentionMetrics>();
            services.AddSingleton<ILoggerProvider>(logs);
        });

        var trunc = await StartAsync(cell, "idle-single", "run-p3-trunc");
        var healthy = await StartAsync(cell, "idle-single", "run-p3-healthy");
        await MutateAsync(cell, trunc.ElsaInstanceId, inst =>
        {
            var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(dir with
            {
                StepJson = """{ "exact_calls": [ "forge.pr.checks.wait" """,
            });
        });
        await SetAgeAsync(cell, trunc.ElsaInstanceId, clock, TimeSpan.FromHours(52));
        await SetAgeAsync(cell, healthy.ElsaInstanceId, clock, TimeSpan.FromHours(50));

        // 1. Idle sweep: truncated checks JSON aborts the idle pass, logs warning with id + error type, closes neither.
        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<ILogger<BrainCellParkedRunService>>());
        (await sweep.SweepOnceAsync(default)).Should().Be(0);
        (await LoadAsync(cell, trunc.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, healthy.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        // 2. Client-reported expiry on truncated run: refused, stays running.
        var expired = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-p3-trunc", Caller = Caller(Pool), ElsaInstanceId = trunc.ElsaInstanceId,
            BookmarkToken = trunc.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true,
            Capabilities = StartRequest("idle-single", Pool).Capabilities,
        }, default));
        expired.Ok.Should().BeFalse();
        (await LoadAsync(cell, trunc.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        // 3. Retention sweep: truncated run stays intact while healthy expired run is deleted.
        var retention = new DesktopCellRetentionService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance);
        (await retention.SweepOnceAsync(default)).Should().Be(1);
        (await LoadAsync(cell, trunc.ElsaInstanceId)).Should().NotBeNull("truncated checks step JSON must never be deleted by retention");
    }

    // ── Point 4: Bare Finished/Cancelled without PropCancelRequested + non-catalog child expiry reason ──

    [Test]
    public async Task Point4_BareFinishedCancelledChild_SweepLeavesAlone_ParentStillAsks_AndExplicitCancelCompletes()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock);

        var runId = "run-p4-bare-child";
        var root = await StartAsync(cell, "idle-root-2-ask", runId);
        var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();

        // Simulate bare Finished/Cancelled left by a crash between Elsa CancelAsync and saved reason (no PropCancelRequested).
        await MutateAsync(cell, child.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
        });

        // 1. Background sweep must NOT touch it or record it as a person's cancel.
        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        (await sweep.SweepOnceAsync(default)).Should().Be(0);
        var afterSweep = await LoadAsync(cell, child.ElsaInstanceId);
        DesktopStepMailbox.Read(afterSweep.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .ReasonCode.Should().NotBe("cancelled");

        // 2. Direct next-step, respond, continue on bare child behave as 7b9904a (409 instance_finished, not rewritten to cancel).
        var nextChild = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "leaf_work", Receipt = Done(),
        }, default));
        nextChild.StatusCode.Should().Be(409);

        var contChild = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = child.ElsaInstanceId,
        }, default));
        contChild.StatusCode.Should().Be(409);

        var respChild = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = child.ElsaInstanceId,
            BookmarkToken = child.BookmarkToken, ResumeState = ResumeState.Interrupted,
        }, default));
        respChild.StatusCode.Should().Be(409);

        DesktopStepMailbox.Read((await LoadAsync(cell, child.ElsaInstanceId)).WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .ReasonCode.Should().NotBe("cancelled", "bare Finished/Cancelled must never be recorded as a person cancel");

        // 3. Parent's fan-in route with halted -> ask(orchestrator) MUST still ask its question, not halt as cancelled!
        var fanIn = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = spawned.ElsaInstanceId,
            BookmarkToken = spawned.BookmarkToken, StepSeq = 2, StageId = "call_child",
            Receipt = new StepReceipt { Status = ReceiptStatus.Failed, ExecutedRole = BrainRole.Developer },
            Children = new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Halted } },
        }, default));
        fanIn.Ok.Should().BeTrue($"{fanIn.StatusCode} {fanIn.Error}");
        fanIn.Value!.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>(
            "parent route that asks for a halted child must still ask when the child has no person cancel record");

        // 4. Explicit cancel by a person on a bare Finished/Cancelled run completes it as a cancel.
        var bareRoot = await StartAsync(cell, "idle-root-2", "run-p4-bare-root");
        var bareSpawned = await NextAsync(cell, "run-p4-bare-root", bareRoot.ElsaInstanceId, bareRoot.BookmarkToken, "r1");
        var bareChild = ((InternalCellDecision.SpawnSubWorkflows)bareSpawned.Decision).Body.Children.Single();
        await MutateAsync(cell, bareRoot.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Cancelled;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
        });

        // Sweep leaves bare root AND its running child alone.
        (await sweep.SweepOnceAsync(default)).Should().Be(0);
        (await LoadAsync(cell, bareChild.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            "nothing below a bare Finished/Cancelled run is ended by a sweep");

        // Explicit person cancel completes root and ends child as cancelled.
        var explicitCancel = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = "run-p4-bare-root", Caller = Caller(Pool), ElsaInstanceId = bareRoot.ElsaInstanceId,
        }, default));
        explicitCancel.Ok.Should().BeTrue($"{explicitCancel.StatusCode} {explicitCancel.Error}");
        explicitCancel.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.Cancelled);
        (await LoadAsync(cell, bareChild.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task Point4_NonCatalogChildExpiry_StoresReasonBeforeCancel_AndBareNonCatalogChildIsNotRecordedAsPersonCancel()
    {
        // Build a real coded desktop-issue-cycle cell (children outside the catalog).
        var clock = new MutableClock(BaseNow);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(clock);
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
        services.AddSingleton(new BrainCellOptions { Enabled = true, Pool = Pool, CellId = "cell-noncat", Key = new byte[32] });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        await using var host = await ElsaRuntimeHarness.StartHostAsync(services);
        await SampleFlowCell.SeedAsync(host);

        var caller = Caller(Pool);
        using var scope1 = host.CreateScope();
        var bridge1 = scope1.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();

        var started = (await bridge1.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-noncat-exp",
            Caller = caller,
            WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = "Non-catalog fan-out", Summary = string.Empty, Labels = new() { "fanout:2", "tamma:chore" }, Language = "csharp" },
            ProtocolVersion = BrainCellWire.ProtocolVersion,
        }, default)).Value!;
        var spawned = (await bridge1.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-noncat-exp",
            Caller = caller,
            ElsaInstanceId = started.ElsaInstanceId,
            BookmarkToken = started.BookmarkToken,
            StepSeq = 1,
            StageId = "plan",
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Architect },
        }, default)).Value!;
        var children = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children;
        children.Should().HaveCount(2);

        // Child 0: simulate bare Finished/Cancelled (no PropCancelRequested). Sweep leaves it alone.
        using (var mScope = host.CreateScope())
        {
            var store = mScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var c0 = (await store.FindAsync(new WorkflowInstanceFilter { Id = children[0].ElsaInstanceId }))!;
            c0.Status = WorkflowStatus.Finished;
            c0.SubStatus = WorkflowSubStatus.Cancelled;
            c0.WorkflowState.Status = WorkflowStatus.Finished;
            c0.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
            await store.SaveAsync(c0);
        }
        var sweep = new BrainCellParkedRunService(
            host.GetRequiredService<IServiceScopeFactory>(),
            host.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        (await sweep.SweepOnceAsync(default)).Should().Be(0);
        using (var cScope = host.CreateScope())
        {
            var c0After = (await cScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = children[0].ElsaInstanceId }))!;
            DesktopStepMailbox.Read(c0After.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                .ReasonCode.Should().NotBe("cancelled");
        }

        // Child 1: move child 1 to a timed AwaitHuman (or clear its Execute bookmark so CloseExpiredChildrenAsync
        // takes the non-resume cancel path) and report client expiry on the parent.
        using (var mScope = host.CreateScope())
        {
            var store = mScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var c1 = (await store.FindAsync(new WorkflowInstanceFilter { Id = children[1].ElsaInstanceId }))!;
            var dir1 = DesktopStepMailbox.Read(c1.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            c1.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(dir1 with
            {
                Kind = DesktopDirectiveKinds.AwaitHuman,
                WaitId = "timed-w1",
                ExpiresAtMs = clock.GetUtcNow().AddHours(1).ToUnixTimeMilliseconds(),
            });
            await store.SaveAsync(c1);
        }

        var parentExpired = await bridge1.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-noncat-exp",
            Caller = caller,
            ElsaInstanceId = spawned.ElsaInstanceId,
            BookmarkToken = spawned.BookmarkToken,
            ResumeState = ResumeState.Interrupted,
            Expired = true,
        }, default);
        parentExpired.Ok.Should().BeTrue($"{parentExpired.StatusCode} {parentExpired.Error}");

        using (var cScope = host.CreateScope())
        {
            var c1After = (await cScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
                .FindAsync(new WorkflowInstanceFilter { Id = children[1].ElsaInstanceId }))!;
            c1After.Status.Should().Be(WorkflowStatus.Finished);
            var dirAfter = DesktopStepMailbox.Read(c1After.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
            dirAfter.Kind.Should().Be(DesktopDirectiveKinds.Halt);
            dirAfter.ReasonCode.Should().Be(ElsaBrainCellBridgeService.RunExpiredCode,
                "closing a non-catalog child for expiry must record run_expired/parent_expired rather than leaving a bare cancelled row");
        }
    }

    // ── Point 5: Client-reported expiry checks full linked tree ──

    [Test]
    public async Task Point5_ClientReportedExpiry_UnverifiableOrWaitingDescendantInLinkedTree_RefusesExpiry()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock);

        // Case A: descendant with foreign seat -> refuses expiry, leaves both open.
        var r1 = await StartAsync(cell, "idle-root-2", "run-p5-foreign");
        var s1 = await NextAsync(cell, "run-p5-foreign", r1.ElsaInstanceId, r1.BookmarkToken, "r1");
        var c1 = ((InternalCellDecision.SpawnSubWorkflows)s1.Decision).Body.Children.Single();
        await MutateAsync(cell, c1.ElsaInstanceId, inst =>
        {
            inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = "other-seat";
        });

        var exp1 = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-p5-foreign", Caller = Caller(Pool), ElsaInstanceId = s1.ElsaInstanceId,
            BookmarkToken = s1.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true,
            Capabilities = StartRequest("idle-root-2", Pool).Capabilities,
        }, default));
        exp1.Ok.Should().BeFalse("an unverifiable descendant in the linked tree must refuse client expiry");
        (await LoadAsync(cell, s1.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, c1.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        // Case B: waiting grandchild below a finished middle child -> refuses expiry.
        var r2 = await StartAsync(cell, "idle-root-3-wait", "run-p5-wait-below-fin");
        var s2 = await NextAsync(cell, "run-p5-wait-below-fin", r2.ElsaInstanceId, r2.BookmarkToken, "r1");
        var m2 = ((InternalCellDecision.SpawnSubWorkflows)s2.Decision).Body.Children.Single();
        var atLeaf = await NextAsync(cell, "run-p5-wait-below-fin", m2.ElsaInstanceId, m2.BookmarkToken, "m1");
        var leaf = ((InternalCellDecision.SpawnSubWorkflows)atLeaf.Decision).Body.Children.Single();
        await NextAsync(cell, "run-p5-wait-below-fin", leaf.ElsaInstanceId, leaf.BookmarkToken, "leaf_prep");
        await MutateAsync(cell, m2.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Complete,
                StageId = "m2",
            });
        });

        var exp2 = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-p5-wait-below-fin", Caller = Caller(Pool), ElsaInstanceId = s2.ElsaInstanceId,
            BookmarkToken = s2.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true,
            Capabilities = StartRequest("idle-root-3-wait", Pool).Capabilities,
        }, default));
        exp2.Ok.Should().BeFalse("an open wait on a grandchild below a finished child must refuse client expiry");
        (await LoadAsync(cell, s2.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, leaf.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    // ── Point 6: Explicit cancel reaches live grandchild below finished child without changing finished child ──

    [Test]
    public async Task Point6_ExplicitCancel_ReachesLiveGrandchildBelowFinishedChild_WithoutChangingFinishedChild()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock);

        var runId = "run-p6-fin-mid";
        var root = await StartAsync(cell, "idle-root-3", runId);
        var atMid = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
        var mid = ((InternalCellDecision.SpawnSubWorkflows)atMid.Decision).Body.Children.Single();
        var atLeaf = await NextAsync(cell, runId, mid.ElsaInstanceId, mid.BookmarkToken, "m1");
        var leaf = ((InternalCellDecision.SpawnSubWorkflows)atLeaf.Decision).Body.Children.Single();

        // Mark mid Finished/Finished while leaf is still Running.
        await MutateAsync(cell, mid.ElsaInstanceId, inst =>
        {
            inst.Status = WorkflowStatus.Finished;
            inst.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Status = WorkflowStatus.Finished;
            inst.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Complete,
                StageId = "m2",
            });
        });
        var midBefore = (await LoadAsync(cell, mid.ElsaInstanceId)).UpdatedAt;

        var cancelled = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        cancelled.Ok.Should().BeTrue($"{cancelled.StatusCode} {cancelled.Error}");

        var rootAfter = await LoadAsync(cell, root.ElsaInstanceId);
        var midAfter = await LoadAsync(cell, mid.ElsaInstanceId);
        var leafAfter = await LoadAsync(cell, leaf.ElsaInstanceId);

        rootAfter.Status.Should().Be(WorkflowStatus.Finished);
        rootAfter.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);

        midAfter.Status.Should().Be(WorkflowStatus.Finished);
        midAfter.SubStatus.Should().Be(WorkflowSubStatus.Finished, "a finished child is walked through, never changed");
        midAfter.UpdatedAt.Should().Be(midBefore);
        DesktopStepMailbox.Read(midAfter.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .Kind.Should().Be(DesktopDirectiveKinds.Complete);

        leafAfter.Status.Should().Be(WorkflowStatus.Finished, "explicit cancel must reach a live grandchild below a finished child");
        leafAfter.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
        DesktopStepMailbox.Read(leafAfter.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .ReasonCode.Should().Be("cancelled");
    }

    // ── Point 7: Retention quota accounting for spared unfinished cancel and oversized active tree ──

    [Test]
    public async Task Point7_Retention_SparedUnfinishedCancelAndOversizedActiveTree_UseQuotaAsBefore()
    {
        // Case A: unfinished cancel consumes 1 quota slot, so a trailing expired run is not deleted in the same sweep.
        {
            var clock = new MutableClock(BaseNow);
            await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock, change: services =>
            {
                services.AddSingleton<DesktopCellRetentionMetrics>();
            });

            var cancelling = await StartAsync(cell, "idle-single", "run-p7-cancel");
            await MutateAsync(cell, cancelling.ElsaInstanceId, inst =>
            {
                inst.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
            });
            await SetAgeAsync(cell, cancelling.ElsaInstanceId, clock, TimeSpan.FromHours(52));

            var trailing = await StartAsync(cell, "idle-single", "run-p7-trailing-c");
            var t2 = await NextAsync(cell, "run-p7-trailing-c", trailing.ElsaInstanceId, trailing.BookmarkToken, "work");
            await NextAsync(cell, "run-p7-trailing-c", t2.ElsaInstanceId, t2.BookmarkToken, "after");
            await SetAgeAsync(cell, trailing.ElsaInstanceId, clock, TimeSpan.FromHours(50));
            // Ensure trailing sorts after cancelling by root id.
            using (var scope = cell.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = trailing.ElsaInstanceId }))!;
                await store.DeleteAsync(new WorkflowInstanceFilter { Id = trailing.ElsaInstanceId });
                inst.Id = "zzz-p7-trailing-c";
                inst.WorkflowState.Id = "zzz-p7-trailing-c";
                await store.SaveAsync(inst);
            }

            var retention = new DesktopCellRetentionService(
                cell.Services.GetRequiredService<IServiceScopeFactory>(),
                cell.Services.GetRequiredService<BrainCellOptions>(),
                clock,
                cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
                NullLogger<DesktopCellRetentionService>.Instance)
            {
                MaxPerSweep = 1,
            };

            (await retention.SweepOnceAsync(default)).Should().Be(0,
                "unfinished cancel is spared and uses up the sweep quota of 1");
            (await LoadAsync(cell, "zzz-p7-trailing-c")).Should().NotBeNull(
                "trailing run waits for the next sweep when the spared unfinished cancel used the quota");
        }

        // Case B: oversized active tree consumes 1 quota slot, so a trailing expired run is not deleted in the same sweep.
        {
            var clock = new MutableClock(BaseNow);
            await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock, change: services =>
            {
                services.AddSingleton<DesktopCellRetentionMetrics>();
            });

            var cur = await StartAsync(cell, "idle-fan3-root", "run-p7-large", BrainCellCapabilities.ForEachFlows);
            foreach (var (prep, fan) in new[] { ("f1_prep", "f1"), ("f2_prep", "f2"), ("f3_prep", "f3") })
            {
                var sp = await NextAsync(cell, "run-p7-large", cur.ElsaInstanceId, cur.BookmarkToken, prep,
                    new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 8 },
                    extraCaps: BrainCellCapabilities.ForEachFlows);
                var chs = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children;
                var results = new List<InternalChildResult>();
                foreach (var ch in chs)
                {
                    await NextAsync(cell, "run-p7-large", ch.ElsaInstanceId, ch.BookmarkToken, "leaf_work", extraCaps: BrainCellCapabilities.ForEachFlows);
                    results.Add(new InternalChildResult { ElsaInstanceId = ch.ElsaInstanceId, Outcome = ChildOutcome.Completed });
                }
                cur = await NextAsync(cell, "run-p7-large", sp.ElsaInstanceId, sp.BookmarkToken, fan,
                    new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer,
                        Items = chs.Select(ch => new StepReceiptItem { Id = ch.Target, Status = CatalogTargets.Succeeded }).ToList(),
                    },
                    children: results, extraCaps: BrainCellCapabilities.ForEachFlows);
            }

            using (var scope = cell.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                foreach (var inst in (await store.FindManyAsync(new WorkflowInstanceFilter())).ToList())
                    await SetAgeAsync(cell, inst.Id, clock, TimeSpan.FromHours(52));
            }

            var trailing = await StartAsync(cell, "idle-single", "run-p7-trailing-l");
            var t2 = await NextAsync(cell, "run-p7-trailing-l", trailing.ElsaInstanceId, trailing.BookmarkToken, "work");
            await NextAsync(cell, "run-p7-trailing-l", t2.ElsaInstanceId, t2.BookmarkToken, "after");
            await SetAgeAsync(cell, trailing.ElsaInstanceId, clock, TimeSpan.FromHours(50));
            using (var scope = cell.Services.CreateScope())
            {
                var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
                var inst = (await store.FindAsync(new WorkflowInstanceFilter { Id = trailing.ElsaInstanceId }))!;
                await store.DeleteAsync(new WorkflowInstanceFilter { Id = trailing.ElsaInstanceId });
                inst.Id = "zzz-p7-trailing-l";
                inst.WorkflowState.Id = "zzz-p7-trailing-l";
                await store.SaveAsync(inst);
            }

            var retention = new DesktopCellRetentionService(
                cell.Services.GetRequiredService<IServiceScopeFactory>(),
                cell.Services.GetRequiredService<BrainCellOptions>(),
                clock,
                cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
                NullLogger<DesktopCellRetentionService>.Instance)
            {
                MaxPerSweep = 1,
            };

            (await retention.SweepOnceAsync(default)).Should().Be(0,
                "oversized active tree is spared and uses up the sweep quota of 1");
            (await LoadAsync(cell, "zzz-p7-trailing-l")).Should().NotBeNull(
                "trailing run waits for the next sweep when the spared oversized tree used the quota");
        }
    }

    // ── Unchanged controls: single run over limit and whole idle tree still close as before ──

    [Test]
    public async Task Control_SingleRunOverLimitAndWholeIdleTree_StillCloseAsBefore()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, StandardFlows(), clock: clock);

        var single = await StartAsync(cell, "idle-single", "run-ctrl-single");
        await SetAgeAsync(cell, single.ElsaInstanceId, clock, TimeSpan.FromHours(30));

        var treeRoot = await StartAsync(cell, "idle-root-2", "run-ctrl-tree");
        var spawned = await NextAsync(cell, "run-ctrl-tree", treeRoot.ElsaInstanceId, treeRoot.BookmarkToken, "r1");
        var treeChild = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
        await SetAgeAsync(cell, treeRoot.ElsaInstanceId, clock, TimeSpan.FromHours(30));
        await SetAgeAsync(cell, treeChild.ElsaInstanceId, clock, TimeSpan.FromHours(30));

        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        (await sweep.SweepOnceAsync(default)).Should().Be(2);

        foreach (var id in new[] { single.ElsaInstanceId, treeRoot.ElsaInstanceId, treeChild.ElsaInstanceId })
        {
            var inst = await LoadAsync(cell, id);
            inst.Status.Should().Be(WorkflowStatus.Finished);
            DesktopStepMailbox.Read(inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                .ReasonCode.Should().Be(ElsaBrainCellBridgeService.RunExpiredCode);
        }
    }

    private static void DecorateStore(IServiceCollection services, Action<WorkflowInstanceFilter> onFind)
    {
        var desc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
        services.Remove(desc);
        services.Add(new ServiceDescriptor(typeof(IWorkflowInstanceStore), sp =>
        {
            var inner = desc.ImplementationFactory is not null
                ? (IWorkflowInstanceStore)desc.ImplementationFactory(sp)
                : (IWorkflowInstanceStore)ActivatorUtilities.CreateInstance(sp, desc.ImplementationType!);
            return StoreProxy.Wrap(inner, onFind);
        }, desc.Lifetime));
    }

    private class StoreProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private Action<WorkflowInstanceFilter> _onFind = null!;

        public static IWorkflowInstanceStore Wrap(IWorkflowInstanceStore inner, Action<WorkflowInstanceFilter> onFind)
        {
            var proxy = Create<IWorkflowInstanceStore, StoreProxy>();
            var p = (StoreProxy)(object)proxy;
            p._inner = inner;
            p._onFind = onFind;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "FindManyAsync" && args is { Length: 2 }
                && args[0] is WorkflowInstanceFilter findFilter && args[1] is CancellationToken findCt)
            {
                _onFind(findFilter);
                return FindManyOrderedAsync(findFilter, findCt);
            }
            if (targetMethod?.Name == "FindAsync" && args is { Length: > 0 } && args[0] is WorkflowInstanceFilter f)
                _onFind(f);
            if (targetMethod?.Name == "SummarizeManyAsync" && args is { Length: 4 }
                && args[0] is WorkflowInstanceFilter f4 && args[1] is Elsa.Common.Models.PageArgs pageArgs
                && args[2] is Elsa.Workflows.Management.Filters.WorkflowInstanceOrder<DateTimeOffset> order4
                && args[3] is CancellationToken ct4)
            {
                return SummarizePagedOrderedAsync(f4, pageArgs, order4, ct4);
            }
            try { return targetMethod!.Invoke(_inner, args); }
            catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }

        private async ValueTask<IEnumerable<WorkflowInstance>> FindManyOrderedAsync(WorkflowInstanceFilter filter, CancellationToken ct)
            => (await _inner.FindManyAsync(filter, ct).ConfigureAwait(false)).OrderBy(i => i.Id, StringComparer.Ordinal).ToList();

        private async ValueTask<Elsa.Common.Models.Page<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizePagedOrderedAsync(
            WorkflowInstanceFilter filter, Elsa.Common.Models.PageArgs pageArgs,
            Elsa.Workflows.Management.Filters.WorkflowInstanceOrder<DateTimeOffset> order, CancellationToken ct)
        {
            var all = (await _inner.SummarizeManyAsync(filter, order, ct).ConfigureAwait(false))
                .OrderBy(s => s.UpdatedAt ?? s.CreatedAt)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToList();
            var skip = pageArgs.Offset ?? 0;
            var take = pageArgs.Limit ?? all.Count;
            return Elsa.Common.Models.Page.Of(all.Skip(skip).Take(take).ToList(), all.Count);
        }
    }
}
