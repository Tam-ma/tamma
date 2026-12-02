# Workflow: Mentorship

| | |
|---|---|
| **Definition ID** | `mentorship` |
| **Class** | `MentorshipWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/MentorshipWorkflow.cs` |
| **Started by** | No in-repo caller. `POST /api/mentorship/start` starts a different definition, `tamma-autonomous-mentorship`, seeded from `apps/tamma-elsa/workflows/autonomous-mentorship.json` (`apps/tamma-elsa/src/Tamma.Api/Controllers/MentorshipController.cs:88`). |
| **Waits** | Inside its children ([Assessment](Workflow-Assessment), [Blocker Diagnosis](Workflow-Blocker-Diagnosis)) and in the session activities |

Line references without a path point into the source file above.

## Purpose

Runs a whole mentorship session for a junior developer working on one story: assess understanding, plan, implement with TDD, unblock, pass quality gates, get the code reviewed, merge, and report. It is a state machine of about 28 states, one activity per state.

## Steps

The graph starts at line 802. Main path:

1. **Init Retry Limits** (line 78) → **Init Story Processing** (line 93).
2. **Context Gathering** (line 367, [Context Gathering](Workflow-Context-Gathering)) → **Validate Story** (line 100).
   - `Valid` → [Assessment](Workflow-Assessment) (line 416) → **Extract Skill Level** (line 473) → **Assess Junior** (line 111).
   - `BugIssue` → [Debugging](Workflow-Debugging) (line 551) → quality gate.
   - `Invalid` or `Error` → **Failed**.
3. **Assess Junior**:
   - `Correct` → raise skill → [LLM Call](Workflow-LLM-Call) (`senior_developer` / `mentor-feedback`, line 349) → **Plan Decomposition** (line 136).
   - `Partial` → **Clarify Requirements** (line 118), up to the basic retry limit; then escalate.
   - `Incorrect` → **Re-Explain Story** (line 125).
   - `Timeout` → **Diagnose Blocker**.
4. **Plan Decomposition** → **Review Plan** (line 143). `NeedsAdjustment` → **Adjust Plan** (line 150), within an iteration limit; otherwise start anyway.
5. **Start Implementation** (line 161) → [TDD Cycle](Workflow-TDD-Cycle) (line 534) → **Monitor Progress** (line 168).
   - `Complete` → quality gate.
   - `Stalled` → [Blocker Diagnosis](Workflow-Blocker-Diagnosis) (line 515) → **Diagnose Blocker** (line 186).
   - `Circular` → **Detect Pattern** (line 175). `Slowing` → **Provide Guidance**.
6. **Diagnose Blocker** → **Provide Hint** / **Provide Guidance** / **Provide Assistance** (lines 193–207), or **Escalate To Senior** (line 214) → **Paused**.
7. **Quality Gate Check** (line 225). `Passed` → [Testing Pipeline](Workflow-Testing-Pipeline) (line 385) → **Prepare Code Review** (line 250). `Failed` → **Auto Fix Issues** (line 232), within a retry limit; then **Manual Fix Required** (line 239).
8. [Code Review](Workflow-Code-Review) (line 400) → **Monitor Review** (line 257). `ChangesRequested` → **Guide Fixes** (line 264) → **Re-Request Review** (line 271), within an iteration limit.
9. **Merge And Complete** (line 282) → **Generate Report** (line 289) → **Update Skill Profile** (line 296) → **Completed** (line 303).

End states: **Completed**, **Paused**, **Cancelled**, **Failed**, **Timeout** (lines 303–337).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId`, `storyId`, `juniorId` | | Session, story and junior |
| `skillLevel` | int | Starting skill level |
| `maxBasicRetries`, `maxDebugRetries` | int | Optional retry limits |
| `tenantId` | string | Tenant scope |

## Outputs

Set by the end-state activities.

## Dispatches

| Child | When |
|-------|------|
| [Context Gathering](Workflow-Context-Gathering) | Start |
| [Assessment](Workflow-Assessment) | Valid story |
| [Debugging](Workflow-Debugging) | Bug story |
| [LLM Call](Workflow-LLM-Call) | Before planning |
| [TDD Cycle](Workflow-TDD-Cycle) | Implementation |
| [Blocker Diagnosis](Workflow-Blocker-Diagnosis) | Stalled |
| [Testing Pipeline](Workflow-Testing-Pipeline) | Quality gate passed |
| [Code Review](Workflow-Code-Review) | Review |

All wait for completion.

## Events

None of its own; the state activities and children emit theirs.

## Known gaps

- Nothing starts it. The API's start endpoint runs the JSON definition `tamma-autonomous-mentorship` instead.
- Several children get too little to work on. Context Gathering gets keys it does not read (`SessionId`, `StoryId`, `Purpose`; line 372). Testing Pipeline gets no `Repository` or `Branch` (line 390). Code Review gets no `repositoryUrl` (line 405). TDD Cycle gets an empty `taskDescription` (line 541) and Blocker Diagnosis an empty `repository` and `branchName` (line 524).
- Only Context Gathering gets `tenantId`.

---

_See also: [Assessment](Workflow-Assessment) · [Blocker Diagnosis](Workflow-Blocker-Diagnosis) · [Workflows](Workflows)_
