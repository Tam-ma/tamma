# Workflow: TDD Cycle

| | |
|---|---|
| **Definition ID** | `tdd-cycle` |
| **Class** | `TddWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TddWorkflow.cs` |
| **Started by** | [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) (`TddWithDebugRetryWorkflow.cs:162`) and [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:536`), both wait for completion |
| **Waits** | None of its own. It waits on each [Testing Pipeline](Workflow-Testing-Pipeline) run. |

Line references without a path point into the source file above.

## Purpose

Runs red-green-refactor for one task: write tests, check they fail, write the code, check the tests pass, maybe refactor, then commit.

## Steps

1. **Capture inputs** (lines 84-94). Counters start at 0.
2. **RED.**
   - **Write Tests** (line 102). On a rewrite it gets the previous test code.
   - **Validate Test Syntax** (line 127). Invalid → finish with `finishReason = test-syntax-invalid` (line 465). If no compiler is on PATH, the check is skipped.
   - **Run New Tests** (line 151): dispatch [Testing Pipeline](Workflow-Testing-Pipeline) with `maxRetries` 1, so its auto-fix never runs: RED expects the new tests to fail.
   - **Check Tests Fail** (line 180). Tests fail → GREEN. Tests pass → rewrite the tests (back to Write Tests), up to 2 rewrites; after that go to GREEN anyway (line 204).
3. **GREEN.**
   - **Write Implementation** (line 212).
   - **Run tests** (line 236): dispatch Testing Pipeline. Every run sends `storyId`, which gives an auto-fix run its issue number.
   - Pass → REFACTOR. Fail → write the implementation again, up to 3 tries (line 266). After 3 → finish failed (line 448).
4. **REFACTOR.**
   - **Analyze Code** (line 274). Refactor only when there are suggestions and confidence ≥ 0.6 (line 294).
   - **Apply Refactoring** (line 304) → run tests (line 334). Fail → **Revert Refactoring** (line 359).
5. **Commit Changes** (line 375). Commit message `feat({storyId}): {taskDescription} [TDD]`. A commit that did not happen → finish with `finishReason = commit-failed` (line 485).
6. **Update Code Index** (line 411), then success outputs (line 427).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Session |
| `storyId` | string | Story or task id |
| `taskDescription` | string | What to build |
| `taskFiles` | list | Files in scope |
| `repositoryUrl` | string | Repository |
| `branchName` | string | Branch |
| `skillLevel` | int | Prompt skill level |

## Outputs

| Output | When | Description |
|--------|------|-------------|
| `success` | always | `true` only after a commit |
| `testCount`, `commitSha`, `filesChanged` | success | `filesChanged` is a JSON list of test and code files |
| `errorMessage` | GREEN or commit failure | |
| `finishReason` | syntax or commit failure | `test-syntax-invalid` or `commit-failed` |
| `syntaxErrors` | syntax failure | JSON list |

## Dispatches

| Child | When |
|-------|------|
| [Testing Pipeline](Workflow-Testing-Pipeline) | After writing tests, after each implementation, after a refactor. Waits. |

## Events

`CODE.GENERATED.SUCCESS/FAILED` from Write Tests and Write Implementation, and `CODE.REFACTORED.SUCCESS/FAILED` from Apply Refactoring (`apps/tamma-elsa/src/Tamma.Activities/TDD/CodeEvents.cs:43`). `COMMIT.CREATED.SUCCESS/FAILED` from Commit Changes (`apps/tamma-elsa/src/Tamma.Activities/TDD/CommitEvents.cs:36`). The workflow emits nothing itself.

## Known gaps

- **The commit step cannot succeed today.** `CommitChangesActivity` posts `git_commit` to `/api/engine/execute-task`, which is an LLM proxy with no git operation. Every path that does not get a commit SHA emits `COMMIT.CREATED.FAILED` and throws, so the cycle faults at step 5 (`apps/tamma-elsa/src/Tamma.Activities/TDD/CommitChangesActivity.cs:39`). The working implementer is the coding agent run in [Single Issue Cycle](Workflow-Single-Issue-Cycle).
- The test runs dispatch CI on the remote branch, but the new tests and code are only committed at step 5, so CI does not run them.
- A GREEN retry passes `TestFailureOutput = null` (line 221), so the model never sees why the tests failed.
- `codeContext` is never set (line 50), so both writers get no code context.
- No `tenantId` is read or passed to the Testing Pipeline runs, though [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) sends one.
- [Mentorship](Workflow-Mentorship) passes an empty `taskDescription` and no repository or branch (`MentorshipWorkflow.cs:536`).

---

_See also: [TDD With Debug Retry](Workflow-TDD-With-Debug-Retry) · [Testing Pipeline](Workflow-Testing-Pipeline) · [Workflows](Workflows)_
