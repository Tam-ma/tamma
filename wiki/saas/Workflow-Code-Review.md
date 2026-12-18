# Workflow: Code Review

| | |
|---|---|
| **Definition ID** | `code-review` |
| **Class** | `CodeReviewWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CodeReviewWorkflow.cs` |
| **Started by** | [Mentorship](Workflow-Mentorship) (`MentorshipWorkflow.cs:512`, waits). The [Single Issue Cycle](Workflow-Single-Issue-Cycle) uses [Code Review Panel](Workflow-Code-Review-Panel) instead. |
| **Waits** | `MonitorReviewActivity` (review, default 24 h), `WaitForFixesActivity` (fixes, default 60 min), `EscalateReviewActivity` (a senior's decision) |

Line references without a path point into the source file above.

## Purpose

The mentorship review loop for a junior developer's branch: open a PR, ask reviewers, turn requested changes into guidance, wait for fixes, and merge on approval. Timeouts and repeated failures go to a human escalation.

## Steps

1. **Bind Inputs** (line 110) and **Bind Config** (line 140). Config order is input, then `CodeReview:*`, then default: 5 iterations, `squash`, 24 h review timeout, 60 min fix timeout, verify CI before merge, delete branch after merge (`apps/tamma-elsa/src/Tamma.Activities/Review/BindCodeReviewConfigActivity.cs:100`).
2. **Validate Inputs** (line 158). Needs `storyId`, `repositoryUrl`, `juniorId` and at least one reviewer (from `reviewerIds` or `CodeReview:ReviewerPool`). Invalid → failed result.
3. **Create PR** (line 174) with labels `mentorship` and `code-review` → `CODE_REVIEW.PR_CREATED.SUCCESS` or `.FAILED` (failed result).
4. **Request Review** (line 220) → **Monitor Review** (line 235).
   - `Approved` → merge (step 6).
   - `TimedOut` → escalate.
   - `ChangesRequested` → iteration + 1 → `CODE_REVIEW.ITERATION.STARTED` → step 5.
5. **Fix loop.**
   - **Fetch Diff** (line 281): reads the branch's changes against the PR's base branch through the git-mediation file-changes endpoint and joins the per-file patches into one unified diff (`apps/tamma-elsa/src/Tamma.Activities/Review/FetchBranchDiffActivity.cs`). Whole files are kept up to 80,000 characters; the files that do not fit are listed by name under a `[diff truncated: ...]` marker. A failed read gives an empty diff (the review prompt then says it did not see one); the run does not fail.
   - **Analyze Changes** (line 292): [LLM Call](Workflow-LLM-Call) as `senior_developer` / `code-review`, tools off, with the diff, the reviewers' comments and the PR description (`BuildAnalyzeVariables`).
     The prompt (`Prompts/senior_developer/code-review.md`) also checks error handling on the paths the diff touches, both the new code and the existing code it edits or relies on. It flags each swallowed error, and each failure that reaches no log or message anyone sees, under the `error-handling` category. A missing logger is no excuse. The plan (`developer/plan-implementation.md`) and self-review (`developer/self-review.md`) prompts ask the same of the existing paths.
   - **Generate Guidance** (line 326): [LLM Call](Workflow-LLM-Call), tools off.
   - **Deliver Guidance** (line 362). Failed → escalate.
   - **Wait For Fixes** (line 385). Timeout → escalate.
   - **Re-Request Review** (line 397). Over max iterations → escalate; else back to Monitor Review.
6. **Merge And Complete** (line 416). Merged → `CODE_REVIEW.MERGED.SUCCESS` → success result. Failed → `CODE_REVIEW.MERGED.FAILED` → escalate.
7. **Escalate** (lines 458-529). The senior's answer:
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

- [Mentorship](Workflow-Mentorship) supplies no `repositoryUrl`, so its dispatch ends at input validation (`apps/tamma-elsa/src/Tamma.Activities/Review/ValidateCodeReviewInputsActivity.cs:108`).
- On GitLab the branch file-changes read is not supported, so Fetch Diff gives an empty diff and the review prompt says it saw none.
- If it did run from Single Issue Cycle, it would open a second PR and merge it itself, outside [Merge Approval](Workflow-Merge-Approval).

---

_See also: [PR Review Feedback](Workflow-PR-Review-Feedback) · [Mentorship](Workflow-Mentorship) · [Diff Review](Workflow-Diff-Review) (a separate `review`-document review of a given diff) · [Workflows](Workflows)_
