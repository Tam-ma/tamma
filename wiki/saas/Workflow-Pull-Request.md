# Workflow: Pull Request

| | |
|---|---|
| **Definition ID** | `pull-request` |
| **Class** | `PullRequestWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/PullRequestWorkflow.cs` |
| **Started by** | [Single Issue Cycle](Workflow-Single-Issue-Cycle) (`SingleIssueCycleWorkflow.cs:842`), waits for completion |
| **Waits** | None of its own |

Line references without a path point into the source file above.

## Purpose

Opens the pull request for an issue's branch, or reuses an open one for the same head and base. Single Issue Cycle opens it as a draft before any code is written and marks it ready later.

## Steps

1. **Read Inputs** (line 77).
2. **Generate Description** (line 105). [LLM Call](Workflow-LLM-Call) as `tech_writer` / `summarize-changes` with the issue, plan, change summary and test summary. **Capture Description** (line 132) keeps the reply only when the call succeeded.
3. **Has Reviewers?** (line 161). With reviewers, **Check Reviewers Supported** (line 166). Unsupported → **GIT.PR_REVIEWERS.SKIPPED** (line 178) and clear the reviewers.
4. **Create PR** (line 207, `CreatePullRequestActivity`). The body is the AI description, or a fixed-format fallback, plus the change and test summaries. Outcomes: `Created`, `Updated` (an existing PR was reused), `Error`.
5. `Created` or `Updated` → **PR.CREATED.SUCCESS** (line 234) → success outputs.
6. `Error` → failure outputs (line 270) → **PR.CREATED.FAILED** (line 284).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `branchName`, `baseBranch` | string | Head and base |
| `issueNumber`, `issueTitle` | | Linked issue |
| `planJson` | string | Plan, used in the body |
| `changeSummaryJson`, `testSummaryJson` | string | Optional summaries |
| `issueLabelsJson` | string | Labels to copy |
| `reviewersJson` | string | Reviewers to request |
| `draft` | bool | Open as draft |
| `tenantId` | string | Tenant scope (see gaps) |

## Outputs

| Output | When | Description |
|--------|------|-------------|
| `success` | always | `true` on `Created` or `Updated` |
| `prNumber`, `prUrl` | always | `0` and empty on failure |
| `isDraft`, `baseBranch`, `headBranch`, `linkedIssue`, `reused` | success | PR details |
| `errorCode`, `exitReason` | failure | `exitReason` is `pr-creation-failed` |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [LLM Call](Workflow-LLM-Call) | `tech_writer` / `summarize-changes` |

## Events

`PR.CREATED.SUCCESS`, `PR.CREATED.FAILED`, `GIT.PR_REVIEWERS.SKIPPED` (`apps/tamma-elsa/src/Tamma.Activities/ADL/PrEvents.cs:29`).

## Known gaps

- `tenantId` is read but not passed to `CreatePullRequestActivity` (line 207), so the PR call runs without the tenant (`apps/tamma-elsa/src/Tamma.Activities/ADL/CreatePullRequestActivity.cs:129`).
- The workflow description says it adds plan `.md` files to the PR. It does not; the plan only goes into the PR body.
- Single Issue Cycle opens the PR before any code exists, so the description has no change or test summary.

---

_See also: [Branch Creation](Workflow-Branch-Creation) · [Single Issue Cycle](Workflow-Single-Issue-Cycle) · [Workflows](Workflows)_
