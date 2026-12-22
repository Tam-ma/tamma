# Workflow: Mentorship

**Definition ID:** `mentorship`
**Class:** `MentorshipWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/MentorshipWorkflow.cs`

## Purpose

The Mentorship Workflow orchestrates the **complete mentorship session lifecycle** for guiding a junior developer through implementing a story. It manages 28 states with outcome-based routing, guard conditions, and 8 sub-workflow invocations.

## Flow

The interactive diagram on this page at wiki.tamma.dev is generated from the workflow source, so it always shows the current nodes and edges. The key paths below are the short version.

An earlier version of this page had a hand-drawn diagram of all 28 states here. It showed routes the code no longer has (for example a forced merge after too many review rounds), so it was removed.

## Key Paths

### Happy Path
`INIT -> VALIDATE -> ASSESS -> PLAN -> IMPLEMENT -> MONITOR -> QUALITY -> REVIEW -> MERGE -> REPORT -> PROFILE -> COMPLETED`

### Bug Fast Path
`INIT -> VALIDATE -> [BugIssue] -> Debugging -> QUALITY -> ...`

### Assessment Loop (max 3)
`ASSESS -> [Partial] -> CLARIFY -> ASSESS`
`ASSESS -> [Incorrect] -> RE_EXPLAIN -> ASSESS`

### Planning Loop (max 2)
`PLAN -> REVIEW -> [NeedsAdjustment] -> ADJUST -> PLAN`

### Blocker Escalation (4 levels)
`DIAGNOSE -> HINT -> GUIDANCE -> ASSISTANCE -> ESCALATE`

### Quality Retry (max 3)
`QUALITY -> [Failed] -> AUTO_FIX -> QUALITY`

### Review Iteration (max 5)
`REVIEW -> [ChangesRequested] -> GUIDE_FIXES -> RE_REQUEST -> REVIEW`

### Before the implementation

The story's repository, default branch and text come from the story lookup. The workflow makes the branch `feature/<story id>` (or reuses it), and [TDD Cycle](Workflow-TDD-Cycle) runs the story as one agent run on it. The quality gate tests the same branch. A story without a repository ends the cycle with `no-branch`; it never counts as done.

## How each step decides

Every routing step decides from the result of the step before it. A missing or unreadable result takes the failing or escalating route; nothing is decided at random.

| Step | Decides from | Routes |
|------|--------------|--------|
| Assessment | The assessment child's status | Its status, or Error when it reported none |
| Plan review | The answer to the plan's acceptance request | Accepted → approved. Rejected → adjust, up to the iteration limit, then a senior developer. Escalated → a senior developer |
| Progress | The TDD child's result | Complete only when it reported success |
| Quality gate | The testing child's result | Passes only when it reported `passed = true`. Testing runs before the gate that judges it |
| Code review | The code-review child's result | Approved only for a successful, approved review that produced a merge commit. Timed out when the review timed out. Otherwise escalate |
| Merge | The merge commit | Merged only when there is a merge commit sha. A session whose merge failed is not completed |
| Blocker help | How many times this session was already helped | Hint, then guidance, then hands-on assistance, then a senior developer. The count is not reset, so a blocker that keeps coming back reaches a senior developer |

### Cancel and timeout

The session's status is checked after the TDD step and after the review step. A cancelled session ends at the Cancelled terminal and a timed-out session at the Timeout terminal. A review that timed out ends at the Timeout terminal too. An assessment that timed out escalates to a senior developer.

## State Inventory (28 states)

| Category | States |
|----------|--------|
| Initialization | INIT_STORY_PROCESSING, VALIDATE_STORY |
| Assessment | ASSESS_JUNIOR, CLARIFY_REQUIREMENTS, RE_EXPLAIN_STORY |
| Planning | PLAN_DECOMPOSITION, REVIEW_PLAN, ADJUST_PLAN |
| Implementation | START_IMPLEMENTATION, MONITOR_PROGRESS, DETECT_PATTERN |
| Blocker | DIAGNOSE_BLOCKER, PROVIDE_HINT, PROVIDE_GUIDANCE, PROVIDE_ASSISTANCE, ESCALATE_TO_SENIOR |
| Quality | QUALITY_GATE_CHECK, AUTO_FIX_ISSUES, MANUAL_FIX_REQUIRED |
| Review | PREPARE_CODE_REVIEW, MONITOR_REVIEW, GUIDE_FIXES, RE_REQUEST_REVIEW |
| Completion | MERGE_AND_COMPLETE, GENERATE_REPORT, UPDATE_SKILL_PROFILE, COMPLETED |
| Exception | PAUSED, CANCELLED, FAILED, TIMEOUT |

