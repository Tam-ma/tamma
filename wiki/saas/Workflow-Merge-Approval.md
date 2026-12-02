# Workflow: Merge Approval

| | |
|---|---|
| **Definition ID** | `merge-approval` |
| **Class** | `MergeApprovalWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/MergeApprovalWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:1116`), waits for completion |
| **Waits** | `WaitForMergeApprovalActivity` for a human decision. Timeout `Adl:MergeApprovalTimeoutMinutes`, default 1440 (24 hours). |

Line references without a path point into the source file above.

## Purpose

The human gate before a merge. A person chooses `merge`, `test` or `reject`. On `merge` this workflow runs the real [Merge](Workflow-Merge); on `test` it runs CI again and asks again.

## Steps

1. **Default Outcome** (line 118). Sets `outcome = escalated` first, so a crash never looks like approval.
2. **Read Inputs** (line 129).
3. **Wait Merge Approval** (line 150). Suspends on the bookmark `adl-merge-approval-{tenant}-{repo}-{issue}-{pr}`. The decision comes in through `POST /elsa/api/adl/merge-approval/resume` with `decision`, `feedback`, `approver` (`apps/tamma-elsa/src/Tamma.ElsaServer/Program.cs:605`).
4. By outcome:
   - `Merge` → **MERGE.REQUESTED** (line 169) → **Dispatch Merge** (line 175, [Merge](Workflow-Merge), waits). Success → **MERGE_APPROVAL.DECISION.MERGED** → `outcome = merge`. Failure → `MERGE.FAILED` → escalate.
   - `Test` → **MERGE_APPROVAL.DECISION.TEST** → count the round. Under 3 rounds (line 105) → **MERGE_APPROVAL.TEST_REQUESTED** → **Dispatch Testing** (line 271, [CI With Debug Retry](Workflow-CI-With-Debug-Retry), waits) → back to step 3. At 3 rounds → escalate.
   - `Reject` → **MERGE_APPROVAL.DECISION.REJECTED** → label the issue `tamma-rejected` → `outcome = reject`.
   - `Invalid` → **MERGE_APPROVAL.DECISION.INVALID** → escalate.
   - `TimedOut` → escalate.
5. **Escalate**: **MERGE_APPROVAL.ESCALATED** (line 315), a note on the issue, `outcome = escalated`.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `prNumber`, `prUrl` | | The pull request |
| `branchName` | string | PR branch |
| `issueNumber` | int | Linked issue |
| `breakingChange` | bool | Shown to the approver |
| `tenantId` | string | Tenant scope; part of the bookmark name |

## Outputs

| Output | Description |
|--------|-------------|
| `outcome` | `merge`, `reject` or `escalated` |
| `decision`, `feedback`, `approver` | From the human decision |

## Dispatches

| Child | When | Waits |
|-------|------|-------|
| [Merge](Workflow-Merge) | `merge` decision | Yes |
| [CI With Debug Retry](Workflow-CI-With-Debug-Retry) | `test` decision | Yes |
| [Update Issue Status](Workflow-Update-Issue-Status) | Reject and escalate notes | No |

## Events

`MERGE.REQUESTED`, `MERGE.FAILED`, `MERGE_APPROVAL.DECISION.MERGED`, `.DECISION.TEST`, `.DECISION.REJECTED`, `.DECISION.INVALID`, `MERGE_APPROVAL.TEST_REQUESTED`, `MERGE_APPROVAL.ESCALATED`.

## Known gaps

- **Dispatch Merge** passes no `tenantId` (line 175), so the merge runs without the tenant.
- The issue notes carry no `tenantId`. See [Update Issue Status](Workflow-Update-Issue-Status#known-gaps).

---

_See also: [Merge](Workflow-Merge) · [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Workflows](Workflows)_
