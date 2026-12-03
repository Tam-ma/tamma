# Workflow: Debugging

| | |
|---|---|
| **Definition ID** | `debugging` |
| **Class** | `DebuggingWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DebuggingWorkflow.cs` |
| **Started by** | [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) (`TddWithDebugRetryWorkflow.cs:290`, mode `TddFailure`), [CI With Debug Retry](Workflow-CI-With-Debug-Retry) (`CiWithDebugRetryWorkflow.cs:199`, mode `RuntimeError`) [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:553`, mode `BugInvestigation`) and [Debug By Environment](Workflow-Debug-By-Environment) (mode `BugInvestigation`, with the redacted evidence and the reproduction in `errorOutput`). All wait for completion. |
| **Waits** | On its children, and up to 15 seconds for context collection |

Line references without a path point into the source file above.

## Purpose

Finds and tries to fix the cause of a failure. It gathers context, gets a typed diagnosis with ranked hypotheses, then tries one hypothesis per iteration: apply a fix, run the tests, refine. It ends `Resolved` or `Escalated`.

## Steps

1. **Read Inputs** (line 158). Mode defaults to `RuntimeError`. **Compute Re-Entry Position** (line 165). Max iterations from `Debugging:MaxIterations`, default 5 (line 187).
2. **Classify Debug Context** (line 214): `TddFailure`, `RuntimeError` or `BugInvestigation`. Only the log line differs. `DEBUG.SESSION.STARTED` (line 237).
3. **Collect context in parallel** (fork, line 315): error messages, relevant code, git history, test results, reproduction steps. A timer (line 332, `Debugging:ContextCollectionTimeoutSeconds`, default 15) lets the run go on with partial context. Whichever finishes first wins (line 356).
4. **Diagnose** (line 419): [Debug Diagnosis](Workflow-Debug-Diagnosis), passing the context, the previous iteration context and the diagnosis it supersedes. Emits `DEBUG.DIAGNOSIS.SUCCESS` or `.FAILED`. Either way it goes on to step 5.
5. **Select Hypothesis** (line 502). None → escalate `no-hypothesis-selected`. Otherwise `DEBUG.HYPOTHESIS.SELECTED`.
6. **Bug mode only** (line 548): **Write Regression Test** (line 553) and run the [Testing Pipeline](Workflow-Testing-Pipeline) (line 575). Only a run that ran and did not pass counts as a reproduction (`RegressionRunReproduced`). A pass, no result, or a platform that cannot run CI → `DEBUG.REGRESSION_TEST.INVALID` → escalate `regression-test-did-not-reproduce-bug`.
7. **Apply Fix** (line 638): [LLM Call](Workflow-LLM-Call) as `developer` / `implement-fix`, tools on. The issue is the work item; the hypothesis (root cause, suggested fix, affected files) is the current task; the collected errors and test results are the failures (`BuildApplyFixVariables`). `developer` / `debug` only diagnoses, so it is not used here. `DEBUG.FIX.ATTEMPTED`. Call failed → treat as a failed attempt (step 9).
8. **Run Tests** (line 701): Testing Pipeline. Pass → `DEBUG.TESTS.PASSED` → **Record Resolution** (line 757) → update code index → `DEBUG.RESOLVED.SUCCESS` → resolved outputs.
9. Fail → `DEBUG.TESTS.FAILED` → record the attempt → **Refine Hypothesis** (line 849) → iteration + 1. Over the limit → escalate `max-iterations-reached`; else back to step 5.
10. **Escalate**: **Compile Debug Report** (line 913) → `DEBUG.ESCALATED.FAILED` → escalated outputs.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Session |
| `storyId` | string | Story or task id |
| `debugContextMode` | string | `TddFailure`, `RuntimeError` (default) or `BugInvestigation` |
| `errorOutput` | string | The failure text |
| `relevantFiles`, `issueDescription` | string | Optional |
| `repositoryUrl`, `branchName` | string | Where to work |
| `skillLevel` | int | Optional |
| `tenantId` | string | Tenant scope, passed to every child |
| `priorDiagnosisDocumentId` | string | Optional; the new diagnosis supersedes it |

## Outputs

| Output | When | Description |
|--------|------|-------------|
| `success` | always | `true` only when resolved |
| `status` | always | `Resolved` or `Escalated` |
| `resolution` | resolved | JSON |
| `debugReport`, `escalationReason` | escalated | Report JSON and reason |
| `iterations` | always | Iterations used |
| `diagnosisDocumentId` | always | The diagnosis document |

## Dispatches

| Child | When |
|-------|------|
| [Debug Diagnosis](Workflow-Debug-Diagnosis) | Once per run. Waits. |
| [Testing Pipeline](Workflow-Testing-Pipeline) | Regression check (bug mode) and after each fix. Waits. |
| [LLM Call](Workflow-LLM-Call) | Each fix. Waits. |

## Events

`DEBUG.SESSION.STARTED`, `DEBUG.DIAGNOSIS.SUCCESS/FAILED`, `DEBUG.HYPOTHESIS.SELECTED`, `DEBUG.FIX.ATTEMPTED`, `DEBUG.TESTS.PASSED`, `DEBUG.TESTS.FAILED`, `DEBUG.REGRESSION_TEST.INVALID`, `DEBUG.RESOLVED.SUCCESS`, `DEBUG.ESCALATED.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Debug/DebugEvents.cs:29`).

## Known gaps

- **Nothing commits the fix.** Apply Fix runs with tools on, but its file tools write in the API's workspace, and no step commits or pushes to the branch, so the Testing Pipeline may still run on the unchanged branch.
- In bug mode the regression test is generated but never committed, so the Testing Pipeline run does not include it.
- The re-entry position (line 165) is computed but never read.
- Callers send `sessionId` as a string or a fresh Guid; see [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry).

---

_See also: [Debug Diagnosis](Workflow-Debug-Diagnosis) · [CI With Debug Retry](Workflow-CI-With-Debug-Retry) · [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) · [Workflows](Workflows)_
