# Workflow: Desktop Issue Cycle

| | |
|---|---|
| **Definition ID** | `desktop-issue-cycle` |
| **Definition** | The signed flow store, one file per version (see [Brain flow files](Brain-Cell-Model#brain-flow-files)) |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCyclePolicy.cs` |
| **Started by** | `POST /internal/brain/v1/workflows/start` with `workflow_id = desktop-issue-cycle`, through `ElsaBrainCellBridgeService.StartAsync` (`apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellBridgeService.cs:179`). It is the only workflow a client may start. |
| **Waits** | Durable bookmarks for step receipts, fan-in, and v2 decisions. |

Line references without a path point into the source file above.

## Purpose

Runs one issue as a series of steps that Tamma Desktop executes on the user's computer. The cell decides the next step; the computer runs it and posts a receipt. See [the brain cell model](Brain-Cell-Model).

## Stages

The push, pull-request and merge stages run with protocol v2. A v1 run completes after accept.

| Stage | Role | Model tier | Retries | What the computer is asked to do |
|-------|------|-----------|---------|------------------|
| `plan` | planner | frontier | 2 | Read the code and write an implementation plan (read-only tools, up to 24 turns) |
| `implement` | — (code task) or implementer | balanced | 3 | A code task runs [Desktop Coding](Workflow-Desktop-Coding) as a child (see below). A non-code task (docs, chore) implements the plan with tests, then commits (up to 60 turns). |
| `verify` | tester | balanced | 3 | Run build, tests and lint, and report each |
| `repair` | repairer | balanced | 3 (shared with `verify`) | Fix the reported failures without weakening tests, then commit (up to 40 turns) |
| `sync` | implementer | balanced | 3 | Merge the base into the branch. Escalate conflicts in migrations or CI configuration. |
| `review` | reviewer | frontier | 2 | Review the change against the issue and plan, then approve or list changes |
| `accept` | tester, then reviewer | frontier | 2 | Final acceptance: mark each acceptance criterion met, unmet or untested, then decide. See below |
| `push`, `open_pull_request`, `merge` | orchestrator | fast | 1 each | Perform the Git action allowed by the client's policy and report the outcome |

The step text, checks and tool lists are in `DesktopCyclePolicy.StepFor` (`DesktopCyclePolicy.cs:255`).

### The original request and the assumptions

What Tamma chose where nobody stated a preference is kept apart from what the person said (see [Desktop Requirements](Workflow-Desktop-Requirements#assumptions-and-answers-stay-apart)). The run starts with the list in `issue.assumptions`; `plan` and `implement` steps, and finished children, can add to it. Every brief shows the original issue and the list, marked as Tamma's own choices. `verify`, `review` and `accept` compare the result with the original request and the existing behaviour as well as the criteria. A criterion that rests on an assumption (`source: assumption`) and conflicts with either is a finding; at `accept` it is marked unmet.

Children get the list too. When a child's instructions leave no room for the whole request, it gets the request in a section of its own.

The plan approval and the final-acceptance question carry the list, and their text names the assumptions that may change existing behaviour. A run that asks neither shows them only in the body of `complete`; no question is added for them.

An answer or a direction given at a question is shown with its author, the person, the Orchestrator or unknown (the client did not say), in every later brief of the run.

### Implement delegates coding

The issue cycle is the general flow; coding happens in [Desktop Coding](Workflow-Desktop-Coding). The task kind comes from the triage label `tamma:<kind>`, the same kinds as the SaaS cycle's `FlowSwitchByKind`:

- **Code** (`feature`, `ui-bug`, `backend-bug`, `security-bug`, or no kind label): every `implement` pass fans out to `desktop-coding` children. The first pass starts one child, or one per part when the issue is fanned out. After `review` or `accept` sends the work back, one child runs, with the findings in its task. The kind labels go to the child, so a bug task uses `implement-fix`.
- **Not code** (`docs`, `chore`, `design`, `investigation`, `question`, `test`): the single `implement` step, unchanged.

When every child is `completed`, the parent moves to `verify` to check the integrated change. If a child gives up (it escalates, for example with `needs_debug`), the parent does not end. On v2 it counts one `implement` attempt and implements again with what is there: a code task starts one `desktop-coding` child as a revision, any other task runs the `implement` step in the parent. The child's own escalation tells the client why. A v1 parent still escalates with `child_not_completed`.

The owning seat can cancel a child on its own (`POST /workflows/cancel`). The child ends as `halted`, and the parent (v2) ends as `cancelled` with the child's message, instead of waiting: the person cancelled the work. "Cancel the run" at a child's own question does the same. A child that halted for another reason, such as a deadline, ends the parent with `child_not_completed`. Cancelling the parent ends the parent and every unfinished child.

### Fan-out

An issue labelled `fanout`, `epic` or `tamma:fanout` splits the first `implement` into 2 children: [Desktop Coding](Workflow-Desktop-Coding) for a code task, [Desktop Subtask](Workflow-Desktop-Subtask) otherwise. `fanout:N` asks for N children (2 to 8) (`DesktopCyclePolicy.cs:178`). Each child gets the issue as "Part k/N" with the fan-out labels removed. When all children are back and every one `completed`, the parent moves to `verify`. Fan-out happens once; a later review revision re-implements in the parent.

## How a receipt moves the cycle

`DesktopCyclePolicy.Advance` (`DesktopCyclePolicy.cs:344`):

| Receipt outcome | Next |
|-----------------|------|
| `Succeeded` | `plan → implement`, `implement → verify`, `repair → verify`, `verify → sync`, `sync → verify` if the branch changed and `sync → review` otherwise, `review → accept`, then the delivery stages in v2 or completion in v1 |
| `NeedsRevision` or `Failed` | Go to the stage that can fix it, with what failed in the brief (`verify` failure goes to `repair`, `review` revision goes to `implement`, anything else runs again). See [Work does not end unfinished](#work-does-not-end-unfinished) for what happens when the attempts run out. A `review` revision with finding ids (`review_issues`) spends no review attempt while each round makes progress (its findings gone); a finding that comes back gets one round with a different approach, and coming back again (or more than `MaxReviewRounds`, default 10) goes to the Orchestrator: see [A stuck review](#a-stuck-review). |
| `NeedsRevision` at `push`, `open_pull_request` or `merge` | v2 root: back to `verify`. See [The change is no longer verified](#the-change-is-no-longer-verified) |
| `Blocked` | v2 root: ask the person, then carry on from the answer. A child or a v1 root escalates. |
| Fan-in with a child that gave up | v2: implement again (see above). v1: escalate (`child_not_completed`) |
| Fan-in with a cancelled child | v2: halt (`cancelled`, saying who cancelled it). v1: escalate (`child_not_completed`) |
| Fan-in with a child that halted otherwise | Escalate (`child_not_completed`) |
| More than 40 receipts | v1 only: halt (`step_budget_exhausted`). v2 has no step cap. |

A receipt with `status = succeeded` but `tests_passed`, `lint_passed` or `review_approved` set to `false` counts as `NeedsRevision`. An unreadable receipt counts as `Failed` (`apps/tamma-elsa/src/Tamma.Activities/BrainCell/WaitForDesktopStepActivity.cs:188`). On a retry the brief includes the previous receipt's notes.

## The accept stage (final acceptance)

The same check as [Final Acceptance](../saas/Workflow-Final-Acceptance), run on the computer. It reads the issue and its acceptance criteria, `git diff base...HEAD` and the last verify results. The tester marks each criterion met, unmet or untested; the reviewer decides. The computer records the result on the issue's tracker with a comment and one `tamma:` label, and writes the per-criterion results and gap list to the run folder's `acceptance.json`. It never adds, splits or rewords criteria.

Desktop sends the status and the four `acceptance` counts (`criteria`, `met`, `unmet`, `untested`). The Elsa cell keeps only those fields for the acceptance receipt. Desktop and the Brain gateway need to support the acceptance receipt for this stage.

| Accept receipt | Next |
|----------------|------|
| `succeeded`, criteria > 0, all met | Delivery (v2) or completion (v1) |
| `succeeded` with any unmet or untested | Treated as `NeedsRevision` |
| `succeeded` with no counts or 0 criteria | Treated as `Blocked`: with no criteria a person decides |
| `NeedsRevision` (gaps) | Back to `implement`. The brief says to fix the gaps in `acceptance.json`. Spends the `accept` budget (on v1 it is shared with `review`) |
| `Blocked`, or out of attempts again after a re-plan | v2: pauses with **send back / stop**. When the reviewer is unsure and the counts show every criterion met, the user can also choose **accept**. v1: escalates |


## A stuck review

The review → implement loop is judged by progress, not by a count (see [Desktop Coding](Workflow-Desktop-Coding#self-review-keep-going-while-it-improves) for the rule). When it is stuck (the same finding rejected again after a different approach) or it reaches the runaway guard (`MaxReviewRounds`, default 10, reason `round_cap_reached`), a v2 root goes to the stage `settle_orchestrator`. The Orchestrator rates each open finding (impact, probability, severity) and chooses:

| Choice | What happens next |
|---|---|
| `revise` with a direction | Back to `implement`; the direction is in this and every later brief |
| `replan` with a direction | Back to `plan`, then on as usual |
| `tech_debt` or `known_issue` (backlog or fix next) | The client files the issue first (`file_issue`, see [The file_issue directive](File-Issue-Directive)), then on as if the review passed: `accept`, or delivery when the client cannot judge acceptance. `run.finished` carries the reason `tech_debt` or `known_issue` |
| `person` | The person chooses |

The Orchestrator's choice is an `action_approval` at `review.settle.*`, so the run's dial decides whether it has the authority. Without it, or for a critical finding (only a person can accept one), or when its answer cannot be used, the person sees the assessment and chooses: continue with a direction, tech debt, known issue (each backlog or fix next), or cancel. Each decision records `DOCUMENT.REVIEW.SETTLED` and `REVIEW.LOOP.RESOLVED` with who decided and what; each judged round records `REVIEW.LOOP.ROUND_JUDGED`. The Orchestrator may give one direction per run; after that it chooses done or the person. v1 and `desktop-subtask` runs cannot be asked, so they end with reason `stuck` or `round_cap_reached`.

## Work does not end unfinished

On a v2 root the cycle never ends unfinished work on its own. The numbers in the stage table are no longer limits on the work; they say when a stage is making no progress.

1. A step that is not done goes to the stage that can fix it, with the previous receipt's notes in the brief.
2. When the same stage has used its attempts, the cycle goes back to `plan`. The plan brief says which stage kept failing and quotes the last result. All attempt counts start over, and a plan decision (`plan-approval`) is asked again. A new plan cannot fix a failing `plan` step or a failing delivery action (`push`, `open_pull_request`, `merge`), so those skip this step and ask the person.
3. When a stage runs out of attempts again after that re-plan, the cycle asks the person: `await_human`, kind `escalation`, reason `retries_exhausted` or `step_failed`, with the stage and the last result in the question. The choices are `retry` (continue, with the answer in the next brief; after a moving base the cycle verifies first) and `abort` (stop this work). After `retry` the counts start over, and the next time a stage is stuck the cycle re-plans first again.
4. `Blocked` asks the person the same way (reason `blocked`), every time. There is no limit on how often the person is asked.
5. A moving base branch (`sync` keeps reporting `changed`) follows the same steps 2 and 3, with a count of its own.
6. A stage that passed starts its own count over, so failures that were each fixed do not add up to a re-plan. Each count belongs to one stage (`repair` counts with `verify`), so work that goes round between stages still runs out: a passing review does not clear acceptance gaps, and a passing verification does not clear a base that keeps moving. A run that was open before this rule goes on as it began.

The only ends are:

- `complete` (or `not_delivered`, when the person's rules deny every delivery action);
- the person choosing `abort` at a question, or cancelling;
- the gateway closing a run whose client was away for the whole suspension window (`wait_expired`).

**v1 clients** cannot be shown a question, so they keep the old ends: `retries_exhausted`, `step_failed`, `blocked`, `child_not_completed` and `step_budget_exhausted`.

## Delivery and decisions

A v2 root can pause for a plan decision, action approval, or guidance on an escalation. It returns `await_human` with a wait ID and the available choices. The client submits its decision to `POST /internal/brain/v1/workflows/respond`. A question waits until it is answered: there is no timeout unless the issue has a `wait-timeout:N` label or the flow definition sets one; only then does an unanswered wait halt with `wait_expired`. One limit remains: [run retention](Brain-Cell-Model#run-retention) deletes a run that sat idle past its retention window, and a question answered after that finds no run. A child escalates if a step requests approval.

### The change is no longer verified

A run can stop after its change was verified and reviewed, and its checkout can then be deleted or get a new commit. The client does not deliver that change. It answers `push`, `open_pull_request` or `merge` with `status: needs_revision`, and the cycle (engine 20 and later):

1. goes back to `verify`, then through `sync`, `review` and `accept` as usual, and starts delivery again at `push`;
2. counts it, with as many attempts as `verify` has. A verification that passes does not give them back;
3. forgets what was decided about the earlier content: an approval of the action, an acceptance by a person, and a pull request that was opened with it.

When those attempts run out, it asks the person with the reason `unverified_change`. `retry` verifies first; `abort` stops the work. Only a person answers this question, or the one with the reason `same_result_after_answer`, because an answer starts the attempts over: anything but `answered_by: user` is refused with `400 approval_requires_user`. A delivery that `failed` keeps its own attempts and is tried again.

### A denied commit

When the commit of `implement` or `repair` is denied, by the person's rules, at the approval, or in the coding child, a v2 root asks: kind `action_approval`, action `commit`, reason `action_denied`. The work is kept. Only the person may answer, whatever the client declares:

| Option | What happens |
|---|---|
| `approve` | The step runs again, told to commit the work as it is. For a code task the cycle does this itself, without a new coding run, and goes on with `verify`. |
| `retry` | The step runs again with the person's answer. The attempt counts start over. |
| `abort` | The run ends with `not_delivered`. The work stays on the branch's checkout. |

A `desktop-subtask` or v1 run cannot ask and keeps its end.

### Denied delivery

A denied or skipped push or pull request falls back to local merge. If the merge is denied and a pull request is already open, the cycle completes with that delivery. If no pull request was opened, it returns `not_delivered`.

## Who may answer

With a client that declares `marked_answers`, only the person answers this flow's questions: the plan, every approval, a stuck review and every "not done" question. An automatic answer, or one that does not say who gave it, is refused with `400 approval_requires_user` and the question stays open. A deadline changes nothing. An older client's automatic answers are taken as before, except at the two questions named above. The other flows' lists are on their pages.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `issueJson` | string | The wire `IssueContext`: title, summary, labels, language, and `assumptions` (optional) |
| `protocolVersion` | string | Selects the v1 or v2 cycle behavior |

The bridge also sets instance properties: tenant, pool, run id, workflow id, pack version and the issue.

## Outputs

`complete` has a body with `assumptions` when the run has any. `brainOutcome` records `completed`, `escalated` or `halted`. The v2 terminal directive and run event distinguish `not_delivered` from completion.

## Events

Desktop v2 records events including `run.started`, `stage.changed` and `run.finished`. The client reads them through the brain cell events endpoint.

---

_See also: [Final Acceptance](../saas/Workflow-Final-Acceptance) · [Desktop Subtask](Workflow-Desktop-Subtask) · [Brain cell model](Brain-Cell-Model) · [Workflows](Workflows)_
