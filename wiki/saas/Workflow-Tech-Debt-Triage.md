---
title: "Workflow: Tech-Debt Triage"
---

**Definition IDs:** `tech-debt-triage` (the sweep), `tech-debt-item-triage` (one issue)
**Classes:** `TechDebtTriageWorkflow`, `TechDebtItemTriageWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TechDebtTriageWorkflow.cs`, `TechDebtItemTriageWorkflow.cs`

## Purpose

When a review defers a finding as tech debt or a known issue, the client files a tracker issue labelled `tech-debt` or `known-issue`, with a `tamma:p0`–`tamma:p3` priority. The tech-debt sweep triages those issues on a schedule, so the debt gets a reviewed priority and the backlog and sprint planning can use it.

## What it triages

The open issues of one repository labelled `tech-debt` or `known-issue`. It skips an issue that triage has already handled. These are the same rules [Issue Triage](Workflow-Issue-Triage) uses, so the two sweeps never triage one issue twice, whichever runs first:

- it has a `tamma:` kind label and a `tamma:` automation label;
- it is labelled `tamma:needs-human`, `tamma:triaging` or `tamma:error`.

Issues run highest filed priority first (`tamma:p0` first, no priority last), then oldest first. One run triages at most `maxItems` issues (default 20, at most 100). The rest wait for the next run, and the count is recorded.

## Per issue

1. **Triage** (`tech-debt-item-triage`). The architect drafts a typed triage decision (`architect / triage-tech-debt`): kind, priority, complexity, automation and reasoning. It goes through the [Document Lifecycle](Workflow-Document-Lifecycle): checked, reviewed by the triage panel (majority of 2), then the accept gate. The lifecycle key is the repository and issue number (`techdebt:owner/name#N`), so a run that crashed after a decision was accepted reuses that decision.
2. **Labels**, written through [Update Issue Status](Workflow-Update-Issue-Status) with a short comment:

| Decision | Labels added | Labels removed |
|----------|--------------|----------------|
| Accepted | `tamma:<kind>`, `tamma:<priority>`, `tamma:<automation>` | A different `tamma:pN` the issue was filed with |
| Accepted, but no readable kind | The above, plus `tamma:needs-human` | Same |
| Not accepted | `tamma:needs-human` | None |

Either way the issue counts as handled afterwards, so no later sweep picks it up again.

## Failures

- **One issue fails** (not accepted, or the labels could not be written): `TECH_DEBT.SWEEP.ITEM_FAILED`, and the sweep moves on to the next issue.
- **The issue list cannot be read**, or no repository was given: `TECH_DEBT.SWEEP.FAILED`, nothing is triaged, and the outcome is `failed`. A failed read never counts as "no debt".

## Starting it

- **On a schedule:** add a tenant schedule (`/api/admin/scheduled-triggers`) with definition id `tech-debt-triage`, a cron expression (weekly is enough), and input JSON `{"repository":"owner/name"}`, optionally with `"maxItems"`. Use one schedule per repository.
- **Now:** a person can start `tech-debt-triage` from the Tamma UI with the same inputs.

A model can't start it from chat or through the orchestrator.

## Outputs

`outcome` (`completed` or `failed`), `triaged`, `failed`, `leftForNextRun`, `failureReason`.

## Events

| Event | When | Data |
|-------|------|------|
| `TECH_DEBT.SWEEP.STARTED` | The run starts | `maxItems` |
| `TECH_DEBT.SWEEP.ITEM` | An issue was triaged and labelled | `documentId`, `labels`, `reused` |
| `TECH_DEBT.SWEEP.ITEM_FAILED` | An issue was not triaged or not labelled | `reason`, `documentId` |
| `TECH_DEBT.SWEEP.COMPLETED` | The run ends | `selected`, `triaged`, `failed`, `alreadyHandled`, `leftForNextRun`, `maxItems` |
| `TECH_DEBT.SWEEP.FAILED` | Bad input or the read failed | `reason` |

Tags carry `repository` and `tenantId`. Item events also carry `issueNumber`. The lifecycle writes its own `DOCUMENT.*` events. The deferral events from `file_issue` (`TECH_DEBT.DEFER.*`) are separate.

## Not included yet

- **A ranked risk report** over the open debt (`architect / assess-technical-risk`, a `Findings` document). It comes next, in its own change.
- **Build and deploy signals** from the event stream as extra input to triage.
- **Task View routing** of high-risk items to an architect. The Task View does not exist yet. The accepted decisions are in the document store, where backlog prioritization reads them.

---

_See also: [Issue Triage](Workflow-Issue-Triage) · [Backlog Prioritization](Workflow-Backlog-Prioritization) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