## Sub-Workflows Dispatched

| Sub-Workflow | Story | Used In |
|-------------|-------|---------|
| [LLM Call](Workflow-LLM-Call) | 7-1B | Assessment, Planning |
| [Context Gathering](Workflow-Context-Gathering) | 7-1F | Initialization |
| [Testing Pipeline](Workflow-Testing-Pipeline) | 7-1C | Quality gate |
| [Code Review](Workflow-Code-Review) | 7-1D | Review phase |
| [Assessment](Workflow-Mentorship#assessment) | 7-1E | Assessment phase |
| [Blocker Diagnosis](Workflow-Blocker-Diagnosis) | 7-1G | Blocker diagnosis |
| [TDD Cycle](Workflow-TDD-Cycle) | 7-1H | Implementation |
| [Debugging](Workflow-Debugging) | 7-1I | Bug fast path |

## Guard Conditions

| Guard | Max | When exceeded |
|-------|-----|---------------|
| Assessment retries (clarify, re-explain) | 3 | Escalate to a senior developer |
| Plan iterations | 2 | Escalate to a senior developer |
| Quality retries | 3 | Escalate to a senior developer |
| Review iterations | 5 | Escalate to a senior developer |
| Blocker help | 4 levels | The last level is a senior developer |

No guard ends in a merge. A merge is reached only from an approved review that produced a merge commit.

## Variables

| Variable | Type | Description |
|----------|------|-------------|
| `SessionId` | Guid | Unique session identifier |
| `StoryId` | string | Story being implemented |
| `JuniorId` | string | Junior developer identifier |
| `AssessmentAttempt` | int | Current assessment attempt count |
| `PlanIteration` | int | Current plan iteration count |
| `QualityRetryCount` | int | Current quality retry count |
| `ReviewIteration` | int | Current review iteration count |
| `BlockerEscalationLevel` | int | Current blocker escalation level |

## Current caller and inputs

No in-repo caller starts the code-first definition. The controller starts the seeded definition described below. The code-first testing dispatches also omit the repository and branch, and its code-review dispatch omits the required `repositoryUrl`.

## Legacy JSON definition

There is a second mentorship definition, kept as a JSON file: `apps/tamma-elsa/workflows/autonomous-mentorship.json` (definition id `tamma-autonomous-mentorship`, currently version 4). The page above describes the code-first `mentorship` workflow, not this file.

- It is seeded into the engine at startup from the workflows directory. A file with a newer version than the stored one is imported as a new version; an unchanged file is skipped.
- Since version 4, its review, merge and completion steps run only after a passed quality gate, an approved review and a confirmed merge. Before that, the flow could fall through to the merge.
- A session whose merge failed is not marked complete.

---

## Assessment

**Definition ID:** `assessment`
**Class:** `AssessmentWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/AssessmentWorkflow.cs`

### Purpose

Evaluates a junior developer's understanding of story requirements through AI-generated questions, response analysis, and skill profiling.

### Flow

```
Read Inputs
    |
    v
Context Gathering (7-1F)
    |
    v
Generate Questions (AI)
    |
    v
Deliver Questions
    |
    v
Wait For Response (bookmark)
    |
    +--> [Responded]          +--> [Timeout]
    |                         |
    v                         v
Store Response            Set Timeout Result
    |                         |
    v                         v
Analyze Response (AI)     Update Skill Profile
    |                         |
    v                         v
Classify Result           Set Output (timeout)
    |                         |
    v                         v
Update Skill Profile      Expose Outputs
    |
    v
Set Output (response)
    |
    v
Expose Outputs
```

### Classification Outcomes

| Status | Next State | Description |
|--------|-----------|-------------|
| Correct | PLAN_DECOMPOSITION | Junior understands the story |
| Partial | CLARIFY_REQUIREMENTS | Some gaps, needs clarification |
| Incorrect | RE_EXPLAIN_STORY | Major misunderstanding |
| Timeout | DIAGNOSE_BLOCKER | The wait was resumed with an explicit timeout. The mentorship flow routes this to a senior developer |

### Outputs

| Output | Type | Description |
|--------|------|-------------|
| `assessmentResult` | string | Full assessment result JSON |
| `nextState` | string | Recommended next mentorship state |
| `status` | string | Assessment status (Correct/Partial/Incorrect/Timeout) |

---

_See also: [Blocker Diagnosis](Workflow-Blocker-Diagnosis) | [Code Review](Workflow-Code-Review) | [Workflows Index](Workflows)_
