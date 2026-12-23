# Workflow: Desktop Debug

| | |
|---|---|
| **Definition ID** | `desktop-debug` |
| **Definition** | The signed flow store, one file per version (see [Brain flow files](Brain-Cell-Model#brain-flow-files)) |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopDebugPolicy.cs` |
| **Started by** | `POST /internal/brain/v1/workflows/start` with `workflow_id = desktop-debug`, protocol v2 and a `run_context`. Usually started after [Desktop Requirements](Workflow-Desktop-Requirements) or [Desktop Triage](Workflow-Desktop-Triage) names it. Desktop pool only: a SaaS cell answers `404`. |
| **Waits** | Durable bookmarks for step receipts and for the user's choices. |

## Purpose

Investigates a bug whose cause is not known, for example "works locally, broken after deploying to Cloudflare Workers". It works the way a senior engineer does: gather the evidence first, reproduce the bug where it happens, test one hypothesis at a time until one cause is confirmed, write down the cause, and fix it at the cause. A fix that hides the symptom is rejected.

The cell holds the steps, the counters, the hypothesis ids and the document hashes. The user's computer runs every step and keeps the bug report, the logs, the data samples, the hypotheses and every document. The flow names what to check; the agent uses the project's own tools and the runtime's (for Cloudflare Workers, `wrangler dev` and its output).

## Steps

| Stage | Prompt (role / action) | What happens |
|---|---|---|
| `intake` | product_owner / `triage-intake` | Writes the bug report: the symptom, where it happens (`local`, `target_runtime`, `staging` or `prod`), what changed, and the evidence. Reports `ready`, or `clarify` with questions. |
| `gather` | devops / `collect-telemetry` | Checks the logs (app and runtime), the data (stored state, requests and responses), the config, env and bindings, what changed between working and broken, and the existing traces. Changes no code. Reports `enough` or `thin`. |
| `instrument` | developer / `add-observability` | Only when the evidence is thin. Adds temporary traces or log lines at the suspect boundaries and request ids, then `gather` runs again. At most 2 rounds. |
| `reproduce` | tester / `write-regression-test` | Reproduces the bug in the stated runtime and writes a failing test or script. Reports the command and its failing output as a test report. |
| `hypothesize` | senior_developer / `debug-rootcause` | Writes ranked hypotheses, each with the evidence for and against it and a cheap experiment. Changes no file. |
| `experiment` | developer / `debug` | Runs the experiments one hypothesis at a time. Each changes one variable and has its prediction written first. Each result is `confirmed`, `ruled_out` or `inconclusive`. |
| `root_cause` | senior_developer / `summarize-technical` | Writes the root-cause document with six sections: cause, evidence (redacted log excerpts and data samples), ruled out, blast radius, instrumentation, observability follow-ups. |
| `root_cause_review` | senior_developer / `plan-review` | An independent reviewer approves the cause or sends it back. The reviewer role gets a different provider when one is available. |
| `fix` | developer / `implement-fix` | Fixes the cause. Makes the failure loud and handled, adds the logging that would have shown the bug, adds a trace or metric if needed, and adds the regression test and failure-path tests. Says whether the hunt's instrumentation was removed or kept, and why. |
| `verify` | tester / `verify-acceptance` | Runs the reproduction in the target runtime and the full suite. Checks the logs again (error gone, no new noise, no secrets), the data (no corrupted records left) and the traces (the fixed path shows). Reads the diff against the root-cause document. |
| `review` | senior_developer / `code-review` | Reviews the fix against the root-cause document and the regression test. |

### Started from a coding run

When [Desktop Coding](Workflow-Desktop-Coding) asks for a root cause, the client can start this flow with `measured_failure` (engine 22): the stage, how many
tests failed, the failed checks, and hashes. Every brief then names the counts and the checks. The test names and the output stay on the computer. A start
without it works as before. A refusal never starts this flow.

### The bug report and the assumptions

What Tamma chose where nobody stated a preference is kept apart from what the person said (see [Desktop Requirements](Workflow-Desktop-Requirements#assumptions-and-answers-stay-apart)). `intake` and `fix` can report `assumptions`; the cell keeps the list, shows it in every brief and sends it on `complete`. `verify` and `review` compare the fix with the original report, which they read on the computer, and with existing behaviour. A run that `desktop-coding` started has the original request in every brief instead, because the cell has it already. Briefs say whether the person, the Orchestrator or an unknown author answered.

### Evidence on every receipt

The `intake`, `gather`, `instrument`, `reproduce`, `hypothesize`, `experiment`, `root_cause`, `fix` and `verify` receipts must carry a non-empty evidence document: the commands that ran and a summary of their output. A reproduction also needs a `test_report` document. A fix needs a `patch` document and a separate evidence document, its own checks must not be `failed`, and its tests must pass. Every experiment receipt reports `instrumentation_added`. The document stays on the computer; the cell keeps its hash. These stages must also report their checks as `debug.checks`, each with a status and the number of commands:

| Stage | Checks to report | Must run |
|---|---|---|
| `gather` | `logs`, `data`, `config`, `changes`, `traces` | `logs`, `changes` |
| `instrument` | `instrumentation`, `request_ids` | `instrumentation` |
| `reproduce` | `repro` | `repro` |
| `fix` | `error_handling`, `logging`, `tracing`, `regression_test`, `failure_path_tests` | all but `tracing` |
| `verify` | `repro`, `logs`, `data`, `traces` | `repro` (unless there is no reproduction), `logs` |

A status is `done`, `failed`, `unavailable` or `not_applicable`. A check that ran needs at least one command. A receipt that misses anything is sent back with the missing codes (for example `check:data` or `evidence_document`). After 3 tries in a row the run asks the person (reason `evidence_missing`, see [When the flow is stuck](#when-the-flow-is-stuck)). The count resets when the stage makes progress.

A reviewer's "no" (`review_approved: false`) and a verify receipt with failing tests or lint are answers, not failed steps: they reopen the investigation or send the fix back. Hypothesis ids are opaque (`h1`…`h99`), so no text rides in them.

### Loops and caps

- **Reproduce.** If the bug does not reproduce, the stage runs again with a different approach. After 2 tries (`MaxReproAttempts`) the user picks: **more_info** (try again), **no_repro** (go on without a reproduction) or **escalate**.
- **Hypothesize ⇄ experiment.** A confirmed hypothesis, with its evidence, goes to `root_cause`. If none is confirmed, a new round starts. After 4 rounds (`MaxRounds`) the user picks **more_info** (one more round) or **escalate**. A rejected root cause also starts a new round.
- **Fix ⇄ verify ⇄ review.** Verify sends the fix back when it masks the symptom (`catch_all`, `disabled_feature`, `skipped_test`, `weakened_test`, `symptom_suppressed`), does not change what the root-cause document names, fails the reproduction, the suite or lint, or a repro, log, data or trace check fails. Review can send it back too. The review reports its findings in `review_issues` with stable ids (a new finding gets an id not used before in the run; an earlier one keeps its id), all instances at once, and later rounds re-check the earlier ids. With ids there is no round limit while each review round makes progress (its findings gone, the tests green, a new patch; see [Desktop Coding](Workflow-Desktop-Coding#self-review-keep-going-while-it-improves)). A round without progress gets one fix with a different approach; no progress again, or more than `MaxReviewRounds` (10) rounds, goes to the Orchestrator (`settle_orchestrator`, reason `stuck` or `round_cap_reached`), as in every review loop: it rates the open findings and gives a direction (back to `fix`), re-plans (a new `hypothesize` round: the cause may be wrong), defers them as a known issue or tech debt (the client files the issue when it can, see [The file_issue directive](File-Issue-Directive); the run completes, `run.finished` reason `known_issue` or `tech_debt`), or asks the person. Its choice runs at `review.settle.*`, so the dial decides its authority; a critical or security finding only a person can accept. The rules are in [Desktop Coding](Workflow-Desktop-Coding#when-the-loop-is-stuck-the-orchestrator-decides-first). A progressing review round does not spend `MaxFixRounds`. A review that gives no finding ids cannot show progress, so it spends a fix round as before; past `MaxFixRounds` the Orchestrator settles it. A verify rejection means the cause may be wrong: the flow goes back to `hypothesize` for one more round, and if the fix is then sent back 3 more times it asks the person (reason `fix_masks_symptom` or `fix_rejected`).
- **Intake questions.** At most 2 rounds, same shape as [Desktop Requirements](Workflow-Desktop-Requirements): **answer**, **proceed** or **escalate**.

### When the flow is stuck

The flow does not end unfinished on its own. A step that fails 3 times in a row (`step_failed`), keeps missing its evidence (`evidence_missing`), is `blocked`, or a fix that keeps being sent back, ends in a question to the person: `await_human`, kind `escalation`, with the options `retry` and `abort`. What the person adds stays on the computer; the cell gets only the choice. `retry` starts the counts over and runs the stage again. Only `abort` (or **escalate** at one of the other questions, or cancel) ends the flow. There is no step cap, and a question waits until it is answered.

## Settle a capped review

When the root-cause review runs out of rounds and the reviewer still asks for changes, the stage settles it instead of stopping (the fix review uses the loop settle above). In every settle, a finding the reviewer rated critical, or an open security finding, goes to the person whatever the votes or the dial say (`decidedBy: risk_guard`). Each capped stage declares who settles (`settle: team | orchestrator`); a test fails when a capped stage has none. The rules are in `DesktopReviewSettle` (pure, like the other policies).

- **Team:** the Orchestrator, the author and each reviewer. Each votes `accept`, `revise` or `person` with a reason, an optional `red_flag` and `objections` (open issue ids). Seats on the same account and model are one voter. The cell keeps only an identity hash, never the names or the reasons.
- **Majority:** a strict majority of all voters decides, with at least 2 valid voters.
- **Red flag:** an open blocking or major issue in a protected category (anything but performance, maintainability, style, test and documentation, so `security`, `safety`, `correctness`, `other` and unknown are protected), a missing issue list, or a valid vote with `red_flag`. A red flag, a tie or too few valid votes goes to the Orchestrator alone (`settle_orchestrator`). Its invalid answer goes to the person.
- **Extra rounds:** at most 1 extra revision round from settle per review.
- **Dial:** the decision is an action with a level: `review.settle.revise` 30, `review.settle.accept_minor` 45, `review.settle.accept_major` 60, `review.settle.accept_protected` 90. The run waits on an `action_approval` with that action, and the Desktop's dial decides whether the person is asked. An approved accept is checked again; the stricter action governs and is recorded.
- **Event:** `DOCUMENT.REVIEW.SETTLED` with ids, counts, votes by slot, red-flag slots and `decidedBy`, and no free text. The run ledger gets `review.settled`.
- Review stages may report `review_issues` (`{id, severity, category}`) for this.

In `desktop-debug` the capped reviews are `root_cause_review` (when the rounds are used up) and the fix `review` (after 3 sends). Accepting the root cause goes on to the fix; accepting the fix completes the run with `fixed_with_follow_ups`. Verify rejections past the cap still escalate.

## Who may answer

| Question | The Orchestrator may pick | Only the person |
|---|---|---|
| The clarifying questions | `answer`, `proceed` | `escalate` |
| Not reproduced | `no_repro` | `more_info`, `escalate` |
| No root cause | nothing | `more_info`, `escalate` |
| A blocked step | `retry` once, which keeps every counter as it is | `abort`; `retry` when the same stage is blocked again and no step succeeded since |
| A step that keeps failing, comes back without evidence or gives the same result after an answer; a fix that is rejected or hides the symptom | nothing | `retry`, `abort` |
| A stuck fix review whose one extra round is not used up | `retry` with a direction | the rest |
| A stuck fix review after that round, a capped review, and filing an issue | nothing | everything |

This holds for a client that declares `marked_answers`. Any other automatic answer, or one that does not say who gave it, is refused with `400 approval_requires_user` and the question stays open. A deadline changes nothing: when it passes, the run halts with `wait_expired`, except that an unanswered filing question leaves the issue not filed.

## Settings

Set by the flow definition, within the bounds the cell enforces:

| Input | Default | Meaning |
|---|---|---|
| `MaxReproAttempts` | 2 | Tries before the user is asked (1–5). |
| `MaxRounds` | 4 | Hypothesis rounds before the user is asked (1–10). |
| `MaxFixRounds` | 3 | Times the fix may be sent back (1–10). |
| `MaxInstrumentRounds` | 2 | Instrumentation rounds for thin evidence (0–5). |
| `WaitTimeoutSeconds` | -1 (none) | How long a wait stays open (60–86400). By default a question waits until it is answered. |

## How it ends

| End | Directive | When |
|---|---|---|
| Complete | `complete` with a body | Review approved. The body carries the root-cause document (`document`), the fix (`fix`) and the regression test (`regression_test`, absent without a reproduction), each as kind, sha256 and size, and `assumptions` when the run has any. |
| Escalate | `escalate` (`needs_person`) | The user chose escalate. |
| Escalate | `escalate` (`fix_masks_symptom`, `fix_rejected`, `step_failed`, `evidence_missing`, `blocked`) | The user chose `abort` at the question for that reason. |
| Halt | `halt` (`wait_expired`) | The gateway closed a run whose client was away for the whole suspension window, or a wait with a set timeout ran out. |
| Halt | `halt` (`cancelled`) | The owning seat called `POST /workflows/cancel`. |

## Resume after a restart

Same as every Desktop root: `POST /internal/brain/v1/workflows/active` lists the run with its stage, a plain label (for example "Testing the causes" or "Could not reproduce: waiting for you"), what it waits for, the hypothesis round (`round`) and the bookmark token. See `docs/architecture/brain-cell-bridge.md`.

## How a run gets here

- **Requirements.** `assess` reports `requirements.cause_unknown`. When it is true, the `complete` body names `next_workflow_id = desktop-debug`; otherwise `desktop-issue-cycle`.
- **Triage.** `decision.draft` reports `triage.cause_unknown`. Triage never starts work; when the decision is a bug kind (`ui-bug`, `backend-bug`, `security-bug`, `investigation`) with an unknown cause, its `complete` body names `next_workflow_id = desktop-debug` for whoever starts work on the issue. Protocol v1 clients keep the unit `complete`.

The client starts `desktop-debug` itself with the same `run_context`.

## Known gaps

- Delivery (push, pull request, merge) is not part of this flow. The fix is committed on the computer; the client delivers it the same way it delivers a cycle.
- The cell checks that each check was reported and ran, not what the evidence says. The reviewer stages read the documents.
- The intake questions are kept by the cell (as in requirements) so a restarted Desktop can show them again. A question should not quote secrets from the report.
- The brief names the prompt cell (for example `devops/collect-telemetry`) in text. The step has no structured prompt reference yet, so Desktop has to resolve the cell itself.

---

_See also: [Desktop Requirements](Workflow-Desktop-Requirements) | [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) | [Workflows Index](Workflows)_
