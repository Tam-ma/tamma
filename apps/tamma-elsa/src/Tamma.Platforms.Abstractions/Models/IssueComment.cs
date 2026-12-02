namespace Tamma.Platforms.Abstractions.Models;

/// <summary>
/// Comment on an issue or PR (platforms treat issue comments and PR
/// review-thread comments uniformly enough for one shape — file/line
/// review comments are distinct, see
/// <see cref="IGitPlatformClient.CreatePullRequestReviewCommentAsync"/>).
/// </summary>
/// <param name="AuthorAssociation">The author's relation to the repo when the platform
/// reports it (GitHub <c>author_association</c>: OWNER, MEMBER, COLLABORATOR, CONTRIBUTOR,
/// NONE …). Null when the platform does not report it.</param>
/// <param name="AuthorIsBot">True when the platform flags the author as a bot account.</param>
public sealed record IssueComment(
    string Id,
    string Body,
    string AuthorLogin,
    DateTimeOffset CreatedAt,
    string? AuthorAssociation = null,
    bool AuthorIsBot = false);

/// <summary>A user's access level on a repository, coarsened across platforms.</summary>
public enum RepoPermission
{
    None = 0,
    Read = 1,
    Write = 2,
    Admin = 3,
}
