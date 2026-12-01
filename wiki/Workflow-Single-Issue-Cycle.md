# Workflow: Single Issue Cycle

**Definition ID:** `single-issue-cycle`
**Class:** `SingleIssueCycleWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/SingleIssueCycleWorkflow.cs`

## Purpose

The Single Issue Cycle implements the autonomous development cycle for one issue. It receives a pre-selected work item from the ADL Orchestrator and orchestrates the full lifecycle through plan review, task creation, the coding tasks, CI, a security scan, a multi-role code review, a human merge gate, and deployment -- dispatching specialized sub-workflows for each phase.

Every step fires a parallel **UpdateIssueStatus** sub-workflow (fire-and-forget) so the GitHub issue is kept up to date with a tech-writer LLM summary of progress.

## Flow Diagram

```
+---------------------+
| 1. Validate Work    |
|    Item             |
| (from ADL)          |
+----------+----------+
           |
           v
+---------------------+
| 2. Gather Context   |
| (context-gathering) |
| PO LLM + vector DB  |
+----------+----------+
           |
           v
+---------------------+
| 3. Generate Plan    |
| (plan-generation)   |
| Architect LLM,      |
| task DAG             |
+----------+----------+
           |
           v
+---------------------+
| 4. Review Plan      |
| (plan-review)       |
| 7-role LLM panel    |
+--+------+------+----+
   |      |      |     \
approved defer  split  needsHuman
   |      |      |       |
   |      v      v       v
   |   Create  Create  Notify
   |   Deferred Sub-    Issue
   |   Issues  Issues    |
   |      |      |       v
   |      v      v    Report
   |   Close   Close  Complete
   |   Issue   Issue  --> Finish
   |      |      |
   |      v      v
   |   Report  Report
   |   Complete Complete
   |   --> Finish --> Finish
   v
+---------------------+
| 5. Create Tasks     |
| (task-creation)     |
| Senior dev LLM,     |
| deep impl plans     |
+----------+----------+
           |
           v
+---------------------+
| 6. Review Tasks     |
| (task-review)       |
| 4-role LLM panel    |
+---+-------------+---+
    |             |
 approved    needsChanges
    |             |
    |             +---> back to step 5
    v
+---------------------+
| 7. Create Branch    |
| (branch-creation)   |
+----------+----------+
           |
           v
+---------------------+
| 8. Create Draft PR  |
| (pull-request)      |
| Plan .md files      |
| committed first     |
+----------+----------+
           |
           v
+---------------------+
| 9. Create Test Cases|
| (test-case-creation)|
| From task plans      |
+----------+----------+
           |
           v
+---------------------+
| 10. TDD Loop        |
| For each task in     |
| dependency order:    |
|  red -> green -> CI  |
|  -> refactor -> commit|
+----------+----------+
           |
           v
+---------------------+
| 11. CI gate         |  fail -> the cycle fails loudly
| (ci-with-debug-     |  platform cannot run CI -> skipped with an audit event
|  retry)             |
+----------+----------+
           |
           v
+---------------------+  blocked     -> findings on the PR, needs-human, stop
| 11a. Security Scan  |  runner old  -> upgrade note, needs-human, stop
| (security-scan)     |  unavailable -> recorded as not passed, continue
+----------+----------+  passed      -> continue
           |
           v
+---------------------+  request_changes -> findings on the PR, needs-human, stop
| 11b. Code Review    |  unreadable      -> the cycle fails loudly
|      Panel          |  runner old      -> upgrade note, needs-human, stop
| (code-review-panel) |  approve / skipped (no review mode) -> continue
+----------+----------+
           |
           v
+---------------------+
| 11c. Mark PR ready  |
|      for review     |
+----------+----------+
           |
           v
+---------------------+  moved / unreadable -> needs-human, stop
| 11d. Still the      |  (nothing is merged)
|      judged commit? |
+----------+----------+
           | current
           v
+---------------------+  reject    -> needs-human
| 12. Merge Approval  |  stale     -> needs-human (the branch moved; nothing merged)
| (merge-approval,    |  escalated -> error
|  a person decides)  |
+----------+----------+
           | merge
           v
+---------------------+
| 13. Wait for PR     |  no merge confirmation in time -> needs-human
|     Merged          |
+----------+----------+
           |
           v
+---------------------+
| 14. Deployment      |
|     Pipeline        |
| QA -> UAT -> Prod   |
+----------+----------+
           |
           v
+---------------------+
| 15. Close issue,    |
|     report, finish  |
+---------------------+
```

