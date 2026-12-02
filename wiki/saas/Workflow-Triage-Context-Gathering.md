# Workflow: Triage Context Gathering

| | |
|---|---|
| **Definition ID** | `triage-context-gathering` |
| **Class** | `TriageContextGatheringWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TriageContextGatheringWorkflow.cs` |
| **Started by** | [Triage Item Cycle](Workflow-Triage-Item-Cycle) (`TriageItemCycleWorkflow.cs:168`), waits for completion |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Scans the repository for context about one triage item (issue or pull request) and stores it as a `findings` document. Research also writes `findings` for an issue, so this workflow uses the scoped anchor `{issueId}#triage-context` (line 101).

## Steps

1. **Read Inputs** (line 82). Detects the item type and number from `itemJson`.
2. **Compute Re-Entry Position** (line 110) and **Read Position Stage** (line 122).
3. **Fresh Run?** (line 139). A fresh run emits **TRIAGE.CONTEXT.STARTED** first.
4. **Fetch Accepted Ambiguity Assessment** (line 154).
5. **Dispatch Document Lifecycle** (line 166) with `documentType = findings`, `producerRole = developer`, `producerAction = triage-context-scan`, producer variables `workItemJson` (the item), `workItemType`, `previousFindings` (parent findings for a split child, otherwise `{}`), `repository`. Repair and revise notes go into `previousFindings`.
6. **Read Lifecycle Exit** (line 202). Accepted → the findings; else `{}`.
7. Accepted → **TRIAGE.CONTEXT.COMPLETED**, unless this run only re-entered an accepted document. Not accepted → **TRIAGE.CONTEXT.FAILED**.
8. **Expose Output** (line 240).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `itemJson` | string | The issue or PR |
| `issueId` | string | Optional base anchor |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `contextJson` | Findings, or `{}` |
| `contextStatus` | `ok` or `failed` |
| `findingsDocumentId` | Findings document id |
| `outcome` | Lifecycle escalation outcome, if any |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `developer` / `triage-context-scan` |

## Events

`TRIAGE.CONTEXT.STARTED`, `TRIAGE.CONTEXT.COMPLETED`, `TRIAGE.CONTEXT.FAILED`, plus the lifecycle's `DOCUMENT.*` events. `TRIAGE.CONTEXT.EMPTY` is defined but not emitted.

## Known gaps

- None found beyond those of [Document Lifecycle](Workflow-Document-Lifecycle).

---

_See also: [Triage Item Cycle](Workflow-Triage-Item-Cycle) · [Triage PO Decision](Workflow-Triage-PO-Decision) · [Workflows](Workflows)_
