# Idle Rules Comparison Fixtures (`7b9904a13` Baseline)

These fixtures store 64 hand-picked workflow states (`states.json`) and 550 deterministic seeded random states (`random-states.json.gz`, seeds `1..550`), together with the outcomes recorded directly from commit `7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9` (`baseline-7b9904a13.json`, `random-baseline-7b9904a13.json.gz`).

Every operation records ended instance IDs and end reasons, deleted IDs, created IDs, unhandled error type, client status/error/decision, final instance states, and emitted ledger events.

## How to Regenerate the `7b9904a13` Baseline

From the repository root, create a detached worktree at commit `7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9`, copy the self-contained recorder `IdleRulesBaselineRecorderTests.cs` into that checkout, and run it with `IDLE_RULES_RECORD_DIR` pointing at this directory:

```bash
git worktree add --detach /tmp/wt-7b9904a 7b9904a13ccd3f97ef3648b87f1e6db6c467d0d9
cp apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/IdleRulesBaselineRecorderTests.cs \
   /tmp/wt-7b9904a/apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/
IDLE_RULES_RECORD_DIR="$PWD/apps/tamma-elsa/tests/Tamma.Activities.Tests/BrainCell/Fixtures/IdleRules" \
  dotnet test /tmp/wt-7b9904a/apps/tamma-elsa/tests/Tamma.Activities.Tests/Tamma.Activities.Tests.csproj \
  --filter "FullyQualifiedName~IdleRulesBaselineRecorderTests.Record_7b9904a13_Baselines"
git worktree remove --force /tmp/wt-7b9904a
```
