---
title: "Workflow: Code Review Panel"
---

**Definition ID:** `code-review-panel`
**Class:** `CodeReviewPanelWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/CodeReviewPanelWorkflow.cs`

## Purpose

The Code Review Panel reviews a pull request's diff from several roles before anyone is asked to approve the merge. Each panel member is one read-only review run of the Tamma runner (`task=review`) with that role's review prompt. The workflow combines the verdicts, records them as events, and posts the result and every finding on the pull request.

The [Single Issue Cycle](Workflow-Single-Issue-Cycle) runs it after the [Security Scan](Workflow-Security-Scan). It replaces the single senior-developer review the cycle used before. (The older [Code Review](Workflow-Code-Review) workflow is the mentorship review; the cycle does not use it.)

## The panel

| Role | Review action | Looks at |
|------|---------------|----------|
| `senior_developer` | `code-review` | Correctness, design, maintainability |
| `security` | `code-review-security` | Credential leaks, injection, input handling, authentication and authorization |
| `tester` | `code-review-coverage` | Whether changed code has tests, and test quality |
| `architect` | `code-review-architecture` | Architectural patterns, contracts, service boundaries |

This is the default roster. The roster comes from the panel rules (`panelRulesJson`), in the same form document panels use: a panel selection's roles, or a single reviewer. A step names roles, never model providers. Only `senior_developer`, `developer`, `architect`, `security` and `tester` have a diff-review seat; rules that name any other role fail the panel instead of silently dropping that role.

## Flow

```
Init Inputs -> Resolve Panel Seats -> Panel Has Seats?
                                        |-- no  -> Aggregate (unreadable)
                                        '-- yes -> Read-Only Review Supported?
                                                     |-- Unsupported -> Emit CODE_REVIEW.PANEL.SKIPPED -> post note
                                                     '-- Supported   -> for each seat, one after the other:

    Resolve Reviewer Prompt
       |-- Failed   -> record "no prompt" for this member, go to the next seat
       '-- Resolved -> Review Pull Request (read-only run, waits on a bookmark)
                         |-- Received         -> record the verdict, go to the next seat
                         '-- Timeout / Failed -> record "no run", stop the panel

Aggregate Panel -> Emit CODE_REVIEW.PANEL.COMPLETED -> Post Panel Result On PR
                                                         |-- Posted -> outputs (findingsPosted = true)
                                                         '-- Failed -> outputs (findingsPosted = false)
```

The members run one after the other, not in parallel.

## How the verdicts combine

| Panel result | When |
|--------------|------|
| `request_changes` | Any member requested changes |
| `unreadable` | No member requested changes, but a member is missing, its run failed, its prompt could not be resolved, or it gave anything other than an exact `approve` |
| `approve` | Every member of the roster approved |
| `skipped` | The platform's runner has no read-only review mode. The panel did not run |
| `runner_outdated` | The base branch's Tamma runner is older than 1.27.0. The panel did not run |

What the cycle does with each result is on the [Single Issue Cycle](Workflow-Single-Issue-Cycle) page. In short: only `approve` (or `skipped`) goes on toward the human merge gate.

## What a review run is

- It is the runner's read-only review mode: the model gets only tools that read files, the agent's job has a token that cannot write, and the run fails if the working tree or the branch changed.
- It is dispatched on the pull request's **base branch**, so the workflow file and the runner scripts are the base branch's copies. The pull request branch is checked out only to be read.
- The scripts run only when they match the SHA-256 hashes pinned in the workflow file. If one does not match, nothing runs and the review is unreadable. The base branch should also be protected so that `github-actions[bot]` cannot push to it; see [GitHub Integration](GitHub-Integration).
- The model reads only the checkout: not `/proc`, not the home directory's settings, not the runner's temp directory.
- Secret values from the runner's environment are removed from the result before it leaves the runner. A review in which one was found becomes `request_changes` and says the secret should be rotated.
- A verdict counts only when the run names the commit it reviewed. A verdict with no commit is unreadable; the branch's current head is never used in its place.
- The answer must end with a verdict object. An answer with no readable verdict fails the run. An answer whose verdict objects disagree (for example a real "request changes" followed by a quoted "approve") is read as `request_changes`, never as `approve`.
- A diff too large to show in full cannot be approved.

## A reviewer runs on a different model than the author

