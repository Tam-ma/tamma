---
title: "Workflow: Release"
---

**Definition ID:** `release`
**Class:** `ReleaseWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ReleaseWorkflow.cs`

## Purpose

Release cuts a release of one repository from the changes merged since the last release. It picks the version, writes the release notes and the changelog, and opens a release pull request. A person merges it on the platform; Tamma never merges a release PR. Then Tamma tags the merge commit, publishes the release and starts the deployment.

The flow sets the steps, the gates and the outcomes. The coding agent picks the files and the tools: it uses whatever the project already uses for its version and its changelog.

## Starting it

- **On command:** `POST /api/releases/start` with `{"repository", "baseBranch", "forceBump"}` (needs workflow-manage rights; the tenant comes from the caller). The API forwards to the engine's internal `/elsa/api/adl/release/start`. One run per repository at a time: a second start while one runs answers `already_running`.
- **On a schedule:** add a tenant schedule (`/api/admin/scheduled-triggers`) with definition id `release`, a cron expression, and input JSON `{"repository":"owner/name","baseBranch":"main"}`. Releases run only on command when no schedule is set.

It never runs after every merge, and the issue cycle never starts it.

## Flow

```
start (command or tenant schedule)
   │
   ▼
collect:  GET /api/v1/git/{owner}/{repo}/release-changes
          (latest release, commits on the base branch since it,
           open tamma:release-blocker issues, red main)
   │   read failed            → RELEASE.RUN.FAILED, end (failed)
   │   no commits             → RELEASE.SKIPPED.NOTHING_NEW, end (nothing_new)
   │   blockers               → RELEASE.RUN.BLOCKED, end (blocked)
   ▼
project_manager / coordinate-release → bump + blockers
   │   unreadable reply                         → RELEASE.RUN.FAILED
   │   blockers                                 → RELEASE.RUN.BLOCKED
   ▼  RELEASE.PLANNED.SUCCESS
tech_writer / write-release-notes → notes
   ▼
create branch tamma/release-vX.Y.Z
   ▼
agent run: tech_writer / update-changelog (GitHub Actions, task "release")
   sets the version, adds the changelog entry, commits and pushes
   │   failed, timed out or no commit → RELEASE.RUN.FAILED
   ▼
open the release PR (notes in the body)   RELEASE.PR.OPENED
   ▼
CI once (ci-with-debug-retry, no debug retry)
   │   failed → RELEASE.RUN.FAILED (needs_human)
   ▼
HUMAN MERGE: wait for a person to merge the PR on the platform (12h SLA)
   │   not merged in time (or closed) → RELEASE.RUN.FAILED (needs_human)
   ▼
action gate: effect:git.release.create
   │   requires a person, denied or unreadable → RELEASE.RUN.BLOCKED (needs_human)
   ▼
tag vX.Y.Z on the merge commit + publish the release   RELEASE.TAGGED.SUCCESS
   ▼
deployment-pipeline with releaseTag   RELEASE.DEPLOY.DISPATCHED
   ▼
outcome released (or deploy_failed)
```

## Version rule

The commits since the last release set the lowest bump:

| Commit | Bump |
|--------|------|
| `type!:` subject, or a `BREAKING CHANGE` line | major |
| `feat:` subject | minor |
| anything else | patch |

`forceBump` and the project_manager can raise the bump, never lower it. The first release is `0.1.0` (or `1.0.0` for a major bump). A last release whose tag is not `vX.Y.Z` (for example an old per-issue `deploy-<sha>` release) counts as no versioned release, so this one is the first.

## Gates

