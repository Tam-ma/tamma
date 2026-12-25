# Workflow: Desktop Requirements

| | |
|---|---|
| **Definition ID** | `desktop-requirements` |
| **Definition** | The signed flow store, one file per version (see [Brain flow files](Brain-Cell-Model#brain-flow-files)) |
| **Rules** | `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopRequirementsPolicy.cs` |
| **Started by** | `POST /internal/brain/v1/workflows/start` with `workflow_id = desktop-requirements`, protocol v2 and a `run_context` (`apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/BrainCellBridgeService.cs:198`). Desktop pool only: a SaaS cell answers `404`. |
| **Waits** | Durable bookmarks for step receipts, the questions and the approval. |

## Purpose

Gathers the requirements for any work request before planning starts: a chat message, an issue, or a request from a connector. The orchestrator asks the user about details it would otherwise guess, then writes a requirements document for the user to approve.

The cell holds the steps, the counters and the open questions. The user's computer runs every step and keeps the request, the answers and the document. The cell keeps the questions so a restarted Desktop app can show them again.

## Steps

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

## Assumptions and answers stay apart

When the person has no preference ("no preference", "use your judgment", a skipped question), what Tamma chooses is an assumption, never the person's answer. Existing behaviour the request does not ask to change stays as it is.

- A step reports its choices in `assumptions`, at the top level of the receipt, beside `requirements`. `assess`, `ask` and `incorporate` can only add to the list. `write` reports the full list, so one that an answer or a requested change settled goes away there; an empty list drops them all. A step that reports no list, or one nobody can read, keeps the last one.
- Each entry is `{description, about, chose, keeps_existing, why}`, with `ask_id` (the question's id) and `changes` when they apply. `description` is one plain sentence saying what was chosen; the cell always sends it. The cell never refuses a step because of the list: unknown keys are ignored, and an entry that does not say it keeps existing behaviour counts as one that may change it. Secrets and personal data are redacted before the text is stored. At most 16 are kept.
- The approval carries the list in its own `assumptions` field, beside `question` and `questions` and never inside a question object. The question text names the ones that may change existing behaviour.
- `complete` carries the list too. The client sends it on in `issue.assumptions` when it starts the next workflow, and every review and verification there gets it.
- Each acceptance criterion in the document has a `source`: `request`, `answer`, `existing` or `assumption`.
- The cell keeps who gave each answer and who asked for each change (the person, or the Orchestrator answering with `answered_by: auto`), and every later brief names them. What the Orchestrator said is Tamma's own choice. When the client did not say who answered, the author is unknown: it is never taken for the person, or for an approval of an assumption. The text stays on the computer.
- No question asks what the request or the repository already answers.

The assumptions are the only text of the work the cell keeps here besides the questions. They are in no log and no event. The rules are in `DesktopAssumptions.cs`.

## Who may answer

| Question | The Orchestrator may pick | Only the person |
|---|---|---|
| The clarifying questions | `answer` | `proceed`, `escalate` |
| The approval | `change`, until as many changes were asked for as the flow has question rounds; `approve` when no assumption may change existing behaviour | `change` and `approve` otherwise |
| A step that keeps failing or is blocked | nothing | `retry`, `abort` |

This holds for a client that declares `marked_answers`: the options the Orchestrator may pick are marked `orchestrator: true`. Any other automatic answer, or an answer that does not say who gave it, is refused with `400 approval_requires_user` and the question stays open. An assumption that does not say it keeps existing behaviour counts as one that may change it. A deadline changes nothing: when it passes, the run halts with `wait_expired`.

When the Orchestrator hands a question that is still open to the person, it is the person's at once: no automatic answer is taken there any more, from any client.

## Settings

Set by the flow definition, within the bounds the cell enforces:

| Input | Default | Meaning |
|---|---|---|
| `MaxRounds` | 3 | Most question rounds (1–10). |
| `WaitTimeoutSeconds` | -1 (none) | How long a question or approval wait stays open (60–86400). By default a question waits until it is answered. |

## How it ends

| End | Directive | When |
|---|---|---|
| Complete | `complete` with a body | The user approved. The body carries the document's kind, sha256 and size, `assumed`, `assumptions` when there are any, and `next_workflow_id`: `desktop-debug` when the latest `assess` reported `cause_unknown`, otherwise `desktop-issue-cycle`. The client starts that workflow with it. |
| Escalate | `escalate` (`needs_person`) | The user chose escalate at the questions, or `abort` at a "step keeps failing" question. |
| Halt | `halt` (`wait_expired`) | The gateway closed a run whose client was away for the whole suspension window, or a wait with a set timeout ran out. |
| Halt | `halt` (`cancelled`) | The owning seat called `POST /workflows/cancel`. |

The workflow does not start `desktop-issue-cycle` or [`desktop-debug`](Workflow-Desktop-Debug) itself. Fan-out children must finish before their parent does, which would keep this run open for the whole build. The client starts the next workflow with the same `run_context`.

## Resume after a restart

Every directive carries the run's `run_context` (device, thread, project, request, origin). When Desktop starts, or opens a thread, it calls `POST /internal/brain/v1/workflows/active`. The cell lists the seat's unfinished runs with the stage, a plain label, what the run waits for (the open questions and options, or the current step), the round and the bookmark token. Desktop answers with the normal `respond` or `next-step` call; the run never restarts. See `docs/architecture/brain-cell-bridge.md`.

## Known gaps

- A client that does not declare `marked_answers` may still approve automatically.
- Answers to the questions stay on the computer. If Desktop loses them before `incorporate` runs, the user has to answer again.

---

_See also: [Desktop Triage](Workflow-Desktop-Triage) | [Desktop Issue Cycle](Workflow-Desktop-Issue-Cycle) | [Workflows Index](Workflows)_
