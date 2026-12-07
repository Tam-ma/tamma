using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Attributes;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.ADL;

/// <summary>
/// Bookmark-based human <b>PRODUCTION DEPLOY APPROVAL GATE</b> (PRD FR-32 +
/// "Smart Friction" strategic checkpoint before production). Reached when the
/// autonomy gate resolves <c>effect:deploy.prod</c> BELOW the dial, or when the
/// <c>Deployment:RequireProdApproval</c> operator override is set — since the
/// 2026-08-18 owner directive the dial decides, and mode no longer forces this
/// wait (a business-mode deployment with the dial at 90+ deploys under the
/// orchestrator). Suspends the
/// <c>deployment-pipeline</c> before the production stage until a human decides
/// whether to <i>approve</i> or <i>reject</i> the prod deploy, then surfaces that
/// decision (+ approver + feedback) as a typed outcome the parent flowchart
/// branches on.
///
/// <para>Modelled on <see cref="WaitForMergeApprovalActivity"/>. Resume via the
/// tenant+repo-scoped bookmark
/// <c>adl-deploy-prod-approval-{tenant}-{repo}-{issue}-{mergeSha}</c> (SECURITY —
/// see <see cref="BookmarkName"/>) with the workflow input keys
/// <c>{ decision, feedback, approver }</c>.</para>
///
/// <para>Outcomes (the parent routes each to a distinct edge — no fall-through):
/// <list type="bullet">
///   <item><description><c>Approve</c> — approved to deploy to production.</description></item>
///   <item><description><c>Reject</c> — production deploy rejected.</description></item>
///   <item><description><c>Invalid</c> — unknown / empty decision. Emitted
///     instead of silently defaulting to "approve" (no-silent-failure /
///     fail-closed rule); the parent routes it to the prod-failure terminal, NOT
///     to a deploy.</description></item>
/// </list></para>
///
/// <para><b>No silent expiry.</b> This gate runs after the PR is merged, so it must not fail
/// delivered work by timing out. When nobody has decided within
/// <see cref="EscalationConfigKey"/> (default <see cref="DefaultEscalationMinutes"/>) it emits
/// <c>DEPLOY.*.APPROVAL_ESCALATED</c> (needs a person), keeps the decision bookmark armed, and
/// reminds again on the <see cref="WaitReminders"/> back-off schedule. Cancelling is an
/// explicit decision: <c>cancel</c> (or <c>reject</c>) ends the stage without deploying.</para>
///
/// <para>Events: this is a <see cref="TammaOutcomeActivity"/> with
/// <c>EventType = DEPLOY.PRODUCTION.APPROVAL_REQUESTED</c>, so the engine
/// auto-emits <c>DEPLOY.PRODUCTION.APPROVAL_REQUESTED.STARTED</c> at suspend and
/// <c>…FAILED</c> on exception. The decision itself is emitted as a
/// <c>DEPLOY.PRODUCTION.APPROVED</c> / <c>DEPLOY.PRODUCTION.REJECTED</c> DCB event
/// on the resuming edge (see <see cref="EmitDeploymentEventActivity"/> in the
/// workflow graph) so the approver / feedback context is captured durably.</para>
/// </summary>
[Activity(
    "Tamma.ADL",
    "Wait For Deployment Approval",
    "Suspend the deployment pipeline and wait for a stage-scoped approve/reject decision",
    Kind = ActivityKind.Task
)]
[FlowNode("Approve", "Reject", "Invalid")]
public class WaitForDeploymentApprovalActivity : TammaOutcomeActivity
{
    /// <summary>Config key: minutes without a decision before the gate escalates.</summary>
    public const string EscalationConfigKey = "Deployment:ApprovalEscalationMinutes";

    /// <summary>Default escalation window (24h).</summary>
    public const int DefaultEscalationMinutes = 1440;

    /// <summary>The explicit cancel decision: ends the stage without deploying.</summary>
    public const string DecisionCancel = "cancel";

    /// <summary>Recognised decisions (case-insensitive). Anything else → <c>Invalid</c>.</summary>
    public const string DecisionApprove = "approve";
    public const string DecisionReject = "reject";

