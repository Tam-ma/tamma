---
title: "Workflow: Database"
---

**Definition ID:** `db`
**Class:** `DbWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DbWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Db/DbWork.cs`

## Purpose

The database flow does every database task on a customer project: read, update, delete, schema change and applying migrations.

- **The database is reached only from the project's own runner.** Every database step is an agent run there. Tamma's servers never connect to a customer database.
- **Credentials are referenced by name only.** The flow carries the name of a repository secret (`TAMMA_DB_<ENV>` or `TAMMA_DB_<ENV>_RO`). The runner reads the value and hands it to the agent as `TAMMA_DB_CREDENTIAL`. No secret value goes into a plan, an event, an issue comment or a page.
- **Tamma keeps no row backups.** The project's database must have its own backups. Before a write or a migration in staging or prod, the flow checks that a backup from the last 24 hours exists. If not, it stops and files a finding.
- **The agent picks the tools.** The flow names no migration tool or database client. The agent uses what the project already uses.
- **Results are counts, not rows.** Reports carry row counts and short answers, never row values.

## Who starts it

Any dispatch of definition `db` with the inputs below (for example the engine's workflow execute API). No issue-cycle route, debugging route or deployment-pipeline hook starts it yet; see "Not in this version".

## Inputs and outputs

| Input | Meaning |
|---|---|
| `repository` | `owner/name` |
| `tenantId` | Tenant GUID |
| `issueNumber` | The issue the task belongs to (required; approvals and answers are posted there) |
| `issueTitle` | Used for the migration branch name |
| `baseBranch` | Default `main` |
| `environment` | `local`, `dev`, `qa`, `staging` or `prod`. Anything else, or nothing, counts as **prod** |
| `kind` | `read`, `update`, `delete`, `migration` (`schema-change` is the same), or `apply` (apply merged migrations only) |
| `request` | What to do, in words (not needed for `apply`) |
| `credentialName` | Name of the repository secret that holds the connection string. It must belong to the environment: `TAMMA_DB_<ENV>` or the read-only `TAMMA_DB_<ENV>_RO`, with `LOCAL`, `DEV`, `QA`, `STAGING` or `PROD` (for example `TAMMA_DB_PROD_RO`), so a task labelled local can never carry the prod secret |

Outputs: `outcome` (`done`, `denied`, `rejected`, `no_backup`, `needs_human`, `failed`), `detail`, `prNumber`.

## Access table

The gate is `CheckActionGateActivity` on one key per kind and environment. `local` is never gated.

| Kind | Key | Level |
|---|---|---|
| read (any environment) | `effect:db.read` | 10 |
| update, delete | `effect:db.write.{dev,qa,staging,prod}` | 60, 65, 85, 95 |
| migration, apply | `effect:db.migrate.{dev,qa,staging,prod}` | 60, 65, 85, 95 |

- **Denied** stops the run (`DB.ACCESS.DENIED`, outcome `denied`).
- **Automated** runs the step.
- **Requires human**, or a gate that cannot be read, means a person approves before the database is touched. With the default dial, staging writes and migrations need a person.
- **A prod write, migration or apply always waits for a person**, whatever the dial says. Prod reads follow the gate.

## Flow

```
Classify kind and environment; check inputs
  unknown kind -> needs_human; bad input or credential name -> failed
Read repo config (conventions)
Access check (skipped for local)
  denied -> DB.ACCESS.DENIED, stop

READ
  -> (approval if needed)
  -> agent run: developer / query-data, task db-read (read-only; prod: no user-data columns)
  -> post the answer on the issue -> done

UPDATE / DELETE
  -> agent run: developer / query-data, task db-dry-run
       runs the statement in a transaction and rolls it back; reports the statement,
       the row count, the tables and the newest backup
  -> staging / prod: backup from the last 24 h? no -> file a finding (label tamma:db-backup), stop (no_backup)
  -> (approval if needed; the issue comment shows the statement and the row count)
  -> agent run: developer / query-data, task db-write
       commits only if the same number of rows change
       committed with the dry run's count -> done
       otherwise -> failed; a run that times out -> needs_human (state unknown)

MIGRATION
  -> branch (branch-creation, reuse)
  -> agent run: developer / write-migration
       plan, up and down files, round trip (up, down, up) on an empty database
  -> round trip failed -> back to the writer (at most 2 retries)
  -> agent run: senior_developer / review-migration (data-loss review)
       concerns -> back to the writer (at most 2 retries)
  -> pull request -> CI (no debug retries) -> merge approval (a person)
       rejected -> close the PR (rejected)
  -> APPLY (below)

APPLY
  -> agent run: developer / query-data, task db-dry-run (step apply-preflight)
       counts pending migrations; reports the newest backup
  -> nothing pending -> done
  -> staging / prod: recent backup? no -> finding, stop (no_backup)
  -> (approval if needed)
  -> agent run: developer / query-data, task db-apply
       counts again and applies nothing if more migrations are pending than the preflight counted;
       applies with the project's own tool, then checks the schema
       applied exactly the counted migrations and the schema matches -> done; otherwise -> failed
```

## Approving a step

When a person must decide, Tamma comments on the issue: the environment, the step, for a write the statement and the dry run's row count, and an `approvalId` for this request only. The flow then waits with no time limit. When the answer arrives, the backup is checked again; if it is now older than 24 hours, the flow files the finding and stops.

An owner or admin answers with:

```
POST /api/adl/db-approval/resume
{"repository": "owner/name", "issueNumber": 42, "approvalId": "<from the comment>", "decision": "approve" | "reject", "feedback": "optional"}
```

The approver is the signed-in caller, never a field in the body. The route forwards to the engine's `POST /elsa/api/adl/db-approval/resume`. It is governed by the machinery member `effect:db.approval.resume`. Any other decision ends the run as `needs_human`; nothing runs.

The wait is keyed by tenant, repository, issue and approval id, so an answer to an older request on the same issue never approves a newer one.

## The agent's report

Every run returns `.tamma/report.json` (see [Agent Dispatch](Agent-Dispatch)). A run without a readable report counts as failed.

| Step | Report |
|---|---|
| read | `{"rowCount": 12, "answer": "..."}` |
| dry-run | `{"statement": "...", "rowsAffected": 3, "tables": ["t"], "backup": {"found": true, "takenAt": "<ISO 8601>"}}` |
| write | `{"rowsAffected": 3, "committed": true}` |
| write-migration | `{"plan": "...", "files": ["..."], "roundTrip": "pass" \| "fail", "dataLoss": false, "detail": "..."}` |
| review-migration | `{"decision": "approve" \| "concerns", "concerns": ["..."]}` |
| apply-preflight | `{"pending": 2, "backup": {...}}` |
| apply | `{"applied": 2, "schemaMatches": true, "rolledBack": false, "detail": "..."}` |

A missing `dataLoss` counts as data loss. An approval that lists concerns is not an approval.

## Runner

Runner **1.28.0** or later is needed on GitHub; other platforms are refused (`capability_unsupported`). An older runner is refused with `RUNNER_OUTDATED`. The database's address (`name:port`) must be in the variable `TAMMA_ALLOWED_HOSTS`, or the runner refuses the connection.

- `db-read`, `db-dry-run`, `db-write`, `db-apply` and `review-migration` run in the agent's job, whose token can only read and whose checkout keeps no credentials. They hand over no changes, nothing is pushed and no issue comment is posted by the runner.
- `TAMMA_DB_CREDENTIAL` is set only for `db-*` tasks, and only from one of those ten secrets. The workflow lists their names one by one, so the job gets no other repository secret this way.
- `write-migration` runs in the same job; the delivery job pushes its files to the `tamma/` branch. The agent tests the migration on an empty database it starts as itself, with a database program that is on the machine (GitHub's machines have PostgreSQL). There is no Docker. Without such a program it reports `roundTrip: "fail"` and says in `detail` that it was not tried.
- Database steps and `review-migration` never load the branch's `.claude/settings.json` (no repository hooks).
- Result redaction also removes the password part of a connection-string secret on its own. A report that contains it is dropped.

## Roles and actions

| Step | Role / action | Runner task |
|---|---|---|
| Read, dry run, write, preflight, apply | `developer` / `query-data` (prompt `Prompts/developer/query-data.md`) | `db-read`, `db-dry-run`, `db-write`, `db-apply` |
| Write the migration | `developer` / `write-migration` | `write-migration` |
| Data-loss review | `senior_developer` / `review-migration` | `review-migration` |

## Events

| Event | When |
|---|---|
| `DB.TASK.STARTED` | Run start (kind, environment) |
| `DB.ACCESS.DENIED` | The gate denied the step |
| `DB.READ.SUCCESS` / `DB.READ.FAILED` | Read finished |
| `DB.WRITE.DRY_RUN` | Dry run counted (rows, tables, backup found) |
| `DB.WRITE.SUCCESS` / `DB.WRITE.FAILED` | Write finished |
| `DB.APPROVAL.REQUESTED` / `GRANTED` / `REJECTED` | Human approval |
| `DB.BACKUP.MISSING` | No recent backup; finding filed |
| `DB.MIGRATION.PLANNED` / `TESTED` / `REVIEWED` / `APPLIED` / `FAILED` | Migration steps |
| `DB.TASK.COMPLETED` | The run ended (`outcome`, `detail`) |

Events carry counts, the environment and the step. They never carry row values or secret values. A read's answer goes only on the issue.

## Not in this version

- **Starters.** The issue cycle does not yet route `data` / `migration` tasks here, debugging does not start a read, and the deployment pipeline does not call `apply`.
- **Desktop.** The local version (`db.dry_run`, `db.backup`, `db.write`, `db.migration_roundtrip`, `db.apply` cell steps with `await_human` approvals) belongs to TammaDesktop.
- **The dry run is trusted to roll back.** The agent runs it in an explicit transaction with ROLLBACK, but the flow cannot prove that from outside the runner. Use a read-only credential for prod reads.
- **Scope and time limits per task** are passed in the plan as words; the flow sets a 30-minute run limit.
