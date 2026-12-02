using System.Text.Json.Serialization;

namespace Tamma.Platforms.GitHub.Dtos;

internal sealed class GitHubReviewDto
{
    [JsonPropertyName("user")] public GitHubOwnerDto? User { get; set; }
    /// <summary><c>APPROVED</c> | <c>CHANGES_REQUESTED</c> | <c>COMMENTED</c> | <c>DISMISSED</c> | <c>PENDING</c>.</summary>
    [JsonPropertyName("state")] public string? State { get; set; }
    [JsonPropertyName("submitted_at")] public DateTimeOffset? SubmittedAt { get; set; }
}