The cycle passes the model of its last coding run (`authorModel`; result.json `agent_model`, runner 1.12.0+). Each reviewer takes the first model in `Tamma:Review:Models` that is not the author's. The default list is `claude-opus-5-5,claude-sonnet-5-5`. Two ids name the same model when they match without case and without a `[suffix]` such as `[1m]`. The review plan carries that `model`, and runner 1.12.0+ runs the review on it.

- When the author's model is not known, the reviewer takes the first listed model. The event then records `reviewerIndependent: null`.
- When every listed model is the author's, the review runs on the runner's default model. The event records `reviewerModelListed: false, reviewerIndependent: false`, so the fallback is visible.
- `CODE_REVIEW.MEMBER.REVIEWED` records `authorModel`, `reviewerModel`, `reviewerModelListed`, `reviewerModelUsed` (what the run reported), `reviewerIndependent` and `sameProviderFallback`. When both models are known, `reviewerIndependent` reflects what actually ran.
- **A review never goes back to the provider that wrote the code when another is available** (the Desktop bridge rule; the Orchestrator's call for SaaS). A runner review can only run on `claude-code`, so the best it can do is a different Claude model. `sameProviderFallback: true` says so.
- A coding run that reports no model (failed, timed out, older runner) keeps the earlier run's model as the author's.
- List full model ids (`claude-opus-5-5`), not aliases (`opus`): the runner records the full id, and an alias would never match it.
- If the repo's key cannot use the chosen model, the review run fails (`model_unavailable`) and the panel cannot approve. Change `Tamma:Review:Models` to a model the key can use.

[Final Acceptance](Workflow-Final-Acceptance)'s verify run uses the same choice.

## Findings are posted on the pull request

The workflow posts one summary comment with a row per reviewer and a list of every finding. Findings that name a file and a line are also posted as review comments on that line (up to 30). If the platform refuses a line comment, the finding is still in the summary.

Reviewer text is written by a model that read the diff, so it is posted with `@` mentions, HTML and links defused.

The output `findingsPosted` says whether the summary landed. The cycle checks it before it tells anyone to look at the pull request; a result that could not be posted fails the cycle.

## Platforms without a review mode

GitLab's runner has no read-only review mode. There the panel is skipped: the workflow emits `CODE_REVIEW.PANEL.SKIPPED`, posts a comment that says the panel did not run and that this is not an approval, and returns `skipped`. The cycle then goes to the human merge gate.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | Repository in `owner/repo` form |
| `branchName` | string | The pull request branch |
| `baseBranch` | string | The branch the pull request targets (default `main`) |
| `issueNumber` | int | Issue number |
| `prNumber` | int | Pull request number |
| `prUrl` | string | Pull request URL |
| `workItemJson` | string | The work item (title and description), for the review prompt |
| `conventions` | string | Repository conventions, for the review prompt |
| `tenantId` | string | Owning tenant |
| `panelRulesJson` | string | Optional panel rules. Default: the four-role panel above |
| `round` | int | Optional rework round (default 0). Each round's review runs get their own session ids, so a re-review after a gap fix never reuses the first run |
| `authorModel` | string | Optional. The model that wrote the change; each reviewer runs on a different one |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `decision` | string | `approve`, `request_changes`, `unreadable`, `skipped` or `runner_outdated` |
| `detail` | string | The reason, in plain words |
| `membersJson` | string | Each member's role, action, verdict, summary and comments |
| `findingsCount` | int | Findings across all members |
| `headSha` | string | The commit the members reviewed, or `mixed` when they reviewed different commits |
| `findingsPosted` | bool | The result was posted on the pull request |
| `error` | string | Why it was not posted |

## Events

| Event | Meaning |
|-------|---------|
| `CODE_REVIEW.MEMBER.REVIEWED` | One member finished: its verdict, or why there is none |
| `CODE_REVIEW.PANEL.COMPLETED` | The panel finished, with its result |
| `CODE_REVIEW.PANEL.SKIPPED` | The platform cannot run a read-only review; the panel did not run |

---

_See also: [Security Scan](Workflow-Security-Scan) | [Single Issue Cycle](Workflow-Single-Issue-Cycle) | [Merge Approval](Workflow-Merge-Approval) | [Code Review](Workflow-Code-Review) | [Workflows Index](Workflows)_
