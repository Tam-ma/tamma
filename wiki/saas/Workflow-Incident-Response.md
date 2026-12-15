---
title: "Workflow: Incident Response"
---

**Definition ID:** `incident-response` (with three stages: `incident-diagnosis`, `incident-response-plan`, `incident-postmortem`)
**Classes:** `IncidentResponseWorkflow`, `IncidentDiagnosisWorkflow`, `IncidentResponsePlanWorkflow`, `IncidentPostmortemWorkflow` (built by `IncidentStageBinding`)
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/Incident*.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Incidents/IncidentResponse.cs`

## Purpose

Incident Response runs a production incident from diagnosis to a written postmortem. Each step produces a document that is reviewed and accepted through the [Document Lifecycle](Workflow-Document-Lifecycle), so every incident leaves three records:
- a root-cause **diagnosis** (ranked causes and the files involved);
- a **response plan** (ordered steps, each with a check that shows it worked);
- a blameless **postmortem** (prose for engineers: summary, timeline, root cause, response, action items).

If the accepted plan asks for a rollback, the run starts [Emergency Rollback](Workflow-Emergency-Rollback). A tenant owner or admin approves that before anything changes in production.

## Where it runs

Any tenant member who may work on the repository starts it with `POST /api/workflows/definitions/incident-response/start`:

```json
{ "input": { "repository": "owner/repo", "issueNumber": 7, "workItemJson": "{\"title\":\"checkout returns 500\"}" } }
```

Optional inputs:

| Input | Meaning |
|---|---|
| `incidentId` | The incident's id. Pass it only to resume an incident (use the `incidentId` output of its first run). Without it, every run is a new incident: its id is the issue or alert plus the run id, for example `owner/repo#7#incident-{run}`. A second incident on the same issue or alert is a new incident with its own documents and its own rollback. |
| `alertId` | The alert that raised the incident, when there is no issue. |
| `telemetryContext` | Logs, metrics and alerts for the diagnosis. |
| `recentChanges` | Recent deploys and merges for the diagnosis. |
| `conventions` | The project's conventions. |
| `findings` | Anything else known, given to the response plan. |
| `badRef` | The release to roll back, if known: a commit SHA, tag or branch name. Passed to Emergency Rollback. The start route refuses anything else. |

Two inputs are policy, so the start route refuses them (403, naming them; see [API Reference](API-Reference)):
- `decisionExpiryMinutes`: how long each document waits for a person to decide. Default 1440 (one day). When it runs out, the stage ends with the outcome `decision-expired` and the run ends `failed`.
- `acceptanceRulesJson`: who must accept each document. It is passed to every stage unchanged. A run started without it (from the route or anywhere else) uses the tenant's own rules for each stage's document type, read when the stage's document lifecycle starts; for example a tenant's tightened `prose` rule applies to the postmortem. With no tenant rule, the shipped default for that type applies. If the tenant's rules can't be read (after about 5 seconds of retries), the stage does not wait for them: it uses the shipped default, tells the acceptor why, and records `DOCUMENT.RULES.FALLBACK`. **That makes the decision human-required**, even where the tenant's own rule would let the agent accept, so the incident can then wait at that gate for up to `decisionExpiryMinutes` (one day by default) until a person decides. Watch for `DOCUMENT.RULES.FALLBACK` during an incident and decide the waiting document by hand. Other callers (workflows, platform tools) may still pass both.

Nothing starts it automatically yet. Starting it from an alert is Story 41-32.

## Flow

```
Start
  -> read inputs, work out the incident id
     '-- no verified tenant -> INCIDENT.RESPONSE.FAILED -> failed
  -> first run? -> INCIDENT.RESPONSE.STARTED
  -> incident-diagnosis   (devops / incident-rootcause -> Diagnosis)
     '-- not accepted -> INCIDENT.RESPONSE.FAILED -> failed
  -> incident-response-plan   (devops / plan-incident-response -> Plan, seeded with the diagnosis)
     '-- not accepted -> INCIDENT.RESPONSE.FAILED -> failed
  -> does a plan step target ops://deploy/rollback?
     |-- no  -> rollbackDisposition = none
     '-- yes -> was a rollback already asked for, for this incident? (any DEPLOY.ROLLBACK.* event
            |                                                    with its correlation id)
            |-- history unreadable -> INCIDENT.RESPONSE.FAILED -> failed (nothing asked for)
            |-- yes -> INCIDENT.ROLLBACK.SKIPPED -> its state: already_rolled_back, rollback_pending,
            |                                       earlier_rollback_refused or earlier_rollback_failed
            '-- no  -> INCIDENT.ROLLBACK.REQUESTED -> emergency-rollback (waits for an owner or admin)
                       -> rollbackDisposition = its status (rolled_back, rejected, approval_timed_out, ...)
  -> incident-postmortem   (devops / write-postmortem -> prose, kind postmortem, audience engineering)
     |-- accepted, production recovered -> INCIDENT.RESPONSE.RESOLVED -> resolved
     |-- accepted, rollback did not happen
     |                     -> INCIDENT.RESPONSE.RESOLVED_WITHOUT_RECOVERY -> resolved_without_recovery
     '-- not accepted -> INCIDENT.RESPONSE.FAILED -> failed
```

