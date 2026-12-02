# Workflow: Plan Review

| | |
|---|---|
| **Definition ID** | `plan-review` |
| **Class** | `PlanReviewWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/PlanReviewWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:376`), waits for completion |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

A read-only shim. The plan is now reviewed inside the plan's [document lifecycle](Workflow-Document-Lifecycle) (started by [Plan Generation](Workflow-Plan-Generation)). This workflow reads the latest accepted plan from the document store and returns it in the old Plan Review output shape, so Single Issue Cycle keeps working.

It makes no LLM calls and starts no child workflows. Running it twice gives the same answer.

## Steps

1. **Read Inputs** (line 75). When `issueId` is empty it is derived from `repository` and `issueNumber`.
2. **Compute Re-Entry Position** (line 98). Reads where the `plan` document of this issue stands, for resume support.
3. **Fetch Latest Accepted Plan** (line 111). Reads the latest accepted `plan` document and its review history.
4. **Map To Legacy Outputs** (line 125). Accepted plan found → `decision = approved` and the accepted plan body. Not found → `decision = needsHuman` and the input `planJson` passed through.
5. **Expose Output** (line 143).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `issueId` | string | Optional. Derived when empty. |
| `planJson` | string | Returned unchanged when no accepted plan exists |
| `contextIds` | string | Read but not used |
| `workItemJson` | string | Read but not used |
| `tenantId` | string | Tenant scope for the store reads |

## Outputs

| Output | Description |
|--------|-------------|
| `decision` | `approved` or `needsHuman`. `needsModification` is no longer produced. |
| `planJson` | Accepted plan body, or the input plan |
| `reviewNotes` | One fixed sentence for each case |
| `deferred` | Always `[]` |
| `split` | Always `[]` |
| `discussionLog` | Review rounds built from the plan's lineage |
| `suggestionsJson` | Always `[]` |

## Dispatches

None.

## Events

None of its own.

## Known gaps

- The 7-role panel debate described in older docs no longer exists here. The review happens in the plan lifecycle's review stage.

---

_See also: [Plan Generation](Workflow-Plan-Generation) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