## Steps

| Step | Activity / Sub-Workflow | Description |
|------|------------------------|-------------|
| 1 | `ValidateWorkItemActivity` | Validates the work item received from ADL (does not self-select issues) |
| 2 | `context-gathering` (sub-workflow, wait) | PO LLM + vector DB gather codebase context, story metadata, patterns |
| 3 | `plan-generation` (sub-workflow, wait) | Architect LLM generates implementation plan as a task DAG |
| 4 | `plan-review` (sub-workflow, wait) | 7-role LLM panel (architect, dev, QA, security, devops, PO, orchestrator) reviews plan through iterative discussion rounds |
| 5 | `task-creation` (sub-workflow, wait) | Senior dev LLM breaks plan into deep implementation plans per task |
| 6 | `task-review` (sub-workflow, wait) | 4-role LLM panel (architect, senior dev, dev, QA) reviews tasks |
| 7 | `branch-creation` | Creates a feature branch for the issue |
| 8 | `pull-request` | Creates a **draft** PR with implementation plan `.md` files committed (before any code) |
| 9 | `test-case-creation` (sub-workflow, wait) | Generates test cases from task plans so the red phase has specs ready |
| 10 | TDD loop | For each task in dependency order: red (test first) -> green (implement) -> CI -> refactor -> commit |
| 11 | CI gate | `ci-with-debug-retry` runs once the task loop is done. **Only a CI pass proceeds** — a failure fails the cycle loudly and can never reach the merge gate. On a platform that cannot run CI the gate is skipped with an audit event |
| 11a | `security-scan` (sub-workflow, wait) | The runner's deterministic scan: secrets, vulnerable dependencies, static analysis where available. **Blocked** stops the cycle and hands the issue to a person, with the findings on the pull request. **Unavailable** is recorded as not passed and the cycle continues to the human gate. See [Security Scan](Workflow-Security-Scan) |
| 11b | `code-review-panel` (sub-workflow, wait) | One read-only review of the diff per role: senior developer, security, tester, architect. Any **request changes** hands the issue to a person, with the findings on the pull request. An unreadable result fails the cycle. Only an all-approve result continues. See [Code Review Panel](Workflow-Code-Review-Panel) |
| 11c | **Mark PR ready for review** | The PR was opened as a **draft** at step 8, and GitHub refuses to merge a draft. This step flips it to ready-for-review before anyone is asked to approve a merge. A failure here fails the cycle and **never** opens the merge gate — see [The draft step](#the-draft-step-why-it-exists) |
| 11d | **Still the judged commit?** | Compares the head of the PR branch with the commit the scan and the panel judged. If the branch moved, or its head cannot be read, the merge gate does not open and the issue goes to a person — see [Only the judged commit is merged](#only-the-judged-commit-is-merged) |
| 12 | Merge-approval gate + bookmark | Dispatches `merge-approval` and blocks on the human decision. The gate returns `merge` / `reject` / `stale` / `escalated`; **only `merge`** proceeds to wait for the real merge webhook. The others finish at a hand-over or error terminal — routing them to the merge wait would hang the cycle forever, since no merge webhook would ever fire |
| 13 | Wait for PR merged | Blocks until the platform confirms the merge. No confirmation within the time limit hands the issue to a person |
| 14 | `deployment-pipeline` (sub-workflow, wait) | QA -> UAT -> Prod deployment pipeline after merge |
| 15 | Close issue, then `ReportCycleResultActivity` | After a successful deployment the issue is closed and the close is confirmed. Then the result is reported to the orchestrator and the cycle finishes |

## Key Design Changes (from v1)

1. **Receives work item from ADL** -- the cycle no longer selects its own issue; it receives a pre-validated work item
2. **Plan Review with 7-role LLM panel** -- iterative discussion rounds between architect, dev, QA, security, devops, PO, and orchestrator roles
3. **Create Tasks step** -- a senior dev LLM breaks the plan into deep implementation plans per task
4. **Task Review with 4-role panel** -- architect, senior dev, dev, and QA review tasks before implementation begins
5. **Draft PR created before code** -- plan `.md` files are committed first so reviewers can see the approach, and the PR is marked ready once CI passes (see below)
6. **Test cases created before TDD** -- the red phase has specs ready from the start
7. **TDD loop per task** -- each task is independently tested and CI-verified (no separate CI step)
8. **CI inside TDD** -- CI runs after each task's green phase, not as a separate workflow step
9. **Code review is fire-and-forget** -- dispatched asynchronously, blocks on PR approval bookmark
10. **Merge is fire-and-forget** -- dispatched asynchronously, blocks on PR merged bookmark
11. **Deployment pipeline** -- QA -> UAT -> Prod stages after merge
12. **Issue updated at every step** -- tech writer LLM summarizes progress via `UpdateIssueStatus` sub-workflow (fire-and-forget)
13. **Every exit reports to orchestrator** -- via engine callback API through `ReportCycleResultActivity`

## The two gates before the merge gate

After CI, two awaited sub-workflows run before a person is asked to approve the merge.

**1. Security scan.** What the cycle does with each result:

| Scan result | The cycle |
|-------------|-----------|
| `passed` | Goes on to the review panel |
| `blocked` | Comments on the issue, adds `needs-human`, reports `needsHuman` and stops. The findings are on the pull request. It never reaches the review or the merge gate |
| `unavailable` | Comments on the issue that the scan did not pass, then goes on to the review panel. The person at the merge gate decides |
| Result could not be posted on the pull request | Fails the cycle (`error`) |

**2. Code review panel.** What the cycle does with each result:

| Panel result | The cycle |
|--------------|-----------|
| `approve` | Goes on to the merge gate |
| `request_changes` | Comments on the issue, adds `needs-human`, reports `needsHuman` and stops. The findings are on the pull request. Tamma does not apply review fixes automatically |
| `unreadable` | Fails the cycle (`error`). Three approvals and one missing review are not an approval |
| `skipped` | The platform has no read-only review mode (GitLab). The skip is recorded as `CODE_REVIEW.PANEL.SKIPPED` and the cycle goes on to the human merge gate |
| Result could not be posted on the pull request | Fails the cycle (`error`) |

### When the Tamma runner is too old

Both gates need runner 1.2.0 on the pull request's base branch. If the runner there is older, the cycle does not end in an error. It comments on the issue and the pull request — "Upgrade the Tamma runner to 1.2.0 to enable code review and security scan", with the upgrade command — adds `needs-human`, records `REVIEW_GATES.RUNNER.OUTDATED`, reports `needsHuman` and stops. See [GitHub Integration](GitHub-Integration) for the upgrade steps.

## Only the judged commit is merged

The scan report and every review name the commit they ran on. Tamma checks that commit twice:

1. **When the merge gate is about to open.** The cycle reads the head of the PR branch. If it is not the judged commit, if it cannot be read, or if the scan and the reviews judged different commits, the gate does not open. The cycle comments on the issue, adds `needs-human`, records `REVIEW_GATES.HEAD.MOVED`, reports `needsHuman` and stops.
2. **Right before the merge.** The merge gate passes the judged commit along, and the Tamma API reads the head again just before it merges. If the branch moved, nothing is merged; the gate returns `stale` and the cycle hands the issue to a person the same way. See [Merge Approval](Workflow-Merge-Approval).

Tamma does not re-run the scan and the review by itself when the branch moves. A person reviews the new commits or re-runs the cycle.

If neither gate produced a result for a commit (the scan was unavailable and the platform has no review mode), there is nothing to compare, and the person at the merge gate is the only judge.

## Success means delivered

The cycle reports `success` only for work the platform confirmed.

- **A question issue.** The answer is posted and the issue is closed, both awaited and checked, before the cycle reports success. A failed post or close fails the cycle.
- **A merged change.** The issue is closed only after the deployment succeeded, and the close is confirmed before the "resolved" comment and the `tamma-completed` label are posted. The merge itself does not close the issue. A failed deployment leaves the issue open.
- **Work left for a person.** A task the cycle hands to a person (for example a docs task) is recorded. A cycle with such a task leaves the issue open, says which task is left, and reports `partial`, not `success`.

## How a cycle ends is recorded

Two events describe the end of a cycle attempt. They answer different questions.

| Event | Written | Says |
|-------|---------|------|
| `CYCLE.OUTCOME.RECORDED` | Once for every attempt, however it ended | How the attempt ended: the reported exit reason, or `faulted`, `cancelled`, or `unreported` |
| `CYCLE.DELIVERY.ACKNOWLEDGED` | Only after the platform confirmed a delivery | What was delivered: `answer` (answer posted and issue closed), `resolved` (merged, deployed and issue closed), or `partial` (partial delivery posted on the issue) |

There is exactly one outcome row per attempt, even when two writers try to record it. An attempt that ended in `needsHuman`, `deferred`, `split` or `partial` is recorded as a normal end; `error`, a fault, a cancellation or an end that reported nothing is recorded as a failure. An attempt with an outcome row and no delivery row finished without delivering.

## The draft step: why it exists

The cycle opens its pull request as a **draft** at step 8, deliberately — the plan `.md` files are committed before any code, and presenting that as ready-for-review would be misleading.

GitHub, however, **refuses to merge a draft pull request**. So the draft has to be undone before anyone is asked to approve a merge. Step 11a is where that happens.

Until this step existed, the cycle would build the change, pass CI, ask a human to approve the merge — and then attempt a merge that could not succeed. The failure landed at the very last moment, after all the expensive work and after pulling a person in.

Two properties of the step are worth knowing:

- **It sits behind the CI gate.** Only a CI pass reaches it, so a red build never produces a ready-for-review PR.
- **A failure never opens the merge gate.** If the PR cannot be marked ready, the cycle fails loudly instead. Asking a human to approve a merge that cannot complete is precisely the failure this removes — so an error here routes to the shared fail-the-cycle sink, not onward.

The underlying capability is the governed `set-draft` verb described in [Multi-Git-Platform](/multi-git-platform/); like every other PR operation it is catalogued and gated (level 35).

## Plan Review Decisions

The 7-role LLM panel can reach four outcomes:

| Decision | Action |
|----------|--------|
| **approved** | Proceed to task creation (step 5) |
| **defer** | Create deferred issues, close current issue, report complete, finish |
| **split** | Create sub-issues, close current issue, report complete, finish |
| **needsHuman** | Notify issue for human attention, report complete, finish |

## Task Review Decisions

The 4-role LLM panel can reach two outcomes:

| Decision | Action |
|----------|--------|
| **approved** | Proceed to branch creation (step 7) |
| **needsChanges** | Loop back to task creation (step 5) with feedback |

## Exit Reasons

All exit paths converge to `ReportCycleResultActivity` which reports back to the ADL Orchestrator:

| Exit Reason | Trigger |
|-------------|---------|
| `success` | The change was merged and deployed and the issue was closed; or a question issue was answered and closed |
| `partial` | The change was merged and deployed, but a task (for example a docs task) was left for a person. The issue stays open |
| `deferred` | Plan review decided to defer the issue |
| `split` | Plan review decided to split into sub-issues |
| `needsHuman` | A person has to take over: plan or task review said so, the security scan blocked, the review panel requested changes, the Tamma runner is too old for the two gates, the branch moved after it was scanned and reviewed, the merge was rejected, or the merge was not confirmed in time |
| `error` | A step failed: for example branch or PR creation, a coding task, CI, an unreadable or unposted scan or review result, an escalated merge gate, or the deployment |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `exitReason` | string | Why the cycle ended (see table above) |
| `finishReason` | string | Same as exitReason (explicit name for analytics) |
| `success` | bool | `true` only if exitReason is `"success"` |
| `issueNumber` | int | GitHub issue number processed |
| `prNumber` | int | PR number created |
| `mergeSha` | string | Merge commit SHA (on success) |

## New Activities

| Activity | Event Type | Description |
|----------|-----------|-------------|
| `ValidateWorkItemActivity` | `CYCLE.WORKITEM.VALIDATE` | Validates incoming work item from ADL |
| `ReportCycleResultActivity` | `CYCLE.RESULT.REPORT` | Reports cycle outcome to orchestrator via engine callback API |
| `WaitForPRApprovalActivity` | `CYCLE.PR.APPROVAL.WAIT` | Bookmark that blocks until PR is approved |
| `WaitForPRMergedActivity` | `CYCLE.PR.MERGE.WAIT` | Bookmark that blocks until PR is merged |
| `UpdateIssueStatusActivity` | `CYCLE.ISSUE.UPDATE` | Updates GitHub issue with tech-writer LLM summary (used by `update-issue-status` sub-workflow) |

---

## Sub-Workflow Details

### Plan Review

**Definition ID:** `plan-review`
**Class:** `PlanReviewWorkflow`

Orchestrates a 7-role LLM review panel that evaluates the generated plan through iterative discussion rounds:

- **Roles:** Architect, Developer, QA, Security, DevOps, Product Owner, Orchestrator
- **Process:** Each role provides feedback; the panel iterates until consensus is reached
- **Outcomes:** `approved`, `defer`, `split`, `needsHuman`

### Task Creation

**Definition ID:** `task-creation`
**Class:** `TaskCreationWorkflow`

A senior dev LLM breaks the approved plan into granular tasks with deep implementation plans:

1. Receives the approved plan and codebase context
2. Generates a task DAG with dependency ordering
3. Each task includes detailed implementation instructions, file paths, and expected changes
4. Outputs: task list with implementation plans

### Task Review

**Definition ID:** `task-review`
**Class:** `TaskReviewWorkflow`

A 4-role LLM panel reviews the generated tasks:

- **Roles:** Architect, Senior Developer, Developer, QA
- **Outcomes:** `approved` (proceed) or `needsChanges` (loop back to task creation with feedback)

### Test Case Creation

**Definition ID:** `test-case-creation`
**Class:** `TestCaseCreationWorkflow`

Generates test cases from task implementation plans so the TDD red phase has specs ready:

1. Receives task plans and codebase context
2. Generates test cases for each task
3. Outputs: test specifications ready for the TDD loop

### Deployment Pipeline

**Definition ID:** `deployment-pipeline`
**Class:** `DeploymentPipelineWorkflow`

Manages the post-merge deployment stages:

1. **QA Environment** -- Deploy and run integration/E2E tests
2. **UAT Environment** -- Deploy for user acceptance testing
3. **Production** -- Deploy to production with monitoring

### Update Issue Status

**Definition ID:** `update-issue-status`
**Class:** `UpdateIssueStatusWorkflow`

Fired as fire-and-forget at every step of the cycle:

1. Receives current step name and context
2. Tech-writer LLM generates a human-readable summary of progress
3. `UpdateIssueStatusActivity` posts the summary as a GitHub issue comment

### Issue Triage

**Definition ID:** `issue-triage`
**Class:** `IssueTriageWorkflow`

LLM-based classification and labeling for untriaged issues:

1. Analyzes issue title, body, and labels
2. Assigns priority, complexity, and category labels
3. Routes to appropriate team or project board

### Context Gathering

**Definition ID:** `context-gathering`
**Class:** `ContextGatheringWorkflow`

Parallel context fetching from multiple sources with budget trimming. See [Context Gathering](Workflow-Context-Gathering) for details.

### Plan Generation

**Definition ID:** `plan-generation`
**Class:** `PlanGenerationWorkflow`

Uses a While loop for an approval cycle:
1. Dispatches `llm-call` to generate a plan from issue + context
2. Creates a bookmark (`WaitForPlanApprovalActivity`) for human review
3. If the human requests edits, the feedback is fed back into the LLM prompt and the loop repeats
4. If approved, outputs the plan JSON

The plan prompt is sanitized via `SecurityHelpers.SanitizeForPrompt()` before being sent to the LLM.

### Branch Creation

**Definition ID:** `branch-creation`
**Class:** `BranchCreationWorkflow`

A simple linear workflow:
1. `CreateBranchActivity` -- Creates a feature branch from the base branch
2. Outputs: `success` (bool), `branchName` (string)

### Pull Request

**Definition ID:** `pull-request`
**Class:** `PullRequestWorkflow`

Creates a draft PR with implementation plan files:
1. `CreatePullRequestActivity` -- Creates a draft PR with plan `.md` files, issue title, and task summary
2. Outputs: `success` (bool), `prNumber` (int), `prUrl` (string)

### Merge Complete

**Definition ID:** `merge-complete`
**Class:** `MergeWorkflow`

A simple linear workflow:
1. `MergePullRequestActivity` -- Squash-merges the PR, closes the issue, deletes the branch
2. Outputs: `success` (bool), `mergeSha` (string)

---

_See also: [ADL Orchestrator](Workflow-ADL-Orchestrator) | [TDD Cycle](Workflow-TDD-Cycle) | [Testing](Workflow-Testing) | [Workflows Index](Workflows)_
