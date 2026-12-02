# Workflow: Triage Item Cycle

| | |
|---|---|
| **Definition ID** | `triage-item-cycle` |
| **Class** | `TriageItemCycleWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TriageItemCycleWorkflow.cs` |
| **Started by** | [Issue Triage](Workflow-Issue-Triage), once per untriaged item, fire and forget (`IssueTriageWorkflow.cs:117`) |
| **Waits** | Inside its two children (each has a [Document Lifecycle](Workflow-Document-Lifecycle) accept gate) |

Line references without a path point into the source file above.

## Purpose

Triages one issue or pull request: gather context, get a product owner decision (reviewed by a panel), then apply labels and a comment. It fails closed: no labels are applied unless the decision is usable.

## Steps

1. **Initialize** (line 95). The item key is `repository#number`, or `repository:source:title` when there is no number (`Helpers/TriageItemCycleHelper.cs:68`).
2. **Compute Re-Entry Position** (line 116) on the item key and document type `triage-decision`, then **Read Position Stage** (line 128).
3. **Already Complete?** (line 149). Yes → **TRIAGE.ISSUE.COMPLETED** (re-entry) → result `triaged` → finish. Labels are not applied again.
4. **TRIAGE.ISSUE.STARTED** (line 156).
5. **Gather Triage Context** (line 165). Dispatches [Triage Context Gathering](Workflow-Triage-Context-Gathering) and waits. **Extract Context** (line 181).
6. **Context Gathered?** (line 207). No → reason `context-failed` → output `triageSkipped = true` → **TRIAGE.ISSUE.SKIPPED** → result `skipped`.
7. **PO Decision** (line 215). Dispatches [Triage PO Decision](Workflow-Triage-PO-Decision) and waits. **Extract Decision** (line 233).
8. **Decision OK?** (line 267). No → reason `decisionUnusable[:status]` → **TRIAGE.ISSUE.FAILED** → result `failed`.
9. **Build Apply Inputs** (line 274). Drops labels outside the allowed list and renders the comment from the parsed decision.
10. **TRIAGE.LABELS.INVALID** (line 289), then a `failed` result is written first (line 304) so a crash during apply is not reported as success.
11. **Apply Labels & Comment** (line 317, `ApplyTriageResultActivity`).
    - Success → **TRIAGE.ISSUE.COMPLETED** → result `triaged`.
    - Failure → reason `applyFailed` → **TRIAGE.ISSUE.FAILED** → result `failed`.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `itemJson` | string | The issue or PR |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `itemResult` | Item key, outcome (`triaged`, `skipped`, `failed`), decision status, reason |
| `triageSkipped` | `true` when context gathering failed |
| `skipReason` | Reason when skipped |

## Dispatches

| Child | When |
|-------|------|
| [Triage Context Gathering](Workflow-Triage-Context-Gathering) | Always on a fresh run |
| [Triage PO Decision](Workflow-Triage-PO-Decision) | After context succeeds |

## Events

`TRIAGE.ISSUE.STARTED`, `.COMPLETED`, `.SKIPPED`, `.FAILED`, `TRIAGE.LABELS.INVALID` (`apps/tamma-elsa/src/Tamma.Activities/ADL/TriageCycleEvents.cs`), plus the children's events.

## Known gaps

- `TRIAGE.LABELS.INVALID` is emitted for every usable decision, even when no label was dropped (line 514 connects it without a check).
- The default triage rules always escalate `triage-intake` (`Helpers/TriageBindingHelper.cs:155`). When the orchestrator handles the accept request, it escalates at once (`apps/tamma-elsa/src/Tamma.Api/Services/Orchestrator/OrchestratorAgentInstance.cs:216`). The PO decision then returns its needs-human fallback, and this workflow marks the item `failed` without applying labels (`Helpers/TriageItemCycleHelper.cs:222`). Unless a human accepts the decision first, no item gets labels.

---

_See also: [Issue Triage](Workflow-Issue-Triage) · [Triage Context Gathering](Workflow-Triage-Context-Gathering) · [Triage PO Decision](Workflow-Triage-PO-Decision) · [Workflows](Workflows)_
