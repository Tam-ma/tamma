# Workflow: TDD With Debug Retry

| | |
|---|---|
| **Definition ID** | `tdd-with-debug-retry` |
| **Class** | `TddWithDebugRetryWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TddWithDebugRetryWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) when a coding agent run fails; waits for completion |
| **Waits** | None of its own. It waits on each child. |

## Purpose

Takes a task that failed, has the failure diagnosed, and runs the task again with the failure and the diagnosis. Repeats with the new evidence until the pushed commit passes its tests or the budget is used. Default budget: 3 diagnoses.

## Steps

1. **Init Inputs.** Resets the attempt counter on every start.
2. **Failure Known?** The caller normally sends the failed run's error, so the work starts with a diagnosis. Without one it goes to step 5.
3. **Attempts left?** No → `finishReason = tdd-not-converged` → `TDD_DEBUG.RETRY.EXHAUSTED` → failure outputs.
4. Attempt + 1 → `TDD_DEBUG.DEBUG.ATTEMPTED` → [Debug Diagnosis](Workflow-Debug-Diagnosis). Only an accepted diagnosis is passed on; without one the agent works from the failure alone. A later diagnosis replaces the earlier one; each has its own session id, so an accepted one is not returned again.
5. `TDD_DEBUG.CYCLE.STARTED` → [TDD Cycle](Workflow-TDD-Cycle): one agent run, then CI on the pushed commit.
6. **TDD Passed?**
   - Yes → `TDD_DEBUG.CYCLE.PASSED` → `TDD_DEBUG.COMPLETED.SUCCESS` → success outputs.
   - No → `TDD_DEBUG.CYCLE.FAILED`. When another run can help, back to step 2 with the new failure. Otherwise `TDD_DEBUG.RETRY.STOPPED` with the cycle's reason → failure outputs.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `storyId` | string | Task id; Single Issue Cycle sends `adl-{issue}-task-{index}` |
| `planJson` | string | The task |
| `failure` | string | Optional: the error of the run that failed |
| `repositoryUrl`, `branchName` | string | Where to work |
| `issueNumber` | int | Issue |
| `workItemJson`, `conventions` | string | Optional: passed to the agent run |
| `role`, `action` | string | Optional: the coding agent that fits the plan |
| `skillLevel` | int | Optional |
| `maxRetries` | int | Optional; default 3 |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `success` | `true` only when a TDD cycle passed |
| `commitSha` | The commit that passed (success only) |
| `errorMessage` | How far the loop got and the last reason in fixed words; empty on success |
| `finishReason` | `tdd-not-converged`, `tdd-no-result`, or the reason of the [TDD Cycle](Workflow-TDD-Cycle) that stopped it; empty on success |
| `tddDebugAttempt` | Diagnoses used |

## Dispatches

| Child | When |
|-------|------|
| [Debug Diagnosis](Workflow-Debug-Diagnosis) | For each known failure, while attempts remain. Waits. |
| [TDD Cycle](Workflow-TDD-Cycle) | After each diagnosis, or first when no failure was given. Waits. |

## Events

`TDD_DEBUG.CYCLE.STARTED`, `TDD_DEBUG.CYCLE.PASSED`, `TDD_DEBUG.CYCLE.FAILED`, `TDD_DEBUG.DEBUG.ATTEMPTED`, `TDD_DEBUG.RETRY.STOPPED`, `TDD_DEBUG.RETRY.EXHAUSTED`, `TDD_DEBUG.COMPLETED.SUCCESS` (`apps/tamma-elsa/src/Tamma.Activities/ADL/TddDebugEvents.cs`). They carry the reason code (`failureReason`) and its fixed description (`errorDetail`), never what the agent, a provider or CI wrote.

---

_See also: [TDD Cycle](Workflow-TDD-Cycle) · [Debug Diagnosis](Workflow-Debug-Diagnosis) · [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Workflows](Workflows)_
