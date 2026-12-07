namespace Tamma.Platforms.Abstractions.Models;

/// <summary>
/// CI run / pipeline / build record. Status + conclusion strings are
/// kept verbatim from the platform — drivers should NOT re-interpret
/// values into a normalized enum because each platform has different
/// vocabulary (queued/in_progress/completed for GitHub vs.
/// pending/running/success/failed/canceled/skipped/manual for
/// GitLab). Callers branch on string values per their platform; the
/// abstraction keeps the conclusion as <c>"success"</c>,
/// <c>"failure"</c>, <c>"cancelled"</c>, etc.
/// </summary>
/// <param name="RunId">Platform-scoped run id (string for portability).</param>
/// <param name="Status">Platform-native status string.</param>
/// <param name="Conclusion">Final conclusion (null while running).</param>
/// <param name="HtmlUrl">Browser-facing URL to the run.</param>
/// <param name="StartedAt">When the run started.</param>
/// <param name="CompletedAt">When the run completed (null while running).</param>
/// <param name="RawMetadata">
/// Optional driver-specific fields (GitLab pipeline source, Azure
/// DevOps reason, etc.) — kept as raw JSON text so the record stays
/// immutable + non-disposable. Callers that need structured access
/// can <c>JsonDocument.Parse</c> on demand and dispose locally;
/// drivers should NOT hand back a live <c>JsonDocument</c> from a
/// record because pooled buffers leak.
/// </param>
/// <param name="WorkflowPath">The run's workflow file path, when the platform reports one.</param>
/// <param name="Event">What started the run (e.g. <c>workflow_dispatch</c>), when reported.</param>
/// <param name="HeadSha">The commit the run ran on, when reported.</param>
public sealed record WorkflowRun(
    string RunId,
    string Status,
    string? Conclusion,
    string HtmlUrl,
    DateTimeOffset StartedAt,
    DateTimeOffset? CompletedAt,
    string? RawMetadata,
    string? WorkflowPath = null,
    string? Event = null,
    // The run's display title (GitHub: `display_title`, the workflow's run-name). The Tamma
    // runner puts its session id in it, which tells runs on a shared ref apart. Null when
    // the platform reports none.
    string? DisplayTitle = null,
    // The commit the run ran on (GitHub/Gitea `head_sha`, GitLab `sha`). Null when the
    // platform reports none. The debugging workflow checks it is the fix commit.
    string? HeadSha = null);
