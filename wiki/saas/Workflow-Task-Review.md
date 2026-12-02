# Workflow: Task Review

| | |
|---|---|
| **Definition ID** | `task-review` |
| **Class** | `TaskReviewWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TaskReviewWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:730`), waits for completion |
| **Waits** | None of its own |

Line references without a path point into the source file above.

## Purpose

Four reviewers check the task list before any code is written: architect, senior developer, developer and tester. They run one after another, and each sees the earlier reviews. The tasks pass only if all four approve.

This workflow does not use [Document Lifecycle](Workflow-Document-Lifecycle); it calls [LLM Call](Workflow-LLM-Call) directly.

## Steps

1. **Initialize** (line 90).
2. Four reviews in order: architect, senior developer, developer, tester. Each dispatches [LLM Call](Workflow-LLM-Call) (line 320) with the role's review action, tools on, and variables `tasksJson`, `planJson`, `previousReviews`. The actions come from `RolePhaseMap.GetReviewActionForRole` (`apps/tamma-elsa/src/Tamma.Core/Agents/RolePhaseMap.cs:433`): `plan-review` for architect and senior developer, `review-feasibility` for developer, `review-testability` for tester.
3. Each reply is reduced to its first JSON object (line 344). A reply with no valid JSON becomes a `concerns` review with the raw text as the comment.
4. **Aggregate Verdicts** (line 137). Any verdict other than `approve` fails the set and adds its comments to the notes.
5. **All Approved?** (line 201) → `approved`, else `needsChanges`.
6. **Set Outputs** (line 235).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `tasksJson` | string | Tasks to review |
| `planJson` | string | The plan |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `decision` | `approved` or `needsChanges` |
| `tasksJson` | The input tasks, unchanged |
| `reviewNotes` | Comments from reviewers who did not approve |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [LLM Call](Workflow-LLM-Call) | `architect` / `plan-review`, `senior_developer` / `plan-review`, `developer` / `review-feasibility`, `tester` / `review-testability` |

## Events

None of its own.

## Known gaps

- On `needsChanges`, Single Issue Cycle goes back to [Task Creation](Workflow-Task-Creation) (`SingleIssueCycleWorkflow.cs:2340`) without the review notes. Task Creation re-enters its already accepted document, so the same tasks are reviewed again until the 3-round cap sends the issue to a human.
- Single Issue Cycle passes `conventions`; this workflow ignores it.
- A failed LLM call is not detected; its review becomes `{}`, read as `concerns`.

---

_See also: [Task Creation](Workflow-Task-Creation) · [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Workflows](Workflows)_
