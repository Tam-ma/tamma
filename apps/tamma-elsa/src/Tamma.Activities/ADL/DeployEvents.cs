namespace Tamma.Activities.ADL;

/// <summary>
/// Central catalogue of the <c>DEPLOY.*</c> DCB event types emitted by the
/// built-out <c>deployment-pipeline</c> workflow (step 15 of the autonomous loop
/// — post-merge dev → staging → production promotion) via
/// <see cref="EmitDeploymentEventActivity"/>.
///
/// <para>The deploy stage is issue-scoped, so deploy events land in the tenant
/// <c>domain_events</c> store (first-class <c>IssueNumber</c> column). Events are
/// emitted via <c>TammaEventEmitter.Emit</c> into the workflow's
/// <c>tamma:events</c> transient list and persisted <i>durably</i> by the engine
/// event drain (<c>EventPersistenceMiddleware</c> + <c>EventDrain</c>) — the same
/// pattern <see cref="EmitMergeEventActivity"/> / <see cref="EmitMergeApprovalEventActivity"/>
/// use. No activity holds a DB / repository dependency of its own (none is
/// registered in the Elsa engine — a directly-injected <c>IEventRepository</c>
/// would be inert and silently drop the event).</para>
///
/// <para>Closes the audit gap (completeness audit item 2): the prior pipeline
/// emitted <b>zero</b> events, breaking the SOC2 / time-travel requirement and
/// the auditor journey (filter by deployment events, reconstruct deploy-time
/// state). Every meaningful edge now emits a typed event.</para>
///
/// <para>Type pattern follows the platform's <c>AGGREGATE.ACTION.STATUS</c>
/// convention.</para>
/// </summary>
public static class DeployEvents
{
    /// <summary>A deploy stage (dev/staging/production) began dispatching.</summary>
    public const string StageStarted = "DEPLOY.STAGE.STARTED";

    /// <summary>A deploy stage reported success and was promoted.</summary>
    public const string StageSuccess = "DEPLOY.STAGE.SUCCESS";

    /// <summary>
    /// A deploy stage failed — missing / unparseable / empty result, a dispatch
    /// error, or an explicit <c>status:"failed"</c>. Loud (error-status) so the
    /// loop never reports a silent false success (completeness audit item 1).
    /// </summary>
    public const string StageFailed = "DEPLOY.STAGE.FAILED";

    /// <summary>The whole pipeline reached the success terminal (all stages OK).</summary>
    public const string PipelineSuccess = "DEPLOY.PIPELINE.SUCCESS";

    /// <summary>The pipeline terminated on a failed stage. Loud (error-status).</summary>
    public const string PipelineFailed = "DEPLOY.PIPELINE.FAILED";

    /// <summary>A human production-approval gate suspended on its bookmark.</summary>
    public const string ProductionApprovalRequested = "DEPLOY.PRODUCTION.APPROVAL_REQUESTED";

    /// <summary>A human approved the production deploy at the gate.</summary>
    public const string ProductionApproved = "DEPLOY.PRODUCTION.APPROVED";

    /// <summary>
    /// A human rejected the production deploy (or the gate received an invalid
    /// decision). Loud (error-status) — never a silent promote.
    /// </summary>
    public const string ProductionRejected = "DEPLOY.PRODUCTION.REJECTED";

    /// <summary>Story 43-19 — a non-prod stage (dev/staging) approval gate suspended on its stage-scoped bookmark.</summary>
    public const string StageApprovalRequested = "DEPLOY.STAGE.APPROVAL_REQUESTED";

    /// <summary>Story 43-19 — a human approved a non-prod stage (dev/staging) deploy at its gate.</summary>
    public const string StageApproved = "DEPLOY.STAGE.APPROVED";

    /// <summary>
    /// Story 43-19 — a non-prod stage (dev/staging) deploy was rejected by a human, received
    /// an invalid decision, or was denied by the autonomy gate. Loud (error-status).
    /// </summary>
    public const string StageRejected = "DEPLOY.STAGE.REJECTED";

    /// <summary>A non-prod stage (dev/staging) approval is still undecided past its window; a person is asked. The gate keeps waiting.</summary>
    public const string StageApprovalEscalated = "DEPLOY.STAGE.APPROVAL_ESCALATED";

