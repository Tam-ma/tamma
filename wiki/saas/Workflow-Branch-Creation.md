# Workflow: Branch Creation

| | |
|---|---|
| **Definition ID** | `branch-creation` |
| **Class** | `BranchCreationWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/BranchCreationWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:779`), waits for completion |
| **Waits** | None. It runs straight through. |

Line references without a path point into the source file above.

## Purpose

Creates the feature branch for one issue on the Git platform. The base branch and the conflict strategy can be set by the caller. A failure takes its own path, so a caller never gets a branch name when no branch was made.

Branch names are `tamma/{issueNumber}-{title-slug}` (for example `tamma/42-add-oauth-login`). Branches made before this used `adl/`; Tamma still recognises those. [Branch Cleanup](Workflow-Branch-Cleanup) deletes Tamma branches that are no longer needed.

## Steps

1. **Read Inputs** (line 71). Reads the inputs. When `issueTitle` is empty, it takes the title from `workItemJson` (`title`, `Title`, `name` or `Name`). Defaults: `baseBranch` = `main`, `conflictStrategy` = `suffix`.
2. **Create Branch** (line 101, `CreateBranchActivity`). Builds a candidate name from the issue number and title, then asks the Tamma API to create it. The API resolves name conflicts with the chosen strategy (`suffix`, `timestamp`, `reuse` or `abort`; `reuse` uses an existing branch as it is). Outcomes: `Created` or `Error`.
3. **Created** → **Emit BRANCH.CREATED.SUCCESS** (line 120) → **Success Outputs** (line 133) → finish.
4. **Error** → **Failure Outputs** (line 151) → **Emit BRANCH.CREATED.FAILED** (line 167) → finish (line 205).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `issueTitle` | string | Optional. Used for the branch name. |
| `workItemJson` | string | Optional. Title source when `issueTitle` is empty. |
| `baseBranch` | string | Optional. Default `main`. |
| `conflictStrategy` | string | Optional. `suffix` (default), `timestamp`, `reuse` (Dependency Updates) or `abort`. |
| `tenantId` | string | Optional. Tenant scope for the events. |

## Outputs

| Output | When | Description |
|--------|------|-------------|
| `success` | always | `true` only on the `Created` path |
| `branchName` | always | The branch name; empty on failure |
| `baseSha` | success | SHA the branch was cut from |
| `baseBranch` | success | Base branch used |
| `conflictResolved` | success | `true` when an existing branch forced a new name |
| `errorCode` | failure | Error class from the API, or `branch-creation-failed` |
| `exitReason` | failure | Human-readable reason, or `branch-creation-failed` |

## Dispatches

None.

## Events

| Event | When |
|-------|------|
| `BRANCH.CREATED.SUCCESS` | Branch created or reused. Data: final name, base branch, base SHA, conflict flag, duration. |
| `BRANCH.CREATED.FAILED` | API returned an error. Data: error code, error (first 280 chars), base branch, duration. |

## Known gaps

- `tenantId` is read (line 89) but not passed to `CreateBranchActivity.TenantId` (line 101). The activity calls the API with no tenant (`apps/tamma-elsa/src/Tamma.Activities/ADL/CreateBranchActivity.cs:114`), so a tenant's own Git credentials are not used for this call.
- Single Issue Cycle does not pass `issueTitle` or `conflictStrategy`. The title comes from `workItemJson` and the strategy is always `suffix`.

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Pull Request](Workflow-Pull-Request) · [Branch Cleanup](Workflow-Branch-Cleanup) · [Workflows](Workflows)_
