# Workflow: Update Issue Status

| | |
|---|---|
| **Definition ID** | `update-issue-status` |
| **Class** | `UpdateIssueStatusWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/UpdateIssueStatusWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:1968` for status notes, `:272` for question answers) and [Merge Approval](Workflow-Merge-Approval) (`MergeApprovalWorkflow.cs:489`). All fire and forget. |
| **Waits** | None |

Line references without a path point into the source file above.

## Purpose

Posts a status update for a work item. For a Git issue it posts a comment and adds or removes labels, with an optional link to a merged pull request. For a Tamma tracker item it changes the item's status.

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

- No caller passes `tenantId`, so the API call and the events have no tenant.
- Single Issue Cycle passes `closeIssue = true` when it answers a question issue (`SingleIssueCycleWorkflow.cs:280`). This workflow has no such input, so the issue stays open.
- Callers do not wait, so a failure is only visible in the events.

---

_See also: [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Merge Approval](Workflow-Merge-Approval) · [Workflows](Workflows)_