    /// <summary>The production approval is still undecided past its window; a person is asked. The gate keeps waiting.</summary>
    public const string ProductionApprovalEscalated = "DEPLOY.PRODUCTION.APPROVAL_ESCALATED";

    /// <summary>A production rollback began (revert to the previous release).</summary>
    public const string RollbackStarted = "DEPLOY.ROLLBACK.STARTED";

    /// <summary>A production rollback completed.</summary>
    public const string RollbackSuccess = "DEPLOY.ROLLBACK.SUCCESS";

    /// <summary>
    /// A production rollback itself failed — a critical operator-attention event.
    /// Loud (error-status).
    /// </summary>
    public const string RollbackFailed = "DEPLOY.ROLLBACK.FAILED";

    /// <summary>
    /// Story 41-31 — the rollback target was found in the deploy history (data: <c>targetRef</c>,
    /// <c>targetTag</c>, <c>resolvedFromEventId</c>, <c>fromRef</c>, <c>source</c>).
    /// </summary>
    public const string RollbackTargetResolved = "DEPLOY.ROLLBACK.TARGET_RESOLVED";

    /// <summary>
    /// Story 41-31 — no known-good release could be found, or the history could not be read.
    /// Loud (error-status). <c>emergency-rollback</c> stops here; the pipeline's in-flight
    /// rollback still runs without a target, as it did before.
    /// </summary>
    public const string RollbackTargetUnresolved = "DEPLOY.ROLLBACK.TARGET_UNRESOLVED";

    /// <summary>
    /// Story 41-22 (review F4) — the target was found, but a release name read back from the
    /// history is not a commit SHA, tag or branch name, so nothing was rolled back. Ends the run
    /// after <see cref="RollbackTargetResolved"/>, so a caller looking up the rollback reads it as
    /// ended, not still waiting. Loud (error-status).
    /// </summary>
    public const string RollbackTargetRefused = "DEPLOY.ROLLBACK.TARGET_REFUSED";

    /// <summary>Story 41-31 — <c>emergency-rollback</c> is waiting for a person to approve.</summary>
    public const string RollbackApprovalRequested = "DEPLOY.ROLLBACK.APPROVAL_REQUESTED";

    /// <summary>Story 41-31 — a person approved the rollback.</summary>
    public const string RollbackApproved = "DEPLOY.ROLLBACK.APPROVED";

    /// <summary>
    /// Story 41-31 — the rollback did not run: a person rejected it, the action gate refused it,
    /// or nobody answered in time (data <c>reason</c>). Loud (error-status).
    /// </summary>
    public const string RollbackRejected = "DEPLOY.ROLLBACK.REJECTED";

    /// <summary>
    /// Epic 38 follow-up #21 — a git-platform release/tag was created for the
    /// shipped version (the deployment-pipeline release step). Emitted by
    /// <see cref="CreateReleaseActivity"/> after a successful production deploy.
    /// </summary>
    public const string ReleaseCreatedSuccess = "RELEASE.CREATED.SUCCESS";

    /// <summary>
    /// Epic 38 follow-up #21 — the release/tag create failed. Loud (error-status) —
    /// the deploy itself still succeeded, but the release annotation is surfaced as
    /// a failure (never silently swallowed).
    /// </summary>
    public const string ReleaseCreatedFailed = "RELEASE.CREATED.FAILED";

    /// <summary>
    /// A <c>*.FAILED</c> / <c>*.REJECTED</c> deploy event carries an
    /// <c>error</c> status; everything else (<c>*.SUCCESS</c> /
    /// <c>*.STARTED</c> / <c>*.APPROVED</c> / <c>*.APPROVAL_REQUESTED</c>) is
    /// <c>success</c>. A failed/rejected deploy is a loud audit row, NOT a false
    /// success (no-silent-failure rule).
    /// </summary>
    public static bool IsFailureType(string type)
        => type is StageFailed or StageRejected or PipelineFailed or ProductionRejected or RollbackFailed or ReleaseCreatedFailed
            or RollbackTargetUnresolved or RollbackTargetRefused or RollbackRejected;

    /// <summary>
    /// Parse a tenant id from the loose string form threaded through the workflow
    /// inputs. Returns <c>null</c> for empty / single-user / unparseable values
    /// (deploy events in single-user mode are platform-scope, TenantId null).
    /// </summary>
    public static Guid? ParseTenantId(string? tenantId)
        => Guid.TryParse(tenantId, out var g) ? g : null;
}
