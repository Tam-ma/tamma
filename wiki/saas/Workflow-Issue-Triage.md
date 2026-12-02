# Workflow: Issue Triage

| | |
|---|---|
| **Definition ID** | `issue-triage` |
| **Class** | `IssueTriageWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/IssueTriageWorkflow.cs` |
| **Started by** | [ADL Orchestrator](Workflow-ADL-Orchestrator), through `DispatchTriageActivity` (`apps/tamma-elsa/src/Tamma.Activities/ADL/DispatchTriageActivity.cs:76`), fire and forget. No other in-repo caller. |
| **Waits** | None. Each item is dispatched without waiting. |

Line references without a path point into the source file above.

## Purpose

Finds everything in a repository that still needs triage and starts one [Triage Item Cycle](Workflow-Triage-Item-Cycle) per item. The per-item work (context, review, decision, labels) happens in that cycle.

## Steps

1. **Fetch Untriaged Items** (line 63, `FetchUntriagedItemsActivity`). Collects open issues with no triage label, open Dependabot alerts and open CodeQL alerts.
2. **Has Items?** (line 84). None → step 6.
3. **Extract Current Item** (line 94). Takes the item at the current index (`{}` if it cannot be read).
4. **Dispatch Triage Cycle** (line 115). Starts `triage-item-cycle` with `repository`, `itemJson` and `tenantId`. Does not wait. Each dispatch is independent; there is no singleton queue.
5. **Next Item** (line 137) → **More Items?** (line 146) → back to step 3, or on to step 6.
6. **Report Triage Complete** (line 156), reason `triageComplete` → **Complete**.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `tenantId` | string | Optional. Passed to each item cycle. |

## Outputs

None.

## Dispatches

| Child | Mode |
|-------|------|
| [Triage Item Cycle](Workflow-Triage-Item-Cycle) | Fire and forget, once per item |

## Events

`TRIAGE.FETCH.ITEMS.*` and `CYCLE.RESULT.REPORT.*` (start, success or failure of those activities).

## Known gaps

- The only caller passes `repository` but not `tenantId` (`DispatchTriageActivity.cs:58`), so in SaaS every item cycle runs without a tenant.
- The class comment lists a GitHub `issues.opened` webhook as a trigger. No webhook handler starts this workflow.
- The builder description (line 44) still says "singleton triage cycles"; the cycles are not singletons.

---

_See also: [Triage Item Cycle](Workflow-Triage-Item-Cycle) · [ADL Orchestrator](Workflow-ADL-Orchestrator) · [Workflows](Workflows)_
