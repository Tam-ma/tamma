---
title: "Workflow: Hosting"
---

**Definition ID:** `hosting`
**Class:** `HostingWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/HostingWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Hosting/HostingFlows.cs`

## Purpose

Hosting chooses where a project runs, writes that down as code and a deploy-target record, and does the first deploy. Later hosting and config changes (a new environment, a domain, a secret) go through the same flow. Tamma never edits a live server by hand.

The agent picks the host, the infrastructure tool, the secret store and the deploy commands from what the project already uses. The flow fixes the steps, the roles, the gates and the outcomes.

## Access

The gates come from the environment access table. An empty or unknown environment counts as `prod`.

| | local | dev | qa | staging | prod |
|---|---|---|---|---|---|
| Hosting or config change | auto | ask | ask | human | human |

Ask and human both wait for a person. The flow never changes `local`, so every change waits for a person. Prod is never automatic.

- **The plan:** a person merges the hosting pull request. Tamma never merges it.
- **Each environment:** the [Deployment Pipeline](Workflow-Deployment-Pipeline) waits for a person at dev, staging and prod (`requireDevApproval`, `requireStagingApproval`, `requireProdApproval`), whatever the autonomy dial says.
- **`effect:hosting.change`** (level 90) is checked at the start. It can only refuse: `Denied` ends the run, and so does a gate that cannot be read. Any other answer goes on, because a person approves later anyway.

## Flow

```
Start -> inputs usable? (repository, issue number, mode) else failed
  -> Check Hosting Gate (effect:hosting.change)
       Denied -> HOSTING.RUN.REFUSED -> refused
       unreadable -> failed
  -> mode setup:
       plan (devops / plan-deployment, read-only run)
         |-- no usable plan -> HOSTING.PLAN.FAILED -> failed
       tamma/hosting-<run> branch
       write (devops / implement-infrastructure): infrastructure code + the hosting record
         |-- nothing committed -> failed
       open the hosting PR -> HOSTING.PLAN.PROPOSED -> CI once (failed -> needs-human)
       wait for a person to merge
         |-- not merged -> HOSTING.PLAN.REJECTED -> rejected
         '-- merged -> HOSTING.PLAN.ACCEPTED
  -> mode apply starts here
  -> secret check (devops / monitor-health, read-only run), by name only
       |-- missing -> HOSTING.SECRET.MISSING -> issue listing the names -> needs-human
       |-- no usable report -> failed
       '-- HOSTING.SECRET.CHECKED
  -> record names dev, staging and prod? else needs-human
  -> Deployment Pipeline (a person at every stage)
       |-- failed -> HOSTING.ENV.FAILED -> needs-human
       '-- HOSTING.ENV.PROVISIONED
  -> verify DNS, TLS and the health URL (devops / monitor-health, read-only run)
       |-- a check failed -> HOSTING.DOMAIN.FAILED -> issue -> needs-human
       '-- completed
  -> issues: the run's own issue, plus one per missing practice once the plan merged
     -> HOSTING.FINDING.FILED / .FAILED
  -> HOSTING.SETUP.COMPLETED or HOSTING.CONFIG.CHANGED on success, else HOSTING.RUN.STOPPED
```

## Steps

| Step | Role / action | What it does |
|---|---|---|
| Gate | — | `effect:hosting.change`. Only a denial stops the run. |
| Plan | `devops` / `plan-deployment` | Read-only runner run (task `investigate`). The agent reads the repo, picks the host and the environments (usually dev, staging, prod), and gives each environment's domain and secret names, the monthly cost, and the missing practices (backups, logging, CI). It writes `.tamma/report.json`. A secret-looking value, a bad secret name or domain, or a repeated environment makes the plan unusable. |
| Write | `devops` / `implement-infrastructure` | Runner run (task `implement`) on `tamma/hosting-…`, given the plan and the request. Commits the infrastructure code and the `hosting` record in `.tamma/config.json`. It applies nothing and adds no deploy-on-merge for staging or prod. |
| Approve | — | The pull request lists the host, the cost, each environment with its domain, the secret names to add and who approves it. CI runs once. A person merges it. |
| Secrets | `devops` / `monitor-health` | Read-only run on the base branch. Checks that every secret the record names exists in the project's secret store, by name only. Every environment must report its list; one without it fails the check. The commit the runner checked out is the commit that gets deployed. |
| Apply | child [Deployment Pipeline](Workflow-Deployment-Pipeline) | The first deploy of the checked commit, with a person at each stage. It cuts no release. |
| Verify | `devops` / `monitor-health` | Read-only run. DNS, TLS and the health URL of dev, staging and prod. |
| Issues | — | `create-issues`: missing secrets or a failed DNS/TLS/health check (`tamma:hosting`), and one per missing practice (`tamma:observability` for logging, `tamma:hosting` otherwise). |

