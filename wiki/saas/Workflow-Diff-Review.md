# Workflow: Diff Review

| | |
|---|---|
| **Definition ID** | `diff-review` |
| **Class** | `DiffReviewWorkflow` |
| **Source** | `apps/tamma-elsa/src/Tamma.ElsaServer/Workflows/DiffReviewWorkflow.cs` |
| **Started by** | No in-repo caller |
| **Waits** | Inside the child [Document Lifecycle](Workflow-Document-Lifecycle) (accept decision, 24 hours by default) |

Line references without a path point into the source file above.

## Purpose

Reviews a diff it is given and writes the result as a `review` document: a decision (`approve`, `request-changes` or `needs-discussion`), a summary, and a list of issues, each with a severity, a category and a suggested fix. When the change belongs to an issue, the review is checked against that issue's accepted acceptance criteria and plan.

Any caller that holds a diff can use it. It does not fetch the diff and it does not post anything to the pull request.

**Not the same as [Code Review](Workflow-Code-Review) or [Code Review Panel](Workflow-Code-Review-Panel).** Those use the `(senior_developer, code-review)` prompt, which replies in the runner's verdict format and has several readers. This workflow uses its own prompt, `(senior_developer, review-diff)` (`Prompts/senior_developer/review-diff.md`), which replies as a `review` document. Neither workflow changes the other.

**The review must be about the change it was given.** The reply's `subject` (repository, pull request number, commit) is compared with the change under review (`ReviewDocumentType.ValidateWithContext`). A reply about another pull request, commit or repository fails with `SUBJECT_MISMATCH`, and the lifecycle sends that back to the model to fix. An `approve` that lists a critical issue fails with `APPROVE_WITH_BLOCKING_ISSUES` the same way.

Each change gets its own document: the anchor is `repository#pr-N@sha#diff-review`, or `repository@sha#diff-review` with no pull request. A pull request given without a commit is anchored on a digest of the diff, `repository#pr-N@diff-<16 hex>#diff-review`, so a changed diff is a new review and never re-reads an earlier verdict. A new push to the same pull request is a new review.

## Steps

1. **Read Inputs** (line 126). Needs a repository, a pull request number or commit, the diff, and a verified, non-empty tenant id (`TenantRunScope.Require`).
2. **Inputs Valid?** (line 179). If anything is missing the run ends `failed` with **DIFF_REVIEW.RUN.FAILED** before any model call. The detail names what is missing (`Helpers/DiffReviewBindingHelper.cs:24`).
3. **Compute Re-Entry Position** (line 185, at the change's anchor) and **Read Position Stage** (line 197).
4. **Fresh Run?** (line 215). Only a fresh run emits **DIFF_REVIEW.RUN.STARTED** (line 220).
5. **Issue Named?** (line 233). With an issue (`issueId`, or `repository` + `issueNumber`), **Fetch Accepted Acceptance Criteria** (line 238) and **Fetch Accepted Plan** (line 253), then **Read Consumed Context** (line 270) and **Consumed Documents Readable?** (line 287). A missing document is fine. A read that failed ends the run `failed` with **DIFF_REVIEW.RUN.FAILED**; its detail names the read and the reason (`Helpers/DiffReviewBindingHelper.cs:167`), and no review is written. Without an issue the review runs with no context.
6. **Dispatch Document Lifecycle** (line 293) with `documentType = review`, `producerRole = senior_developer`, `producerAction = review-diff`, producer variables `subjectJson`, `prDescription`, `diff`, `contextDocuments` and `conventions`. Repair and reviewer notes go into `repairNotes`. The expected subject goes in `validationContextJson`. `parentDocumentId` is the acceptance criteria id, else the plan id, else empty.
7. **Read Lifecycle Exit** (line 333). An accepted review is only reported when the lifecycle returns a real document id, a non-empty body, and a review that still names this change and validates. Otherwise the run ends `failed` with **DIFF_REVIEW.RUN.FAILED**: a missing or corrupt stored review is never an empty success. A review accepted before this run reports the parent it was stored with, not the issue's current acceptance criteria.
8. **Accepted?** (line 378). If accepted, **Accepted Before This Run?** (line 383): a re-entry that finds the review already accepted returns it without a new event; otherwise **DIFF_REVIEW.RUN.VERDICT** (line 388). If not accepted, **DIFF_REVIEW.RUN.FAILED** (line 405).
9. **Expose Output** (line 420).

## Inputs

| Input | Type | Description |
|-------|------|-------------|
| `sessionId` | Guid | Optional; also the lifecycle's decision session |
| `repository` | string | Required. Any form `RepositoryName` reads (`owner/name`, an https or ssh URL) |
| `prNumber` | int | The pull request; `prNumber` or `commitSha` is required |
| `commitSha` | string | The commit reviewed; compared without regard to case |
| `diff` | string | Required. The diff to review |
| `prDescription` | string | Optional pull request description |
| `issueId` / `issueNumber` | | Optional; name the issue whose acceptance criteria and plan are used |
| `conventions` | string | Project conventions |
| `tenantId` | string | Required; a verified, non-empty tenant id |
| `acceptanceRulesJson` | string | Optional rules. The reviewer (single or panel, and which roles) comes from these rules; the default for `review` is the seven-role panel |
| `decisionExpiryMinutes` | int | Optional; how long the accept decision may wait. A missing, zero or negative value means 1440 (24 hours) |

## Outputs

| Output | Description |
|--------|-------------|
| `sessionId` | Session id |
| `status` | `completed` when accepted; `failed` when an input is missing, a consumed document could not be read, or the accepted review is missing or does not validate; else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any (for example `decision-expired`) |
| `documentId` | The review document id |
| `parentDocumentId` | Acceptance criteria or plan id used as parent; for a review accepted before this run, the parent it was stored with |
| `decision` | `approve`, `request-changes` or `needs-discussion` |
| `issueCount`, `blockingCount` | All issues, and the critical ones |
| `reviewJson` | The review |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `senior_developer` / `review-diff` |

## Events

`DIFF_REVIEW.RUN.STARTED`, `DIFF_REVIEW.RUN.VERDICT` (data: decision, issue count, blocking count, pull request, commit), `DIFF_REVIEW.RUN.FAILED` (an error event), plus the lifecycle's `DOCUMENT.*` events. They are tagged with the issue id when there is one, else the change's anchor, and with `repository`, `prNumber` (when there is a pull request) and `commitSha` (when given), so a pull request's reviews can be queried by tag.

## Known gaps

- Nothing in the repo starts it. The PR-triage sweep (Story 41-17B) is meant to be its first caller.
- It does not fetch the diff or post the review to the pull request.

---

_See also: [Code Review](Workflow-Code-Review) · [Code Review Panel](Workflow-Code-Review-Panel) · [Document Review](Workflow-Document-Review) · [Workflows](Workflows)_
