# Workflow: ADR Authoring

| | |
|---|---|
| **Definition ID** | `adr-authoring` |
| **Class** | `AdrAuthoringWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/AdrAuthoringWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Writes an Architecture Decision Record as a `prose` document. It uses the accepted design and findings for the issue when they exist; an ADR can also be written from the work item alone.

The document is stored under a scoped anchor `repository#issueNumber#adr` (line 142), so it does not collide with other prose documents for the same issue.

## Steps

1. **Read Inputs** (line 119). Resolves `audience` against a fixed list; an unknown value becomes `engineering` (`Helpers/AdrBindingHelper.cs:36`).
2. **Compute Re-Entry Position** (line 152) and **Read Position Stage** (line 164), on the scoped anchor.
3. **Fresh Run?** (line 182). A fresh run emits **ADR.STARTED** (line 187), then **Fetch Accepted Design** (line 201) and **Fetch Accepted Findings** (line 214) on the unscoped issue id.
4. **Fetch Accepted Ambiguity Assessment** (line 232).
5. **Dispatch Document Lifecycle** (line 244) with `documentType = prose`, `producerRole = architect`, `producerAction = write-adr`, producer variables `workItemJson`, `findings` (design, findings and `decisionContext` under headings) and `audience`. Repair and revise notes go into `findings`.
6. **Read Lifecycle Exit** (line 287).
7. **Drafted?** (line 309): a document id came back → **ADR.DRAFTED** (line 318). Then **Accepted?** (line 313) → **ADR.ACCEPTED** (line 331), else **ADR.FAILED** (line 344).
8. **Expose Output** (line 358).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `repository`, `issueNumber` | | Build the anchor |
| `issueId` | string | Optional anchor |
| `workItemJson` | string | The work item |
| `decisionContext` | string | Extra context for the decision |
| `audience` | string | Reader; default `engineering` |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted, else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Prose document id |
| `adrJson` | The ADR body |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `architect` / `write-adr` |

## Events

`ADR.STARTED`, `ADR.DRAFTED`, `ADR.ACCEPTED`, `ADR.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Adr/AdrEvents.cs`), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it.
- The accepted ADR is stored as a document only. Nothing writes it into the repository.

---

_See also: [Design Proposal](Workflow-Design-Proposal) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
