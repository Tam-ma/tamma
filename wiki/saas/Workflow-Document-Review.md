# Workflow: Document Review

| | |
|---|---|
| **Definition ID** | `document-review` |
| **Class** | `DocumentReviewWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DocumentReviewWorkflow.cs` |
| **Started by** | [Document Lifecycle](Workflow-Document-Lifecycle), the default review workflow at each review (`apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/Helpers/DocumentLifecycleHelper.cs:681`), waits for completion |
| **Waits** | None of its own |

Line references without a path point into the source file above.

## Purpose

Routes one review. It reads the reviewer selection from the acceptance rules and runs either one reviewer or a panel, then maps their output to the review contract the lifecycle expects.

## Steps

1. **Init** (line 75). Reads the rules (defaults when empty). Builds the review subject from the document id and type, unless `subjectJson` is given. Takes the document payload as `contentJson`, and passes `planJson` (the payload), `documentJson` and `workItemJson` (the work item the document answers, from the input) as reviewer variables (`BuildReviewerVariables`, line 262). Every document-review prompt renders the work item in a `[work_item]` block.
2. **Panel?** (line 110). Reviewer mode `panel` → **Dispatch Panel** (line 117, [Review Panel](Workflow-Review-Panel)). Otherwise → **Dispatch Single** (line 138, [Review Single Reviewer](Workflow-Review-Single-Reviewer)) with the rules' reviewer role. Both wait.
3. **Map Outputs** (line 159) and **Set Outputs** (line 177).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `documentJson` | string | The document under review |
| `documentType` | string | Its type |
| `issueId`, `correlationId` | string | Anchors |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Selects the reviewer mode and roles |
| `subjectJson` | string | Optional review subject |
| `workItemJson` | string | Optional; the work item the document answers |

## Outputs

| Output | Description |
|--------|-------------|
| `success` | `true` when a review was produced |
| `reviewJson` | The review |
| `reviewDocumentId` | Review document id |
| `failureKind` | From the single reviewer on failure |
| `undecidableReason` | From the panel when it could not decide |
| `memberReviewsJson` | Panel member reviews, or `[]` |

## Dispatches

| Child | When |
|-------|------|
| [Review Panel](Workflow-Review-Panel) | Reviewer mode `panel` |
| [Review Single Reviewer](Workflow-Review-Single-Reviewer) | Otherwise |

## Events

None of its own. The children emit `DOCUMENT.*` events.

## Known gaps

- `feedbackVariableName` is not passed to either child, so repair notes from a failed review reply always go to the default variable.

---

_See also: [Document Lifecycle](Workflow-Document-Lifecycle) · [Review Panel](Workflow-Review-Panel) · [Review Single Reviewer](Workflow-Review-Single-Reviewer) · [Workflows](Workflows)_