- **Human merge.** A person merges the release PR on the platform. No step in the flow merges it, whatever the autonomy level. To reject a release, close the PR; the run ends `needs_human` when the wait runs out.
- **Action gate.** Publishing the release is outward-facing, so the flow asks the action governance about `effect:git.release.create` (`CheckActionGateActivity`) after the merge and before the tag. Only an automated answer publishes. "Requires a person", "denied" or an unreadable gate ends the run as `needs_human`: the PR has merged, so a person tags and publishes by hand. The API's `POST /releases` route checks the same key again.
- **Deployment.** [Deployment Pipeline](Workflow-Deployment-Pipeline) runs its own dev, staging and production gates. Given `releaseTag`, it cuts no second release. The deployment has no issue, so a gate that asks a person is keyed on the tag: answer it with `POST /api/adl/deploy-approval/resume`, for example `{"repository": "acme/app", "releaseTag": "v1.4.0", "stage": "production", "decision": "approve"}` (see [Answering an approval](Workflow-Deployment-Pipeline#answering-an-approval)). Set `stage` to the stage that is waiting (`dev`, `staging` or `production`). Unanswered, the gate escalates as needing a person after `Deployment:ApprovalEscalationMinutes` (24 hours by default) and keeps waiting. A rejection ends the run `deploy_failed`.

## Roles and actions

| Step | Role / action |
|------|---------------|
| Plan | `project_manager` / `coordinate-release` |
| Notes | `tech_writer` / `write-release-notes` |
| Changelog and version | `tech_writer` / `update-changelog` (agent run) |

No step names a provider.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | Repository (`owner/name`) |
| `baseBranch` | string | Branch releases are cut from. Default `main`. |
| `tenantId` | string | Tenant id. Required. The scheduler adds it. |
| `forceBump` | string | Optional `major`, `minor` or `patch`. Only raises the bump. |

## Outputs

| Output | Values |
|--------|--------|
| `outcome` | `released`, `nothing_new`, `blocked`, `needs_human`, `deploy_failed`, `failed` |
| `version` | e.g. `1.4.0` |
| `prNumber` | the release PR, or 0 |
| `releaseUrl` | the published release page |

## Repo config

The release flow reads `release` from `.tamma/config.json` and passes it to the agent as a hint, for example `{"versionFiles": ["package.json"], "changelog": "CHANGELOG.md"}`. Without it, the agent finds the files itself.

A repo whose config has a `release` section uses this flow for its releases. Its per-issue deploys then cut no release of their own (the [Single Issue Cycle](Workflow-Single-Issue-Cycle) passes `skipRelease` to the deployment pipeline).

## Events

| Event | When | Data |
|-------|------|------|
| `RELEASE.RUN.STARTED` | The run starts | `baseBranch`, `trigger`, `forceBump` |
| `RELEASE.SKIPPED.NOTHING_NEW` | No commits since the last release | `lastTag` |
| `RELEASE.PLANNED.SUCCESS` | Version planned | `bump`, `ruleBump`, `lastTag`, `changeCount` |
| `RELEASE.PR.OPENED` | Release PR opened | `prNumber`, `prUrl`, `branch` |
| `RELEASE.TAGGED.SUCCESS` | Tag and release created | `tag`, `mergeSha`, `releaseUrl` |
| `RELEASE.DEPLOY.DISPATCHED` | Deployment started | `tag`, `mergeSha` |
| `RELEASE.RUN.BLOCKED` | A blocker, or the action gate did not allow the release | `reason`, `blockers`, `gateOutcome`, `authorizationId` |
| `RELEASE.RUN.FAILED` | Any failure | `reason`, `prNumber` |
| `GIT.RELEASE_CHANGES_READ.SUCCESS` / `.FAILED` | The API's starting read | `lastTag`, `commitCount`, `blockerCount` |

Every event carries `repository` and, once planned, `version` in its tags.

## Platform support

The starting read needs the latest release, commit listing and issue listing. GitHub has all three. Other platforms answer "unsupported" and the run fails.

## Not included

- Commits are read since the last release's publish time, one page from the platform.
- No retry of an unreadable plan reply, and no automatic fix of a failing release CI.
- A `/tamma release` issue comment does not start a run yet.
- A closed (rejected) release PR is noticed only when the merge wait runs out.
- The `release.schedule` key in `.tamma/config.json` is not read. The schedule is a tenant schedule.

---

_See also: [Deployment Pipeline](Workflow-Deployment-Pipeline) · [Workflows](Workflows)_
