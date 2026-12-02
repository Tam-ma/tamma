# Workflow: Code Review

| | |
|---|---|
| **Definition ID** | `code-review` |
| **Class** | `CodeReviewWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CodeReviewWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:1015`, fire and forget) and [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:400`, waits) |
| **Waits** | `MonitorReviewActivity` (review, default 24 h), `WaitForFixesActivity` (fixes, default 60 min), `EscalateReviewActivity` (a senior's decision) |

Line references without a path point into the source file above.

## Purpose

The mentorship review loop for a junior developer's branch: open a PR, ask reviewers, turn requested changes into guidance, wait for fixes, and merge on approval. Timeouts and repeated failures go to a human escalation.

## Steps

1. **Bind Inputs** (line 109) and **Bind Config** (line 139). Config order is input, then `CodeReview:*`, then default: 5 iterations, `squash`, 24 h review timeout, 60 min fix timeout, verify CI before merge, delete branch after merge (`apps/tamma-elsa/src/Tamma.Activities/Review/BindCodeReviewConfigActivity.cs:100`).
2. **Validate Inputs** (line 157). Needs `storyId`, `repositoryUrl`, `juniorId` and at least one reviewer (from `reviewerIds` or `CodeReview:ReviewerPool`). Invalid → failed result.
3. **Create PR** (line 173) with labels `mentorship` and `code-review` → `CODE_REVIEW.PR_CREATED.SUCCESS` or `.FAILED` (failed result).
4. **Request Review** (line 219) → **Monitor Review** (line 234).
   - `Approved` → merge (step 6).
   - `TimedOut` → escalate.
   - `ChangesRequested` → iteration + 1 → `CODE_REVIEW.ITERATION.STARTED` → step 5.
5. **Fix loop.**
   - **Analyze Changes** (line 278) and **Generate Guidance** (line 313): [LLM Call](Workflow-LLM-Call) as `senior_developer` / `code-review`, tools off.
   - **Deliver Guidance** (line 349). Failed → escalate.
   - **Wait For Fixes** (line 372). Timeout → escalate.
   - **Re-Request Review** (line 384). Over max iterations → escalate; else back to Monitor Review.
6. **Merge And Complete** (line 403). Merged → `CODE_REVIEW.MERGED.SUCCESS` → success result. Failed → `CODE_REVIEW.MERGED.FAILED` → escalate.
7. **Escalate** (lines 445-498). The senior's answer:
   - `Resolved` → `CODE_REVIEW.ESCALATION_RESOLVED` → merge. After a merge failure this loop runs at most twice (line 47), then ends rejected.
   - `Rejected` → rejected result.
   - `TimedOut` → failed result.

## Inputs

Read in PascalCase or camelCase (lines 114-128).

| Input | Type | Description |
|-------|------|-------------|
| `SessionId` | Guid | Mentorship session |
| `StoryId` | string | Story |
| `JuniorId` | string | Junior developer |
| `RepositoryUrl`, `BaseBranch`, `BranchName` | string | Where the work is |
| `ReviewerIds` | list | Optional; else the configured pool |
| `SkillLevel` | int | Guidance level |
| `MaxIterations` | int | Optional |
| `MergeStrategy` | string | Optional |
| `TenantId` | string | Tenant scope |

## Outputs

`result`: one structured `CodeReviewWorkflowResult` on every path (`apps/tamma-elsa/src/Tamma.Activities/Review/BuildCodeReviewResultActivity.cs:86`).

## Dispatches

| Child | When |
|-------|------|
| [LLM Call](Workflow-LLM-Call) | Analyze changes and generate guidance, each iteration. Waits. |

## Events

`CODE_REVIEW.PR_CREATED.SUCCESS/FAILED`, `CODE_REVIEW.ITERATION.STARTED`, `CODE_REVIEW.GUIDANCE_DELIVERED.SUCCESS/FAILED`, `CODE_REVIEW.MERGED.SUCCESS/FAILED`, `CODE_REVIEW.ESCALATED`, `CODE_REVIEW.ESCALATION_RESOLVED`, `CODE_REVIEW.FAILED` (`apps/tamma-elsa/src/Tamma.Activities/Review/CodeReviewEvents.cs:59`).

## Known gaps

- **No in-repo caller passes validation.** [Single Issue Cycle](Workflow-Single-Issue-Cycle) sends `repository`, `prNumber`, `branchName` and no `storyId`, `juniorId` or `repositoryUrl`. [Mentorship](Workflow-Mentorship) sends no `repositoryUrl`. Both runs end at step 2 (`apps/tamma-elsa/src/Tamma.Activities/Review/ValidateCodeReviewInputsActivity.cs:108`). The class comment says the issue-cycle payload is rejected on purpose until an LLM-review variant exists.
- If it did run from Single Issue Cycle, it would open a second PR and merge it itself, outside [Merge Approval](Workflow-Merge-Approval).

---

_See also: [Review Fix](Workflow-Review-Fix) · [Mentorship](Workflow-Mentorship) · [Workflows](Workflows)_