    /// <summary>Canonical stage names supported by <c>DeploymentPipelineWorkflow</c> (Dev → Staging → Production).</summary>
    public const string StageDev = "dev";
    public const string StageStaging = "staging";
    public const string StageProduction = "production";

    /// <summary>The live pipeline stages: dev, staging, production. <c>qa</c> is not a pipeline stage.</summary>
    public static readonly IReadOnlyList<string> SupportedStages =
        new[] { StageDev, StageStaging, StageProduction };

    /// <summary>
    /// Production gates keep emitting <c>DEPLOY.PRODUCTION.APPROVAL_REQUESTED</c> (AC4);
    /// Dev and Staging gates emit <c>DEPLOY.STAGE.APPROVAL_REQUESTED</c> with their <c>stage</c>
    /// recorded in <see cref="BuildStartData"/>.
    /// </summary>
    public override string? EventType
    {
        get
        {
            var literal = Stage?.Expression?.Value?.ToString();
            return string.IsNullOrWhiteSpace(literal)
                   || string.Equals(literal, StageProduction, StringComparison.OrdinalIgnoreCase)
                   || string.Equals(literal, "prod", StringComparison.OrdinalIgnoreCase)
                ? DeployEvents.ProductionApprovalRequested
                : DeployEvents.StageApprovalRequested;
        }
    }

    [Input(Description = "Issue number for bookmark identification")]
    public Input<int> IssueNumber { get; set; } = default!;

    /// <summary>
    /// Story 43-19 — deploy stage this gate protects (<c>dev</c> | <c>staging</c> |
    /// <c>production</c>). Folded into the bookmark name so a Dev approval can never
    /// resume Staging or production. Defaults to <c>production</c> so existing prod callers
    /// and tests stay unchanged.
    /// </summary>
    [Input(Description = "Deploy stage (dev | staging | production; defaults to production)")]
    public Input<string?> Stage { get; set; } = new(StageProduction);

    /// <summary>
    /// Merged commit SHA being deployed — folded into the bookmark name so a
    /// re-deploy of a different SHA on the same issue can't resume a stale gate.
    /// </summary>
    [Input(Description = "Merged commit SHA (bookmark scoping — distinguishes re-deploys)")]
    public Input<string?> MergeSha { get; set; } = new((string?)null);

