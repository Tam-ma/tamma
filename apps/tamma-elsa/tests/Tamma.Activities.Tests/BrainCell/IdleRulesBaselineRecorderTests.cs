using System.Collections;
using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Compression;
using System.Reflection;
using System.Text.Json;
using Elsa.Common.Models;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.State;
using Medallion.Threading;
using Microsoft.Extensions.DependencyInjection;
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
/// Self-contained fixture builder, replay harness, and baseline recorder compatible with both
/// commit 7b9904a13 and the current branch. Run against a detached checkout of 7b9904a13 with
/// <c>IDLE_RULES_RECORD_DIR</c> set to regenerate the checked-in hand-picked and seeded random
/// baselines.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public sealed class IdleRulesBaselineRecorderTests
{
    internal const string PropCancelRequestedName = "Tamma:BrainCell:CancelRequested";
    internal const string PropEndingReasonName = "Tamma:BrainCell:EndingReason";
    internal static readonly DateTimeOffset BaseNow = new(2026, 6, 15, 12, 0, 0, TimeSpan.Zero);

    internal static readonly JsonSerializerOptions FixtureJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    internal static readonly JsonSerializerOptions PrettyFixtureJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        WriteIndented = true,
    };

    internal sealed record FixtureRow(
        string Id,
        string DefinitionId,
        string DefinitionVersionId,
        int Version,
        string? ParentWorkflowInstanceId,
        string? CorrelationId,
        string? Name,
        WorkflowStatus Status,
        WorkflowSubStatus SubStatus,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt,
        DateTimeOffset? FinishedAt,
        string WorkflowStateJson);

    internal sealed record FixtureBookmark(
        string Id,
        string ActivityTypeName,
        string Hash,
        string WorkflowInstanceId,
        string? ActivityInstanceId,
        string? CorrelationId,
        string? PayloadJson,
        string? MetadataJson,
        DateTimeOffset CreatedAt);

    internal sealed record FixtureClaim(
        string InstanceId,
        string BookmarkId,
        string InputJson,
        bool FinalSubtaskReceipt = false);

    internal sealed record ClientExpirySpec(string RootId, string RunId, string BookmarkToken);
    internal sealed record PersonCancelSpec(string? TargetInstanceId, string RunId);

    internal sealed record StateFixture(
        string Name,
        int? Seed,
        string Pool,
        bool IsControl,
        List<string> Features,
        DateTimeOffset Now,
        int IdleMaxCandidates,
        int IdlePageSize,
        int IdleMaxScanned,
        int RetentionMaxPerSweep,
        int? LockPoolCapacity,
        List<string> HeldLockInstanceIds,
        List<string> UnreadableInstanceIds,
        List<string> FailChildrenOfParentIds,
        List<FixtureClaim> PendingClaims,
        ClientExpirySpec? ClientExpiry,
        PersonCancelSpec? PersonCancel,
        List<string> Operations,
        List<FixtureRow> Instances,
        List<FixtureBookmark> Bookmarks);

    internal sealed record BookmarkRowSnapshot(
        string Id,
        string WorkflowInstanceId,
        string Name,
        string ActivityTypeName,
        string Hash,
        string? ActivityInstanceId,
        string? CorrelationId,
        string? PayloadJson,
        string? MetadataJson,
        DateTimeOffset? CreatedAt);

    internal sealed record ClaimRowSnapshot(
        string InstanceId,
        long Generation,
        string? ClaimedBookmarkId,
        string? ClaimedInputJson,
        DateTimeOffset UpdatedAt);

    internal sealed record OperationOutcome(
        string Operation,
        Dictionary<string, string> Ended,
        List<string> DeletedIds,
        List<string> CreatedIds,
        string? ErrorType,
        int? ClientStatusCode,
        string? ClientError,
        string? ClientDecision,
        Dictionary<string, string> FinalStates,
        Dictionary<string, List<string>> EmittedEvents,
        List<BookmarkRowSnapshot> Bookmarks,
        List<ClaimRowSnapshot> Claims);

    internal sealed record BaselineStateRecord(
        string Name,
        int? Seed,
        bool IsControl,
        List<OperationOutcome> Operations);

    internal sealed record BaselineDocument(
        string RecordedFromCommit,
        string Note,
        List<BaselineStateRecord> States);

    internal static BrainFlowFile[] ComparisonFlows(CellPool pool)
    {
        var poolName = pool == CellPool.Saas ? "saas" : "desktop";
        string F(string extra, params string[] stages) => Flow($"\"pools\": [\"{poolName}\"]" + (string.IsNullOrEmpty(extra) ? "" : ", " + extra), stages);
        return WithEngines(new[]
        {
            File("cmp-single", F("", S("work"), S("after"))),
            File("cmp-single-push", F("", S("prep"), S("push_step", """ "call": {"type": "git_action", "key": "push"} """, "bookkeeping"), S("after"))),
            File("cmp-single-wait-none", F("", S("prep"), Gate("ask_none", """ "timeout": "none" """), S("after"))),
            File("cmp-single-wait-timed", F("", S("prep"), Gate("ask_timed"), S("after"))),
            File("cmp-single-pr-none", F("",
                S("prep"),
                """{ "stage_id": "wait_checks", "title": "Checks", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "tracker_action", "key": "forge.pr.checks.wait" }, "result": ["passed", "checks_failed"], "routes": { "passed": "next", "checks_failed": "escalate" } }""",
                S("after"))),
            File("cmp-single-pr-deadline", F("",
                S("prep"),
                """{ "stage_id": "wait_checks", "title": "Checks", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "tracker_action", "key": "forge.pr.checks.wait", "params": { "deadline_minutes": 60 } }, "result": ["passed", "checks_failed", "still_running"], "routes": { "passed": "next", "checks_failed": "escalate", "still_running": "halt" } }""",
                S("after"))),
            File("cmp-leaf", F("", S("leaf_work"), S("leaf_after")), NoInputs),
            File("cmp-leaf-one", F("", S("leaf_work")), NoInputs),
            File("cmp-leaf-wait-none", F("", S("leaf_prep"), Gate("leaf_ask", """ "timeout": "none" """), S("leaf_after")), NoInputs),
            File("cmp-leaf-wait-timed", F("", S("leaf_prep"), Gate("leaf_ask"), S("leaf_after")), NoInputs),
            File("cmp-leaf-pr-none", F("",
                S("leaf_prep"),
                """{ "stage_id": "wait_checks", "title": "Checks", "role": "developer", "kind": "bookkeeping", "max_retries": 0, "call": { "type": "tracker_action", "key": "forge.pr.checks.wait" }, "result": ["passed", "checks_failed"], "routes": { "passed": "next", "checks_failed": "escalate" } }""",
                S("leaf_after")), NoInputs),
            File("cmp-mid", F("", S("m1"), Sub("call_leaf", "cmp-leaf", Plain), S("m2")), NoInputs),
            File("cmp-mid-one", F("", S("m1"), Sub("call_leaf", "cmp-leaf-one", Plain), S("m2")), NoInputs),
            File("cmp-mid-wait", F("", S("m1"), Sub("call_leaf", "cmp-leaf-wait-none", Plain), S("m2")), NoInputs),
            File("cmp-root-2", F("", S("r1"), Sub("call_child", "cmp-leaf", Plain), S("r2"))),
            File("cmp-root-2-one", F("", S("r1"), Sub("call_child", "cmp-leaf-one", Plain), S("r2"))),
            File("cmp-root-2-wait", F("", S("r1"), Sub("call_child", "cmp-leaf-wait-none", Plain), S("r2"))),
            File("cmp-root-2-pr", F("", S("r1"), Sub("call_child", "cmp-leaf-pr-none", Plain), S("r2"))),
            File("cmp-root-3", F("", S("r1"), Sub("call_mid", "cmp-mid", Plain), S("r2"))),
            File("cmp-root-3-one", F("", S("r1"), Sub("call_mid", "cmp-mid-one", Plain), S("r2"))),
            File("cmp-root-3-wait", F("", S("r1"), Sub("call_mid", "cmp-mid-wait", Plain), S("r2"))),
            File("cmp-fan-leaf", F("", S("leaf_work")), NoInputs),
            File("cmp-fan2-root", F("",
                S("f1_prep"),
                """{ "stage_id": "f1", "title": "F1", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f1_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "cmp-fan-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("f2_prep"),
                """{ "stage_id": "f2", "title": "F2", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f2_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "cmp-fan-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("f3_prep"),
                """{ "stage_id": "f3", "title": "F3", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f3_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "cmp-fan-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
                S("park_here"))),
        });
    }

    internal static CellPool ParsePool(string pool)
        => string.Equals(pool, "saas", StringComparison.OrdinalIgnoreCase) ? CellPool.Saas : CellPool.Desktop;

    internal static List<string> AllComparisonCaps(CellPool pool)
        => StartRequest("cmp-single", pool).Capabilities!
            .Concat(new[] { BrainCellCapabilities.ForEachFlows, "calls_and_fill", "pr_delivery" })
            .Distinct(StringComparer.Ordinal)
            .ToList();

    internal static StepReceipt DoneReceipt()
        => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    internal static string PendingReceiptInputJson(DateTimeOffset at)
        => ClaimInputCodec.Serialize(new Dictionary<string, object>
        {
            [DesktopStepMailbox.InputReceipt] = BrainCellWire.Serialize(DoneReceipt()),
            [DesktopStepMailbox.InputReceiptAcceptedAtMs] = at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        });

    internal static string PendingActionReceiptInputJson(DateTimeOffset at)
        => ClaimInputCodec.Serialize(new Dictionary<string, object>
        {
            [DesktopStepMailbox.InputReceipt] = BrainCellWire.Serialize(new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                ExecutedRole = BrainRole.Developer,
                ActionOutcome = ActionOutcome.Done,
            }),
            [DesktopStepMailbox.InputReceiptAcceptedAtMs] = at.ToUnixTimeMilliseconds().ToString(CultureInfo.InvariantCulture),
        });

    /// <summary>Reusable in-memory TestCell per pool for fast replay of hundreds of states.</summary>
    internal sealed class ReplayHost : IAsyncDisposable
    {
        private readonly Dictionary<CellPool, PoolSlot> _slots = new();

        private sealed class PoolSlot(
            TestCell cell,
            SettableClock clock,
            InMemoryRunClaimFence claimFence,
            ConfigurableLockProvider locks,
            HashSet<string> unreadableIds,
            HashSet<string> failChildrenParentIds,
            Dictionary<string, string> defVersionById)
        {
            public TestCell Cell { get; } = cell;
            public SettableClock Clock { get; } = clock;
            public InMemoryRunClaimFence ClaimFence { get; } = claimFence;
            public ConfigurableLockProvider Locks { get; } = locks;
            public HashSet<string> UnreadableIds { get; } = unreadableIds;
            public HashSet<string> FailChildrenParentIds { get; } = failChildrenParentIds;
            public Dictionary<string, string> DefVersionById { get; } = defVersionById;
        }

        private async Task<PoolSlot> GetSlotAsync(CellPool pool)
        {
            if (_slots.TryGetValue(pool, out var existing))
                return existing;

            var clock = new SettableClock(BaseNow);
            var claimFence = new InMemoryRunClaimFence(clock);
            var locks = new ConfigurableLockProvider();
            var unreadableIds = new HashSet<string>(StringComparer.Ordinal);
            var failChildrenParentIds = new HashSet<string>(StringComparer.Ordinal);

            var cell = await BuildCellAsync(pool, ComparisonFlows(pool), clock: clock, change: services =>
            {
                services.AddSingleton<DesktopCellRetentionMetrics>();
                services.AddSingleton<IRunClaimFence>(claimFence);
                services.AddSingleton<IDistributedLockProvider>(locks);
                var desc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
                services.Remove(desc);
                services.Add(new ServiceDescriptor(typeof(IWorkflowInstanceStore), sp =>
                {
                    var inner = desc.ImplementationFactory is not null
                        ? (IWorkflowInstanceStore)desc.ImplementationFactory(sp)
                        : (IWorkflowInstanceStore)ActivatorUtilities.CreateInstance(sp, desc.ImplementationType!);
                    return DeterministicStoreProxy.Wrap(inner, filter =>
                    {
                        if (failChildrenParentIds.Count > 0
                            && filter.ParentWorkflowInstanceIds is { } pIds
                            && pIds.Any(failChildrenParentIds.Contains))
                            throw new InvalidOperationException("storage_child_descendants_error");
                        if (unreadableIds.Count == 0) return;
                        if (filter.Id is { } id && unreadableIds.Contains(id))
                            throw new InvalidOperationException("unreadable_fixture_row");
                        if (filter.Ids is { } ids && ids.Any(unreadableIds.Contains))
                            throw new InvalidOperationException("unreadable_fixture_row");
                    });
                }, desc.Lifetime));
            });

            Dictionary<string, string> defById;
            using (var scope = cell.Services.CreateScope())
            {
                var defs = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
                defById = (await defs.FindManyAsync(new WorkflowDefinitionFilter()))
                    .GroupBy(d => d.DefinitionId, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.Version).First().Id, StringComparer.Ordinal);
            }

            var slot = new PoolSlot(cell, clock, claimFence, locks, unreadableIds, failChildrenParentIds, defById);
            _slots[pool] = slot;
            return slot;
        }

        public async Task<OperationOutcome> RunOperationAsync(StateFixture fixture, string operation)
        {
            var pool = ParsePool(fixture.Pool);
            var slot = await GetSlotAsync(pool);
            slot.UnreadableIds.Clear();
            slot.FailChildrenParentIds.Clear();
            slot.Locks.Reset();
            slot.Clock.Set(fixture.Now);
            ClearClaimFence(slot.ClaimFence);

            await ImportFixtureAsync(slot, fixture);

            var before = fixture.Instances.ToDictionary(
                i => i.Id,
                i => FormatState(i.Status, i.SubStatus, ExtractDirectiveSummary(i.WorkflowStateJson), ExtractMarkers(i.WorkflowStateJson)),
                StringComparer.Ordinal);

            slot.Locks.Configure(fixture.LockPoolCapacity, fixture.HeldLockInstanceIds);
            foreach (var bad in fixture.UnreadableInstanceIds)
                slot.UnreadableIds.Add(bad);
            foreach (var fp in fixture.FailChildrenOfParentIds)
                slot.FailChildrenParentIds.Add(fp);

            string? errorType = null;
            int? clientStatus = null;
            string? clientError = null;
            string? clientDecision = null;

            try
            {
                switch (operation)
                {
                    case "idle_sweep":
                        var idleSvc = new BrainCellParkedRunService(
                            slot.Cell.Services.GetRequiredService<IServiceScopeFactory>(),
                            slot.Cell.Services.GetRequiredService<BrainCellOptions>(),
                            slot.Clock,
                            NullLogger<BrainCellParkedRunService>.Instance)
                        {
                            MaxCandidatesPerSweep = fixture.IdleMaxCandidates,
                            PageSize = fixture.IdlePageSize,
                            MaxScannedPerSweep = fixture.IdleMaxScanned,
                        };
                        await idleSvc.SweepOnceAsync(default);
                        break;

                    case "retention_sweep":
                        var retSvc = new DesktopCellRetentionService(
                            slot.Cell.Services.GetRequiredService<IServiceScopeFactory>(),
                            slot.Cell.Services.GetRequiredService<BrainCellOptions>(),
                            slot.Clock,
                            slot.Cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
                            NullLogger<DesktopCellRetentionService>.Instance)
                        {
                            MaxPerSweep = fixture.RetentionMaxPerSweep,
                        };
                        await retSvc.SweepOnceAsync(default);
                        break;

                    case "client_expiry":
                        var target = fixture.ClientExpiry!;
                        var expRes = await slot.Cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
                        {
                            RunId = target.RunId,
                            Caller = Caller(pool),
                            ElsaInstanceId = target.RootId,
                            BookmarkToken = target.BookmarkToken,
                            ResumeState = ResumeState.Interrupted,
                            Expired = true,
                            Capabilities = AllComparisonCaps(pool),
                        }, default));
                        clientStatus = expRes.StatusCode;
                        clientError = expRes.Error;
                        clientDecision = FormatClientDecision(expRes.Value);
                        break;

                    case "person_cancel":
                        var cancelTarget = fixture.PersonCancel!;
                        var cancelRes = await slot.Cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
                        {
                            RunId = cancelTarget.RunId,
                            Caller = Caller(pool),
                            ElsaInstanceId = cancelTarget.TargetInstanceId,
                        }, default));
                        clientStatus = cancelRes.StatusCode;
                        clientError = cancelRes.Error;
                        clientDecision = FormatClientDecision(cancelRes.Value);
                        break;

                    case "startup_recovery":
                        await RunRealStartupServiceOnceAsync(slot, pool, fixture);
                        break;

                    default:
                        throw new InvalidOperationException($"Unknown operation: {operation}");
                }
            }
            catch (Exception ex)
            {
                errorType = ex.GetType().Name;
            }
            finally
            {
                slot.UnreadableIds.Clear();
                slot.FailChildrenParentIds.Clear();
                slot.Locks.Reset();
            }

            using var scope = slot.Cell.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var remaining = (await store.FindManyAsync(new WorkflowInstanceFilter()))
                .ToDictionary(i => i.Id, StringComparer.Ordinal);

            var origIds = fixture.Instances.Select(i => i.Id).ToHashSet(StringComparer.Ordinal);
            var createdIds = remaining.Keys.Where(id => !origIds.Contains(id)).OrderBy(id => id, StringComparer.Ordinal).ToList();
            var deletedIds = new List<string>();
            var ended = new Dictionary<string, string>(StringComparer.Ordinal);
            var finalStates = new Dictionary<string, string>(StringComparer.Ordinal);
            var emittedEvents = new Dictionary<string, List<string>>(StringComparer.Ordinal);

            foreach (var orig in fixture.Instances.OrderBy(i => i.Id, StringComparer.Ordinal))
            {
                if (!remaining.TryGetValue(orig.Id, out var now))
                {
                    deletedIds.Add(orig.Id);
                    finalStates[orig.Id] = "Deleted";
                    continue;
                }
                var dir = now.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
                    ? DesktopStepMailbox.Read(raw)
                    : null;
                var dirSummary = FormatDirective(dir);
                var markers = ExtractMarkers(now.WorkflowState);
                var afterStr = FormatState(now.Status, now.SubStatus, dirSummary, markers);
                finalStates[orig.Id] = afterStr;
                emittedEvents[orig.Id] = FormatEvents(now.WorkflowState);

                var becameFinished = orig.Status != WorkflowStatus.Finished && now.Status == WorkflowStatus.Finished;
                var gainedTerminalRecord = orig.Status == WorkflowStatus.Finished
                    && !string.Equals(before[orig.Id], afterStr, StringComparison.Ordinal);
                if (becameFinished || gainedTerminalRecord)
                    ended[orig.Id] = DeriveEndReason(now, dir);
            }
            foreach (var createdId in createdIds)
            {
                var now = remaining[createdId];
                var dir = now.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
                    ? DesktopStepMailbox.Read(raw)
                    : null;
                finalStates[createdId] = FormatState(now.Status, now.SubStatus, FormatDirective(dir), ExtractMarkers(now.WorkflowState));
                emittedEvents[createdId] = FormatEvents(now.WorkflowState);
            }

            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var storedBookmarks = (await bmStore.FindManyAsync(new BookmarkFilter())).ToList();
            var bookmarks = ValidateAndSnapshotBookmarks(fixture, remaining, storedBookmarks);

            var claims = SnapshotClaims(slot.ClaimFence);

            return new OperationOutcome(operation, ended, deletedIds, createdIds, errorType, clientStatus, clientError, clientDecision, finalStates, emittedEvents, bookmarks, claims);
        }

        internal static List<BookmarkRowSnapshot> ValidateAndSnapshotBookmarks(
            StateFixture fixture,
            IReadOnlyDictionary<string, WorkflowInstance> remaining,
            IReadOnlyList<StoredBookmark> storedBookmarks)
        {
            var origBookmarkIds = fixture.Bookmarks.Select(b => b.Id).ToHashSet(StringComparer.Ordinal);
            var origActivityInstanceIds = fixture.Bookmarks
                .Where(b => !string.IsNullOrEmpty(b.ActivityInstanceId))
                .Select(b => b.ActivityInstanceId!)
                .ToHashSet(StringComparer.Ordinal);

            // Validate every newly created bookmark against its workflow state, directive, and activity
            // execution context before normalizing generated ids, and preserve the activity-instance relation.
            var newBookmarkMatches = new Dictionary<StoredBookmark, (string? NodeKey, string RawActivityInstanceId)>();
            foreach (var b in storedBookmarks)
            {
                if (origBookmarkIds.Contains(b.Id))
                    continue;

                if (!remaining.TryGetValue(b.WorkflowInstanceId, out var inst))
                    throw new InvalidOperationException(
                        $"Stored bookmark '{b.Id}' references missing workflow instance '{b.WorkflowInstanceId}'.");

                var wsBm = inst.WorkflowState.Bookmarks.FirstOrDefault(x => string.Equals(x.Id, b.Id, StringComparison.Ordinal));
                if (wsBm is null)
                    throw new InvalidOperationException(
                        $"New stored bookmark '{b.Id}' for instance '{b.WorkflowInstanceId}' does not match any bookmark in WorkflowState.Bookmarks.");

                if (string.IsNullOrEmpty(b.ActivityInstanceId))
                    throw new InvalidOperationException(
                        $"New stored bookmark '{b.Id}' for instance '{b.WorkflowInstanceId}' has no ActivityInstanceId.");

                if (!string.Equals(wsBm.ActivityInstanceId, b.ActivityInstanceId, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"New stored bookmark '{b.Id}' for instance '{b.WorkflowInstanceId}' ActivityInstanceId '{b.ActivityInstanceId}' does not match WorkflowState bookmark ActivityInstanceId '{wsBm.ActivityInstanceId}'.");

                if (!inst.WorkflowState.ActivityExecutionContexts.Any(aec => string.Equals(aec.Id, b.ActivityInstanceId, StringComparison.Ordinal)))
                    throw new InvalidOperationException(
                        $"New stored bookmark '{b.Id}' for instance '{b.WorkflowInstanceId}' ActivityInstanceId '{b.ActivityInstanceId}' does not match any ActivityExecutionContext.");

                if (!string.Equals(wsBm.Name, b.Name, StringComparison.Ordinal)
                    || !string.Equals(wsBm.Hash, b.Hash, StringComparison.Ordinal))
                    throw new InvalidOperationException(
                        $"New stored bookmark '{b.Id}' for instance '{b.WorkflowInstanceId}' Name/Hash ('{b.Name}'/'{b.Hash}') does not match WorkflowState bookmark ('{wsBm.Name}'/'{wsBm.Hash}').");

                if (!string.Equals(b.Name, "Elsa.Delay", StringComparison.Ordinal))
                {
                    var dir = inst.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var rawDir)
                        ? DesktopStepMailbox.Read(rawDir)
                        : null;
                    if (dir is null || !string.Equals(dir.BookmarkId, b.Id, StringComparison.Ordinal))
                        throw new InvalidOperationException(
                            $"New stored bookmark '{b.Id}' for instance '{b.WorkflowInstanceId}' does not match directive BookmarkId '{dir?.BookmarkId ?? "<null>"}'.");
                }

                var nodeKey = wsBm.ActivityNodeId ?? wsBm.ActivityId ?? b.Name;
                newBookmarkMatches[b] = (nodeKey, b.ActivityInstanceId);
            }

            // Build deterministic per-workflow relation tokens for new ActivityInstanceIds so co-reference
            // and activity-node identity are preserved across runs.
            var newAecTokens = new Dictionary<(string WorkflowInstanceId, string RawAecId), string>();
            foreach (var grp in newBookmarkMatches
                         .GroupBy(kv => kv.Key.WorkflowInstanceId, StringComparer.Ordinal)
                         .OrderBy(g => g.Key, StringComparer.Ordinal))
            {
                var nextIdx = 0;
                foreach (var kv in grp
                             .OrderBy(x => x.Value.NodeKey, StringComparer.Ordinal)
                             .ThenBy(x => x.Key.Name, StringComparer.Ordinal)
                             .ThenBy(x => x.Key.Hash, StringComparer.Ordinal)
                             .ThenBy(x => x.Key.CorrelationId, StringComparer.Ordinal))
                {
                    var rawAec = kv.Value.RawActivityInstanceId;
                    var mapKey = (grp.Key, rawAec);
                    if (newAecTokens.ContainsKey(mapKey))
                        continue;
                    newAecTokens[mapKey] = origActivityInstanceIds.Contains(rawAec)
                        ? rawAec
                        : $"<new-aec:{kv.Value.NodeKey}#{nextIdx++}>";
                }
            }

            return storedBookmarks
                .Select(b =>
                {
                    var isOrig = origBookmarkIds.Contains(b.Id);
                    var actInstId = isOrig
                        ? b.ActivityInstanceId
                        : newAecTokens[(b.WorkflowInstanceId, b.ActivityInstanceId!)];
                    return new BookmarkRowSnapshot(
                        Id: isOrig ? b.Id : "<new>",
                        WorkflowInstanceId: b.WorkflowInstanceId,
                        Name: b.Name,
                        ActivityTypeName: b.ActivityTypeName,
                        Hash: b.Hash,
                        ActivityInstanceId: actInstId,
                        CorrelationId: b.CorrelationId,
                        PayloadJson: b.Payload is null ? null : JsonSerializer.Serialize(b.Payload),
                        MetadataJson: b.Metadata is null ? null : JsonSerializer.Serialize(b.Metadata),
                        CreatedAt: isOrig ? b.CreatedAt : null);
                })
                .OrderBy(b => b.WorkflowInstanceId, StringComparer.Ordinal)
                .ThenBy(b => b.Id, StringComparer.Ordinal)
                .ThenBy(b => b.Name, StringComparer.Ordinal)
                .ThenBy(b => b.ActivityTypeName, StringComparer.Ordinal)
                .ThenBy(b => b.Hash, StringComparer.Ordinal)
                .ThenBy(b => b.ActivityInstanceId, StringComparer.Ordinal)
                .ToList();
        }

        private static async Task RunRealStartupServiceOnceAsync(PoolSlot slot, CellPool pool, StateFixture fixture)
        {
            var startupClock = new StartupTimeProvider(slot.Clock);
            var scopeTracker = new TrackingScopeFactory(slot.Cell.Services.GetRequiredService<IServiceScopeFactory>());
            var startupOpts = new BrainCellOptions
            {
                Enabled = true,
                Pool = pool,
                CellId = "startup-cell",
                Key = new byte[32],
                ParkedRunHours = BrainCellOptions.DefaultParkedRunHours,
                RetentionSweepMinutes = 60,
            };
            using var svc = new BrainCellParkedRunService(
                scopeTracker,
                startupOpts,
                startupClock,
                NullLogger<BrainCellParkedRunService>.Instance)
            {
                MaxCandidatesPerSweep = fixture.IdleMaxCandidates,
                PageSize = fixture.IdlePageSize,
                MaxScannedPerSweep = fixture.IdleMaxScanned,
            };

            await svc.StartAsync(default);
            // Wait until ExecuteAsync has entered SweepOnceAsync (called GetUtcNow) and all scopes/locks have drained.
            var deadline = DateTime.UtcNow.AddSeconds(10);
            while (DateTime.UtcNow < deadline)
            {
                if (svc.ExecuteTask is { IsCompleted: true })
                    break;
                if (startupClock.UtcNowCalls > 0 && scopeTracker.ActiveScopes == 0 && slot.Locks.ActiveWaits == 0)
                {
                    var snapCount = scopeTracker.TotalScopes;
                    await Task.Delay(15);
                    if (scopeTracker.ActiveScopes == 0 && slot.Locks.ActiveWaits == 0 && scopeTracker.TotalScopes == snapCount)
                        break;
                }
                else
                {
                    await Task.Delay(5);
                }
            }
            await svc.StopAsync(default);
        }

        private static async Task ImportFixtureAsync(PoolSlot slot, StateFixture fixture)
        {
            using var scope = slot.Cell.Services.CreateScope();
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
            var serializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();

            await store.DeleteAsync(new WorkflowInstanceFilter());
            await bmStore.DeleteAsync(new BookmarkFilter());

            foreach (var row in fixture.Instances)
            {
                var state = serializer.Deserialize(row.WorkflowStateJson);
                // The recorded runs are older than the run format; every run this engine starts has it, and the rules are compared for those.
                state.Properties[ElsaBrainCellBridgeService.PropRunFormat] = ElsaBrainCellBridgeService.RunFormat;
                var defVerId = slot.DefVersionById.TryGetValue(row.DefinitionId, out var mapped) ? mapped : row.DefinitionVersionId;
                state.DefinitionVersionId = defVerId;
                await store.SaveAsync(new WorkflowInstance
                {
                    Id = row.Id,
                    DefinitionId = row.DefinitionId,
                    DefinitionVersionId = defVerId,
                    Version = row.Version,
                    ParentWorkflowInstanceId = row.ParentWorkflowInstanceId,
                    CorrelationId = row.CorrelationId,
                    Name = row.Name,
                    Status = row.Status,
                    SubStatus = row.SubStatus,
                    CreatedAt = row.CreatedAt,
                    UpdatedAt = row.UpdatedAt,
                    FinishedAt = row.FinishedAt,
                    WorkflowState = state,
                });
            }

            foreach (var bm in fixture.Bookmarks)
            {
                await bmStore.SaveAsync(new StoredBookmark
                {
                    Id = bm.Id,
                    Name = bm.ActivityTypeName,
                    Hash = bm.Hash,
                    WorkflowInstanceId = bm.WorkflowInstanceId,
                    ActivityInstanceId = bm.ActivityInstanceId,
                    CorrelationId = bm.CorrelationId,
                    Payload = bm.PayloadJson is null ? null : JsonSerializer.Deserialize<object>(bm.PayloadJson),
                    Metadata = bm.MetadataJson is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(bm.MetadataJson),
                    CreatedAt = bm.CreatedAt,
                });
            }

            foreach (var claim in fixture.PendingClaims)
            {
                var acq = await slot.ClaimFence.AcquireAsync(claim.InstanceId, createIfMissing: true, default);
                await slot.ClaimFence.TryClaimBookmarkAsync(
                    claim.InstanceId, acq!.Generation, claim.BookmarkId, claim.InputJson,
                    allowUnclaimedRecovery: true,
                    deleteBookmarkFallback: async ct =>
                    {
                        var deleted = await bmStore.DeleteAsync(new BookmarkFilter { BookmarkId = claim.BookmarkId }, ct);
                        return deleted > 0;
                    },
                    default);
            }
        }

        private static void ClearClaimFence(InMemoryRunClaimFence fence)
        {
            foreach (var field in typeof(InMemoryRunClaimFence).GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
            {
                if (field.GetValue(fence) is IDictionary dict)
                    dict.Clear();
            }
        }

        private static List<ClaimRowSnapshot> SnapshotClaims(InMemoryRunClaimFence fence)
        {
            var rows = new List<ClaimRowSnapshot>();
            foreach (var field in typeof(InMemoryRunClaimFence).GetFields(BindingFlags.Instance | BindingFlags.NonPublic))
            {
                if (field.GetValue(fence) is not IDictionary dict)
                    continue;
                foreach (DictionaryEntry de in dict)
                {
                    var id = (string)de.Key;
                    var entry = de.Value!;
                    var t = entry.GetType();
                    var gen = (long)t.GetProperty("Generation")!.GetValue(entry)!;
                    var bmId = (string?)t.GetProperty("ClaimedBookmarkId")!.GetValue(entry);
                    var inputJson = (string?)t.GetProperty("ClaimedInputJson")!.GetValue(entry);
                    var updatedAt = (DateTimeOffset)t.GetProperty("UpdatedAt")!.GetValue(entry)!;
                    rows.Add(new ClaimRowSnapshot(id, gen, bmId, inputJson, updatedAt));
                }
            }
            return rows.OrderBy(r => r.InstanceId, StringComparer.Ordinal).ToList();
        }

        public async ValueTask DisposeAsync()
        {
            foreach (var slot in _slots.Values)
                await slot.Cell.DisposeAsync();
            _slots.Clear();
        }
    }

    internal static string DeriveEndReason(WorkflowInstance inst, DesktopStepDirective? dir)
    {
        if (dir is not null)
        {
            if (dir.Kind == DesktopDirectiveKinds.Complete) return "complete";
            if (dir.Kind == DesktopDirectiveKinds.NotDelivered) return "not_delivered";
            if (dir.Kind == DesktopDirectiveKinds.Escalate) return "escalate";
            if (dir.Kind == DesktopDirectiveKinds.Halt)
            {
                var evReason = DesktopEventLedger.ReadEvents(inst.WorkflowState)
                    .LastOrDefault(e => e.Kind is DesktopRunEventKinds.Cancelled or DesktopRunEventKinds.ParkedExpired)
                    ?.ReasonCode;
                if (evReason is "parent_cancelled" or "parent_expired" or "client_unsupported")
                    return evReason;
                return dir.ReasonCode ?? "halt";
            }
        }
        return inst.SubStatus == WorkflowSubStatus.Cancelled ? "half_cancelled" : inst.SubStatus.ToString().ToLowerInvariant();
    }

    internal static string? FormatClientDecision(InternalCellDirectiveResponse? resp)
    {
        if (resp is null) return null;
        var done = resp.DoneActions is { Count: > 0 } da ? $"[done={string.Join(",", da)}]" : "";
        return resp.Decision switch
        {
            InternalCellDecision.Complete => $"Complete{done}",
            InternalCellDecision.NotDelivered nd => $"NotDelivered:{nd.Body?.ReasonCode}{done}",
            InternalCellDecision.Escalate e => $"Escalate:{e.Directive.ReasonCode}{done}",
            InternalCellDecision.Halt h => $"Halt:{h.Reason.Code}"
                + (h.Reason.OpenActions is { Count: > 0 } oa ? $"[open={string.Join(",", oa)}]" : "") + done,
            InternalCellDecision.Execute ex => $"Execute:{ex.Step.StageId}{done}",
            InternalCellDecision.AwaitHuman w => $"AwaitHuman:{w.Wait.StageId}{done}",
            InternalCellDecision.SpawnSubWorkflows sp => $"Spawn:{sp.Body.StageId}({sp.Body.Children.Count}){done}",
            InternalCellDecision.WaitRetry wr => $"WaitRetry:{wr.Retry.StageId}{done}",
            _ => resp.Decision.GetType().Name + done,
        };
    }

    internal static List<string> FormatEvents(WorkflowState state)
        => DesktopEventLedger.ReadEvents(state)
            .Select(e => $"{e.Seq}:{e.Kind}:{e.StageId ?? ""}:{e.ActionKey ?? ""}:{e.ActionOutcome ?? ""}:{e.Outcome ?? ""}:{e.ReasonCode ?? ""}")
            .ToList();

    internal static string? FormatDirective(DesktopStepDirective? dir)
    {
        if (dir is null) return null;
        var open = dir.OpenActions is { Count: > 0 } oa ? $"[open={string.Join(",", oa)}]" : "";
        return (string.IsNullOrEmpty(dir.ReasonCode) ? dir.Kind : $"{dir.Kind}:{dir.ReasonCode}") + open;
    }

    internal static string? ExtractDirectiveSummary(string stateJson)
    {
        using var doc = JsonDocument.Parse(stateJson);
        if (!doc.RootElement.TryGetProperty("properties", out var props)
            || !props.TryGetProperty(DesktopStepMailbox.DirectiveProperty, out var dirProp))
            return null;
        return FormatDirective(DesktopStepMailbox.Read(dirProp));
    }

    internal static string ExtractMarkers(WorkflowState state)
    {
        var parts = new List<string>();
        if (state.Properties.TryGetValue(PropCancelRequestedName, out var c) && c is not null)
            parts.Add($"cr={c}");
        if (state.Properties.TryGetValue(PropEndingReasonName, out var e) && e is not null)
            parts.Add($"er={e}");
        return parts.Count == 0 ? string.Empty : "[" + string.Join(",", parts) + "]";
    }

    internal static string ExtractMarkers(string stateJson)
    {
        using var doc = JsonDocument.Parse(stateJson);
        if (!doc.RootElement.TryGetProperty("properties", out var props))
            return string.Empty;
        var parts = new List<string>();
        if (props.TryGetProperty(PropCancelRequestedName, out var c))
            parts.Add($"cr={c.GetString()}");
        if (props.TryGetProperty(PropEndingReasonName, out var e))
            parts.Add($"er={e.GetString()}");
        return parts.Count == 0 ? string.Empty : "[" + string.Join(",", parts) + "]";
    }

    internal static string FormatState(WorkflowStatus status, WorkflowSubStatus subStatus, string? dirSummary, string markers)
        => $"{status}/{subStatus}{(string.IsNullOrEmpty(dirSummary) ? "" : $"({dirSummary})")}{markers}";

    internal static async Task<List<T>> ReadGzipJsonAsync<T>(string path)
    {
        await using var fs = System.IO.File.OpenRead(path);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        return (await JsonSerializer.DeserializeAsync<List<T>>(gz, FixtureJson))!;
    }

    internal static async Task<T> ReadGzipJsonObjectAsync<T>(string path)
    {
        await using var fs = System.IO.File.OpenRead(path);
        await using var gz = new GZipStream(fs, CompressionMode.Decompress);
        return (await JsonSerializer.DeserializeAsync<T>(gz, FixtureJson))!;
    }

    internal static async Task WriteGzipJsonAsync<T>(string path, T value)
    {
        await using var fs = System.IO.File.Create(path);
        await using var gz = new GZipStream(fs, CompressionLevel.Optimal);
        await JsonSerializer.SerializeAsync(gz, value, FixtureJson);
    }

    // ── Recorder test (run from a detached 7b9904a13 checkout) ──

    [Test]
    [Explicit("Run from a detached 7b9904a13 checkout with IDLE_RULES_RECORD_DIR set to regenerate comparison baselines.")]
    public async Task Record_7b9904a13_Baselines()
    {
        var outDir = Environment.GetEnvironmentVariable("IDLE_RULES_RECORD_DIR");
        if (string.IsNullOrWhiteSpace(outDir))
            Assert.Ignore("Set IDLE_RULES_RECORD_DIR to record baselines.");

        Directory.CreateDirectory(outDir);
        var replayExisting = string.Equals(
            Environment.GetEnvironmentVariable("IDLE_RULES_REPLAY_EXISTING"), "1", StringComparison.Ordinal);

        List<StateFixture> handPicked;
        List<StateFixture> randomStates;
        if (replayExisting)
        {
            handPicked = JsonSerializer.Deserialize<List<StateFixture>>(
                await System.IO.File.ReadAllTextAsync(Path.Combine(outDir, "states.json")), FixtureJson)!;
            randomStates = await ReadGzipJsonAsync<StateFixture>(Path.Combine(outDir, "random-states.json.gz"));
        }
        else
        {
            var templates = await CaptureTemplatesAsync();
            handPicked = BuildHandPickedStates(templates);
            randomStates = BuildRandomStates(templates, count: 550);
        }

        await using var host = new ReplayHost();
        var handBaseline = new List<BaselineStateRecord>(handPicked.Count);
        foreach (var state in handPicked)
        {
            var ops = new List<OperationOutcome>(state.Operations.Count);
            foreach (var op in state.Operations)
                ops.Add(await host.RunOperationAsync(state, op));
            handBaseline.Add(new BaselineStateRecord(state.Name, state.Seed, state.IsControl, ops));
        }

        var rndBaseline = new List<BaselineStateRecord>(randomStates.Count);
        foreach (var state in randomStates)
        {
            var ops = new List<OperationOutcome>(state.Operations.Count);
            foreach (var op in state.Operations)
                ops.Add(await host.RunOperationAsync(state, op));
            rndBaseline.Add(new BaselineStateRecord(state.Name, state.Seed, state.IsControl, ops));
        }

        if (!replayExisting)
        {
            await System.IO.File.WriteAllTextAsync(
                Path.Combine(outDir, "states.json"),
                JsonSerializer.Serialize(handPicked, PrettyFixtureJson));
            await WriteGzipJsonAsync(Path.Combine(outDir, "random-states.json.gz"), randomStates);
        }

        await System.IO.File.WriteAllTextAsync(
            Path.Combine(outDir, "baseline-7b9904a13.json"),
            JsonSerializer.Serialize(new BaselineDocument(
                "7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9",
                "Recorded directly from commit 7b9904a13 using IdleRulesBaselineRecorderTests.Record_7b9904a13_Baselines with deterministic (UpdatedAt, Id) tie-breaking.",
                handBaseline), PrettyFixtureJson));

        await WriteGzipJsonAsync(Path.Combine(outDir, "random-baseline-7b9904a13.json.gz"), new BaselineDocument(
            "7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9",
            "550 seeded random states (seeds 1..550) recorded directly from commit 7b9904a13 using IdleRulesBaselineRecorderTests.Record_7b9904a13_Baselines.",
            rndBaseline));

        TestContext.Out.WriteLine($"Recorded {handPicked.Count} hand-picked states and {randomStates.Count} random states to {outDir}.");
    }

    // ── Template capture from live 7b9904a13 Elsa runtime ──

    private sealed record TreeTemplate(
        string Key,
        CellPool Pool,
        List<FixtureRow> Instances,
        List<FixtureBookmark> Bookmarks,
        string RootId,
        string RunId,
        string RootBookmarkToken,
        string? ChildId = null,
        string? ChildBookmarkToken = null,
        string? GrandchildId = null,
        string? GrandchildBookmarkToken = null);

    private static async Task<Dictionary<string, TreeTemplate>> CaptureTemplatesAsync()
    {
        var result = new Dictionary<string, TreeTemplate>(StringComparer.Ordinal);
        foreach (var pool in new[] { CellPool.Desktop, CellPool.Saas })
        {
            var clock = new SettableClock(BaseNow);
            await using var cell = await BuildCellAsync(pool, ComparisonFlows(pool), clock: clock);
            var prefix = pool == CellPool.Saas ? "saas:" : "desktop:";

            result[prefix + "single"] = await CaptureOneAsync(cell, pool, "single", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-single", "tmpl-single");
                return (r.ElsaInstanceId, "tmpl-single", r.BookmarkToken, (string?)null, (string?)null, (string?)null, (string?)null);
            });

            if (pool == CellPool.Desktop)
            {
                result[prefix + "single_push"] = await CaptureOneAsync(cell, pool, "single_push", async () =>
                {
                    var r = await StartFlowAsync(cell, pool, "cmp-single-push", "tmpl-spush");
                    var atPush = await NextStepFlowAsync(cell, pool, "tmpl-spush", r.ElsaInstanceId, r.BookmarkToken, "prep");
                    return (atPush.ElsaInstanceId, "tmpl-spush", atPush.BookmarkToken, (string?)null, (string?)null, (string?)null, (string?)null);
                });
            }

            result[prefix + "single_wait_none"] = await CaptureOneAsync(cell, pool, "single_wait_none", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-single-wait-none", "tmpl-wn");
                var w = await NextStepFlowAsync(cell, pool, "tmpl-wn", r.ElsaInstanceId, r.BookmarkToken, "prep");
                return (w.ElsaInstanceId, "tmpl-wn", w.BookmarkToken, (string?)null, (string?)null, (string?)null, (string?)null);
            });

            result[prefix + "single_wait_timed"] = await CaptureOneAsync(cell, pool, "single_wait_timed", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-single-wait-timed", "tmpl-wt");
                var w = await NextStepFlowAsync(cell, pool, "tmpl-wt", r.ElsaInstanceId, r.BookmarkToken, "prep");
                return (w.ElsaInstanceId, "tmpl-wt", w.BookmarkToken, (string?)null, (string?)null, (string?)null, (string?)null);
            });

            result[prefix + "single_pr_none"] = await CaptureOneAsync(cell, pool, "single_pr_none", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-single-pr-none", "tmpl-prn");
                var w = await NextStepFlowAsync(cell, pool, "tmpl-prn", r.ElsaInstanceId, r.BookmarkToken, "prep");
                return (w.ElsaInstanceId, "tmpl-prn", w.BookmarkToken, (string?)null, (string?)null, (string?)null, (string?)null);
            });

            result[prefix + "single_pr_deadline"] = await CaptureOneAsync(cell, pool, "single_pr_deadline", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-single-pr-deadline", "tmpl-prd");
                var w = await NextStepFlowAsync(cell, pool, "tmpl-prd", r.ElsaInstanceId, r.BookmarkToken, "prep");
                return (w.ElsaInstanceId, "tmpl-prd", w.BookmarkToken, (string?)null, (string?)null, (string?)null, (string?)null);
            });

            result[prefix + "tree2"] = await CaptureOneAsync(cell, pool, "tree2", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-root-2", "tmpl-t2");
                var sp = await NextStepFlowAsync(cell, pool, "tmpl-t2", r.ElsaInstanceId, r.BookmarkToken, "r1");
                var ch = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.Single();
                return (sp.ElsaInstanceId, "tmpl-t2", sp.BookmarkToken, ch.ElsaInstanceId, ch.BookmarkToken, (string?)null, (string?)null);
            });

            result[prefix + "tree2_one"] = await CaptureOneAsync(cell, pool, "tree2_one", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-root-2-one", "tmpl-t2o");
                var sp = await NextStepFlowAsync(cell, pool, "tmpl-t2o", r.ElsaInstanceId, r.BookmarkToken, "r1");
                var ch = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.Single();
                return (sp.ElsaInstanceId, "tmpl-t2o", sp.BookmarkToken, ch.ElsaInstanceId, ch.BookmarkToken, (string?)null, (string?)null);
            });

            result[prefix + "tree2_wait"] = await CaptureOneAsync(cell, pool, "tree2_wait", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-root-2-wait", "tmpl-t2w");
                var sp = await NextStepFlowAsync(cell, pool, "tmpl-t2w", r.ElsaInstanceId, r.BookmarkToken, "r1");
                var ch = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.Single();
                var w = await NextStepFlowAsync(cell, pool, "tmpl-t2w", ch.ElsaInstanceId, ch.BookmarkToken, "leaf_prep");
                return (sp.ElsaInstanceId, "tmpl-t2w", sp.BookmarkToken, w.ElsaInstanceId, w.BookmarkToken, (string?)null, (string?)null);
            });

            result[prefix + "tree2_pr"] = await CaptureOneAsync(cell, pool, "tree2_pr", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-root-2-pr", "tmpl-t2pr");
                var sp = await NextStepFlowAsync(cell, pool, "tmpl-t2pr", r.ElsaInstanceId, r.BookmarkToken, "r1");
                var ch = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children.Single();
                var w = await NextStepFlowAsync(cell, pool, "tmpl-t2pr", ch.ElsaInstanceId, ch.BookmarkToken, "leaf_prep");
                return (sp.ElsaInstanceId, "tmpl-t2pr", sp.BookmarkToken, w.ElsaInstanceId, w.BookmarkToken, (string?)null, (string?)null);
            });

            result[prefix + "tree3"] = await CaptureOneAsync(cell, pool, "tree3", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-root-3", "tmpl-t3");
                var sp1 = await NextStepFlowAsync(cell, pool, "tmpl-t3", r.ElsaInstanceId, r.BookmarkToken, "r1");
                var mid = ((InternalCellDecision.SpawnSubWorkflows)sp1.Decision).Body.Children.Single();
                var sp2 = await NextStepFlowAsync(cell, pool, "tmpl-t3", mid.ElsaInstanceId, mid.BookmarkToken, "m1");
                var leaf = ((InternalCellDecision.SpawnSubWorkflows)sp2.Decision).Body.Children.Single();
                return (sp1.ElsaInstanceId, "tmpl-t3", sp1.BookmarkToken, sp2.ElsaInstanceId, sp2.BookmarkToken, leaf.ElsaInstanceId, leaf.BookmarkToken);
            });

            result[prefix + "tree3_one"] = await CaptureOneAsync(cell, pool, "tree3_one", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-root-3-one", "tmpl-t3o");
                var sp1 = await NextStepFlowAsync(cell, pool, "tmpl-t3o", r.ElsaInstanceId, r.BookmarkToken, "r1");
                var mid = ((InternalCellDecision.SpawnSubWorkflows)sp1.Decision).Body.Children.Single();
                var sp2 = await NextStepFlowAsync(cell, pool, "tmpl-t3o", mid.ElsaInstanceId, mid.BookmarkToken, "m1");
                var leaf = ((InternalCellDecision.SpawnSubWorkflows)sp2.Decision).Body.Children.Single();
                return (sp1.ElsaInstanceId, "tmpl-t3o", sp1.BookmarkToken, sp2.ElsaInstanceId, sp2.BookmarkToken, leaf.ElsaInstanceId, leaf.BookmarkToken);
            });

            result[prefix + "tree3_wait"] = await CaptureOneAsync(cell, pool, "tree3_wait", async () =>
            {
                var r = await StartFlowAsync(cell, pool, "cmp-root-3-wait", "tmpl-t3w");
                var sp1 = await NextStepFlowAsync(cell, pool, "tmpl-t3w", r.ElsaInstanceId, r.BookmarkToken, "r1");
                var mid = ((InternalCellDecision.SpawnSubWorkflows)sp1.Decision).Body.Children.Single();
                var sp2 = await NextStepFlowAsync(cell, pool, "tmpl-t3w", mid.ElsaInstanceId, mid.BookmarkToken, "m1");
                var leaf = ((InternalCellDecision.SpawnSubWorkflows)sp2.Decision).Body.Children.Single();
                var w = await NextStepFlowAsync(cell, pool, "tmpl-t3w", leaf.ElsaInstanceId, leaf.BookmarkToken, "leaf_prep");
                return (sp1.ElsaInstanceId, "tmpl-t3w", sp1.BookmarkToken, sp2.ElsaInstanceId, sp2.BookmarkToken, w.ElsaInstanceId, w.BookmarkToken);
            });

            if (pool == CellPool.Desktop)
            {
                result["desktop:fan17_fin"] = await CaptureFanTreeAsync(cell, pool, "fan17_fin", targetsPerFan: new[] { 8, 7, 1 }, finishRoot: true);
                result["desktop:fan18_fin"] = await CaptureFanTreeAsync(cell, pool, "fan18_fin", targetsPerFan: new[] { 8, 8, 1 }, finishRoot: true);
                result["desktop:fan18_active"] = await CaptureFanTreeAsync(cell, pool, "fan18_active", targetsPerFan: new[] { 8, 8, 1 }, finishRoot: false);
                result["desktop:fan25_fin"] = await CaptureFanTreeAsync(cell, pool, "fan25_fin", targetsPerFan: new[] { 8, 8, 8 }, finishRoot: true);
            }
        }
        return result;
    }

    private static async Task<TreeTemplate> CaptureFanTreeAsync(TestCell cell, CellPool pool, string key, int[] targetsPerFan, bool finishRoot)
    {
        return await CaptureOneAsync(cell, pool, key, async () =>
        {
            var runId = $"tmpl-{key}";
            var cur = await StartFlowAsync(cell, pool, "cmp-fan2-root", runId);
            string? lastChildId = null;
            string? lastChildBm = null;
            var stages = new[] { ("f1_prep", "f1"), ("f2_prep", "f2"), ("f3_prep", "f3") };
            for (var idx = 0; idx < stages.Length; idx++)
            {
                var (prep, fan) = stages[idx];
                var count = targetsPerFan[idx];
                if (count == 0)
                {
                    // Skip remaining fans by completing prep with 0 targets isn't needed; finish via 1-target? No, 8+8+0=17:
                    // Complete f3 with 0 targets -> CatalogForEach skips spawning if count == 0? No, let's use 1+8+7 = 16 children + 1 root = 17!
                    count = 1;
                }
                var sp = await NextStepFlowAsync(cell, pool, runId, cur.ElsaInstanceId, cur.BookmarkToken, prep,
                    new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Targets = count });
                var chs = ((InternalCellDecision.SpawnSubWorkflows)sp.Decision).Body.Children;
                var results = new List<InternalChildResult>();
                foreach (var ch in chs)
                {
                    await NextStepFlowAsync(cell, pool, runId, ch.ElsaInstanceId, ch.BookmarkToken, "leaf_work");
                    results.Add(new InternalChildResult { ElsaInstanceId = ch.ElsaInstanceId, Outcome = ChildOutcome.Completed });
                    lastChildId = ch.ElsaInstanceId;
                    lastChildBm = ch.BookmarkToken;
                }
                cur = await NextStepFlowAsync(cell, pool, runId, sp.ElsaInstanceId, sp.BookmarkToken, fan,
                    new StepReceipt
                    {
                        Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer,
                        Items = chs.Select(c => new StepReceiptItem { Id = c.Target, Status = CatalogTargets.Succeeded }).ToList(),
                    },
                    results);
            }
            if (finishRoot)
                await NextStepFlowAsync(cell, pool, runId, cur.ElsaInstanceId, cur.BookmarkToken, "park_here");
            return (cur.ElsaInstanceId, runId, cur.BookmarkToken, lastChildId, lastChildBm, (string?)null, (string?)null);
        });
    }

    private static async Task<TreeTemplate> CaptureOneAsync(
        TestCell cell, CellPool pool, string key,
        Func<Task<(string RootId, string RunId, string RootBm, string? ChildId, string? ChildBm, string? GcId, string? GcBm)>> build)
    {
        using (var clearScope = cell.Services.CreateScope())
        {
            await clearScope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().DeleteAsync(new WorkflowInstanceFilter());
            await clearScope.ServiceProvider.GetRequiredService<IBookmarkStore>().DeleteAsync(new BookmarkFilter());
        }

        var ids = await build();

        using var scope = cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
        var serializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();

        var rows = (await store.FindManyAsync(new WorkflowInstanceFilter()))
            .OrderBy(i => i.Id, StringComparer.Ordinal)
            .Select(i => new FixtureRow(
                i.Id, i.DefinitionId, i.DefinitionVersionId, i.Version,
                i.ParentWorkflowInstanceId, i.CorrelationId, i.Name,
                i.Status, i.SubStatus, i.CreatedAt, i.UpdatedAt, i.FinishedAt,
                serializer.Serialize(i.WorkflowState)))
            .ToList();

        var bms = (await bmStore.FindManyAsync(new BookmarkFilter()))
            .OrderBy(b => b.Id, StringComparer.Ordinal)
            .Select(b => new FixtureBookmark(
                b.Id, b.ActivityTypeName, b.Hash, b.WorkflowInstanceId,
                b.ActivityInstanceId, b.CorrelationId,
                b.Payload is null ? null : JsonSerializer.Serialize(b.Payload),
                b.Metadata is null ? null : JsonSerializer.Serialize(b.Metadata),
                b.CreatedAt))
            .ToList();

        return new TreeTemplate(key, pool, rows, bms, ids.RootId, ids.RunId, ids.RootBm, ids.ChildId, ids.ChildBm, ids.GcId, ids.GcBm);
    }

    private static async Task<InternalCellDirectiveResponse> StartFlowAsync(TestCell cell, CellPool pool, string flowId, string runId)
    {
        var req = StartRequest(flowId, pool);
        var res = await cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = req.Caller, WorkflowId = flowId, Issue = req.Issue,
            ProtocolVersion = req.ProtocolVersion, Capabilities = AllComparisonCaps(pool), RunContext = req.RunContext,
        }, default));
        if (!res.Ok) throw new InvalidOperationException($"Start {flowId} ({pool}) failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private static async Task<InternalCellDirectiveResponse> NextStepFlowAsync(
        TestCell cell, CellPool pool, string runId, string instanceId, string bm, string stageId,
        StepReceipt? receipt = null, List<InternalChildResult>? children = null)
    {
        var res = await cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller(pool), ElsaInstanceId = instanceId, BookmarkToken = bm,
            StepSeq = 1, StageId = stageId, Receipt = receipt ?? DoneReceipt(), Children = children,
            Capabilities = AllComparisonCaps(pool),
        }, default));
        if (!res.Ok) throw new InvalidOperationException($"NextStep {stageId} ({pool}) failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    // ── Cloning & mutating templates into deterministic fixtures ──

    private sealed class ClonedTree
    {
        public List<FixtureRow> Instances { get; } = new();
        public List<FixtureBookmark> Bookmarks { get; } = new();
        public string RootId { get; set; } = string.Empty;
        public string RunId { get; set; } = string.Empty;
        public string RootBm { get; set; } = string.Empty;
        public string? ChildId { get; set; }
        public string? ChildBm { get; set; }
        public string? GrandchildId { get; set; }
        public string? GrandchildBm { get; set; }
    }

    private static ClonedTree CloneTemplate(TreeTemplate tmpl, string idPrefix, string newRunId)
    {
        var idMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var idx = 0;
        idMap[tmpl.RootId] = $"{idPrefix}-r";
        if (tmpl.ChildId is not null && !idMap.ContainsKey(tmpl.ChildId))
            idMap[tmpl.ChildId] = $"{idPrefix}-c";
        if (tmpl.GrandchildId is not null && !idMap.ContainsKey(tmpl.GrandchildId))
            idMap[tmpl.GrandchildId] = $"{idPrefix}-g";
        foreach (var row in tmpl.Instances)
        {
            if (!idMap.ContainsKey(row.Id))
                idMap[row.Id] = $"{idPrefix}-n{idx++:D2}";
        }

        string ReplaceAll(string s)
        {
            var cur = s.Replace(tmpl.RunId, newRunId, StringComparison.Ordinal);
            foreach (var (oldId, newId) in idMap)
                cur = cur.Replace(oldId, newId, StringComparison.Ordinal);
            return cur;
        }

        var bmMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var bmIdx = 0;
        foreach (var bm in tmpl.Bookmarks)
            bmMap[bm.Id] = $"{idPrefix}-bm{bmIdx++:D2}";
        if (!bmMap.ContainsKey(tmpl.RootBookmarkToken))
            bmMap[tmpl.RootBookmarkToken] = $"{idPrefix}-bmr";
        if (tmpl.ChildBookmarkToken is not null && !bmMap.ContainsKey(tmpl.ChildBookmarkToken))
            bmMap[tmpl.ChildBookmarkToken] = $"{idPrefix}-bmc";
        if (tmpl.GrandchildBookmarkToken is not null && !bmMap.ContainsKey(tmpl.GrandchildBookmarkToken))
            bmMap[tmpl.GrandchildBookmarkToken] = $"{idPrefix}-bmg";

        string ReplaceIdsAndBookmarks(string s)
        {
            var cur = ReplaceAll(s);
            foreach (var (oldBm, newBm) in bmMap)
                cur = cur.Replace(oldBm, newBm, StringComparison.Ordinal);
            return cur;
        }

        var cloned = new ClonedTree
        {
            RootId = idMap[tmpl.RootId],
            RunId = newRunId,
            RootBm = bmMap[tmpl.RootBookmarkToken],
            ChildId = tmpl.ChildId is null ? null : idMap[tmpl.ChildId],
            ChildBm = tmpl.ChildBookmarkToken is null ? null : bmMap[tmpl.ChildBookmarkToken],
            GrandchildId = tmpl.GrandchildId is null ? null : idMap[tmpl.GrandchildId],
            GrandchildBm = tmpl.GrandchildBookmarkToken is null ? null : bmMap[tmpl.GrandchildBookmarkToken],
        };

        foreach (var row in tmpl.Instances)
        {
            cloned.Instances.Add(row with
            {
                Id = idMap[row.Id],
                ParentWorkflowInstanceId = row.ParentWorkflowInstanceId is null ? null : idMap[row.ParentWorkflowInstanceId],
                CorrelationId = row.CorrelationId is null ? null : ReplaceAll(row.CorrelationId),
                WorkflowStateJson = ReplaceIdsAndBookmarks(row.WorkflowStateJson),
            });
        }

        foreach (var bm in tmpl.Bookmarks)
        {
            cloned.Bookmarks.Add(bm with
            {
                Id = bmMap[bm.Id],
                WorkflowInstanceId = idMap[bm.WorkflowInstanceId],
                CorrelationId = bm.CorrelationId is null ? null : ReplaceAll(bm.CorrelationId),
                PayloadJson = bm.PayloadJson is null ? null : ReplaceIdsAndBookmarks(bm.PayloadJson),
                MetadataJson = bm.MetadataJson is null ? null : ReplaceIdsAndBookmarks(bm.MetadataJson),
            });
        }

        return cloned;
    }

    private static FixtureRow MutateRow(
        FixtureRow row,
        DateTimeOffset? createdAt = null,
        DateTimeOffset? updatedAt = null,
        DateTimeOffset? finishedAt = null,
        WorkflowStatus? status = null,
        WorkflowSubStatus? subStatus = null,
        Action<Dictionary<string, JsonElement>>? mutateProps = null,
        bool clearBookmarks = false)
    {
        var json = row.WorkflowStateJson;
        if (mutateProps is not null || status is not null || subStatus is not null || clearBookmarks)
        {
            using var doc = JsonDocument.Parse(json);
            var rootObj = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(json)!;
            if (status is not null)
                rootObj["status"] = JsonSerializer.SerializeToElement((int)status.Value);
            if (subStatus is not null)
                rootObj["subStatus"] = JsonSerializer.SerializeToElement((int)subStatus.Value);
            if (clearBookmarks)
                rootObj["bookmarks"] = JsonSerializer.SerializeToElement(Array.Empty<object>());
            if (mutateProps is not null)
            {
                var props = rootObj.TryGetValue("properties", out var pEl)
                    ? JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(pEl.GetRawText())!
                    : new Dictionary<string, JsonElement>(StringComparer.Ordinal);
                mutateProps(props);
                rootObj["properties"] = JsonSerializer.SerializeToElement(props);
            }
            json = JsonSerializer.Serialize(rootObj);
        }

        return row with
        {
            CreatedAt = createdAt ?? row.CreatedAt,
            UpdatedAt = updatedAt ?? row.UpdatedAt,
            FinishedAt = finishedAt ?? row.FinishedAt,
            Status = status ?? row.Status,
            SubStatus = subStatus ?? row.SubStatus,
            WorkflowStateJson = json,
        };
    }

    private static void SetProp(Dictionary<string, JsonElement> props, string key, string value)
        => props[key] = JsonSerializer.SerializeToElement(value);

    private static void MutateDirective(Dictionary<string, JsonElement> props, Func<DesktopStepDirective, DesktopStepDirective> update)
    {
        if (!props.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)) return;
        var dir = DesktopStepMailbox.Read(raw);
        if (dir is null) return;
        SetProp(props, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(update(dir)));
    }

    private static void AgeTree(ClonedTree tree, DateTimeOffset createdAt, DateTimeOffset updatedAt, DateTimeOffset? finishedAt = null)
    {
        for (var i = 0; i < tree.Instances.Count; i++)
            tree.Instances[i] = MutateRow(tree.Instances[i], createdAt: createdAt, updatedAt: updatedAt, finishedAt: finishedAt);
    }

    private static void AgeInstance(ClonedTree tree, string id, DateTimeOffset? createdAt = null, DateTimeOffset? updatedAt = null)
    {
        var idx = tree.Instances.FindIndex(r => r.Id == id);
        if (idx >= 0) tree.Instances[idx] = MutateRow(tree.Instances[idx], createdAt: createdAt, updatedAt: updatedAt);
    }

    private static void MutateInstance(ClonedTree tree, string id, Func<FixtureRow, FixtureRow> update)
    {
        var idx = tree.Instances.FindIndex(r => r.Id == id);
        if (idx >= 0) tree.Instances[idx] = update(tree.Instances[idx]);
    }

    private static StateFixture MakeFixture(
        string name,
        ClonedTree tree,
        List<string> operations,
        int? seed = null,
        string pool = "desktop",
        bool isControl = false,
        List<string>? features = null,
        int idleMaxCandidates = 500,
        int idlePageSize = 500,
        int idleMaxScanned = 20_000,
        int retentionMaxPerSweep = 5000,
        int? lockPoolCapacity = null,
        List<string>? heldLocks = null,
        List<string>? unreadableIds = null,
        List<string>? failChildrenParentIds = null,
        List<FixtureClaim>? pendingClaims = null,
        bool includeClientExpiry = false,
        bool includePersonCancel = false,
        string? personCancelTargetId = null,
        bool personCancelByRunIdOnly = false)
    {
        return new StateFixture(
            Name: name,
            Seed: seed,
            Pool: pool,
            IsControl: isControl,
            Features: features ?? new List<string>(),
            Now: BaseNow,
            IdleMaxCandidates: idleMaxCandidates,
            IdlePageSize: idlePageSize,
            IdleMaxScanned: idleMaxScanned,
            RetentionMaxPerSweep: retentionMaxPerSweep,
            LockPoolCapacity: lockPoolCapacity,
            HeldLockInstanceIds: heldLocks ?? new List<string>(),
            UnreadableInstanceIds: unreadableIds ?? new List<string>(),
            FailChildrenOfParentIds: failChildrenParentIds ?? new List<string>(),
            PendingClaims: pendingClaims ?? new List<FixtureClaim>(),
            ClientExpiry: includeClientExpiry ? new ClientExpirySpec(tree.RootId, tree.RunId, tree.RootBm) : null,
            PersonCancel: includePersonCancel
                ? new PersonCancelSpec(personCancelByRunIdOnly ? null : (personCancelTargetId ?? tree.RootId), tree.RunId)
                : null,
            Operations: operations,
            Instances: tree.Instances,
            Bookmarks: tree.Bookmarks);
    }

    private static ClonedTree MergeTrees(params ClonedTree[] trees)
    {
        var merged = new ClonedTree
        {
            RootId = trees[0].RootId,
            RunId = trees[0].RunId,
            RootBm = trees[0].RootBm,
            ChildId = trees[0].ChildId,
            ChildBm = trees[0].ChildBm,
            GrandchildId = trees[0].GrandchildId,
            GrandchildBm = trees[0].GrandchildBm,
        };
        foreach (var t in trees)
        {
            merged.Instances.AddRange(t.Instances);
            merged.Bookmarks.AddRange(t.Bookmarks);
        }
        return merged;
    }

    // ── Hand-picked states covering idle, retention, cancel, recovery, and boundary scenarios ──

    private static List<StateFixture> BuildHandPickedStates(Dictionary<string, TreeTemplate> t)
    {
        var list = new List<StateFixture>();
        var stdOps = new List<string> { "idle_sweep", "retention_sweep", "client_expiry", "startup_recovery" };
        var sweepOps = new List<string> { "idle_sweep", "retention_sweep", "startup_recovery" };
        var cancelOps = new List<string> { "idle_sweep", "retention_sweep", "person_cancel", "startup_recovery" };

        // 1. Control: single over idle + retention
        {
            var c = CloneTemplate(t["desktop:single"], "hp01", "run-hp01");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("control_single_over_limit", c, stdOps, isControl: true, includeClientExpiry: true));
        }

        // 2. Control: 2-level whole idle tree
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp02", "run-hp02");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("control_whole_idle_tree", c, stdOps, isControl: true, includeClientExpiry: true));
        }

        // 3. Control: 3-level all idle
        {
            var c = CloneTemplate(t["desktop:tree3"], "hp03", "run-hp03");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("three_level_all_idle", c, stdOps, isControl: true, includeClientExpiry: true));
        }

        // 4. Control: 17-node finished tree (fits in 24-lock pool)
        {
            var c = CloneTemplate(t["desktop:fan17_fin"], "hp04", "run-hp04");
            AgeTree(c, BaseNow.AddDays(-10), BaseNow.AddDays(-4), BaseNow.AddDays(-4));
            list.Add(MakeFixture("large_finished_tree", c, new List<string> { "retention_sweep" }, isControl: true, lockPoolCapacity: 24));
        }

        // 5. Control: person cancel below finished middle subtask
        {
            var c = CloneTemplate(t["desktop:tree3"], "hp05", "run-hp05");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Finished,
                finishedAt: BaseNow.AddHours(-3), clearBookmarks: true,
                mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "m2" }))));
            list.Add(MakeFixture("person_cancel_below_finished_subtask", c, cancelOps, isControl: true, includePersonCancel: true));
        }

        // 6. Single just under idle limit (23h)
        {
            var c = CloneTemplate(t["desktop:single"], "hp06", "run-hp06");
            AgeTree(c, BaseNow.AddHours(-23), BaseNow.AddHours(-23));
            list.Add(MakeFixture("single_under_limit", c, sweepOps));
        }

        // 7. Exact 24h idle boundary (UpdatedAt == now - 24h -> spared because strict <)
        {
            var c = CloneTemplate(t["desktop:single"], "hp07", "run-hp07");
            AgeTree(c, BaseNow.AddHours(-30), BaseNow.AddHours(-24));
            list.Add(MakeFixture("exact_time_limit_idle_24h", c, sweepOps));
        }

        // 8. Exact 46h retention boundary (UpdatedAt == now - 46h -> spared by retention, closed by idle)
        {
            var c = CloneTemplate(t["desktop:single"], "hp08", "run-hp08");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-BrainCellOptions.DefaultRunRetentionHours));
            list.Add(MakeFixture("exact_time_limit_retention_46h", c, sweepOps));
        }

        // 9. Exact 166h max-age boundary (CreatedAt == now - 166h, recently updated -> spared by retention)
        {
            var c = CloneTemplate(t["desktop:single"], "hp09", "run-hp09");
            AgeTree(c, BaseNow.AddHours(-BrainCellOptions.DefaultRunMaxAgeHours), BaseNow.AddHours(-1));
            list.Add(MakeFixture("exact_time_limit_max_age_166h", c, sweepOps));
        }

        // 10. SaaS pool (idle sweep applies, retention does NOT apply to SaaS)
        {
            var c = CloneTemplate(t["saas:single"], "hp10", "run-hp10");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("saas_pool_idle_and_retention", c, stdOps, pool: "saas", isControl: true, includeClientExpiry: true));
        }

        // 11. Expired human question deadline
        {
            var c = CloneTemplate(t["desktop:single_wait_timed"], "hp11", "run-hp11");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p =>
                MutateDirective(p, d => d with { ExpiresAtMs = BaseNow.AddHours(-5).ToUnixTimeMilliseconds() })));
            list.Add(MakeFixture("expired_question_deadline", c, sweepOps));
        }

        // 12. Active human question without deadline
        {
            var c = CloneTemplate(t["desktop:single_wait_none"], "hp12", "run-hp12");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("active_question_no_deadline", c, sweepOps));
        }

        // 13. Expired PR checks deadline (SentAtMs + 60m < idleBefore)
        {
            var c = CloneTemplate(t["desktop:single_pr_deadline"], "hp13", "run-hp13");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p =>
                MutateDirective(p, d => d with { SentAtMs = BaseNow.AddHours(-55).ToUnixTimeMilliseconds() })));
            list.Add(MakeFixture("expired_pr_checks_deadline", c, stdOps, includeClientExpiry: true));
        }

        // 14. Active PR checks with no deadline
        {
            var c = CloneTemplate(t["desktop:single_pr_none"], "hp14", "run-hp14");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("active_pr_checks_no_deadline", c, stdOps, includeClientExpiry: true));
        }

        // 15. Active PR checks within deadline
        {
            var c = CloneTemplate(t["desktop:single_pr_deadline"], "hp15", "run-hp15");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p =>
                MutateDirective(p, d => d with { SentAtMs = BaseNow.AddMinutes(-10).ToUnixTimeMilliseconds() })));
            list.Add(MakeFixture("active_pr_checks_within_deadline", c, stdOps, includeClientExpiry: true));
        }

        // 16. 3-level with recent leaf
        {
            var c = CloneTemplate(t["desktop:tree3"], "hp16", "run-hp16");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            AgeInstance(c, c.GrandchildId!, updatedAt: BaseNow.AddHours(-1));
            list.Add(MakeFixture("three_level_recent_leaf", c, sweepOps));
        }

        // 17. 3-level with waiting leaf
        {
            var c = CloneTemplate(t["desktop:tree3_wait"], "hp17", "run-hp17");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("three_level_waiting_leaf", c, stdOps, includeClientExpiry: true));
        }

        // 18. 3-level finished middle with live idle leaf
        {
            var c = CloneTemplate(t["desktop:tree3"], "hp18", "run-hp18");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Finished,
                finishedAt: BaseNow.AddHours(-52), clearBookmarks: true,
                mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "m2" }))));
            list.Add(MakeFixture("three_level_finished_middle_live_leaf", c, stdOps, includeClientExpiry: true));
        }

        // 19. More candidates than one pass takes (5 idle, limit 2)
        {
            var trees = Enumerable.Range(0, 5).Select(i =>
            {
                var c = CloneTemplate(t["desktop:single"], $"hp19-{i:D2}", $"run-hp19-{i:D2}");
                AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-55 + i));
                return c;
            }).ToArray();
            list.Add(MakeFixture("more_candidates_than_pass", MergeTrees(trees), sweepOps, isControl: true, idleMaxCandidates: 2));
        }

        // 20. Tree beyond idle scan limit (2 waiting runs ahead of 1 idle run, MaxScanned = 2)
        {
            var w1 = CloneTemplate(t["desktop:single_wait_none"], "hp20-w1", "run-hp20-w1");
            AgeTree(w1, BaseNow.AddHours(-60), BaseNow.AddHours(-55));
            var w2 = CloneTemplate(t["desktop:single_wait_none"], "hp20-w2", "run-hp20-w2");
            AgeTree(w2, BaseNow.AddHours(-60), BaseNow.AddHours(-54));
            var idle = CloneTemplate(t["desktop:single"], "hp20-id", "run-hp20-id");
            AgeTree(idle, BaseNow.AddHours(-60), BaseNow.AddHours(-50));
            list.Add(MakeFixture("tree_beyond_scan_limit", MergeTrees(w1, w2, idle), sweepOps, idlePageSize: 2, idleMaxScanned: 2));
        }

        // 21. Equal timestamps (3 idle roots with identical UpdatedAt, limit 2)
        {
            var trees = Enumerable.Range(0, 3).Select(i =>
            {
                var c = CloneTemplate(t["desktop:single"], $"hp21-{i:D2}", $"run-hp21-{i:D2}");
                AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-50));
                return c;
            }).ToArray();
            list.Add(MakeFixture("equal_timestamps", MergeTrees(trees), sweepOps, isControl: true, idleMaxCandidates: 2));
        }

        // 22. Unreadable row mid-page (idle sweep stops and closes nothing)
        {
            var a = CloneTemplate(t["desktop:single"], "hp22-a", "run-hp22-a");
            var b = CloneTemplate(t["desktop:single"], "hp22-b", "run-hp22-b");
            var d = CloneTemplate(t["desktop:single"], "hp22-d", "run-hp22-d");
            AgeTree(a, BaseNow.AddHours(-60), BaseNow.AddHours(-55));
            AgeTree(b, BaseNow.AddHours(-60), BaseNow.AddHours(-54));
            AgeTree(d, BaseNow.AddHours(-60), BaseNow.AddHours(-53));
            list.Add(MakeFixture("unreadable_row_mid_page", MergeTrees(a, b, d), sweepOps, unreadableIds: new List<string> { b.RootId }));
        }

        // 23. Truncated step JSON after forge.pr.checks.wait
        {
            var c = CloneTemplate(t["desktop:single"], "hp23", "run-hp23");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p =>
                MutateDirective(p, d => d with { StepJson = "{\"action\":\"forge.pr.checks.wait\",\"params\":{" })));
            list.Add(MakeFixture("unreadable_step_truncated_json", c, stdOps, includeClientExpiry: true));
        }

        // 24. Unreadable step JSON "{" (brace only before identifying text)
        {
            var c = CloneTemplate(t["desktop:single"], "hp24", "run-hp24");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p =>
                MutateDirective(p, d => d with { StepJson = "{" })));
            list.Add(MakeFixture("unreadable_step_brace_only", c, stdOps, includeClientExpiry: true));
        }

        // 25. Corrupt outer directive JSON
        {
            var c = CloneTemplate(t["desktop:single"], "hp25", "run-hp25");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, "{broken-directive")));
            list.Add(MakeFixture("unreadable_directive_json", c, stdOps, includeClientExpiry: true));
        }

        // 26. Unknown owner: root missing seat
        {
            var c = CloneTemplate(t["desktop:single"], "hp26", "run-hp26");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => p.Remove(ElsaBrainCellBridgeService.PropSeat)));
            list.Add(MakeFixture("unknown_owner_root_missing_seat", c, sweepOps));
        }

        // 27. Unknown owner: root missing tenant
        {
            var c = CloneTemplate(t["desktop:single"], "hp27", "run-hp27");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => p.Remove(ElsaBrainCellBridgeService.PropTenant)));
            list.Add(MakeFixture("unknown_owner_root_missing_tenant", c, sweepOps));
        }

        // 28. Unknown owner: child with foreign seat
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp28", "run-hp28");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, mutateProps: p => SetProp(p, ElsaBrainCellBridgeService.PropSeat, "seat-foreign")));
            list.Add(MakeFixture("unknown_owner_child_foreign_seat", c, stdOps, includeClientExpiry: true));
        }

        // 29. Unknown owner: child in different pool ("saas" under desktop root)
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp29", "run-hp29");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, mutateProps: p => SetProp(p, ElsaBrainCellBridgeService.PropPool, "saas")));
            list.Add(MakeFixture("unknown_owner_child_different_pool", c, stdOps, includeClientExpiry: true));
        }

        // 30. Engine 28 boundary (declared difference: 7b9904a13 is Engine 27)
        {
            var c = CloneTemplate(t["desktop:single"], "hp30", "run-hp30");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, ElsaBrainCellBridgeService.PropRequiresEngine, "28")));
            list.Add(MakeFixture("engine_28_boundary", c, stdOps, includeClientExpiry: true));
        }

        // 31. Pending accepted input on root over limit -> finishes input and leaves open
        {
            var c = CloneTemplate(t["desktop:single"], "hp31", "run-hp31");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("pending_input_root_over_limit", c, stdOps, includeClientExpiry: true,
                pendingClaims: new List<FixtureClaim> { new(c.RootId, c.RootBm, PendingReceiptInputJson(BaseNow.AddHours(-1))) }));
        }

        // 32. Pending accepted input on child over limit -> finishes input and leaves open
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp32", "run-hp32");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("pending_input_child_over_limit", c, stdOps, includeClientExpiry: true,
                pendingClaims: new List<FixtureClaim> { new(c.ChildId!, c.ChildBm!, PendingReceiptInputJson(BaseNow.AddHours(-1))) }));
        }

        // 33. Pending accepted input on grandchild over limit -> finishes input and leaves open
        {
            var c = CloneTemplate(t["desktop:tree3"], "hp33", "run-hp33");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("pending_input_grandchild_over_limit", c, stdOps, includeClientExpiry: true,
                pendingClaims: new List<FixtureClaim> { new(c.GrandchildId!, c.GrandchildBm!, PendingReceiptInputJson(BaseNow.AddHours(-1))) }));
        }

        // 34. Pending accepted final receipt on child + person cancel on root
        {
            var c = CloneTemplate(t["desktop:tree2_one"], "hp34", "run-hp34");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            list.Add(MakeFixture("pending_final_receipt_child_person_cancel", c, new List<string> { "person_cancel" },
                includePersonCancel: true,
                pendingClaims: new List<FixtureClaim> { new(c.ChildId!, c.ChildBm!, PendingReceiptInputJson(BaseNow.AddMinutes(-5)), FinalSubtaskReceipt: true) }));
        }

        // 35. Pending accepted final receipt on child + stored cancel marker on root (recovery)
        {
            var c = CloneTemplate(t["desktop:tree2_one"], "hp35", "run-hp35");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "cancelled")));
            list.Add(MakeFixture("pending_final_receipt_child_cancel_recovery", c, sweepOps,
                pendingClaims: new List<FixtureClaim> { new(c.ChildId!, c.ChildBm!, PendingReceiptInputJson(BaseNow.AddMinutes(-5)), FinalSubtaskReceipt: true) }));
        }

        // 36. Lock held elsewhere on root (idle_sweep + retention_sweep)
        {
            var c = CloneTemplate(t["desktop:single"], "hp36", "run-hp36");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("lock_held_elsewhere_root", c, sweepOps, heldLocks: new List<string> { c.RootId }));
        }

        // 37. Lock held elsewhere on child (idle_sweep + retention_sweep)
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp37", "run-hp37");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("lock_held_elsewhere_child", c, sweepOps, heldLocks: new List<string> { c.ChildId! }));
        }

        // 38. 25-node finished tree on a 24-lock pool
        {
            var c = CloneTemplate(t["desktop:fan25_fin"], "hp38", "run-hp38");
            AgeTree(c, BaseNow.AddDays(-10), BaseNow.AddDays(-4), BaseNow.AddDays(-4));
            list.Add(MakeFixture("finished_tree_25_exceeds_lock_pool_24", c, new List<string> { "retention_sweep" }, lockPoolCapacity: 24));
        }

        // 39. 18-node finished tree with one held leaf lock
        {
            var c = CloneTemplate(t["desktop:fan18_fin"], "hp39", "run-hp39");
            AgeTree(c, BaseNow.AddDays(-10), BaseNow.AddDays(-4), BaseNow.AddDays(-4));
            list.Add(MakeFixture("finished_tree_18_with_busy_leaf_retention", c, new List<string> { "retention_sweep" },
                heldLocks: new List<string> { c.ChildId! }));
        }

        // 40. 18-node running tree aged 60d
        {
            var c = CloneTemplate(t["desktop:fan18_active"], "hp40", "run-hp40");
            AgeTree(c, BaseNow.AddDays(-60), BaseNow.AddDays(-60));
            list.Add(MakeFixture("active_large_tree_18_retention", c, new List<string> { "retention_sweep" }));
        }

        // 41. Running root with PropCancelRequested = "run_expired" (recent -> unknown, spared)
        {
            var c = CloneTemplate(t["desktop:single"], "hp41", "run-hp41");
            AgeTree(c, BaseNow.AddHours(-2), BaseNow.AddHours(-1));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "run_expired")));
            list.Add(MakeFixture("crash_mid_expiry_running_root_cancel_prop_run_expired", c, sweepOps));
        }

        // 42. Running root with PropEndingReason = "run_expired" + waiting grandchild (spared)
        {
            var c = CloneTemplate(t["desktop:tree3_wait"], "hp42", "run-hp42");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropEndingReasonName, "run_expired")));
            list.Add(MakeFixture("crash_mid_expiry_running_root_ending_reason_waiting_grandchild", c, sweepOps));
        }

        // 43. Running root with unknown marker value (spared)
        {
            var c = CloneTemplate(t["desktop:single"], "hp43", "run-hp43");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "bogus_unknown")));
            list.Add(MakeFixture("crash_mid_expiry_running_root_unknown_marker", c, stdOps, includeClientExpiry: true));
        }

        // 44. Running child with standalone PropCancelRequested = "parent_cancelled" under unmarked root (spared)
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp44", "run-hp44");
            AgeTree(c, BaseNow.AddHours(-2), BaseNow.AddHours(-1));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "parent_cancelled")));
            list.Add(MakeFixture("standalone_parent_cancelled_without_cancelled_ancestor", c, sweepOps));
        }

        // 45. Already Finished/Cancelled root with known PropEndingReason = "run_expired" (missing end record only)
        {
            var c = CloneTemplate(t["desktop:single"], "hp45", "run-hp45");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Cancelled,
                finishedAt: BaseNow.AddHours(-52), clearBookmarks: true,
                mutateProps: p => SetProp(p, PropEndingReasonName, "run_expired")));
            list.Add(MakeFixture("crash_mid_expiry_finished_root_missing_end_record", c, sweepOps));
        }

        // 46. Interrupted person cancel below finished middle subtask
        {
            var c = CloneTemplate(t["desktop:tree3"], "hp46", "run-hp46");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "cancelled")));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Finished,
                finishedAt: BaseNow.AddHours(-3), clearBookmarks: true,
                mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "m2" }))));
            list.Add(MakeFixture("crash_mid_cancel_below_finished_subtask", c, sweepOps));
        }

        // 47. 501 idle roots with cancelled #1 (IdleMaxCandidates = 500 -> #501 stays open!)
        {
            // Use 501 roots on a single pass with IdleMaxCandidates = 500, IdlePageSize = 500, IdleMaxScanned = 20000
            var trees = new ClonedTree[501];
            for (var i = 0; i < 501; i++)
            {
                var c = CloneTemplate(t["desktop:single"], $"hp47-{i:D4}", $"run-hp47-{i:D4}");
                AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-50).AddSeconds(i));
                if (i == 0)
                    MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "cancelled")));
                trees[i] = c;
            }
            list.Add(MakeFixture("full_queue_501_candidates_with_cancelled_first", MergeTrees(trees),
                new List<string> { "idle_sweep", "startup_recovery" }, idleMaxCandidates: 500, idlePageSize: 500, idleMaxScanned: 20_000));
        }

        // 48. Finished root with running child, cancel by run_id
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp48", "run-hp48");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Finished,
                finishedAt: BaseNow.AddHours(-3), clearBookmarks: true,
                mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "r2" }))));
            list.Add(MakeFixture("finished_root_with_live_subtask_person_cancel", c, new List<string> { "person_cancel" }, includePersonCancel: true));
        }

        // 49. Unreadable middle subtask, cancel
        {
            var c = CloneTemplate(t["desktop:tree3"], "hp49", "run-hp49");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            list.Add(MakeFixture("unreadable_middle_person_cancel", c, new List<string> { "person_cancel" },
                includePersonCancel: true, unreadableIds: new List<string> { c.ChildId! }));
        }

        // 50. Storage error while reading descendants of a 52h-old child (two levels)
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp50", "run-hp50");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            list.Add(MakeFixture("storage_error_reading_child_descendants_two_levels_52h", c, stdOps,
                includeClientExpiry: true, failChildrenParentIds: new List<string> { c.ChildId! }));
        }

        // 51. Four eligible roots with pass quota two, one with step JSON "{"
        {
            var trees = Enumerable.Range(0, 4).Select(i =>
            {
                var c = CloneTemplate(t["desktop:single"], $"hp51-{i:D2}", $"run-hp51-{i:D2}");
                AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-55 + i));
                if (i == 1)
                    MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p =>
                        MutateDirective(p, d => d with { StepJson = "{" })));
                return c;
            }).ToArray();
            list.Add(MakeFixture("four_eligible_roots_quota_two_one_brace_step", MergeTrees(trees), sweepOps,
                idleMaxCandidates: 2));
        }

        // 52. Retention pass quota one: first tree has child needing engine 29 with held lock, eligible root follows
        {
            var t1 = CloneTemplate(t["desktop:tree2"], "hp52-a", "run-hp52-a");
            AgeTree(t1, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(t1, t1.ChildId!, r => MutateRow(r, mutateProps: p => SetProp(p, ElsaBrainCellBridgeService.PropRequiresEngine, "29")));
            var t2 = CloneTemplate(t["desktop:single"], "hp52-b", "run-hp52-b");
            AgeTree(t2, BaseNow.AddHours(-60), BaseNow.AddHours(-50));
            list.Add(MakeFixture("retention_one_slot_engine29_locked_child_then_healthy_root", MergeTrees(t1, t2),
                new List<string> { "retention_sweep" }, retentionMaxPerSweep: 1, heldLocks: new List<string> { t1.ChildId! }));
        }

        // 53. Ancestor ended as client_unsupported with a young marked child
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp53", "run-hp53");
            AgeTree(c, BaseNow.AddHours(-3), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Cancelled,
                finishedAt: BaseNow.AddHours(-2), clearBookmarks: true,
                mutateProps: p =>
                {
                    SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective
                    {
                        Kind = DesktopDirectiveKinds.Halt,
                        StageId = "r1",
                        ReasonCode = "cancelled",
                        Message = "The client can no longer run this flow.",
                    }));
                    var ev = new DesktopRunEvent
                    {
                        Seq = 1, AtMs = BaseNow.AddHours(-2).ToUnixTimeMilliseconds(),
                        Kind = DesktopRunEventKinds.Cancelled, StageId = "r1", ReasonCode = "client_unsupported",
                    };
                    SetProp(p, DesktopStepMailbox.EventsProperty, JsonSerializer.Serialize(new[] { ev }, DesktopStepMailbox.Json));
                }));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "parent_cancelled")));
            list.Add(MakeFixture("ancestor_ended_client_unsupported_with_young_marked_child", c, cancelOps, includePersonCancel: true));
        }

        // 54. Root and child with missing seat and a young cancel marker
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp54", "run-hp54");
            AgeTree(c, BaseNow.AddHours(-3), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p =>
            {
                p.Remove(ElsaBrainCellBridgeService.PropSeat);
                SetProp(p, PropCancelRequestedName, "cancelled");
            }));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, mutateProps: p =>
            {
                p.Remove(ElsaBrainCellBridgeService.PropSeat);
                SetProp(p, PropCancelRequestedName, "parent_cancelled");
            }));
            list.Add(MakeFixture("missing_seat_root_and_child_with_young_cancel_mark", c, cancelOps, includePersonCancel: true));
        }

        // 55. Child with another RunId and a young cancel marker
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp55", "run-hp55");
            AgeTree(c, BaseNow.AddHours(-3), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "cancelled")));
            MutateInstance(c, c.ChildId!, r => MutateRow(r, mutateProps: p =>
            {
                SetProp(p, ElsaBrainCellBridgeService.PropRunId, "run-other-hp55");
                SetProp(p, PropCancelRequestedName, "parent_cancelled");
            }));
            list.Add(MakeFixture("child_with_other_run_id_and_young_cancel_mark", c, cancelOps, includePersonCancel: true));
        }

        // 56. Accepted final child receipt, cancel addressed to the child
        {
            var c = CloneTemplate(t["desktop:tree2_one"], "hp56", "run-hp56");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            list.Add(MakeFixture("accepted_final_child_receipt_cancel_child", c, new List<string> { "person_cancel" },
                includePersonCancel: true, personCancelTargetId: c.ChildId!,
                pendingClaims: new List<FixtureClaim> { new(c.ChildId!, c.ChildBm!, PendingReceiptInputJson(BaseNow.AddMinutes(-5)), FinalSubtaskReceipt: true) }));
        }

        // 57. Accepted final child receipt, cancel addressed to the parent
        {
            var c = CloneTemplate(t["desktop:tree2_one"], "hp57", "run-hp57");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            list.Add(MakeFixture("accepted_final_child_receipt_cancel_parent", c, new List<string> { "person_cancel" },
                includePersonCancel: true, personCancelTargetId: c.RootId,
                pendingClaims: new List<FixtureClaim> { new(c.ChildId!, c.ChildBm!, PendingReceiptInputJson(BaseNow.AddMinutes(-5)), FinalSubtaskReceipt: true) }));
        }

        // 58. Just over default 46h retention limit (46h + 1m)
        {
            var c = CloneTemplate(t["desktop:single"], "hp58", "run-hp58");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-BrainCellOptions.DefaultRunRetentionHours).AddMinutes(-1));
            list.Add(MakeFixture("just_over_retention_46h", c, sweepOps));
        }

        // 59. Just over default 166h max-age limit (166h + 1m, recently updated)
        {
            var c = CloneTemplate(t["desktop:single"], "hp59", "run-hp59");
            AgeTree(c, BaseNow.AddHours(-BrainCellOptions.DefaultRunMaxAgeHours).AddMinutes(-1), BaseNow.AddHours(-1));
            list.Add(MakeFixture("just_over_max_age_166h", c, sweepOps));
        }

        // 60. Finished root + running subtask: cancel by run_id
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp60", "run-hp60");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Finished,
                finishedAt: BaseNow.AddHours(-3), clearBookmarks: true,
                mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "r2" }))));
            list.Add(MakeFixture("finished_root_live_subtask_cancel_by_run_id", c, new List<string> { "person_cancel" },
                includePersonCancel: true, personCancelByRunIdOnly: true));
        }

        // 61. Finished root + running subtask: cancel by root token
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp61", "run-hp61");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Finished,
                finishedAt: BaseNow.AddHours(-3), clearBookmarks: true,
                mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "r2" }))));
            list.Add(MakeFixture("finished_root_live_subtask_cancel_by_root_token", c, new List<string> { "person_cancel" },
                includePersonCancel: true, personCancelTargetId: c.RootId));
        }

        // 62. Finished root + running subtask: cancel by subtask token
        {
            var c = CloneTemplate(t["desktop:tree2"], "hp62", "run-hp62");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            MutateInstance(c, c.RootId, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Finished,
                finishedAt: BaseNow.AddHours(-3), clearBookmarks: true,
                mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "r2" }))));
            list.Add(MakeFixture("finished_root_live_subtask_cancel_by_subtask_token", c, new List<string> { "person_cancel" },
                includePersonCancel: true, personCancelTargetId: c.ChildId!));
        }

        // 63. Engine 29 boundary
        {
            var c = CloneTemplate(t["desktop:single"], "hp63", "run-hp63");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, ElsaBrainCellBridgeService.PropRequiresEngine, "29")));
            list.Add(MakeFixture("engine_29_boundary", c, stdOps, includeClientExpiry: true));
        }

        // 64. Engine 30 boundary
        {
            var c = CloneTemplate(t["desktop:single"], "hp64", "run-hp64");
            AgeTree(c, BaseNow.AddHours(-60), BaseNow.AddHours(-52));
            MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, ElsaBrainCellBridgeService.PropRequiresEngine, "30")));
            list.Add(MakeFixture("engine_30_boundary", c, stdOps, includeClientExpiry: true));
        }

        // 65. Cancel with a pending action receipt.
        {
            var c = CloneTemplate(t["desktop:single_push"], "hp65", "run-hp65");
            AgeTree(c, BaseNow.AddHours(-4), BaseNow.AddHours(-2));
            list.Add(MakeFixture("cancel_with_accepted_unfinished_action_report", c, new List<string> { "person_cancel" },
                isControl: true, includePersonCancel: true, personCancelByRunIdOnly: true,
                pendingClaims: new List<FixtureClaim> { new(c.RootId, c.RootBm, PendingActionReceiptInputJson(BaseNow.AddMinutes(-5))) }));
        }

        return list;
    }

    // ── Deterministic seeded random state generator (550 states covering all features & important pairs) ──

    private static List<StateFixture> BuildRandomStates(Dictionary<string, TreeTemplate> t, int count)
    {
        var states = new List<StateFixture>(count);
        for (var seed = 1; seed <= count; seed++)
            states.Add(BuildOneRandomState(t, seed));
        return states;
    }

    private static StateFixture BuildOneRandomState(Dictionary<string, TreeTemplate> t, int seed)
    {
        var rng = new Random(seed * 7919 + 17);
        var features = new HashSet<string>(StringComparer.Ordinal);
        var heldLocks = new List<string>();
        var unreadableIds = new List<string>();
        var pendingClaims = new List<FixtureClaim>();
        int? lockCap = null;
        var idleMaxCandidates = 500;
        var idlePageSize = 500;
        var idleMaxScanned = 20_000;

        // Pick pool (~15% SaaS, ~85% Desktop)
        var isSaas = rng.Next(100) < 15;
        var poolStr = isSaas ? "saas" : "desktop";
        var pfx = isSaas ? "saas:" : "desktop:";
        features.Add(isSaas ? "pool_saas" : "pool_desktop");

        // Decide archetype to guarantee rich coverage of single features AND multi-feature pairs.
        // Every seed is still fully randomized across ages, owners, corruptions, claims, markers, locks, and queues.
        var roll = rng.Next(100);
        ClonedTree tree;
        var ops = new List<string> { "idle_sweep", "retention_sweep", "startup_recovery" };
        var includeClientExpiry = false;
        var includePersonCancel = false;

        if (!isSaas && roll < 8)
        {
            // Large finished tree (18-node with busy leaf or 25-node on 24-lock pool).
            var use25 = rng.Next(2) == 0;
            tree = CloneTemplate(t[use25 ? "desktop:fan25_fin" : "desktop:fan18_fin"], $"rnd{seed:D4}", $"run-rnd{seed:D4}");
            var ageDays = rng.Next(3, 15);
            AgeTree(tree, BaseNow.AddDays(-(ageDays + 5)), BaseNow.AddDays(-ageDays), BaseNow.AddDays(-ageDays));
            features.Add("depth_2");
            features.Add("age_over_retention");
            features.Add("large_finished_tree_over_group_or_pool");
            if (use25)
            {
                lockCap = 24;
                features.Add("pair_large_finished_tree_with_busy_leaf_or_small_pool");
            }
            else
            {
                heldLocks.Add(tree.ChildId!);
                features.Add("lock_held_elsewhere");
                features.Add("pair_large_finished_tree_with_busy_leaf_or_small_pool");
            }
            ops = new List<string> { "retention_sweep" };
        }
        else if (roll < 20)
        {
            // Queue exceeding pass limit (4..6 roots, IdleMaxCandidates = 2 or 3)
            // Paired with cancelled first root, equal timestamps, or unreadable row.
            var queueSize = rng.Next(4, 7);
            idleMaxCandidates = rng.Next(2, 4);
            var equalTs = rng.Next(3) == 0;
            var cancelledFirst = rng.Next(2) == 0;
            var trees = new ClonedTree[queueSize];
            for (var i = 0; i < queueSize; i++)
            {
                var c = CloneTemplate(t[pfx + "single"], $"rnd{seed:D4}-q{i}", $"run-rnd{seed:D4}-q{i}");
                var ts = equalTs ? BaseNow.AddHours(-50) : BaseNow.AddHours(-55).AddMinutes(i * 10);
                AgeTree(c, BaseNow.AddHours(-70), ts);
                if (i == 0 && cancelledFirst)
                {
                    MutateInstance(c, c.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "cancelled")));
                    features.Add("interrupted_person_cancel");
                    features.Add("pair_full_queue_with_cancelled_first");
                }
                trees[i] = c;
            }
            tree = MergeTrees(trees);
            features.Add("depth_1");
            features.Add("age_over_retention");
            features.Add("queue_exceeds_pass_limit");
            if (equalTs) features.Add("pair_equal_timestamps_with_full_queue");
            if (!cancelledFirst && rng.Next(2) == 0)
            {
                unreadableIds.Add(trees[1].RootId);
                features.Add("unreadable_store_row");
            }
            if (rng.Next(4) == 0)
            {
                idlePageSize = 2;
                idleMaxScanned = 2;
            }
            ops = new List<string> { "idle_sweep", "startup_recovery" };
        }
        else
        {
            // Pick depth 1, 2, or 3 with varied waits/structures
            var depthRoll = rng.Next(100);
            string tmplKey;
            if (depthRoll < 32)
            {
                features.Add("depth_1");
                var kind = rng.Next(5);
                tmplKey = kind switch
                {
                    0 => "single",
                    1 => "single_wait_none",
                    2 => "single_wait_timed",
                    3 => "single_pr_none",
                    _ => "single_pr_deadline",
                };
            }
            else if (depthRoll < 66)
            {
                features.Add("depth_2");
                var kind = rng.Next(4);
                tmplKey = kind switch
                {
                    0 => "tree2",
                    1 => "tree2_one",
                    2 => "tree2_wait",
                    _ => "tree2_pr",
                };
            }
            else
            {
                features.Add("depth_3");
                var kind = rng.Next(3);
                tmplKey = kind switch
                {
                    0 => "tree3",
                    1 => "tree3_one",
                    _ => "tree3_wait",
                };
            }

            tree = CloneTemplate(t[pfx + tmplKey], $"rnd{seed:D4}", $"run-rnd{seed:D4}");

            // Track wait features & set deadlines
            if (tmplKey is "single_wait_none" or "tree2_wait" or "tree3_wait")
                features.Add("wait_human_no_deadline");
            if (tmplKey == "single_wait_timed")
            {
                var expired = rng.Next(2) == 0;
                MutateInstance(tree, tree.RootId, r => MutateRow(r, mutateProps: p =>
                    MutateDirective(p, d => d with { ExpiresAtMs = (expired ? BaseNow.AddHours(-5) : BaseNow.AddHours(5)).ToUnixTimeMilliseconds() })));
                if (expired) features.Add("wait_human_expired_deadline");
            }
            if (tmplKey is "single_pr_none" or "tree2_pr")
                features.Add("wait_pr_checks_no_deadline");
            if (tmplKey == "single_pr_deadline")
            {
                var expired = rng.Next(3) != 0;
                MutateInstance(tree, tree.RootId, r => MutateRow(r, mutateProps: p =>
                    MutateDirective(p, d => d with { SentAtMs = (expired ? BaseNow.AddHours(-55) : BaseNow.AddMinutes(-15)).ToUnixTimeMilliseconds() })));
                if (expired) features.Add("wait_pr_checks_expired_deadline");
            }

            // Pick age bucket (including exact cutoffs!)
            var ageRoll = rng.Next(100);
            DateTimeOffset createdAt, updatedAt;
            if (ageRoll < 15)
            {
                var hrs = rng.Next(1, 24);
                createdAt = BaseNow.AddHours(-(hrs + 2));
                updatedAt = BaseNow.AddHours(-hrs);
                features.Add("age_under_limit");
            }
            else if (ageRoll < 27)
            {
                var cutoffChoice = rng.Next(3);
                if (cutoffChoice == 0) { createdAt = BaseNow.AddHours(-30); updatedAt = BaseNow.AddHours(-BrainCellOptions.DefaultParkedRunHours); }
                else if (cutoffChoice == 1) { createdAt = BaseNow.AddHours(-60); updatedAt = BaseNow.AddHours(-BrainCellOptions.DefaultRunRetentionHours); }
                else { createdAt = BaseNow.AddHours(-BrainCellOptions.DefaultRunMaxAgeHours); updatedAt = BaseNow.AddHours(-1); }
                features.Add("age_exact_cutoff");
            }
            else if (ageRoll < 52)
            {
                var hrs = rng.Next(BrainCellOptions.DefaultParkedRunHours + 1, BrainCellOptions.DefaultRunRetentionHours);
                createdAt = BaseNow.AddHours(-(hrs + 5));
                updatedAt = BaseNow.AddHours(-hrs);
                features.Add("age_over_idle");
            }
            else if (ageRoll < 82)
            {
                var hrs = rng.Next(BrainCellOptions.DefaultRunRetentionHours + 1, BrainCellOptions.DefaultRunMaxAgeHours - 1);
                createdAt = BaseNow.AddHours(-(hrs + 10));
                updatedAt = BaseNow.AddHours(-hrs);
                features.Add("age_over_retention");
            }
            else
            {
                var hrs = rng.Next(BrainCellOptions.DefaultRunMaxAgeHours + 1, 240);
                createdAt = BaseNow.AddHours(-hrs);
                updatedAt = BaseNow.AddHours(-rng.Next(1, 70));
                features.Add("age_over_max_age");
            }
            AgeTree(tree, createdAt, updatedAt);

            // Optionally finish middle subtask on depth 3
            if (tree.GrandchildId is not null && rng.Next(100) < 28)
            {
                MutateInstance(tree, tree.ChildId!, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Finished,
                    finishedAt: updatedAt, clearBookmarks: true,
                    mutateProps: p => SetProp(p, DesktopStepMailbox.DirectiveProperty, DesktopStepMailbox.Serialize(new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "m2" }))));
                features.Add("finished_middle_with_live_grandchild");
            }

            // Optionally add accepted unprocessed input (on root, child, or grandchild)
            var hasPendingInput = false;
            var hasFinalSubtaskReceipt = false;
            if (rng.Next(100) < 26)
            {
                var candidates = new List<(string Id, string Bm, bool IsFinalSubtask)>();
                if (tmplKey == "single") candidates.Add((tree.RootId, tree.RootBm, false));
                if (tree.ChildId is not null && tmplKey is "tree2" or "tree2_one")
                    candidates.Add((tree.ChildId, tree.ChildBm!, tmplKey == "tree2_one"));
                if (tree.GrandchildId is not null && tmplKey is "tree3" or "tree3_one")
                    candidates.Add((tree.GrandchildId, tree.GrandchildBm!, tmplKey == "tree3_one"));

                if (candidates.Count > 0)
                {
                    var pick = candidates[rng.Next(candidates.Count)];
                    pendingClaims.Add(new FixtureClaim(pick.Id, pick.Bm, PendingReceiptInputJson(BaseNow.AddMinutes(-10)), pick.IsFinalSubtask));
                    hasPendingInput = true;
                    hasFinalSubtaskReceipt = pick.IsFinalSubtask;
                    features.Add("pending_accepted_input");
                    if (features.Contains("age_over_idle") || features.Contains("age_over_retention"))
                        features.Add("pair_pending_input_with_time_expiry");
                }
            }

            // Optionally add interrupted closing / person cancel / unknown marker / standalone parent_cancelled
            var markerRoll = rng.Next(100);
            if (markerRoll < 18)
            {
                // Interrupted time-expiry on still-running instance.
                var useOldProp = rng.Next(2) == 0;
                MutateInstance(tree, tree.RootId, r => MutateRow(r, mutateProps: p =>
                    SetProp(p, useOldProp ? PropCancelRequestedName : PropEndingReasonName, "run_expired")));
                features.Add("interrupted_expiry_running");
                if (tmplKey == "tree3_wait")
                    features.Add("pair_interrupted_closing_with_waiting_grandchild");
                if (hasPendingInput)
                    features.Add("pair_interrupted_closing_with_pending_input");
            }
            else if (markerRoll < 26 && !hasPendingInput)
            {
                // Already Finished/Cancelled with PropEndingReason
                MutateInstance(tree, tree.RootId, r => MutateRow(r, status: WorkflowStatus.Finished, subStatus: WorkflowSubStatus.Cancelled,
                    finishedAt: updatedAt, clearBookmarks: true,
                    mutateProps: p => SetProp(p, PropEndingReasonName, "run_expired")));
                features.Add("interrupted_expiry_finished");
            }
            else if (markerRoll < 44)
            {
                // Interrupted person cancel (PropCancelRequested = "cancelled")
                MutateInstance(tree, tree.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "cancelled")));
                features.Add("interrupted_person_cancel");
                if (hasPendingInput) features.Add("pair_pending_input_with_person_cancel");
                if (features.Contains("finished_middle_with_live_grandchild"))
                    features.Add("pair_finished_middle_with_person_cancel");
                // Optionally pair with unreadable row on a second run in the same store
                if (rng.Next(100) < 30)
                {
                    var other = CloneTemplate(t[pfx + "single"], $"rnd{seed:D4}-bad", $"run-rnd{seed:D4}-bad");
                    AgeTree(other, BaseNow.AddHours(-60), BaseNow.AddHours(-55));
                    tree = MergeTrees(tree, other);
                    unreadableIds.Add(other.RootId);
                    features.Add("unreadable_store_row");
                    features.Add("pair_unreadable_row_with_person_cancel");
                }
            }
            else if (markerRoll < 56)
            {
                // Unknown marker or standalone parent_cancelled
                if (tree.ChildId is not null && rng.Next(2) == 0)
                    MutateInstance(tree, tree.ChildId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "parent_cancelled")));
                else
                    MutateInstance(tree, tree.RootId, r => MutateRow(r, mutateProps: p => SetProp(p, PropCancelRequestedName, "unknown_code_xyz")));
                features.Add("unknown_marker_or_standalone_parent_cancel");
            }

            // Optionally corrupt directive or step JSON.
            if (rng.Next(100) < 16 && !hasPendingInput && !features.Contains("interrupted_person_cancel") && !features.Contains("interrupted_expiry_finished"))
            {
                var targetId = tree.ChildId is not null && rng.Next(2) == 0 ? tree.ChildId : tree.RootId;
                var corruptDir = rng.Next(2) == 0;
                MutateInstance(tree, targetId, r => MutateRow(r, mutateProps: p =>
                {
                    if (corruptDir) SetProp(p, DesktopStepMailbox.DirectiveProperty, "{bad-directive");
                    else MutateDirective(p, d => d with { StepJson = "{" });
                }));
                features.Add("unreadable_brace_step_or_corrupt_directive");
                if (features.Contains("age_over_retention") || features.Contains("age_over_idle"))
                    features.Add("pair_unreadable_step_with_idle_and_retention");
            }

            // Optionally tamper owner (missing seat/tenant, foreign child, wrong pool)
            if (rng.Next(100) < 14 && !features.Contains("interrupted_person_cancel"))
            {
                var mode = rng.Next(4);
                if (mode == 0) MutateInstance(tree, tree.RootId, r => MutateRow(r, mutateProps: p => p.Remove(ElsaBrainCellBridgeService.PropSeat)));
                else if (mode == 1) MutateInstance(tree, tree.RootId, r => MutateRow(r, mutateProps: p => p.Remove(ElsaBrainCellBridgeService.PropTenant)));
                else if (mode == 2 && tree.ChildId is not null) MutateInstance(tree, tree.ChildId, r => MutateRow(r, mutateProps: p => SetProp(p, ElsaBrainCellBridgeService.PropSeat, "seat-other")));
                else if (tree.ChildId is not null) MutateInstance(tree, tree.ChildId, r => MutateRow(r, mutateProps: p => SetProp(p, ElsaBrainCellBridgeService.PropPool, isSaas ? "desktop" : "saas")));
                else MutateInstance(tree, tree.RootId, r => MutateRow(r, mutateProps: p => p.Remove(ElsaBrainCellBridgeService.PropSeat)));
                features.Add("owner_missing_or_foreign_or_wrong_pool");
            }

            // Optionally hold a lock elsewhere
            if (rng.Next(100) < 10 && !features.Contains("interrupted_person_cancel"))
            {
                heldLocks.Add(tree.ChildId is not null && rng.Next(2) == 0 ? tree.ChildId : tree.RootId);
                features.Add("lock_held_elsewhere");
            }

            // Include client_expiry when root is at an executable/fan-in step and owner intact
            if (!features.Contains("owner_missing_or_foreign_or_wrong_pool") && rng.Next(100) < 40)
            {
                includeClientExpiry = true;
                ops.Add("client_expiry");
            }

            // Include person_cancel when there is a pending subtask receipt, finished middle, or cancel pair (or ~20% random)
            if (!features.Contains("owner_missing_or_foreign_or_wrong_pool")
                && (hasFinalSubtaskReceipt
                    || features.Contains("finished_middle_with_live_grandchild")
                    || features.Contains("pair_pending_input_with_person_cancel")
                    || features.Contains("pair_unreadable_row_with_person_cancel")
                    || rng.Next(100) < 20))
            {
                includePersonCancel = true;
                ops.Add("person_cancel");
                if (hasPendingInput) features.Add("pair_pending_input_with_person_cancel");
            }
        }

        return MakeFixture(
            name: $"rnd_seed_{seed:D4}",
            tree: tree,
            operations: ops,
            seed: seed,
            pool: poolStr,
            features: features.OrderBy(f => f, StringComparer.Ordinal).ToList(),
            idleMaxCandidates: idleMaxCandidates,
            idlePageSize: idlePageSize,
            idleMaxScanned: idleMaxScanned,
            lockPoolCapacity: lockCap,
            heldLocks: heldLocks,
            unreadableIds: unreadableIds,
            pendingClaims: pendingClaims,
            includeClientExpiry: includeClientExpiry,
            includePersonCancel: includePersonCancel);
    }

    // ── Deterministic infrastructure helpers (7b9904a13-compatible) ──

    private sealed class SettableClock(DateTimeOffset initial) : TimeProvider
    {
        private long _ticks = initial.UtcTicks;
        public void Set(DateTimeOffset now) => Interlocked.Exchange(ref _ticks, now.UtcTicks);
        public override DateTimeOffset GetUtcNow() => new(Interlocked.Read(ref _ticks), TimeSpan.Zero);
    }

    private sealed class StartupTimeProvider(SettableClock inner) : TimeProvider
    {
        private int _utcNowCalls;
        public int UtcNowCalls => Volatile.Read(ref _utcNowCalls);
        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Increment(ref _utcNowCalls);
            return inner.GetUtcNow();
        }
        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            // Fire short retry timers (e.g. 5s delay-repair retry) immediately; hold long periodic sweep timers.
            if (dueTime > TimeSpan.Zero && dueTime <= TimeSpan.FromSeconds(10) && period == Timeout.InfiniteTimeSpan)
            {
                _ = Task.Run(() => callback(state));
            }
            return NoopTimer.Instance;
        }
        private sealed class NoopTimer : ITimer
        {
            public static readonly NoopTimer Instance = new();
            public bool Change(TimeSpan dueTime, TimeSpan period) => true;
            public void Dispose() { }
            public ValueTask DisposeAsync() => ValueTask.CompletedTask;
        }
    }

    private sealed class TrackingScopeFactory(IServiceScopeFactory inner) : IServiceScopeFactory
    {
        private int _active;
        private int _total;
        public int ActiveScopes => Volatile.Read(ref _active);
        public int TotalScopes => Volatile.Read(ref _total);
        public IServiceScope CreateScope()
        {
            Interlocked.Increment(ref _active);
            Interlocked.Increment(ref _total);
            return new TrackedScope(inner.CreateScope(), () => Interlocked.Decrement(ref _active));
        }
        private sealed class TrackedScope(IServiceScope inner, Action onDispose) : IServiceScope, IAsyncDisposable
        {
            private int _disposed;
            public IServiceProvider ServiceProvider => inner.ServiceProvider;
            public void Dispose()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                inner.Dispose();
                onDispose();
            }
            public async ValueTask DisposeAsync()
            {
                if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                if (inner is IAsyncDisposable ad) await ad.DisposeAsync();
                else inner.Dispose();
                onDispose();
            }
        }
    }

    private sealed class ConfigurableLockProvider : IDistributedLockProvider
    {
        private readonly object _gate = new();
        private HashSet<string> _heldKeys = new(StringComparer.Ordinal);
        private SemaphoreSlim? _pool;
        private readonly ConcurrentDictionary<string, SemaphoreSlim> _keys = new(StringComparer.Ordinal);
        private int _activeWaits;

        public int ActiveWaits => Volatile.Read(ref _activeWaits);

        public void Configure(int? poolCapacity, IEnumerable<string>? heldInstanceIds)
        {
            lock (_gate)
            {
                _pool = poolCapacity is { } cap ? new SemaphoreSlim(cap, cap) : null;
                _heldKeys = new HashSet<string>(
                    (heldInstanceIds ?? Array.Empty<string>()).Select(WorkflowInstanceLock.KeyForInstance),
                    StringComparer.Ordinal);
            }
        }

        public void Reset()
        {
            lock (_gate)
            {
                _pool = null;
                _heldKeys.Clear();
            }
        }

        public IDistributedLock CreateLock(string name) => new LockImpl(this, name);

        private sealed class LockImpl(ConfigurableLockProvider owner, string name) : IDistributedLock
        {
            public string Name => name;
            public IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => TryAcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();
            public IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => AcquireAsync(timeout, cancellationToken).AsTask().GetAwaiter().GetResult();

            public async ValueTask<IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
            {
                SemaphoreSlim? pool;
                bool isHeld;
                lock (owner._gate)
                {
                    pool = owner._pool;
                    isHeld = owner._heldKeys.Contains(name);
                }
                if (isHeld)
                    return null;

                var wait = timeout == Timeout.InfiniteTimeSpan ? TimeSpan.FromMilliseconds(25)
                    : timeout > TimeSpan.FromMilliseconds(25) ? TimeSpan.FromMilliseconds(25) : timeout;

                Interlocked.Increment(ref owner._activeWaits);
                try
                {
                    if (pool is not null && !await pool.WaitAsync(wait, cancellationToken).ConfigureAwait(false))
                        return null;
                    var keySem = owner._keys.GetOrAdd(name, _ => new SemaphoreSlim(1, 1));
                    if (!await keySem.WaitAsync(wait, cancellationToken).ConfigureAwait(false))
                    {
                        pool?.Release();
                        return null;
                    }
                    return new Handle(pool, keySem);
                }
                finally
                {
                    Interlocked.Decrement(ref owner._activeWaits);
                }
            }

            public async ValueTask<IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => await TryAcquireAsync(timeout ?? TimeSpan.FromMilliseconds(25), cancellationToken).ConfigureAwait(false)
                   ?? throw new TimeoutException($"Lock '{name}' unavailable.");

            private sealed class Handle(SemaphoreSlim? pool, SemaphoreSlim keySem) : IDistributedSynchronizationHandle
            {
                private int _disposed;
                public CancellationToken HandleLostToken => CancellationToken.None;
                public void Dispose()
                {
                    if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
                    keySem.Release();
                    pool?.Release();
                }
                public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            }
        }
    }

    private class DeterministicStoreProxy : DispatchProxy
    {
        private IWorkflowInstanceStore _inner = null!;
        private Action<WorkflowInstanceFilter> _onFind = null!;

        public static IWorkflowInstanceStore Wrap(IWorkflowInstanceStore inner, Action<WorkflowInstanceFilter> onFind)
        {
            var proxy = Create<IWorkflowInstanceStore, DeterministicStoreProxy>();
            var p = (DeterministicStoreProxy)(object)proxy;
            p._inner = inner;
            p._onFind = onFind;
            return proxy;
        }

        protected override object? Invoke(MethodInfo? targetMethod, object?[]? args)
        {
            if (targetMethod?.Name == "FindManyAsync" && args is { Length: 2 }
                && args[0] is WorkflowInstanceFilter findFilter && args[1] is CancellationToken findCt)
            {
                _onFind(findFilter);
                return FindManyDeterministicAsync(findFilter, findCt);
            }
            if (targetMethod?.Name == "FindAsync" && args is { Length: > 0 } && args[0] is WorkflowInstanceFilter filter)
                _onFind(filter);

            if (targetMethod?.Name == "SummarizeManyAsync" && args is { Length: 4 }
                && args[0] is WorkflowInstanceFilter f4 && args[1] is PageArgs pageArgs
                && args[2] is WorkflowInstanceOrder<DateTimeOffset> order4
                && args[3] is CancellationToken ct4)
            {
                return SummarizePagedDeterministicAsync(f4, pageArgs, order4, ct4);
            }

            try { return targetMethod!.Invoke(_inner, args); }
            catch (TargetInvocationException tie) when (tie.InnerException is not null)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(tie.InnerException).Throw();
                throw;
            }
        }

        private async ValueTask<IEnumerable<WorkflowInstance>> FindManyDeterministicAsync(
            WorkflowInstanceFilter filter, CancellationToken ct)
        {
            var found = await _inner.FindManyAsync(filter, ct).ConfigureAwait(false);
            return found.OrderBy(i => i.Id, StringComparer.Ordinal).ToList();
        }

        private async ValueTask<Page<WorkflowInstanceSummary>> SummarizePagedDeterministicAsync(
            WorkflowInstanceFilter filter, PageArgs pageArgs,
            WorkflowInstanceOrder<DateTimeOffset> order, CancellationToken ct)
        {
            var all = (await _inner.SummarizeManyAsync(filter, order, ct).ConfigureAwait(false))
                .OrderBy(s => s.UpdatedAt ?? s.CreatedAt)
                .ThenBy(s => s.Id, StringComparer.Ordinal)
                .ToList();
            var skip = pageArgs.Offset ?? 0;
            var take = pageArgs.Limit ?? all.Count;
            return Page.Of(all.Skip(skip).Take(take).ToList(), all.Count);
        }
    }
}
