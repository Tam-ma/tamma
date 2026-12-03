---
title: "Workflow: Production Logging Setup"
---

**Definition ID:** `prod-logging-setup`
**Class:** `ProdLoggingSetupWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ProdLoggingSetupWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Observability/LoggingFlows.cs`

## Purpose

Production Logging Setup sets up a project's logs, traces and metrics once: redaction, retention, alerts and dashboards, all as code in the repo. After that, a scheduled check confirms the setup is still in place in the code. The check reads files only: it does not query production or run the redaction test (CI runs that test on every change).

The flow sets the steps, roles and gates. The agent picks the backend from what the project, its host and its environments already use. Tamma never names one.

## Where it runs

- **On command** (Elsa API), for setup.
- **On a tenant schedule** with `mode = check` (allowlisted in `SchedulableDefinitions`; daily is a good default).

## Mode

`setup` or `check` when the caller says so. Otherwise `check` when the repo's `.tamma/config.json` has an `observability` section, else `setup`. The setup's implement step writes that section.

## Flow

```
Start -> repository given? -> read repo config -> mode
CHECK
  -> read-only run as devops / monitor-health on the base branch
     (logs arriving, alerts wired, redaction test, retention set)
     |-- approve -> OBS.CHECK.PASSED (quiet)
     '-- anything else, or no verdict -> file "Production logging check failed"
                                         (tamma:observability) -> OBS.CHECK.FAILED
SETUP
  -> OBS.SETUP.STARTED -> file or reuse "Set up production logging" + its tamma/ branch
  -> Plan: agent run as devops / plan-observability -> plan doc + .tamma/report.json
     (no backend or summary -> failed)  -> OBS.SETUP.PLANNED
  -> Next step
     Write      -> agent run as devops / implement-infrastructure -> OBS.SETUP.IMPLEMENTED
     Data check -> read-only run as security / audit-secrets
                   |-- approve -> Ship
                   |-- changes -> Write again with the findings (at most 3 writes), then needs-human
                   '-- no verdict -> failed
  Ship -> open the pull request + post the plan and its cost -> CI once
       -> a person merges it (this is the plan's approval)
       -> governance gate: effect:observability.setup (Seam E)
          |-- automated -> deployment-pipeline -> OBS.SETUP.COMPLETED
          '-- requires-human, denied or unreachable -> needs-human (OBS.SETUP.BLOCKED)
Any other setup end -> comment on the issue + needs-human label -> OBS.SETUP.FAILED / BLOCKED
```

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Plan | `devops` / `plan-observability` | An agent run (runner task `implement`). The agent reads the code, deploy config and docs and chooses the backend. It plans redaction at the source and in the pipeline, retention per environment (if the project sets none: production 30 days of logs and 7 of traces, others 7 days), alerts on errors, latency and saturation, one dashboard per service, and the cost. It writes the plan where the project keeps docs, and `.tamma/report.json` with `backend`, `summary`, `cost` and `planPath`. |
| Implement | `devops` / `implement-infrastructure` | Everything as code. Redaction at the source and again in the pipeline. A test that logs a fake secret and a fake email and checks both arrive redacted. The setup recorded in `.tamma/config.json` as `observability`. |
| Data check | `security` / `audit-secrets` | A read-only review run over the branch diff: no secrets or user data in logs, redaction in both places, the redaction test present. |
| Merge | a person | Tamma posts the plan and cost on the pull request and never merges it. |
| Gate | `effect:observability.setup` (level 90) | `CheckActionGateActivity` after the merge. Only an automated answer deploys. An unreachable gate is not a grant. |
| Check | `devops` / `monitor-health` | A read-only run on the base branch: wiring, alerts, the redaction test in the CI suite, retention. Anything it cannot confirm from the code fails the check. Querying production itself needs a runner task with read-only network access (follow-up). |

The steps name roles and actions only. The provider is the runner's default.

## Inputs and outputs

**Inputs:** `repository`, `tenantId`, `baseBranch` (default `main`), `mode` (`setup`, `check` or empty).

| Output | Meaning |
|---|---|
| `outcome` | `set-up`, `check-passed`, `check-failed`, `needs-human` or `failed` |
| `mode` | The mode that ran |
| `issueNumber` | The setup tracking issue (setup only) |
| `prNumber` | The setup pull request, or `0` |
| `detail` | Why it ended this way |

## Events

`OBS.SETUP.STARTED`, `OBS.SETUP.PLANNED`, `OBS.SETUP.IMPLEMENTED`, `LOG.DATA_CHECK.PASSED`, `LOG.REDACTION.LEAK`, `LOG.DATA_CHECK.FAILED`, `OBS.SETUP.COMPLETED`, `OBS.SETUP.BLOCKED`, `OBS.SETUP.FAILED`, `OBS.CHECK.PASSED`, `OBS.CHECK.FAILED`. Tags: `flow`, `issueNumber`, `prNumber`, `repository`, `tenantId`.

## Not covered

- Being started by a hosting flow at the end of first setup.
- The Desktop version. Desktop workflows are in the [Desktop wiki](/desktop/workflows).
