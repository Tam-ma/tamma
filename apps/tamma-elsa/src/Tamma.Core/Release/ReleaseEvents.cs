namespace Tamma.Core.Release;

/// <summary>
/// <c>RELEASE.*</c> DCB events written by the <c>release</c> workflow. Every event carries the
/// repository in <c>Tags.repository</c> and, once known, the version in <c>Tags.version</c>.
/// The deployment pipeline's own <c>RELEASE.CREATED.*</c> events are separate.
/// </summary>
public static class ReleaseEvents
{
    public const string Started = "RELEASE.RUN.STARTED";
    public const string SkippedNothingNew = "RELEASE.SKIPPED.NOTHING_NEW";
    public const string PlannedSuccess = "RELEASE.PLANNED.SUCCESS";
    public const string Blocked = "RELEASE.RUN.BLOCKED";
    public const string PrOpened = "RELEASE.PR.OPENED";
    public const string Rejected = "RELEASE.RUN.REJECTED";
    public const string TaggedSuccess = "RELEASE.TAGGED.SUCCESS";
    public const string DeployDispatched = "RELEASE.DEPLOY.DISPATCHED";
    public const string Failed = "RELEASE.RUN.FAILED";

    /// <summary>Run outcomes (the workflow's <c>outcome</c> output).</summary>
    public static class Outcomes
    {
        public const string Released = "released";
        public const string NothingNew = "nothing_new";
        public const string Blocked = "blocked";
        public const string Rejected = "rejected";
        public const string NeedsHuman = "needs_human";
        /// <summary>The release is tagged and published, but the deployment did not succeed.</summary>
        public const string DeployFailed = "deploy_failed";
        public const string Failed = "failed";
    }

    /// <summary>One run per repository: the workflow instance correlation id.</summary>
    public static string CorrelationId(string? tenantId, string repository)
        => $"release-{(string.IsNullOrWhiteSpace(tenantId) ? "none" : tenantId)}-{repository}";

    public static bool IsFailureEvent(string type) => type is Failed or Blocked or Rejected;
}
