# Workflow: Ambiguity Scoring

| | |
|---|---|
| **Definition ID** | `ambiguity-scoring` |
| **Class** | `AmbiguityScoringWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/AmbiguityScoringWorkflow.cs` |
| **Started by** | [Triage Ambiguity](Workflow-Triage-Ambiguity) and the [Single Issue Cycle](Workflow-Single-Issue-Cycle) fallback, both awaited. |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision) |

Line references without a path point into the source file above.

## Purpose

Scores how unclear a requirement is and produces an `ambiguity-assessment` document. Other bindings read the latest accepted assessment and pass its score to [Document Lifecycle](Workflow-Document-Lifecycle), which escalates documents whose score is at or above the threshold (default 0.7).

## Steps

1. **Read Inputs** (line 81).
2. **Compute Re-Entry Position** (line 101) and **Read Position Stage** (line 113), on `issueId` and document type `ambiguity-assessment`.
3. **Fresh Run?** (line 131). A fresh run emits **AMBIGUITY.STARTED** (line 136) first.
4. **Dispatch Document Lifecycle** (line 148) with `documentType = ambiguity-assessment`, `producerRole = product_owner`, `producerAction = score-ambiguity`, producer variables `workItemJson` (the `requirement` input), `contextFindings` (the `context` input) and an empty `conventions`.
5. **Read Lifecycle Exit** (line 174). Reads score, ambiguity count and confidence. A run "has an assessment" when the lifecycle accepted it, or escalated it with `ambiguity-above-threshold`.
6. **Has Assessment?** (line 203).
   - No → **Emit AMBIGUITY.FAILED** (line 256).
   - Yes, and this run only re-entered an accepted document → output.
   - Yes → **Emit AMBIGUITY.SCORED** (line 212), then **Ambiguity Above Threshold?** (line 225): yes → **AMBIGUITY.CLARIFICATION_TRIGGERED** (line 230); no → **AMBIGUITY.BELOW_THRESHOLD** (line 243).
7. **Expose Output** (line 268).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional session id |
| `issueId` | string | Anchor for the document store |
| `requirement` | string | The requirement to score |
| `context` | string | Extra context |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules; also sets the threshold |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `scored` when there is an assessment, else the lifecycle status |
| `score` | Ambiguity score |
| `ambiguityCount` | Number of ambiguities found |
| `confidence` | Confidence of the score |
| `threshold` | Threshold in effect |
| `decision` | `clarify` (above threshold), `proceed` (accepted), or empty |
| `assessment` | The assessment document JSON |
| `outcome` | Lifecycle escalation outcome, if any |
| `documentId` | Assessment document id |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `product_owner` / `score-ambiguity` |

## Events

`AMBIGUITY.STARTED`, `AMBIGUITY.SCORED`, `AMBIGUITY.CLARIFICATION_TRIGGERED`, `AMBIGUITY.BELOW_THRESHOLD`, `AMBIGUITY.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Ambiguity/AmbiguityEvents.cs:44`), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it, so the "fetch accepted ambiguity assessment" step in the other bindings normally finds nothing.
- An above-threshold assessment ends as an escalation, not an accepted document. The other bindings only read accepted assessments, so they never see a high score.
The issue cycle starts [Clarifying Questions](Workflow-Clarifying-Questions) on `decision = clarify` and proceeds on `proceed`. A missing or unexpected decision fails the cycle. The `AMBIGUITY.CLARIFICATION_TRIGGERED` event does not drive that decision.

---

_See also: [Clarifying Questions](Workflow-Clarifying-Questions) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
