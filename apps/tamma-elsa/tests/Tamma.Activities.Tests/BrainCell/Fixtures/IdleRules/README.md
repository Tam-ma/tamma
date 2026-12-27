# Idle Rules Comparison Fixtures (`7b9904a13` Baseline)

These fixtures store 65 hand-picked workflow states (`states.json`) and 550 deterministic seeded random states (`random-states.json.gz`, seeds `1..550`), together with the outcomes recorded directly from commit `7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9` (`baseline-7b9904a13.json`, `random-baseline-7b9904a13.json.gz`).

Every operation records the operation name, ended instance IDs and end reasons, deleted IDs, created IDs, unhandled error type, client status/error/decision, directive/status/marker state summaries, ledger event summaries, bookmark rows (preserving exact `Id`, `Name`, `ActivityTypeName`, `Hash`, `ActivityInstanceId`, `CorrelationId`, `PayloadJson`, `MetadataJson`, and `CreatedAt` for input-fixed bookmarks, and verifying newly created bookmarks against `WorkflowState.Bookmarks`, the directive, and `ActivityExecutionContexts` while preserving the activity-instance relation), and complete claim rows (`InstanceId`, `Generation`, `ClaimedBookmarkId`, `ClaimedInputJson`, `UpdatedAt`).

## Fixed-Input Replay (Byte-Identical Baseline Files)

To re-verify or re-record `baseline-7b9904a13.json` and `random-baseline-7b9904a13.json.gz` against the checked-in `states.json` and `random-states.json.gz` with byte-identical output, run the recorder from a detached `7b9904a13` checkout with `IDLE_RULES_REPLAY_EXISTING=1`:

```bash
git worktree add --detach /tmp/wt-7b9904a 7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9
cp apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/IdleRulesBaselineRecorderTests.cs \
   /tmp/wt-7b9904a/apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/
IDLE_RULES_REPLAY_EXISTING=1 \
IDLE_RULES_RECORD_DIR="$PWD/apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/Fixtures/IdleRules" \
  dotnet test /tmp/wt-7b9904a/apps/tamma-elsa/tests/Tamma.Activities.Tests/Tamma.Activities.Tests.csproj \
  --filter "FullyQualifiedName~IdleRulesBaselineRecorderTests.Record_7b9904a13_Baselines"
git worktree remove --force /tmp/wt-7b9904a
```

## Full State + Baseline Regeneration

Omit `IDLE_RULES_REPLAY_EXISTING=1` (using the same detached `7b9904a13` checkout) only when adding or changing input states; that recaptures the Elsa workflow templates and regenerates `states.json`, `random-states.json.gz`, and both baseline files together.
