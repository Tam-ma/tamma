# Workflow: Backlog Prioritization

| | |
|---|---|
| **Definition ID** | `backlog-prioritization` |
| **Class** | `BacklogPrioritizationWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/BacklogPrioritizationWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Orders a set of backlog items and stores the result as a `backlog-ordering` document. For each item it looks up what earlier workflows already found (triage decision, research findings, triage-context findings) and gives that to the product owner as evidence.

The document is anchored on the set, not on one issue: `backlog:{repository}:{backlogScope}` (`Helpers/BacklogBindingHelper.cs:116`).

## Steps

1. **Read Inputs** (line 153). Parses `itemsJson`, picks the items that can be looked up (at most 50, `Helpers/BacklogBindingHelper.cs:140`), records the others as misses, and builds the anchor.
2. **Compute Re-Entry Position** (line 190) and **Read Position Stage** (line 202), on the anchor.
3. **Fresh Run?** (line 220). A fresh run emits **BACKLOG.GROOMING.STARTED** (line 225) and runs **Gather Ranking Evidence** (line 333), a loop over the items:
   - **Fetch Item Triage Decision** (line 254), accepted `triage-decision`;
   - **Fetch Item Research Findings** (line 268), accepted `findings`;
   - **Fetch Item Triage-Context Findings** (line 283), accepted `findings` under `item#triage-context`;
   - **Append Item Evidence** (line 297), counts hits.
4. **Fetch Accepted Ambiguity Assessment** (line 362), on the anchor.
5. **Dispatch Document Lifecycle** (line 374) with `documentType = backlog-ordering`, `producerRole = product_owner`, `producerAction = prioritize-backlog`, producer variables `itemsJson`, `repoContext`, `evidence`. Repair and revise notes go into `evidence`.
6. **Read Lifecycle Exit** (line 417). Accepted → the ordered items; else `[]`.
7. **Ordered?** (line 442) → **BACKLOG.GROOMING.ORDERED** (line 451). Then **Accepted?** (line 446) → **BACKLOG.GROOMING.ACCEPTED** (line 470), else **BACKLOG.GROOMING.FAILED** (line 483).
8. **Expose Output** (line 497).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional |
| `repository` | string | `owner/repo` |
| `backlogScope` | string | Name of the set (part of the anchor) |
| `itemsJson` | string | Items to order (JSON array) |
| `repoContext` | string | Repository context |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted, else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Ordering document id |
| `orderingJson` | Ordered items, or `[]` |
| `backlogAnchor` | The anchor the ordering was stored under |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `product_owner` / `prioritize-backlog` |

## Events

`BACKLOG.GROOMING.STARTED`, `BACKLOG.GROOMING.ORDERED`, `BACKLOG.GROOMING.ACCEPTED`, `BACKLOG.GROOMING.FAILED`, plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it, and no workflow reads the accepted ordering.

---

_See also: [Triage PO Decision](Workflow-Triage-PO-Decision) · [Triage Context Gathering](Workflow-Triage-Context-Gathering) · [Workflows](Workflows)_