    /// <summary>
    /// Tenant id (the workflow's <c>TenantId</c> variable, a GUID string or empty
    /// for single-user). Folded into the bookmark name so two tenants on the same
    /// issue/SHA can never share — and so collide on — a bookmark. The resume
    /// caller (scoped to ITS tenant) can only target a bookmark whose name carries
    /// its own tenant id.
    /// </summary>
    [Input(Description = "Tenant id (bookmark scoping — prevents cross-tenant collision)")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    /// <summary>
    /// Repository slug (<c>owner/repo</c>). Folded into the bookmark name alongside
    /// the tenant id so the same issue/SHA across different repos can't collide.
    /// </summary>
    [Input(Description = "Repository slug (bookmark scoping — prevents cross-repo collision)")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    /// <summary>
    /// Release tag (<c>vX.Y.Z</c>) when the deployment comes from the release flow, which has
    /// no issue. When set, the bookmark is keyed on the release instead of issue + SHA
    /// (<c>adl-deploy-{stage}-approval-{tenant}-{repo}-release-{tag}</c>), so a person can
    /// answer the gate with the tag.
    /// </summary>
    [Input(Description = "Release tag (keys the bookmark on the release instead of the issue)")]
    public Input<string?> ReleaseTag { get; set; } = new((string?)null);

    [Output(Description = "Approval decision (approve|reject|invalid)")]
    public Output<string?> Decision { get; set; } = default!;

    [Output(Description = "Feedback from approver")]
    public Output<string?> Feedback { get; set; } = default!;

    [Output(Description = "Approver identity captured from the resume payload")]
    public Output<string?> Approver { get; set; } = default!;

    [JsonConstructor]
    public WaitForDeploymentApprovalActivity() { }

    public WaitForDeploymentApprovalActivity(ILogger<WaitForDeploymentApprovalActivity> logger)
    {
        Logger = logger;
    }

    /// <summary>
    /// Validate and canonicalise a deploy stage token. Null / whitespace defaults to
    /// <see cref="StageProduction"/> so pre-43-19 callers that omit <c>stage</c> keep
    /// targeting the production gate (AC4). <c>"prod"</c> is accepted as an alias for
    /// <c>"production"</c>. Any other token (for example <c>qa</c> or <c>uat</c>)
    /// tokens return <c>false</c>.
    /// </summary>
    public static bool TryNormalizeStage(string? stage, out string canonical)
    {
        if (string.IsNullOrWhiteSpace(stage))
        {
            canonical = StageProduction;
            return true;
        }

        switch (stage.Trim().ToLowerInvariant())
        {
            case StageDev:
                canonical = StageDev;
                return true;
            case StageStaging:
                canonical = StageStaging;
                return true;
            case StageProduction:
            case "prod":
                canonical = StageProduction;
                return true;
            default:
                canonical = string.Empty;
                return false;
        }
    }

    /// <summary>
    /// Stage segment embedded in the bookmark name: <c>dev</c>, <c>staging</c>, or
    /// <c>prod</c> (preserving the pre-43-19 <c>adl-deploy-prod-approval-…</c>
    /// bookmark key verbatim for production).
    /// </summary>
    public static string BookmarkStageSegment(string? stage)
    {
        if (TryNormalizeStage(stage, out var canonical))
        {
            return canonical == StageProduction ? "prod" : canonical;
        }
        return WaitForMergeApprovalActivity.NormalizeSegment(stage);
    }

    /// <summary>
    /// Backward-compatible 4-argument overload — targets the <c>production</c> stage
    /// (<c>adl-deploy-prod-approval-{tenant}-{repo}-{issue}-{mergeSha}</c>).
    /// </summary>
    public static string BookmarkName(string? tenantId, string? repository, int issueNumber, string? mergeSha)
        => BookmarkName(tenantId, repository, issueNumber, mergeSha, StageProduction);

    /// <summary>
    /// Canonical, globally-unique, stage-scoped bookmark name for a deployment-pipeline
    /// approval gate (Story 43-19). Includes <paramref name="stage"/> +
    /// <paramref name="tenantId"/> + <paramref name="repository"/> +
    /// <paramref name="mergeSha"/> (in addition to issue) so Dev, Staging, and production
    /// gates in the same pipeline run — as well as different tenants, repos, or commits —
    /// get DISTINCT bookmarks and can never resume each other's wait. Both the activity
    /// (suspend side) and the engine endpoint (resume side) MUST call this single method
    /// so the names match byte-for-byte.
    /// </summary>
    public static string BookmarkName(
        string? tenantId, string? repository, int issueNumber, string? mergeSha, string? stage)
    {
        var stageSeg = BookmarkStageSegment(stage);
        var tenant = WaitForMergeApprovalActivity.NormalizeSegment(tenantId);
        var repo = WaitForMergeApprovalActivity.NormalizeSegment(repository);
        var sha = WaitForMergeApprovalActivity.NormalizeSegment(mergeSha);
        return $"adl-deploy-{stageSeg}-approval-{tenant}-{repo}-{issueNumber}-{sha}";
    }

    /// <summary>
    /// Bookmark name for a gate in a release deployment (no issue). Keyed on stage + tenant +
    /// repo + release tag. A tag points at one commit, so the SHA is not needed. Suspend and
    /// resume sides both call this.
    /// </summary>
    public static string ReleaseBookmarkName(
        string? tenantId, string? repository, string releaseTag, string? stage)
    {
        var stageSeg = BookmarkStageSegment(stage);
        var tenant = WaitForMergeApprovalActivity.NormalizeSegment(tenantId);
        var repo = WaitForMergeApprovalActivity.NormalizeSegment(repository);
        var tag = WaitForMergeApprovalActivity.NormalizeSegment(releaseTag);
        return $"adl-deploy-{stageSeg}-approval-{tenant}-{repo}-release-{tag}-{ReleaseKeyHash(repository, releaseTag)}";
    }

    /// <summary>
    /// Segment normalization folds characters (<c>acme/pay-api</c> and <c>acme/pay_api</c> both
    /// become <c>acme_pay_api</c>), so the readable part alone could let one repo's approval reach
    /// another repo's release gate. A hash of the exact repository (case-insensitive, as platforms
    /// treat it) and the exact tag keeps release keys distinct.
    /// </summary>
    private static string ReleaseKeyHash(string? repository, string releaseTag)
    {
        var exact = $"{(repository ?? "").Trim().ToLowerInvariant()}\n{releaseTag.Trim()}";
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(exact));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>
    /// The one name builder both sides use: the release key when <paramref name="releaseTag"/>
    /// is set, otherwise the issue key.
    /// </summary>
    public static string BookmarkName(
        string? tenantId, string? repository, int issueNumber, string? mergeSha, string? stage, string? releaseTag)
        => string.IsNullOrWhiteSpace(releaseTag)
            ? BookmarkName(tenantId, repository, issueNumber, mergeSha, stage)
            : ReleaseBookmarkName(tenantId, repository, releaseTag, stage);

    protected override Task RunAsync(ActivityExecutionContext context)
    {
        var issueNumber = IssueNumber.Get(context);
        var mergeSha = MergeSha.GetOrDefault(context);
        var tenantId = TenantId.GetOrDefault(context);
        var repository = Repository.GetOrDefault(context);
        var stage = ResolveCanonicalStage(context);
        var releaseTag = ReleaseTag.GetOrDefault(context);
        var bookmarkName = BookmarkName(tenantId, repository, issueNumber, mergeSha, stage, releaseTag);

        Logger?.LogInformation(
            "Creating {Stage} deploy approval bookmark {BookmarkName} for issue #{IssueNumber} (release {ReleaseTag})",
            stage, bookmarkName, issueNumber, string.IsNullOrWhiteSpace(releaseTag) ? "<none>" : releaseTag);

        context.CreateBookmark(
            new CreateBookmarkArgs
            {
                BookmarkName = bookmarkName,
                Callback = OnDeployDecisionAsync,
                AutoBurn = true,
                IncludeActivityInstanceId = false,
            });

        // Durable escalation timer (EF-persisted Delay bookmark, re-armed after a restart).
        context.DelayFor(TimeSpan.FromMinutes(WaitReminders.NextDelayMinutes(ResolveEscalationMinutes(context), 0)), OnEscalationDueAsync);

        return Task.CompletedTask;
    }

    private static int ResolveEscalationMinutes(ActivityExecutionContext context)
        => context.GetService<IConfiguration>()?.GetValue<int?>(EscalationConfigKey) ?? DefaultEscalationMinutes;

    /// <summary>
    /// Nobody decided in time. Escalate to a person and keep waiting: the decision
    /// bookmark stays armed (a late approve / reject / cancel still resumes it) and the
    /// next reminder is scheduled with back-off. Never a failure, never a deploy.
    /// </summary>
    private ValueTask OnEscalationDueAsync(ActivityExecutionContext context)
    {
        var sent = WaitReminders.MarkSent(context);
        var stage = ResolveCanonicalStage(context);
        TammaEventEmitter.Emit(context, this, Logger, BuildEscalationEvent(
            stage, IssueNumber.Get(context), Repository.GetOrDefault(context), MergeSha.GetOrDefault(context),
            TenantId.GetOrDefault(context), sent, ReleaseTag.GetOrDefault(context)));
        Logger?.LogWarning(
            "{Stage} deploy approval for issue #{IssueNumber} still undecided — escalated (reminder {Sent}); the gate keeps waiting",
            stage, IssueNumber.Get(context), sent);
        context.DelayFor(TimeSpan.FromMinutes(WaitReminders.NextDelayMinutes(ResolveEscalationMinutes(context), sent)), OnEscalationDueAsync);
        return ValueTask.CompletedTask;
    }

    /// <summary>The needs-you event for an undecided approval. Pure; exposed for tests.</summary>
    public static TammaEvent BuildEscalationEvent(
        string stage, int issueNumber, string? repository, string? mergeSha, string? tenantId, int remindersSent,
        string? releaseTag = null)
    {
        var isProd = string.Equals(stage, StageProduction, StringComparison.OrdinalIgnoreCase);
        var tags = new Dictionary<string, object?>
        {
            ["issueNumber"] = issueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture),
            ["stage"] = stage,
        };
        if (!string.IsNullOrWhiteSpace(repository)) tags["repository"] = repository;
        if (Guid.TryParse(tenantId, out var t)) tags["tenantId"] = t.ToString("D");
        if (!string.IsNullOrWhiteSpace(releaseTag)) tags["releaseTag"] = releaseTag;
        var data = new Dictionary<string, object?>
        {
            ["stage"] = stage,
            ["mergeSha"] = mergeSha,
            ["remindersSent"] = remindersSent,
            ["needsHuman"] = true,
            ["resumeWith"] = new[] { DecisionApprove, DecisionReject, DecisionCancel },
        };
        // A release deployment has no issue: tell the person to answer with the tag.
        if (!string.IsNullOrWhiteSpace(releaseTag)) data["releaseTag"] = releaseTag;
        return new TammaEvent
        {
            EventType = isProd ? DeployEvents.ProductionApprovalEscalated : DeployEvents.StageApprovalEscalated,
            Status = "started",
            Tags = tags,
            Data = data,
        };
    }

    private async ValueTask OnDeployDecisionAsync(ActivityExecutionContext context)
    {
        var input = context.WorkflowInput;

        var decisionStr = input.TryGetValue("decision", out var d) ? d?.ToString() : null;
        var feedback = input.TryGetValue("feedback", out var f) ? f?.ToString() : null;
        var approver = input.TryGetValue("approver", out var a) ? a?.ToString() : null;

        var (outcome, normalized) = Normalize(decisionStr);

        // Surface the NORMALIZED decision (so downstream edges + the emitted DCB
        // event agree on a canonical token), plus the captured approver/feedback.
        Decision.Set(context, normalized);
        Feedback.Set(context, feedback);
        Approver.Set(context, approver);

        var stage = ResolveCanonicalStage(context);
        Logger?.LogInformation(
            "Deploy decision received for stage {Stage} issue #{IssueNumber}: {Decision} (outcome={Outcome}, approver={Approver})",
            stage, IssueNumber.Get(context), decisionStr ?? "<null>", outcome, approver ?? "<none>");

        await context.CompleteActivityWithOutcomesAsync(outcome);
    }

    private string ResolveCanonicalStage(ActivityExecutionContext context)
    {
        var raw = Stage.GetOrDefault(context);
        return TryNormalizeStage(raw, out var canonical) ? canonical : StageProduction;
    }

    /// <summary>
    /// Map a raw decision string to a typed outcome + canonical token. Unknown /
    /// empty → <c>(Invalid, "invalid")</c> — NEVER a silent "approve" (fail-closed:
    /// an ambiguous decision must NOT promote to any deploy stage). Pure — exposed for
    /// unit testing.
    /// </summary>
    public static (string Outcome, string Normalized) Normalize(string? decision)
        => decision?.Trim().ToLowerInvariant() switch
        {
            DecisionApprove => ("Approve", DecisionApprove),
            DecisionReject => ("Reject", DecisionReject),
            DecisionCancel => ("Reject", DecisionCancel),
            _ => ("Invalid", "invalid"),
        };

    public override Dictionary<string, object?> BuildStartData(ActivityExecutionContext context) => new()
    {
        ["issueNumber"] = IssueNumber.Get(context),
        ["mergeSha"] = MergeSha.GetOrDefault(context) ?? "",
        ["stage"] = ResolveCanonicalStage(context),
        ["releaseTag"] = ReleaseTag.GetOrDefault(context) ?? "",
    };

    public override Dictionary<string, object?> BuildEndData(ActivityExecutionContext context) => new()
    {
        ["issueNumber"] = IssueNumber.Get(context),
        ["stage"] = ResolveCanonicalStage(context),
        ["decision"] = this.GetOutput<string?>(context, nameof(Decision)) ?? "",
        ["approver"] = this.GetOutput<string?>(context, nameof(Approver)) ?? "",
    };
}
