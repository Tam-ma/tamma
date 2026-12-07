namespace Tamma.Api.Services.Git;

/// <summary>
/// Story 38-1 — the managed git execution layer behind the
/// <c>/api/v1/git/{repo}/...</c> endpoints. Composes the rule-1 sequence ENTIRELY
/// inside <c>Tamma.Api</c> (the only place the git token lives): cross-tenant
/// guard → per-tenant token resolution (BYOK→platform) → platform call with the
/// RESOLVED token → exactly-one terminal DCB audit event. ALWAYS returns a typed,
/// key-free <see cref="GitMediationResult"/> — a failure never throws a raw 5xx.
/// </summary>
public interface IGitMediationService
{
    Task<GitMediationResult> CreateBranchAsync(Guid? tenantId, string repo, CreateBranchRequest body, CancellationToken ct = default);
    Task<GitMediationResult> CreatePullRequestAsync(Guid? tenantId, string repo, CreatePrRequest body, CancellationToken ct = default);
    Task<GitMediationResult> MergePullRequestAsync(Guid? tenantId, string repo, int prNumber, MergePrRequest body, CancellationToken ct = default);
    Task<GitMediationResult> UpdateIssueAsync(Guid? tenantId, string repo, int issueNumber, UpdateIssueRequest body, CancellationToken ct = default);
    Task<GitMediationResult> GetPullRequestCommentsAsync(Guid? tenantId, string repo, int prNumber, string correlationId, CancellationToken ct = default);

    /// <summary>
    /// The answers to Tamma's clarifying questions posted on an issue: people's comments
    /// after Tamma's latest clarification comment (questions or hand-off), keeping only
    /// substantive replies from someone allowed to answer (issue author, or write access and
    /// up). Read op — guard→token→platform→one event. Returned as <c>Comments</c>, oldest first.
    /// </summary>
    Task<GitMediationResult> ListClarificationAnswersAsync(Guid? tenantId, string repo, int issueNumber, string correlationId, CancellationToken ct = default);

    /// <summary>
    /// Whether <paramref name="commenterLogin"/> may answer Tamma's clarifying questions on
    /// <paramref name="repo"/>: never a bot or Tamma's own identity; the repo OWNER, the issue
    /// author, or anyone the permission lookup shows with write access or more (GitHub
    /// MEMBER / COLLABORATOR included — they can be read-only). A failed lookup is reported as
    /// <see cref="AnswererCheck.LookupFailed"/>, not as a refusal; callers must still ignore
    /// the comment (fail closed).
    /// </summary>
    Task<AnswererCheck> CheckAnswererAsync(Guid? tenantId, string repo, string commenterLogin, string? authorAssociation, bool authoredIssue, CancellationToken ct = default);

    /// <summary>
    /// Story 43-12 — read a PR's details (its base/target branch) so the merge gate
    /// can resolve the per-target catalog key (<c>git.merge.dev|qa|main</c>) BEFORE
    /// deciding. Read op — guard→token→platform→one event. On any failure the
    /// result's <see cref="GitMediationResult.TargetBranch"/> is null and the caller
    /// (the selector) fails closed to <c>git.merge.main</c>.
    /// </summary>
    Task<GitMediationResult> GetPullRequestAsync(Guid? tenantId, string repo, int prNumber, string correlationId, CancellationToken ct = default);

    // Story 38 (Phase 1) — GitHub "extra ops" the engine's context/debug/integration
    // activities call on the composite today, mediated on the same plane.

    /// <summary>Read recent commits on <paramref name="branch"/> (optionally
    /// <paramref name="since"/>). Read op — guard→token→platform→one event.</summary>
    Task<GitMediationResult> GetCommitsAsync(Guid? tenantId, string repo, string branch, DateTime? since, string correlationId, CancellationToken ct = default);

    /// <summary>Read the file changes on <paramref name="branch"/> relative to
    /// <paramref name="baseBranch"/>, else the repo default. Read op — guard→token→platform→one event.</summary>
    Task<GitMediationResult> GetFileChangesAsync(Guid? tenantId, string repo, string branch, string correlationId, CancellationToken ct = default, string? baseBranch = null);

    /// <summary>Delete <paramref name="branchName"/> (the standalone delete the
    /// composite exposes, distinct from the verified post-merge delete). Write op.</summary>
    Task<GitMediationResult> DeleteBranchAsync(Guid? tenantId, string repo, string branchName, string correlationId, CancellationToken ct = default);

    /// <summary>branch-cleanup — list the repo's Tamma branches (<c>tamma/</c>, <c>adl/</c>) with
    /// what the cleanup rules need: protection, PRs, the authors of the branch's own commits and
    /// its newest commit time. A failed read for one branch marks that branch incomplete (the
    /// caller keeps it). Read op — guard→token→platform→one event (counts only).</summary>
    Task<GitMediationResult> ScanBranchesForCleanupAsync(Guid? tenantId, string repo, string correlationId, CancellationToken ct = default);

