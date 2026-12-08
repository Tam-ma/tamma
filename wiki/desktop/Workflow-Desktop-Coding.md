# Workflow: Desktop Coding

| | |
|---|---|
| **Definition ID** | `desktop-coding` |
| **Class** | `DesktopCodingWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DesktopCodingWorkflow.cs` |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopCodingPolicy.cs` |
| **Started by** | [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) as a child, once per code task. Desktop can also start it as a root with `POST /internal/brain/v1/workflows/start`, `workflow_id = desktop-coding`, protocol v2 and a `run_context` (Desktop pool only; a SaaS cell answers `404`). |
| **Waits** | Durable bookmarks for step receipts, the debug child, and the `needs_debug` decision. |

## Purpose

One task in, one tested change out. This is the Desktop counterpart of the SaaS `tdd-cycle` and `tdd-with-debug-retry`. It goes through the steps a senior engineer takes: design notes before code, failing tests first, the smallest change that passes them, a refactor, running the change for real, and a self-review against a checklist.

The cell holds the stages, the counters, the check statuses and document hashes. The computer runs every step with the project's own tools. **The flow says what must be true, and the agent picks the tools.** No step names a test runner, logger or tracer.

## Stages

`design → red → green (→ red_review) → refactor → verify → self_review → complete`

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

- A different hash with no `red_change_reason`: sent back to restore the tests.
- A different hash with a reason: goes to `red_review`. The reviewer's brief carries the reason and both hashes. If the reviewer accepts, the new hash becomes the red tests and `red_tests_changed` is set. If the reviewer rejects, it goes back to green to restore them.
- `refactor` may never change them.

### Failures and the debug hand-off

The Desktop version of `tdd-with-debug-retry`:

- Green failures, verify failures (which go back to green) and rejected red-test changes share one green budget: `MaxGreenAttempts`, default 3 (the third failure ends it), set on the Init Coding activity in Studio. After a verify failure, green goes straight back to verify, because the refactor already ran.
- When the green budget runs out:
  - **Root run, with `desktop-debug` registered as a child workflow in the cell:** a `desktop-debug` child runs. When it completes, green runs again with the root cause, and its budget resets. A debug child that does not complete spends a debug round and runs again (v1: the run escalates with `debug_failed`). Today [Desktop Debug](Workflow-Desktop-Debug) runs only as a root, so this path is off.
  - **Root run on v2, without `desktop-debug`:** the run pauses with `await_human`, kind `escalation`, reason `needs_debug`, and the options `retry` and `abort`. Desktop can run [Desktop Debug](Workflow-Desktop-Debug) as a root for the failing task. A `retry` answer carries the root cause, which goes into the next green brief. A `retry` with an empty answer asks again.
  - **A child run, or v1:** the run escalates with `needs_debug`.
- At most 2 debug rounds. After that see [When a run is stuck](#when-a-run-is-stuck).
- `self_review` changes go back to green, on their own count of 3. Every other stage also gets 3 tries.
- If a step's commit comes back `denied`, the run escalates (`action_denied`): the person's rules said no. `needs_approval` asks the person on a v2 root (reason `action_needs_approval`); a child or a v1 run escalates.
- v1 only: more than 40 steps halts the run. v2 has no step cap.

### When a run is stuck

A v2 root run does not end unfinished on its own. When a stage is out of tries (red, refactor, self_review and the others after 3; green after 2 debug rounds):

1. The run goes back to `design` once, with the stage that kept failing and the last result in the brief. The accepted red tests are kept, so after the new design the run goes straight to `green`. All counts start over.
2. Out of tries again after that: the run asks the person (`await_human`, kind `escalation`, reason `retries_exhausted`, options `retry` and `abort`). `retry` puts the answer in the next brief, starts the counts over and carries on. Only `abort` ends the run.

A `blocked` step asks the person the same way (reason `blocked`). A question waits until it is answered; `WaitTimeoutSeconds` on the Init Coding activity is off (-1) by default.

A **child** run (the usual case: the issue cycle runs coding as a child) and a **v1** run do not ask these "stuck" questions. (The settle wait below is unchanged and still opens in a v2 child.) They keep the old ends (`retries_exhausted`, `needs_debug`, `blocked`, `action_needs_approval`). The parent issue cycle then carries on: it runs coding again as a revision, re-plans, and asks the person ([Work does not end unfinished](Workflow-Desktop-Issue-Cycle#work-does-not-end-unfinished)).

## Settle a capped review

When a review runs out of rounds and the reviewer still asks for changes, the stage settles it instead of stopping. Each capped stage declares who settles (`settle: team | orchestrator`); a test fails when a capped stage has none. The rules are in `DesktopReviewSettle` (pure, like the other policies).

- **Team:** the Orchestrator, the author and each reviewer. Each votes `accept`, `revise` or `person` with a reason, an optional `red_flag` and `objections` (open issue ids). Seats on the same account and model are one voter. The cell keeps only an identity hash, never the names or the reasons.
- **Majority:** a strict majority of all voters decides, with at least 2 valid voters.
- **Red flag:** an open blocking or major issue in a protected category (anything but performance, maintainability, style, test and documentation, so `security`, `safety`, `correctness`, `other` and unknown are protected), a missing issue list, or a valid vote with `red_flag`. A red flag, a tie or too few valid votes goes to the Orchestrator alone (`settle_orchestrator`). Its invalid answer goes to the person.
- **Extra rounds:** at most 1 extra revision round from settle per review.
- **Dial:** the decision is an action with a level: `review.settle.revise` 30, `review.settle.accept_minor` 45, `review.settle.accept_major` 60, `review.settle.accept_protected` 90. The run waits on an `action_approval` with that action, and the Desktop's dial decides whether the person is asked. An approved accept is checked again; the stricter action governs and is recorded.
- **Event:** `DOCUMENT.REVIEW.SETTLED` with ids, counts, votes by slot, red-flag slots and `decidedBy`, and no free text. The run ledger gets `review.settled`.
- Review stages may report `review_issues` (`{id, severity, category}`) for this.

In `desktop-coding` the capped review is `red_review`: its rejections spend the green budget, and a rejection on the last green attempt (v2 runs) is settled. Accept keeps the red-test change; revise grants one more green attempt. A green that fails its own tests is not a review and still goes to debugging.

## Complete

`complete` carries a body with the result. The evidence stays in the receipts and the run folder.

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

The owning seat can cancel a coding run with `POST /internal/brain/v1/workflows/cancel`, as a root or as a child. Desktop does this when it stops the issue cycle, or when it finds a child after a restart that no cycle is driving. The run answers `halt` (`cancelled`). A cancelled child reports `halted` at fan-in, so the parent escalates `child_not_completed` instead of waiting. Cancelling the parent cycle ends every unfinished child; their `run.cancelled` event has `reason_code: parent_cancelled`. Cancelling a run again, or one that already finished, answers how it ended. Another tenant, pool or seat gets 404.

## Elsa steps

Init Coding → Prepare Step → Wait For Desktop Step (or the debug fan-out, or Wait For Root Cause) → Advance Coding / Apply Answer → Prepare Step … → Finish Coding. The flowchart is built only from JSON-serializable activities. It is seeded in every cell, because the issue cycle starts it as a child, and it can be edited in Studio.

## Events and resume

The ledger records `run.started`, `run.context_bound` (on a root), `stage.changed` for each stage, the wait events, and `run.finished`. `/workflows/active` lists a root coding run with its stage label (for example "Making the tests pass" or "Waiting for a root cause"). A child coding run is listed under its parent's `children`.
