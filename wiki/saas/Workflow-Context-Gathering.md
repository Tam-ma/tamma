# Workflow: Context Gathering

| | |
|---|---|
| **Definition ID** | `context-gathering` |
| **Class** | `ContextGatheringWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ContextGatheringWorkflow.cs` |
| **Started by** | All wait for completion: [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:541`), [Research](Workflow-Research) (`ResearchWorkflow.cs:157`), [Issue Decomposition](Workflow-Issue-Decomposition) (`IssueDecompositionWorkflow.cs:197`), [Assessment](Workflow-Assessment) (`AssessmentWorkflow.cs:140`), [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:450`) |
| **Waits** | None of its own |

Line references without a path point into the source file above.

## Purpose

Scans the repository for one work item from five role views, one after another, and ends with a product owner summary. Each role sees the findings of the roles before it. Each role's findings are stored as soon as they exist, so a later failure does not lose them.

## Steps

1. **Initialize** (line 68). Guesses the item type (`bug`, `security`, `test`, `docs`, else `feature`) by text search in `workItemJson`.
2. Five scans in a fixed order: developer, tester, security, devops, architect. Each one:
   - dispatches [LLM Call](Workflow-LLM-Call) with `action = context-scan`, tools on, and the earlier roles' findings as `previousFindings` (line 293);
   - extracts the reply;
   - stores it with `StoreRoleFindingActivity` (line 376).
3. **PO Review** (line 156). [LLM Call](Workflow-LLM-Call) as `product_owner` / `summarize-stakeholder` with all five findings, tools off.
4. **Extract PO Summary** (line 182). Takes `summary` and `links` from the first JSON object in the reply; falls back to the whole reply.
5. **Set Outputs** (line 215).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `workItemJson` | string | The work item |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `summary` | PO summary |
| `contextIds` | Ids of the stored findings (see gaps) |
| `links` | Links from the PO reply |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [LLM Call](Workflow-LLM-Call) | `developer`, `tester`, `security`, `devops`, `architect` / `context-scan` |
| [LLM Call](Workflow-LLM-Call) | `product_owner` / `summarize-stakeholder` |

## Events

None of its own.

## Known gaps

- Each store step writes its id to a new, unused variable (line 382), so `contextIds` stays `[]`. Every workflow that passes `contextIds` on gets an empty list.
- A failed scan is not detected. Its findings become `{}` and the next role runs anyway.
- Single Issue Cycle passes `conventions`; this workflow ignores it.

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Plan Generation](Workflow-Plan-Generation) · [Workflows](Workflows)_
