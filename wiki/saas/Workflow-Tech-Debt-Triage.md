---
title: "Workflow: Tech-Debt Triage"
---

**Definition IDs:** `tech-debt-triage` (the sweep), `tech-debt-item-triage` (one issue)
**Classes:** `TechDebtTriageWorkflow`, `TechDebtItemTriageWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/TechDebtTriageWorkflow.cs`, `TechDebtItemTriageWorkflow.cs`

## Purpose

When a review defers a finding as tech debt or a known issue, the client files a tracker issue labelled `tech-debt` or `known-issue`, with a `tamma:p0`–`tamma:p3` priority. The tech-debt sweep triages those issues on a schedule, so the debt gets a reviewed priority and the backlog and sprint planning can use it.

## What it triages

The open issues of one repository labelled `tech-debt` or `known-issue`. When the repository has an enabled `tech-debt-triage` schedule, these issues belong to this sweep only: [Issue Triage](Workflow-Issue-Triage) leaves them alone, so the two never triage one issue twice. Without a schedule, Issue Triage triages them as usual, so they are never left untriaged.

It skips an issue that is already handled:

- it has a `tamma:` kind label and a `tamma:` automation label;
- it is labelled `tamma:needs-human` or `tamma:error`;
- it is labelled `tamma:triaging` and a triage run (this one's or Issue Triage's) is working on it now.

An issue labelled `tamma:triaging` with no run working on it was left behind by a run that stopped. The sweep triages it again and counts it as `staleMarks`. Each run that adds `tamma:triaging` records its issue. The sweep records it on the triage run before that run starts, so a run that has not run yet still holds its issue. The sweep checks only the runs for its own marked issues. A run counts as working on its issue while it is mid-step and was saved in the last 30 minutes, or while it waits or has not started yet and was saved in the last 26 hours: the 24-hour decision window plus 2 hours, so a run whose gate is still open never lets go. A waiting run also counts for as long as a run it started (its document draft and review, for example) is still working, checked the same way and down the chain (as deep as the chain goes; 32 links is only a runaway guard). The chain is read one level at a time for all waiting runs together. That matters because a run is not saved again while it waits on its child, and the review can take more than a day before the decision gate even opens. Once neither it nor any child counts, it stops counting: a run left mid-step by a crash, a run whose child was lost in a restart, and a run that was created but never handed out all let go of their issue. `TechDebt:MaxWaitHours` can raise the 26 hours but cannot lower them: any value below the decision window plus 2 hours (26 hours) is raised to it. That floor also applies to a run that was never handed out and to a run whose child was lost, so such a run holds its issue for 26 hours before a sweep takes it again. Repositories are compared strictly: `acme/app`, `https://github.com/Acme/App.git` and `git@github.com:acme/app` are the same repository, but the same name on another host (`http://gitea:3000/acme/app`, `https://git/acme/app` against the bare `git/acme/app`, or `www.git.example` against `git.example`) or in another nested group (`a/x/app` and `b/x/app`) is a different one, with its own sweep and holds. Hostnames compare in lower case as given, and a port that is the scheme's own (443, 80, 22, 9418 for `git://`) is ignored, so `https://github.com:8443/acme/app` is not `acme/app`. An IPv6 remote reads the same in both forms (`git@[2001:db8::1]:acme/app` is `ssh://git@[2001:db8::1]:22/acme/app`). An `@` in the path is part of the name, so `team@east/app` and `team@east/tools` are two repositories and `acme/app@v2` is not `acme/app`. An scp-like remote needs no user: `host:acme/app` is `ssh://host/acme/app`, while all digits after the colon are a port (`host:3000/acme/app`). A run started before this rule carries an older name and is not found by its sweep; there are no real users yet, so no migration was written. Rollback targets compare repositories the same strict way; CI triggers only shorten a reference to `owner/repo` to build the request path. If handing a new run out fails, the error is logged and the run is deleted at once. If the running ones can't be read, the sweep leaves every marked issue alone.

