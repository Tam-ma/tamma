# Workflow: Threat Modeling

| | |
|---|---|
| **Definition ID** | `threat-model` |
| **Class** | `ThreatModelWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ThreatModelWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision, 24 hours by default) |

Line references without a path point into the source file above.

## Purpose

Writes the threat model for an issue's planned change, as a `threat-model` document: the assets the change puts at risk, the threats against each (with a STRIDE category), the mitigation the plan contains, and the risk left after that mitigation. It uses the issue's accepted plan (what is modelled) and accepted design when they exist.

**Only a person may accept open high risk.** If any threat has high or critical risk left, or has no mitigation, neither the orchestrator nor the API can accept the model, whatever the autonomy level. A note in the model saying who the risk goes to does not count as a mitigation. The rule belongs to the document type and is enforced by the lifecycle's guardrails, so this workflow adds no branch of its own (see *Documents only a person may accept* in [Document Lifecycle](Workflow-Document-Lifecycle)). A fully mitigated model can be accepted automatically only at autonomy 45 or above. Below 45 the acceptance rules say a person accepts every threat model (`acceptorRequirement: human`, the shipped floor), so the orchestrator hands it to `security` too. A tenant's own threat-model rule is used as written and can change this.

**Tools off.** The template (`security/threat-model.md`) declares `enableTools: false` and this binding does not opt in to producer tools. The model may credit only the mitigations the plan contains; reading the code would let it credit ones the plan does not, and hide open risk from the person who must accept it.

`threat-model` has one producer, so the document is kept at the plain issue anchor, `repository#issueNumber`.

## Steps

1. **Read Inputs** (line 119). The tenant must be a verified, non-empty id (`TenantRunScope.Require`).
2. **Inputs Valid?** (line 158). Without a verified tenant the run ends `failed` with **THREAT_MODEL.AUTHORING.FAILED** before reading anything.
3. **Compute Re-Entry Position** (line 164) and **Read Position Stage** (line 176).
4. **Fresh Run?** (line 194). Only a fresh run emits **THREAT_MODEL.AUTHORING.STARTED** (line 199). A fresh run and a re-entry both go on to **Fetch Accepted Plan** (line 211) and **Fetch Accepted Design** (line 226), so a revision made after a crash keeps its inputs and its lineage parent.
5. **Read Consumed Context** (line 243) and **Consumed Documents Readable?** (line 260). A missing document is fine: the model is written without it. A read that failed ends the run `failed` with **THREAT_MODEL.AUTHORING.FAILED**; its detail names the read and the reason (`Helpers/ThreatModelBindingHelper.cs:136`), and no model is written.
6. **Fetch Accepted Ambiguity Assessment** (line 266).
7. **Dispatch Document Lifecycle** (line 278) with `documentType = threat-model`, `producerRole = security`, `producerAction = threat-model`, producer variables `workItemJson`, `planJson` (the accepted plan), `contextFindings` (the accepted design) and `conventions`. Repair and revise notes go into `contextFindings`. `parentDocumentId` is the plan id, else the design id, else empty. `decisionExpiryMinutes` bounds the accept decision.
8. **Read Lifecycle Exit** (line 319).
9. **Drafted?** (line 344) → **THREAT_MODEL.AUTHORING.DRAFTED** (line 353). Then **Accepted?** (line 348) → **THREAT_MODEL.AUTHORING.ACCEPTED** (line 368), else **THREAT_MODEL.AUTHORING.FAILED** (line 382).
10. **Expose Output** (line 396).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `repository`, `issueNumber` | | Build the anchor |
| `issueId` | string | Optional anchor |
| `issueTitle` | string | Issue title |
| `workItemJson` | string | The work item |
| `conventions` | string | Project conventions |
| `tenantId` | string | Required; a verified, non-empty tenant id |
| `acceptanceRulesJson` | string | Optional rules |
| `decisionExpiryMinutes` | int | Optional; how long the accept decision may wait. A missing, zero or negative value means 1440 (24 hours). When it runs out the model ends `decision-expired`. |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted; `failed` when the tenant is missing or a consumed document could not be read; else the lifecycle status (`escalated` when an automated accept was refused) |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Document id |
| `parentDocumentId` | Plan or design id used as parent |
| `threatModelJson` | The threat model |
| `openHighRiskCount` | Threats with high or critical risk left, or no mitigation. 0 also when the body could not be read; the events' `unreadable` flag tells the two apart |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `security` / `threat-model` |

Reviewed by a single `security` reviewer (the type's acceptance row).

## Events

`THREAT_MODEL.AUTHORING.STARTED`, `THREAT_MODEL.AUTHORING.DRAFTED` (consumed ids, threat count, open high-risk count), `THREAT_MODEL.AUTHORING.ACCEPTED` (threat count and the open high-risk ids; above zero means a person accepted). Both carry `unreadable`: when it is `true` the body could not be checked against the rule, `unreadableReason` says why, and the counts of zero mean "not known", not "nothing open", `THREAT_MODEL.AUTHORING.FAILED` (an error event), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it.
- Plan Generation does not read the accepted threat model yet; it can be read by issue id from the document store.
- Open high-risk threats are not turned into security tasks.

---

_See also: [Document Lifecycle](Workflow-Document-Lifecycle) · [Plan Generation](Workflow-Plan-Generation) · [Workflows](Workflows)_