## The hosting record

The write run keeps this in `.tamma/config.json`. Secrets are names only.

```json
{
  "hosting": {
    "host": "…",
    "secretStore": "…",
    "environments": [
      { "name": "dev", "domain": "dev.example.com", "deployCommand": "…", "healthUrl": "…", "secrets": ["DATABASE_URL"] }
    ]
  }
}
```

## Rules

- **Secrets by name only.** Tamma never reads, copies or logs a secret value. The PR and issues list names. Events carry no secret names at all.
- **No substitutes.** Missing backups, logging or CI become issues for a person. Tamma does not build its own.
- **Fail closed.** A run that times out, fails or writes no readable report ends the flow. Nothing is guessed.
- **Waiting for a person.** Missing secrets and a failed DNS check end the run with `needs-human` and an issue. After fixing them, start the flow again with `mode: apply`.

## Inputs and outputs

**Inputs:** `repository`, `issueNumber` (required: the deploy approvals and issues refer to it), `issueTitle`, `baseBranch` (default `main`), `tenantId`, `mode` (`setup`, the default, or `apply`), `request` (optional: the change to plan, for a config change).

Answer the pipeline's approvals with `POST /api/adl/deploy-approval/resume`, the issue number and the deployed commit (`mergeSha` on `HOSTING.ENV.PROVISIONED`, or the pipeline's own `DEPLOY.*` events).

| Output | Meaning |
|---|---|
| `success` | `true` only for `completed` |
| `status` | `completed`, `needs-human`, `rejected`, `refused` or `failed` |
| `reason` / `detail` | Why it ended. Never agent text or secret names |
| `prNumber` | The hosting PR, or `0` |
| `findingIssue` | The first issue filed, or `0` |
| `environments` | The environments in the plan or the record, in order |

## Events

`HOSTING.RUN.REFUSED`, `HOSTING.PLAN.FAILED` / `.PROPOSED` / `.ACCEPTED` / `.REJECTED`, `HOSTING.SECRET.CHECKED` / `.MISSING` (counts only), `HOSTING.ENV.PROVISIONED` / `.FAILED`, `HOSTING.DOMAIN.FAILED`, `HOSTING.FINDING.FILED` / `.FAILED`, and one terminal event: `HOSTING.SETUP.COMPLETED`, `HOSTING.CONFIG.CHANGED` or `HOSTING.RUN.STOPPED` (status and reason). Tags: `issueNumber`, `repository`, `mode`, `tenantId`. The pipeline adds its own `DEPLOY.*` events.

## Not covered

- **qa deploys.** The pipeline has dev, staging and prod stages only. A `qa` environment is recorded but not deployed, and a record without all three pipeline environments goes to a person.
- **The pipeline reading the record.** The pipeline's deploy step is still told the stage name only. Having it use the record's deploy command, health URL and migrations is a follow-up.
- **The project's own deploy-on-merge.** If the project's CI already deploys on a push to the base branch, merging the hosting PR starts that deploy. The write run adds none for staging or prod, but it does not remove an existing one.
- **The CI gate's fix loop.** The CI step reuses `ci-with-debug-retry` with no outer retries. The testing pipeline inside it can still commit a fix to the hosting branch, which the person reviews before merging.
- **Production logging setup.** A missing logging practice is filed as a `tamma:observability` issue; the flow does not start a logging setup itself.
- **Callers.** Nothing starts this flow automatically yet. Start it through the Elsa API with the inputs above.
- **The Desktop app.** See the [Desktop wiki](/desktop/workflows).
