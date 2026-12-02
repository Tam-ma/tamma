# Workflow: Clarifying Questions

| | |
|---|---|
| **Definition ID** | `clarifying-questions` |
| **Class** | `ClarifyingQuestionsWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ClarifyingQuestionsWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Twice inside [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision), and on `WaitForDocumentInputActivity` for the answers (default timeout 3 days) |

Line references without a path point into the source file above.

## Purpose

Asks a stakeholder questions about an unclear requirement, waits for the answers, and writes a clarified requirement. It runs [Document Lifecycle](Workflow-Document-Lifecycle) twice on the same `clarification` document chain: run A writes the questions, run B folds in the answers.

## Steps

1. **Read Inputs** (line 93).
2. **Compute Re-Entry Position** (line 115) and **Read Position Stage** (line 127). If a clarification is already accepted:
   - it is resolved → status `clarified`, done;
   - it holds only questions → go straight to the wait (step 5) without sending the questions again.
3. **Run A: Dispatch Clarification (Questions)** (line 170). `producerRole = product_owner`, `producerAction = clarify-requirements`, producer variables `workItemJson` (the `requirement`), `contextFindings` (the `ambiguityContext`), empty `conventions`. Not accepted → **CLARIFY.QUESTIONS.FAILED** (line 345) → status `failed`.
4. **CLARIFY.QUESTIONS.GENERATED** (line 216) → **Deliver Clarifying Questions** (line 227) → **CLARIFY.QUESTIONS.DELIVERED** (line 240). With `repository` and `issueNumber` set, the questions are posted as an issue comment through the Tamma API; otherwise the channel is `api`. A failed post is logged, not fatal (`apps/tamma-elsa/src/Tamma.Activities/Clarify/DeliverClarifyingQuestionsActivity.cs:26`).
5. **Wait For Document Input** (line 253). Suspends on the bookmark `document-input-{tenant}-{session}`. Answers arrive through `POST /elsa/api/documents/input/resume` (`apps/tamma-elsa/src/Tamma.ElsaServer/Program.cs:683`). The timeout is `Clarify:AnswerTimeoutMinutes`, default 4320 minutes (3 days).
   - Timeout → **CLARIFY.ANSWERS.TIMED_OUT** (line 367) → status `timed_out`.
6. **CLARIFY.ANSWERS.RECEIVED** (line 266) → **Run B: Dispatch Clarification (Resolution)** (line 277), `producerAction = incorporate-answers`, with the context, questions and answers in `contextFindings`.
7. Accepted → **CLARIFY.REQUIREMENTS.CLARIFIED** (line 333) → status `clarified`. Not accepted → **CLARIFY.INCORPORATION.FAILED** (line 356) → status `failed`.
8. **Expose Output** (line 403).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Session id; also part of the input bookmark |
| `issueId` | string | Anchor for the document store |
| `requirement` | string | The unclear requirement |
| `repository`, `issueNumber` | | Optional; where to post the questions |
| `ambiguityContext` | string | Why it is unclear |
| `tenantId` | string | Tenant scope |
| `acceptanceRulesJson` | string | Optional rules |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `clarified`, `failed` or `timed_out` |
| `clarifiedRequirement` | Run B's document JSON |
| `resolved` | Whether the document marks the requirement resolved |
| `outcome` | Run B's escalation outcome, if any |
| `documentId` | Run B's document id |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `product_owner` / `clarify-requirements` (run A) |
| [Document Lifecycle](Workflow-Document-Lifecycle) | `product_owner` / `incorporate-answers` (run B) |

## Events

`CLARIFY.QUESTIONS.GENERATED`, `CLARIFY.QUESTIONS.DELIVERED`, `CLARIFY.ANSWERS.RECEIVED`, `CLARIFY.REQUIREMENTS.CLARIFIED`, `CLARIFY.QUESTIONS.FAILED`, `CLARIFY.INCORPORATION.FAILED`, `CLARIFY.ANSWERS.TIMED_OUT` (`apps/tamma-elsa/src/Tamma.Activities/Clarify/ClarifyEvents.cs:53`), plus the lifecycle's `DOCUMENT.*` events.

## Known gaps

- Nothing in the repo starts it. [Ambiguity Scoring](Workflow-Ambiguity-Scoring) emits `AMBIGUITY.CLARIFICATION_TRIGGERED` but nothing turns that into a run of this workflow.
- When `sessionId` is not given a new one is made, and the caller has to read it from the output or events to send the answers.

---

_See also: [Ambiguity Scoring](Workflow-Ambiguity-Scoring) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
