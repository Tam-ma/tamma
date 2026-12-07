# Workflow: Review Single Reviewer

| | |
|---|---|
| **Definition ID** | `review-single-reviewer` |
| **Class** | `SingleReviewerWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/SingleReviewerWorkflow.cs` |
| **Started by** | [Document Review](Workflow-Document-Review) (`DocumentReviewWorkflow.cs:135`) and [Review Panel](Workflow-Review-Panel) (`PanelReviewWorkflow.cs:158`), both wait for completion |
| **Waits** | None of its own |

Line references without a path point into the source file above.

## Purpose

Runs one reviewer and returns exactly one valid review, or a typed failure. A reply that does not fit the review contract is repaired a bounded number of times; it is never passed on as a review.

## Steps

1. **Init** (line 86). Resolves the reviewer role and action for the subject and document type (`reviewerAction` overrides the action). Reads the repair budget from the rules.
2. **Dispatch Reviewer Call** (line 127). Dispatches [LLM Call](Workflow-LLM-Call) with the role, action, `documentType = review`, the variables, and tools off. Waits.
3. **Map And Validate** (line 158). A failed call counts as a violation (`REVIEW.PRODUCER.LLM_FAILED`). Otherwise maps the reply to a review and validates it.
4. **Valid?** (line 195).
   - Yes → **Build Envelope** (line 202) → `DOCUMENT.PRODUCED.SUCCESS` → `DOCUMENT.VALIDATED.SUCCESS` → success outputs.
   - No and **Can Repair?** (line 251) → **Build Repair Feedback** (line 256, puts the violations and the review contract in the feedback variable) → back to step 2.
   - No and no budget → **Set Failure Kind** (line 271: `validation-exhausted` if any call succeeded, else `llm-failed`) → `DOCUMENT.PRODUCED.FAILED` → `DOCUMENT.VALIDATED.FAILED` → failure outputs.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `reviewerRole` | string | Reviewer role |
| `reviewerAction` | string | Optional action override |
| `subjectJson` | string | What is reviewed; required, else it throws `REVIEW.PRODUCER.SUBJECT_MISSING` |
| `contentJson` | string | Sent by both callers but not read |
| `variablesJson` | string | Prompt variables |
| `feedbackVariableName` | string | Optional; carries repair notes |
| `documentTypeKey` | string | Document type |
| `issueId`, `correlationId` | string | Anchors |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Repair budget |

## Outputs

| Output | When | Description |
|--------|------|-------------|
| `success` | always | `true` on a valid review |
| `reviewJson` | success | The review |
| `reviewEnvelopeJson` | success | The review document |
| `reviewDocumentId` | success | Its id |
| `failureKind` | failure | `validation-exhausted` or `llm-failed` |
| `violationsJson` | failure | Last violations |

## Dispatches

| Child | When |
|-------|------|
| [LLM Call](Workflow-LLM-Call) | Each attempt |

## Events

`DOCUMENT.PRODUCED.SUCCESS/FAILED`, `DOCUMENT.VALIDATED.SUCCESS/FAILED`, with document type `review`.

## Known gaps

- `contentJson` is ignored. The reviewer sees the document only through `variablesJson` (Document Review puts it in `planJson` and `documentJson`).

---

_See also: [Document Review](Workflow-Document-Review) · [Review Panel](Workflow-Review-Panel) · [LLM Call](Workflow-LLM-Call) · [Workflows](Workflows)_
