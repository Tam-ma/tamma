# Workflow: Design Proposal Delivery

| | |
|---|---|
| **Definition ID** | `design-proposal-delivery` |
| **Class** | `DesignDeliveryWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DesignDeliveryWorkflow.cs` |
| **Started by** | [Document Lifecycle](Workflow-Document-Lifecycle), through its `deliveryWorkflowDefinitionId` input. Only [Design Proposal](Workflow-Design-Proposal) sets that input to this workflow (`DesignProposalWorkflow.cs:183`). |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

Posts a drafted design proposal to the issue before a human is asked to accept it, and records the matching events. The accept gate itself is in the parent lifecycle.

## Steps

1. **Read Inputs** (line 42). Reads the inputs and counts the alternatives in `documentJson`.
2. **Emit Proposal Generated** (line 60) → `DESIGN.PROPOSAL.GENERATED`.
3. **Deliver Design Proposal** (line 71, `DeliverDesignProposalActivity`). Posts the proposal to the issue through the Tamma API.
4. **Emit Proposal Delivered** (line 84) → `DESIGN.PROPOSAL.DELIVERED`, with the delivery channel (default `api`).

It is a plain sequence. There is no failure branch.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | string (GUID) | Lifecycle session id |
| `issueId` | string | Issue id |
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `documentJson` | string | The drafted proposal |
| `tenantId` | string | Tenant scope |

## Outputs

None.

## Dispatches

None.

## Events

`DESIGN.PROPOSAL.GENERATED`, `DESIGN.PROPOSAL.DELIVERED`.

## Known gaps

- `DESIGN.PROPOSAL.DELIVERED` is emitted after the delivery step whatever its result. The workflow does not branch on `deliveryResult`; it only reads its channel (line 91).

---

_See also: [Design Proposal](Workflow-Design-Proposal) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
