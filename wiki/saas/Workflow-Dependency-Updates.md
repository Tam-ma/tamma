---
title: "Workflow: Dependency Updates"
---

**Definition ID:** `dependency-updates`
**Class:** `DependencyUpdatesWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DependencyUpdatesWorkflow.cs`
**Rules:** `apps/tamma-elsa/src/Tamma.Core/Dependencies/DependencyUpdates.cs`

## Purpose

Dependency Updates keeps a repository's dependencies current. It finds updates and security advisories, groups them, applies and tests each group, and opens one pull request. A person approves the merge.

- **A critical CVE gets its own pull request right away.** Every other run adds to the one open dependency pull request of the repo.
- **Major versions never go in silently.** The security role reviews each one first.
- **Dependabot's own pull requests are left alone.** Tamma only reads Dependabot alerts.
- **The agent picks the tools.** The flow names no package manager. The agent uses what the project already uses.

## Who starts it

| Starter | Mode | What it does |
|---|---|---|
| A tenant schedule (`TenantScheduledTriggerService`, weekly by default; `input_json` = `{"repository":"owner/name"}`) | `scheduled` | Every dependency of the repo |
| [Issue Triage](Workflow-Issue-Triage), for Dependabot alerts | `security` | One run per critical alert (its own pull request), and one run for all other alerts together |

CodeQL alerts stay in triage: they are code findings, not dependency updates.

## Inputs and outputs

| Input | Meaning |
|---|---|
| `repository` | `owner/name` |
| `tenantId` | Tenant GUID |
| `baseBranch` | Default `main` |
| `mode` | `scheduled` or `security` |
| `alertsJson` | Dependabot alerts (`package`, `currentVersion`, `fixVersion`, `cve`, `severity`); a run is critical when any alert is critical |

Outputs: `outcome` (`nothing-to-do`, `issues-filed`, `merged`, `rejected`, `needs-human`, `failed`), `issueNumber`, `prNumber`, `detail`.

## Flow

```
Read repo config (.tamma/config.json)
  -> tracking issue (create-issues; found again by its title)
       scheduled / non-critical: "Dependency updates"
       critical: "Security update: <package> (<CVE>)"
  -> branch (branch-creation, conflictStrategy reuse): tamma/<issue>-<title>, reused while it exists
  -> SCAN: agent run, security / audit-dependencies, task deps-scan
       reads only; writes .tamma/report.json (candidates + a verdict per major)
       no readable report -> failed
  -> GROUP (pure code): [security fixes] [patch + minor] [each accepted major alone]
       major verdict include -> its own group (a security major joins the security fixes)
       skip -> left out and listed on the PR
       needs-work or no readable verdict -> issue, label tamma:deps-major
       critical run: security fixes only
       nothing at all -> DEPS.UPDATE.NOTHING_TO_DO, done
  -> APPLY: agent run, developer / update-dependencies, task deps-apply
       each group in order; build + test after each; a failing group is reverted
       writes .tamma/report.json (applied true/false per group)
       no readable report -> failed
  -> file issues: majors that need work; one issue when every group failed
       create-issues fails -> failed
  -> every group failed -> done (issues-filed)
  -> pull request (pull-request), label tamma:deps; Tamma posts what went in
  -> CI (ci-with-debug-retry, no debug retries)
       not passed (failed, or the platform cannot run CI) -> comment on the PR,
         DEPS.UPDATE.ESCALATED, a person takes over
  -> HUMAN GATE (merge-approval)
       merge -> merged; the platform closes the alerts
       reject -> the PR is closed (if closing fails: needs-human)
```

**One open dependency pull request per repo.** Scheduled and non-critical runs share the "Dependency updates" issue, so they share its branch and pull request. A new run adds to the open pull request. The tracking issue stays open between runs. A critical run's issue closes when its pull request merges.

## The agent's report

The two agent runs return structured data through `.tamma/report.json`. The runner passes it back as `report` in `result.json`, only from a successful run and only when it is one JSON object of at most 64 KB. `WaitForAgentRunActivity` exposes it as `ReportJson`. A run without a readable report counts as failed (fail closed).

Scan report:

```json
{"candidates":[{"package":"react","ecosystem":"npm","from":"17.0.2","to":"18.2.0","kind":"major",
  "cve":null,"severity":null,"verdict":"needs-work","reason":"...","breakingChanges":["..."]}]}
```

Apply report:

```json
{"groups":[{"name":"security fixes","applied":true},{"name":"patch and minor updates","applied":false,"reason":"tests failed"}]}
```

A planned group that the apply report does not mark `applied: true` counts as failed.

Runner 1.26.0 or later is needed. The `deps-scan` run only reads: its checkout keeps no credentials and nothing it changes is pushed. A report that contains a runner secret anywhere is dropped.

## Roles and actions

| Step | Role / action | Runner task |
|---|---|---|
| Scan and major review | `security` / `audit-dependencies` (prompt `Prompts/security/audit-dependencies.md`) | `deps-scan` |
| Apply and test | `developer` / `update-dependencies` | `deps-apply` |
| Pull request body | `tech_writer` / `summarize-changes` (inside [Pull Request](Workflow-Pull-Request)) | — |

## Events

| Event | When |
|---|---|
| `DEPS.UPDATE.STARTED` | Run start (`mode`, `critical`, alert count) |
| `DEPS.MAJOR.REVIEWED` | After the scan (reviewed, included, skipped, needs-work counts) |
| `DEPS.UPDATE.NOTHING_TO_DO` | Nothing to update |
| `DEPS.GROUP.FAILED` | One or more groups were reverted |
| `DEPS.ISSUE.FILED` | Issues filed |
| `DEPS.PR.OPENED` | Pull request opened or refreshed |
| `DEPS.UPDATE.ESCALATED` | CI failed on the pull request |
| `DEPS.UPDATE.COMPLETED` | The gate decided (`outcome`) |
| `DEPS.UPDATE.FAILED` | A step failed (`detail`) |

Every event is tagged with the repository, the tracking issue and the pull request.

## Labels

- `tamma:deps` — the tracking issue and the pull request.
- `tamma:deps-major` — a major version that needs work. It is a normal issue: triage picks it up.

## Not in this version

- The `.tamma/config.json` `deps` block (`ignore`) is read by the agent, not by the flow.
- A rejected pull request is closed. The same versions can come back on the next run.
- The Desktop version (local scan and apply, `await_human` for the merge) is not built yet.
