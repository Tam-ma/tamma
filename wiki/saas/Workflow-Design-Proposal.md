# Workflow: Design Proposal

| | |
|---|---|
| **Definition ID** | `design-proposal` |
| **Class** | `DesignProposalWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DesignProposalWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) for a `design` task (`SingleIssueCycleWorkflow.cs:1128`), waits for completion |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Writes a design proposal (a `design` document with alternatives) for a requirement. Before the accept decision, the lifecycle runs [Design Proposal Delivery](Workflow-Design-Proposal-Delivery) to post the proposal where a human can read it.

## Steps

1. **Read Inputs** (line 90). Makes a new `sessionId` when none is given.
2. **Compute Re-Entry Position** (line 113) and **Read Position Stage** (line 125), on `issueId` and document type `design`.
3. **Fetch Accepted Ambiguity Assessment** (line 146).
4. **Dispatch Document Lifecycle** (line 158) with `documentType = design`, `producerRole = architect`, `producerAction = propose-design`, producer variables `workItemJson` (the `requirement`), `contextFindings` (the `constraints`), `repository`, `conventions`. It also passes `sessionId`, `deliveryWorkflowDefinitionId = design-proposal-delivery`, `repository` and `issueNumber`.
5. **Read Lifecycle Exit** (line 201). Counts alternatives.
6. **Approved?** (line 226) → **DESIGN.PROPOSAL.APPROVED** (line 235). Else **Rejected?** (line 230) → **DESIGN.PROPOSAL.REJECTED** (line 247). Else **DESIGN.PROPOSAL.FAILED** (line 259).
7. **Expose Output** (line 271).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `issueId` | string | Anchor for the document store |
| `requirement` | string | What to design |
| `repository`, `issueNumber` | | Where the delivery posts the proposal |
| `constraints` | string | Constraints |
| `conventions` | string | Project conventions |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `approved`, `rejected`, or the lifecycle status |
| `designProposal` | The design document JSON |
| `approved` | `true` when accepted |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Design document id |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `architect` / `propose-design`; the lifecycle dispatches [Design Proposal Delivery](Workflow-Design-Proposal-Delivery) |

## Events

`DESIGN.PROPOSAL.APPROVED`, `DESIGN.PROPOSAL.REJECTED`, `DESIGN.PROPOSAL.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Design/DesignEvents.cs`). The delivery child emits `DESIGN.PROPOSAL.GENERATED` and `DESIGN.PROPOSAL.DELIVERED`. Plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Every run of the same issue shares the anchor `repository#issueNumber`. A second design task for the same issue re-enters the first task's accepted design instead of writing a new one.
- `DESIGN.REVIEW.TIMED_OUT` is defined but nothing emits it; the accept gate has no timeout.

---

_See also: [Design Proposal Delivery](Workflow-Design-Proposal-Delivery) · [ADR Authoring](Workflow-ADR-Authoring) · [Workflows](Workflows)_
