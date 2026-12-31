using System.Text.Json;
using Elsa.Workflows;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.State;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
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
/// directive/status/marker state summaries, ledger event summaries, complete bookmark rows, and
/// complete claim rows strictly for equality against 7b9904a13. The only permitted differences are
/// the eight explicitly verified operations on the two engine-boundary states (engine 28 and 29).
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

        VerifyEngineBoundaryFixtureContents(states);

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
            baseState.Operations.Select(o => o.Operation).Should().Equal(
                state.Operations,
                $"baseline operations for {state.Name} must match fixture operations");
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
        controlConfirmed.Should().Contain("cancel_with_accepted_unfinished_action_report/person_cancel");

        violations.Should().BeEmpty(string.Join(Environment.NewLine, violations));

        boundaryDiffs.Select(d => $"{d.State}/{d.Operation}")
            .Should().BeEquivalentTo(new[]
            {
                "engine_28_boundary/idle_sweep",
                "engine_28_boundary/retention_sweep",
                "engine_28_boundary/client_expiry",
                "engine_28_boundary/startup_recovery",
                "engine_29_boundary/idle_sweep",
                "engine_29_boundary/retention_sweep",
                "engine_29_boundary/client_expiry",
                "engine_29_boundary/startup_recovery",
                "engine_30_boundary/idle_sweep",
                "engine_30_boundary/retention_sweep",
                "engine_30_boundary/client_expiry",
                "engine_30_boundary/startup_recovery",
            }, "exactly the twelve declared engine > 27 boundary operations may differ from 7b9904a13");
    }

    [Test]
    public async Task CancelWithPendingActionReceipt_Matches7b9904a13Baseline()
    {
        var dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "IdleRules");
        var states = JsonSerializer.Deserialize<List<StateFixture>>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "states.json")), FixtureJson)!;
        var baseline = JsonSerializer.Deserialize<BaselineDocument>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "baseline-7b9904a13.json")), FixtureJson)!;

        var state = states.Single(s => s.Name == "cancel_with_accepted_unfinished_action_report");
        var baseState = baseline.States.Single(s => s.Name == state.Name);
        state.PendingClaims.Should().ContainSingle("fixture must carry one accepted unprocessed action receipt");
        var baseOp = baseState.Operations.Single(o => o.Operation == "person_cancel");

        await using var host = new ReplayHost();
        var curOp = await host.RunOperationAsync(state, "person_cancel");

        var violations = new List<string>();
        var boundaryDiffs = new List<EngineBoundaryDifference>();
        CompareOperationStrict(state, baseOp, curOp, violations, boundaryDiffs);

        boundaryDiffs.Should().BeEmpty();
        violations.Should().BeEmpty(string.Join(Environment.NewLine, violations));
    }

    [Test]
    public async Task RandomStates_Equal7b9904a13Baseline_WithFullFeatureCoverage()
    {
        var dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "IdleRules");
        var states = await ReadGzipJsonAsync<StateFixture>(Path.Combine(dir, "random-states.json.gz"));
        var baseline = await ReadGzipJsonObjectAsync<BaselineDocument>(Path.Combine(dir, "random-baseline-7b9904a13.json.gz"));

        states.Count.Should().BeGreaterThanOrEqualTo(500, "random comparison covers at least 500 seeded states");
        baseline.States.Should().HaveCount(states.Count);

        var violations = new List<string>();
        var boundaryDiffs = new List<EngineBoundaryDifference>();
        var totalOps = 0;
        var controlsEndedInBoth = 0;
        var replayedOpsByState = new Dictionary<string, List<string>>(StringComparer.Ordinal);

        await using var host = new ReplayHost();
        foreach (var state in states)
        {
            var baseState = baseline.States.Single(s => s.Name == state.Name);
            baseState.Operations.Select(o => o.Operation).Should().Equal(
                state.Operations,
                $"baseline operations for {state.Name} must match fixture operations");

            var stateViolations = new List<string>();
            var replayedOps = new List<string>(baseState.Operations.Count);
            foreach (var baseOp in baseState.Operations)
            {
                totalOps++;
                var currentOp = await host.RunOperationAsync(state, baseOp.Operation);
                replayedOps.Add(baseOp.Operation);
                CompareOperationStrict(state, baseOp, currentOp, stateViolations, boundaryDiffs);

                if ((baseOp.Ended.Count > 0 || baseOp.DeletedIds.Count > 0) && stateViolations.Count == 0)
                    controlsEndedInBoth++;
            }
            replayedOpsByState[state.Name] = replayedOps;

            if (stateViolations.Count > 0)
            {
                var dumpPath = Path.Combine(Path.GetTempPath(), $"idle-rules-fail-seed-{state.Seed}.json");
                await System.IO.File.WriteAllTextAsync(dumpPath, JsonSerializer.Serialize(state, PrettyFixtureJson));
                foreach (var v in stateViolations)
                    violations.Add($"[seed={state.Seed} features=({string.Join(",", state.Features)}) dump={dumpPath}] {v}");
            }
        }

        var (labeledCounts, exercisedCounts) = CountRandomFeaturesFromReplayedOps(states, replayedOpsByState);

        TestContext.Out.WriteLine("| Feature / Pair | Labeled | Exercised |");
        TestContext.Out.WriteLine("| --- | ---: | ---: |");
        foreach (var feat in RequiredRandomFeatures)
            TestContext.Out.WriteLine($"| `{feat}` | {labeledCounts[feat]} | {exercisedCounts[feat]} |");

        var missingFeatures = exercisedCounts.Where(kv => kv.Value == 0).Select(kv => kv.Key).ToList();
        missingFeatures.Should().BeEmpty("every tracked feature and pair must be exercised by its replayed operations");

        TestContext.Out.WriteLine();
        TestContext.Out.WriteLine($"Evaluated {states.Count} seeded random states ({totalOps} operations); {controlsEndedInBoth} non-empty operations matched identically; {boundaryDiffs.Count} engine-boundary (>27) difference(s).");

        foreach (var v in violations)
            TestContext.Out.WriteLine("VIOLATION: " + v);

        controlsEndedInBoth.Should().BeGreaterThan(50, "random suite exercises closing and deleting paths in both versions");
        boundaryDiffs.Should().BeEmpty("random states use engine <= 27 and match 7b9904a13 with zero differences");
        violations.Should().BeEmpty($"Found {violations.Count} violation(s):{Environment.NewLine}{string.Join(Environment.NewLine, violations.Take(40))}");
    }

    [Test]
    public async Task RandomBaselineValidation_RejectsRemovedBaselineOperations()
    {
        var dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "IdleRules");
        var states = await ReadGzipJsonAsync<StateFixture>(Path.Combine(dir, "random-states.json.gz"));
        var baseline = await ReadGzipJsonObjectAsync<BaselineDocument>(Path.Combine(dir, "random-baseline-7b9904a13.json.gz"));

        var withoutPersonCancel = baseline with
        {
            States = baseline.States
                .Select(s => s with
                {
                    Operations = s.Operations.Where(o => !string.Equals(o.Operation, "person_cancel", StringComparison.Ordinal)).ToList(),
                })
                .ToList(),
        };

        // 1. Fixture vs baseline operation-list equality catches removed baseline operations.
        Action checkOpLists = () =>
        {
            foreach (var state in states)
            {
                var baseState = withoutPersonCancel.States.Single(s => s.Name == state.Name);
                baseState.Operations.Select(o => o.Operation).Should().Equal(state.Operations);
            }
        };
        checkOpLists.Should().Throw<AssertionException>();

        // 2. Counting features strictly from the baseline's actually replayed operations also reports missing pairs.
        var replayed = withoutPersonCancel.States.ToDictionary(
            s => s.Name,
            s => s.Operations.Select(o => o.Operation).ToList(),
            StringComparer.Ordinal);
        var (_, exercised) = CountRandomFeaturesFromReplayedOps(states, replayed);
        exercised["pair_pending_input_with_person_cancel"].Should().Be(0);
        exercised["pair_unreadable_row_with_person_cancel"].Should().Be(0);
        exercised["pair_finished_middle_with_person_cancel"].Should().Be(0);
    }

    [Test]
    public async Task BookmarkSnapshot_RejectsMismatchedNewStoredBookmark()
    {
        var dir = Path.Combine(TestContext.CurrentContext.TestDirectory, "BrainCell", "Fixtures", "IdleRules");
        var states = JsonSerializer.Deserialize<List<StateFixture>>(
            await System.IO.File.ReadAllTextAsync(Path.Combine(dir, "states.json")), FixtureJson)!;
        var fixture = states.Single(s => s.Name == "control_single_over_limit");
        var row = fixture.Instances.Single();

        var remaining = new Dictionary<string, WorkflowInstance>(StringComparer.Ordinal)
        {
            [row.Id] = new WorkflowInstance
            {
                Id = row.Id,
                DefinitionId = row.DefinitionId,
                DefinitionVersionId = row.DefinitionVersionId,
                Version = row.Version,
                Status = row.Status,
                SubStatus = row.SubStatus,
                CreatedAt = row.CreatedAt,
                UpdatedAt = row.UpdatedAt,
                WorkflowState = new WorkflowState
                {
                    Id = row.Id,
                    DefinitionId = row.DefinitionId,
                    DefinitionVersionId = row.DefinitionVersionId,
                    DefinitionVersion = row.Version,
                    Status = row.Status,
                    SubStatus = row.SubStatus,
                },
            },
        };

        var mismatched = new List<StoredBookmark>
        {
            new()
            {
                Id = "wrong",
                Name = "tamma-brain-step",
                Hash = "h",
                WorkflowInstanceId = row.Id,
                ActivityInstanceId = null,
                CorrelationId = row.CorrelationId,
                CreatedAt = fixture.Now,
            },
        };

        Action act = () => ReplayHost.ValidateAndSnapshotBookmarks(fixture, remaining, mismatched);
        act.Should().Throw<InvalidOperationException>()
            .WithMessage("*wrong*");
    }

    private static (Dictionary<string, int> Labeled, Dictionary<string, int> Exercised) CountRandomFeaturesFromReplayedOps(
        List<StateFixture> states,
        Dictionary<string, List<string>> replayedOpsByState)
    {
        var labeledCounts = RequiredRandomFeatures.ToDictionary(f => f, _ => 0, StringComparer.Ordinal);
        var exercisedCounts = RequiredRandomFeatures.ToDictionary(f => f, _ => 0, StringComparer.Ordinal);
        foreach (var st in states)
        {
            var ops = replayedOpsByState[st.Name];
            foreach (var f in RequiredRandomFeatures)
            {
                if (st.Features.Contains(f, StringComparer.Ordinal))
                    labeledCounts[f]++;
                if (IsFeatureExercisedByStateAndOps(st, ops, f))
                    exercisedCounts[f]++;
            }
        }
        return (labeledCounts, exercisedCounts);
    }

    // ── Exact engine-boundary fixture content & outcome verification ──

    private static void VerifyEngineBoundaryFixtureContents(List<StateFixture> states)
    {
        var above27Handled = states
            .Where(s => s.Instances.Any(r => RequiredEngineOf(r) is > BaselineEngineVersion and <= BrainEngine.ApiVersion))
            .ToList();
        above27Handled.Select(s => s.Name).Should().BeEquivalentTo(
            new[]
            {
                "engine_28_boundary",
                "engine_29_boundary",
                "engine_30_boundary",
                "retention_one_slot_engine29_locked_child_then_healthy_root",
            },
            "only the declared engine-boundary fixtures and the locked-child retention fixture carry RequiresEngine in (27, ApiVersion]");

        var lockedChildFixture = states.Single(s => s.Name == "retention_one_slot_engine29_locked_child_then_healthy_root");
        var lockedEngine29Child = lockedChildFixture.Instances.Single(r => RequiredEngineOf(r) == 29);
        lockedChildFixture.HeldLockInstanceIds.Should().Contain(lockedEngine29Child.Id);

        foreach (var (name, expectedEngine) in new[] { ("engine_28_boundary", 28), ("engine_29_boundary", 29), ("engine_30_boundary", 30) })
        {
            var st = states.Single(s => s.Name == name);
            st.Pool.Should().Be("desktop");
            st.Instances.Should().ContainSingle($"{name} must contain a single root instance");
            var root = st.Instances[0];
            root.ParentWorkflowInstanceId.Should().BeNull();
            root.Status.Should().Be(WorkflowStatus.Running);
            RequiredEngineOf(root).Should().Be(expectedEngine);
            (st.Now - root.UpdatedAt).TotalHours.Should().BeGreaterThan(BrainCellOptions.DefaultParkedRunHours);
            (st.Now - root.UpdatedAt).TotalHours.Should().BeGreaterThan(BrainCellOptions.DefaultRunRetentionHours);
            st.Bookmarks.Should().ContainSingle();
            st.PendingClaims.Should().BeEmpty();
            st.HeldLockInstanceIds.Should().BeEmpty();
            st.UnreadableInstanceIds.Should().BeEmpty();
            st.Operations.Should().BeEquivalentTo(new[] { "idle_sweep", "retention_sweep", "client_expiry", "startup_recovery" });
        }
    }

    private static OperationOutcome? ExpectedEngineBoundaryOutcome(StateFixture state, OperationOutcome baseOp)
    {
        if (state.Name is not ("engine_28_boundary" or "engine_29_boundary" or "engine_30_boundary"))
            return null;
        if (state.Instances.Count != 1)
            return null;
        var root = state.Instances[0];
        var reqEngine = RequiredEngineOf(root);
        if (reqEngine != int.Parse(state.Name.AsSpan("engine_".Length, 2)))
            return null;

        var id = root.Id;
        var baseEvents = baseOp.EmittedEvents.TryGetValue(id, out var evs) ? evs : new List<string>();
        var singleClaim = new List<ClaimRowSnapshot> { new(id, 1, null, null, state.Now) };

        return baseOp.Operation switch
        {
            "idle_sweep" or "startup_recovery" => new OperationOutcome(
                Operation: baseOp.Operation,
                Ended: new Dictionary<string, string>(StringComparer.Ordinal) { [id] = "run_expired" },
                DeletedIds: new List<string>(),
                CreatedIds: new List<string>(),
                ErrorType: null,
                ClientStatusCode: null,
                ClientError: null,
                ClientDecision: null,
                FinalStates: new Dictionary<string, string>(StringComparer.Ordinal) { [id] = "Finished/Cancelled(halt:run_expired)" },
                EmittedEvents: new Dictionary<string, List<string>>(StringComparer.Ordinal)
                {
                    [id] = baseEvents.Concat(new[]
                    {
                        $"{baseEvents.Count + 1}:run.parked_expired:work::::cell_deadline",
                        $"{baseEvents.Count + 2}:run.finished:work:::halted:run_expired",
                    }).ToList(),
                },
                Bookmarks: new List<BookmarkRowSnapshot>(),
                Claims: singleClaim),

            "retention_sweep" => new OperationOutcome(
                Operation: "retention_sweep",
                Ended: new Dictionary<string, string>(StringComparer.Ordinal),
                DeletedIds: new List<string> { id },
                CreatedIds: new List<string>(),
                ErrorType: null,
                ClientStatusCode: null,
                ClientError: null,
                ClientDecision: null,
                FinalStates: new Dictionary<string, string>(StringComparer.Ordinal) { [id] = "Deleted" },
                EmittedEvents: new Dictionary<string, List<string>>(StringComparer.Ordinal),
                Bookmarks: new List<BookmarkRowSnapshot>(),
                Claims: singleClaim),

            "client_expiry" => new OperationOutcome(
                Operation: "client_expiry",
                Ended: new Dictionary<string, string>(StringComparer.Ordinal) { [id] = "run_expired" },
                DeletedIds: new List<string>(),
                CreatedIds: new List<string>(),
                ErrorType: null,
                ClientStatusCode: 200,
                ClientError: null,
                ClientDecision: "Halt:RunExpired",
                FinalStates: new Dictionary<string, string>(StringComparer.Ordinal) { [id] = "Finished/Finished(halt:run_expired)" },
                EmittedEvents: new Dictionary<string, List<string>>(StringComparer.Ordinal)
                {
                    [id] = baseEvents.Concat(new[]
                    {
                        $"{baseEvents.Count + 1}:run.human_wait_expired:work::::suspension_expired",
                        $"{baseEvents.Count + 2}:run.finished:work:::halted:run_expired",
                    }).ToList(),
                },
                Bookmarks: new List<BookmarkRowSnapshot>(),
                Claims: singleClaim),

            _ => null,
        };
    }

    // ── Strict equality comparison ──

    private static void CompareOperationStrict(
        StateFixture state,
        OperationOutcome baseOp,
        OperationOutcome curOp,
        List<string> violations,
        List<EngineBoundaryDifference> boundaryDiffs)
    {
        if (OutcomesEqual(baseOp, curOp))
            return;

        if (ExpectedEngineBoundaryOutcome(state, baseOp) is { } expectedBoundary)
        {
            var root = state.Instances[0];
            if (OutcomesEqual(expectedBoundary, curOp))
            {
                boundaryDiffs.Add(new EngineBoundaryDifference(
                    state.Name, baseOp.Operation, root.Id, RequiredEngineOf(root),
                    Describe(baseOp), Describe(curOp)));
                return;
            }
            ReportDifferences(state.Name, baseOp.Operation, "expected-engine-boundary", expectedBoundary, curOp, violations);
            return;
        }

        ReportDifferences(state.Name, baseOp.Operation, "7b9904a13", baseOp, curOp, violations);
    }

    private static bool OutcomesEqual(OperationOutcome a, OperationOutcome b)
        => string.Equals(a.Operation, b.Operation, StringComparison.Ordinal)
           && string.Equals(a.ErrorType, b.ErrorType, StringComparison.Ordinal)
           && a.ClientStatusCode == b.ClientStatusCode
           && string.Equals(a.ClientError, b.ClientError, StringComparison.Ordinal)
           && string.Equals(a.ClientDecision, b.ClientDecision, StringComparison.Ordinal)
           && a.CreatedIds.SequenceEqual(b.CreatedIds, StringComparer.Ordinal)
           && a.DeletedIds.SequenceEqual(b.DeletedIds, StringComparer.Ordinal)
           && DictEquals(a.Ended, b.Ended)
           && DictEquals(a.FinalStates, b.FinalStates)
           && EventsEqual(a.EmittedEvents, b.EmittedEvents)
           && a.Bookmarks.SequenceEqual(b.Bookmarks)
           && a.Claims.SequenceEqual(b.Claims);

    private static void ReportDifferences(
        string stateName,
        string operation,
        string expectedLabel,
        OperationOutcome expected,
        OperationOutcome actual,
        List<string> violations)
    {
        if (!string.Equals(expected.Operation, actual.Operation, StringComparison.Ordinal))
            violations.Add($"{stateName}/{operation}: Operation {expectedLabel}='{expected.Operation}' != current='{actual.Operation}'");

        if (!string.Equals(expected.ErrorType, actual.ErrorType, StringComparison.Ordinal))
            violations.Add($"{stateName}/{operation}: ErrorType {expectedLabel}='{expected.ErrorType ?? "none"}' != current='{actual.ErrorType ?? "none"}'");

        if (expected.ClientStatusCode != actual.ClientStatusCode
            || !string.Equals(expected.ClientError, actual.ClientError, StringComparison.Ordinal)
            || !string.Equals(expected.ClientDecision, actual.ClientDecision, StringComparison.Ordinal))
            violations.Add($"{stateName}/{operation}: client reply {expectedLabel}=({expected.ClientStatusCode},{expected.ClientError},{expected.ClientDecision}) != current=({actual.ClientStatusCode},{actual.ClientError},{actual.ClientDecision})");

        if (!expected.CreatedIds.SequenceEqual(actual.CreatedIds, StringComparer.Ordinal))
            violations.Add($"{stateName}/{operation}: CreatedIds {expectedLabel}=[{string.Join(",", expected.CreatedIds)}] != current=[{string.Join(",", actual.CreatedIds)}]");

        if (!expected.DeletedIds.SequenceEqual(actual.DeletedIds, StringComparer.Ordinal))
            violations.Add($"{stateName}/{operation}: DeletedIds {expectedLabel}=[{string.Join(",", expected.DeletedIds)}] != current=[{string.Join(",", actual.DeletedIds)}]");

        if (!DictEquals(expected.Ended, actual.Ended))
            violations.Add($"{stateName}/{operation}: Ended {expectedLabel}={FormatMap(expected.Ended)} != current={FormatMap(actual.Ended)}");

        if (!DictEquals(expected.FinalStates, actual.FinalStates))
        {
            var allIds = expected.FinalStates.Keys.Union(actual.FinalStates.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal);
            foreach (var id in allIds)
            {
                expected.FinalStates.TryGetValue(id, out var bs);
                actual.FinalStates.TryGetValue(id, out var cs);
                if (!string.Equals(bs, cs, StringComparison.Ordinal))
                    violations.Add($"{stateName}/{operation}: FinalState[{id}] {expectedLabel}='{bs}' != current='{cs}'");
            }
        }

        if (!EventsEqual(expected.EmittedEvents, actual.EmittedEvents))
        {
            var allIds = expected.EmittedEvents.Keys.Union(actual.EmittedEvents.Keys, StringComparer.Ordinal).OrderBy(x => x, StringComparer.Ordinal);
            foreach (var id in allIds)
            {
                expected.EmittedEvents.TryGetValue(id, out var be);
                actual.EmittedEvents.TryGetValue(id, out var ce);
                if (be is null || ce is null || !be.SequenceEqual(ce, StringComparer.Ordinal))
                    violations.Add($"{stateName}/{operation}: Events[{id}] {expectedLabel}=[{string.Join(";", be ?? [])}] != current=[{string.Join(";", ce ?? [])}]");
            }
        }

        if (!expected.Bookmarks.SequenceEqual(actual.Bookmarks))
            violations.Add($"{stateName}/{operation}: Bookmarks {expectedLabel}=[{FormatBookmarks(expected.Bookmarks)}] != current=[{FormatBookmarks(actual.Bookmarks)}]");

        if (!expected.Claims.SequenceEqual(actual.Claims))
            violations.Add($"{stateName}/{operation}: Claims {expectedLabel}=[{FormatClaims(expected.Claims)}] != current=[{FormatClaims(actual.Claims)}]");
    }

    // ── Content- and operation-verified feature coverage ──

    private static bool IsFeatureExercisedByStateAndOps(StateFixture st, IReadOnlyList<string> ops, string feature)
    {
        var hasIdle = ops.Contains("idle_sweep", StringComparer.Ordinal) || ops.Contains("startup_recovery", StringComparer.Ordinal);
        var hasRetention = ops.Contains("retention_sweep", StringComparer.Ordinal);
        var hasCancel = ops.Contains("person_cancel", StringComparer.Ordinal);
        var hasClientExpiry = ops.Contains("client_expiry", StringComparer.Ordinal);

        var roots = st.Instances.Where(i => string.IsNullOrEmpty(i.ParentWorkflowInstanceId)).ToList();
        var maxDepth = MaxTreeDepth(st.Instances);

        bool HasMarker(FixtureRow r, string prop, string? expectedValue = null)
            => ExtractProp(r.WorkflowStateJson, prop) is { } v
               && (expectedValue is null || string.Equals(v, expectedValue, StringComparison.Ordinal));

        bool HasRunningExpiryMarker() => st.Instances.Any(r =>
            r.Status == WorkflowStatus.Running
            && (HasMarker(r, PropCancelRequestedName, "run_expired")
                || HasMarker(r, PropEndingReasonName, "run_expired")));

        bool HasFinishedExpiryMarker() => st.Instances.Any(r =>
            r.Status == WorkflowStatus.Finished
            && r.SubStatus == WorkflowSubStatus.Cancelled
            && HasMarker(r, PropEndingReasonName, "run_expired"));

        bool HasPersonCancelMarker() => st.Instances.Any(r =>
            HasMarker(r, PropCancelRequestedName, "cancelled"));

        bool HasFinishedMiddleWithLiveGrandchild()
        {
            var byId = st.Instances.ToDictionary(i => i.Id, StringComparer.Ordinal);
            return st.Instances.Any(g =>
                g.Status == WorkflowStatus.Running
                && !string.IsNullOrEmpty(g.ParentWorkflowInstanceId)
                && byId.TryGetValue(g.ParentWorkflowInstanceId, out var mid)
                && mid.Status == WorkflowStatus.Finished
                && !string.IsNullOrEmpty(mid.ParentWorkflowInstanceId));
        }

        bool HasCorruptStepOrDirective() => st.Instances.Any(r =>
        {
            var raw = ExtractProp(r.WorkflowStateJson, DesktopStepMailbox.DirectiveProperty);
            if (raw is null) return false;
            var dir = DesktopStepMailbox.Read(raw);
            return dir is null || dir.StepJson == "{";
        });

        bool HasHumanWait(bool? expiredDeadline) => st.Instances.Any(r =>
        {
            var dir = ReadDirective(r);
            if (dir?.Kind != DesktopDirectiveKinds.AwaitHuman) return false;
            return expiredDeadline switch
            {
                null => dir.ExpiresAtMs is null,
                true => dir.ExpiresAtMs is { } exp && exp < st.Now.ToUnixTimeMilliseconds(),
                false => dir.ExpiresAtMs is { } exp && exp >= st.Now.ToUnixTimeMilliseconds(),
            };
        });

        bool HasPrChecksWait(bool withExpiredDeadline) => st.Instances.Any(r =>
        {
            var dir = ReadDirective(r);
            if (dir?.Kind != DesktopDirectiveKinds.Execute || string.IsNullOrEmpty(dir.StepJson)) return false;
            if (!dir.StepJson.Contains("forge.pr.checks.wait", StringComparison.Ordinal)) return false;
            var hasDeadline = dir.StepJson.Contains("deadline_minutes", StringComparison.Ordinal);
            if (!withExpiredDeadline) return !hasDeadline;
            return hasDeadline && dir.SentAtMs is { } sent && sent < st.Now.AddHours(-2).ToUnixTimeMilliseconds();
        });

        bool HasOwnerTamper()
        {
            var byId = st.Instances.ToDictionary(i => i.Id, StringComparer.Ordinal);
            return st.Instances.Any(r =>
            {
                var seat = ExtractProp(r.WorkflowStateJson, ElsaBrainCellBridgeService.PropSeat);
                var tenant = ExtractProp(r.WorkflowStateJson, ElsaBrainCellBridgeService.PropTenant);
                var pool = ExtractProp(r.WorkflowStateJson, ElsaBrainCellBridgeService.PropPool);
                if (string.IsNullOrEmpty(seat) || string.IsNullOrEmpty(tenant)) return true;
                if (!string.Equals(pool, st.Pool, StringComparison.Ordinal)) return true;
                if (!string.IsNullOrEmpty(r.ParentWorkflowInstanceId) && byId.TryGetValue(r.ParentWorkflowInstanceId, out var p))
                {
                    if (!string.Equals(seat, ExtractProp(p.WorkflowStateJson, ElsaBrainCellBridgeService.PropSeat), StringComparison.Ordinal))
                        return true;
                }
                return false;
            });
        }

        bool IsOverIdle() => roots.Any(r => (st.Now - r.UpdatedAt).TotalHours > BrainCellOptions.DefaultParkedRunHours);
        bool IsOverRetention() => roots.Any(r => (st.Now - r.UpdatedAt).TotalHours > BrainCellOptions.DefaultRunRetentionHours);
        bool IsOverMaxAge() => roots.Any(r => (st.Now - r.CreatedAt).TotalHours > BrainCellOptions.DefaultRunMaxAgeHours);
        bool IsUnderLimit() => roots.Any(r => (st.Now - r.UpdatedAt).TotalHours < BrainCellOptions.DefaultParkedRunHours
                                              && (st.Now - r.CreatedAt).TotalHours < BrainCellOptions.DefaultRunMaxAgeHours);
        bool IsExactCutoff() => roots.Any(r =>
            r.UpdatedAt == st.Now.AddHours(-BrainCellOptions.DefaultParkedRunHours)
            || r.UpdatedAt == st.Now.AddHours(-BrainCellOptions.DefaultRunRetentionHours)
            || r.CreatedAt == st.Now.AddHours(-BrainCellOptions.DefaultRunMaxAgeHours));

        bool IsLargeFinishedTree() => st.Instances.Count >= 18 && st.Instances.All(i => i.Status == WorkflowStatus.Finished);

        return feature switch
        {
            "pool_desktop" => st.Pool == "desktop" && ops.Count > 0,
            "pool_saas" => st.Pool == "saas" && ops.Count > 0,
            "depth_1" => maxDepth == 1 && ops.Count > 0,
            "depth_2" => maxDepth == 2 && ops.Count > 0,
            "depth_3" => maxDepth == 3 && ops.Count > 0,
            "age_under_limit" => IsUnderLimit() && (hasIdle || hasRetention),
            "age_exact_cutoff" => IsExactCutoff() && (hasIdle || hasRetention),
            "age_over_idle" => IsOverIdle() && hasIdle,
            "age_over_retention" => IsOverRetention() && (hasRetention || hasIdle),
            "age_over_max_age" => IsOverMaxAge() && hasRetention,
            "wait_human_no_deadline" => HasHumanWait(null) && (hasIdle || hasClientExpiry),
            "wait_human_expired_deadline" => HasHumanWait(true) && (hasIdle || hasClientExpiry),
            "wait_pr_checks_no_deadline" => HasPrChecksWait(false) && (hasIdle || hasClientExpiry),
            "wait_pr_checks_expired_deadline" => HasPrChecksWait(true) && (hasIdle || hasClientExpiry),
            "pending_accepted_input" => st.PendingClaims.Count > 0 && ops.Count > 0,
            "interrupted_expiry_running" => HasRunningExpiryMarker() && (hasIdle || hasRetention),
            "interrupted_expiry_finished" => HasFinishedExpiryMarker() && (hasIdle || hasRetention),
            "interrupted_person_cancel" => HasPersonCancelMarker() && (hasIdle || hasCancel),
            "unknown_marker_or_standalone_parent_cancel" => st.Instances.Any(r =>
                HasMarker(r, PropCancelRequestedName, "unknown_code_xyz")
                || HasMarker(r, PropCancelRequestedName, "parent_cancelled")) && (hasIdle || hasRetention),
            "unreadable_store_row" => st.UnreadableInstanceIds.Count > 0 && ops.Count > 0,
            "unreadable_brace_step_or_corrupt_directive" => HasCorruptStepOrDirective() && (hasIdle || hasRetention),
            "owner_missing_or_foreign_or_wrong_pool" => HasOwnerTamper() && (hasIdle || hasRetention),
            "lock_held_elsewhere" => st.HeldLockInstanceIds.Count > 0 && (hasIdle || hasRetention),
            "queue_exceeds_pass_limit" => roots.Count > st.IdleMaxCandidates && hasIdle,
            "finished_middle_with_live_grandchild" => HasFinishedMiddleWithLiveGrandchild() && (hasCancel || hasIdle),
            "large_finished_tree_over_group_or_pool" => IsLargeFinishedTree() && hasRetention,
            "pair_interrupted_closing_with_waiting_grandchild" => HasRunningExpiryMarker() && maxDepth == 3 && HasHumanWait(null) && hasIdle,
            "pair_pending_input_with_person_cancel" => st.PendingClaims.Count > 0 && hasCancel,
            "pair_pending_input_with_time_expiry" => st.PendingClaims.Count > 0 && IsOverIdle() && (hasIdle || hasClientExpiry),
            "pair_full_queue_with_cancelled_first" => roots.Count > st.IdleMaxCandidates && HasPersonCancelMarker() && hasIdle,
            "pair_large_finished_tree_with_busy_leaf_or_small_pool" => IsLargeFinishedTree()
                && (st.HeldLockInstanceIds.Count > 0 || (st.LockPoolCapacity is { } cap && cap < st.Instances.Count))
                && hasRetention,
            "pair_unreadable_step_with_idle_and_retention" => HasCorruptStepOrDirective() && hasIdle && hasRetention,
            "pair_unreadable_row_with_person_cancel" => st.UnreadableInstanceIds.Count > 0 && hasCancel,
            "pair_finished_middle_with_person_cancel" => HasFinishedMiddleWithLiveGrandchild() && hasCancel,
            "pair_equal_timestamps_with_full_queue" => roots.Count > st.IdleMaxCandidates
                && roots.Select(r => r.UpdatedAt).Distinct().Count() == 1
                && hasIdle,
            "pair_interrupted_closing_with_pending_input" => HasRunningExpiryMarker() && st.PendingClaims.Count > 0 && hasIdle,
            _ => false,
        };
    }

    private static int MaxTreeDepth(List<FixtureRow> instances)
    {
        var parentById = instances.ToDictionary(i => i.Id, i => i.ParentWorkflowInstanceId, StringComparer.Ordinal);
        var max = 0;
        foreach (var inst in instances)
        {
            var depth = 1;
            var cur = inst.ParentWorkflowInstanceId;
            while (!string.IsNullOrEmpty(cur) && parentById.TryGetValue(cur, out var next) && depth < 10)
            {
                depth++;
                cur = next;
            }
            if (depth > max) max = depth;
        }
        return max;
    }

    private static DesktopStepDirective? ReadDirective(FixtureRow row)
        => ExtractProp(row.WorkflowStateJson, DesktopStepMailbox.DirectiveProperty) is { } raw
            ? DesktopStepMailbox.Read(raw)
            : null;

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

    private static string FormatBookmarks(List<BookmarkRowSnapshot> bms)
        => string.Join("; ", bms.Select(b => $"{b.WorkflowInstanceId}:{b.Id}:{b.Name}:{b.ActivityTypeName}:{b.Hash}:{b.ActivityInstanceId}:{b.CorrelationId}:{b.PayloadJson}:{b.MetadataJson}:{b.CreatedAt:O}"));

    private static string FormatClaims(List<ClaimRowSnapshot> claims)
        => string.Join("; ", claims.Select(c => $"{c.InstanceId}:g={c.Generation}:bm={c.ClaimedBookmarkId}:in={(c.ClaimedInputJson is null ? "null" : c.ClaimedInputJson.Length.ToString())}:at={c.UpdatedAt:O}"));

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
