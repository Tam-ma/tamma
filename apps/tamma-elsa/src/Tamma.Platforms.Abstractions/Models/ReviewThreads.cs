namespace Tamma.Platforms.Abstractions.Models;

/// <summary>One comment in a pull request review thread.</summary>
/// <param name="AuthorIsBot">True when the platform flags the author as a bot account.</param>
/// <param name="AuthorAssociation">The author's relation to the repo when the platform reports
/// it (GitHub OWNER / MEMBER / COLLABORATOR / CONTRIBUTOR / NONE); null otherwise.</param>
public sealed record ReviewThreadComment(
    string Id,
    string Body,
    string AuthorLogin,
    bool AuthorIsBot,
    string? AuthorAssociation,
    DateTimeOffset CreatedAt);

/// <summary>
/// A pull request review thread: a line-anchored conversation that can be replied to and
/// resolved as a unit. <see cref="Id"/> is the platform's thread id (GitHub: the GraphQL node
/// id), used by <see cref="IGitPlatformClient.ReplyToReviewThreadAsync"/> and
/// <see cref="IGitPlatformClient.ResolveReviewThreadAsync"/>. Comments are oldest first.
/// </summary>
/// <param name="IsOutdated">The code the thread points at has changed since it was written.</param>
public sealed record ReviewThread(
    string Id,
    bool IsResolved,
    bool IsOutdated,
    string? Path,
    int? Line,
    IReadOnlyList<ReviewThreadComment> Comments);

/// <summary>A submitted pull request review.</summary>
/// <param name="State">Normalized: <c>approved</c>, <c>changes_requested</c>, <c>commented</c>,
/// <c>dismissed</c> or <c>pending</c>.</param>
public sealed record PullRequestReview(
    string AuthorLogin,
    bool AuthorIsBot,
    string State,
    DateTimeOffset? SubmittedAt);

/// <summary>Normalized <see cref="PullRequestReview.State"/> values.</summary>
public static class PullRequestReviewStates
{
    public const string Approved = "approved";
    public const string ChangesRequested = "changes_requested";
    public const string Commented = "commented";
    public const string Dismissed = "dismissed";
    public const string Pending = "pending";
}
