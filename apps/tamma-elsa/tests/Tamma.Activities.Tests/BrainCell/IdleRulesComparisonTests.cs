using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.IdleRulesBaselineRecorderTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Replays checked-in hand-picked states and 550 deterministic seeded random states recorded
/// directly from commit 7b9904a13 through the current engine across idle sweep, retention sweep,
/// client-reported expiry, person cancel, and real startup recovery.
///
/// Compares ended ids and reasons, deleted ids, created ids, error type, client status/error/decision,
/// final states, and emitted ledger events strictly for equality against 7b9904a13. The only permitted
/// difference is the engine boundary for runs requiring an engine version above 27 (7b9904a13 was
/// engine 27; this branch is engine 29).
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public sealed class IdleRulesComparisonTests
{
    private const int BaselineEngineVersion = 27;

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

    private sealed record EngineBoundaryDifference(
        string State,
        string Operation,
        string InstanceId,
        int RequiredEngine,
        string OldOutcome,
        string NewOutcome);

    [Test]
    public async Task SharedStates_Equal7b9904a13Baseline_ExceptEngineBoundaryAbove27()
    {
        var dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "IdleRules");
        var states = JsonSerializer.Deserialize<List<StateFixture>>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "states.json")), FixtureJson)!;
        var baseline = JsonSerializer.Deserialize<BaselineDocument>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "baseline-7b9904a13.json")), FixtureJson)!;

        states.Should().NotBeEmpty();
        baseline.States.Should().HaveCount(states.Count);

        var violations = new List<string>();
        var boundaryDiffs = new List<EngineBoundaryDifference>();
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

                CompareOperationStrict(state, baseOp, currentOp, violations, boundaryDiffs);

                if (state.IsControl && (baseOp.Ended.Count > 0 || baseOp.DeletedIds.Count > 0))
                    controlConfirmed.Add($"{state.Name}/{baseOp.Operation}");
            }
        }

        foreach (var line in tableLines)
            TestContext.Out.WriteLine(line);

        TestContext.Out.WriteLine();
        TestContext.Out.WriteLine($"Declared engine-boundary (>27) differences ({boundaryDiffs.Count}):");
        foreach (var d in boundaryDiffs)
            TestContext.Out.WriteLine($"  [Engine>{BaselineEngineVersion} req={d.RequiredEngine}] {d.State}/{d.Operation} id={d.InstanceId}: 7b9904a13={d.OldOutcome} -> current={d.NewOutcome}");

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

        boundaryDiffs.Select(d => d.State).Distinct(StringComparer.Ordinal)
            .Should().BeEquivalentTo(new[] { "engine_28_boundary", "engine_29_boundary" },
                "only the declared engine > 27 boundary states may differ from 7b9904a13");

        violations.Should().BeEmpty(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public async Task RandomStates_Equal7b9904a13Baseline_WithFullFeatureCoverage()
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
        var boundaryDiffs = new List<EngineBoundaryDifference>();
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
                CompareOperationStrict(state, baseOp, currentOp, stateViolations, boundaryDiffs);

                if ((baseOp.Ended.Count > 0 || baseOp.DeletedIds.Count > 0) && stateViolations.Count == 0)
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

        TestContext.Out.WriteLine();
        TestContext.Out.WriteLine($"Evaluated {states.Count} seeded random states ({totalOps} operations); {controlsEndedInBoth} non-empty operations matched identically; {boundaryDiffs.Count} engine-boundary (>27) difference(s).");

        foreach (var v in violations)
            TestContext.Out.WriteLine("VIOLATION: " + v);

        controlsEndedInBoth.Should().BeGreaterThan(50, "random suite must actively exercise real closing/deleting paths in both versions");
        boundaryDiffs.Should().BeEmpty("random states use engine <= 27 and must match 7b9904a13 with zero differences");
        violations.Should().BeEmpty($"Found {violations.Count} violation(s):{Environment.NewLine}{string.Join(Environment.NewLine, violations.Take(40))}");
    }

    // ── Strict equality comparison (ONLY Engine > 27 boundary permitted) ──

    private static void CompareOperationStrict(
        StateFixture state,
        OperationOutcome baseOp,
        OperationOutcome curOp,
        List<string> violations,
        List<EngineBoundaryDifference> boundaryDiffs)
    {
        var rowById = state.Instances.ToDictionary(r => r.Id, StringComparer.Ordinal);
        var stateEngineAbove27 = MaxTreeRequiredEngine(rowById);

        // If the state has an instance requiring engine > 27 and <= BrainEngine.ApiVersion (e.g. engine 28 or 29)
        // and the two outcomes differ, permit ONLY that declared engine-boundary state.
        var isExactMatch =
            string.Equals(baseOp.ErrorType, curOp.ErrorType, StringComparison.Ordinal)
            && baseOp.ClientStatusCode == curOp.ClientStatusCode
            && string.Equals(baseOp.ClientError, curOp.ClientError, StringComparison.Ordinal)
            && string.Equals(baseOp.ClientDecision, curOp.ClientDecision, StringComparison.Ordinal)
            && baseOp.CreatedIds.SequenceEqual(curOp.CreatedIds, StringComparer.Ordinal)
            && baseOp.DeletedIds.SequenceEqual(curOp.DeletedIds, StringComparer.Ordinal)
            && DictEquals(baseOp.Ended, curOp.Ended)
            && DictEquals(baseOp.FinalStates, curOp.FinalStates)
            && EventsEqual(baseOp.EmittedEvents, curOp.EmittedEvents);

        if (isExactMatch)
            return;

        if (stateEngineAbove27 is > BaselineEngineVersion and <= BrainEngine.ApiVersion
            && string.Equals(baseOp.ErrorType, curOp.ErrorType, StringComparison.Ordinal))
        {
            var affected = rowById.Values
                .Where(r => RequiredEngineOf(r) > BaselineEngineVersion)
                .Select(r => r.Id)
                .OrderBy(x => x, StringComparer.Ordinal)
                .FirstOrDefault() ?? state.Instances.FirstOrDefault()?.Id ?? "?";
            boundaryDiffs.Add(new EngineBoundaryDifference(
                state.Name, baseOp.Operation, affected, stateEngineAbove27,
                Describe(baseOp), Describe(curOp)));
            return;
        }

        if (!string.Equals(baseOp.ErrorType, curOp.ErrorType, StringComparison.Ordinal))
            violations.Add($"{state.Name}/{baseOp.Operation}: ErrorType 7b9904a13='{baseOp.ErrorType ?? "none"}' != current='{curOp.ErrorType ?? "none"}'");

        if (baseOp.ClientStatusCode != curOp.ClientStatusCode
            || !string.Equals(baseOp.ClientError, curOp.ClientError, StringComparison.Ordinal)
            || !string.Equals(baseOp.ClientDecision, curOp.ClientDecision, StringComparison.Ordinal))
            violations.Add($"{state.Name}/{baseOp.Operation}: client reply 7b9904a13=({baseOp.ClientStatusCode},{baseOp.ClientError},{baseOp.ClientDecision}) != current=({curOp.ClientStatusCode},{curOp.ClientError},{curOp.ClientDecision})");

        if (!baseOp.CreatedIds.SequenceEqual(curOp.CreatedIds, StringComparer.Ordinal))
            violations.Add($"{state.Name}/{baseOp.Operation}: CreatedIds 7b9904a13=[{string.Join(",", baseOp.CreatedIds)}] != current=[{string.Join(",", curOp.CreatedIds)}]");

        if (!baseOp.DeletedIds.SequenceEqual(curOp.DeletedIds, StringComparer.Ordinal))
            violations.Add($"{state.Name}/{baseOp.Operation}: DeletedIds 7b9904a13=[{string.Join(",", baseOp.DeletedIds)}] != current=[{string.Join(",", curOp.DeletedIds)}]");

        if (!DictEquals(baseOp.Ended, curOp.Ended))
            violations.Add($"{state.Name}/{baseOp.Operation}: Ended 7b9904a13={FormatMap(baseOp.Ended)} != current={FormatMap(curOp.Ended)}");

        if (!DictEquals(baseOp.FinalStates, curOp.FinalStates))
        {
            var allIds = baseOp.FinalStates.Keys.Union(curOp.FinalStates.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal);
            foreach (var id in allIds)
            {
                baseOp.FinalStates.TryGetValue(id, out var bs);
                curOp.FinalStates.TryGetValue(id, out var cs);
                if (!string.Equals(bs, cs, StringComparison.Ordinal))
                    violations.Add($"{state.Name}/{baseOp.Operation}: FinalState[{id}] 7b9904a13='{bs}' != current='{cs}'");
            }
        }

        if (!EventsEqual(baseOp.EmittedEvents, curOp.EmittedEvents))
        {
            var allIds = baseOp.EmittedEvents.Keys.Union(curOp.EmittedEvents.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal);
            foreach (var id in allIds)
            {
                baseOp.EmittedEvents.TryGetValue(id, out var be);
                curOp.EmittedEvents.TryGetValue(id, out var ce);
                if (be is null || ce is null || !be.SequenceEqual(ce, StringComparer.Ordinal))
                    violations.Add($"{state.Name}/{baseOp.Operation}: Events[{id}] 7b9904a13=[{string.Join(";", be ?? [])}] != current=[{string.Join(";", ce ?? [])}]");
            }
        }
    }

    private static int MaxTreeRequiredEngine(Dictionary<string, FixtureRow> rowById)
    {
        var max = 1;
        foreach (var row in rowById.Values)
            max = Math.Max(max, RequiredEngineOf(row));
        return max;
    }

    private static int RequiredEngineOf(FixtureRow row)
        => ExtractProp(row.WorkflowStateJson, ElsaBrainCellBridgeService.PropRequiresEngine) is { } s && int.TryParse(s, out var e) ? e : 1;

    private static string? ExtractProp(string stateJson, string key)
    {
        using var doc = JsonDocument.Parse(stateJson);
        if (!doc.RootElement.TryGetProperty("properties", out var props)
            || !props.TryGetProperty(key, out var val))
            return null;
        return val.ValueKind == JsonValueKind.String ? val.GetString() : val.ToString();
    }

    private static bool DictEquals(Dictionary<string, string> a, Dictionary<string, string> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && string.Equals(kv.Value, v, StringComparison.Ordinal));

    private static bool EventsEqual(Dictionary<string, List<string>> a, Dictionary<string, List<string>> b)
        => a.Count == b.Count && a.All(kv => b.TryGetValue(kv.Key, out var v) && kv.Value.SequenceEqual(v, StringComparer.Ordinal));

    private static string FormatMap(Dictionary<string, string> map)
        => "{" + string.Join(", ", map.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{kv.Value}")) + "}";

    private static string Describe(OperationOutcome o)
    {
        var parts = new List<string>();
        if (o.Ended.Count > 0)
            parts.Add("ended={" + string.Join(", ", o.Ended.OrderBy(kv => kv.Key, StringComparer.Ordinal).Select(kv => $"{kv.Key}:{kv.Value}")) + "}");
        if (o.DeletedIds.Count > 0)
            parts.Add("deleted=[" + string.Join(", ", o.DeletedIds) + "]");
        if (o.CreatedIds.Count > 0)
            parts.Add("created=[" + string.Join(", ", o.CreatedIds) + "]");
        if (o.ClientStatusCode is not null)
            parts.Add($"http={o.ClientStatusCode}{(o.ClientError is null ? "" : $":{o.ClientError}")}{(o.ClientDecision is null ? "" : $"/{o.ClientDecision}")}");
        if (!string.IsNullOrEmpty(o.ErrorType))
            parts.Add($"err={o.ErrorType}");
        return parts.Count == 0 ? "none" : string.Join("; ", parts);
    }
}
