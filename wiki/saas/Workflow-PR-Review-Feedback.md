---
title: "Workflow: PR Review Feedback"
---

**Definition ID:** `pr-review-feedback`
**Class:** `PrReviewFeedbackWorkflow`
**Source:** `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/PrReviewFeedbackWorkflow.cs`

## Purpose

PR Review Feedback answers review comments on a pull request that Tamma opened. It sorts each open review thread, fixes what should be fixed with a real coding-agent run that commits and pushes, reruns CI and the review gates on the new commit, and replies in every thread.

It replaces `review-fix`, which nothing started and which changed no files.

## When it runs

- **SaaS:** a GitHub `pull_request_review` webhook with action `submitted` starts it. The GitHub App must subscribe to the **Pull request review** event (Tamma adds it when it registers repository webhooks).
- Only Tamma's own pull requests: the head branch starts with `tamma/` and belongs to the same repository as the base branch. Pull requests opened by people are not handled yet.
- Only open pull requests.
- One run per pull request at a time. A review that arrives while a run is working is picked up by that run: each round ends by collecting the threads again.
- **Desktop:** not wired yet. The workflow can be started directly at `POST /elsa/api/adl/review-feedback/start`.

## Which comments count

A thread is handled when it is unresolved, not outdated, and its latest comment:

- is not Tamma's own comment, and
- comes from a known review bot (for example CodeRabbit, Copilot review, Gemini Code Assist, Claude), or from a person with write access to the repository.

## Flow

```
Read Inputs -> REVIEW_FEEDBACK.RUN.STARTED -> label tamma:fixing-review
   |
   v
Collect open review threads  <-------------------------------------------+
   |-- error -> REVIEW_FEEDBACK.COLLECT.FAILED -> outcome failed          |
   |-- none  -> outcome done                                              |
   '-- some  -> Round cap reached? (3 rounds per PR)                      |
                 |-- yes -> REVIEW_FEEDBACK.RUN.ESCALATED                 |
                 |          -> label tamma:needs-human + comment          |
                 '-- no  -> Sort threads (senior_developer/triage-pr)     |
                             -> REVIEW_FEEDBACK.CLASSIFIED.SUCCESS        |
                             -> Any fixes?                                |
                                 |-- no  -> Reply                         |
                                 '-- yes -> Coding-agent run (review-fix) |
                                     |-- no commit -> FIXED.FAILED -> Reply
                                     '-- pushed -> CI -> Security scan -> Review panel
                                            |-- any gate fails -> FIXED.FAILED -> Reply
                                            '-- all pass -> FIXED.SUCCESS -> Reply
Reply in each thread -> REVIEW_FEEDBACK.REPLIED.SUCCESS
   -> REVIEW_FEEDBACK.ROUND.COMPLETED -> A person needed?
        |-- yes -> outcome needs_human
        '-- no  -> collect again ------------------------------------------+
Every end -> remove tamma:fixing-review -> outputs
```

## Sorting a thread

`senior_developer/triage-pr` gives each thread one decision:

| Decision | Meaning | Reply |
|----------|---------|-------|
| `fix` | A correct, in-scope change. The coding agent makes it. | "Fixed in `abc1234`." |
| `answer` | A question or misunderstanding a short explanation settles. | The explanation |
| `decline` | The comment is wrong, or conflicts with the issue's plan or acceptance criteria. | "Not changing this: …" |
| `needs-human` | A product or design choice, or the model is unsure. | "This needs a person to decide. …" |

A thread the model skipped, an unknown decision, or a missing reason becomes `needs-human`.

## Fixing

All `fix` threads go to one coding-agent run on the pull request's branch (runner task `review-fix`). The agent changes only what the threads ask for and runs the tests; the runner commits and pushes. Then the workflow reruns, on the new commit:

1. [CI with Debug Retry](Workflow-CI-With-Debug-Retry)
2. [Security Scan](Workflow-Security-Scan)
3. [Code Review Panel](Workflow-Code-Review-Panel)

If the agent pushes nothing, or any gate fails, the fix threads say so and the pull request gets `tamma:needs-human`.

A merge through Tamma's merge gate checks the head commit that was scanned and reviewed, so a commit pushed by a review round is never merged on the strength of the earlier review.

## Replies, resolving and re-requesting review

- Every handled thread gets a reply.
- Only **bot** threads that were fixed are resolved. People resolve their own threads.
- After a clean fix, review is requested again from each person whose latest review requested changes.
- When a person is needed, the pull request gets `tamma:needs-human` and a short summary comment.

## Rounds

At most 3 rounds per pull request. Rounds are counted from `REVIEW_FEEDBACK.ROUND.COMPLETED` events, so the cap holds across runs. A review that arrives after the cap is reached records `REVIEW_FEEDBACK.RUN.SKIPPED` and starts nothing.

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `repository` | string | `owner/repo` |
| `prNumber` | int | Pull request number |
| `branchName` | string | The pull request's head branch |
| `baseBranch` | string | The pull request's base branch |
| `issueNumber` | int | Issue number from the branch name (0 when unknown) |
| `prUrl` | string | Pull request URL |
| `tenantId` | string | Tenant id |
| `priorRounds` | int | Rounds already completed on this pull request |

## Outputs

| Output | Type | Description |
|--------|------|-------------|
| `outcome` | string | `done`, `needs_human`, `escalated` or `failed` |
| `rounds` | int | Rounds completed, including earlier runs |

## Events

| Event | When |
|-------|------|
| `REVIEW_FEEDBACK.RUN.STARTED` | A run starts |
| `REVIEW_FEEDBACK.RUN.SKIPPED` | A review arrived after the round cap (written by the webhook handler) |
| `REVIEW_FEEDBACK.RUN.ESCALATED` | The round cap was reached with threads still open |
| `REVIEW_FEEDBACK.COLLECT.FAILED` | The review threads could not be read |
| `REVIEW_FEEDBACK.CLASSIFIED.SUCCESS` | Threads were sorted (counts per decision) |
| `REVIEW_FEEDBACK.FIXED.SUCCESS` / `.FIXED.FAILED` | The fix landed and passed the gates, or did not |
| `REVIEW_FEEDBACK.REPLIED.SUCCESS` | All requested review writes succeeded |
| `REVIEW_FEEDBACK.REPLIED.FAILED` | At least one review write failed and the round needs human attention |
| `REVIEW_FEEDBACK.ROUND.COMPLETED` | A round finished |

## Platform calls

The git platform layer has three generic calls for this, implemented for GitHub:

- list review threads (with ids, comments, resolved and outdated state)
- reply in a thread
- resolve a thread

Other platforms report `capability_unsupported`, and the run ends with `COLLECT.FAILED`.

## Not done yet

- Desktop trigger.
- Pull requests opened by people.
- Final acceptance is not rerun after a fix (there is no such workflow yet).

---

_See also: [Code Review Panel](Workflow-Code-Review-Panel) | [Security Scan](Workflow-Security-Scan) | [CI with Debug Retry](Workflow-CI-With-Debug-Retry) | [Single Issue Cycle](Workflow-Single-Issue-Cycle) | [Workflows Index](Workflows)_
