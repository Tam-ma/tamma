---
title: "Workflow: CI Health"
---

**Definition ID:** `ci-health`
**Class:** `CiHealthWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CiHealthWorkflow.cs`
**Detector:** `apps/tamma-elsa/src/Tamma.Api/Services/CiHealth/CiHealthService.cs`

## Purpose

CI Health notices when CI on a repository's default branch fails. It reruns the failed jobs once. If the rerun passes, it records a flake, and a job that flakes 3 times in 14 days gets a quarantine pull request. If the rerun fails too, main is red: Tamma holds its own merges into that repository, finds the cause, and either opens a revert pull request or files a ready issue.

Tamma never pushes to main. Every change is a pull request that a person merges.

## Who starts it

A finished GitHub `workflow_run` webhook from a **push to the default branch** goes to the API's ci-health detector. Pull request runs, runs on other branches and Tamma's own dispatched agent runs are ignored. So is a repository on which Tamma has not yet started an agent run (`AGENT_DISPATCH.RUN_TRIGGERED.SUCCESS`): there is no rerun, no issue and no model call. The detector does the rule-based steps itself (rerun, flake record, `main_red`) and starts this workflow only for the steps that need a model or an agent.

## Flow

```
workflow_run completed on the default branch
    |
    |-- failed, first attempt
    |      person already on it?  -> stand down (CI.HEALTH.STOOD_DOWN)
    |      else rerun the failed jobs once (CI.HEALTH.RERUN.REQUESTED)
    |      (rerun not possible -> treated as failed twice)
    |
    |-- passed after Tamma's rerun
    |      record one flake per job that failed (CI.HEALTH.FLAKE.RECORDED)
    |      3 flakes of a job in 14 days, never quarantined before
    |         -> ci-health workflow, mode=quarantine
    |
    |-- failed again after Tamma's rerun (once per failing commit)
    |      person already on it?  -> stand down
    |      else set main_red (CI.HEALTH.MAIN.BROKEN)
    |         -> ci-health workflow, mode=broken
    |
    '-- passed while main is red
           record recovery when the failing workflow passes at the branch tip
           close Tamma's ci-broken issues with a comment
```

### mode=broken

```
Diagnose (devops, llm-call)  -> {cause, culpritSha, summary}
    |
File tamma:ci-broken issue (one per failing commit)
    |
No diagnosis (it failed, was blocked, or cannot be read)? -> the issue waits for a person: no revert, no ready labels
    |
Culprit is one pull request Tamma merged?
    |-- yes -> branch -> agent reverts the commit -> this run's own new commit on the branch? -> open revert PR (a person merges it)
    |          any failure -> add tamma-auto + priority-critical to the issue
    '-- no  -> the issue already has tamma-auto + priority-critical (ready, top priority)
```

### mode=quarantine

```
File tamma:flaky issue (one per job)
    |
branch -> agent (tester, manage-regression) marks the flaky test skipped, linking the issue
    |
open quarantine PR, label tamma:quarantine (a person merges it)
    any failure -> the flaky issue stays; nothing else happens
```

## A person is already on it

Before a rerun or a diagnosis, ci-health stands down when:

- a newer commit is on the default branch (before the rerun only; its own run decides), or
- there is an open `tamma:ci-broken` issue that Tamma did not file, or
- someone other than Tamma reran the failed run.

## Each step happens once

| Step | Once per |
|------|----------|
| Rerun | failed run |
| Flake record | rerun |
| Diagnosis, ci-broken issue, revert PR | failing commit |
| Quarantine PR and flaky issue | job, ever. If a person restores the test, Tamma never quarantines it again |

Tamma never reopens an issue or pull request a person closed.

## The merge hold (`main_red`)

While main is red, Tamma's merge step (`PUT /api/v1/git/{owner}/{repo}/pull-requests/{n}/merge`) refuses with `MAIN_RED` for that repository only. People can still merge on the platform. A merge for one of Tamma's own `tamma:ci-broken` issues is the fix, so it is not held. A passing run at the current default-branch tip clears the failure for that CI workflow. The merge hold ends after every failing workflow has recovered.

## The ledger

The flake record, the `main_red` flag and the "done once" marks are the tenant's `CI.HEALTH.*` events. There is no separate table.

| Event | Meaning |
|-------|---------|
| `CI.HEALTH.RERUN.REQUESTED` | First failure; the failed jobs were rerun (keeps the job names and the end of their logs) |
| `CI.HEALTH.FLAKE.RECORDED` | The rerun passed; one per job |
| `CI.HEALTH.QUARANTINE.STARTED` | A job reached 3 flakes in 14 days |
| `CI.HEALTH.STOOD_DOWN` | A person is already on it |
| `CI.HEALTH.MAIN.BROKEN` | Failed twice; `main_red` is set |
| `CI.HEALTH.MAIN.RECOVERED` | A failed workflow passed at the branch tip |
| `CI.HEALTH.DIAGNOSED` | The devops diagnosis |
| `CI.HEALTH.ISSUE.FILED` | A `ci-broken` or `flaky` issue was filed |
| `CI.HEALTH.REVERT.PROPOSED` | A revert pull request was opened |
| `CI.HEALTH.TEST.QUARANTINED` | A quarantine pull request was opened |
| `CI.HEALTH.FAILED` | A step failed; the detail says which |

## Labels

| Label | On |
|-------|----|
| `tamma:ci-broken` | The broken-main issue and the revert PR |
| `tamma-auto`, `priority-critical` | A ci-broken issue with a diagnosis and no revert: ready work at top priority |
| `tamma:flaky` | The flaky issue |
| `tamma:quarantine` | The quarantine PR |

## Platform calls

Two calls on the generic CI surface (`IGitPlatformActionsClient`):

- `RerunFailedJobsAsync` — GitHub `POST /repos/{o}/{r}/actions/runs/{id}/rerun-failed-jobs`.
- `GetRunLogTailAsync` — the end of each failed job's log (GitHub `GET /repos/{o}/{r}/actions/jobs/{id}/logs`), tail only.

Other platforms answer `capability_unsupported` for now, and the webhook starter is GitHub only.

## Limits

- The diagnosis is an `llm-call` with the stored prompt `devops/diagnose-ci-failure`. The revert is an agent run with `developer/revert-change`, and the quarantine one with `tester/quarantine-test`.
- A diagnosis counts only when its reply says `status` `succeeded`.
- The revert and quarantine runs follow the commit rule of [`tdd-cycle`](Workflow-TDD-Cycle): the branch head is read before and after the run, and the run's own result must name the new head. Without a result, or when someone else moved the branch, no pull request is opened.
- A held merge fails the cycle's merge step with `MAIN_RED` rather than waiting.
- If the ci-health workflow cannot be started, `main_red` stays set and `CI.HEALTH.FAILED` is recorded; a person files the issue.
- Each repo's ledger is read by `Tags.correlationId = ci-health:<owner/repo>`.
