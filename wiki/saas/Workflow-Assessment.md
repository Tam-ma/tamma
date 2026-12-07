# Workflow: Assessment

| | |
|---|---|
| **Definition ID** | `assessment` |
| **Class** | `AssessmentWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/AssessmentWorkflow.cs` |
| **Started by** | [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:530`), waits for completion |
| **Waits** | `WaitForResponseActivity` for the junior's answers: 24 hours before the first reminder by default. The wait stays open for a response. |

Line references without a path point into the source file above.

## Purpose

Checks whether a junior developer understands a story. It asks questions, waits for the answers, scores them, and updates the junior's skill profile.

## Steps

1. **Read Inputs** (line 101).
2. **Gather Context** (line 138). Dispatches [Context Gathering](Workflow-Context-Gathering) and waits. **Store Context Result** (line 155).
3. **Generate Questions** (line 171). [LLM Call](Workflow-LLM-Call) as `product_owner` / `generate-assessment-questions`, with the story context, skill level, question count and gaps from a previous attempt. **Parse** (line 196) → **Questions LLM OK?** (line 250). No → **LLM Call Error** (line 600, finish with no output).
4. **Store Questions** (line 256) → **Deliver Questions** (line 268).
5. **Wait For Response** (line 281). Bookmark `assessment-{sessionId}-{attempt}`.
   - `Timeout` → status `Timeout`, skill profile update, skill level output 1 (line 541).
   - `Responded` → step 6.
6. **Analyze Response** (line 310). [LLM Call](Workflow-LLM-Call) as `product_owner` / `analyze-assessment-response`. Parse; failure → **LLM Call Error**.
7. **Classify Result** (line 450): `Correct`, `Partial` or `Incorrect`, with confidence and next state.
8. **Update Skill Profile** (line 478) → **Set Output** (line 512).

## Response window

`Assessment:TimeoutMinutes:{level}` controls the first reminder, with a one-hour minimum. At the end of the window the activity emits `ASSESSMENT.RESPONSE.OVERDUE` and keeps waiting. Later reminders back off up to seven days. Only a resume with `Timeout = true` takes the Timeout route.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Mentorship session |
| `storyId` | string | Story |
| `juniorId` | string | Junior developer |
| `skillLevel` | int | 1–5 |
| `previousAttemptJson` | string | Earlier attempt, for its gaps |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `assessmentResult` | Classified result |
| `nextState` | Suggested next mentorship state |
| `status` | `Correct`, `Partial`, `Incorrect` or `Timeout` on a completed assessment |
| `skillLevel` | Updated skill level |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Context Gathering](Workflow-Context-Gathering) | — |
| [LLM Call](Workflow-LLM-Call) | `product_owner` / `generate-assessment-questions`, `analyze-assessment-response` |

## Events

None of its own.

## Known gaps

- It sends Context Gathering keys it does not read (`SessionId`, `StoryId`, `Purpose`, `MaxContextSize`, line 143), so context is gathered with no repository or work item.
- An LLM failure ends the run with no outputs, so the caller cannot tell why.
- Mentorship does not pass `tenantId`.

---

_See also: [Mentorship](Workflow-Mentorship) · [Blocker Diagnosis](Workflow-Blocker-Diagnosis) · [Workflows](Workflows)_
