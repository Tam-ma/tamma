---
title: "Workflow: Merge Approval"
---

**Definition ID:** `merge-approval`
**Class:** `MergeApprovalWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/MergeApprovalWorkflow.cs`

## Purpose

The Merge Approval workflow is the human gate before a merge. It waits on a bookmark until a person decides **merge**, **test** or **reject**, and then acts on that decision: it dispatches the real [Merge](Workflow-Merge) workflow, re-runs CI, or rejects. It reports one `outcome` that the caller routes on.

## Flow

```
Read Inputs -> Wait Merge Approval (bookmark: a person decides)
   |-- Merge   -> Emit MERGE.REQUESTED -> Branch Sync (waits, re-runs CI if it changed the branch)
   |              |-- changed, or the head moved from the judged commit -> outcome = "synced"
   |              |-- needs a person -> escalate -> outcome = "escalated"
   |              '-- up to date -> Dispatch Merge (waits) -> Merge Succeeded?
   |                |-- yes -> outcome = "merge"
   |                '-- no  -> Emit MERGE.FAILED -> Refused: Head Moved?
   |                             |-- yes -> outcome = "stale"
   |                             '-- no  -> escalate -> outcome = "escalated"
   |-- Test    -> re-run CI (ci-with-debug-retry), then back to the gate.
   |              After 3 test rounds -> escalate -> outcome = "escalated"
   |-- Reject  -> Notify -> outcome = "reject"
   |-- Invalid -> escalate -> outcome = "escalated"
   '-- TimedOut (no decision within the approval time limit) -> escalate -> outcome = "escalated"
```

## Branch sync before the merge

When a person picks **Merge**, the gate first runs [Branch Sync](Workflow-Branch-Sync). If the branch was already up to date and still at the judged commit, the merge goes ahead. If the sync changed the branch, nothing is merged: the gate reports `synced`. The [Single Issue Cycle](Workflow-Single-Issue-Cycle) then runs CI, scans and reviews the new commit, and opens this gate again once, so a person always approves the commit that is merged. If the sync needs a person (unsure conflict, failed CI), the gate escalates.

The caller passes `baseBranch` and `workItemJson` for the sync.

## The head check before the merge

The caller passes `expectedHeadSha`: the commit the [Security Scan](Workflow-Security-Scan) and the [Code Review Panel](Workflow-Code-Review-Panel) judged. The gate hands it to the Merge workflow, which sends it with the merge request.

Right before it merges, the Tamma API reads the head of the pull request branch:

- If the head is still that commit, the merge goes ahead. On GitHub the merge call also carries the commit, so GitHub itself refuses the merge if the branch moved in between.
- If the head is a different commit, or cannot be read, nothing is merged. The merge fails with the code `HEAD_MOVED`.

The gate reports a `HEAD_MOVED` refusal as `outcome = "stale"`, not as `escalated`: nothing is broken, but the scan and the review are for a commit the branch is no longer at. The [Single Issue Cycle](Workflow-Single-Issue-Cycle) then hands the issue to a person.

When `expectedHeadSha` is empty (nothing was judged for a commit), the merge has no such condition.

## Outcomes

| `outcome` | Meaning |
|-----------|---------|
| `merge` | A person chose merge and the merge succeeded |
| `reject` | A person rejected the pull request |
| `stale` | A person chose merge, but the branch moved after it was scanned and reviewed. Nothing was merged |
| `synced` | A person chose merge, and branch sync changed the branch (or found it moved). Nothing was merged; the caller re-judges the new commit and asks again |
| `escalated` | The merge failed for another reason, the decision was invalid, nobody decided in time, or the test loop hit its limit. Also the value when the gate returns nothing readable |

The workflow sets `outcome = "escalated"` before anything else runs, so a fault inside the gate can never read as a merge.

## Bookmark

| Bookmark | Activity | Waits for | Outcomes |
|----------|----------|-----------|----------|
| Merge approval | `WaitForMergeApprovalActivity` | A person's decision | Merge, Test, Reject, Invalid, TimedOut |

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | Repository in `owner/repo` form |
| `prNumber` | int | Pull request number |
| `branchName` | string | The pull request branch |
| `issueNumber` | int | Issue number |
| `prUrl` | string | Pull request URL |
| `tenantId` | string | Owning tenant |
| `expectedHeadSha` | string | The commit that was scanned and reviewed. The merge happens only if the branch is still at it. Empty means no condition |
| `baseBranch` | string | The pull request's base branch, for branch sync |
| `workItemJson` | string | The issue, for the conflict-resolution prompt |
| `closeAssociatedIssue` | bool | Whether the merge closes the issue. The Single Issue Cycle passes `false` and closes the issue itself after deploying |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `outcome` | string | `merge`, `reject`, `stale`, `synced` or `escalated` |
| `decision` | string | The person's decision |
| `feedback` | string | The person's feedback text |
| `approver` | string | Who decided |

---

_See also: [Merge](Workflow-Merge) | [Security Scan](Workflow-Security-Scan) | [Code Review Panel](Workflow-Code-Review-Panel) | [Single Issue Cycle](Workflow-Single-Issue-Cycle) | [Workflows Index](Workflows)_
