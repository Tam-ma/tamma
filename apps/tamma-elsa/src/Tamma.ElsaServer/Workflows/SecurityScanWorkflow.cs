using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Security;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// The security scan gate for a pull request (definition <c>security-scan</c>).
///
/// <para>Runs the runner's deterministic scan (<c>task=security-scan</c>: secrets,
/// dependency vulnerabilities, SAST where the runner has it), decides with
/// <see cref="SecurityScanGate"/>, records the result as an audit event, and posts it on the
/// pull request.</para>
///
/// <list type="bullet">
///   <item><c>blocked</c> — the branch adds a high or critical finding.</item>
///   <item><c>unavailable</c> — there is no usable report (the run timed out, was not
///     dispatched, the runner is too old, the platform has no scan mode, a required
///     scanner did not run). Not passed.</item>
///   <item><c>passed</c> — the scanners ran and found nothing high or critical.</item>
/// </list>
///
/// <para>Outputs: <c>status</c>, <c>detail</c>, <c>reported</c> (the result was posted on
/// the pull request), <c>error</c> (why it was not), <c>findingsCount</c>, <c>headSha</c>
/// (the commit the report is for) and <c>runnerOutdated</c> (the base branch's runner is
/// too old to scan). The caller must check <c>reported</c>: a result nobody can read is a
/// failure.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class SecurityScanWorkflow : WorkflowBase
{
    public const string DefinitionId = "security-scan";

    /// <summary>The runner task and the neutral provider label of a scan run (no agent runs).</summary>
    public const string ScanTask = "security-scan";
    public const string ScanProvider = "tamma-scan";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Security Scan";
        builder.DefinitionId = "security-scan";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Deterministic security scan of a pull request; a high or critical finding blocks";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        // The rework round (0 first). Each round's scan run gets its own session id.
        var round = builder.WithVariable<int>("Round", 0).Persisted();
        var runKey = builder.WithVariable<string>("RunKey", "").Persisted();

        var scanSuccess = builder.WithVariable<bool>("ScanSuccess", false).Persisted();
        var scanError = builder.WithVariable<string>("ScanError", "").Persisted();
        var scanErrorCode = builder.WithVariable<string>("ScanErrorCode", "").Persisted();
        var scanHeadSha = builder.WithVariable<string>("ScanHeadSha", "").Persisted();
        var runnerOutdated = builder.WithVariable<bool>("RunnerOutdated", false).Persisted();
        var scanJson = builder.WithVariable<string>("ScanJson", "").Persisted();
        var status = builder.WithVariable<string>("Status", SecurityScanGate.Unavailable).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();
        var commentBody = builder.WithVariable<string>("CommentBody", "").Persisted();
        var findingsCount = builder.WithVariable<int>("FindingsCount", 0).Persisted();
        var postError = builder.WithVariable<string>("PostError", "").Persisted();

        var init = new SetVariable
        {
            Id = "InitSecurityScan",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                branchName.Set(ctx, ctx.GetInput<string>("branchName") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                prNumber.Set(ctx, ctx.GetInput<int>("prNumber"));
                round.Set(ctx, ctx.GetInput<int>("round"));
                runKey.Set(ctx, Guid.NewGuid().ToString("N"));
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        var scanRun = new WaitForAgentRunActivity
        {
            Id = "RunSecurityScan",
            Name = "Run Security Scan (runner)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            // The base branch's copy of the runner scans the branch; the branch is only data.
            WorkflowRef = new Input<string?>(ctx => baseBranch.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(_ => ""),
            Task = new Input<string>(ScanTask),
            PlanJson = new Input<string>(ctx => BuildScanPlanJson(baseBranch.Get(ctx), prNumber.Get(ctx))),
            SessionId = new Input<string>(ctx => SecurityScanGate.SessionId(issueNumber.Get(ctx), round.Get(ctx)) + "-" + runKey.Get(ctx)),
            AgentProvider = new Input<string>(ScanProvider),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(scanSuccess),
            ErrorMessage = new Output<string?>(scanError),
            ErrorCode = new Output<string?>(scanErrorCode),
            SecurityScanJson = new Output<string?>(scanJson),
        };
        scanRun.SetDisplayText("Run Security Scan (runner)");

        // Every way the run can end is decided here. Anything but a readable report from a
        // successful run is "unavailable" with the reason; it is never "passed".
        var evaluate = new SetVariable
        {
            Id = "EvaluateSecurityScan",
            Name = "Evaluate Scan",
            Variable = status,
            Value = new Input<object?>(ctx =>
            {
                var (decision, report) = Decide(scanSuccess.Get(ctx), scanJson.Get(ctx), scanError.Get(ctx));
                // The base branch's runner is too old to scan: the caller hands the issue
                // to a person with the upgrade note, instead of carrying on.
                var outdated = IsRunnerOutdated(scanSuccess.Get(ctx), scanErrorCode.Get(ctx));
                runnerOutdated.Set(ctx, outdated);
                detail.Set(ctx, decision.Detail);
                findingsCount.Set(ctx, report?.Findings.Count ?? 0);
                // The commit the used report is for. The merge gate checks the branch is still there.
                scanHeadSha.Set(ctx, report?.HeadSha ?? "");
                commentBody.Set(ctx, SecurityScanGate.BuildComment(decision, report)
                    + (outdated ? "\n" + Tamma.Core.CodeReview.CodeReviewPanel.RunnerUpgradeNote + "\n" : ""));
                return (object)decision.Status;
            }),
        };
        evaluate.SetDisplayText("Evaluate Scan");

        var emit = new EmitReviewGateEventActivity
        {
            Id = "EmitSecurityScanResult",
            Name = "Emit SECURITY.SCAN.*",
            EventType = new Input<string>(ctx => ReviewGateEvents.ForScanStatus(status.Get(ctx))),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Input<string?>(ctx => status.Get(ctx)),
            Detail = new Input<string?>(ctx => detail.Get(ctx)),
            DataJson = new Input<string?>(ctx => $"{{\"findingsCount\":{findingsCount.Get(ctx)}}}"),
        };
        emit.SetDisplayText("Emit SECURITY.SCAN.*");

        var post = new PostPullRequestFindingsActivity
        {
            Id = "PostSecurityScanResult",
            Name = "Post Scan Result On PR",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Body = new Input<string?>(ctx => commentBody.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Error = new Output<string?>(postError),
        };
        post.SetDisplayText("Post Scan Result On PR");

        Sequence Outputs(string id, string name, bool reported) => new()
        {
            Id = id,
            Name = name,
            Activities =
            {
                WithLabel(new SetOutput { Id = id + "Status", OutputName = new("status"), OutputValue = new(ctx => (object)status.Get(ctx)) }, "Set Status"),
                WithLabel(new SetOutput { Id = id + "Detail", OutputName = new("detail"), OutputValue = new(ctx => (object)detail.Get(ctx)) }, "Set Detail"),
                WithLabel(new SetOutput { Id = id + "Findings", OutputName = new("findingsCount"), OutputValue = new(ctx => (object)findingsCount.Get(ctx)) }, "Set Findings Count"),
                WithLabel(new SetOutput { Id = id + "HeadSha", OutputName = new("headSha"), OutputValue = new(ctx => (object)(scanHeadSha.Get(ctx) ?? "")) }, "Set Scanned Commit"),
                WithLabel(new SetOutput { Id = id + "RunnerOutdated", OutputName = new("runnerOutdated"), OutputValue = new(ctx => (object)runnerOutdated.Get(ctx)) }, "Set Runner Outdated"),
                WithLabel(new SetOutput { Id = id + "Reported", OutputName = new("reported"), OutputValue = new(_ => (object)reported) }, "Set Reported"),
                WithLabel(new SetOutput { Id = id + "Error", OutputName = new("error"), OutputValue = new(ctx => (object)(reported ? "" : postError.Get(ctx) ?? "")) }, "Set Error"),
            },
        };
        var reportedOutputs = Outputs("SecurityScanReported", "Set Outputs (reported)", reported: true);
        var notReportedOutputs = Outputs("SecurityScanNotReported", "Set Outputs (not reported)", reported: false);

        var finish = new Finish { Id = "FinishSecurityScan", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "SecurityScanFlowchart",
            Start = init,
            Activities = { init, scanRun, evaluate, emit, post, reportedOutputs, notReportedOutputs, finish },
            Connections =
            {
                Connect(init, scanRun),
                ConnectOutcome(scanRun, "Received", evaluate),
                ConnectOutcome(scanRun, "Timeout", evaluate),
                ConnectOutcome(scanRun, "Failed", evaluate),
                Connect(evaluate, emit),
                Connect(emit, post),
                ConnectOutcome(post, "Posted", reportedOutputs),
                ConnectOutcome(post, "Failed", notReportedOutputs),
                Connect(reportedOutputs, finish),
                Connect(notReportedOutputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, evaluate, finish);
        builder.Root = flowchart;
    }

    /// <summary>The plan JSON the runner reads for a scan: the base branch and the PR.</summary>
    public static string BuildScanPlanJson(string? baseBranch, int prNumber)
        => System.Text.Json.JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["baseBranch"] = string.IsNullOrWhiteSpace(baseBranch) ? "main" : baseBranch,
            ["prNumber"] = prNumber,
        });

    /// <summary>
    /// The gate's decision for a finished scan run. A report from a failed run cannot show a
    /// pass, so it is "unavailable" — unless it lists a blocking finding: a block is never
    /// downgraded to "unavailable", which would let the pull request reach the merge gate.
    /// </summary>
    public static (SecurityScanDecision Decision, SecurityScanReport? Report) Decide(bool runSucceeded, string? scanJson, string? runError)
    {
        var report = SecurityScanReport.Parse(scanJson);
        var decision = SecurityScanGate.Evaluate(report, MissingReason(runSucceeded, runError));
        if (runSucceeded || decision.Status == SecurityScanGate.Blocked) return (decision, report);
        return (SecurityScanGate.Evaluate(null, MissingReason(runSucceeded, runError)), null);
    }

    /// <summary>True when the scan was refused because the base branch's runner is too old.</summary>
    public static bool IsRunnerOutdated(bool runSucceeded, string? errorCode)
        => !runSucceeded && string.Equals(errorCode?.Trim(), Tamma.Core.CodeReview.CodeReviewPanel.RunnerOutdatedCode, StringComparison.Ordinal);

    /// <summary>Why there is no report, in words a person can act on.</summary>
    public static string MissingReason(bool runSucceeded, string? runError)
        => !string.IsNullOrWhiteSpace(runError) ? $"the scan run did not finish: {runError.Trim()}"
            : runSucceeded ? "the scan run produced no report"
            : "the scan run did not finish";

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
