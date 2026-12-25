# Workflow: Desktop Coding

| | |
|---|---|
| **Definition ID** | `desktop-coding` |
| **Definition** | The signed flow store, one file per version (see [Brain flow files](Brain-Cell-Model#brain-flow-files)) |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCodingPolicy.cs` |
| **Started by** | [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) as a child, once per code task. Desktop can also start it as a root with `POST /internal/brain/v1/workflows/start`, `workflow_id = desktop-coding`, protocol v2 and a `run_context` (Desktop pool only; a SaaS cell answers `404`). |
| **Waits** | Durable bookmarks for step receipts, the debug child, the `needs_debug` decision, and the other questions to the person. |

## Purpose

One task in, one tested change out. This is the Desktop counterpart of the SaaS `tdd-cycle` and `tdd-with-debug-retry`. It goes through the steps a senior engineer takes: design notes before code, failing tests first, the smallest change that passes them, a refactor, running the change for real, and a self-review against a checklist.

The cell holds the stages, the counters, the check statuses and document hashes. The computer runs every step with the project's own tools. **The flow says what must be true, and the agent picks the tools.** No step names a test runner, logger or tracer.

## Stages

| Stage | Role (prompt) | What must be true | Checklist items |
|-------|---------------|-------------------|-----------------|
| `design` | planner (`developer/plan-implementation`) | Design notes written before any code. No files changed. | `conventions`, `error_handling`, `logging`, `observability`, `data` |
| `red` | tester (`tester/write-tests`) | Tests for the acceptance criteria, edge cases, invalid input, failure paths, and logs or traces where the project tests them. Every new test fails, for the right reason. | `acceptance`*, `edge_cases`, `invalid_input`, `failure_paths`, `logs_traces` |
| `green` | implementer (`developer/implement-feature`, or `implement-fix` for a bug) | The red tests pass, built against the design notes, without editing the red tests | `red_tests_pass`*, `design_followed` |
| `red_review` | reviewer (`senior_developer/code-review`) | Runs only when green changed the red tests and said why. The reviewer accepts or rejects the change. | — |
| `refactor` | implementer (`developer/refactor`) | Everything stays green, and the red tests are unchanged | `behaviour_kept`* |
| `verify` | tester (the project's build, test and lint, then `tester/verify-change`) | The full suite, lint and build pass. The change was run and its real output checked: logs, traces, and data read back. | `build`, `tests`*, `lint`, `run`, `logs`, `traces`, `data` |
| `self_review` | implementer (`developer/self-review`) | The checklist holds against the design notes | `error_handling`, `logging`, `traces`, `data`, `tests`, `docs`, `config` |

\* Must be `done`. Any other item may be `n/a`, with the reason as its evidence.

### The original request and the assumptions

What Tamma chose where nobody stated a preference is kept apart from what the person said (see [Desktop Requirements](Workflow-Desktop-Requirements#assumptions-and-answers-stay-apart)). The list comes with the task; `design` and `green` can add to it, and `complete` carries it up to the issue cycle. Every brief shows the task and the list. `red_review`, `verify` and `self_review` compare the change with the original request and the existing behaviour as well as the criteria; a criterion that rests on an assumption and conflicts with either is a finding (category `acceptance` at self-review). The `desktop-debug` child gets the original request in a field of its own. An answer or a direction is shown with its author: the person, the Orchestrator or unknown.

### Evidence

Every receipt reports `coding.checks`: one entry per checklist item, each `{"id", "status": "done" | "n/a" | "failed", "evidence"}`. Evidence is the commands that ran and a short summary of their output. If an item is missing, has no evidence, is `failed`, or is `n/a` where it must be `done`, the step is sent back with the missing items named. Each send-back spends that stage's retry budget.

### Red must fail, for the right reason

The red receipt reports `coding.tests_written`, `coding.tests_failed` (counted from the run output), `coding.fail_reason` and `coding.red_tests_sha256`, plus the run output as a `test_report` document.

- No test report (or an empty one), zero tests, or more failures than tests written: the step is sent back. The cell never counts generated tests as failures, which was the gap the audit found in the SaaS `tdd-cycle`.
- Some new tests already pass: flagged, and red is sent back to rewrite them. The count goes into `red_rewrites`.
- `fail_reason` is `test_error` or `environment`: sent back. Only `assertion` and `missing_code` count.
- Red gets 3 tries. After that see [When a run is stuck](#when-a-run-is-stuck).
- A revision child (labelled `tamma:revision` by the issue cycle) may report `tests_written: 0` when the review findings change no behaviour (naming, comments, structure). Its `acceptance` evidence names the existing tests that cover the change, and it goes straight to green. Its new tests may also already pass (a done check that asks for a test of what the code already shows); it goes to green with them too, and no refusal is recorded. Either way only on a real run: a test report, a hash of the tests it keeps, and a fail reason of `assertion` or `missing_code`. A first run is still sent back for tests that already pass (port of tamma-desktop #627).

At `red` the cell drops the top-level `tests_passed`, because failing red tests are not a failed step.

### The red tests stay

`green` and `refactor` report `coding.red_tests_sha256` again.

- A different hash with no `red_change_reason`: sent back to restore the tests. When the tests pass that way and green is out of attempts or `blocked`, the person decides. See [A refusal is not debugged](#a-refusal-is-not-debugged).
- A different hash with a reason: goes to `red_review`. The reviewer's brief carries the reason and both hashes. If the reviewer accepts, the new hash becomes the red tests and `red_tests_changed` is set. If the reviewer rejects, it goes back to green to restore them.
- A rejected change the client had already refused and put back, now offered again with a reason that names an acceptance criterion: the client says so with `coding.red_change_repeat: criterion_backed`, and a v2 root run asks the person at once (engine 21). See [A test change that was refused twice](#a-test-change-that-was-refused-twice).
- `refactor` may never change them.

### A test change that was refused twice

The run pauses with `await_human`, kind `escalation`, reason `red_tests_edited`, stage `green`. Only the person may answer, whatever the client declares; an answer from anyone else is refused with `400 approval_requires_user`. The question names no test and no criterion.

| Option | What happens |
|---|---|
| `restore_red_tests` | The tests go back to how red wrote them, and green runs again with its attempts started over. |
| `approve_red_edit` | The change is accepted without a second review: its hash becomes the red tests and `red_tests_changed` is set. The run goes on to refactor, or to verify when the refactor is done. Any other hash is treated as a new change and is reviewed again. When green then counts, all its counts start over. |
| `abort` | The run stops (`red_tests_edited`). |

A child run, a v1 run and a client that does not send the value keep the usual path: back to green, and a settle on the last attempt.

### A refusal is not debugged

From engine 21 a bug leads to debugging and a refusal does not. The two have a count each, both limited by `MaxGreenAttempts` (default 3).

- **Measured failure:** the client's own run shows it. `tests_passed` is `false` at green or verify, or verify reports a checklist item other than `lint` as `failed`. The debug run and the `needs_debug` question get only these.
- **Refusal:** every other result of green, verify or `red_review` that is not accepted. Changed red tests, missing evidence, a missing hash, a rejected change to the red tests, or a `failed` reply with no measured failure. Only lint failing at verify is one too for a dispute; its count is [the problem's](#a-failed-verification).

When the refusals are used up:

- **The tests pass, but the red tests were changed and no reason was given.** A v2 root run asks `red_tests_edited` with the three options above, about exactly the change in the last result, and only the person may answer. When green reports `blocked` like that, it asks at once. Approving accepts the change, not the reply: when green had not succeeded or its evidence was incomplete, it runs again with the approved tests and is told what is still open.
- **Anything else.** A v2 root run asks `retries_exhausted`. The question says that the last test run passed when it did.
- **A client that does not declare `red_tests_edited`** cannot answer the first question. It is asked `retries_exhausted` or `blocked` instead, with the same facts. `retry` sends green back to restore the tests, with the answer in the brief; it approves nothing.
- **A child or a v1 run** cannot ask. It ends with `red_tests_edited`, `retries_exhausted` or `blocked`, and none of them says that the tests failed.

A run from before engine 21 had one count for both. What it counted stays with the refusals, so it starts no debug run.

### A failed verification

On v2, for a run that started with this rule (an open run goes on as it began):

- **It goes to the developer.** `green` gets the failed checks, the problem ids and the summary of the output that verify reported. Then verify runs again. Missing evidence alone, with nothing failed, asks verify for it again.
- **It runs again without a change only once,** and only when verify reports `coding.fail_reason: environment`: the machine or the network failed, not the code. That costs no attempt. When it fails again, it goes to the developer.
- **It is counted per problem.** Verify names each problem in `review_issues` with an id that stays the same. Without ids, the failed check is the problem. The same problem `MaxGreenAttempts` times (default 3), or `MaxReviewRounds` failed verifications in a row (default 10), is no progress: the [debug hand-off](#failures-and-the-debug-hand-off), with that fact in the question. The Orchestrator may answer it when it has the authority, otherwise the person. When verify never says what failed, or only lint fails, there is no bug to find: the run asks `retries_exhausted` instead.

### A pass starts the count over

On v2, a stage that passed starts its own count over, so failures that were each fixed do not add up to a new design. `green` and its measured failures are cleared when green counts, not when it leads to a review of a test change. A verification that passes clears what it and green counted, and the debug rounds before it. A problem that verify named keeps its count, because one that comes back after a pass was not fixed.

### A refusal can be disputed

From engine 22, when the flow version has routes for it and the client declares `refusal_dispute`. The agent can say a refusal is wrong, or that
the real problem is somewhere else. What counts is what the computer measures again, not what the agent says.

1. The step names the refusal. The agent disputes it on its receipt, and the computer checks it without a model. If the check is missing, the run asks for it once (`verify_refusal`). When it cannot be made or finds nothing out, the refusal stands and the stage runs again as a normal retry.
2. The cell works out which outcomes the measurements allow. It uses only those the client also allows.
3. A refusal that was wrong is lifted without a question. Its attempt comes back, at most as often as the stage has attempts, and the refused result still has to pass every other check.
4. Otherwise the run asks (`refusal_disputed`). The Orchestrator may pick an outcome the flow has a route for. The person decides the rest. A child run asks this question too.

| Outcome | What happens |
|---|---|
| The refusal was wrong | The work goes on. |
| The refusal is right | The agent fixes it at the same stage. |
| It is a bug | Debugging starts with the measured failure. Only when the latest measured run failed. |
| The tests have to change | An edit with a stated reason goes to `red_review`. |
| The design has to change | Back to `design`. The red tests stay. |
| The requirement is unclear | The flow `requirement-question` starts. |
| A tool is missing | The flow `tool-availability` starts. |
| None of these | The person decides. |

- The two flows start only for a client that declares `refusal_flows`, on a flow version that has routes to them, and each once for the same thing. Otherwise the person decides. A child run of the issue cycle can start them too.
- After an answer, or when the tool is available, has an alternative or can be left out, the work goes back to the same stage. When the person chooses to install the tool (from engine 23), the work also goes back to the same stage, and the agent installs it under the run's action levels. Tamma never installs a tool on its own. When an agent said that the tool can be used and it is missing again in the same coding run, the person decides at once (from engine 23). When the tool is not available, the person decides. When the person's choice in that flow stops the work, the run ends. When the flow fails, runs out of time or gives no answer, the refusal stands and the stage runs again.
- A dispute costs no attempt. The same thing can be disputed again only with new evidence and a newer measurement.
- Once the person is asked `red_tests_edited`, that change can no longer be disputed.
- The claim stays on the computer. Events hold ids, codes, counts and hashes.
- If the client stops supporting disputes in the middle of one, the refusal stands and the stage runs again. The person is asked when the attempts run out, as before.

Every code and rule: [the bridge document](https://github.com/Tam-ma/tamma/blob/main/docs/architecture/brain-cell-bridge.md#a-refusal-can-be-disputed-engine-22).

### Failures and the debug hand-off

The Desktop version of `tdd-with-debug-retry`:

- Measured failures at green have a budget: `MaxGreenAttempts`, default 3 (the third in a row ends it), set by the flow definition. Verify counts [per problem](#a-failed-verification); on v1 it shares green's budget. Refusals have [their own](#a-refusal-is-not-debugged). After a verify failure, green goes straight back to verify, because the refactor already ran.
- When the measured failures use it up:
  - **Root run, with `desktop-debug` registered as a child workflow in the cell:** a `desktop-debug` child runs. When it completes, green runs again with the root cause, and both counts start over. A debug child that does not complete spends a debug round and runs again (v1: the run escalates with `debug_failed`). Today [Desktop Debug](Workflow-Desktop-Debug) runs only as a root, so this path is off.
  - **Root run on v2, without `desktop-debug`:** the run pauses with `await_human`, kind `escalation`, reason `needs_debug`, and the options `retry` and `abort`. Desktop can run [Desktop Debug](Workflow-Desktop-Debug) as a root for the failing task. With `refusal_dispute`, the question carries `measured_failure` to start it with. A `retry` answer carries the root cause, which goes into the next green brief. A person's `retry` may be empty: green then runs again, told to look for the person's words in the thread on that computer. An automatic `retry` that is empty, or repeats the last root cause, asks again once; the second one in a row makes the question the person's.
  - **A child run, or v1:** the run escalates with `needs_debug`.
- At most 2 debug rounds since the last verification that passed. After that see [When a run is stuck](#when-a-run-is-stuck).
- `self_review` changes go back to green with no round limit while each round makes progress. See [Self-review: keep going while it improves](#self-review-keep-going-while-it-improves). A self-review receipt that is not an answer (no `review_approved`, or a failed step) still has a count of 3. Every other stage also gets 3 tries.
- If a step's commit comes back `denied`, a v2 root asks the person, and only the person (kind `action_approval`, action `commit`, reason `action_denied`): `approve` commits it after all, `retry` changes something first, `abort` stops. The work is kept. A child or a v1 run escalates with that reason, and the [issue cycle](Workflow-Desktop-Issue-Cycle#a-denied-commit) asks the same question for its child. `needs_approval` asks the person on a v2 root (reason `action_needs_approval`); a child or a v1 run escalates.
- v1 only: more than 40 steps halts the run. v2 has no step cap.

### When a run is stuck

A v2 root run does not end unfinished on its own. When a stage is out of tries (red, refactor and the others after 3; green after 2 debug rounds; a self-review loop that is stuck has its own route, below):

1. The run goes back to `design` once, with the stage that kept failing and the last result in the brief. The accepted red tests are kept, so after the new design the run goes straight to `green`. All counts start over.
2. Out of tries again after that: the run asks the person (`await_human`, kind `escalation`, reason `retries_exhausted`, options `retry` and `abort`). `retry` puts the answer in the next brief, starts the counts over and carries on. Only `abort` ends the run.

A `blocked` step asks the person the same way (reason `blocked`). A question waits until it is answered; `WaitTimeoutSeconds` is off (-1) by default.

A **child** run (the usual case: the issue cycle runs coding as a child) and a **v1** run do not ask these "stuck" questions. (The settle wait below is unchanged and still opens in a v2 child.) They keep the old ends (`retries_exhausted`, `needs_debug`, `blocked`, `action_needs_approval`). The parent issue cycle then carries on: it runs coding again as a revision, re-plans, and asks the person ([Work does not end unfinished](Workflow-Desktop-Issue-Cycle#work-does-not-end-unfinished)).

## Self-review: keep going while it improves

A run that improves every round is not stopped by a round counter (benchmark cmp7: three self-review rounds, each fixing the previous finding with the tests growing 40 → 42 → 44, ended `retries_exhausted` on a fixed count of 3). The rule is in `DesktopReviewProgress` (pure), and the issue cycle's review and the debug flow's fix review use it too.

- **Progress.** A round counts as progress when the blocking findings it was given are gone from the next review (by finding id from `review_issues`), the tests are green and their count (`coding.tests_total`) is not lower, and the change (`coding.change_sha256`) is not the same as before. Each round is judged on its own receipts: a count or hash the round does not report is not checked (the round event records the check as `skipped`), and it is never taken from an earlier round. While rounds progress, the loop goes on.
- **Not stuck yet.** A finding from any earlier round that comes back (so findings that alternate, A → B → A, are not progress), failing or fewer tests, a fix that changed nothing, or a review with no finding ids is a round without progress. The next green is told why the last fix was rejected and to take a different approach, and it runs on the frontier tier.
- **Stuck.** A round without progress right after the different approach: the agents are stuck. The run does not end and does not ask the person straight away.
- **Runaway guard.** More than `MaxReviewRounds` rounds (default 10, set by the flow definition) takes the same route with reason `round_cap_reached`. It is a last resort, not the normal stop.
- **Fix the whole class; report everything at once.** The green brief after a review asks to fix each finding everywhere the same pattern occurs (AVERAGE next to SUM) and to add a test for each place. The self-review brief asks for every instance of a problem in one pass, and later rounds re-check every earlier finding and everything the latest fix touched.

### When the loop is stuck: the Orchestrator decides first

The stuck (or capped) loop goes to `settle_orchestrator`. The Orchestrator first rates every open finding (`settle.assessment`): impact (`data_loss`, `wrong_results`, `broken_feature`, `degraded`, `cosmetic`, `internal`), probability (`common`, `specific_inputs`, `rare`, `theoretical`) and severity (`critical`, `major`, `minor`, `trivial`), with a short reason for each, plus whether there is a workaround and whether it can be detected or reversed. Then it decides, guided by the risk (`DesktopFindingRisk`):

| Risk | Decision |
|---|---|
| High impact and likely, or severity critical | `revise`: continue with `settle.direction` ("take approach X", "drop finding F as out of scope"), or `replan`: the same, with the design redone first (the accepted red tests stay). The Orchestrator can never accept a critical finding as done: only a person can (the risk guard). Its rating is never below the reviewer's: per finding the higher severity counts (the most severe entry when an id is listed twice), a security finding (a category naming security, appsec or a vulnerability) is critical, and a missing or unknown reviewer severity counts as major. |
| Real impact but unlikely, or likely but low impact | `tech_debt`: done now, the fix deferred. `settle.suggested_fix` is required. |
| Low impact and unlikely, or a limitation by design | `known_issue`: done, an accepted limitation. |

With `tech_debt` or `known_issue` it also chooses when the fix happens (`settle.when`): `backlog` (filed for the tech-debt triage) or `fix_next` (filed, then started once this run is delivered). The priority hint (`p0` … `p3`) comes from the assessment. A decision that departs from the guidance needs `settle.rationale`. An unusable answer (no rating, a missing direction or fix) goes to the person.

The decision is an `action_approval` on `review.settle.revise` or `review.settle.accept_*`, so the run's dial decides whether the Orchestrator has the authority; the client approves on its own within it. Otherwise, on the risk guard, or when the Orchestrator chooses `person`, a person decides. The card shows the findings, the assessment and what was tried, with the recommended option first: continue with my direction (the answer is the direction), done with a known issue (backlog or fix next), defer as tech debt (backlog or fix next), or cancel the run. Only an explicit cancel (`abort`) cancels: a typo, no choice or an option the card does not offer asks again. The person may continue without writing a direction; an automatic answer without one asks again once, and then the question is the person's. When the Orchestrator's decision step fails three times, the person decides: the work and what the loop tried are kept, and nothing is designed again. A child run hands a person decision to its parent (reason `stuck` or `round_cap_reached`). A v1 run cannot settle and escalates with that reason.

A direction resets the loop's rounds and strikes and goes into the next green and self-review briefs. Done completes the run with the findings as `review_notes`, `review_settled: true` and `deferred_as`, `fix_when`, `deferred_by` and `priority` on the result; `run.finished` carries `deferred_as` as its reason. Every resolution is recorded: `review.loop_resolved` on the run ledger and `REVIEW.LOOP.RESOLVED` (who: `orchestrator` | `person`; how: `direction` | `known_issue` | `tech_debt` | `cancel` | `handed_to_parent`; the assessment). Before it completes, a v2 client that declared `file_issue` files the known-issue or tech-debt issue (stage `file_issue`); `complete` then carries `deferral`, filed (`#N`) or not filed and why, and a `follow_up` run id when the fix is next. See [The file_issue directive](File-Issue-Directive).

## Settle a capped review

When a review runs out of rounds and the reviewer still asks for changes, the stage settles it instead of stopping. Each capped stage declares who settles (`settle: team | orchestrator`); a test fails when a capped stage has none. The rules are in `DesktopReviewSettle` (pure, like the other policies).

- **Team:** the Orchestrator, the author and each reviewer. Each votes `accept`, `revise` or `person` with a reason, an optional `red_flag` and `objections` (open issue ids). Seats on the same account and model are one voter. The cell keeps only an identity hash, never the names or the reasons.
- **Majority:** a strict majority of all voters decides, with at least 2 valid voters.
- **Red flag:** an open blocking or major issue in a protected category (anything but performance, maintainability, style, test and documentation, so `security`, `safety`, `correctness`, `other` and unknown are protected), a missing issue list, or a valid vote with `red_flag`. A red flag, a tie or too few valid votes goes to the Orchestrator alone (`settle_orchestrator`). Its invalid answer goes to the person.
- **Extra rounds:** at most 1 extra revision round from settle per review.
- **Dial:** the decision is an action with a level: `review.settle.revise` 30, `review.settle.accept_minor` 45, `review.settle.accept_major` 60, `review.settle.accept_protected` 90. The run waits on an `action_approval` with that action, and the Desktop's dial decides whether the person is asked. An approved accept is checked again; the stricter action governs and is recorded.
- **Event:** `DOCUMENT.REVIEW.SETTLED` with ids, counts, votes by slot, red-flag slots and `decidedBy`, and no free text. The run ledger gets `review.settled`.
- Review stages may report `review_issues` (`{id, severity, category}`) for this.

In `desktop-coding` the settled reviews are `self_review` (stuck or at its guard, above; settled by the Orchestrator) and `red_review`. For `red_review`: its rejections count as refusals, and one on the last attempt (v2 runs) is settled. When the vote step fails three times the Orchestrator decides, and when its step does too, the person. Accept keeps the red-test change; revise grants one more green attempt. A green that fails its own tests is not a review and still goes to debugging. A change that was refused twice goes to the person before any settle.

## Who may answer

At `refusal_disputed` the Orchestrator may pick the outcomes the flow has a route for. With a client that declares `marked_answers`, it may otherwise pick only `retry`: at `needs_debug`, once at a blocked step, and as a direction in a stuck self-review whose one extra round is not used up. At a blocked step its `retry` keeps every counter as it is; when the same stage is blocked again and no step succeeded since, the person answers. Where a `retry` starts the attempts or rounds over it is the person's: `retries_exhausted`, `same_result_after_answer` and `round_cap_reached`. The person alone may also decide about a test change that was refused twice, pick `abort`, approve a commit, go with a settle's choice, or finish with the findings left open (`known_issue`, `tech_debt` and their "fix next" forms), and answers whether to file the issue. When a debug run finds no root cause, the `needs_debug` question stays open for the person. Any other automatic answer, or one that does not say who gave it, is refused with `400 approval_requires_user`. A deadline changes nothing: when it passes, the run halts with `wait_expired`, except that an unanswered filing question leaves the issue not filed.

## Complete

`complete` carries a body with the result, and `assumptions` when the run has any. The evidence stays in the receipts and the run folder.

```json
{
  "kind": "complete",
  "body": {
    "stage_id": "complete",
    "assumed": false,
    "coding": {
      "tests_written": 5, "red_tests_failed": 5, "red_rewrites": 0,
      "red_tests_changed": false, "debug_rounds": 0,
      "checks": [{ "stage_id": "verify", "id": "logs", "status": "done" }],
      "documents": [{ "kind": "test_report", "sha256": "…", "byte_len": 812, "summary": "" }]
    }
  }
}
```

As a child, the run reports `completed`, `escalated` or `halted` to the issue cycle's fan-in.

## Cancel

The owning seat can cancel a coding run with `POST /internal/brain/v1/workflows/cancel`, as a root or as a child. Desktop does this when it stops the issue cycle, or when it finds a child after a restart that no cycle is driving. The run answers `halt` (`cancelled`). A cancelled child reports `halted` at fan-in, so the parent (v2) ends as `cancelled` too, with the child's message saying who cancelled it, instead of waiting. "Cancel the run" at a child's own question does the same. Cancelling the parent cycle ends every unfinished child; their `run.cancelled` event has `reason_code: parent_cancelled`. Cancelling a run again, or one that already finished, answers how it ended. Another tenant, pool or seat gets 404.

## Events and resume

The ledger records `run.started`, `run.context_bound` (on a root), `stage.changed` for each stage, the wait events, and `run.finished`. `/workflows/active` lists a root coding run with its stage label (for example "Making the tests pass" or "Waiting for a root cause"). A child coding run is listed under its parent's `children`.
