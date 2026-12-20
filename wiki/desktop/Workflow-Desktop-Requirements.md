# Workflow: Desktop Requirements

| | |
|---|---|
| **Definition ID** | `desktop-requirements` |
| **Class** | `DesktopRequirementsWorkflow` |
| **Source** | `apps/tamma-elsa/flows/brain/definitions/desktop-requirements/` (one file per version; see [Brain flow files](Brain-Cell-Model#brain-flow-files)) |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopRequirementsPolicy.cs` |
| **Started by** | `POST /internal/brain/v1/workflows/start` with `workflow_id = desktop-requirements`, protocol v2 and a `run_context` (`apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellBridgeService.cs:198`). Desktop pool only: a SaaS cell answers `404`. |
| **Waits** | Durable bookmarks for step receipts, the questions and the approval. |

## Purpose

Gathers the requirements for any work request before planning starts: a chat message, an issue, or a request from a connector. The orchestrator asks the user about details it would otherwise guess, then writes a requirements document for the user to approve.

The cell holds the steps, the counters and the open questions. The user's computer runs every step and keeps the request, the answers and the document. The cell keeps the questions so a restarted Desktop app can show them again.

## Steps

`assess → (ask → answers → incorporate → assess)* → write → approve → complete`

| Stage | Prompt (product_owner) | What happens |
|---|---|---|
| `assess` | `score-ambiguity` | The computer reports `requirements.verdict`: `proceed`, `clarify` or `escalate`, and `requirements.cause_unknown` (a bug report whose cause is not known). |
| `ask` | `clarify-requirements` | The computer reports 1–5 plain questions, each with suggested answers. The cell then waits for the user. |
| `incorporate` | `incorporate-answers` | The computer folds the answers (or a requested change) into the requirement, and reports `new_questions`. Then `assess` runs again. |
| `write` | `define-acceptance-criteria` | The computer writes the requirements document: what is being built, acceptance criteria, out of scope, assumptions. It reports the document's hash. |
| `approve` | — | The cell waits for the user: **approve** or **change**. |

At `ask` the user picks one of:

- **answer**: go to `incorporate`. The answer text stays on the computer.
- **proceed**: skip the questions and write the document with the assumptions stated.
- **escalate**: hand the request to a person.

An `escalate` verdict from `assess` (a person must decide) never ends the request. It is handled like `clarify`: the flow asks the concrete open questions, or, when no round is left or there is nothing new to ask, writes the document on stated assumptions.

A step that fails 3 times in a row, or is `blocked`, asks the person: `await_human`, kind `escalation`, reason `step_failed` or `blocked`, options `retry` and `abort`. `retry` runs the stage again with the counts starting over. There is no step cap.

A follow-up round runs only when `incorporate` reported that the answers opened a real new question. A question asked before (same words, ignoring case and punctuation) is never asked again. After `MaxRounds` rounds (default 3) the flow writes the document on stated assumptions (`AfterClarify`, `DesktopRequirementsPolicy.cs:291`).

At `approve`, **change** goes back to `incorporate` and then `assess`.

## Settings (editable in Studio)

On the `Init Requirements` activity:

| Input | Default | Meaning |
|---|---|---|
| `MaxRounds` | 3 | Most question rounds (1–10). |
| `WaitTimeoutSeconds` | -1 (none) | How long a question or approval wait stays open (60–86400). By default a question waits until it is answered. |

## How it ends

| End | Directive | When |
|---|---|---|
| Complete | `complete` with a body | The user approved. The body carries the document's kind, sha256 and size, `assumed`, and `next_workflow_id`: `desktop-debug` when the latest `assess` reported `cause_unknown`, otherwise `desktop-issue-cycle`. The client starts that workflow with it. |
| Escalate | `escalate` (`needs_person`) | The user chose escalate at the questions, or `abort` at a "step keeps failing" question. |
| Halt | `halt` (`wait_expired`) | The gateway closed a run whose client was away for the whole suspension window, or a wait with a set timeout ran out. |
| Halt | `halt` (`cancelled`) | The owning seat called `POST /workflows/cancel`. |

The workflow does not start `desktop-issue-cycle` or [`desktop-debug`](Workflow-Desktop-Debug) itself. Fan-out children must finish before their parent does, which would keep this run open for the whole build. The client starts the next workflow with the same `run_context`.

## Resume after a restart

Every directive carries the run's `run_context` (device, thread, project, request, origin). When Desktop starts, or opens a thread, it calls `POST /internal/brain/v1/workflows/active`. The cell lists the seat's unfinished runs with the stage, a plain label, what the run waits for (the open questions and options, or the current step), the round and the bookmark token. Desktop answers with the normal `respond` or `next-step` call; the run never restarts. See `docs/architecture/brain-cell-bridge.md`.

## Known gaps

- The approve choice does not require `answered_by: user`. Desktop decides whether to auto-approve.
- Answers to the questions stay on the computer. If Desktop loses them before `incorporate` runs, the user has to answer again.

---

_See also: [Desktop Triage](Workflow-Desktop-Triage) | [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) | [Workflows Index](Workflows)_
