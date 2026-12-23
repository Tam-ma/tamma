# Workflow: Single Issue Cycle

**Definition ID:** `single-issue-cycle`
**Class:** `SingleIssueCycleWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/SingleIssueCycleWorkflow.cs`

## Purpose

The Single Issue Cycle takes one issue from plan to deployed change. It usually receives a pre-selected work item from the [ADL Orchestrator](Workflow-ADL-Orchestrator). It can also start with only a repository and an issue number (the onboarding first run, a manual start); it then reads the issue itself. A run started that way through `POST /api/workflows/definitions/single-issue-cycle/start` without a `baseBranch` uses the default branch from the repository's GitHub App installation settings, when one is set. It runs the phases in order: plan, tasks, branch and draft pull request, the coding tasks, CI, a security scan, a multi-role code review, a human merge gate, and deployment. Each phase is a sub-workflow the cycle waits for, and the cycle checks every result before it goes on.

Most steps also post a progress comment on the issue through [Update Issue Status](Workflow-Update-Issue-Status). Those comments are fire-and-forget; the comments that carry a delivery (an answer, the final "resolved" note) are awaited and checked.

## Flow

The interactive diagram on this page at wiki.tamma.dev is generated from the workflow source, so it always shows the current nodes and edges. The text below is the short version.

```
 0. Read repo conventions (.tamma/config.json)
 0c. Load work item: use the given one, or read the issue by number
                                   ------- not found / closed / read failed -> error (no issue comment)
 1. Validate work item ------------------- invalid -> error
 1b. Pre-route from the accepted triage decision
       |-- question    -> research -> post the answer, close the issue -> success
       |-- needs human -> label needs-human -> needsHuman
'       '-- plan        -> continue
 1c. Score ambiguity      (ambiguity-scoring) and record the automation verdict
       |-- clear   -> continue
       '-- unclear -> ask clarifying questions on the issue (clarifying-questions) and wait
             |-- answered and resolved -> merge the answers into the work item, record the verdict again, continue
             |-- no answer / still unclear / questions not posted -> label needs-human, comment -> needsHuman
             '-- the clarification run failed -> error
 2. Gather context        (context-gathering)
 3. Generate plan         (plan-generation; the plan's review panel runs inside it)
 4. Review plan           (plan-review: reads the accepted plan)
       approved -> continue | needsModification -> back to 3 (max 3) | defer / split -> new issues | else -> needsHuman
 5. Create tasks          (task-creation)
 6. Review tasks          (task-review: architect, senior developer, developer, tester)
       approved -> continue | needsChanges -> back to 5 (max 3) | else -> needsHuman
 7. Create branch         (branch-creation)
 8. Create draft PR       (pull-request)
 9. Create test cases     (test-case-creation)
10. Task loop, in dependency order, one task at a time, by kind:
       code / infra / chore -> coding agent run in the repo's GitHub Actions
                               (failed run -> tdd-with-debug-retry)
       test                 -> test-case-creation
       investigation        -> research
       design               -> design-proposal
       docs                 -> docs-task (never blocks; undone docs file an issue)
       anything else        -> error
10z. Docs impact check (docs-task, mode impact) docs needed -> written and reviewed; never blocks
10a. Branch sync         (branch-sync)           update from base, resolve conflicts; needs human -> needsHuman
11. CI gate               (ci-with-debug-retry)   fail -> error; platform cannot run CI -> skipped, recorded
11a. Security scan        (security-scan)         blocked / runner too old -> needsHuman; unavailable -> continue
11b. Code review panel    (code-review-panel)     request_changes -> fix (shared budget) or needsHuman; runner too old -> needsHuman; unreadable -> error
11c. Final acceptance     (final-acceptance)      accept -> continue; gaps -> fix run, then back to 11 (shared
                                                  budget, 2 rounds); needs_human -> needsHuman; error -> error
11d. Mark PR ready for review
11e. Still the judged commit?                     moved / unreadable -> needsHuman
12. Merge approval        (merge-approval, a person decides)
       merge -> continue | synced (branch changed) -> back to 11a | reject / stale -> needsHuman | escalated -> error
13. Wait for PR merged                            not confirmed in time -> needsHuman
14. Deployment            (deployment-pipeline: dev -> staging -> prod)   failed -> error
15. Close the issue (confirmed), report, finish   -> success
```

## Steps

