# Workflow: Review Fix

| | |
|---|---|
| **Definition ID** | `review-fix` |
| **Class** | `ReviewFixWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/ReviewFixWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Only on its [LLM Call](Workflow-LLM-Call) child |

Line references without a path point into the source file above.

## Purpose

Reads a PR's review comments, picks the actionable ones, asks an LLM for fixes and applies them. `success` starts as `false` (line 145) and is set `true` only on a real success path.

## Steps

1. **Default Outcome** (line 145): `success = false`. **Read Inputs** (line 156).
2. **Analyze Review** (line 175). `Done` → `REVIEW_FIX.ANALYZED.SUCCESS`; `Error` → `REVIEW_FIX.ANALYZED.FAILED` → failure.
3. **Has actionable comments?** (line 132). No → success with `hasComments = false`.
4. Iteration + 1 (line 209). At or over 3 (line 107) → `REVIEW_FIX.ESCALATED` → failure. The graph has no back edge, so one run reaches iteration 1 only and this cap never fires (class comment, line 30).
5. **Generate fixes** (line 236): [LLM Call](Workflow-LLM-Call) as `developer` / `address-review-comments`. Failed → `REVIEW_FIX.GENERATED.FAILED` → failure; else `REVIEW_FIX.GENERATED.SUCCESS`.
6. **Apply Fixes** (line 293). `Error`, or `Fixed` with nothing applied → `REVIEW_FIX.APPLIED.FAILED` → failure. Else `REVIEW_FIX.APPLIED.SUCCESS` → update code index (line 345) → success.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `branchName` | string | PR branch |
| `prNumber` | int | PR |
| `issueNumber` | int | Issue |
| `tenantId` | string | Tenant scope |

## Outputs

| Output | Description |
|--------|-------------|
| `success` | `true` only on a success path |
| `hasComments` | Actionable comments were found |
| `fixesApplied` | Apply step's result |
| `filesFixedCount` | Success only |
| `errorReason` | Failure only: `review_fix_failed` |

## Dispatches

| Child | When |
|-------|------|
| [LLM Call](Workflow-LLM-Call) | Fix generation. Waits. |

## Events

`REVIEW_FIX.ANALYZED.SUCCESS/FAILED`, `REVIEW_FIX.GENERATED.SUCCESS/FAILED`, `REVIEW_FIX.APPLIED.SUCCESS/FAILED`, `REVIEW_FIX.ESCALATED` (`apps/tamma-elsa/src/Tamma.Activities/ADL/ReviewFixEvents.cs:52`).

## Known gaps

- Nothing in the repo starts this workflow.
- **Apply writes no files.** `ApplyReviewFixesActivity` parses the LLM response and reports success (`apps/tamma-elsa/src/Tamma.Activities/ADL/ApplyReviewFixesActivity.cs:116`). The fix LLM Call also runs with tools off. The class comment defers the real write and verify step to Epic 38.
- The iteration cap is not live (step 4).

---

_See also: [Code Review](Workflow-Code-Review) · [Merge Approval](Workflow-Merge-Approval) · [Workflows](Workflows)_
