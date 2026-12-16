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

**Every issue must state its severity.** An issue without `critical`, `major`, `minor` or `suggestion` fails with `ISSUE_MISSING_SEVERITY` and is sent back to the model, because the verdict counts blocking issues by the severity written.

**The review must be about the change it was given.** The reply's `subject` (repository, pull request number, commit) is compared with the change under review (`ReviewDocumentType.ValidateWithContext`). A reply about another pull request, commit or repository fails with `SUBJECT_MISMATCH`, and the lifecycle sends that back to the model to fix. An `approve` that lists a critical issue fails with `APPROVE_WITH_BLOCKING_ISSUES` the same way.

Each change gets its own document. The anchor is `repository#pr-N@sha@diff-<16 hex>#diff-review`; with no pull request it is `repository@sha@diff-<16 hex>#diff-review`, and with no commit `repository#pr-N@diff-<16 hex>#diff-review`. The `diff-<16 hex>` part is a digest of the diff, and it is in every anchor: a pull request moved to another base branch keeps its head commit but changes its diff, and a changed diff is a new review that never re-reads an earlier verdict. A new push to the same pull request is a new review.

## Steps

1. **Read Inputs** (line 130). Needs a repository, a pull request number or commit, the diff, and a verified, non-empty tenant id (`TenantRunScope.Require`).
2. **Inputs Valid?** (line 183). If anything is missing the run ends `failed` with **DIFF_REVIEW.RUN.FAILED** before any model call. The detail names what is missing (`Helpers/DiffReviewBindingHelper.cs:24`).
3. **Compute Re-Entry Position** (line 189, at the change's anchor), then **Re-Entry Read OK?** (line 205). If the document store cannot be read, the run ends `failed` with **DIFF_REVIEW.RUN.FAILED** and the reason; it never stops without an event. Then **Read Position Stage** (line 223).
4. **Fresh Run?** (line 241). Only a fresh run emits **DIFF_REVIEW.RUN.STARTED** (line 246).
5. **Issue Named?** (line 259). With an issue (`issueId`, or `repository` + `issueNumber`), **Fetch Accepted Acceptance Criteria** (line 264) and **Fetch Accepted Plan** (line 279), then **Read Consumed Context** (line 296) and **Consumed Documents Readable?** (line 313). A missing document is fine. A read that failed ends the run `failed` with **DIFF_REVIEW.RUN.FAILED**; its detail names the read and the reason (`Helpers/DiffReviewBindingHelper.cs:182`), and no review is written. Without an issue the review runs with no context.
6. **Dispatch Document Lifecycle** (line 319) with `documentType = review`, `producerRole = senior_developer`, `producerAction = review-diff`, producer variables `subjectJson`, `prDescription`, `diff`, `contextDocuments` and `conventions`. Repair and reviewer notes go into `repairNotes`. The expected subject goes in `validationContextJson`. `parentDocumentId` is the acceptance criteria id, else the plan id, else empty. A run that re-enters on a stored draft (at Review, Accept or Complete) passes the parent that draft was stored with instead, so a revision made after the re-entry keeps the same parent (`Helpers/DiffReviewBindingHelper.cs:164`).
7. **Read Lifecycle Exit** (line 362). An accepted review is only reported when the lifecycle returns a real document id, a non-empty body with a real `issues` list, and a review that still names this change and validates. Otherwise the run ends `failed` with **DIFF_REVIEW.RUN.FAILED**: a missing or corrupt stored review is never an empty success. A run that resumes a stored draft (at Review, Accept or Complete) reports the parent that draft was stored with, not the issue's current acceptance criteria; this is the same parent it gave the lifecycle, so the revised document carries it too. An accepted review reports the parent its own document carries (the lifecycle's `parentDocumentId` output), so a run that reused a review another run accepted reports that review's parent. If the lifecycle could not read the document store, it returns `failed` with the store's error, and the run ends `failed` with **DIFF_REVIEW.RUN.FAILED** carrying that error.
8. **Accepted?** (line 413). If accepted, **Accepted Before This Run?** (line 420): if the lifecycle accepted the review in this run, **DIFF_REVIEW.RUN.VERDICT** (line 425). If the lifecycle's own read found it already accepted, no verdict is emitted; **Started By This Run?** (line 443) then closes a run that emitted STARTED with **DIFF_REVIEW.RUN.REUSED** (line 448), naming the reused review, and a plain re-entry emits nothing. The lifecycle's read decides, not this run's earlier read: when two runs overlap, this run can read "not started" and then another run accepts the review before the lifecycle reads, and only the run that accepted it emits the verdict. If not accepted, **DIFF_REVIEW.RUN.FAILED** (line 462).
9. **Expose Output** (line 477).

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
| `status` | `completed` when accepted; `failed` when an input is missing, a consumed document or the review's earlier progress could not be read, or the accepted review is missing or does not validate; else the lifecycle status |
| `outcome` | Lifecycle escalation outcome, if any (for example `decision-expired`) |
| `documentId` | The review document id |
| `parentDocumentId` | For an accepted review, the parent its document carries. Otherwise the acceptance criteria or plan id, or for a run that resumes a stored draft, the parent that draft was stored with |
| `decision` | `approve`, `request-changes` or `needs-discussion` |
| `issueCount`, `blockingCount` | All issues, and the critical ones |
| `reviewJson` | The review |
| `error` | Failure detail |

## Dispatches

| Child | Role / action |
|-------|---------------|
| [Document Lifecycle](Workflow-Document-Lifecycle) | `senior_developer` / `review-diff` |

## Events

`DIFF_REVIEW.RUN.STARTED`, `DIFF_REVIEW.RUN.VERDICT` (data: decision, issue count, blocking count, pull request, commit), `DIFF_REVIEW.RUN.REUSED` (a run that started, then found another run's accepted review; tagged with that review's `documentId`), `DIFF_REVIEW.RUN.FAILED` (an error event), plus the lifecycle's `DOCUMENT.*` events. They are tagged with the issue id when there is one, else the change's anchor, and with `repository`, `prNumber` (when there is a pull request) and `commitSha` (when given), so a pull request's reviews can be queried by tag.

## Known gaps

- Nothing in the repo starts it. The PR-triage sweep (Story 41-17B) is meant to be its first caller.
- It does not fetch the diff or post the review to the pull request.
- Two fresh runs of the same change can both reach acceptance before either saves its review: the document store accepts an independent first revision from each run. This holds for every document type, so it belongs to the lifecycle store, not to this workflow.

---

_See also: [Code Review](Workflow-Code-Review) · [Code Review Panel](Workflow-Code-Review-Panel) · [Document Review](Workflow-Document-Review) · [Workflows](Workflows)_
