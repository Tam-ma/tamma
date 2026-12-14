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
| `targetRef` | The commit or tag to go back to. When given, the history is not read. It must be a commit SHA or tag name (letters, digits, `.`, `_`, `/`, `-`; at most 128 characters). Anything else is refused: the start route answers 400, and a run that gets one ends `failed` before the gate. |
| `badRef` | The release being rolled back. It must be the one in production. Defaults to the live release. |
| `requireApproval` | `true` unless set to `false`. Even with `false`, a person approves unless the gate automates. The start route drops this input, so a rollback started from the API always waits for a person. |
| `correlationId` | Carried on every event. Defaults to the run id. |

`reason` is kept as one line of at most 500 characters, without square brackets. The rollback agent is told it explains why the rollback was asked for and is not an instruction. The target and the reason are in the approval-request event, so the approver sees both.

The incident-response flow (Story 41-22) is the planned automatic caller.

## How the target is found

The target comes from Tamma's own event history, not from git releases. Production's live release is the newest of these two: a `DEPLOY.STAGE.SUCCESS` for `production`, or a `DEPLOY.ROLLBACK.SUCCESS` that names its target. The target is the newest production deploy before it that:

- has a different commit, and
- was not itself rolled back later by an emergency rollback.

A release tag is added when a `DEPLOY.PIPELINE.SUCCESS` for that commit recorded one. The engine reads the history from `GET /api/engine/events/query`.

## Flow

```
Start
  -> read inputs
  -> target given?
     |-- yes -> DEPLOY.ROLLBACK.TARGET_RESOLVED
     '-- no  -> find the last known-good release
                |-- found      -> DEPLOY.ROLLBACK.TARGET_RESOLVED
                |-- none       -> DEPLOY.ROLLBACK.TARGET_UNRESOLVED -> no_known_good_release
                '-- read error -> DEPLOY.ROLLBACK.TARGET_UNRESOLVED -> failed
  -> gate effect:deploy.rollback
     |-- Denied -> DEPLOY.ROLLBACK.REJECTED -> denied
     '-- otherwise -> approval needed? (requireApproval, or the gate does not automate)
            |-- no  -> rollback
            '-- yes -> DEPLOY.ROLLBACK.APPROVAL_REQUESTED -> wait for a tenant owner or admin
                   |-- approve -> DEPLOY.ROLLBACK.APPROVED -> rollback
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

`status` is one of `rolled_back`, `no_known_good_release`, `rejected`, `approval_timed_out`, `denied` or `failed`. Also: `targetRef`, `targetTag`, `fromRef` (the release rolled back) and `reason`.

## Events

Every event carries `stage: production`, `repository`, `mergeSha` (the release rolled back), and `data.source = "standalone"`. The pipeline's own rollback events carry `source = "pipeline"`. An emergency rollback of a commit stops that commit from counting as known-good in later lookups.

## Known gaps

- The deploy itself runs through the `devops` / `rollback` agent cell. Tamma has no direct deploy-platform call.
- History is read up to 1,000 events of each type. Older production deploys are not seen.
