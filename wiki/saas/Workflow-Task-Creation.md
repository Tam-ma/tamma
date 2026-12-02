# Workflow: Task Creation

| | |
|---|---|
| **Definition ID** | `task-creation` |
| **Class** | `TaskCreationWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TaskCreationWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:470`), waits for completion |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Breaks the accepted system plan into implementation tasks. It is a thin binding over [Document Lifecycle](Workflow-Document-Lifecycle) that produces a second `plan` document (the task breakdown).

Plan Generation also produces a `plan` for the same issue. To keep the two apart, this workflow stores its document under a scoped anchor `repository#issueNumber#task-creation` (line 117).

## Steps

1. **Read Inputs** (line 97). Builds `issueId` (`repository#issueNumber` unless given) and the scoped anchor.
2. **Compute Re-Entry Position** (line 124) and **Read Position Stage** (line 136), on the scoped anchor.
3. **Fresh Run?** (line 155). Only a fresh run goes to step 4.
4. **Fetch Accepted System Plan** (line 160). Reads the accepted `plan` from Plan Generation. Its id is returned as `parentDocumentId`.
5. **Fetch Accepted Ambiguity Assessment** (line 177). Passes its score on when found.
6. **Dispatch Document Lifecycle** (line 189) with `documentType = plan`, `producerRole = senior_developer`, `producerAction = create-tasks`, producer variables `workItemJson`, `contextFindings` (the input `planJson`), `planJson`, `contextIds`, `repository`, and `feedbackVariableName = contextFindings`.
7. **Read Lifecycle Exit** (line 231). Accepted → the `tasks` array of the document; else `[]` and an error.
8. **Expose Output** (line 255).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `issueId` | string | Optional anchor |
| `planJson` | string | The approved plan |
| `contextIds` | string | Context ids |
| `workItemJson` | string | Optional work item |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `tasksJson` | Tasks, or `[]` when not accepted |
| `error` | Failure detail |
| `status` | `completed` when accepted, else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Accepted task-breakdown document id |
| `parentDocumentId` | Id of the consumed system plan (fresh runs only) |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `senior_developer` / `create-tasks` |

## Events

None of its own; see [Document Lifecycle](Workflow-Document-Lifecycle#events).

## Known gaps

- Single Issue Cycle does not pass `workItemJson`, so the producer gets an empty work item.
- The consumed plan is fetched but not passed to the lifecycle as `parentDocumentId`; it is only returned as an output.

---

_See also: [Plan Generation](Workflow-Plan-Generation) · [Task Review](Workflow-Task-Review) · [Workflows](Workflows)_
