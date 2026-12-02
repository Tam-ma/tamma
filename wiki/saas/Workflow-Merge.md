# Workflow: Merge

| | |
|---|---|
| **Definition ID** | `merge` |
| **Class** | `MergeWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/MergeWorkflow.cs` |
| **Started by** | [Merge Approval](Workflow-Merge-Approval) on a `merge` decision (`MergeApprovalWorkflow.cs:183`), waits for completion |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

Merges an approved pull request and attempts to delete the branch. It closes the issue when requested. The single issue cycle leaves closing until after deployment. A merge with a failed follow-up can report success with `partial = true`.

## Steps

1. **Read Inputs** (line 89). `mergeStrategy` is `merge`, `squash` or `rebase`; default `squash` (`apps/tamma-elsa/src/Tamma.Activities/ADL/MergePullRequestActivity.cs:69`).
2. **Merge PR** (line 113, `MergePullRequestActivity`). Outcomes: `Merged`, `MergedWithWarnings`, `Error`.
3. `Merged` or `MergedWithWarnings` → **MERGE.SUCCESS** (line 136) → **ISSUE.CLOSED.SUCCESS/FAILED** (line 153) → **BRANCH.DELETED.SUCCESS/FAILED** (line 171) → success outputs.
4. `Error` → failure outputs (line 212) → **MERGE.FAILED** (line 226).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `prNumber` | int | PR to merge |
| `issueNumber` | int | Issue to close |
| `branchName` | string | Branch to delete |
| `mergeStrategy` | string | Optional; default `squash` |
| `closeAssociatedIssue` | bool | Defaults to true. The issue cycle passes false. |
| `expectedHeadSha` | string | Optional commit checked against the PR head immediately before merge. |
| `tenantId` | string | Tenant scope for events (see gap below) |

## Outputs

| Output | Description |
|--------|-------------|
| `success` | `true` when the PR was merged |
| `partial` | `true` when merged with warnings |
| `mergeSha` | Merge commit |
| `mergeStrategy` | Strategy used |
| `issueClosed`, `branchDeleted` | Follow-up results |
| `failureCode`, `failureReason` | On failure |

## Dispatches

None.

## Events

`MERGE.SUCCESS`, `MERGE.FAILED`, `ISSUE.CLOSED.SUCCESS/FAILED`, `BRANCH.DELETED.SUCCESS/FAILED`, and `PR.MERGE.STARTED/COMPLETED/FAILED` from the merge activity.

## Known gaps

- [Merge Approval](Workflow-Merge-Approval) passes `tenantId` to the workflow. The workflow uses it in events but does not pass it into `MergePullRequestActivity` (line 116).

---

_See also: [Merge Approval](Workflow-Merge-Approval) · [Deployment Pipeline](Workflow-Deployment-Pipeline) · [Workflows](Workflows)_
