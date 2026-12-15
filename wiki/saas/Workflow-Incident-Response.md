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
| `incidentId` | The incident's id. Defaults to `issueId`, then `owner/repo#issueNumber`, then `incident#{alertId}`. |
| `alertId` | The alert that raised the incident, when there is no issue. |
| `telemetryContext` | Logs, metrics and alerts for the diagnosis. |
| `recentChanges` | Recent deploys and merges for the diagnosis. |
| `conventions` | The project's conventions. |
| `findings` | Anything else known, given to the response plan. |
| `badRef` | The release to roll back, if known. Passed to Emergency Rollback. |
| `acceptanceRulesJson` | Who must accept each document. Passed to every stage unchanged. For an active incident this is usually "a person accepts". |

Nothing starts it automatically yet. Starting it from an alert is Story 41-32.

## Flow

```
Start
  -> read inputs, work out the incident id
  -> first run? -> INCIDENT.RESPONSE.STARTED
  -> incident-diagnosis   (devops / incident-rootcause -> Diagnosis)
     '-- not accepted -> INCIDENT.RESPONSE.FAILED -> failed
  -> incident-response-plan   (devops / plan-incident-response -> Plan, seeded with the diagnosis)
     '-- not accepted -> INCIDENT.RESPONSE.FAILED -> failed
  -> does a plan step target ops://deploy/rollback?
     |-- no  -> rollbackDisposition = none
     '-- yes -> did a rollback for this incident already succeed? (deploy history)
            |-- yes -> INCIDENT.ROLLBACK.SKIPPED -> already_rolled_back
            '-- no  -> INCIDENT.ROLLBACK.REQUESTED -> emergency-rollback (waits for an owner or admin)
                       -> rollbackDisposition = its status (rolled_back, rejected, approval_timed_out, ...)
  -> incident-postmortem   (devops / write-postmortem -> prose, kind postmortem, audience engineering)
     |-- accepted     -> INCIDENT.RESPONSE.RESOLVED -> resolved
     '-- not accepted -> INCIDENT.RESPONSE.FAILED   -> failed
```

A rollback that was rejected or failed does not stop the run. The postmortem is still written, and it is told what happened.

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
| `incident-response-plan` | `devops` / `plan-incident-response` | Plan | the accepted diagnosis | `INCIDENT.PLAN.*` |
| `incident-postmortem` | `devops` / `write-postmortem` | prose (postmortem) | the accepted diagnosis and plan | `INCIDENT.POSTMORTEM.*` |

Each stage emits `STARTED`, `DRAFTED`, `ACCEPTED` or `FAILED`. The lifecycle adds its own `DOCUMENT.*` events.

## Outputs

`status` is `resolved` (all three documents accepted) or `failed`. Also: `incidentId`, `failedStage`, `diagnosisDocumentId`, `planDocumentId`, `postmortemDocumentId`, `rollbackDisposition` (`none`, `already_rolled_back`, or an Emergency Rollback status) and `error`.

## Known gaps

- Nothing starts it from an alert yet (Story 41-32).
- Postmortem action items are not yet turned into tasks for the roles that own them (blocked on Story 39-20).
- Steps other than the rollback are not carried out by Tamma; the plan records them for people.
