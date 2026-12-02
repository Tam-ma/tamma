# Workflow: Triage PO Decision

| | |
|---|---|
| **Definition ID** | `triage-po-decision` |
| **Class** | `TriagePODecisionWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TriagePODecisionWorkflow.cs` |
| **Started by** | [Triage Item Cycle](Workflow-Triage-Item-Cycle) (`TriageItemCycleWorkflow.cs:218`), waits for completion |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

The product owner decides priority, type, complexity and automation for one triage item. The result is a `triage-decision` document, reviewed by a four-role panel inside [Document Lifecycle](Workflow-Document-Lifecycle).

## Steps

1. **Read Inputs** (line 97). The anchor is `issueId`, else `repository#itemNumber`.
2. **Compute Re-Entry Position** (line 122) and **Read Position Stage** (line 134).
3. **Fresh Run?** (line 151). On a fresh run, **Inputs Present?** (line 156) checks `itemJson`. If it is not usable → **Build Skipped Decision** (line 161) → **TRIAGE.PO_DECISION.SKIPPED** → output.
4. Fresh run with input → **TRIAGE.PO_DECISION.STARTED** and **TRIAGE.PANEL.STARTED**.
5. **Fetch Accepted Ambiguity Assessment** (line 190).
6. **Dispatch Document Lifecycle** (line 202) with `documentType = triage-decision`, `producerRole = product_owner`, `producerAction = triage-intake`, producer variables `itemJson`, `contextFindings` (the `contextJson`), `repository`. Repair and revise notes go into `contextFindings`. Default rules (`Helpers/TriageBindingHelper.cs:150`): a panel of security, developer, tester and devops (`Helpers/ReviewerSelectionHelper.cs:98`), quorum 2, majority vote; `triage-intake` is on the always-escalate list, so the orchestrator never accepts it on its own (`apps/tamma-elsa/src/Tamma.Api/Services/Orchestrator/OrchestratorAgentInstance.cs:216`).
7. **Read Lifecycle Exit** (line 243). Accepted → the decision with status `ok`. Not accepted → a fallback decision that asks for a human; it never invents a clean decision.
8. Accepted → **TRIAGE.PANEL.COMPLETED** and **TRIAGE.PO_DECISION.COMPLETED** (skipped when this run only re-entered). Not accepted → **TRIAGE.PANEL.FAILED** and **TRIAGE.PO_DECISION.FAILED**.
9. **Set Outputs** (line 315).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `itemJson` | string | The issue or PR |
| `contextJson` | string | Findings from [Triage Context Gathering](Workflow-Triage-Context-Gathering) |
| `findingsDocumentId` | string | Id of those findings |
| `issueId` | string | Optional anchor |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `decisionJson` | The decision (old format) |
| `callSucceeded` | `true` when accepted |
| `documentJson` | Accepted document, else empty |
| `documentId` | Decision document id |
| `outcome` | Lifecycle escalation outcome, if any |
| `status` | `ok`, or the skipped/failed status |
| `providerUsed`, `costUsd`, `rawResponse` | Always empty or 0; kept for old callers |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `product_owner` / `triage-intake` |

## Events

`TRIAGE.PO_DECISION.STARTED`, `.COMPLETED`, `.FAILED`, `.SKIPPED`; `TRIAGE.PANEL.STARTED`, `.COMPLETED`, `.FAILED`; plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Because of the always-escalate rule, an orchestrator-decided run always ends `escalated` and returns the needs-human fallback. See [Triage Item Cycle](Workflow-Triage-Item-Cycle#known-gaps).
- `findingsDocumentId` is read (line 106) but never used, so the decision is not linked to the findings it was based on.

---

_See also: [Triage Item Cycle](Workflow-Triage-Item-Cycle) · [Triage Context Gathering](Workflow-Triage-Context-Gathering) · [Workflows](Workflows)_
