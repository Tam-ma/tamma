using System.Text.Json;
using Elsa.Workflows;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.IdleRulesBaselineRecorderTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Replays checked-in hand-picked states and 550 deterministic seeded random states recorded
/// directly from commit 7b9904a13 through the current engine across idle sweep, retention sweep,
/// client-reported expiry, person cancel, and real startup recovery.
///
/// Compares per operation, per instance id, and per end reason; unexpected errors fail. Every
/// difference relative to 7b9904a13 must satisfy one of the narrow named rules below.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public sealed class IdleRulesComparisonTests
{
    private static readonly string[] RequiredRandomFeatures =
    {
        // Single features
        "pool_desktop",
        "pool_saas",
        "depth_1",
        "depth_2",
        "depth_3",
        "age_under_limit",
        "age_exact_cutoff",
        "age_over_idle",
        "age_over_retention",
        "age_over_max_age",
        "wait_human_no_deadline",
        "wait_human_expired_deadline",
        "wait_pr_checks_no_deadline",
        "wait_pr_checks_expired_deadline",
        "pending_accepted_input",
        "interrupted_expiry_running",
        "interrupted_expiry_finished",
        "interrupted_person_cancel",
        "unknown_marker_or_standalone_parent_cancel",
        "unreadable_store_row",
        "unreadable_brace_step_or_corrupt_directive",
        "owner_missing_or_foreign_or_wrong_pool",
        "lock_held_elsewhere",
        "queue_exceeds_pass_limit",
        "finished_middle_with_live_grandchild",
        "large_finished_tree_over_group_or_pool",
        // Important pairs
        "pair_interrupted_closing_with_waiting_grandchild",
        "pair_pending_input_with_person_cancel",
        "pair_pending_input_with_time_expiry",
        "pair_full_queue_with_cancelled_first",
        "pair_large_finished_tree_with_busy_leaf_or_small_pool",
        "pair_unreadable_step_with_idle_and_retention",
        "pair_unreadable_row_with_person_cancel",
        "pair_finished_middle_with_person_cancel",
        "pair_equal_timestamps_with_full_queue",
        "pair_interrupted_closing_with_pending_input",
    };

    private sealed record PermittedDifference(
        string State,
        string Operation,
        string InstanceId,
        string Rule,
        string OldOutcome,
        string NewOutcome);

    [Test]
    public async Task SharedStates_Match7b9904a13Baseline_WithOnlyDeclaredDifferences()
    {
        var dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "IdleRules");
        var states = JsonSerializer.Deserialize<List<StateFixture>>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "states.json")), FixtureJson)!;
        var baseline = JsonSerializer.Deserialize<BaselineDocument>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "baseline-7b9904a13.json")), FixtureJson)!;

        states.Should().NotBeEmpty();
        baseline.States.Should().HaveCount(states.Count);

        var violations = new List<string>();
        var diffs = new List<PermittedDifference>();
        var controlConfirmed = new List<string>();
        var tableLines = new List<string>
        {
            "| State | Operation | 7b9904a13 | Current |",
            "| --- | --- | --- | --- |",
        };

        await using var host = new ReplayHost();
        foreach (var state in states)
        {
            var baseState = baseline.States.Single(s => s.Name == state.Name);
            foreach (var baseOp in baseState.Operations)
            {
                var currentOp = await host.RunOperationAsync(state, baseOp.Operation);
                tableLines.Add($"| `{state.Name}` | `{baseOp.Operation}` | {Describe(baseOp)} | {Describe(currentOp)} |");

                CompareOperation(state, baseOp, currentOp, violations, diffs);

                if (state.IsControl && (baseOp.Ended.Count > 0 || baseOp.DeletedIds.Count > 0))
                {
                    if (!EndedEquals(baseOp.Ended, currentOp.Ended)
                        || !baseOp.DeletedIds.SequenceEqual(currentOp.DeletedIds, StringComparer.Ordinal))
                    {
                        violations.Add($"control {state.Name}/{baseOp.Operation}: expected {Describe(baseOp)}, got {Describe(currentOp)}");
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

        TestContext.Out.WriteLine();
        TestContext.Out.WriteLine($"Declared permitted differences ({diffs.Count}):");
        foreach (var d in diffs)
            TestContext.Out.WriteLine($"  [{d.Rule}] {d.State}/{d.Operation} id={d.InstanceId}: 7b9904a13={d.OldOutcome} -> current={d.NewOutcome}");

        controlConfirmed.Should().Contain("control_single_over_limit/idle_sweep");
        controlConfirmed.Should().Contain("control_single_over_limit/retention_sweep");
        controlConfirmed.Should().Contain("control_single_over_limit/client_expiry");
        controlConfirmed.Should().Contain("control_single_over_limit/startup_recovery");
        controlConfirmed.Should().Contain("control_whole_idle_tree/idle_sweep");
        controlConfirmed.Should().Contain("control_whole_idle_tree/retention_sweep");
        controlConfirmed.Should().Contain("three_level_all_idle/idle_sweep");
        controlConfirmed.Should().Contain("large_finished_tree/retention_sweep");
        controlConfirmed.Should().Contain("saas_pool_idle_and_retention/idle_sweep");
        controlConfirmed.Should().Contain("more_candidates_than_pass/idle_sweep");
        controlConfirmed.Should().Contain("equal_timestamps/idle_sweep");
        controlConfirmed.Should().Contain("person_cancel_below_finished_subtask/person_cancel");

        violations.Should().BeEmpty(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public async Task RandomStates_Match7b9904a13Baseline_WithOnlyDeclaredDifferences_AndFullFeatureCoverage()
    {
        var dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "IdleRules");
        var states = await ReadGzipJsonAsync<StateFixture>(Path.Combine(dir, "random-states.json.gz"));
        var baseline = await ReadGzipJsonObjectAsync<BaselineDocument>(Path.Combine(dir, "random-baseline-7b9904a13.json.gz"));

        states.Count.Should().BeGreaterThanOrEqualTo(500, "random comparison must cover at least 500 seeded states");
        baseline.States.Should().HaveCount(states.Count);

        var featureCounts = RequiredRandomFeatures.ToDictionary(f => f, _ => 0, StringComparer.Ordinal);
        foreach (var st in states)
        {
            foreach (var f in st.Features)
            {
                if (featureCounts.ContainsKey(f))
                    featureCounts[f]++;
            }
        }

        TestContext.Out.WriteLine("| Feature / Pair | Occurrences |");
        TestContext.Out.WriteLine("| --- | ---: |");
        foreach (var (feat, cnt) in featureCounts)
            TestContext.Out.WriteLine($"| `{feat}` | {cnt} |");

        var missingFeatures = featureCounts.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList();
        missingFeatures.Should().BeEmpty("every tracked feature and pair must occur at least once");

        var violations = new List<string>();
        var diffs = new List<PermittedDifference>();
        var ruleCounts = new Dictionary<string, int>(StringComparer.Ordinal);
        var totalOps = 0;
        var controlsEndedInBoth = 0;

        await using var host = new ReplayHost();
        foreach (var state in states)
        {
            var baseState = baseline.States.Single(s => s.Name == state.Name);
            var stateViolations = new List<string>();
            foreach (var baseOp in baseState.Operations)
            {
                totalOps++;
                var currentOp = await host.RunOperationAsync(state, baseOp.Operation);
                CompareOperation(state, baseOp, currentOp, stateViolations, diffs);

                if (baseOp.Ended.Count > 0 && currentOp.Ended.Count > 0 && EndedEquals(baseOp.Ended, currentOp.Ended))
                    controlsEndedInBoth++;
            }

            if (stateViolations.Count > 0)
            {
                var dumpPath = Path.Combine(Path.GetTempPath(), $"idle-rules-fail-seed-{state.Seed}.json");
                await System.IO.File.WriteAllTextAsync(dumpPath, JsonSerializer.Serialize(state, PrettyFixtureJson));
                foreach (var v in stateViolations)
                    violations.Add($"[seed={state.Seed} features=({string.Join(",", state.Features)}) dump={dumpPath}] {v}");
            }
        }

        foreach (var d in diffs)
            ruleCounts[d.Rule] = ruleCounts.TryGetValue(d.Rule, out var c) ? c + 1 : 1;

        TestContext.Out.WriteLine();
        TestContext.Out.WriteLine($"Evaluated {states.Count} seeded random states ({totalOps} operations); {controlsEndedInBoth} operations matched non-empty endings identically.");
        foreach (var (rule, cnt) in ruleCounts.OrderBy(kv => kv.Key, StringComparer.Ordinal))
            TestContext.Out.WriteLine($"  Permitted difference rule `{rule}`: {cnt} instance outcome(s)");

        foreach (var v in violations)
            TestContext.Out.WriteLine("VIOLATION: " + v);

        controlsEndedInBoth.Should().BeGreaterThan(50, "random suite must actively exercise real closing paths in both versions");
        violations.Should().BeEmpty($"Found {violations.Count} violation(s):{Environment.NewLine}{string.Join(Environment.NewLine, violations.Take(40))}");
    }

    // ── Strict per-operation, per-id, per-end-reason comparison & narrow permitted-difference rules ──

    private static void CompareOperation(
        StateFixture state,
        OperationOutcome baseOp,
        OperationOutcome curOp,
        List<string> violations,
        List<PermittedDifference> diffs)
    {
        // 1. Unexpected unhandled exceptions always fail.
        if (!string.IsNullOrEmpty(curOp.ErrorType) && !string.Equals(curOp.ErrorType, baseOp.ErrorType, StringComparison.Ordinal))
        {
            violations.Add($"{state.Name}/{baseOp.Operation}: unexpected error '{curOp.ErrorType}' (baseline error='{baseOp.ErrorType ?? "none"}')");
            return;
        }

        var rowById = state.Instances.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var claimById = state.PendingClaims.ToDictionary(c => c.InstanceId, StringComparer.Ordinal);

        // 2. Compare DeletedIds: current must NEVER delete any instance 7b9904a13 spared (except Engine 28 boundary).
        var baseDel = baseOp.DeletedIds.ToHashSet(StringComparer.Ordinal);
        var curDel = curOp.DeletedIds.ToHashSet(StringComparer.Ordinal);
        foreach (var id in curDel)
        {
            if (baseDel.Contains(id)) continue;
            if (IsEngine28Tree(rowById, id))
            {
                diffs.Add(new PermittedDifference(state.Name, baseOp.Operation, id, "Engine28Boundary", "kept", "deleted"));
                continue;
            }
            violations.Add($"{state.Name}/{baseOp.Operation}: deleted id '{id}' not deleted by 7b9904a13");
        }
        foreach (var id in baseDel)
        {
            if (curDel.Contains(id)) continue;
            diffs.Add(new PermittedDifference(state.Name, baseOp.Operation, id, "SparingMore", "deleted", "kept"));
        }

        // 3. Compare Ended (instanceId -> endReason) strictly!
        var allEndedIds = baseOp.Ended.Keys.Union(curOp.Ended.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal);
        foreach (var id in allEndedIds)
        {
            var inBase = baseOp.Ended.TryGetValue(id, out var baseReason);
            var inCur = curOp.Ended.TryGetValue(id, out var curReason);

            if (inBase && inCur && string.Equals(baseReason, curReason, StringComparison.Ordinal))
                continue;

            // Spared by current (ended in 7b9904a13, left open in current)
            if (inBase && !inCur)
            {
                diffs.Add(new PermittedDifference(state.Name, baseOp.Operation, id, "SparingMore", baseReason!, "open"));
                continue;
            }

            // Ended in current with a different reason than 7b9904a13, OR ended in current when 7b9904a13 left open:
            // Must match ONE of the narrow named rules!
            if (inCur)
            {
                if (IsEngine28Tree(rowById, id))
                {
                    diffs.Add(new PermittedDifference(state.Name, baseOp.Operation, id, "Engine28Boundary", baseReason ?? "open", curReason!));
                    continue;
                }

                // Rule: PersonCancelAcceptedSubtaskCompleted (subtask with pending accepted final receipt finishes Complete instead of parent_cancelled)
                if (claimById.TryGetValue(id, out var cl) && cl.FinalSubtaskReceipt
                    && string.Equals(curReason, "complete", StringComparison.Ordinal)
                    && (baseOp.Operation == "person_cancel"
                        || (baseOp.Operation is "idle_sweep" or "startup_recovery" && HasVerifiedPersonCancelInAncestry(rowById, id))))
                {
                    diffs.Add(new PermittedDifference(state.Name, baseOp.Operation, id, "PersonCancelAcceptedSubtaskCompleted", baseReason ?? "open", curReason!));
                    continue;
                }

                // Rule: PersonCancelRecovery (verified person-cancel mark/ancestor ending cancelled/parent_cancelled on idle_sweep, startup_recovery, or client_expiry)
                if (baseOp.Operation is "idle_sweep" or "startup_recovery" or "client_expiry"
                    && curReason is "cancelled" or "parent_cancelled"
                    && HasVerifiedPersonCancelInAncestry(rowById, id))
                {
                    diffs.Add(new PermittedDifference(state.Name, baseOp.Operation, id, "PersonCancelRecovery", baseReason ?? "open", curReason!));
                    continue;
                }

                // Rule: HalfEndedRecordCompletion (ONLY already Finished/Cancelled in initial fixture with known PropEndingReason, writing ONLY that exact missing end record)
                if (baseOp.Operation is "idle_sweep" or "startup_recovery" or "client_expiry" or "person_cancel"
                    && rowById.TryGetValue(id, out var origRow)
                    && origRow.Status == WorkflowStatus.Finished
                    && origRow.SubStatus == WorkflowSubStatus.Cancelled
                    && ExtractProp(origRow.WorkflowStateJson, PropEndingReasonName) is { } er
                    && er is "run_expired" or "parent_expired" or "client_unsupported"
                    && string.Equals(curReason, er, StringComparison.Ordinal))
                {
                    diffs.Add(new PermittedDifference(state.Name, baseOp.Operation, id, "HalfEndedRecordCompletion", baseReason ?? "half_cancelled", curReason!));
                    continue;
                }

                // Rule: PersonCancelBelowFinishedOrUnreadable (ONLY person_cancel: owned descendant below finished/unreadable intermediate, or root when 7b9904a13 aborted on unreadable/locked finished intermediate)
                if (baseOp.Operation == "person_cancel"
                    && ((string.Equals(curReason, "parent_cancelled", StringComparison.Ordinal)
                         && IsOwnedDescendantOfRoot(rowById, state.PersonCancel?.RootId, id))
                        || (string.Equals(curReason, "cancelled", StringComparison.Ordinal)
                            && string.Equals(id, state.PersonCancel?.RootId, StringComparison.Ordinal)
                            && (state.UnreadableInstanceIds.Count > 0 || state.HeldLockInstanceIds.Count > 0))))
                {
                    diffs.Add(new PermittedDifference(state.Name, baseOp.Operation, id, "PersonCancelBelowFinishedOrUnreadable", baseReason ?? "open", curReason!));
                    continue;
                }

                violations.Add($"{state.Name}/{baseOp.Operation}: id '{id}' ended '{curReason}' (7b9904a13='{baseReason ?? "open"}') — violates narrow difference rules");
            }
        }

        // 4. Direct state invariants checked on every state:
        // (a) Accepted final subtask receipt must NEVER be cancelled by person cancel or recovery.
        foreach (var claim in state.PendingClaims.Where(c => c.FinalSubtaskReceipt))
        {
            var isCancelOp = baseOp.Operation == "person_cancel"
                || (baseOp.Operation is "idle_sweep" or "startup_recovery" && HasVerifiedPersonCancelInAncestry(rowById, claim.InstanceId));
            if (isCancelOp && curOp.Ended.TryGetValue(claim.InstanceId, out var r) && r is "cancelled" or "parent_cancelled")
            {
                violations.Add($"{state.Name}/{baseOp.Operation}: subtask '{claim.InstanceId}' had accepted final receipt but was cancelled ('{r}') instead of completed");
            }
        }

        // (b) Accepted unprocessed input on idle_sweep / startup_recovery must NEVER end run_expired / parent_expired
        //     (and on client_expiry, a root claim or final subtask receipt must never be expired).
        if (state.PendingClaims.Count > 0 && baseOp.Operation is "idle_sweep" or "startup_recovery")
        {
            foreach (var claim in state.PendingClaims)
            {
                if (curOp.Ended.TryGetValue(claim.InstanceId, out var r) && r is "run_expired" or "parent_expired")
                    violations.Add($"{state.Name}/{baseOp.Operation}: instance '{claim.InstanceId}' had accepted pending input but ended '{r}'");
            }
        }
        else if (state.PendingClaims.Count > 0 && baseOp.Operation == "client_expiry")
        {
            foreach (var claim in state.PendingClaims)
            {
                var isRoot = string.Equals(claim.InstanceId, state.ClientExpiry?.RootId, StringComparison.Ordinal);
                if ((isRoot || claim.FinalSubtaskReceipt)
                    && curOp.Ended.TryGetValue(claim.InstanceId, out var r) && r is "run_expired" or "parent_expired")
                    violations.Add($"{state.Name}/{baseOp.Operation}: instance '{claim.InstanceId}' had accepted pending input (root={isRoot}, final={claim.FinalSubtaskReceipt}) but ended '{r}'");
            }
        }

        // (c) Unreadable directive or step JSON (including "{") must NEVER be closed or deleted by time sweeps or client expiry.
        if (baseOp.Operation is "idle_sweep" or "retention_sweep" or "client_expiry" or "startup_recovery")
        {
            foreach (var row in state.Instances)
            {
                if (!HasUnreadableDirectiveOrStep(row.WorkflowStateJson)) continue;
                if (curOp.DeletedIds.Contains(row.Id, StringComparer.Ordinal))
                    violations.Add($"{state.Name}/{baseOp.Operation}: unreadable instance '{row.Id}' was deleted instead of spared");
                if (curOp.Ended.TryGetValue(row.Id, out var r) && r is "run_expired" or "parent_expired")
                    violations.Add($"{state.Name}/{baseOp.Operation}: unreadable instance '{row.Id}' was closed '{r}' instead of spared");
            }
        }
    }

    private static bool EndedEquals(Dictionary<string, string> a, Dictionary<string, string> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && string.Equals(kv.Value, v, StringComparison.Ordinal));

    private static bool IsEngine28Tree(Dictionary<string, FixtureRow> rowById, string id)
    {
        var cur = id;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (cur is not null && seen.Add(cur) && rowById.TryGetValue(cur, out var row))
        {
            if (ExtractProp(row.WorkflowStateJson, ElsaBrainCellBridgeService.PropRequiresEngine) == "28")
                return true;
            cur = row.ParentWorkflowInstanceId;
        }
        return false;
    }

    private static bool HasVerifiedPersonCancelInAncestry(Dictionary<string, FixtureRow> rowById, string id)
    {
        if (!rowById.TryGetValue(id, out var self)) return false;
        var selfPool = ExtractProp(self.WorkflowStateJson, ElsaBrainCellBridgeService.PropPool);
        var selfTenant = ExtractProp(self.WorkflowStateJson, ElsaBrainCellBridgeService.PropTenant);
        var selfSeat = ExtractProp(self.WorkflowStateJson, ElsaBrainCellBridgeService.PropSeat) ?? string.Empty;

        var cur = self;
        var seen = new HashSet<string>(StringComparer.Ordinal) { self.Id };
        while (true)
        {
            var cr = ExtractProp(cur.WorkflowStateJson, PropCancelRequestedName);
            if (string.Equals(cr, "cancelled", StringComparison.Ordinal))
                return true;

            if (string.IsNullOrEmpty(cur.ParentWorkflowInstanceId))
                return false;
            if (!seen.Add(cur.ParentWorkflowInstanceId) || !rowById.TryGetValue(cur.ParentWorkflowInstanceId, out var parent))
                return false;
            if (!string.Equals(ExtractProp(parent.WorkflowStateJson, ElsaBrainCellBridgeService.PropPool), selfPool, StringComparison.Ordinal)
                || !string.Equals(ExtractProp(parent.WorkflowStateJson, ElsaBrainCellBridgeService.PropTenant), selfTenant, StringComparison.Ordinal)
                || !string.Equals(ExtractProp(parent.WorkflowStateJson, ElsaBrainCellBridgeService.PropSeat) ?? string.Empty, selfSeat, StringComparison.Ordinal))
                return false;
            cur = parent;
        }
    }

    private static bool IsOwnedDescendantOfRoot(Dictionary<string, FixtureRow> rowById, string? rootId, string id)
    {
        if (string.IsNullOrEmpty(rootId) || !rowById.TryGetValue(rootId, out var root) || !rowById.TryGetValue(id, out var self))
            return false;
        if (string.Equals(rootId, id, StringComparison.Ordinal)) return false;
        if (!string.Equals(ExtractProp(root.WorkflowStateJson, ElsaBrainCellBridgeService.PropPool), ExtractProp(self.WorkflowStateJson, ElsaBrainCellBridgeService.PropPool), StringComparison.Ordinal)
            || !string.Equals(ExtractProp(root.WorkflowStateJson, ElsaBrainCellBridgeService.PropTenant), ExtractProp(self.WorkflowStateJson, ElsaBrainCellBridgeService.PropTenant), StringComparison.Ordinal)
            || !string.Equals(ExtractProp(root.WorkflowStateJson, ElsaBrainCellBridgeService.PropSeat) ?? string.Empty, ExtractProp(self.WorkflowStateJson, ElsaBrainCellBridgeService.PropSeat) ?? string.Empty, StringComparison.Ordinal))
            return false;

        var cur = self.ParentWorkflowInstanceId;
        var seen = new HashSet<string>(StringComparer.Ordinal) { id };
        while (!string.IsNullOrEmpty(cur) && seen.Add(cur))
        {
            if (string.Equals(cur, rootId, StringComparison.Ordinal)) return true;
            if (!rowById.TryGetValue(cur, out var p)) return false;
            cur = p.ParentWorkflowInstanceId;
        }
        return false;
    }

    private static bool HasUnreadableDirectiveOrStep(string stateJson)
    {
        using var doc = JsonDocument.Parse(stateJson);
        if (!doc.RootElement.TryGetProperty("properties", out var props)
            || !props.TryGetProperty(DesktopStepMailbox.DirectiveProperty, out var dirProp))
            return false;
        var raw = dirProp.ValueKind == JsonValueKind.String ? dirProp.GetString() : dirProp.GetRawText();
        if (string.IsNullOrWhiteSpace(raw)) return false;
        DesktopStepDirective? dir;
        try { dir = JsonSerializer.Deserialize<DesktopStepDirective>(raw, DesktopStepMailbox.Json); }
        catch (JsonException) { return true; }
        if (dir is null) return true;
        if (dir.Kind == DesktopDirectiveKinds.Execute && !string.IsNullOrEmpty(dir.StepJson))
        {
            try { using var _ = JsonDocument.Parse(dir.StepJson); }
            catch (JsonException) { return true; }
        }
        return false;
    }

    private static string? ExtractProp(string stateJson, string key)
    {
        using var doc = JsonDocument.Parse(stateJson);
        if (!doc.RootElement.TryGetProperty("properties", out var props)
            || !props.TryGetProperty(key, out var val))
            return null;
        return val.ValueKind == JsonValueKind.String ? val.GetString() : val.ToString();
    }

    private static string Describe(OperationOutcome op)
    {
        var parts = new List<string>();
        if (op.Ended.Count > 0)
        {
            var grouped = op.Ended.Values.GroupBy(v => v).OrderBy(g => g.Key, StringComparer.Ordinal)
                .Select(g => $"{g.Count()} {g.Key}");
            parts.Add($"ended({string.Join(", ", grouped)})");
        }
        if (op.DeletedIds.Count > 0) parts.Add($"deleted({op.DeletedIds.Count})");
        if (parts.Count == 0) parts.Add("none");
        if (!string.IsNullOrEmpty(op.ErrorType)) parts.Add($"err={op.ErrorType}");
        return string.Join(" ", parts);
    }
}
