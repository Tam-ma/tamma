# Workflow: Desktop Triage

**Definition ID:** `desktop-triage`
**Class:** `DesktopTriageWorkflow` (rules in `DesktopTriagePolicy`)
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DesktopTriageWorkflow.cs`

## Purpose

The Desktop version of [Triage Item Cycle](Workflow-Triage-Item-Cycle). It runs in the tamma-brain cell. The cell holds the steps, counters and the fixed label values. The user's computer runs every step and keeps the issue text, questions, answers and documents. Step briefs never contain issue text.

## Steps

| Stage | What the computer does |
|---|---|
| `triage.mark` | Add `tamma:triaging`. |
| `triage.context` | Gather context, write findings. |
| `ambiguity.score` | Report `clarity`: `clear` or `ambiguous`. |
| `ambiguity.ask` | Show 1–5 questions. The cell then waits for the user **with no deadline**. |
| `ambiguity.fold` | Fold the answers into a clarified requirement. |
| `decision.ac` | Write acceptance criteria when the issue has none. |
| `decision.draft` | Report `kind`, `priority` (`p0`–`p3`), `automation` (`auto`, `assist`, `needs-human`), `split`. |
| `decision.review` | Panel review (developer, tester, security, devops). Up to 2 revise rounds, then `tamma:needs-human`. |
| `split.decompose` | Break into 2–8 children; report `child_count`. Outside that range keeps the issue whole. |
| `split.create` | Create children with the parent's labels, parent and blocked-by links, and a scoped context scan each. |
| `labels.write` | Add exactly the `tamma:` labels the cell lists, remove `tamma:triaging`, post a short result. |

The user's answer to the questions is one of: **answer** (fold the answers in), **skip** (carry on as written; noted in the result comment) or **needs-human** (label `tamma:needs-human`). Clients on protocol v1 cannot be asked, so they carry on as written.

The triage fields come back on the step receipt under `triage` (`clarity`, `kind`, `priority`, `automation`, `split`, `child_count`).

## Failures

A step that fails 3 times ends at `labels.write` with `tamma:error`. If `labels.write` itself fails, the run escalates. An issue that already has a `tamma:` kind and automation label (a split child) ends at once with `already_triaged`.

---

_See also: [Triage Item Cycle](Workflow-Triage-Item-Cycle) | [Workflows Index](Workflows)_