| Step | Activity / Sub-Workflow | Description |
|------|------------------------|-------------|
| 0 | `ReadRepoConventionsActivity` | Reads the repository's conventions from `.tamma/config.json` |
| 0c | `LoadWorkItemActivity` | Uses the work item ADL passed, without a read. When none was passed but an issue number was, reads the issue (title, body, labels) through the tenant's Git platform (`GET /api/engine/issues/{n}?repo=`). A missing, closed or unreadable issue ends the cycle with `CYCLE.STEP_FAILED` (step `load-work-item`) and the reason, and posts nothing on the issue |
| 1 | `ValidateWorkItemActivity` | Validates the work item (the cycle does not select its own issue) |
| 1b | Pre-route | Reads the accepted triage decision. A question goes to [Research](Workflow-Research) and is answered on the issue; an item triage marked for a person is handed over; everything else continues to planning |
| 1c | `ambiguity-scoring` (sub-workflow, wait) + `clarifying-questions` (sub-workflow, wait) | Asks for requirements before planning. See [Asking for requirements before planning](#asking-for-requirements-before-planning) |
| 2 | `context-gathering` (sub-workflow, wait) | Gathers context for the issue, using the clarified work item when clarification ran. See [Context Gathering](Workflow-Context-Gathering) |
| 3 | `plan-generation` (sub-workflow, wait) | The architect role produces the plan through the [Document Lifecycle](Workflow-Document-Lifecycle). The plan's review panel and its acceptance decision happen inside this step. See [Plan Generation](Workflow-Plan-Generation) It uses the clarified work item when clarification ran |
| 4 | `plan-review` (sub-workflow, wait) | Reads the store for an accepted plan. It runs no model. See [Plan review decisions](#plan-review-decisions) |
| 5 | `task-creation` (sub-workflow, wait) | The senior developer role breaks the plan into tasks. See [Task Creation](Workflow-Task-Creation) |
| 6 | `task-review` (sub-workflow, wait) | Architect, senior developer, developer and tester review the tasks. See [Task Review](Workflow-Task-Review) |
| 7 | `branch-creation` | Creates a feature branch for the issue |
| 8 | `pull-request` | Creates a **draft** PR before any code |
| 9 | `test-case-creation` (sub-workflow, wait) | Produces the test specification from the tasks |
| 10 | Task loop | First puts the tasks in dependency order: every task after the tasks in its `dependsOn`, ties in the order the task list gives, and emits `ROUTE.TASK.SEQUENCED` with the order. A list that cannot be ordered (a cycle, or a dependency on a task that does not exist) fails the cycle with the reason, for example `Cyclic dependsOn: A -> B -> A`. The loop moves to the next task only when the current one succeeds, so each task lands on the branch before any task that depends on it starts. After a crash, the cycle puts the stored task list in the same order and resumes at the first task that has not landed. Runs the tasks one at a time. A code, infra or chore task is a coding agent run in the repository's own GitHub Actions; the cycle waits for it on a bookmark. The run carries a role and action for the task's kind: code and chore run as developer / `implement-feature`, infra as devops / `implement-infrastructure`. The API checks the pair against the role/action taxonomy and adds the tenant's prompt for it to the run's plan; runner 1.5.0 or later puts that prompt at the top of the agent's instructions. An older runner requires an upgrade on the work branch before the task can start. A bad pair or a prompt that cannot be resolved fails the dispatch. A failed run goes to `tdd-with-debug-retry` with its error: the failure is diagnosed and the task runs again until CI passes on its pushed commit. The exception is one that ended on a program the agent could not install: the person was already asked once (see [Agent Dispatch](Agent-Dispatch)), so it goes to the needs-human escalation. Test, investigation and design tasks go to their own sub-workflows. A docs task goes to [Docs Task](Workflow-Docs-Task); whatever it reports, the loop moves on. An unknown task kind fails the cycle |
| 10z | `docs-task` (sub-workflow, wait, mode `impact`) | Checks whether the change needs docs and writes them if so. Never blocks: undone docs file a `documentation` issue. See [Docs Task](Workflow-Docs-Task) |
| 10a | `branch-sync` (sub-workflow, wait) | Brings the branch up to date with its base before CI. An agent resolves conflicts; unsure files, migrations and CI config go to a person (`needs-human`). CI runs next anyway. See [Branch Sync](Workflow-Branch-Sync) |
| 11 | CI gate | `ci-with-debug-retry` runs once the task loop is done. **Only a CI pass proceeds** — a failure fails the cycle loudly and can never reach the merge gate. On a platform that cannot run CI the gate is skipped with an audit event |
| 11a | `security-scan` (sub-workflow, wait) | The runner's deterministic scan: secrets, vulnerable dependencies, static analysis where available. **Blocked** stops the cycle and hands the issue to a person, with the findings on the pull request. **Unavailable** is recorded as not passed and the cycle continues to the human gate. See [Security Scan](Workflow-Security-Scan) |
| 11b | `code-review-panel` (sub-workflow, wait) | One read-only review of the diff per role: senior developer, security, tester, architect. Any **request changes** hands the issue to a person, with the findings on the pull request. An unreadable result fails the cycle. Only an all-approve result continues. See [Code Review Panel](Workflow-Code-Review-Panel) |
| 11c | `final-acceptance` (sub-workflow, wait) | Checks the change against the issue's accepted acceptance criteria, one by one, and records the result on the issue (a comment with the table, and one `tamma:` label). **Accept** goes on. **Gaps** spend one round of the cycle's revision budget (`CodeRevisionCount`, at most 2, shared with review rework): one coding run (`task=fix`) gets the gap list, then CI, the scan, the review panel and acceptance all run again. **Needs human** (no criteria, unsure, or no budget left) reports `needsHuman`; when the product owner is unsure and all criteria are met, the issue author can accept by replying `/tamma accept`. Anything unreadable, or a result that could not be written on the issue, fails the cycle. See [Final Acceptance](Workflow-Final-Acceptance) |
| 11d | **Mark PR ready for review** | The PR was opened as a **draft** at step 8, and GitHub refuses to merge a draft. This step flips it to ready-for-review before anyone is asked to approve a merge. A failure here fails the cycle and **never** opens the merge gate — see [The draft step](#the-draft-step-why-it-exists) |
| 11e | **Still the judged commit?** | Compares the head of the PR branch with the commit the scan and the panel judged. If the branch moved, or its head cannot be read, the merge gate does not open and the issue goes to a person — see [Only the judged commit is merged](#only-the-judged-commit-is-merged) |
| 12 | Merge-approval gate + bookmark | Dispatches `merge-approval` and blocks on the human decision. The gate returns `merge` / `reject` / `stale` / `escalated`; **only `merge`** proceeds to wait for the real merge webhook. The others finish at a hand-over or error terminal — routing them to the merge wait would hang the cycle forever, since no merge webhook would ever fire |
| 13 | Wait for PR merged | Blocks until the platform confirms the merge. No confirmation within the time limit hands the issue to a person |
| 14 | `deployment-pipeline` (sub-workflow, wait) | Dev → staging → production after merge |
| 15 | Close issue, then `ReportCycleResultActivity` | After a successful deployment the issue is closed and the close is confirmed. Then the result is reported to the orchestrator and the cycle finishes |

## Reusing the triage result

Before scoring the request, the cycle checks whether triage already ran on the issue: an accepted `TriageDecision`, or a `tamma:` kind label plus a `tamma:` automation label. If so, it reads the triage `Findings` and the clarified requirement, and skips its own ambiguity scoring and context gathering. If the triage findings are missing, it gathers context as usual. See [Triage Item Cycle](Workflow-Triage-Item-Cycle).

## Asking for requirements before planning

After the pre-route, and before any context gathering or planning, the cycle checks whether an issue that was not triaged is clear enough to build.

1. **Score the request.** The cycle runs [Ambiguity Scoring](Workflow-Ambiguity-Scoring) (product owner role). It reads only the child's decision: `proceed` or `clarify`. The threshold comes from the acceptance rules, not from the cycle. Any other result (for example, the scoring run failed) fails the cycle loudly.
2. **Clear request.** The cycle goes straight on to context gathering.
3. **Unclear request.** The cycle runs [Clarifying Questions](Workflow-Clarifying-Questions) and waits for it to finish. That workflow posts the questions on the issue, waits for answers (a reply on the issue counts), and turns the answers into a clarified requirement.
   - **Answers received and the requirement is resolved:** the clarified requirement is merged into the work item (the original fields are kept, and `clarifiedRequirement` and `clarification` are added). Context gathering and plan generation use this version.
   - **No answer before the timeout, answers that still leave it unclear, or the questions could not be posted:** the cycle hands the issue to a person (see below).
   - **The clarification run failed:** the cycle fails loudly (`CYCLE.STEP_FAILED`, `tamma-error`).

### Hand-off to a person

A hand-off is never a silent stop and never a success:

- The cycle posts a comment and adds the `needs-human` label (and removes `tamma-processing`). It waits for the platform to confirm both. If that post fails, the cycle fails loudly instead.
- It records `CYCLE.CLARIFICATION.HANDED_OFF`, with the reason (`timed_out`, `delivery_failed`, or `clarified` but unresolved) in `data.status`.
- It reports `needsHuman` to the orchestrator.

The comment says what a re-queue will do, and that is what happens:

| Reason | What the comment says | What a re-queue does |
|--------|----------------------|----------------------|
| No answer in time | Answer the questions above in a reply (if you haven't already), then re-queue | Reads the replies posted since the questions (including any posted during the wait that didn't resume it) and uses them. If there are none, posts the questions again and waits |
| Questions could not be posted | Re-queue to have Tamma post the questions again | Posts the questions again and waits. If that post fails too, hands off again |
| Answers left it unclear | Reply below with more detail, then re-queue | Reads only the replies posted after this hand-off comment (the earlier ones were already used). If there are none, posts the questions again and waits |

Only replies from the issue author, or from someone with write access to the repository, count as answers. See [Who may answer](Workflow-Clarifying-Questions#who-may-answer).

### "Can this run fully automatic?" verdict

The cycle records an advisory verdict as the `CYCLE.AUTOMATION_VERDICT.RECORDED` event, twice: at intake (right after scoring) and again after clarification. The orchestrator reads it from the event stream.

- **Clarity:** `clear`, `clarified`, or `unclear`.
- **Actions:** for each action the cycle will request (issue comments, branch, agent run, pull request create and undraft, merge to main, deploy to dev, staging and production), the cycle asks the governance gate how it would answer. These are previews: they carry no correlation id, so they open no approval and spend no grant.
- **Fixed human gates:** the merge approval always waits for a person in this cycle, and the production deploy approval does too when it is forced. So the best verdict today is `automatic-with-checkpoints`.
- **Verdict:** `fully-automatic`, `automatic-with-checkpoints` (with the list of checkpoints), or `needs-you-first` (unclear request, or an action the gate denies). If the gate can't be reached for an action, that action counts as a checkpoint.

The cycle never branches on the verdict, and no code compares the autonomy dial number. The governance gate already applies the dial and the action levels, and the enforcing gates still decide at each action.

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
| `approve` | Goes on to final acceptance, then the merge gate |
| `request_changes` | Runs one fix for actionable findings while the shared two-round budget lasts, then reruns CI, scan and review. When the budget runs out or there are no actionable findings, comments on the issue, adds `needs-human` and reports `needsHuman` |
| `unreadable` | Fails the cycle (`error`). Three approvals and one missing review are not an approval |
| `skipped` | The platform has no read-only review mode (GitLab). The skip is recorded as `CODE_REVIEW.PANEL.SKIPPED` and the cycle goes on to final acceptance, which hands the issue to a person if verification is unavailable |
| Result could not be posted on the pull request | Fails the cycle (`error`) |

### When the Tamma runner is too old

Both gates need runner 1.28.0 on the pull request's base branch. If the runner there is older, the cycle does not end in an error. It comments on the issue and the pull request — "Upgrade the Tamma runner to 1.28.0 to enable code review and security scan", with the upgrade command — adds `needs-human`, and records `REVIEW_GATES.RUNNER.OUTDATED`. The cycle waits for the issue update before reporting `needsHuman` and stopping. See [GitHub Integration](GitHub-Integration) for the upgrade steps.

## Only the judged commit is merged

The scan, code review and acceptance verifier name the commit they checked. Tamma checks that commit twice:

1. **When the merge gate is about to open.** The cycle reads the head of the PR branch. If it is not the judged commit, if it cannot be read, or if the gates judged different commits, the gate does not open. The cycle comments on the issue, adds `needs-human`, records `REVIEW_GATES.HEAD.MOVED`, reports `needsHuman` and stops.
2. **Right before the merge.** The merge gate passes the judged commit along, and the Tamma API reads the head again just before it merges. If the branch moved, nothing is merged; the gate returns `stale` and the cycle hands the issue to a person the same way. On GitHub the merge request itself also names the judged commit, so GitHub refuses the merge if the branch moved in between. On the other platforms only Tamma's read just before the merge guards it. See [Merge Approval](Workflow-Merge-Approval).

When the person picks **Merge**, the merge gate first runs [Branch Sync](Workflow-Branch-Sync). If that changed the branch (or the branch moved since it was judged), nothing is merged: the gate reports `synced`, and the cycle runs CI, the security scan and the review panel on the new commit, then asks for merge approval again. A second head change at the merge gate goes to a person.

Final acceptance hands the issue to a person when the platform has no read-only verifier.

## Success means delivered

The cycle reports `success` only for work the platform confirmed.

- **A question issue.** The answer is posted and the issue is closed, both awaited and checked, before the cycle reports success. A failed post or close fails the cycle.
- **A merged change.** The issue is closed only after the deployment succeeded, and the close is confirmed before the "resolved" comment and the `tamma-completed` label are posted. The merge itself does not close the issue. A failed deployment leaves the issue open.
- **Docs.** Docs never hold the merge or the close. Docs that are left undone are filed as a separate `documentation` issue by [Docs Task](Workflow-Docs-Task).

## How a cycle ends is recorded

Two events describe the end of a cycle attempt. They answer different questions.

| Event | Written | Says |
|-------|---------|------|
| `CYCLE.OUTCOME.RECORDED` | Once for every attempt, however it ended | How the attempt ended: the reported exit reason, or `faulted`, `cancelled`, or `unreported` |
| `CYCLE.DELIVERY.ACKNOWLEDGED` | Only after the platform confirmed a delivery | What was delivered: `answer` (answer posted and issue closed), or `resolved` (merged, deployed and issue closed) |

There is exactly one outcome row per attempt, even when two writers try to record it. An attempt that ended in `needsHuman`, `deferred` or `split` is recorded as a normal end; `error`, a fault, a cancellation or an end that reported nothing is recorded as a failure. An attempt with an outcome row and no delivery row finished without delivering.

## Where a cycle's time went

Each stage of a cycle records when it started and ended (port of Desktop #552). A stage is a step that hands work off and waits for it: a sub-workflow the cycle starts and waits on (`GeneratePlan`, `ReviewPlan`, `ReviewPanel`, …) or an agent run (`TddForTask`, `AcceptanceRework`, …). Its id is the activity id.

| Event | Data |
|-------|------|
| `WORKFLOW.STAGE.STARTED` | `stageId`, `stageName`, `kind` (`sub_workflow` or `agent_run`), `workflow`, `attempt`, and when known `after`, `parentStageId`, `childWorkflow`, `role`, `action`, `taskIndex` |
| `WORKFLOW.STAGE.ENDED` | `stageId`, `attempt`, `outcome` (`completed` or `faulted`), `durationMs` (waits included) |

- **A stage run again.** `attempt` counts how many times the stage has started in this cycle. `after` names the stage that ended just before it, with that stage's outcome. For a stage run again, this is what sent it back: for example, `GeneratePlan` attempt 2 after `ReviewPlan`. An agent run also records `taskIndex`, which tells a new task apart from a re-run of the same task. A run sent again after a provider limit, and a task re-entered after a crash, have their own events (`AGENT_RUN.PROVIDER_LIMIT.*`, `AGENT_RUN.TASK_REENTERED`).
- **Nested stages.** A sub-workflow knows which stage of the cycle started it. Its own stages carry that stage as `parentStageId`.
- **Model turns.** Every model turn (`AGENT.RUN.*`) records its `stageId`, its `stepId` (the activity that made the call), the `workflow` it ran in, its `role`, `action` and `phase`, and, when it ends, `durationMs`. A repair turn (`LLM.REPAIR.*`) carries the same stage, step and workflow.
- **Waits.** A wait has its own events: an agent run's wait (`AGENT_RUN.WAIT_SUSPENDED`), a provider-limit wait (`AGENT_RUN.PROVIDER_LIMIT.WAITING`), a merge wait (`CYCLE.PR.MERGE.WAIT`), and an approval's delay (`delayMs` on `ACTION.GATE.AUTHORIZATION_DECIDED`).
- **Cancelled stages.** A stage cancelled while it waits gets no end event. One cancelled while its own code runs ends as `faulted`.
- **Not a stage.** A sub-workflow started without waiting for it is not a stage. It keeps the stage it was started from, so its turns are counted there.
- **Same instant.** Rows written in the same millisecond have no set order; read `after` and `attempt`, not the row order.

## The draft step: why it exists

The cycle opens its pull request as a **draft** at step 8, deliberately — the plan `.md` files are committed before any code, and presenting that as ready-for-review would be misleading.

GitHub, however, **refuses to merge a draft pull request**. So the draft has to be undone before anyone is asked to approve a merge. Step 11c is where that happens.

Until this step existed, the cycle would build the change, pass CI, ask a human to approve the merge — and then attempt a merge that could not succeed. The failure landed at the very last moment, after all the expensive work and after pulling a person in.

Two properties of the step are worth knowing:

- **It sits behind the CI gate.** Only a CI pass reaches it, so a red build never produces a ready-for-review PR.
- **A failure never opens the merge gate.** If the PR cannot be marked ready, the cycle fails loudly instead. Asking a human to approve a merge that cannot complete is precisely the failure this removes — so an error here routes to the shared fail-the-cycle sink, not onward.

The underlying capability is the governed `set-draft` verb described in [Multi-Git-Platform](Multi-Git-Platform); like every other PR operation it is catalogued and gated (level 35).

## Plan Review Decisions

The plan is reviewed inside step 3: the plan's document lifecycle runs a review panel (architect, developer, tester, security, devops, product owner, senior developer) and then asks for an acceptance decision. Step 4 only reads the result.

| Decision | When | Action |
|----------|------|--------|
| **approved** | An accepted plan is in the store | Proceed to task creation (step 5) |
| **needsHuman** | There is no accepted plan, or the result is unreadable | Label the issue `needs-human`, report `needsHuman`, finish |

The cycle also still has routes for `needsModification` (back to step 3, at most 3 times), `defer` and `split` (create new issues). The current `plan-review` step never returns those values, so in practice only the two rows above happen.

## Task Review Decisions

| Decision | Action |
|----------|--------|
| **approved** | Proceed to branch creation (step 7) |
| **needsChanges** | Back to task creation (step 5) with the feedback, at most 3 times; after that the issue goes to a person |
| anything else | Label the issue `needs-human`, report `needsHuman`, finish |

## Exit Reasons

All exit paths converge to `ReportCycleResultActivity` which reports back to the ADL Orchestrator:

| Exit Reason | Trigger |
|-------------|---------|
| `success` | The change was merged and deployed and the issue was closed; or a question issue was answered and closed |
| `deferred` | Plan review decided to defer the issue |
| `split` | Plan review decided to split into sub-issues |
| `needsHuman` | A person has to take over: the pre-route sent the issue to a person, clarification handed off (no answer, still unclear, or the questions could not be posted), plan or task review said so, the security scan blocked, the review panel requested changes, final acceptance needs a person, the Tamma runner is too old for the two gates, the branch moved after it was scanned and reviewed, the merge was rejected, or the merge was not confirmed in time |
| `error` | A step failed: for example branch or PR creation, a coding task, CI, an unreadable or unposted scan or review result, an escalated merge gate, or the deployment |

## What the cycle reports

The cycle ends by calling `ReportCycleResultActivity`, which reports the exit reason to the orchestrator through the engine callback and sets two workflow outputs:

| Output | Type | Description |
|--------|------|-------------|
| `exitReason` | string | Why the cycle ended (see the table above) |
| `issueNumber` | int | The issue the cycle worked on |

## Historical (retired)

Earlier versions of this page had three more sections: "Key Design Changes (from v1)", "New Activities" and "Sub-Workflow Details". They described an older cycle (a fire-and-forget code review, a merge that the cycle did not wait for, a seven-role debate in `plan-review`) and no longer matched the code, so they were removed. Each sub-workflow has its own page in the [Workflows Index](Workflows).

---

_See also: [ADL Orchestrator](Workflow-ADL-Orchestrator) | [Security Scan](Workflow-Security-Scan) | [Code Review Panel](Workflow-Code-Review-Panel) | [Final Acceptance](Workflow-Final-Acceptance) | [Merge Approval](Workflow-Merge-Approval) | [Branch Sync](Workflow-Branch-Sync) | [Deployment Pipeline](Workflow-Deployment-Pipeline) | [Workflows Index](Workflows)_
