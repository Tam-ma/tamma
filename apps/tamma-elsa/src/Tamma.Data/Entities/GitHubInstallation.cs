namespace Tamma.Data.Entities;

public class GitHubInstallation
{
    public Guid Id { get; set; }
    public long InstallationId { get; set; }
    public string AccountLogin { get; set; } = null!;

    /// <summary>
    /// GitHub account type. Constrained to <c>User | Organization</c> via a
    /// CHECK constraint (matches TS migration 001).
    /// </summary>
    public string AccountType { get; set; } = null!;

    /// <summary>
    /// GitHub App ID. Widened to <c>bigint</c> (long) to match TS — App IDs
    /// are bigint in the GitHub API, and narrowing to int32 leaves no
    /// headroom.
    /// </summary>
    public long AppId { get; set; }

    public string? AppSlug { get; set; }
    public string Permissions { get; set; } = "{}";

    /// <summary>
    /// Installation settings (Story 18-4 AC5) as jsonb: default branch, auto-run,
    /// trigger labels. Read and written through <see cref="InstallationSettings"/>.
    /// </summary>
    public string Settings { get; set; } = "{}";
    public DateTime? SuspendedAt { get; set; }

    /// <summary>The organization it is linked to. Set only by the install callback, once GitHub confirmed who installed it.</summary>
    public Guid? TenantId { get; set; }

    /// <summary>GitHub's id of the person who installed it, from the signed <c>installation</c> webhook.</summary>
    public long? InstalledByGitHubId { get; set; }

    public DateTime CreatedAt { get; set; }
    public DateTime UpdatedAt { get; set; }

    public ICollection<GitHubInstallationRepo> Repos { get; set; } = [];
}