Only one sweep of a tenant's repository runs at a time (the same time limits apply, so a sweep lost in a restart stops blocking after 26 hours). A second sweep of the same repository, for example a manual start during a scheduled one, ends at once with the outcome `already-running` and writes `TECH_DEBT.SWEEP.FAILED` with that outcome. It reads and starts nothing.

Issues run highest filed priority first (`tamma:p0` first, no priority last), then oldest first. By default one run starts every open issue. `maxItems` can set a lower limit; 100 is the most one run starts, as a guard against a runaway sweep. Any issues over the limit are counted as `leftForNextRun` on the completed event. They are picked up only by a later run, so with no schedule a person has to start the sweep again.

The issue list is read 100 at a time, up to 10 pages per label. The read stops at the first empty page. A page can hold fewer than 100 issues and still not be the last, because pull requests are dropped from it. If the 10th page still had issues, there may be issues the run did not see, and the run reports `truncated: true`.

## Per issue

1. **Mark.** The sweep adds `tamma:triaging`, so no other run picks the issue up while it is being triaged. If the mark can't be written, the issue is not started (`TECH_DEBT.SWEEP.ITEM_FAILED`) and the sweep moves on.
2. **Start the triage run** (`tech-debt-item-triage`) and write `TECH_DEBT.SWEEP.ITEM_STARTED`. The sweep does not wait for it, so an issue waiting for a person does not hold up the others. If the run can't be started, the sweep removes `tamma:triaging` again, writes `TECH_DEBT.SWEEP.ITEM_FAILED` (outcome `start-failed`) and moves on; the next sweep tries the issue again.
3. **Triage.** The architect drafts a typed triage decision (`architect / triage-tech-debt`): kind, priority, complexity, automation and reasoning. It goes through the [Document Lifecycle](Workflow-Document-Lifecycle): checked, reviewed by the triage panel (majority of 2), then the accept gate. The gate waits at most 24 hours; if nobody answers, the decision is not accepted. The lifecycle key is the repository and issue number (`techdebt:owner/name#N`), so a run that crashed after a decision was accepted reuses that decision.
4. **Labels.** The triage run writes them through [Update Issue Status](Workflow-Update-Issue-Status), with a short comment, and always removes `tamma:triaging`:

| How the run ended | Labels added | Labels removed |
|-------------------|--------------|----------------|
| Accepted | `tamma:<kind>`, `tamma:<priority>`, `tamma:<automation>` | `tamma:triaging`, and a different `tamma:pN` the issue was filed with |
| Accepted, but no readable kind | The above, plus `tamma:needs-human` | Same |
| Not accepted: rejected, or escalated to a person (no answer in time, review undecidable, too ambiguous, out of revision rounds) | `tamma:needs-human` | `tamma:triaging` |
| The run failed: no result, drafts never valid, or delivery failed | `tamma:error` (as Issue Triage does) | `tamma:triaging` |

If the triage run stops with an error or is cancelled, it never reaches its own label write. Tamma then adds `tamma:error`, removes `tamma:triaging` and writes `TECH_DEBT.SWEEP.ITEM_FAILED` (outcome `faulted` or `cancelled`) for it. This works even after the run has waited and resumed: the issue, repository and tenant are read from what the run saved, not from its start inputs, which are gone by then. If the run's labels were already written before it stopped, they stay, no `tamma:error` is added, and the event says `labelsAlreadyWritten: true`.

After any of these, no later sweep picks the issue up. To retry an issue marked `tamma:error`, remove that label.

## Failures

