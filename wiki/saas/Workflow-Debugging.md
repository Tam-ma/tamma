# Workflow: Debugging

| | |
|---|---|
| **Definition ID** | `debugging` |
| **Class** | `DebuggingWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DebuggingWorkflow.cs` |
| **Started by** | [CI With Debug Retry](Workflow-CI-With-Debug-Retry) (`CiWithDebugRetryWorkflow.cs:199`, mode `RuntimeError`), [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:706`, mode `BugInvestigation`) and [Debug By Environment](Workflow-Debug-By-Environment) (`DebugByEnvironmentWorkflow.cs:428`, mode `BugInvestigation`, with the redacted evidence and the reproduction in `errorOutput`, and the failing test it already committed). All wait for completion. |
| **Waits** | On its children, on the agent runs in the customer's runner, and up to 15 seconds for context collection |

Line references without a path point into the source file above, at the line where the step is declared.

## Purpose

Finds and fixes the cause of a failure on the PR branch. It gathers context, gets a typed diagnosis with ranked hypotheses, then tries one hypothesis per iteration: the customer's runner applies the fix on the branch and commits it, CI runs on that commit, and if it fails the diagnosis is made again with what was tried. It ends `Resolved` or `Escalated`.

Code changes go the same way as every other code change in the SaaS: an agent run in the customer's runner on the branch ([Agent Dispatch](Agent-Dispatch), `WaitForAgentRunActivity`), which commits and pushes. The API's workspace is never used. A session is `Resolved` only when the fix was committed and CI passed on exactly that commit.

## Steps

1. **Read Inputs** (line 164). Mode defaults to `RuntimeError`. The issue number comes from `issueNumber`, else from a story id such as `adl-123`. **Compute Re-Entry Position** (line 217). Max iterations from `Debugging:MaxIterations`, default 5 (line 234).
2. **Repository And Branch Given?** (line 632). No → escalate `no-branch` at once: a fix cannot be committed anywhere.
3. **Classify Debug Context** (line 266): `TddFailure` (no caller sends it now), `RuntimeError` or `BugInvestigation`. Only the log line differs. `DEBUG.SESSION.STARTED` (line 289).
4. **Collect context in parallel** (fork, line 378): error messages, relevant code, git history, test results, reproduction steps. A timer (line 395, `Debugging:ContextCollectionTimeoutSeconds`, default 15) lets the run go on with partial context. Whichever finishes first wins (line 414).
5. **Diagnose** (line 482): [Debug Diagnosis](Workflow-Debug-Diagnosis), passing the context, the attempts already made in this session (`previousAttempts`: each hypothesis, its fix and what failed) and the diagnosis it supersedes. Each iteration is a new diagnosis document. Emits `DEBUG.DIAGNOSIS.SUCCESS` or `.FAILED`. Either way it goes on to step 6.
6. **Select Hypothesis** (line 569). None → escalate `no-hypothesis-selected`. Otherwise `DEBUG.HYPOTHESIS.SELECTED`.
7. **Bug mode only** (line 639): a failing regression test must be committed on the branch.
   - If the caller already committed one (`regressionTestFilesJson` + `regressionCommitSha`, line 645), it is used.
   - Otherwise **Write Regression Test** (line 652): an agent run as `tester` / `write-regression-test` (task `implement`) that commits the test. It counts only when the run reported `reproduced: true` and committed changed files (line 679). Else → escalate `regression-test-not-committed`.
   - **Run Regression Test** (line 702): [Testing Pipeline](Workflow-Testing-Pipeline) with no auto-fix. CI's own conclusion must be a failure (`failure`, or GitLab's `failed`) on exactly the regression commit (line 723). A pass, a cancelled or timed-out run, a failure on another commit, no result, or a platform that cannot run CI → `DEBUG.REGRESSION_TEST.INVALID` → escalate `regression-test-did-not-reproduce-bug`.
8. **Apply Fix** (line 762): an agent run as `developer` / `implement-fix`, task `fix`, on the branch. The plan (`DebugFixRun.FixPlanJson`, kind `debug-fix`) carries the defect, the root cause, the suggested fix, the failures, the regression test already on the branch, and the senior-engineer checklist shared with Desktop (`DebugChecklist`, the same as `desktop-debug`'s fix and verify stages):
   - **checks**: `error_handling` (loud, handled failure at the cause), `logging` (the log line that would have shown the bug), `tracing` (a trace or metric if the path needed one), `regression_test`, `failure_path_tests`;
   - **verify** (after the fix): `repro` (passes now), `logs` (error gone, no new noise, no secrets), `data` (no corrupted records), `traces`.

   Each step is reported in `.tamma/report.json` with a status (`done`, `failed`, `unavailable`, `not_applicable`), the commands run and what they showed. `error_handling`, `logging`, `regression_test`, `failure_path_tests`, `repro` and `logs` must have run.
9. **Read Fix Run** (line 797, `DebugFixRun.EvaluateFix`), then `DEBUG.FIX.ATTEMPTED`, then **Fix Committed?** (line 840):
   - the run did not finish → a failed attempt (step 12). The runner also fails the run, and pushes nothing, when the fix deleted a file of the regression test the plan names (`regression-test-removed`);
   - no commit (`fix-no-commit`), no changed files (`fix-no-changed-files`), no readable receipt (`fix-receipt-missing`), `fixed: false` (`fix-not-fixed`), a masking change such as a skipped or weakened test (`fix-masks-symptom`), no regression test on the branch (`regression-test-missing`), or a missing, command-less or failed check (`fix-evidence-missing`, with the codes) → escalate with that reason. Not resolved;
   - else accepted.
10. **Run Tests** (line 855): Testing Pipeline on the branch, no auto-fix (`maxRetries` 1), so CI runs on the fix commit itself.
11. **Read CI On Fix Commit** (line 875, `DebugFixRun.Verify`) → **Tests Pass On The Fix Commit?** (line 896):
    - CI's own conclusion is `success` on exactly the fix commit → `DEBUG.TESTS.PASSED`. The quality gate (coverage, lint) is not used here: the CI wait carries no coverage numbers; → **Record Resolution** (line 937) → `DEBUG.RESOLVED.SUCCESS` → resolved outputs;
    - success on another commit, or CI did not report its commit → escalate `ci-sha-mismatch`;
    - the platform cannot run CI → escalate `ci-unsupported`;
    - failed → step 12.
12. Failed attempt → `DEBUG.TESTS.FAILED` → record the attempt → iteration + 1. Over the limit → escalate `max-iterations-reached`; else back to step 5. The next fix run builds on the branch as it is, including the earlier commits.
13. **Escalate**: **Compile Debug Report** (line 1069) → `DEBUG.ESCALATED.FAILED` → escalated outputs with `escalationReason` and `escalationDetail`.

Convergence points behind a suspend proceed on the first branch that arrives (`FlowJoins.WaitAny`, line 1337).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Session |
| `storyId` | string | Story or task id |
| `debugContextMode` | string | `TddFailure`, `RuntimeError` (default) or `BugInvestigation` |
| `errorOutput` | string | The failure text |
| `relevantFiles`, `issueDescription` | string | Optional |
| `repositoryUrl`, `branchName` | string | The PR branch the runs commit to. Required |
| `issueNumber` | int | Optional; the issue the agent runs are filed against (else read from `storyId`) |
| `issueTitle`, `conventions` | string | Optional; passed to the agent runs |
| `regressionTestFilesJson`, `regressionCommitSha` | string | Optional; a failing test the caller already committed |
| `skillLevel` | int | Optional |
| `tenantId` | string | Tenant scope, passed to every child and agent run |
| `priorDiagnosisDocumentId` | string | Optional; the new diagnosis supersedes it |

## Outputs

| Output | When | Description |
|--------|------|-------------|
| `success` | always | `true` only when the fix was committed and CI passed on that commit |
| `status` | always | `Resolved` or `Escalated` |
| `resolution` | resolved | JSON |
| `fixCommitSha`, `regressionTest`, `filesChanged` | resolved | The fix commit, the regression test on the branch, the files the runs changed |
| `debugReport`, `escalationReason`, `escalationDetail` | escalated | Report JSON, reason code and plain-English detail |
| `iterations` | always | Iterations used |
| `diagnosisDocumentId` | always | The diagnosis document |

## Dispatches

| Child | When |
|-------|------|
| [Debug Diagnosis](Workflow-Debug-Diagnosis) | Once per iteration. Waits. |
| Agent run `tester` / `write-regression-test` | Bug mode, when the caller committed no test. Waits. |
| [Testing Pipeline](Workflow-Testing-Pipeline) | Regression check (bug mode) and after each fix, no auto-fix. Waits. |
| Agent run `developer` / `implement-fix` (task `fix`) | Each fix. Waits. |

## Events

`DEBUG.SESSION.STARTED`, `DEBUG.DIAGNOSIS.SUCCESS/FAILED`, `DEBUG.HYPOTHESIS.SELECTED`, `DEBUG.FIX.ATTEMPTED` (with the rejection reason), `DEBUG.TESTS.PASSED`, `DEBUG.TESTS.FAILED`, `DEBUG.REGRESSION_TEST.INVALID`, `DEBUG.RESOLVED.SUCCESS`, `DEBUG.ESCALATED.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Debug/DebugEvents.cs:29`), plus the agent runs' `AGENT.EXECUTION` events.

## Known gaps

- A rejected fix stays on the branch: the run already pushed it. The escalation names the reason so a person can review or revert it.
- CI checks are matched by exact commit. A platform whose CI run reports no commit (`headSha`) cannot resolve a session.
- The re-entry position (line 217) is computed but never read.
- Callers send `sessionId` as a string or a fresh Guid.

---

_See also: [Debug Diagnosis](Workflow-Debug-Diagnosis) · [CI With Debug Retry](Workflow-CI-With-Debug-Retry) · [Workflows](Workflows)_
