---
title: "Workflow: Tech-Debt Triage"
---

**Definition IDs:** `tech-debt-triage` (the sweep), `tech-debt-item-triage` (one issue)
**Classes:** `TechDebtTriageWorkflow`, `TechDebtItemTriageWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TechDebtTriageWorkflow.cs`, `TechDebtItemTriageWorkflow.cs`

## Purpose

When a review defers a finding as tech debt or a known issue, the client files a tracker issue labelled `tech-debt` or `known-issue`, with a `tamma:p0`–`tamma:p3` priority. The tech-debt sweep triages those issues on a schedule, so the debt gets a reviewed priority and the backlog and sprint planning can use it.

## What it triages

The open issues of one repository labelled `tech-debt` or `known-issue`. These issues belong to this sweep only: [Issue Triage](Workflow-Issue-Triage) leaves them alone, so the two sweeps never triage one issue twice.

It skips an issue that is already handled:

- it has a `tamma:` kind label and a `tamma:` automation label;
- it is labelled `tamma:needs-human`, `tamma:triaging` or `tamma:error`.

Issues run highest filed priority first (`tamma:p0` first, no priority last), then oldest first. By default one run starts every open issue. `maxItems` can set a lower limit; 100 is the most one run starts, as a guard against a runaway sweep. Any issues over the limit are counted as `leftForNextRun` on the completed event. They are picked up only by a later run, so with no schedule a person has to start the sweep again.

The issue list is read 100 at a time, up to 10 pages per label. If the last page read is full, there may be issues the run did not see. The run then reports `truncated: true`.

## Per issue

1. **Mark.** The sweep adds `tamma:triaging`, so no other run picks the issue up while it is being triaged. If the mark can't be written, the issue is not started (`TECH_DEBT.SWEEP.ITEM_FAILED`) and the sweep moves on.
2. **Start the triage run** (`tech-debt-item-triage`). The sweep does not wait for it, so an issue waiting for a person does not hold up the others.
3. **Triage.** The architect drafts a typed triage decision (`architect / triage-tech-debt`): kind, priority, complexity, automation and reasoning. It goes through the [Document Lifecycle](Workflow-Document-Lifecycle): checked, reviewed by the triage panel (majority of 2), then the accept gate. The gate waits at most 24 hours; if nobody answers, the decision is not accepted. The lifecycle key is the repository and issue number (`techdebt:owner/name#N`), so a run that crashed after a decision was accepted reuses that decision.
4. **Labels.** The triage run writes them through [Update Issue Status](Workflow-Update-Issue-Status), with a short comment, and always removes `tamma:triaging`:

| How the run ended | Labels added | Labels removed |
|-------------------|--------------|----------------|
| Accepted | `tamma:<kind>`, `tamma:<priority>`, `tamma:<automation>` | `tamma:triaging`, and a different `tamma:pN` the issue was filed with |
| Accepted, but no readable kind | The above, plus `tamma:needs-human` | Same |
| Not accepted: rejected, or escalated to a person (no answer in time, review undecidable, too ambiguous, out of revision rounds) | `tamma:needs-human` | `tamma:triaging` |
| The run failed: no result, drafts never valid, or delivery failed | `tamma:error` (as Issue Triage does) | `tamma:triaging` |

After any of these, no later sweep picks the issue up. To retry an issue marked `tamma:error`, remove that label.

## Failures

- **One issue fails** (not marked, not accepted, the run failed, or the labels could not be written): `TECH_DEBT.SWEEP.ITEM_FAILED`. Other issues are not affected.
- **No repository or no tenant was given, or the issue list cannot be read:** `TECH_DEBT.SWEEP.FAILED`, nothing is started, and the outcome is `failed`. A failed read never counts as "no debt".

## Starting it

- **On a schedule:** add a tenant schedule (`/api/admin/scheduled-triggers`) with definition id `tech-debt-triage`, a cron expression (weekly is enough), and input JSON `{"repository":"owner/name"}`, optionally with `"maxItems"`. Use one schedule per repository. The scheduler sets `tenantId`.
- **Now:** a person can start `tech-debt-triage` from the Tamma UI with the same inputs.

A model can't start either workflow from chat or through the orchestrator.

## Outputs

The sweep: `outcome` (`completed` or `failed`), `started`, `failed`, `leftForNextRun`, `truncated`, `failureReason`.

The triage run: `accepted`, `status`, `outcome`, `documentId`, `documentJson`, `failureDetail`, `labelsWritten`.

## Events

| Event | Written by | When | Data |
|-------|------------|------|------|
| `TECH_DEBT.SWEEP.STARTED` | sweep | The run starts | `maxItems` |
| `TECH_DEBT.SWEEP.ITEM` | triage run | An issue was triaged and labelled | `documentId`, `labels`, `reused` |
| `TECH_DEBT.SWEEP.ITEM_FAILED` | sweep or triage run | An issue was not marked, not accepted, its run failed, or its labels were not written | `reason`; from the triage run also `documentId`, `labels`, `labelsWritten` |
| `TECH_DEBT.SWEEP.COMPLETED` | sweep | Every selected issue was started or failed | `selected`, `started`, `failed`, `alreadyHandled`, `leftForNextRun`, `truncated`, `maxItems` |
| `TECH_DEBT.SWEEP.FAILED` | sweep | Bad input or the read failed | `reason` |

Tags carry `repository` and `tenantId`. Item events also carry `issueNumber`. The lifecycle writes its own `DOCUMENT.*` events. The deferral events from `file_issue` (`TECH_DEBT.DEFER.*`) are separate.

## Not included yet

- **A ranked risk report** over the open debt (`architect / assess-technical-risk`, a `Findings` document). It comes next, in its own change.
- **Build and deploy signals** from the event stream as extra input to triage.
- **Task View routing** of high-risk items to an architect. The Task View does not exist yet. The accepted decisions are in the document store, where backlog prioritization reads them.

---

_See also: [Issue Triage](Workflow-Issue-Triage) · [Backlog Prioritization](Workflow-Backlog-Prioritization) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
