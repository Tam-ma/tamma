# Workflow: Review Panel

| | |
|---|---|
| **Definition ID** | `review-panel` |
| **Class** | `PanelReviewWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/PanelReviewWorkflow.cs` |
| **Started by** | [Document Review](Workflow-Document-Review) when the reviewer mode is `panel` (`DocumentReviewWorkflow.cs:114`), waits for completion |
| **Waits** | None of its own |

Line references without a path point into the source file above.

## Purpose

Runs several reviewers on one document and combines their reviews into one aggregate review. If too few reviewers produce a usable review, it returns "undecidable" with all member reviews.

## Steps

1. **Init** (line 99). Resolves the roster from the rules (`Helpers/ReviewerSelectionHelper.cs:222`), the decision rule (`panelDecisionRule` input, else the rules; majority or unanimous), and the minimum usable reviews (the rules' quorum, else the roster size).
2. **Emit Panel Started** (line 140, `DOCUMENT.REVIEW_PANEL_STARTED`).
3. For each known role, in a fixed order (architect, senior developer, security, developer, tester, devops, product owner, tech writer, UX designer; `Helpers/ReviewerSelectionHelper.cs:69`): **In Panel?** (line 154). Yes → **Dispatch Review** (line 158, [Review Single Reviewer](Workflow-Review-Single-Reviewer), waits) → **Capture Review** (line 180). Members run one after another, not in parallel.
4. **Aggregate Results** (line 194). Combines the usable reviews with the decision rule.
5. **Decided?** (line 243).
   - Yes → **Build Aggregate Envelope** (line 248) → `DOCUMENT.PRODUCED.SUCCESS` → `DOCUMENT.VALIDATED.SUCCESS` → `DOCUMENT.REVIEW_PANEL_COMPLETED` → outputs.
   - No → `DOCUMENT.REVIEW_PANEL_UNDECIDABLE` (line 302) → outputs with `success = false`.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `subjectJson` | string | What is reviewed |
| `contentJson` | string | Document payload |
| `variablesJson` | string | Reviewer prompt variables |
| `feedbackVariableName` | string | Optional; carries repair notes |
| `documentTypeKey` | string | Document type |
| `issueId`, `correlationId` | string | Anchors |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Roster, quorum and decision rule |
| `panelDecisionRule` | string | Optional override |

## Outputs

| Output | When | Description |
|--------|------|-------------|
| `success` | always | `true` when decided |
| `reviewJson` | decided | Aggregate review |
| `reviewEnvelopeJson` | decided | Aggregate review document |
| `reviewDocumentId` | decided | Its id |
| `undecidableReason` | undecided | Why |
| `memberReviewsJson` | always | All member results |

## Dispatches

| Child | When |
|-------|------|
| [Review Single Reviewer](Workflow-Review-Single-Reviewer) | Once per roster role |

## Events

`DOCUMENT.REVIEW_PANEL_STARTED`, `DOCUMENT.REVIEW_PANEL_COMPLETED`, `DOCUMENT.REVIEW_PANEL_UNDECIDABLE`, and `DOCUMENT.PRODUCED.SUCCESS` / `DOCUMENT.VALIDATED.SUCCESS` for the aggregate (`apps/tamma-elsa/src/Tamma.Activities/Documents/DocumentEvents.cs`).

## Known gaps

- Members run in sequence, so a panel takes as long as all its reviewers together.

---

_See also: [Document Review](Workflow-Document-Review) · [Review Single Reviewer](Workflow-Review-Single-Reviewer) · [Workflows](Workflows)_
