# Workflow: Update Issue Status

| | |
|---|---|
| **Definition ID** | `update-issue-status` |
| **Class** | `UpdateIssueStatusWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/UpdateIssueStatusWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) waits for issue delivery and closure (`SingleIssueCycleWorkflow.cs:283,1654,1672,1715`). Routine status notes from it and [Merge Approval](Workflow-Merge-Approval) are fire and forget. |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

Posts a status update for a work item. For a Git issue it posts a comment and adds or removes labels, with an optional link to a merged pull request. It can also close a Git issue. For a Tamma tracker item it changes the item's status.

## Steps

1. **Read Inputs** (line 71).
2. **Is Tracker Work Item?** (line 97). `workItemSource = tracker` → step 3, else step 4.
3. **Update Work Item** (line 105, `UpdateWorkItemStatusActivity`). Sets `targetStatus` on the tracker item through the Tamma API. It only changes status when the project's automation mode is `auto`; otherwise, or when the item already has that status, it does nothing and still reports `Updated` (`apps/tamma-elsa/src/Tamma.Activities/ADL/UpdateWorkItemStatusActivity.cs:20`).
4. **Update Issue** (line 122, `UpdateIssueStatusActivity`). Calls `PATCH /api/v1/git/{repo}/issues/{n}` through the Tamma API with the message, labels and PR link.
5. `Updated` → **ISSUE_STATUS.UPDATED.SUCCESS** (line 142) → success outputs → finish.
6. `Failed` → failure outputs (line 170) → **ISSUE_STATUS.UPDATED.FAILED** (line 185) → finish.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `issueNumber` | int | Issue number |
| `message` | string | Comment body |
| `addLabels`, `removeLabels` | string[] | Optional label changes |
| `prNumber`, `prUrl` | | Optional merged PR to link |
| `tenantId` | string | Tenant scope |
| `closeIssue` | bool | Close the Git issue and check the result. Defaults to false. |
| `workItemSource` | string | `tracker` for a Tamma tracker item |
| `workItemKey` | string | Tracker item key |
| `targetStatus` | string | Tracker status to set |

## Outputs

| Output | When | Description |
|--------|------|-------------|
| `success` | always | `true` on `Updated` |
| `issueNumber` | success | Issue number |
| `errorCode`, `exitReason` | failure | Why it failed |

## Dispatches

None.

## Events

| Event | When |
|-------|------|
| `ISSUE_STATUS.UPDATED.SUCCESS` | Update applied (or a tracker no-op). Data: message (first 280 chars), labels, PR number, duration. |
| `ISSUE_STATUS.UPDATED.FAILED` | Update failed. Data: error code, error, duration. |

## Known gaps

- The fire-and-forget notification helpers omit `tenantId`. The awaited issue deliveries pass it and check the result.

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Merge Approval](Workflow-Merge-Approval) · [Workflows](Workflows)_