- **One issue fails** (not marked, not started, skipped, the run failed or stopped, or the labels could not be written): `TECH_DEBT.SWEEP.ITEM_FAILED`, with an `outcome` saying which. Other issues are not affected.
- **A person decides** (the decision was not accepted): `TECH_DEBT.SWEEP.ITEM_NEEDS_HUMAN`. This is not a failure.
- **The sweep itself stops with an error or is cancelled:** `TECH_DEBT.SWEEP.FAILED`, written by Tamma when the run ends.
- **No repository or no tenant was given, or the issue list cannot be read:** `TECH_DEBT.SWEEP.FAILED`, nothing is started, and the outcome is `failed`. A failed read never counts as "no debt".

## Starting it

Without a schedule the sweep never runs on its own, and Issue Triage keeps triaging debt issues. Adding a schedule hands them to this sweep.

- **On a schedule:** add a tenant schedule (`/api/admin/scheduled-triggers`) with definition id `tech-debt-triage`, a cron expression (weekly is enough), and input JSON `{"repository":"owner/name"}`, optionally with `"maxItems"`. Use one schedule per repository. The scheduler sets `tenantId`.
- **Now:** a person can start `tech-debt-triage` from the Tamma UI with the same inputs.

A model can't start either workflow from chat or through the orchestrator.

## Outputs

The sweep: `outcome` (`completed`, `failed` or `already-running`), `started`, `failed`, `leftForNextRun`, `truncated`, `staleMarks`, `failureReason`.

The triage run: `accepted`, `status`, `outcome`, `documentId`, `documentJson`, `failureDetail`, `labelsWritten`.

## Events

| Event | Written by | When | Data |
|-------|------------|------|------|
| `TECH_DEBT.SWEEP.STARTED` | sweep | The run starts | `maxItems` |
| `TECH_DEBT.SWEEP.ITEM_STARTED` | sweep | An issue's triage run started | `outcome` (`started`), `instanceId` |
| `TECH_DEBT.SWEEP.ITEM` | triage run | An issue was triaged and labelled | `outcome`, `documentId`, `labels`, `reused` |
| `TECH_DEBT.SWEEP.ITEM_NEEDS_HUMAN` | triage run | The decision was not accepted; a person decides | `outcome`, `reason`, `documentId`, `labels` |
| `TECH_DEBT.SWEEP.ITEM_FAILED` | sweep, triage run, or Tamma when a triage run stops | An issue was not marked or started, was skipped, its run failed or stopped, or its labels were not written | `outcome` (`mark-failed`, `start-failed`, `skipped`, `run-failed`, `labels-failed`, or `faulted`/`cancelled` when the run stopped), `reason`; from the sweep also `markRemoved`; from the triage run also `documentId`, `labels`, `labelsWritten`; from Tamma when the run stops also `labelsRequested`, `labelsAlreadyWritten` |
| `TECH_DEBT.SWEEP.COMPLETED` | sweep | Every selected issue was started or failed | `selected`, `started`, `failed`, `alreadyHandled`, `staleMarks`, `leftForNextRun`, `truncated`, `maxItems` |
| `TECH_DEBT.SWEEP.FAILED` | sweep, or Tamma when the sweep stops | Bad input, the read failed, another sweep of the repository is running, or the sweep stopped with an error or was cancelled | `reason`, `outcome` (`failed`, `already-running`, `faulted`, `cancelled`) |

Tags carry `repository` and `tenantId`. Item events also carry `issueNumber`. The lifecycle writes its own `DOCUMENT.*` events. The deferral events from `file_issue` (`TECH_DEBT.DEFER.*`) are separate.

## Not included yet

- **A ranked risk report** over the open debt (`architect / assess-technical-risk`, a `Findings` document). It comes next, in its own change.
- **Build and deploy signals** from the event stream as extra input to triage.
- **Task View routing** of high-risk items to an architect. The Task View does not exist yet. The accepted decisions are in the document store, where backlog prioritization reads them.

---

_See also: [Issue Triage](Workflow-Issue-Triage) · [Backlog Prioritization](Workflow-Backlog-Prioritization) · [Document Lifecycle](Workflow-Document-Lifecycle) · [Workflows](Workflows)_
