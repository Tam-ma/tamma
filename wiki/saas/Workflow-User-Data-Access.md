---
title: "Workflow: User Data Access"
---

**Definition ID:** `user-data-access`
**Class:** `UserDataAccessWorkflow` (flowchart in `AccessWorkflowBase`)
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ServerAccessWorkflow.cs` (with `ServerAccessWorkflow`)
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Access/AccessFlows.cs`

## Purpose

User Data Access is the only way Tamma touches real user data (break-glass). The agent asks for the reason, scope, mode and duration it needs. A person always approves. The access is used where the data lives, and only counts come back.

## Where it runs

Nothing starts it automatically yet. It can be started through the Elsa API. The planned callers are the `db` flow (staging and prod user-data columns) and support tasks a person files. The debug flows never call it: they use [Debug Without Data](Workflow-Debug-Without-Data).

## Access table

| Environment | Real user data |
|---|---|
| `local`, `dev`, `qa` | not applicable: there is no real user data there, so the request is refused |
| `staging` | a tenant owner or admin approves |
| `prod` (and any unlabelled environment) | a tenant owner or admin approves; when the org has more than one person, not the person who asked for the task |

Prod access is never automatic. The gate `effect:user-data.access` (level 100) can only refuse; it never skips the person.

## Flow

```
Start
  -> check the request (reason, scope, mode, duration, an issue)
     '-- local/dev/qa, missing or unsafe field -> USER_DATA.ACCESS.REFUSED -> refused
  -> USER_DATA.ACCESS.REQUESTED
  -> gate effect:user-data.access
     |-- Denied -> USER_DATA.ACCESS.REFUSED -> refused
     '-- otherwise -> comment on the issue -> wait for a tenant owner or admin
            |-- rejected, or self-approval in prod -> USER_DATA.ACCESS.REJECTED -> rejected
            '-- approved -> USER_DATA.ACCESS.APPROVED
  -> session (developer / access-user-data, runner task investigate)
     |-- done        -> USER_DATA.ACCESS.GRANTED -> .QUERY_RUN -> .CLOSED -> done
     |-- blocked     -> USER_DATA.ACCESS.BLOCKED -> finding -> needs-human
     |-- not revoked, write on a read-only grant, or no readable report
     |               -> USER_DATA.REVOKE.FAILED -> alert issue -> needs-human
     '-- not opened  -> USER_DATA.ACCESS.FAILED -> failed
```

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Check | — | The reason, scope (tables, columns, a row filter), mode (`read-only` by default, or `write`) and a duration above zero are required. There is no fixed duration cap: the agent asks for what the task needs and the approver sees it. Text that looks like user data or a secret is refused. |
| Gate | `effect:user-data.access` | A refusal stops the flow. Anything else goes to a person. |
| Approval | a person | A comment on the task's issue shows the request and its id. A tenant owner or admin answers with `POST /api/access/requests/{requestId}/decision`. Only a tenant owner or admin may answer (a service key gets 403). The API sends the approver and the org's member count. In prod, when the org has more than one person, a self-approval or a request with no `requestedBy` counts as a rejection. |
| Session | `developer` / `access-user-data` | Runs in the customer's runner with a read-only checkout (task `investigate`). The agent gets scoped, short-lived access through the project's own access path, stays inside the scope, mode and duration, reports counts only, and revokes the access. |
| Finding or alert | — | A missing practice files a `tamma:access` finding. Access that may still be open files a `tamma:access` alert issue so a person revokes it. |

## Tamma relies on the project's own practice

Before opening access, the agent checks that the project has a short-lived, scoped access path, audit logging of every query, a least-privilege account for the scope, and, before a write, a recent restorable backup. If one is missing, it opens nothing and Tamma files a finding. Tamma never copies rows as a substitute for a backup.

Credentials stay in the customer's runner. Tamma never reads, copies or logs them. No rows, values or scope details reach events, issues, outputs or pages.

## Inputs and outputs

**Inputs:** `repository`, `issueNumber`, `issueTitle`, `environment`, `reason`, `scope`, `mode`, `durationMinutes`, `requestedBy` (the user id of the person who asked for the task, optional), `baseBranch`, `conventions`, `tenantId`.

| Output | Meaning |
|---|---|
| `success` | `true` only for `done` |
| `status` | `done`, `refused`, `rejected`, `needs-human` or `failed` |
| `environment` | The normalized environment (unlabelled is `prod`) |
| `requestId` | The id a person answers |
| `summary` | The agent's note, only when it holds no user data or secrets |
| `findingIssue` | The finding or alert filed, or `0` |
| `reason` / `error` | Why it ended |

## Events

`USER_DATA.ACCESS.REQUESTED`, `.REFUSED`, `.APPROVED` (approver's user id), `.REJECTED`, `.GRANTED`, `.QUERY_RUN` (query and row counts), `.BLOCKED` (missing practice names), `.CLOSED`, `.FAILED`, `USER_DATA.REVOKE.FAILED`, and `ACCESS.FINDING.FILED` / `.FAILED`. Tags: `issueNumber`, `repository`, `environment`, `requestId`, `tenantId`. Data never holds the scope, queries, rows or any user data.

## Not covered

- A dashboard card for pending requests. People answer through the API and see the request on the issue.
- The runner job's own time limit (`TAMMA_RUNNER_TIMEOUT_MINUTES`, 30 by default) also bounds the access. Access that outlives it ends without a report and files an alert.
- The Desktop app. See the [Desktop wiki](/desktop/workflows).
