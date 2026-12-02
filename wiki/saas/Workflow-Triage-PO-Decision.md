---
title: "Workflow: Triage PO Decision"
---

**Definition ID:** `triage-po-decision`
**Class:** `TriagePODecisionWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TriagePODecisionWorkflow.cs`

## Purpose

The decision step of [Triage Item Cycle](Workflow-Triage-Item-Cycle). It is a thin binding over the [Document Lifecycle](Document-Lifecycle) (`produce → validate → review → revise → accept`) that produces a `TriageDecision` document. The producer is `product_owner / triage-intake`. The 4-role panel (security, developer, devops, QA) is the lifecycle's review stage.

The decision is accepted by the panel like any other document. It is no longer always escalated to a person: a decision the panel does not accept marks the issue `tamma:needs-human`.

## Decision fields

| Field | Values | Required |
|---|---|---|
| `kind` | `ui-bug`, `backend-bug`, `security-bug`, `feature`, `docs`, `design`, `test`, `investigation`, `chore`, `question` | yes |
| `priority` | `p0`–`p3` (also `urgent`, `high`, `normal`, `low`) | yes |
| `automation` | `auto`, `assist`, `needs-human` (also `tamma-auto`, `tamma-assist`) | yes |
| `complexity` | `trivial`, `simple`, `medium`, `complex`, `epic` | yes |
| `split` | `true` when the work has two or more parts that can be built and reviewed on their own | no (default `false`) |
| `splitReason` | Why to split | when `split` is `true` |
| `type` | `bug`, `feature`, `chore`, `security`, `docs`, `question` | no — derived from `kind` when missing |
| `reasoning` | Short explanation | yes |

Out-of-vocabulary values are validation failures, never silently clamped. Labels people set on the issue are hints only.

## Inputs

| Input | Description |
|---|---|
| `repository` | `owner/repo` |
| `itemJson` | The requirement: the item JSON, with clarified answers, assumption and acceptance criteria added by triage |
| `contextJson` | Triage findings |
| `issueId` | Item key |
| `tenantId` | Tenant id |

## Outputs

| Output | Description |
|---|---|
| `decisionJson` | The accepted `TriageDecision` body (plus legacy fields) |
| `documentJson` / `documentId` | The accepted document and its id |
| `outcome` | Lifecycle outcome (accepted, escalated, failed) |
| `callSucceeded` | True when a decision was produced |

---

_See also: [Triage Item Cycle](Workflow-Triage-Item-Cycle) | [Issue Triage](Workflow-Issue-Triage) | [Workflows Index](Workflows)_
