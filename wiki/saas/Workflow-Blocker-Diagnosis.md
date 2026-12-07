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

1. **Capture Inputs** (line 126). Skill level is at least 1. Branch defaults to `feature/{storyId}`.
2. **Collect signals** (line 149): Git activity, CI status, inactivity, communication.
3. **Aggregate Signals** (line 191).
4. **AI Diagnosis** (line 224). [LLM Call](Workflow-LLM-Call) as `senior_developer` / `resolve-blocker`. The signals go in as data only (`BuildDiagnosisPrompt`); the template states the task and the reply shape.
5. **Classify Blocker** (line 252) → **BLOCKER.DIAGNOSED.SUCCESS** (line 270).
6. **Determine Start Level** (line 286). Skill level 1–2 starts at guidance; higher starts at hint.
7. Each level runs only if it is the current level and the blocker is not resolved:
   - **Hint**, **Guidance** and **Assistance** each call [LLM Call](Workflow-LLM-Call) as `senior_developer` / `mentor-feedback` (`BuildHelpCall`, line 997) with the diagnosis as `analysis`, the skill level, and a help style: `hint`, `guidance` or `example`. The reply text is recorded in the feedback as `[Level] text`, or `[Level] no help text: the help call failed` (`FormatHelpFeedback`). Each level emits **BLOCKER.RESOLUTION_ATTEMPTED**, checks progress, and emits **BLOCKER.PROGRESS_DETECTED** or **BLOCKER.PROGRESS_TIMED_OUT**. No progress moves to the next level.
   - **Escalation** (line 841). **BLOCKER.ESCALATED**, then waits for the senior or the timeout.
8. **Emit Terminal** (line 356): **BLOCKER.RESOLVED**, **BLOCKER.TIMED_OUT**, or escalated.
9. **Set Blocker Output** (line 375).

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
| [LLM Call](Workflow-LLM-Call) | `senior_developer` / `resolve-blocker`, `senior_developer` / `mentor-feedback` (three help styles) |

## Events

`BLOCKER.DIAGNOSED.SUCCESS`, `BLOCKER.RESOLUTION_ATTEMPTED`, `BLOCKER.PROGRESS_DETECTED`, `BLOCKER.PROGRESS_TIMED_OUT`, `BLOCKER.ESCALATED`, `BLOCKER.RESOLVED`, `BLOCKER.TIMED_OUT` (`apps/tamma-elsa/src/Tamma.Activities/Blocker/BlockerEvents.cs:50`).

## Known gaps

- Mentorship passes an empty `repository` and `branchName` (`MentorshipWorkflow.cs:524`), so the Git and CI signals have nothing to read.
- The help text is recorded in `BlockerResolution` feedback, but [Mentorship](Workflow-Mentorship) does not read the blocker result, so the text does not reach the junior yet.
- Progress is checked with a wait of 0 minutes (line 584), so a level gives the junior no time before the next one starts.

---

_See also: [Mentorship](Workflow-Mentorship) · [Assessment](Workflow-Assessment) · [Workflows](Workflows)_
