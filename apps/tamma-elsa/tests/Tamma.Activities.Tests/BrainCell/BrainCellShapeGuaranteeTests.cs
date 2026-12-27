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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Guarantees for the separated person-cancel path, read-only time-closing guards,
/// accepted-result preservation on root and subtasks, whole-tree retention locking,
/// pre-recovery idle selection order, unreadable record protection with instance-id logs,
/// and extended person-cancel traversal.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public sealed class BrainCellShapeGuaranteeTests
{
    private const CellPool Pool = CellPool.Desktop;
    private const string EndingReasonProperty = "Tamma:BrainCell:EndingReason";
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
                => TryAcquire(timeout ?? default, cancellationToken) ?? throw new TimeoutException($"Lock '{name}' held.");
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

    private sealed class BoundedPoolLockProvider(int capacity) : IDistributedLockProvider
    {
        private readonly SemaphoreSlim _pool = new(capacity, capacity);
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _keys = new(StringComparer.Ordinal);
        private int _current;
        private int _peak;

        public int PeakConcurrentLeases => Volatile.Read(ref _peak);

        public IDistributedLock CreateLock(string name) => new BoundedLock(this, name);

        private sealed class BoundedLock(BoundedPoolLockProvider owner, string name) : IDistributedLock
        {
            public string Name => name;

            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => TryAcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => AcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
            {
                var wait = timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromMilliseconds(200)
                    : timeout > TimeSpan.FromMilliseconds(200) ? TimeSpan.FromMilliseconds(200) : timeout;
                if (!await owner._pool.WaitAsync(wait, cancellationToken).ConfigureAwait(false))
                    return null;
                var keySem = owner._keys.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
                if (!await keySem.WaitAsync(wait, cancellationToken).ConfigureAwait(false))
                {
                    owner._pool.Release();
                    return null;
                }
                var cur = Interlocked.Increment(ref owner._current);
                while (true)
                {
                    var prev = Volatile.Read(ref owner._peak);
                    if (cur <= prev || Interlocked.CompareExchange(ref owner._peak, cur, prev) == prev) break;
                }
                return new Handle(owner, keySem);
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => await TryAcquireAsync(timeout ?? TimeSpan.FromMilliseconds(200), cancellationToken).ConfigureAwait(false)
                   ?? throw new TimeoutException($"Bounded lock pool exhausted acquiring {name}");

            private sealed class Handle(BoundedPoolLockProvider owner, SemaphoreSlim keySem) : IDistributedSynchronizationHandle
            {
                private int _disposed;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                    Interlocked.Decrement(ref owner._current);
                    keySem.Release();
                    owner._pool.Release();
                }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }

    private static BrainFlowFile[] ShapeFlows() => WithEngines(new[]
    {
        File("shp-single", Flow("", S("work"), S("after"))),
        File("shp-single-wait", Flow("", S("prep"), Gate("ask", """ "timeout": "none" """), S("after"))),
        File("shp-leaf", Flow("", S("leaf_work"), S("leaf_after")), NoInputs),
        File("shp-leaf-action", Flow("",
            S("leaf_prep"),
            """{ "stage_id": "leaf_push", "title": "Push", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "git_action", "key": "push" } }""",
            S("leaf_after")), NoInputs),
        File("shp-leaf-wait-end", Flow("", S("leaf_prep"), Gate("leaf_ask", """ "timeout": "none" """)), NoInputs),
        File("shp-leaf-wait-more", Flow("", S("leaf_prep"), Gate("leaf_ask", """ "timeout": "none" """), S("leaf_after")), NoInputs),
        File("shp-mid", Flow("", S("m1"), Sub("call_leaf", "shp-leaf", Plain), S("m2")), NoInputs),
        File("shp-mid-wait", Flow("", S("m1"), Sub("call_leaf", "shp-leaf-wait-more", Plain), S("m2")), NoInputs),
        File("shp-mid-action", Flow("", S("m1"), Sub("call_leaf", "shp-leaf-action", Plain), S("m2")), NoInputs),
        File("shp-root-2", Flow("", S("r1"), Sub("call_child", "shp-leaf", Plain), S("r2"))),
        File("shp-root-2-action", Flow("", S("r1"), Sub("call_child", "shp-leaf-action", Plain), S("r2"))),
        File("shp-root-2-wait-end", Flow("", S("r1"), Sub("call_child", "shp-leaf-wait-end", Plain), S("r2"))),
        File("shp-root-2-wait-more", Flow("", S("r1"), Sub("call_child", "shp-leaf-wait-more", Plain), S("r2"))),
        File("shp-root-2-mid", Flow("", S("r1"), Sub("call_mid", "shp-mid", Plain), S("r2"))),
        File("shp-root-3", Flow("", S("r1"), Sub("call_mid", "shp-mid", Plain), S("r2"))),
        File("shp-root-3-wait", Flow("", S("r1"), Sub("call_mid", "shp-mid-wait", Plain), S("r2"))),
        File("shp-root-3-action", Flow("", S("r1"), Sub("call_mid", "shp-mid-action", Plain), S("r2"))),
        File("shp-root-2-two", Flow("",
            S("r1"),
            """{ "stage_id": "fan", "title": "Fan", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "r1", "max": 2, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "shp-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("r2"))),
        File("shp-fan-leaf", Flow("", S("leaf_work")), NoInputs),
        File("shp-fan3-root", Flow("",
            S("f1_prep"),
            """{ "stage_id": "f1", "title": "F1", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f1_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "shp-fan-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("f2_prep"),
            """{ "stage_id": "f2", "title": "F2", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f2_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "shp-fan-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("f3_prep"),
            """{ "stage_id": "f3", "title": "F3", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f3_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "shp-fan-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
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
        var req = StartRequest("shp-single", Pool);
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

    private static async Task<List<WorkflowInstance>> LoadAllAsync(TestCell cell)
    {
        using var scope = cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>()
            .FindManyAsync(new WorkflowInstanceFilter())).ToList();
    }

    // ── Recovery only for a person's cancel; expiry/unknown markers never close running trees ──

    [Test]
    public async Task Recovery_RunningExpiryAndUnknownMarkers_NeverCloseTree_AndStandaloneParentCancelledIsUnknown()
    {
        var clock = new MutableClock(BaseNow);
        var logs = new LogSink();
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s => s.AddSingleton<ILoggerProvider>(logs));

        // (1) 22h-old suspended root (under 24h limit) with run_expired in PropCancelRequested or EndingReason -> stays open.
        var underLimitCancelProp = await StartAsync(cell, "shp-single", "run-d1-22h-c");
        await MutateAsync(cell, underLimitCancelProp.ElsaInstanceId, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.RunExpiredCode);
        await SetAgeAsync(cell, underLimitCancelProp.ElsaInstanceId, clock, TimeSpan.FromHours(22));

        var underLimitEndingProp = await StartAsync(cell, "shp-single", "run-d1-22h-e");
        await MutateAsync(cell, underLimitEndingProp.ElsaInstanceId, i => i.WorkflowState.Properties[EndingReasonProperty] = ElsaBrainCellBridgeService.RunExpiredCode);
        await SetAgeAsync(cell, underLimitEndingProp.ElsaInstanceId, clock, TimeSpan.FromHours(22));

        // (2) 3-level tree with waiting grandchild, root marked run_expired -> all three stay open on sweep and client expiry.
        var r2 = await StartAsync(cell, "shp-root-3-wait", "run-d1-tree-root");
        var atM2 = await NextAsync(cell, "run-d1-tree-root", r2.ElsaInstanceId, r2.BookmarkToken, "r1");
        var m2 = ((InternalCellDecision.SpawnSubWorkflows)atM2.Decision).Body.Children.Single();
        var atL2 = await NextAsync(cell, "run-d1-tree-root", m2.ElsaInstanceId, m2.BookmarkToken, "m1");
        var l2 = ((InternalCellDecision.SpawnSubWorkflows)atL2.Decision).Body.Children.Single();
        await NextAsync(cell, "run-d1-tree-root", l2.ElsaInstanceId, l2.BookmarkToken, "leaf_prep");
        await MutateAsync(cell, r2.ElsaInstanceId, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.RunExpiredCode);

        // (3) Same 3-level tree, middle marked parent_expired -> all three stay open (grandchild never cancelled!).
        var r3 = await StartAsync(cell, "shp-root-3-wait", "run-d1-tree-mid");
        var atM3 = await NextAsync(cell, "run-d1-tree-mid", r3.ElsaInstanceId, r3.BookmarkToken, "r1");
        var m3 = ((InternalCellDecision.SpawnSubWorkflows)atM3.Decision).Body.Children.Single();
        var atL3 = await NextAsync(cell, "run-d1-tree-mid", m3.ElsaInstanceId, m3.BookmarkToken, "m1");
        var l3 = ((InternalCellDecision.SpawnSubWorkflows)atL3.Decision).Body.Children.Single();
        await NextAsync(cell, "run-d1-tree-mid", l3.ElsaInstanceId, l3.BookmarkToken, "leaf_prep");
        await MutateAsync(cell, m3.ElsaInstanceId, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = ElsaBrainCellBridgeService.ParentExpiredCode);

        // (4) Suspended root with unrecognized nonempty marker -> stays open, logs warning with kind + instanceId, never cancelled.
        var unknown = await StartAsync(cell, "shp-single", "run-d1-unknown");
        await MutateAsync(cell, unknown.ElsaInstanceId, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "unrecognized_marker");

        // (5) Standalone parent_cancelled on a live child whose parent has NO person-cancel mark -> treated as unknown!
        var r5 = await StartAsync(cell, "shp-root-2", "run-d1-standalone-pc");
        var s5 = await NextAsync(cell, "run-d1-standalone-pc", r5.ElsaInstanceId, r5.BookmarkToken, "r1");
        var c5 = ((InternalCellDecision.SpawnSubWorkflows)s5.Decision).Body.Children.Single();
        await MutateAsync(cell, c5.ElsaInstanceId, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "parent_cancelled");

        // (6) Leftover EndingReason marker after progress has no effect.
        var progressed = await StartAsync(cell, "shp-single", "run-d1-progress");
        await MutateAsync(cell, progressed.ElsaInstanceId, i => i.WorkflowState.Properties[EndingReasonProperty] = ElsaBrainCellBridgeService.RunExpiredCode);
        await NextAsync(cell, "run-d1-progress", progressed.ElsaInstanceId, progressed.BookmarkToken, "work");

        logs.Entries.Clear();
        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<ILogger<BrainCellParkedRunService>>());
        (await sweep.SweepOnceAsync(default)).Should().Be(0, "none of these runs carry a verified person cancel");

        foreach (var id in new[]
        {
            underLimitCancelProp.ElsaInstanceId, underLimitEndingProp.ElsaInstanceId,
            r2.ElsaInstanceId, m2.ElsaInstanceId, l2.ElsaInstanceId,
            r3.ElsaInstanceId, m3.ElsaInstanceId, l3.ElsaInstanceId,
            unknown.ElsaInstanceId, r5.ElsaInstanceId, c5.ElsaInstanceId, progressed.ElsaInstanceId,
        })
        {
            (await LoadAsync(cell, id)).Status.Should().Be(WorkflowStatus.Running, $"instance {id} must stay running");
        }

        // Client-reported expiry on r2 / r3 must also refuse because grandchild waits indefinitely.
        var exp2 = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-d1-tree-root", Caller = Caller(Pool), ElsaInstanceId = r2.ElsaInstanceId,
            BookmarkToken = atM2.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true,
            Capabilities = StartRequest("shp-single", Pool).Capabilities,
        }, default));
        exp2.Ok.Should().BeFalse();
        (await LoadAsync(cell, l2.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        var exp3 = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-d1-tree-mid", Caller = Caller(Pool), ElsaInstanceId = r3.ElsaInstanceId,
            BookmarkToken = atM3.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true,
            Capabilities = StartRequest("shp-single", Pool).Capabilities,
        }, default));
        exp3.Ok.Should().BeFalse();
        (await LoadAsync(cell, l3.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        // /continue on underLimitEndingProp and progressed must keep running (not close!).
        var contEnding = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = "run-d1-22h-e", Caller = Caller(Pool), ElsaInstanceId = underLimitEndingProp.ElsaInstanceId,
            Capabilities = StartRequest("shp-single", Pool).Capabilities,
        }, default));
        contEnding.Ok.Should().BeTrue();
        contEnding.Value!.Decision.Should().BeOfType<InternalCellDecision.Execute>();

        // Unknown markers and standalone parent_cancelled must emit warnings naming instance id and never "cancelled".
        var warnings = logs.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message).ToList();
        warnings.Should().Contain(m => m.Contains(unknown.ElsaInstanceId, StringComparison.Ordinal));
        warnings.Should().Contain(m => m.Contains(c5.ElsaInstanceId, StringComparison.Ordinal));
    }

    [TestCase("run_expired", HaltCode.RunExpired, "cell_deadline")]
    [TestCase("parent_expired", HaltCode.RunExpired, "parent_expired")]
    [TestCase("client_unsupported", HaltCode.Cancelled, "client_unsupported")]
    public async Task Recovery_AlreadyFinishedCancelledWithKnownEndingReason_WritesOnlyMissingEndRecordWithoutTouchingDescendants(
        string storedReason, HaltCode expectedHaltCode, string expectedEventReason)
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock);

        var runId = $"run-d1-half-{storedReason}";
        var r = await StartAsync(cell, "shp-root-3-wait", runId);
        var atM = await NextAsync(cell, runId, r.ElsaInstanceId, r.BookmarkToken, "r1");
        var m = ((InternalCellDecision.SpawnSubWorkflows)atM.Decision).Body.Children.Single();
        var atL = await NextAsync(cell, runId, m.ElsaInstanceId, m.BookmarkToken, "m1");
        var l = ((InternalCellDecision.SpawnSubWorkflows)atL.Decision).Body.Children.Single();
        await NextAsync(cell, runId, l.ElsaInstanceId, l.BookmarkToken, "leaf_prep");

        // Crash AFTER Elsa CancelAsync on mid, BEFORE writing terminal directive, with EndingReason stored.
        await MutateAsync(cell, m.ElsaInstanceId, i =>
        {
            i.WorkflowState.Properties[EndingReasonProperty] = storedReason;
            i.Status = WorkflowStatus.Finished;
            i.SubStatus = WorkflowSubStatus.Cancelled;
            i.WorkflowState.Status = WorkflowStatus.Finished;
            i.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
        });

        var cont = await cell.Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = m.ElsaInstanceId,
            Capabilities = StartRequest("shp-single", Pool).Capabilities,
        }, default));
        cont.Ok.Should().BeTrue($"{cont.StatusCode} {cont.Error}");
        cont.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(expectedHaltCode);

        var mAfter = await LoadAsync(cell, m.ElsaInstanceId);
        mAfter.WorkflowState.Properties.Should().NotContainKey(EndingReasonProperty);
        DesktopEventLedger.ReadEvents(mAfter.WorkflowState).Should().Contain(e => e.ReasonCode == expectedEventReason);

        // Waiting grandchild and root MUST remain completely untouched!
        (await LoadAsync(cell, l.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            "completing an already-cancelled instance's missing end record must not end descendants");
        (await LoadAsync(cell, r.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    // ── Accepted subtask input is processed before cancel across all timings ──

    [Test]
    public async Task PersonCancel_SubtaskAcceptedInput_PreservedAcrossTimings_AndNewSubtaskCancelled()
    {
        var clock = new MutableClock(BaseNow);
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s => s.AddSingleton<IRunClaimFence>(fence));

        // Case A: Subtask accepted final receipt (leaf_after) in claim fence -> person cancel finishes it as Complete!
        {
            var runId = "run-d2-final-receipt";
            var root = await StartAsync(cell, "shp-root-2", runId);
            var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
            var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
            var atFinal = await NextAsync(cell, runId, child.ElsaInstanceId, child.BookmarkToken, "leaf_work");

            using (var scope = cell.Services.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("kill_after_claim");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller(Pool), ElsaInstanceId = atFinal.ElsaInstanceId,
                    BookmarkToken = atFinal.BookmarkToken, StepSeq = 2, StageId = "leaf_after", Receipt = Done(),
                    Capabilities = StartRequest("shp-single", Pool).Capabilities,
                }, default)).Should().ThrowAsync<OperationCanceledException>();
            }
            fence.HasStoredInput(atFinal.ElsaInstanceId).Should().BeTrue();

            var cancelRes = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            }, default));
            cancelRes.Ok.Should().BeTrue($"{cancelRes.StatusCode} {cancelRes.Error}");

            var rootAfter = await LoadAsync(cell, root.ElsaInstanceId);
            var childAfter = await LoadAsync(cell, child.ElsaInstanceId);
            rootAfter.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            childAfter.Status.Should().Be(WorkflowStatus.Finished);
            childAfter.SubStatus.Should().Be(WorkflowSubStatus.Finished, "accepted final subtask receipt must complete rather than be cancelled");
            DesktopStepMailbox.Read(childAfter.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                .Kind.Should().Be(DesktopDirectiveKinds.Complete);
            DesktopEventLedger.ReadEvents(childAfter.WorkflowState)
                .Should().NotContain(e => e.Kind == DesktopRunEventKinds.Cancelled);
        }

        // Case B: Subtask with pending accepted human answer that completes the subtask -> completes cleanly!
        {
            var runId = "run-d2-human-answer";
            var root = await StartAsync(cell, "shp-root-2-wait-end", runId);
            var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
            var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
            var waiting = await NextAsync(cell, runId, child.ElsaInstanceId, child.BookmarkToken, "leaf_prep");
            var wait = waiting.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

            using (var scope = cell.Services.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("kill_after_answer_claim");
                await FluentActions.Awaiting(() => bridge.RespondAsync(new InternalCellRespondRequest
                {
                    RunId = runId, Caller = Caller(Pool), ElsaInstanceId = waiting.ElsaInstanceId,
                    BookmarkToken = waiting.BookmarkToken, WaitId = wait.WaitId, Choice = wait.Options[0].Id,
                    AnsweredBy = AnsweredBy.User,
                    Capabilities = StartRequest("shp-single", Pool).Capabilities,
                }, default)).Should().ThrowAsync<OperationCanceledException>();
            }
            fence.HasStoredInput(waiting.ElsaInstanceId).Should().BeTrue();

            var cancelRes = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            }, default));
            cancelRes.Ok.Should().BeTrue($"{cancelRes.StatusCode} {cancelRes.Error}");

            var childAfter = await LoadAsync(cell, child.ElsaInstanceId);
            childAfter.Status.Should().Be(WorkflowStatus.Finished);
            childAfter.SubStatus.Should().Be(WorkflowSubStatus.Finished, "accepted human answer finishing subtask must be preserved");
            DesktopStepMailbox.Read(childAfter.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                .Kind.Should().Be(DesktopDirectiveKinds.Complete);
        }

        // Case C: Subtask with accepted receipt on m1 that advances to spawn a new grandchild -> new grandchild MUST also be cancelled!
        {
            var runId = "run-d2-spawns-grandchild";
            var root = await StartAsync(cell, "shp-root-2-mid", runId);
            var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
            var mid = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();

            using (var scope = cell.Services.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("kill_after_m1_claim");
                await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller(Pool), ElsaInstanceId = mid.ElsaInstanceId,
                    BookmarkToken = mid.BookmarkToken, StepSeq = 1, StageId = "m1", Receipt = Done(),
                    Capabilities = StartRequest("shp-single", Pool).Capabilities,
                }, default)).Should().ThrowAsync<OperationCanceledException>();
            }

            var cancelRes = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            }, default));
            cancelRes.Ok.Should().BeTrue($"{cancelRes.StatusCode} {cancelRes.Error}");

            var all = (await LoadAllAsync(cell)).Where(i => i.CorrelationId == runId).ToList();
            all.Should().OnlyContain(i => i.Status == WorkflowStatus.Finished, "no newly spawned subtask may stay alive after cancel");
        }

        // Case D: Subtask finished cleanly BEFORE cancel marker -> keeps Complete outcome, not cancelled.
        {
            var runId = "run-d2-fin-before-mark";
            var root = await StartAsync(cell, "shp-root-2", runId);
            var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
            var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
            var c2 = await NextAsync(cell, runId, child.ElsaInstanceId, child.BookmarkToken, "leaf_work");
            await NextAsync(cell, runId, c2.ElsaInstanceId, c2.BookmarkToken, "leaf_after");

            var cancelRes = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            }, default));
            cancelRes.Ok.Should().BeTrue();
            var childAfter = await LoadAsync(cell, child.ElsaInstanceId);
            childAfter.SubStatus.Should().Be(WorkflowSubStatus.Finished);
            DesktopStepMailbox.Read(childAfter.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                .Kind.Should().Be(DesktopDirectiveKinds.Complete);
        }

        // Case E: Subtask finishes BETWEEN cancel marker written on root and sweep acquiring locks -> keeps Complete outcome.
        {
            var runId = "run-d2-fin-after-mark";
            var root = await StartAsync(cell, "shp-root-2", runId);
            var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
            var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
            await MutateAsync(cell, root.ElsaInstanceId, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled");
            // Simulate child having completed cleanly before recovery acquires its lock.
            await MutateAsync(cell, child.ElsaInstanceId, i =>
            {
                i.Status = WorkflowStatus.Finished;
                i.SubStatus = WorkflowSubStatus.Finished;
                i.WorkflowState.Status = WorkflowStatus.Finished;
                i.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
                i.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
                {
                    Kind = DesktopDirectiveKinds.Complete,
                    StageId = "leaf_after",
                });
            });

            var sweep = new BrainCellParkedRunService(
                cell.Services.GetRequiredService<IServiceScopeFactory>(),
                cell.Services.GetRequiredService<BrainCellOptions>(),
                clock,
                NullLogger<BrainCellParkedRunService>.Instance);
            (await sweep.SweepOnceAsync(default)).Should().BeGreaterThanOrEqualTo(1);
            (await LoadAsync(cell, root.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            var childAfter = await LoadAsync(cell, child.ElsaInstanceId);
            childAfter.SubStatus.Should().Be(WorkflowSubStatus.Finished);
            DesktopStepMailbox.Read(childAfter.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
                .Kind.Should().Be(DesktopDirectiveKinds.Complete);
        }

        // Case F: Unparseable stored claim JSON on subtask -> logs warning with instance id and cancels cleanly.
        {
            var logSink = new LogSink();
            var fenceF = new InMemoryRunClaimFence();
            await using var cellF = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s =>
            {
                s.AddSingleton<IRunClaimFence>(fenceF);
                s.AddSingleton<ILoggerProvider>(logSink);
            });
            var runId = "run-d2-unparseable";
            var root = await StartAsync(cellF, "shp-root-2", runId);
            var spawned = await NextAsync(cellF, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
            var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();
            var acq = await fenceF.AcquireAsync(child.ElsaInstanceId, createIfMissing: true, default);
            await fenceF.TryClaimBookmarkAsync(child.ElsaInstanceId, acq!.Generation, child.BookmarkToken,
                "{not-valid-json", allowUnclaimedRecovery: true, deleteBookmarkFallback: null, default);
            logSink.Entries.Clear();

            var cancelRes = await cellF.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
            {
                RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
            }, default));
            cancelRes.Ok.Should().BeTrue();
            (await LoadAsync(cellF, child.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
            logSink.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)
                .Should().Contain(m => m.Contains(child.ElsaInstanceId, StringComparison.Ordinal));
        }
    }

    [Test]
    public async Task PersonCancel_SubtaskAcceptedInputProcessingFailure_RetriesOnSweep_ForcesCancelOnNewClientCancel()
    {
        var clock = new MutableClock(BaseNow);
        var fence = new InMemoryRunClaimFence();
        var logs = new LogSink();
        string? failRunInstanceId = null;

        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s =>
        {
            s.AddSingleton<IRunClaimFence>(fence);
            s.AddSingleton<ILoggerProvider>(logs);
            DecorateRuntimeRun(s, id =>
            {
                if (failRunInstanceId is not null && string.Equals(id, failRunInstanceId, StringComparison.Ordinal))
                    throw new InvalidOperationException("simulated_subtask_claim_exec_failure");
            });
        });

        var runId = "run-d2-fail-retry";
        var root = await StartAsync(cell, "shp-root-2-two", runId, BrainCellCapabilities.ForEachFlows);
        var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 2 },
            extraCaps: BrainCellCapabilities.ForEachFlows);
        var children = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children;
        children.Should().HaveCount(2);
        var childA = children[0];
        var childB = children[1];

        var childAAtFinal = await NextAsync(cell, runId, childA.ElsaInstanceId, childA.BookmarkToken, "leaf_work", extraCaps: BrainCellCapabilities.ForEachFlows);
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("kill_after_claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller(Pool), ElsaInstanceId = childAAtFinal.ElsaInstanceId,
                BookmarkToken = childAAtFinal.BookmarkToken, StepSeq = 2, StageId = "leaf_after", Receipt = Done(),
                Capabilities = StartRequest("shp-single", Pool).Capabilities!.Concat(new[] { BrainCellCapabilities.ForEachFlows }).ToList(),
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }

        // First client /cancel: childA's stored input execution fails -> childB IS cancelled, childA and root stay open with cancel mark, 503 returned, warning logged with childA id.
        failRunInstanceId = childA.ElsaInstanceId;
        logs.Entries.Clear();
        var firstCancel = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        firstCancel.Ok.Should().BeFalse();
        firstCancel.StatusCode.Should().Be(503);

        (await LoadAsync(cell, childB.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled, "other siblings must still be cancelled");
        (await LoadAsync(cell, childA.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running, "failing subtask must not be silently cancelled on first attempt");
        var rootAfterFirst = await LoadAsync(cell, root.ElsaInstanceId);
        rootAfterFirst.Status.Should().Be(WorkflowStatus.Running);
        rootAfterFirst.WorkflowState.Properties.Should().ContainKey(ElsaBrainCellBridgeService.PropCancelRequested);
        logs.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)
            .Should().Contain(m => m.Contains(childA.ElsaInstanceId, StringComparison.Ordinal));

        // Background sweep retries while failure persists: sweep MUST NEVER force-cancel childA!
        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<ILogger<BrainCellParkedRunService>>());
        (await sweep.SweepOnceAsync(default)).Should().Be(0);
        (await LoadAsync(cell, childA.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            "a background sweep must never discard an accepted subtask input");

        // A NEW explicit client /cancel while marker is already stored and processing fails again -> cancels childA after all!
        var secondCancel = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        secondCancel.Ok.Should().BeTrue($"second explicit client cancel must not stay blocked forever: {secondCancel.StatusCode} {secondCancel.Error}");
        (await LoadAsync(cell, childA.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
        (await LoadAsync(cell, root.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
    }

    // ── Decision D: Time-closing finishes accepted input at every level (root, child, grandchild) and leaves run open ──

    [TestCase("root")]
    [TestCase("child")]
    [TestCase("grandchild")]
    public async Task TimeClosing_FinishesAcceptedInputAtEveryLevelAndLeavesRunOpen(string level)
    {
        var clock = new MutableClock(BaseNow);
        var fence = new InMemoryRunClaimFence();
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s => s.AddSingleton<IRunClaimFence>(fence));

        var runId = $"run-d-time-{level}";
        var root = await StartAsync(cell, "shp-root-3", runId);
        string targetId, targetBm, targetStage;
        if (level == "root")
        {
            targetId = root.ElsaInstanceId;
            targetBm = root.BookmarkToken;
            targetStage = "r1";
        }
        else
        {
            var atMid = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
            var mid = ((InternalCellDecision.SpawnSubWorkflows)atMid.Decision).Body.Children.Single();
            if (level == "child")
            {
                targetId = mid.ElsaInstanceId;
                targetBm = mid.BookmarkToken;
                targetStage = "m1";
            }
            else
            {
                var atLeaf = await NextAsync(cell, runId, mid.ElsaInstanceId, mid.BookmarkToken, "m1");
                var leaf = ((InternalCellDecision.SpawnSubWorkflows)atLeaf.Decision).Body.Children.Single();
                targetId = leaf.ElsaInstanceId;
                targetBm = leaf.BookmarkToken;
                targetStage = "leaf_work";
            }
        }

        // Accept input into claim fence, then interrupt before Elsa runs it.
        using (var scope = cell.Services.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new OperationCanceledException("kill_after_claim");
            await FluentActions.Awaiting(() => bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller(Pool), ElsaInstanceId = targetId,
                BookmarkToken = targetBm, StepSeq = 1, StageId = targetStage, Receipt = Done(),
                Capabilities = StartRequest("shp-single", Pool).Capabilities,
            }, default)).Should().ThrowAsync<OperationCanceledException>();
        }
        fence.HasStoredInput(targetId).Should().BeTrue();

        // Age every instance past 24h idle limit.
        foreach (var inst in await LoadAllAsync(cell))
            await SetAgeAsync(cell, inst.Id, clock, TimeSpan.FromHours(30));

        // Parked idle sweep finishes the accepted input first and leaves the root open (never expires it).
        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);
        (await sweep.SweepOnceAsync(default)).Should().Be(0);

        fence.HasStoredInput(targetId).Should().BeFalse("accepted input must be processed");
        (await LoadAsync(cell, root.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            "after finishing an accepted input at any level, time-closing must leave the run open");
    }

    // ── Retention deletes finished trees only whole under all locks; oversized stays with warning ──

    [Test]
    public async Task Retention_FinishedTreeExceedingLockPoolOrWithBusyLeaf_DeletesNothingAndWarns()
    {
        var clock = new MutableClock(BaseNow);
        var bounded = new BoundedPoolLockProvider(PostgresAdvisoryDistributedLockProvider.MinLockPoolSize); // 24 < 25 instances
        var logs = new LogSink();
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s =>
        {
            s.AddSingleton<IDistributedLockProvider>(bounded);
            s.AddSingleton<DesktopCellRetentionMetrics>();
            s.AddSingleton<ILoggerProvider>(logs);
        });

        var runId = "run-d4-25-fin";
        var cur = await StartAsync(cell, "shp-fan3-root", runId, BrainCellCapabilities.ForEachFlows);
        foreach (var (prep, fan) in new[] { ("f1_prep", "f1"), ("f2_prep", "f2"), ("f3_prep", "f3") })
        {
            var sp = await NextAsync(cell, runId, cur.ElsaInstanceId, cur.BookmarkToken, prep,
                new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = 8 },
                extraCaps: BrainCellCapabilities.ForEachFlows);
            var chs = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children;
            var results = new List<InternalChildResult>();
            foreach (var ch in chs)
            {
                await NextAsync(cell, runId, ch.ElsaInstanceId, ch.BookmarkToken, "leaf_work", extraCaps: BrainCellCapabilities.ForEachFlows);
                results.Add(new InternalChildResult { ElsaInstanceId = ch.ElsaInstanceId, Outcome = ChildOutcome.Completed });
            }
            cur = await NextAsync(cell, runId, sp.ElsaInstanceId, sp.BookmarkToken, fan,
                new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer,
                    Items = chs.Select(ch => new StepReceiptItem { Id = ch.Target, Status = CatalogTargets.Succeeded }).ToList(),
                },
                children: results, extraCaps: BrainCellCapabilities.ForEachFlows);
        }
        await NextAsync(cell, runId, cur.ElsaInstanceId, cur.BookmarkToken, "park_here", extraCaps: BrainCellCapabilities.ForEachFlows);
        foreach (var inst in await LoadAllAsync(cell))
            await SetAgeAsync(cell, inst.Id, clock, TimeSpan.FromDays(60));
        logs.Entries.Clear();

        var retention = new DesktopCellRetentionService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
            cell.Services.GetRequiredService<ILogger<DesktopCellRetentionService>>());

        (await retention.SweepOnceAsync(default)).Should().Be(0,
            "a finished tree whose full lock set exceeds the pool must not be deleted partially in groups");
        (await LoadAllAsync(cell)).Should().HaveCount(25, "all 25 instances must remain untouched");
        logs.Entries.Where(e => e.Level == LogLevel.Warning && e.Category.Contains("DesktopCellRetentionService", StringComparison.Ordinal))
            .Should().NotBeEmpty("sparing a finished tree too big for the lock pool must log a warning");
    }

    // ── Idle selection before cancel recovery (501 roots with cancelled first) ──

    [Test]
    public async Task SweepOrder_IdleSelectionBeforeCancelRecovery_501RootsWithCancelledFirst_Leaves501stOpen()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s => DecorateStore(s, _ => { }));

        var template = await StartAsync(cell, "shp-single", "run-d5-tmpl");
        var past = clock.GetUtcNow().AddHours(-30);
        using (var scope = cell.Services.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var src = (await store.FindAsync(new WorkflowInstanceFilter { Id = template.ElsaInstanceId }))!;
            var serializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();
            var json = serializer.Serialize(src.WorkflowState);
            await store.DeleteAsync(new WorkflowInstanceFilter { Id = template.ElsaInstanceId });

            for (var i = 0; i < 501; i++)
            {
                var id = $"d5-root-{i:D4}";
                var st = serializer.Deserialize(json);
                st.Id = id;
                if (i == 0)
                    st.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
                var ts = past.AddSeconds(i);
                await store.SaveAsync(new WorkflowInstance
                {
                    Id = id, DefinitionId = src.DefinitionId, DefinitionVersionId = src.DefinitionVersionId,
                    Version = src.Version, Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
                    CreatedAt = ts, UpdatedAt = ts, WorkflowState = st,
                });
            }
        }

        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            NullLogger<BrainCellParkedRunService>.Instance);

        var closed = await sweep.SweepOnceAsync(default);
        closed.Should().Be(500);

        // Root 0000 ended cancelled (via person cancel path, NOT run_expired).
        var first = await LoadAsync(cell, "d5-root-0000");
        first.Status.Should().Be(WorkflowStatus.Finished);
        DesktopStepMailbox.Read(first.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .ReasonCode.Should().Be("cancelled");

        // Roots 0001..0499 ended run_expired.
        var second = await LoadAsync(cell, "d5-root-0001");
        second.Status.Should().Be(WorkflowStatus.Finished);
        DesktopStepMailbox.Read(second.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!
            .ReasonCode.Should().Be(ElsaBrainCellBridgeService.RunExpiredCode);

        // Root 0500 (the 501st) MUST stay open with its UpdatedAt unchanged!
        var last = await LoadAsync(cell, "d5-root-0500");
        last.Status.Should().Be(WorkflowStatus.Running,
            "completing root 0000's person cancel must not free slot 500 for root 0500 in the same sweep");
        last.UpdatedAt.Should().Be(past.AddSeconds(500));

        // Verify cancel recovery between idle selection and idle closing does not affect _scanFrom,
        // locks, or UpdatedAt of any other run when scan window is exhausted by waiting runs.
        var scanClock = new MutableClock(BaseNow);
        await using var scanCell = await BuildCellAsync(Pool, ShapeFlows(), clock: scanClock, change: s => DecorateStore(s, _ => { }));
        var waiting1 = await StartAsync(scanCell, "shp-single-wait", "run-c-wait-1");
        await NextAsync(scanCell, "run-c-wait-1", waiting1.ElsaInstanceId, waiting1.BookmarkToken, "prep");
        var waiting2 = await StartAsync(scanCell, "shp-single-wait", "run-c-wait-2");
        await NextAsync(scanCell, "run-c-wait-2", waiting2.ElsaInstanceId, waiting2.BookmarkToken, "prep");
        var markedOther = await StartAsync(scanCell, "shp-single", "run-c-marked");
        var idleBehind = await StartAsync(scanCell, "shp-single", "run-c-behind");
        await MutateAsync(scanCell, markedOther.ElsaInstanceId, i =>
        {
            i.Status = WorkflowStatus.Finished;
            i.SubStatus = WorkflowSubStatus.Cancelled;
            i.WorkflowState.Status = WorkflowStatus.Finished;
            i.WorkflowState.SubStatus = WorkflowSubStatus.Cancelled;
            i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropCancelRequested] = "cancelled";
        });
        await SetAgeAsync(scanCell, waiting1.ElsaInstanceId, scanClock, TimeSpan.FromHours(35));
        await SetAgeAsync(scanCell, waiting2.ElsaInstanceId, scanClock, TimeSpan.FromHours(34));
        await SetAgeAsync(scanCell, idleBehind.ElsaInstanceId, scanClock, TimeSpan.FromHours(30));
        await SetAgeAsync(scanCell, markedOther.ElsaInstanceId, scanClock, TimeSpan.FromHours(1));
        var behindTsBefore = (await LoadAsync(scanCell, idleBehind.ElsaInstanceId)).UpdatedAt;

        var scanSvc = new BrainCellParkedRunService(
            scanCell.Services.GetRequiredService<IServiceScopeFactory>(),
            scanCell.Services.GetRequiredService<BrainCellOptions>(),
            scanClock,
            NullLogger<BrainCellParkedRunService>.Instance)
        {
            MaxCandidatesPerSweep = 10,
            PageSize = 2,
            MaxScannedPerSweep = 2,
        };
        // Sweep 1 scans waiting1 + waiting2 (hitting MaxScannedPerSweep=2 -> _scanFrom advances to 2),
        // cancel recovery finishes markedOther, and idleBehind stays untouched with exact UpdatedAt.
        (await scanSvc.SweepOnceAsync(default)).Should().Be(1);
        (await LoadAsync(scanCell, markedOther.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
        var behindAfter1 = await LoadAsync(scanCell, idleBehind.ElsaInstanceId);
        behindAfter1.Status.Should().Be(WorkflowStatus.Running);
        behindAfter1.UpdatedAt.Should().Be(behindTsBefore);

        // Sweep 2 resumes from _scanFrom=2 and closes idleBehind as run_expired.
        (await scanSvc.SweepOnceAsync(default)).Should().Be(1);
        (await LoadAsync(scanCell, idleBehind.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    // ── Unreadable stepJson ("{") and corrupt directive spared everywhere with InstanceId warning ──

    [TestCase("brace_step")]
    [TestCase("corrupt_directive")]
    public async Task UnreadableStepJsonOrDirective_SparedInSweepRetentionAndClientExpiry_WithInstanceIdWarning(string corruption)
    {
        var clock = new MutableClock(BaseNow);
        var logs = new LogSink();
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s =>
        {
            s.AddSingleton<DesktopCellRetentionMetrics>();
            s.AddSingleton<ILoggerProvider>(logs);
        });

        var run = await StartAsync(cell, "shp-single", $"run-d6-{corruption}");
        var healthy = await StartAsync(cell, "shp-single", $"run-d6-healthy-{corruption}");
        await MutateAsync(cell, run.ElsaInstanceId, inst =>
        {
            if (corruption == "brace_step")
            {
                var dir = DesktopStepMailbox.Read(inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty])!;
                inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(dir with { StepJson = "{" });
            }
            else
            {
                inst.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = "{not-valid-directive";
            }
        });
        await SetAgeAsync(cell, run.ElsaInstanceId, clock, TimeSpan.FromHours(52));
        await SetAgeAsync(cell, healthy.ElsaInstanceId, clock, TimeSpan.FromHours(50));

        // 1. Idle sweep stops and spares both, logging warning with instance id.
        logs.Entries.Clear();
        var sweep = new BrainCellParkedRunService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<ILogger<BrainCellParkedRunService>>());
        (await sweep.SweepOnceAsync(default)).Should().Be(0);
        (await LoadAsync(cell, run.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        (await LoadAsync(cell, healthy.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        logs.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)
            .Should().Contain(m => m.Contains(run.ElsaInstanceId, StringComparison.Ordinal));

        // 2. Client-reported expiry refuses and spares run, logging warning with instance id.
        logs.Entries.Clear();
        var exp = await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = $"run-d6-{corruption}", Caller = Caller(Pool), ElsaInstanceId = run.ElsaInstanceId,
            BookmarkToken = run.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true,
            Capabilities = StartRequest("shp-single", Pool).Capabilities,
        }, default));
        exp.Ok.Should().BeFalse();
        (await LoadAsync(cell, run.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);

        // 3. Retention spares the unreadable run with warning naming its instance id (and still deletes healthy).
        logs.Entries.Clear();
        var retention = new DesktopCellRetentionService(
            cell.Services.GetRequiredService<IServiceScopeFactory>(),
            cell.Services.GetRequiredService<BrainCellOptions>(),
            clock,
            cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
            cell.Services.GetRequiredService<ILogger<DesktopCellRetentionService>>());
        (await retention.SweepOnceAsync(default)).Should().Be(1);
        (await LoadAsync(cell, run.ElsaInstanceId)).Should().NotBeNull("unreadable step or directive must be spared by retention");
        logs.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)
            .Should().Contain(m => m.Contains(run.ElsaInstanceId, StringComparison.Ordinal));
    }

    // ── Person cancel on already-finished root reaches live subtask without changing root ──

    [Test]
    public async Task PersonCancel_FinishedRootWithLiveSubtask_CancelsSubtaskWithoutChangingRoot()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock);

        var runId = "run-d8a-fin-root";
        var root = await StartAsync(cell, "shp-root-2", runId);
        var spawned = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
        var child = ((InternalCellDecision.SpawnSubWorkflows)spawned.Decision).Body.Children.Single();

        // Mark root cleanly Finished/Finished while child is still Running.
        await MutateAsync(cell, root.ElsaInstanceId, i =>
        {
            i.Status = WorkflowStatus.Finished;
            i.SubStatus = WorkflowSubStatus.Finished;
            i.WorkflowState.Status = WorkflowStatus.Finished;
            i.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            i.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Complete,
                StageId = "r2",
            });
        });
        var rootBefore = (await LoadAsync(cell, root.ElsaInstanceId)).UpdatedAt;

        var res = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");

        var rootAfter = await LoadAsync(cell, root.ElsaInstanceId);
        rootAfter.SubStatus.Should().Be(WorkflowSubStatus.Finished, "finished root itself must stay unchanged");
        rootAfter.UpdatedAt.Should().Be(rootBefore);

        var childAfter = await LoadAsync(cell, child.ElsaInstanceId);
        childAfter.Status.Should().Be(WorkflowStatus.Finished, "live subtask under finished root must be cancelled");
        childAfter.SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
    }

    // ── Person cancel walks past foreign/unreadable middle subtask to cancel owned grandchild ──

    [TestCase("foreign_owner")]
    [TestCase("unreadable_row")]
    public async Task PersonCancel_UnverifiableOrUnreadableMiddle_CancelsOwnedGrandchild_NeverChangesMiddle(string mode)
    {
        var clock = new MutableClock(BaseNow);
        var logs = new LogSink();
        string? unreadableMidId = null;

        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock, change: s =>
        {
            s.AddSingleton<ILoggerProvider>(logs);
            DecorateStore(s, filter =>
            {
                if (unreadableMidId is not null
                    && (string.Equals(filter.Id, unreadableMidId, StringComparison.Ordinal)
                        || (filter.Ids is { } ids && ids.Contains(unreadableMidId))))
                    throw new InvalidOperationException("corrupt_middle_row");
            });
        });

        var runId = $"run-d8b-{mode}";
        var root = await StartAsync(cell, "shp-root-3", runId);
        var atMid = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1");
        var mid = ((InternalCellDecision.SpawnSubWorkflows)atMid.Decision).Body.Children.Single();
        var atLeaf = await NextAsync(cell, runId, mid.ElsaInstanceId, mid.BookmarkToken, "m1");
        var leaf = ((InternalCellDecision.SpawnSubWorkflows)atLeaf.Decision).Body.Children.Single();

        if (mode == "foreign_owner")
        {
            await MutateAsync(cell, mid.ElsaInstanceId, i => i.WorkflowState.Properties[ElsaBrainCellBridgeService.PropSeat] = "other-seat");
        }
        else
        {
            unreadableMidId = mid.ElsaInstanceId;
        }
        logs.Entries.Clear();

        var res = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");

        unreadableMidId = null;
        (await LoadAsync(cell, root.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
        (await LoadAsync(cell, mid.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running,
            "middle subtask whose owner is not verified or cannot be read must never be modified");
        (await LoadAsync(cell, leaf.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled,
            "owned grandchild below unreadable/unverifiable middle must still be cancelled");
        logs.Entries.Where(e => e.Level == LogLevel.Warning).Select(e => e.Message)
            .Should().Contain(m => m.Contains(mid.ElsaInstanceId, StringComparison.Ordinal));
    }

    // ── Open actions below a finished middle subtask belong in parent's terminal OpenActions ──

    [Test]
    public async Task PersonCancel_OpenActionsBelowFinishedMiddle_IncludedInParentHalt()
    {
        var clock = new MutableClock(BaseNow);
        await using var cell = await BuildCellAsync(Pool, ShapeFlows(), clock: clock);

        var runId = "run-d8c-open-actions";
        var root = await StartAsync(cell, "shp-root-3-action", runId, "calls_and_fill");
        var atMid = await NextAsync(cell, runId, root.ElsaInstanceId, root.BookmarkToken, "r1", extraCaps: "calls_and_fill");
        var mid = ((InternalCellDecision.SpawnSubWorkflows)atMid.Decision).Body.Children.Single();
        var atLeaf = await NextAsync(cell, runId, mid.ElsaInstanceId, mid.BookmarkToken, "m1", extraCaps: "calls_and_fill");
        var leaf = ((InternalCellDecision.SpawnSubWorkflows)atLeaf.Decision).Body.Children.Single();
        // Move leaf to leaf_push (which has an uncompleted "push" action).
        await NextAsync(cell, runId, leaf.ElsaInstanceId, leaf.BookmarkToken, "leaf_prep", extraCaps: "calls_and_fill");

        // Mark mid cleanly finished while leaf sits at leaf_push.
        await MutateAsync(cell, mid.ElsaInstanceId, i =>
        {
            i.Status = WorkflowStatus.Finished;
            i.SubStatus = WorkflowSubStatus.Finished;
            i.WorkflowState.Status = WorkflowStatus.Finished;
            i.WorkflowState.SubStatus = WorkflowSubStatus.Finished;
            i.WorkflowState.Properties[DesktopStepMailbox.DirectiveProperty] = DesktopStepMailbox.Serialize(new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.Complete,
                StageId = "m2",
            });
        });

        var res = await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = runId, Caller = Caller(Pool), ElsaInstanceId = root.ElsaInstanceId,
        }, default));
        res.Ok.Should().BeTrue($"{res.StatusCode} {res.Error}");
        res.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().Contain("push",
                "parent's terminal OpenActions must include open actions from a cancelled grandchild below a finished middle subtask");
    }

    // ── Proxy helpers ──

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

    private static void DecorateRuntimeRun(IServiceCollection services, Action<string> beforeRunInstance)
    {
        var desc = services.Last(d => d.ServiceType == typeof(IWorkflowRuntime));
        services.Remove(desc);
        services.Add(new ServiceDescriptor(typeof(IWorkflowRuntime), sp =>
        {
            var inner = desc.ImplementationFactory is not null
                ? (IWorkflowRuntime)desc.ImplementationFactory(sp)
                : (IWorkflowRuntime)ActivatorUtilities.CreateInstance(sp, desc.ImplementationType!);
            return RuntimeProxy.Wrap(inner, beforeRunInstance);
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

    private class RuntimeProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowRuntime _inner = null!;
        private Action<string> _beforeRun = null!;

        public static IWorkflowRuntime Wrap(IWorkflowRuntime inner, Action<string> beforeRun)
        {
            var proxy = Create<IWorkflowRuntime, RuntimeProxy>();
            var p = (RuntimeProxy)(object)proxy;
            p._inner = inner;
            p._beforeRun = beforeRun;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "CreateClientAsync" && args is { Length: >= 1 })
            {
                var task = (ValueTask<IWorkflowClient>)targetMethod.Invoke(_inner, args)!;
                var id = args[0]?.ToString() ?? string.Empty;
                return WrapClientAsync(task, id);
            }
            return targetMethod!.Invoke(_inner, args);
        }

        private async ValueTask<IWorkflowClient> WrapClientAsync(ValueTask<IWorkflowClient> innerTask, string id)
            => ClientProxy.Wrap(await innerTask.ConfigureAwait(false), id, _beforeRun);
    }

    private class ClientProxy : System.Reflection.DispatchProxy
    {
        private IWorkflowClient _inner = null!;
        private string _id = string.Empty;
        private Action<string> _beforeRun = null!;

        public static IWorkflowClient Wrap(IWorkflowClient inner, string id, Action<string> beforeRun)
        {
            var proxy = Create<IWorkflowClient, ClientProxy>();
            var p = (ClientProxy)(object)proxy;
            p._inner = inner;
            p._id = id;
            p._beforeRun = beforeRun;
            return proxy;
        }

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "RunInstanceAsync")
                _beforeRun(_id);
            try { return targetMethod!.Invoke(_inner, args); }
            catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }
    }
}
