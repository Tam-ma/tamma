# Idle Rules Comparison Fixtures

Checked-in stored states and recorded baseline outcomes generated directly from commit `7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9`:

- `states.json`: 49 hand-picked workflow states covering idle cutoffs, retention cutoffs, max-age cutoffs, Desktop & SaaS pools, human waits and PR-checks waits (active and expired deadlines), 1-to-3-level trees, finished intermediates, pending accepted inputs, locks held elsewhere, large finished & active trees, unreadable rows/directives/step JSON, owner variations, Engine 28 boundary, interrupted closings, interrupted cancels, and 501-candidate queues.
- `baseline-7b9904a13.json`: Per-operation, per-instance-id, and per-end-reason outcomes recorded directly from `7b9904a13` across `idle_sweep`, `retention_sweep`, `client_expiry`, `person_cancel`, and real `startup_recovery` (`BrainCellParkedRunService.StartAsync` -> first sweep -> `StopAsync`).
- `random-states.json.gz`: 550 deterministic seeded random states (`seeds 1..550`) covering every tracked single feature and multi-feature pair.
- `random-baseline-7b9904a13.json.gz`: Outcomes of those 550 states recorded directly from `7b9904a13`.

## Regenerating the Baseline from Original `7b9904a13` Source

`IdleRulesBaselineRecorderTests.cs` is self-contained and compiles unmodified on `7b9904a13`:

```bash
git worktree add --detach /tmp/wt-idle-7b9904a 7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9
cp apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/IdleRulesBaselineRecorderTests.cs \
   /tmp/wt-idle-7b9904a/apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/IdleRulesBaselineRecorderTests.cs
IDLE_RULES_RECORD_DIR="$(pwd)/apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/Fixtures/IdleRules" \
  dotnet test /tmp/wt-idle-7b9904a/apps/tamma-elsa/tests/Tamma.Activities.Tests/Tamma.Activities.Tests.csproj \
    --filter "FullyQualifiedName~IdleRulesBaselineRecorderTests.Record_7b9904a13_Baselines" \
    -- NUnit.RunExplicit=true
git worktree remove --force /tmp/wt-idle-7b9904a
```

## What `IdleRulesComparisonTests` Verifies

1. All control cases end or delete the exact same instance ids with the exact same end reasons in both versions.
2. Every difference between `7b9904a13` and the current branch must match one of the narrow named rules (`SparingMore`, `PersonCancelRecovery`, `HalfEndedRecordCompletion`, `PersonCancelAcceptedSubtaskCompleted`, `PersonCancelBelowFinishedOrUnreadable`, `Engine28Boundary`). Unexpected errors fail.
3. Direct invariants hold on every state: accepted final subtask receipts are never cancelled, accepted pending inputs are never expired by time sweeps, and unreadable directives/steps are never closed or deleted by time sweeps or client expiry.
4. Every tracked feature and pair occurs at least once in the 550-state random suite. On any failure, the failing seed is printed and its state JSON is written to a temp file for reproduction.
