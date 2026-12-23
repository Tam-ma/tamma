---
title: "Workflow: Branch Sync"
---

**Definition ID:** `branch-sync`
**Class:** `BranchSyncWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/BranchSyncWorkflow.cs`

## Purpose

Branch Sync brings a Tamma pull request branch up to date with its base branch and resolves merge conflicts. It reports one `outcome` the caller routes on:

| Outcome | Meaning |
|---|---|
| `up_to_date` | Nothing to do. |
| `updated` | The platform merged the base into the branch. No conflicts. |
| `resolved` | An agent resolved the conflicts and pushed a merge commit. |
| `needs_human` | A person must take over. Tamma comments on the pull request with the reason. |

It also outputs `changed` (true for `updated` and `resolved`) and `detail`.

## Where it runs

1. **[Single Issue Cycle](Workflow-Single-Issue-Cycle)**, after the last task and before the CI gate. CI runs next anyway, so the cycle passes `reTest = false`.
2. **[Merge Approval](Workflow-Merge-Approval)**, when a person picks **Merge**. If the branch changed, nothing is merged: the gate reports `synced` and the cycle scans and reviews the new commit, then asks the person again. It runs CI before the second scan and review. Another head change goes to a person.
3. **A push to a base branch** (GitHub `push` webhook). Branch Sync starts for confirmed conflicts on open, non-draft pull requests opened by Tamma from a same-repository `tamma/` or `adl/` branch. It runs with `conflictsOnly = true` and `reTest = true`.

## Flow

```
Read repo config (.tamma/config.json: conventions, branchUpdate)
  -> Sync Branch (API: POST /api/v1/git/{owner}/{repo}/pull-requests/{n}/sync)
     |-- UpToDate -> outcome = up_to_date
     |-- Updated  -> outcome = updated -> Run CI again?
     |-- Error    -> needs_human
     '-- Conflict -> render developer/resolve-conflicts prompt
                     -> agent run (task resolve-conflicts, runner 1.4.0+)
                     -> Sync Branch again
                        |-- clean    -> outcome = resolved -> Run CI again?
                        '-- conflict -> needs_human
Run CI again? (reTest)
  |-- no  -> done
  '-- yes -> CI with Debug Retry -> passed? done : needs_human
needs_human -> comment on the pull request -> done
```

## How the branch is updated

- **Default: merge the base into the branch.** The API calls the platform's update-branch operation (GitHub: `PUT /pulls/{n}/update-branch`).
- **Rebase** only when the repo config sets `"branchUpdate": "rebase"` **and** GitHub verifies the full commit range and its Tamma bot authorship. Otherwise it merges.
- The API updates a branch only when the platform says it must (GitHub `mergeable_state = behind`, which GitHub reports only when branch protection requires an up-to-date branch). `dirty` is a conflict.
- Conflicts are always resolved by merging the base in, never by rebasing.

## Conflict resolution

The `developer/resolve-conflicts` action runs on the GitHub Actions runner (`task: resolve-conflicts`). The runner merges the base in, lists the conflicted files and starts the agent. The agent writes `.tamma/conflicts.json`, marking each file `resolved` or `unsure`.

The run fails, and the branch goes to a person, when:

- any file is marked `unsure`;
- any conflict markers are left;
- both branches changed the same file in `.github/workflows` (GitHub refuses that push, and the error says so);
- a file without a conflict is not exactly what the merge gives;
- the conflict is in a database migration or in CI, infrastructure or deploy config (the runner stops before starting the agent, and the delivery job checks it again).

Only GitHub supports this today. On other platforms the sync call answers `capability_unsupported` and the branch goes to a person.

## Events

`BRANCH.SYNC.CHECKED`, `BRANCH.SYNC.UPDATED.SUCCESS` / `.FAILED`, `BRANCH.CONFLICT.DETECTED`, `BRANCH.CONFLICT.RESOLVED.SUCCESS` / `.FAILED`, `BRANCH.SYNC.ESCALATED`. The API emits `GIT.BRANCH_SYNC.SUCCESS` / `.FAILED`.
