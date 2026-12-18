# Workflow: Plan Generation

| | |
|---|---|
| **Definition ID** | `plan-generation` |
| **Class** | `PlanGenerationWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/PlanGenerationWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:573`), waits for completion |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Writes the implementation plan for one issue. It is a thin binding over [Document Lifecycle](Workflow-Document-Lifecycle): the architect produces a `plan` document, the lifecycle validates and reviews it, and a decider accepts it. Plan review happens inside the lifecycle; [Plan Review](Workflow-Plan-Review) only reads the result.

The plan's validator also bounds its size (port of tamma-desktop #509): a plan over 48 KiB is `PLAN_TOO_LARGE`, with its size and the limit in the message, and goes back through the repair loop; it is never stored. The size is the plan as later steps get it: compact JSON with non-ASCII and HTML-sensitive characters written as `\uXXXX` escapes. Every later step (task creation, task review, the PR) is given the plan whole, so it must fit their prompts (`Tamma.Core/Documents/DocumentSizeBound.cs`). Task creation's own `plan` (the detailed task breakdown) has the same bound.

## Steps

1. **Read Inputs** (line 109). Builds `issueId` as `repository#issueNumber` unless given.
2. **Compute Re-Entry Position** (line 136) and **Read Position Stage** (line 148).
3. **Fresh Run?** (line 167). A fresh run fetches the accepted decomposition first; a resumed run skips it.
4. **Fetch Accepted Decomposition** (line 171). Reads the accepted `decomposition` from [Issue Decomposition](Workflow-Issue-Decomposition), if there is one.
5. **Fetch Accepted Ambiguity Assessment** (line 187). Passes its score on when found.
6. **Dispatch Document Lifecycle** (line 199) with `documentType = plan`, `producerRole = architect`, `producerAction = plan-system-design`. Producer variables: `workItemJson`, `contextFindings` (the decomposition JSON merged ahead of `poSummary`), `poSummary`, `contextIds`, `repository`, `reviewNotes`, `revisionNumber`. Repair and revise notes go into `contextFindings`. When no rules are given, the plan rules allow 3 revision rounds and 2 repair attempts (`Helpers/PlanBindingHelper.cs:59`).
7. **Read Lifecycle Exit** (line 246). Accepted → `planJson` is the document; else empty with an error.
8. **Lifecycle Accepted?** (line 274). When accepted, **Store Aggregate Plan Review** (line 280) saves a `plan-review` role finding with the decision, document id and notes.
9. **Expose Output** (line 297).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `issueId` | string | Optional anchor |
| `poSummary` | string | Product owner summary |
| `contextIds` | string | Context ids (JSON array) |
| `workItemJson` | string | Work item |
| `reviewNotes` | string | Notes from an earlier review |
| `revisionNumber` | int | Revision count from the caller |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules. From the tenant start route the server passes the tenant's own `plan` rules; a person can't set them |

## Outputs

| Output | Description |
|--------|-------------|
| `planJson` | The accepted plan, or empty |
| `error` | Failure detail |
| `status` | `completed` when accepted, else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Plan document id |
| `decision` | `approved` when accepted, else `needsHuman` (`Helpers/PlanBindingHelper.cs:84`) |
| `reviewNotes` | The decider's notes |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `architect` / `plan-system-design` |

## Events

None of its own; see [Document Lifecycle](Workflow-Document-Lifecycle#events).

## Known gaps

- Single Issue Cycle passes `conventions` (`SingleIssueCycleWorkflow.cs:582`); this workflow ignores it.
- `decision` only ever takes two values, so the defer, split and needs-modification branches in Single Issue Cycle cannot be reached.

---

_See also: [Plan Review](Workflow-Plan-Review) · [Task Creation](Workflow-Task-Creation) · [Issue Decomposition](Workflow-Issue-Decomposition) · [Workflows](Workflows)_
