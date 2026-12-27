using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using FluentAssertions;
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
/// Replays shared stored states recorded from commit 7b9904a13 through the current engine
/// across idle sweep, retention sweep, client-reported expiry, and startup recovery, and verifies
/// that every instance ended or deleted was also ended or deleted by 7b9904a13 (except states with
/// a positively stored person cancel intent) while all control cases still end and delete.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public sealed class IdleRulesComparisonTests
{
    private const CellPool Pool = CellPool.Desktop;

    private static readonly JsonSerializerOptions FixtureJson = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
    };

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
    }

    private sealed record FixtureRow(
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

    private sealed record FixtureBookmark(
        string Id,
        string ActivityTypeName,
        string Hash,
        string WorkflowInstanceId,
        string? ActivityInstanceId,
        string? CorrelationId,
        string? PayloadJson,
        string? MetadataJson,
        DateTimeOffset CreatedAt);

    private sealed record ClientExpirySpec(string RootId, string RunId, string BookmarkToken);

    private sealed record PersonCancelSpec(string RootId, string RunId);

    private sealed record StateFixture(
        string Name,
        bool IsControl,
        bool PersonCancelIntent,
        DateTimeOffset Now,
        int IdleMaxCandidates,
        int IdlePageSize,
        int IdleMaxScanned,
        int RetentionMaxPerSweep,
        string? UnreadableInstanceId,
        ClientExpirySpec? ClientExpiry,
        PersonCancelSpec? PersonCancel,
        List<FixtureRow> Instances,
        List<FixtureBookmark> Bookmarks);

    private sealed record OperationOutcome(
        string Operation,
        List<string> EndedIds,
        List<string> DeletedIds,
        string? ErrorType,
        Dictionary<string, string> FinalStates);

    private sealed record BaselineStateRecord(
        string Name,
        bool IsControl,
        bool PersonCancelIntent,
        List<OperationOutcome> Operations);

    private sealed record BaselineDocument(
        string RecordedFromCommit,
        string Note,
        List<BaselineStateRecord> States);

    private static BrainFlowFile[] ComparisonFlows() => WithEngines(new[]
    {
        File("cmp-single", Flow("", S("work"), S("after"))),
        File("cmp-leaf", Flow("", S("leaf_work"), S("leaf_after")), NoInputs),
        File("cmp-leaf-wait", Flow("", S("leaf_prep"), Gate("leaf_ask", """ "timeout": "none" """), S("leaf_after")), NoInputs),
        File("cmp-mid", Flow("", S("m1"), Sub("call_leaf", "cmp-leaf", Plain), S("m2")), NoInputs),
        File("cmp-mid-wait", Flow("", S("m1"), Sub("call_leaf", "cmp-leaf-wait", Plain), S("m2")), NoInputs),
        File("cmp-root-2", Flow("", S("r1"), Sub("call_child", "cmp-leaf", Plain), S("r2"))),
        File("cmp-root-2-ask", Flow("", S("r1"),
            Sub("call_child", "cmp-leaf", """ "routes": {"completed": "next", "escalated": "escalate", "halted": {"ask": {"answers": "orchestrator"}}} """),
            S("r2"))),
        File("cmp-root-2-wait", Flow("", S("r1"), Sub("call_child", "cmp-leaf-wait", Plain), S("r2"))),
        File("cmp-root-3", Flow("", S("r1"), Sub("call_mid", "cmp-mid", Plain), S("r2"))),
        File("cmp-root-3-wait", Flow("", S("r1"), Sub("call_mid", "cmp-mid-wait", Plain), S("r2"))),
        File("cmp-fan3-leaf", Flow("", S("leaf_work")), NoInputs),
        File("cmp-fan3-root", Flow("",
            S("f1_prep"),
            """{ "stage_id": "f1", "title": "F1", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f1_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "cmp-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("f2_prep"),
            """{ "stage_id": "f2", "title": "F2", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f2_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "cmp-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("f3_prep"),
            """{ "stage_id": "f3", "title": "F3", "role": "developer", "kind": "work", "max_retries": 0, "for_each": { "from_stage": "f3_prep", "max": 8, "mode": "parallel", "on_error": "stop" }, "sub_flow": { "workflow_id": "cmp-fan3-leaf", "version": "1.0.0", "inputs": {} }, "routes": { "completed": "next", "escalated": "escalate", "halted": "halt" } }""",
            S("park_here"))),
    });

    [Test]
    public async Task SharedStates_MatchOrSpareRelativeTo7b9904a13_ExceptPersonCancelIntent()
    {
        var dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "IdleRules");
        var states = JsonSerializer.Deserialize<List<StateFixture>>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "states.json")), FixtureJson)!;
        var baseline = JsonSerializer.Deserialize<BaselineDocument>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "baseline-7b9904a13.json")), FixtureJson)!;

        states.Should().NotBeEmpty();
        baseline.States.Should().HaveCount(states.Count);

        var violations = new List<string>();
        var controlConfirmed = new List<string>();
        var cancelBelowFinishedConfirmed = new List<string>();
        var tableLines = new List<string>
        {
            "| State | Operation | 7b9904a13 | Current |",
            "| --- | --- | --- | --- |",
        };

        foreach (var state in states)
        {
            var baseState = baseline.States.Single(s => s.Name == state.Name);
            foreach (var baseOp in baseState.Operations)
            {
                var currentOp = await RunOperationAsync(state, baseOp.Operation);
                tableLines.Add($"| `{state.Name}` | `{baseOp.Operation}` | {Describe(baseOp)} | {Describe(currentOp)} |");

                if (!state.PersonCancelIntent)
                {
                    var extraEnded = currentOp.EndedIds.Except(baseOp.EndedIds, StringComparer.Ordinal).ToList();
                    var extraDeleted = currentOp.DeletedIds.Except(baseOp.DeletedIds, StringComparer.Ordinal).ToList();
                    if (extraEnded.Count > 0)
                        violations.Add($"{state.Name}/{baseOp.Operation}: ended extra id(s) [{string.Join(", ", extraEnded)}] not ended by 7b9904a13");
                    if (extraDeleted.Count > 0)
                        violations.Add($"{state.Name}/{baseOp.Operation}: deleted extra id(s) [{string.Join(", ", extraDeleted)}] not deleted by 7b9904a13");
                }
                else if (baseOp.Operation == "retention_sweep")
                {
                    // Even for cancel-intent states, retention must never delete anything 7b9904a13 spared.
                    var extraDeleted = currentOp.DeletedIds.Except(baseOp.DeletedIds, StringComparer.Ordinal).ToList();
                    if (extraDeleted.Count > 0)
                        violations.Add($"{state.Name}/{baseOp.Operation}: retention deleted extra id(s) [{string.Join(", ", extraDeleted)}] not deleted by 7b9904a13");
                }

                if (state.Name == "crash_mid_cancel_below_finished_subtask"
                    && baseOp.Operation is "idle_sweep" or "startup_recovery"
                    && currentOp.EndedIds.Count == 2)
                {
                    cancelBelowFinishedConfirmed.Add($"{state.Name}/{baseOp.Operation}");
                }

                if (state.IsControl && (baseOp.EndedIds.Count > 0 || baseOp.DeletedIds.Count > 0))
                {
                    if (!currentOp.EndedIds.SequenceEqual(baseOp.EndedIds, StringComparer.Ordinal)
                        || !currentOp.DeletedIds.SequenceEqual(baseOp.DeletedIds, StringComparer.Ordinal))
                    {
                        violations.Add($"control {state.Name}/{baseOp.Operation}: expected ended={baseOp.EndedIds.Count}/deleted={baseOp.DeletedIds.Count}, got ended={currentOp.EndedIds.Count}/deleted={currentOp.DeletedIds.Count}");
                    }
                    else
                    {
                        controlConfirmed.Add($"{state.Name}/{baseOp.Operation}");
                    }
                }
            }
        }

        foreach (var line in tableLines)
            TestContext.Out.WriteLine(line);

        controlConfirmed.Should().NotBeEmpty("control cases must actually end or delete in both versions");
        controlConfirmed.Should().Contain("control_single_over_limit/idle_sweep");
        controlConfirmed.Should().Contain("control_single_over_limit/retention_sweep");
        controlConfirmed.Should().Contain("control_single_over_limit/client_expiry");
        controlConfirmed.Should().Contain("control_whole_idle_tree/idle_sweep");
        controlConfirmed.Should().Contain("control_whole_idle_tree/retention_sweep");
        controlConfirmed.Should().Contain("three_level_all_idle/idle_sweep");
        controlConfirmed.Should().Contain("large_finished_tree/retention_sweep");
        controlConfirmed.Should().Contain("person_cancel_below_finished_subtask/person_cancel");
        cancelBelowFinishedConfirmed.Should().Contain("crash_mid_cancel_below_finished_subtask/idle_sweep");
        cancelBelowFinishedConfirmed.Should().Contain("crash_mid_cancel_below_finished_subtask/startup_recovery");
        violations.Should().BeEmpty(string.Join(Environment.NewLine, violations));
    }

    private static string Describe(OperationOutcome op)
    {
        var parts = new List<string>();
        if (op.EndedIds.Count > 0) parts.Add($"ended {op.EndedIds.Count}");
        if (op.DeletedIds.Count > 0) parts.Add($"deleted {op.DeletedIds.Count}");
        if (parts.Count == 0) parts.Add("none");
        if (!string.IsNullOrEmpty(op.ErrorType)) parts.Add($"({op.ErrorType})");
        return string.Join(" ", parts);
    }

    private static async Task<OperationOutcome> RunOperationAsync(StateFixture fixture, string operation)
    {
        var clock = new FixedClock(fixture.Now);
        var unreadableActive = false;
        await using var cell = await BuildCellAsync(Pool, ComparisonFlows(), clock: clock, change: services =>
        {
            services.AddSingleton<DesktopCellRetentionMetrics>();
            var desc = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
            services.Remove(desc);
            services.Add(new ServiceDescriptor(typeof(IWorkflowInstanceStore), sp =>
            {
                var inner = desc.ImplementationFactory is not null
                    ? (IWorkflowInstanceStore)desc.ImplementationFactory(sp)
                    : (IWorkflowInstanceStore)ActivatorUtilities.CreateInstance(sp, desc.ImplementationType!);
                return DeterministicStoreProxy.Wrap(inner, filter =>
                {
                    if (unreadableActive && fixture.UnreadableInstanceId is { } badId
                        && (string.Equals(filter.Id, badId, StringComparison.Ordinal)
                            || (filter.Ids is { } ids && ids.Contains(badId))))
                        throw new InvalidOperationException("unreadable_fixture_row");
                });
            }, desc.Lifetime));
        });

        await ImportFixtureAsync(cell, fixture);
        var before = fixture.Instances.ToDictionary(i => i.Id, i => FormatState(i.Status, i.SubStatus, ExtractDirectiveReason(i.WorkflowStateJson)), StringComparer.Ordinal);
        unreadableActive = true;

        string? errorType = null;
        try
        {
            switch (operation)
            {
                case "idle_sweep":
                    var idleSvc = new BrainCellParkedRunService(
                        cell.Services.GetRequiredService<IServiceScopeFactory>(),
                        cell.Services.GetRequiredService<BrainCellOptions>(),
                        clock,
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
                        cell.Services.GetRequiredService<IServiceScopeFactory>(),
                        cell.Services.GetRequiredService<BrainCellOptions>(),
                        clock,
                        cell.Services.GetRequiredService<DesktopCellRetentionMetrics>(),
                        NullLogger<DesktopCellRetentionService>.Instance)
                    {
                        MaxPerSweep = fixture.RetentionMaxPerSweep,
                    };
                    await retSvc.SweepOnceAsync(default);
                    break;

                case "client_expiry":
                    var target = fixture.ClientExpiry!;
                    await cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
                    {
                        RunId = target.RunId,
                        Caller = Caller(Pool),
                        ElsaInstanceId = target.RootId,
                        BookmarkToken = target.BookmarkToken,
                        ResumeState = ResumeState.Interrupted,
                        Expired = true,
                        Capabilities = StartRequest("cmp-single", Pool).Capabilities,
                    }, default));
                    break;

                case "person_cancel":
                    var cancelTarget = fixture.PersonCancel!;
                    await cell.Bridge(b => b.CancelAsync(new InternalCellCancelRequest
                    {
                        RunId = cancelTarget.RunId,
                        Caller = Caller(Pool),
                        ElsaInstanceId = cancelTarget.RootId,
                    }, default));
                    break;

                case "startup_recovery":
                    var startupOpts = new BrainCellOptions
                    {
                        Enabled = true,
                        Pool = Pool,
                        CellId = "startup-cell",
                        Key = new byte[32],
                        ParkedRunHours = 8760,
                    };
                    var startupSvc = new BrainCellParkedRunService(
                        cell.Services.GetRequiredService<IServiceScopeFactory>(),
                        startupOpts,
                        clock,
                        NullLogger<BrainCellParkedRunService>.Instance);
                    await startupSvc.SweepOnceAsync(default);
                    break;
            }
        }
        catch (Exception ex)
        {
            errorType = ex.GetType().Name;
        }
        finally
        {
            unreadableActive = false;
        }

        using var scope = cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var remaining = (await store.FindManyAsync(new WorkflowInstanceFilter()))
            .ToDictionary(i => i.Id, StringComparer.Ordinal);

        var deletedIds = new List<string>();
        var endedIds = new List<string>();
        var finalStates = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var orig in fixture.Instances.OrderBy(i => i.Id, StringComparer.Ordinal))
        {
            if (!remaining.TryGetValue(orig.Id, out var now))
            {
                deletedIds.Add(orig.Id);
                finalStates[orig.Id] = "Deleted";
                continue;
            }
            var dirReason = now.WorkflowState.Properties.TryGetValue(DesktopStepMailbox.DirectiveProperty, out var raw)
                ? DesktopStepMailbox.Read(raw)?.ReasonCode
                : null;
            var afterStr = FormatState(now.Status, now.SubStatus, dirReason);
            finalStates[orig.Id] = afterStr;
            var becameFinished = orig.Status != WorkflowStatus.Finished && now.Status == WorkflowStatus.Finished;
            var gainedTerminalReason = orig.Status == WorkflowStatus.Finished
                && !string.Equals(before[orig.Id], afterStr, StringComparison.Ordinal);
            if (becameFinished || gainedTerminalReason)
                endedIds.Add(orig.Id);
        }

        return new OperationOutcome(operation, endedIds, deletedIds, errorType, finalStates);
    }

    private static async Task ImportFixtureAsync(TestCell cell, StateFixture fixture)
    {
        using var scope = cell.Services.CreateScope();
        var defs = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
        var defById = (await defs.FindManyAsync(new WorkflowDefinitionFilter()))
            .GroupBy(d => d.DefinitionId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.OrderByDescending(d => d.Version).First().Id, StringComparer.Ordinal);
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var bmStore = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
        var serializer = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>();

        foreach (var row in fixture.Instances)
        {
            var state = serializer.Deserialize(row.WorkflowStateJson);
            var defVerId = defById.TryGetValue(row.DefinitionId, out var mapped) ? mapped : row.DefinitionVersionId;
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
                ActivityTypeName = bm.ActivityTypeName,
                Hash = bm.Hash,
                WorkflowInstanceId = bm.WorkflowInstanceId,
                ActivityInstanceId = bm.ActivityInstanceId,
                CorrelationId = bm.CorrelationId,
                Payload = bm.PayloadJson is null ? null : JsonSerializer.Deserialize<object>(bm.PayloadJson),
                Metadata = bm.MetadataJson is null ? null : JsonSerializer.Deserialize<Dictionary<string, string>>(bm.MetadataJson),
                CreatedAt = bm.CreatedAt,
            });
        }
    }

    private static string? ExtractDirectiveReason(string stateJson)
    {
        using var doc = JsonDocument.Parse(stateJson);
        if (!doc.RootElement.TryGetProperty("properties", out var props)
            || !props.TryGetProperty(DesktopStepMailbox.DirectiveProperty, out var dirProp))
            return null;
        return DesktopStepMailbox.Read(dirProp)?.ReasonCode;
    }

    private static string FormatState(WorkflowStatus status, WorkflowSubStatus subStatus, string? reasonCode)
        => string.IsNullOrEmpty(reasonCode) ? $"{status}/{subStatus}" : $"{status}/{subStatus}({reasonCode})";

    private class DeterministicStoreProxy : System.Reflection.DispatchProxy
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

        protected override object? Invoke(System.Reflection.MethodInfo? targetMethod, object?[]? args)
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
                && args[0] is WorkflowInstanceFilter f4 && args[1] is Elsa.Common.Models.PageArgs pageArgs
                && args[2] is Elsa.Workflows.Management.Filters.WorkflowInstanceOrder<DateTimeOffset> order4
                && args[3] is CancellationToken ct4)
            {
                return SummarizePagedDeterministicAsync(f4, pageArgs, order4, ct4);
            }

            try { return targetMethod!.Invoke(_inner, args); }
            catch (System.Reflection.TargetInvocationException tie) when (tie.InnerException is not null)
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

        private async ValueTask<Elsa.Common.Models.Page<Elsa.Workflows.Management.Models.WorkflowInstanceSummary>> SummarizePagedDeterministicAsync(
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
