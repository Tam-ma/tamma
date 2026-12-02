---
title: "Workflow: Branch Cleanup"
---

**Definition ID:** `branch-cleanup`
**Class:** `BranchCleanupWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/BranchCleanupWorkflow.cs`

## Purpose

Branch Cleanup deletes the branches Tamma made in a repository once they are no longer needed. It never touches a branch a person worked on. It uses fixed rules and makes no model calls.

## Which branches

Only Tamma branches:

- `tamma/…` — the prefix Tamma uses for every new branch (see [Branch Creation](Workflow-Branch-Creation)).
- `adl/…` — the prefix Tamma used before. These are still recognised.

Any other branch is ignored.

## Rules

For each Tamma branch, the first rule that matches wins.

| # | Situation | Result |
|---|-----------|--------|
| 1 | Protected, or the repo's default branch | Keep |
| 2 | Any fact could not be read (unsure) | Keep |
| 3 | A person committed to it | Keep |
| 4 | It has an open PR | Keep |
| 5 | A running flow uses it, or that could not be checked | Keep |
| 6 | Its PR has merged | **Delete** |
| 7 | Its PR was closed without merging more than 7 days ago | **Delete** |
| 8 | Its PR was closed within the last 7 days | Keep |
| 9 | No PR, and no commit in the last 30 days | **Delete** |
| 10 | No PR, with a commit in the last 30 days | Keep |

How each fact is read:

- **A person committed:** any commit on the branch that is not on the default branch whose author name does not end in `[bot]`. If the platform cannot list every such commit (GitHub lists at most 250), the branch is kept. Tamma's agent commits as `tamma-agent[bot]`, and commits made through a GitHub App are authored as `<app>[bot]`. An empty author name counts as a person.
- **Closed time:** the PR's close time. If the platform does not give one, its last update time is used, which can only delay a delete.
- **Last commit:** the time of the newest commit on the branch.
- **Running flow:** a running Elsa flow uses a branch when one of its inputs is the branch name, or when it runs on the same repository for the issue number in the branch name (`tamma/42-…` → issue 42). If the branch name has no issue number and an issue flow runs on that repository, the branch is kept. An issue cycle's repository and issue number are also read from what the cycle stores about itself; if a running cycle has not stored them yet, every branch is kept that run.

## Flow

```
start (tenant schedule, or by hand)
   │
   ▼
scan:  GET /api/v1/git/{owner}/{repo}/branch-cleanup-scan
       (Tamma branches + PRs + own-commit authors + newest commit)
   │   failed → BRANCH.CLEANUP.FAILED, end
   ▼
read running flows (Elsa instance store)
   │   failed → treat every branch as in use (nothing deleted)
   ▼
apply the rules to each branch
   │
   ▼
delete:  DELETE /api/v1/git/{owner}/{repo}/branches?branch=…
         (governed by the access table; a failed delete is counted
          and retried on the next run)
   │
   ▼
BRANCH.CLEANUP.COMPLETED (counts only)
```

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | Repository (`owner/name`) |
| `tenantId` | string | Tenant id. The scheduler adds it. |

## Starting it

Add a tenant schedule (`/api/admin/scheduled-triggers`) with definition id `branch-cleanup`, a cron expression (weekly is enough), and input JSON `{"repository":"owner/name"}`. One schedule per repository. It can also be started by hand with the same inputs.

## Events

Events carry counts only, never branch names.

| Event | When | Data |
|-------|------|------|
| `BRANCH.CLEANUP.STARTED` | The run starts | — |
| `BRANCH.CLEANUP.COMPLETED` | The run ends | `scanned`, `deleted`, `kept`, `deleteFailed`, `runningFlowCheck`, `keptBy` and `deleteBy` (counts per rule) |
| `BRANCH.CLEANUP.FAILED` | Bad input or the scan failed | `reason` |
| `GIT.BRANCH_CLEANUP_SCAN.SUCCESS` / `.FAILED` | The API scan | `branchCount`, `incompleteCount` |

Each delete also writes the standard git audit event (`GIT.BRANCH_DELETED.SUCCESS` / `.FAILED`), like every other git write.

## Platform support

The scan needs two platform reads: PRs for a branch (any state) and the branch's own commits. GitHub has both. Other platforms answer "unsupported", so every branch is marked unsure and kept.

## Not included

- A guard against a person pushing to a branch in the seconds between the scan and its delete.
- Finding a person's commits after the PR was merged with a merge commit (Tamma squash-merges, so its branches keep their own commits).

- Desktop worktree pruning. That runs in Tamma Desktop, not in this repo.
- Per-repo settings for the 7 and 30 day limits. They are fixed.

---

_See also: [Branch Creation](Workflow-Branch-Creation) · [Merge](Workflow-Merge) · [Workflows](Workflows)_
