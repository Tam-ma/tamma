# Workflow: TDD Cycle

| | |
|---|---|
| **Definition ID** | `tdd-cycle` |
| **Class** | `TddWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TddWorkflow.cs` |
| **Rules** | `apps/tamma-elsa/src/Tamma.Core/Debugging/TddTaskRun.cs` |
| **Started by** | [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) and [Mentorship](Workflow-Mentorship); both wait for completion |
| **Waits** | On the agent run (it resumes after a restart) and on the [Testing Pipeline](Workflow-Testing-Pipeline) |

## Purpose

Does one task as one agent run on the task's branch, then tests the commit the run pushed. It succeeds only when that commit is the head of the branch and CI passed on it. What the agent says about its own work is not enough.

## Steps

1. **Init Inputs.** No repository, branch or task → fail with `no-branch`.
2. **Read Branch Head (before).** The platform is asked for the newest commit. Not readable → fail with `branch-unreadable`; no agent run is spent.
3. **Do The Task.** One agent run (task `implement`) with the stored prompt of its role and action, `developer` / `implement-feature` when the caller names none. The agent writes the tests and the code and pushes. On a retry the plan has `previousAttempt`: what failed and the diagnosis.
4. **Read Branch Head (after)** and **Check The Push.**
   - The run left no result that names its commit → `result-missing`, also when the head moved: someone else may have pushed.
   - The head did not move → `nothing-pushed`, also when the agent said it was done.
   - The run reported another commit than the head → `head-mismatch`.
5. **Test The Pushed Commit.** [Testing Pipeline](Workflow-Testing-Pipeline) with `maxRetries` 1, so it changes nothing itself. A pass counts only when CI ran on the pushed commit.
6. **Update Code Index**, then the success outputs.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `taskDescription` | string | The task: its JSON object, or its text |
| `repositoryUrl`, `branchName` | string | Where to work. Required |
| `tenantId` | string | Tenant scope |
| `failure`, `diagnosis` | string | Optional: what the last attempt left |
| `storyId`, `issueNumber` | string, int | Story or task id, and the issue |
| `workItemJson`, `conventions` | string | Optional: sent to the agent run |
| `role`, `action` | string | Optional; both or neither |
| `sessionId` | string | Optional: the CI session when it is a Guid |
| `skillLevel` | int | Optional; default 5 |

## Outputs

| Output | Description |
|--------|-------------|
| `success` | `true` only when CI passed on the new head of the branch |
| `commitSha` | That head; empty on failure |
| `filesChanged` | JSON list from the run; `[]` on failure |
| `finishReason` | Why it failed (below); empty on success |
| `errorMessage` | The same in fixed words |
| `failure` | The full evidence: the run's error or the test result, credentials removed. Only for the next agent run and the diagnosis, never for events |
| `retryable` | `true` when another agent run can help |

| `finishReason` | Meaning | Retryable |
|---|---|---|
| `run-failed` | The agent run failed | yes |
| `result-missing` | The run left no result with its commit | yes |
| `nothing-pushed` | The run finished and the branch has no new commit | yes |
| `head-mismatch` | The reported commit is not the head of the branch | yes |
| `tests-failed` | CI failed on the pushed commit | yes |
| `no-branch` | No repository, branch or task | no |
| `branch-unreadable` | The head could not be read | no |
| `run-not-finished` | The run timed out or could not start | no |
| `stopped-by-person` | A person's answer, or a missing program, ended the run | no |
| `tests-not-run` | CI did not finish | no |
| `ci-sha-mismatch` | CI ran on another commit | no |
| `ci-unsupported` | The platform cannot run CI | no |

## Dispatches

| Child | When |
|-------|------|
| Agent run ([Agent Dispatch](Agent-Dispatch)) | Once per cycle. Waits. |
| [Testing Pipeline](Workflow-Testing-Pipeline) | After a new commit was found. Waits. |

## Events

The workflow emits none of its own. The agent run, the git calls and CI record theirs; [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) records each cycle.

---

_See also: [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) · [Testing Pipeline](Workflow-Testing-Pipeline) · [Workflows](Workflows)_
