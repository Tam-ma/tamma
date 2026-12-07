---
title: "Workflow: Server Access"
---

**Definition ID:** `server-access`
**Class:** `ServerAccessWorkflow` (flowchart in `AccessWorkflowBase`)
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ServerAccessWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Access/AccessFlows.cs`

## Purpose

Server Access gives one task a short shell session on a server: a host, a deploy target, a box to check. The agent asks for the host, purpose, mode and duration it needs. A person approves where the access table says so. Tamma never holds the keys.

## Where it runs

Nothing starts it automatically yet. It can be started through the Elsa API. The planned callers are `debug-by-environment` (staging, read-only), the hosting flow (dev and qa setup) and devops tasks.

## Access table

| Environment | Server shell | Write mode |
|---|---|---|
| `local`, `dev` | auto (when the gate also automates) | yes |
| `qa` | a person approves | yes |
| `staging` | a person approves | no |
| `prod` (and any unlabelled environment) | a person approves | no |

Write mode is never offered on staging or prod. Changes there go through the hosting and deployment flows.

## Flow

```
Start
  -> check the request (host, purpose, mode, duration, an issue)
     '-- missing or unsafe field, or write on staging/prod -> SHELL.SESSION.REFUSED -> refused
  -> SHELL.SESSION.REQUESTED
  -> gate effect:shell.open
     |-- Denied -> SHELL.SESSION.REFUSED -> refused
     |-- Automated and the table says auto (local, dev) -> session
     '-- otherwise -> comment on the issue -> wait for a tenant owner or admin
            |-- rejected -> SHELL.SESSION.REJECTED -> rejected
            '-- approved -> SHELL.SESSION.APPROVED -> session
  -> session (devops / access-server, runner task investigate)
     |-- done        -> SHELL.SESSION.OPENED -> .COMMAND_RUN -> .CLOSED -> done
     |-- blocked     -> SHELL.SESSION.BLOCKED -> finding -> needs-human
     |-- not closed, write on a read-only grant, or no readable report
     |               -> SHELL.SESSION.CLOSE_FAILED -> alert issue -> needs-human
     '-- not opened  -> SHELL.SESSION.FAILED -> failed
```

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Check | — | The host, purpose, mode (`read-only` by default, or `write`) and a duration above zero are required. There is no fixed duration cap: the agent asks for what the task needs and the approver sees it. Text that looks like user data or a secret is refused, because it would land in the approval comment. |
| Gate | `effect:shell.open` (level 80) | A refusal stops the flow. The flow opens alone only when the table says auto and the gate automates; a gate that cannot be read means a person decides. |
| Approval | a person | A comment on the task's issue shows the request and its id. A tenant owner or admin answers with `POST /api/access/requests/{requestId}/decision` and `{"decision": "approve"}` or `"reject"`; any other caller, including a service key, gets 403. There is no timeout: nothing is open while it waits. |
| Session | `devops` / `access-server` | Runs in the customer's runner with a read-only checkout (task `investigate`: no git token, no commit). The agent uses the access path the project already uses (its broker, bastion or session manager), stays inside the mode and duration, and closes the session. |
| Finding or alert | — | A missing practice files a `tamma:access` finding. A session that may still be open files a `tamma:access` alert issue so a person closes it. |

## Tamma relies on the project's own practice

Before opening a session, the agent checks that the project has a short-lived access path (no long-lived key handed to the agent), audit logging of the session, and a least-privilege account for the host. If one is missing, it opens nothing and Tamma files a finding. Tamma does not work around it.

Credentials stay in the customer's runner. Tamma never reads, copies or logs them.

## Inputs and outputs

**Inputs:** `repository`, `issueNumber`, `issueTitle`, `environment`, `host`, `purpose`, `mode`, `durationMinutes`, `baseBranch`, `conventions`, `tenantId`.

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

`SHELL.SESSION.REQUESTED`, `.REFUSED`, `.APPROVED`, `.REJECTED`, `.OPENED`, `.COMMAND_RUN` (command and failure counts), `.BLOCKED` (missing practice names), `.CLOSED`, `.CLOSE_FAILED`, `.FAILED`, and `ACCESS.FINDING.FILED` / `.FAILED`. Tags: `issueNumber`, `repository`, `environment`, `requestId`, `tenantId`. Data holds the mode, duration, counts and outcomes. It never holds commands, output, hosts' data or secrets. The full command log is the project's own audit log.

## Not covered

- The runner job's own time limit (`TAMMA_RUNNER_TIMEOUT_MINUTES`, 30 by default) also bounds the session. A session that outlives it ends without a report and files an alert.
- The Desktop app. See the [Desktop wiki](/desktop/workflows).
