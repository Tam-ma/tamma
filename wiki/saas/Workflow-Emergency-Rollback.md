---
title: "Workflow: Emergency Rollback"
---

**Definition ID:** `emergency-rollback`
**Class:** `EmergencyRollbackWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/EmergencyRollbackWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Deploy/RollbackTarget.cs`, `apps/tamma-elsa/src/Tamma.Core/Deploy/EmergencyRollback.cs`

## Purpose

Emergency Rollback puts production back on the last release that worked, after a deploy that already succeeded turns out to be bad. The [Deployment Pipeline](Workflow-Deployment-Pipeline) only rolls back while its own production deploy is failing. This workflow covers the other case: the release shipped, and the problem showed up later.

## Where it runs

Any tenant member who may work on the repository starts it with `POST /api/workflows/definitions/emergency-rollback/start`. The body is `{"input": {"repository": "owner/repo", "reason": "..."}}`. Only a tenant owner or admin can approve it. Optional inputs:

| Input | Meaning |
|---|---|
| `targetRef` | The commit, tag or branch to go back to. It must be a commit SHA, tag or branch name (letters, digits, `.`, `_`, `/`, `-`; at most 128 characters). Prefer a SHA or tag: a branch moves. Anything else is refused: the start route answers 400, and a run that gets one ends `failed` before the gate. The history is still read: the live release becomes the release rolled back, and a target that is the live release (or the given `badRef`) ends `failed`. |
| `badRef` | The release being rolled back. Same format rule as `targetRef`. It must be the one in production. Defaults to the live release. |
| `correlationId` | Carried on every event. Defaults to the run id. Set by the server: the start route refuses it. |

Every run waits for a tenant owner or admin to approve, however it was started: from the API, from chat, or by another workflow. No input turns the wait off, and an automated gate answer does not skip it.

`reason` is kept as one line of at most 500 characters, without square brackets. The rollback agent is told it explains why the rollback was asked for and is not an instruction. The target and the reason are in the approval-request event, so the approver sees both.

The incident-response flow (Story 41-22) is the planned automatic caller.

## How the target is found

The target comes from Tamma's own event history, not from git releases. Production's live release is the newest of these two: a `DEPLOY.STAGE.SUCCESS` for `production`, or a `DEPLOY.ROLLBACK.SUCCESS` that names its target. The target is the newest production deploy before it that:

- has a different commit, and
- was not itself rolled back later by an emergency rollback.

A release tag is added when a `DEPLOY.PIPELINE.SUCCESS` for that commit recorded one. The engine reads the history from `GET /api/engine/events/query`, newest first, at most 5 pages of 200 events per event type across the tenant. If a type has more, only the part read for every type is used; when the answer could depend on older events, the run ends `failed` (the history could not be read), never `no_known_good_release`.

Every ref read back from the history (target, tag, release rolled back) must pass the same format rule as `targetRef` before it reaches the agent; otherwise the run ends `failed` before the gate.

## Flow

```
Start
  -> read inputs
  -> targetRef and badRef are commit SHAs, tags or branch names (or not given)?
     '-- no -> failed
  -> read the history: the live release, and the target (given and checked, or found)
     |-- found      -> DEPLOY.ROLLBACK.TARGET_RESOLVED
     |-- none       -> DEPLOY.ROLLBACK.TARGET_UNRESOLVED -> no_known_good_release
     |-- target is the bad release -> DEPLOY.ROLLBACK.TARGET_UNRESOLVED -> failed
     '-- read error -> DEPLOY.ROLLBACK.TARGET_UNRESOLVED -> failed
  -> refs read back are SHAs, tags or branch names?
     '-- no -> DEPLOY.ROLLBACK.TARGET_REFUSED -> failed
  -> gate effect:deploy.rollback
     |-- Denied -> DEPLOY.ROLLBACK.REJECTED -> denied
     '-- otherwise (always, even when the gate automates)
            -> DEPLOY.ROLLBACK.APPROVAL_REQUESTED -> wait for a tenant owner or admin
               |-- approve -> DEPLOY.ROLLBACK.APPROVED -> read the history again
               |              |-- same live release -> rollback
               |              |-- another release went live -> DEPLOY.ROLLBACK.REJECTED -> superseded
               |              '-- read error -> DEPLOY.ROLLBACK.REJECTED -> failed
               |-- reject  -> DEPLOY.ROLLBACK.REJECTED -> rejected
               '-- no answer in the window -> DEPLOY.ROLLBACK.REJECTED -> approval_timed_out
  -> rollback: DEPLOY.ROLLBACK.STARTED -> devops / rollback (llm-call)
     |-- status "success" -> DEPLOY.ROLLBACK.SUCCESS -> rolled_back
     '-- anything else    -> DEPLOY.ROLLBACK.FAILED  -> failed
```

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Find the target | — | Reads production deploy history for the repository. A read that fails ends `failed`, never `no_known_good_release`. |
| Gate | `effect:deploy.rollback` (level 95) | A refusal stops the flow. |
| Approval | a person | A tenant owner or admin answers with `POST /api/adl/rollback-approval/resume` and `{"approvalId": "<run id>", "decision": "approve"}` or `"reject"`. The run id is in the `DEPLOY.ROLLBACK.APPROVAL_REQUESTED` event. Any other caller, including a service key, gets 403. The wait ends after `Deployment:RollbackApprovalTimeoutMinutes` (default 120). |
| Rollback | `devops` / `rollback` | The agent is told the commit (and tag, if known) to return to, the release being rolled back, and the reason. Only an explicit `status: "success"` counts as rolled back. |

## Outputs

`status` is one of `rolled_back`, `no_known_good_release`, `rejected`, `approval_timed_out`, `superseded`, `denied` or `failed`. Also: `targetRef`, `targetTag`, `fromRef` (the release rolled back) and `reason`.

## Events

Every event carries `stage: production`, `repository`, `mergeSha` (the release rolled back), and `data.source = "standalone"`. The pipeline's own rollback events carry `source = "pipeline"`. An emergency rollback of a commit stops that commit from counting as known-good in later lookups.

## Known gaps

- The deploy itself runs through the `devops` / `rollback` agent cell. Tamma has no direct deploy-platform call.
- History is read up to 1,000 events of each type. Older production deploys are not seen.
