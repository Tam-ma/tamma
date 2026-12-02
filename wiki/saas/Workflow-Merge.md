# Workflow: Merge

| | |
|---|---|
| **Definition ID** | `merge` |
| **Class** | `MergeWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/MergeWorkflow.cs` |
| **Started by** | [Merge Approval](Workflow-Merge-Approval) on a `merge` decision (`MergeApprovalWorkflow.cs:175`), waits for completion |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

Merges an approved pull request, closes the linked issue and deletes the branch. Success means the merge happened; a merge whose issue close failed is still a success, marked `partial`.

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
| `tenantId` | string | Tenant scope (see gaps) |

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

- `tenantId` is read but not passed to `MergePullRequestActivity` (line 113), and [Merge Approval](Workflow-Merge-Approval) does not send one anyway.

---

_See also: [Merge Approval](Workflow-Merge-Approval) · [Deployment Pipeline](Workflow-Deployment-Pipeline) · [Workflows](Workflows)_
