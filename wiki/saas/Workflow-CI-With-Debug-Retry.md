# Workflow: CI With Debug Retry

| | |
|---|---|
| **Definition ID** | `ci-with-debug-retry` |
| **Class** | `CiWithDebugRetryWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CiWithDebugRetryWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) at the CI gate (`SingleIssueCycleWorkflow.cs:2061`) and [Merge Approval](Workflow-Merge-Approval) on a re-test (`MergeApprovalWorkflow.cs:300`). Both wait for completion. |
| **Waits** | None of its own. It waits on each child. |

Line references without a path point into the source file above.

## Purpose

Runs the [Testing Pipeline](Workflow-Testing-Pipeline). When it fails, [Debugging](Workflow-Debugging) gets the error and the pipeline runs again. Default budget: 3 debug rounds (line 71). The counter resets on every start.

## Steps

1. **Init Inputs** (line 82). Resets the retry count to 0.
2. **Testing Pipeline** (line 113). A new session id each time; sends `tenantId` and `issueNumber` (the issue a pipeline auto-fix commits under).
3. **Tests Passed?** (line 142), reading the child's `passed`. Yes → pass outputs.
4. **CI Dispatch Unsupported?** (line 159). The child returned `ciUnsupported = true` → finish with `ciUnsupported = true`. No retry, since the answer would be the same.
5. **Retries left?** (line 180). No → failure outputs.
6. Retry + 1 → **Debug CI Failure** (line 200, `debugContextMode = RuntimeError`, the test error output, the issue number, the previous diagnosis id). The fix is an agent run on this branch that commits; see [Debugging](Workflow-Debugging).
7. **Debugger Resolved?** (line 231). Yes (the fix was committed and CI passed on that commit) → back to step 2. No → finish with `debugEscalated = true` and the debugger's reason in `errorMessage`, for example `CI debugging escalated: fix-no-commit: the fix run committed nothing to the branch`.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `branchName` | string | Branch |
| `issueNumber` | int | Issue; used as story id `adl-{issue}` for debugging |
| `skillLevel` | int | Optional; default 5 |
| `maxRetries` | int | Optional; default 3 |
| `tenantId` | string | Tenant scope, passed to both children |

## Outputs

| Output | Description |
|--------|-------------|
| `passed` | `true` only when the Testing Pipeline passed |
| `ciUnsupported` | `true` when the platform cannot dispatch CI |
| `errorMessage` | Empty on pass; the debugger's reason when it escalated; otherwise a fixed message |
| `debugEscalated` | `true` when the debugger escalated (set only then) |
| `ciRetryCount` | Debug rounds used |

## Dispatches

| Child | When |
|-------|------|
| [Testing Pipeline](Workflow-Testing-Pipeline) | Each round. Waits. |
| [Debugging](Workflow-Debugging) | After each failed round, while rounds remain. Waits. |

## Events

None of its own. The children emit theirs.

## Known gaps

- Every non-pass is retried, including a CI timeout or a critical gate failure.
- When the retries run out, the failure output is a fixed string, `CI debug retry limit reached (N attempts)`. The Testing Pipeline's `escalationReason` is not passed up.

---

_See also: [Testing Pipeline](Workflow-Testing-Pipeline) · [Debugging](Workflow-Debugging) · [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Workflows](Workflows)_
