# Workflow: TDD With Debug Retry

| | |
|---|---|
| **Definition ID** | `tdd-with-debug-retry` |
| **Class** | `TddWithDebugRetryWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TddWithDebugRetryWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) when a coding agent run fails (`SingleIssueCycleWorkflow.cs:2010`), waits for completion |
| **Waits** | None of its own. It waits on each child. |

Line references without a path point into the source file above.

## Purpose

Wraps [TDD Cycle](Workflow-TDD-Cycle) in a bounded retry loop. When a cycle fails, [Debugging](Workflow-Debugging) gets the error and tries a fix; then the cycle runs again. Default budget: 3 debug attempts (line 79).

## Steps

1. **Init Inputs** (line 99). Resets the attempt counter on every start. Builds a session id `tdd-{issueNumber}-{storyId}` so retries share one session.
2. **TDD_DEBUG.CYCLE.STARTED** (line 144), then **TDD Cycle** (line 160). The plan JSON is sent as `taskDescription`.
3. **TDD Passed?** (line 189), reading the child's `success`.
   - Yes → **TDD_DEBUG.CYCLE.PASSED** (line 197) → **TDD_DEBUG.COMPLETED.SUCCESS** (line 210) → success outputs.
   - No → capture the child's error (line 227) → **TDD_DEBUG.CYCLE.FAILED** (line 235).
4. **Attempts left?** (line 251).
   - No → `finishReason = tdd-not-converged` → **TDD_DEBUG.RETRY.EXHAUSTED** (line 365) → failure outputs.
   - Yes → attempt + 1 → **TDD_DEBUG.DEBUG.ATTEMPTED** (line 271) → **Debugging** (line 288, `debugContextMode = TddFailure`, with the error, the issue number and the previous diagnosis id). The fix is an agent run on the branch that commits; see [Debugging](Workflow-Debugging).
5. **Debugger Escalated?** (line 321). Anything but `success = true` (which the debugger sets only after CI passed on its fix commit), including no result → `finishReason = debugger-escalated`; the error becomes the debugger's reason and detail, then the last TDD error (`BuildEscalationDetail`) → **TDD_DEBUG.DEBUGGER.ESCALATED** (line 341) → failure outputs. Otherwise back to step 2.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `storyId` | string | Task id; Single Issue Cycle sends `adl-{issue}-task-{index}` |
| `planJson` | string | Task plan; passed to TDD Cycle as the task description |
| `repositoryUrl`, `branchName` | string | Where to work |
| `issueNumber` | int | Issue |
| `skillLevel` | int | Optional |
| `maxRetries` | int | Optional; default 3 |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `success` | `true` only when a TDD cycle passed |
| `errorMessage` | The real failure detail; on a debugger escalation, its reason and detail first (for example `fix-no-commit: the fix run committed nothing to the branch`); empty on success |
| `finishReason` | `tdd-not-converged` or `debugger-escalated`; empty on success |
| `tddDebugAttempt` | Debug attempts used |

## Dispatches

| Child | When |
|-------|------|
| [TDD Cycle](Workflow-TDD-Cycle) | Each attempt. Waits. |
| [Debugging](Workflow-Debugging) | After each failed cycle, while attempts remain. Waits. |

## Events

`TDD_DEBUG.CYCLE.STARTED`, `TDD_DEBUG.CYCLE.PASSED`, `TDD_DEBUG.CYCLE.FAILED`, `TDD_DEBUG.DEBUG.ATTEMPTED`, `TDD_DEBUG.DEBUGGER.ESCALATED`, `TDD_DEBUG.RETRY.EXHAUSTED`, `TDD_DEBUG.COMPLETED.SUCCESS` (`apps/tamma-elsa/src/Tamma.Activities/ADL/TddDebugEvents.cs:54`).

## Known gaps

- The session id is a string such as `tdd-12-adl-12-task-0` (line 128). [TDD Cycle](Workflow-TDD-Cycle) and [Debugging](Workflow-Debugging) read `sessionId` as a Guid (`TddWorkflow.cs:84`, `DebuggingWorkflow.cs:165`).
- TDD Cycle ignores the `tenantId` sent to it.

---

_See also: [TDD Cycle](Workflow-TDD-Cycle) · [Debugging](Workflow-Debugging) · [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Workflows](Workflows)_
