using Tamma.Activities.LlmCall.Models;
using PModels = Tamma.Platforms.Abstractions.Models;

namespace Tamma.Api.Services.Git;

/// <summary>
/// Which pull request review threads pr-review-feedback answers, and whom it asks to review
/// again. Comments count from anyone with write access (checked by the caller) plus the known
/// review bots below. Tamma's own comments never count.
/// </summary>
public static class ReviewFeedbackPolicy
{
    /// <summary>Review bots whose comments count, by login without the <c>[bot]</c> suffix.</summary>
    public static readonly IReadOnlySet<string> KnownBots = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "coderabbitai",
        "copilot-pull-request-reviewer",
        "github-advanced-security",
        "gemini-code-assist",
        "chatgpt-codex-connector",
        "claude",
        "cursor",
        "greptile-apps",
        "sourcery-ai",
        "deepsource-io",
        "qodo-merge-pro",
        "sonarqubecloud",
    };

    public static bool IsKnownBot(string? login)
    {
        if (string.IsNullOrWhiteSpace(login)) return false;
        var name = login.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase) ? login[..^5] : login;
        return KnownBots.Contains(name);
    }

    /// <summary>Unresolved, not outdated, with at least one comment.</summary>
    public static bool IsOpen(PModels.ReviewThread thread)
        => !thread.IsResolved && !thread.IsOutdated && thread.Comments.Count > 0;

    public static ReviewThreadDto ToDto(PModels.ReviewThread thread, IReadOnlyList<PModels.ReviewThreadComment>? eligible = null) => new()
    {
        Id = thread.Id,
        Path = thread.Path,
        Line = thread.Line,
        IsBot = thread.Comments.Count > 0 && IsBotLogin(thread.Comments[0]),
        Comments = (eligible ?? thread.Comments)
            .Select(c => new ReviewThreadCommentDto { Author = c.AuthorLogin, IsBot = IsBotLogin(c), Body = c.Body })
            .ToList(),
    };

    /// <summary>People (not bots) whose latest approve / request-changes / dismiss review
    /// requested changes. Comment-only and pending reviews do not change a reviewer's state.</summary>
    public static IReadOnlyList<string> ChangesRequestedBy(IEnumerable<PModels.PullRequestReview> reviews)
    {
        var latest = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var r in reviews.OrderBy(r => r.SubmittedAt ?? DateTimeOffset.MinValue))
        {
            if (r.AuthorIsBot || r.AuthorLogin.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase)) continue;
            if (r.State is PModels.PullRequestReviewStates.Commented or PModels.PullRequestReviewStates.Pending) continue;
            latest[r.AuthorLogin] = r.State;
        }
        return latest.Where(kv => kv.Value == PModels.PullRequestReviewStates.ChangesRequested).Select(kv => kv.Key).ToList();
    }

    private static bool IsBotLogin(PModels.ReviewThreadComment c)
        => c.AuthorIsBot || c.AuthorLogin.EndsWith("[bot]", StringComparison.OrdinalIgnoreCase);
}
