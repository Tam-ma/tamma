# Workflow: Create Issues

| | |
|---|---|
| **Definition ID** | `create-issues` |
| **Class** | `CreateIssuesWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CreateIssuesWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle), on the `Defer` (`SingleIssueCycleWorkflow.cs:430`) and `Split` (`SingleIssueCycleWorkflow.cs:451`) review outcomes, waits for completion. See the known gap: those outcomes can no longer happen. |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

Creates one issue on the Git platform for each draft in a JSON array. It always completes, so a parent waiting on it never hangs.

## Steps

1. **Read Inputs** (line 81).
2. **Create Issues** (line 98, `CreateIssuesActivity`). Calls the engine route `POST /api/engine/create-issue` once per draft. Before creating, it lists the repo's issues and skips a draft whose title already exists, so a re-run does not create duplicates. Outcomes: `Success`, or `Failure` when any item failed.
3. **Success Outputs** (line 114) or **Failure Outputs** (line 128). Both go to **Complete**.

Empty or invalid `issuesJson` completes with 0 created.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issuesJson` | string | JSON array of issue drafts |
| `tenantId` | string | Tenant scope for the events |

## Outputs

| Output | Description |
|--------|-------------|
| `success` | `false` when any item failed |
| `createdCount` | Issues created |
| `failedCount` | Issues that failed |
| `skippedCount` | Drafts skipped because the title exists |
| `issueNumbersJson` | Numbers of the created issues |

## Dispatches

None.

## Events

`ISSUES.CREATE.STARTED`, `ISSUES.CREATE.COMPLETED`, and per item `ISSUES.CREATE_ITEM.SUCCESS`, `.FAILED` or `.SKIPPED` (`apps/tamma-elsa/src/Tamma.Activities/ADL/CreateIssuesActivity.cs:32`).

## Known gaps

- No live caller. Single Issue Cycle starts this only when Plan Review returns `defer` or `split`. [Plan Review](Workflow-Plan-Review) now returns only `approved` or `needsHuman`, with `deferred` and `split` always `[]` (`PlanReviewWorkflow.cs:151`), so those branches never run.

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Workflows](Workflows)_
