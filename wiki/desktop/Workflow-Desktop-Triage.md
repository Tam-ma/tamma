# Workflow: Desktop Triage

**Definition ID:** `desktop-triage`
**Rules:** `apps/tamma-elsa/src/Tamma.ElsaServer/BrainCell/DesktopTriagePolicy.cs`
**Definition:** the signed flow store, one file per version (see [Brain flow files](Brain-Cell-Model#brain-flow-files))

## Purpose

The Desktop version of [Triage Item Cycle](/saas/workflows/triage-item-cycle). It runs in the tamma-brain cell. The cell holds the steps, counters and the fixed label values. The user's computer runs every step and keeps the issue text, questions, answers and documents. Step briefs never contain issue text; the one exception is what Tamma assumed.

## Steps

| Stage | What the computer does |
|---|---|
| `triage.mark` | Add `tamma:triaging`. |
| `triage.context` | Gather context, write findings. |
| `ambiguity.score` | Report `clarity`: `clear` or `ambiguous`. |
| `ambiguity.ask` | Show 1–5 questions. The cell then waits for the user **with no deadline**. |
| `ambiguity.fold` | Fold the answers into a clarified requirement. |
| `decision.ac` | Write acceptance criteria when the issue has none. |
| `decision.draft` | Report `kind`, `priority` (`p0`–`p3`), `automation` (`auto`, `assist`, `needs-human`), `split`, and `cause_unknown` (a bug whose cause is not known). |
| `decision.review.<role>` | Developer, tester, security and devops vote separately. Three votes approve the decision. Up to two revision rounds, then `tamma:needs-human`. |
| `split.decompose` | Break into 2–8 children; report `child_count`. Outside that range keeps the issue whole. |
| `split.create` | Create children with the parent's labels, parent and blocked-by links, and a scoped context scan each. |
| `labels.write` | Add the listed `tamma:` labels and post a short result. |
| `triage.unmark` | Remove `tamma:triaging`. |

The user's answer to the questions is one of: **answer** (fold the answers in), **skip** (carry on as written; noted in the result comment) or **needs-human** (label `tamma:needs-human`). Clients on protocol v1 cannot be asked, so they carry on as written.

The triage fields come back on the step receipt under `triage` (`clarity`, `kind`, `priority`, `automation`, `split`, `child_count`, `cause_unknown`).

Triage never starts work. When the decision is a bug kind (`ui-bug`, `backend-bug`, `security-bug`, `investigation`) and says `cause_unknown`, a v2 `complete` directive carries a body with `next_workflow_id = desktop-debug`, so whoever starts work on the issue uses [Desktop Debug](Workflow-Desktop-Debug). Otherwise `complete` has no body, unless the run assumed something.

What Tamma chose where nobody stated a preference is kept apart from what the person said (see [Desktop Requirements](Workflow-Desktop-Requirements#assumptions-and-answers-stay-apart)). The fold, criteria and draft steps can report `assumptions`; the cell keeps the list, shows it in every brief and sends it on `complete` (v2 and later). The decision and split reviews compare with the original issue, which they read on the computer, and with existing behaviour. The fold step is told whether the person, the Orchestrator or an unknown author gave the answers.

## Who may answer

With a client that declares `marked_answers`, only the person answers triage's questions. An automatic answer, or one that does not say who gave it, is refused with `400 approval_requires_user` and the question stays open.

## Failures

A step that fails 3 times asks the person (v2): `await_human`, kind `escalation`, reason `step_failed`, options `retry` (run the step again, counts start over) and `abort`. `abort`, or a v1 client that cannot be asked, ends at `labels.write` with `tamma:error`. The cleanup steps ask the same way: `abort` at `labels.write` goes on to remove the marker and escalates with `labels_not_written`; `abort` at the marker removal escalates with `marker_not_removed`. v2 triage has no step cap; v1 keeps the 30-step cap. If writing labels fails, the run still requests marker removal before it escalates. Expired runs also request marker removal when the client returns. An issue that already has a `tamma:` kind and automation label (a split child) ends at once with `already_triaged`.

---

_See also: [Triage Item Cycle](/saas/workflows/triage-item-cycle) | [Workflows Index](Workflows)_