    /// <summary>
    /// The release flow's starting read: the latest published release, the commits on
    /// <paramref name="baseBranch"/> since it, and what blocks a release now (open
    /// <c>tamma:release-blocker</c> issues, a red main). Read op.
    /// </summary>
    Task<GitMediationResult> GetReleaseChangesAsync(Guid? tenantId, string repo, string baseBranch, string correlationId, CancellationToken ct = default);

    /// <summary>
    /// Epic 38 follow-up #21 — create a GitHub release/tag for the shipped version
    /// (the deployment-pipeline release step). Write op —
    /// guard→token→platform→one-event.
    /// </summary>
    Task<GitMediationResult> CreateReleaseAsync(Guid? tenantId, string repo, CreateReleaseRequest body, CancellationToken ct = default);

    // ============================================================
    // Story 31-13 — the 7 PR-lifecycle verbs, each on the same
    // guard→token→platform→exactly-one-terminal-event plane.
    // ============================================================

    /// <summary>Close an open PR (PATCH state=closed). Reversible via reopen. Write op.</summary>
    Task<GitMediationResult> ClosePullRequestAsync(Guid? tenantId, string repo, int prNumber, ClosePrRequest body, CancellationToken ct = default);

    /// <summary>Reopen a closed PR (PATCH state=open). The inverse of close. Write op.</summary>
    Task<GitMediationResult> ReopenPullRequestAsync(Guid? tenantId, string repo, int prNumber, ReopenPrRequest body, CancellationToken ct = default);

    /// <summary>Post an issue-style comment on the PR (a PR IS an issue on GitHub). Write op.</summary>
    Task<GitMediationResult> CommentOnPullRequestAsync(Guid? tenantId, string repo, int prNumber, PrCommentRequest body, CancellationToken ct = default);

    /// <summary>Post a review comment anchored to a diff line. Write op.</summary>
    Task<GitMediationResult> ReviewCommentOnPullRequestAsync(Guid? tenantId, string repo, int prNumber, PrReviewCommentRequest body, CancellationToken ct = default);

    /// <summary>Request reviewers for the PR (failure surfaced, not swallowed). Write op.</summary>
    Task<GitMediationResult> RequestPullRequestReviewersAsync(Guid? tenantId, string repo, int prNumber, PrReviewersRequest body, CancellationToken ct = default);

    /// <summary>Add and/or remove PR labels in ONE op (D2 — first failure is a loud typed failure). Write op.</summary>
    Task<GitMediationResult> UpdatePullRequestLabelsAsync(Guid? tenantId, string repo, int prNumber, PrLabelsRequest body, CancellationToken ct = default);

    /// <summary>
    /// The PR's open review threads that need an answer from Tamma (pr-review-feedback):
    /// unresolved, not outdated, and the latest comment is from someone with write access or
    /// a known review bot, not from Tamma. Also returns the people whose latest review
    /// requested changes. Read op.
    /// </summary>
    Task<GitMediationResult> ListReviewThreadsAsync(Guid? tenantId, string repo, int prNumber, string correlationId, CancellationToken ct = default);

    /// <summary>Reply inside a review thread and, when asked, resolve it. A resolve the
    /// platform refuses is reported as a failure. Write op.</summary>
    Task<GitMediationResult> ReplyToReviewThreadAsync(Guid? tenantId, string repo, int prNumber, ReviewThreadReplyRequest body, CancellationToken ct = default);

    /// <summary>Toggle the PR's draft state (GraphQL-backed on GitHub). Write op.</summary>
    Task<GitMediationResult> SetPullRequestDraftAsync(Guid? tenantId, string repo, int prNumber, PrDraftRequest body, CancellationToken ct = default);

    /// <summary>branch-sync — update a PR branch from its base when needed. Outcomes:
    /// <c>UpToDate</c>, <c>Updated</c>, <c>Conflict</c> (all success), or an error.</summary>
    Task<GitMediationResult> SyncPullRequestBranchAsync(Guid? tenantId, string repo, int prNumber, SyncBranchRequest body, CancellationToken ct = default);

    /// <summary>branch-sync (base pushed) — confirmed conflicts on open Tamma pull requests that target
    /// <paramref name="baseBranch"/>, or null when the tenant may not use the repo or the
    /// platform cannot list them. Read only; no audit event.</summary>
    Task<IReadOnlyList<Tamma.Platforms.Abstractions.Models.PullRequest>?> ListConflictingTammaPullRequestsAsync(Guid? tenantId, string repo, string baseBranch, CancellationToken ct = default);
}

/// <summary>The answer to "may this commenter answer Tamma's clarifying questions?".</summary>
public enum AnswererCheck
{
    /// <summary>The commenter may answer.</summary>
    Allowed,

    /// <summary>The commenter may not answer (not the author, no write access, a bot, or Tamma).</summary>
    NotAllowed,

    /// <summary>The check could not be completed (permission read failed). Fail closed.</summary>
    LookupFailed,
}
