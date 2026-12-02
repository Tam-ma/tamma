# Workflow: Acceptance Criteria Authoring

| | |
|---|---|
| **Definition ID** | `acceptance-criteria-authoring` |
| **Class** | `AcceptanceCriteriaAuthoringWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/AcceptanceCriteriaAuthoringWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Writes acceptance criteria for an issue as an `acceptance-criteria` document. It uses the accepted clarification and findings for the issue when they exist. There is one such document per issue, so it uses the plain anchor `repository#issueNumber`.

## Steps

1. **Read Inputs** (line 124).
2. **Compute Re-Entry Position** (line 158) and **Read Position Stage** (line 170).
3. **Fresh Run?** (line 188). A fresh run emits **ACCEPTANCE_CRITERIA.STARTED** (line 193), then **Fetch Accepted Clarification** (line 205) and **Fetch Accepted Findings** (line 218).
4. **Fetch Accepted Ambiguity Assessment** (line 234).
5. **Dispatch Document Lifecycle** (line 246) with `documentType = acceptance-criteria`, `producerRole = product_owner`, `producerAction = define-acceptance-criteria`, producer variables `workItemJson`, `contextFindings` (clarification and findings) and `conventions`. Repair and revise notes go into `contextFindings`. `parentDocumentId` is the clarification id, else the findings id, else empty (`Helpers/AcceptanceCriteriaBindingHelper.cs:60`).
6. **Read Lifecycle Exit** (line 297).
7. **Drafted?** (line 325) → **ACCEPTANCE_CRITERIA.DRAFTED** (line 334). Then **Accepted?** (line 329) → **ACCEPTANCE_CRITERIA.ACCEPTED** (line 349), else **ACCEPTANCE_CRITERIA.FAILED** (line 362).
8. **Expose Output** (line 376).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `repository`, `issueNumber` | | Build the anchor |
| `issueId` | string | Optional anchor |
| `issueTitle` | string | Issue title |
| `workItemJson` | string | The work item |
| `conventions` | string | Project conventions |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted, else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Document id |
| `parentDocumentId` | Clarification or findings id used as parent |
| `acceptanceCriteriaJson` | The criteria |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `product_owner` / `define-acceptance-criteria` |

## Events

`ACCEPTANCE_CRITERIA.STARTED`, `ACCEPTANCE_CRITERIA.DRAFTED`, `ACCEPTANCE_CRITERIA.ACCEPTED`, `ACCEPTANCE_CRITERIA.FAILED`, plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it, and no workflow in the repo reads the accepted criteria.

---

_See also: [Clarifying Questions](Workflow-Clarifying-Questions) · [Research](Workflow-Research) · [Workflows](Workflows)_