A rollback that was rejected or failed does not stop the run. The postmortem is still written, and it is told what happened. The run then ends `resolved_without_recovery`, so nobody reads it as fixed.

The rollback's reason names only the plan step's id. The step's text is written by the model and is not passed on.

Any stage that faults ends the run `failed` with `INCIDENT.RESPONSE.FAILED`; the run does not stop silently.

## The response plan

The plan is an ordinary Plan document. Each step names, in `files`, the thing it acts on:
- a repository path, when the step changes code or configuration;
- a runbook or document path;
- otherwise an `ops://` target, such as `ops://page/checkout` or `ops://flags/checkout-v2`.

A step whose `files` is `ops://deploy/rollback` asks for a production rollback. Every step has a `testing` check.

## Stages

Each stage is a thin binding over the Document Lifecycle, in the same shape as [ADR Authoring](Workflow-ADR-Authoring). It has one dispatch to `document-lifecycle` and no direct model call, and it can be resumed. Each stage keys its documents on `{incidentId}#{stage}`, so its documents never mix with other plans or prose on the same issue.

| Stage | Cell | Document | Reads | Events |
|---|---|---|---|---|
| `incident-diagnosis` | `devops` / `incident-rootcause` | Diagnosis | — | `INCIDENT.DIAGNOSIS.*` |
| `incident-response-plan` | `devops` / `plan-incident-response` (no tools) | Plan | the accepted diagnosis | `INCIDENT.PLAN.*` |
| `incident-postmortem` | `devops` / `write-postmortem` | prose (postmortem) | the accepted diagnosis and plan | `INCIDENT.POSTMORTEM.*` |

Each stage emits `STARTED`, `DRAFTED`, `ACCEPTED` or `FAILED`. The lifecycle adds its own `DOCUMENT.*` events. Each document waits at most `decisionExpiryMinutes` for a decision; when the window ends, the wait emits `APPROVAL.DECISION.EXPIRED` and the stage fails with `decision-expired`. The window may be sent as a number or as a numeric string. Only the wait itself can end a decision as expired: a person or the agent who gives the reason `decision-expired` is read as escalating on their own judgment. If the engine restarts while a document is waiting, the window keeps counting from the original request.

## Outputs

`status` is one of:
- `resolved`: all three documents were accepted, and there was no rollback to do or it happened (`none`, `rolled_back`, `already_rolled_back`);
- `resolved_without_recovery`: all three documents were accepted, but the rollback the plan asked for did not happen (rejected, failed, timed out, or still waiting);
- `failed`: a document was not accepted, a decision window ran out, a stage faulted, or the deploy history could not be read.

Also: `incidentId`, `failedStage` (`inputs`, `diagnosis`, `plan`, `rollback` or `postmortem`), `failedOutcome` (the failed stage's lifecycle outcome, such as `decision-expired`), `diagnosisDocumentId`, `planDocumentId`, `postmortemDocumentId`, `rollbackDisposition` (`none`, `already_rolled_back`, `rollback_pending`, `earlier_rollback_refused`, `earlier_rollback_failed`, `rollback_lookup_failed`, or an Emergency Rollback status) and `error`.

## Known gaps

- An earlier rollback of this incident that is still waiting is recorded as `rollback_pending`, and the run ends `resolved_without_recovery`. The incident does not follow that rollback up; the rollback ends on its own (approved, rejected or timed out), and its `DEPLOY.ROLLBACK.*` events say how.
- `resolved` with `rollbackDisposition` `none` means the plan asked for no rollback. It does not say whether production recovered on its own.
- A fault in one of this workflow's own steps (not in a stage) ends the run `failed`, but without `INCIDENT.RESPONSE.FAILED`. The fault is recorded on the run as an Elsa incident.

- Nothing starts it from an alert yet (Story 41-32).
- Postmortem action items are not yet turned into tasks for the roles that own them (blocked on Story 39-20).
- Steps other than the rollback are not carried out by Tamma; the plan records them for people.
