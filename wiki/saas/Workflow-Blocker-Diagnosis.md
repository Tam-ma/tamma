# Workflow: Blocker Diagnosis

| | |
|---|---|
| **Definition ID** | `blocker-diagnosis` |
| **Class** | `BlockerDiagnosisWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/BlockerDiagnosisWorkflow.cs` |
| **Started by** | [Mentorship](Workflow-Mentorship) when progress stalls (`MentorshipWorkflow.cs:515`), waits for completion |
| **Waits** | At the escalation level, `EscalateToSeniorActivity` waits for a senior: bookmark `blocker-escalation-{session}`, timeout `BlockerDiagnosis:EscalationTimeoutMinutes` (default 1440, 24 hours) |

Line references without a path point into the source file above.

## Purpose

Works out why a junior developer is stuck and helps in steps: hint, then guidance, then a code example, then a senior developer. It stops at the first step that shows progress.

## Steps

1. **Capture Inputs** (line 124). Skill level is at least 1. Branch defaults to `feature/{storyId}`.
2. **Collect signals** (line 147): Git activity, CI status, inactivity, communication.
3. **Aggregate Signals** (line 189).
4. **AI Diagnosis** (line 222). [LLM Call](Workflow-LLM-Call) as `senior_developer` / `resolve-blocker`.
5. **Classify Blocker** (line 244) → **BLOCKER.DIAGNOSED.SUCCESS** (line 262).
6. **Determine Start Level** (line 280). Skill level 1–2 starts at guidance; higher starts at hint.
7. Each level runs only if it is the current level and the blocker is not resolved:
   - **Hint** (`senior_developer` / `mentor-feedback`), **Guidance** (same), **Assistance** (`developer` / `implement-fix`). Each emits **BLOCKER.RESOLUTION_ATTEMPTED**, calls the model, checks progress, and emits **BLOCKER.PROGRESS_DETECTED** or **BLOCKER.PROGRESS_TIMED_OUT**. No progress moves to the next level.
   - **Escalation** (line 884). **BLOCKER.ESCALATED**, then waits for the senior or the timeout.
8. **Emit Terminal** (line 348): **BLOCKER.RESOLVED**, **BLOCKER.TIMED_OUT**, or escalated.
9. **Set Blocker Output** (line 369).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Mentorship session |
| `storyId`, `juniorId` | string | Story and junior |
| `skillLevel` | int | 1–5 |
| `blockerContext` | string | Optional description |
| `repository`, `branchName` | string | Where to collect signals |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `BlockerResolution` | Final status (`Resolved`, `Timeout` or `Escalated`), level reached, attempts and feedback |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [LLM Call](Workflow-LLM-Call) | `senior_developer` / `resolve-blocker`, `senior_developer` / `mentor-feedback`, `developer` / `implement-fix` |

## Events

`BLOCKER.DIAGNOSED.SUCCESS`, `BLOCKER.RESOLUTION_ATTEMPTED`, `BLOCKER.PROGRESS_DETECTED`, `BLOCKER.PROGRESS_TIMED_OUT`, `BLOCKER.ESCALATED`, `BLOCKER.RESOLVED`, `BLOCKER.TIMED_OUT` (`apps/tamma-elsa/src/Tamma.Activities/Blocker/BlockerEvents.cs:50`).

## Known gaps

- Mentorship passes an empty `repository` and `branchName` (`MentorshipWorkflow.cs:524`), so the Git and CI signals have nothing to read.
- Progress is checked with a wait of 0 minutes (line 594), so a level gives the junior no time before the next one starts.

---

_See also: [Mentorship](Workflow-Mentorship) · [Assessment](Workflow-Assessment) · [Workflows](Workflows)_
