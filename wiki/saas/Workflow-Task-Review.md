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

Each review goes through [Review Single Reviewer](Workflow-Review-Single-Reviewer), so the reply is validated as a Review document against the stored task list (with its repair ring) before it is read.

## Steps

1. **Initialize** (line 100).
2. **Has Task Document?** (line 120). The subject of each review is the stored task-list document, so it needs `tasksDocumentId`. Without one → **Set No Task Document** (line 125): decision `needsHuman`, no reviews run.
3. Four reviews in order: architect, senior developer, developer, tester. Each dispatches [Review Single Reviewer](Workflow-Review-Single-Reviewer) with the reviewer role, the subject (`{kind: document, documentId, documentType: plan}`), and variables `tasksJson`, `planJson`, `workItemJson`, `conventions` and `previousReviews` (the validated reviews of the reviewers before it, as `[{role, review}]`). Tools are off, as the templates declare. The single reviewer picks the action with `RolePhaseMap.GetReviewActionForRole`: `plan-review` for architect and senior developer, `review-feasibility` for developer, `review-testability` for tester.
   The reviews are recorded under the task list's issue id, `owner/repo#n#task-creation`, so they sit in the same lineage as the task-list document.
4. Each result is read with `ReadReviewerResult`: the validated review on success, else a `concerns` review naming the failure kind.
5. **Aggregate Verdicts** (line 174). Any verdict other than `approve` fails the set and adds its comments to the notes. An `approve` with a critical issue, or without a summary and an issue list, is not an approval.
6. **All Approved?** (line 216) → `approved`, else `needsChanges`.
7. **Set Outputs** (line 250).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `tasksJson` | string | Tasks to review |
| `planJson` | string | The plan |
| `tasksDocumentId` | string | The stored task-list document (the review subject) |
| `workItemJson` | string | The issue the tasks answer |
| `conventions` | string | Project conventions |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `decision` | `approved`, `needsChanges`, or `needsHuman` (no task document) |
| `tasksJson` | The input tasks, unchanged |
| `reviewNotes` | Comments from reviewers who did not approve |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Review Single Reviewer](Workflow-Review-Single-Reviewer) | `architect` / `plan-review`, `senior_developer` / `plan-review`, `developer` / `review-feasibility`, `tester` / `review-testability` |

## Events

None of its own.

## Known gaps

- On `needsChanges`, Single Issue Cycle goes back to [Task Creation](Workflow-Task-Creation) (`SingleIssueCycleWorkflow.cs:2340`) without the review notes. Task Creation re-enters its already accepted document, so the same tasks are reviewed again until the 3-round cap sends the issue to a human.

---

_See also: [Task Creation](Workflow-Task-Creation) · [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Workflows](Workflows)_
