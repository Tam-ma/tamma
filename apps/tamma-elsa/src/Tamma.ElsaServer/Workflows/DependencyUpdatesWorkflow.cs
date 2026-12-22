using System.Text.Json;
using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Context;
using Tamma.Activities.Dependencies;
using Tamma.Api.Services.Agents;
using Tamma.Core.Dependencies;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Updates a repository's dependencies in one tested pull request (definition
/// <c>dependency-updates</c>).
///
/// <list type="number">
///   <item>File (or reuse, by title) the tracking issue: "Dependency updates" for scheduled
///     and non-critical security runs, so there is one open dependency pull request per
///     repo; its own "Security update: …" issue for a critical alert, so a critical CVE gets
///     its own pull request right away.</item>
///   <item>Create (or reuse) the issue's <c>tamma/</c> branch.</item>
///   <item>Scan (agent run, <c>security / audit-dependencies</c>, task <c>deps-scan</c>): the
///     agent finds updates and advisories with the project's own tooling, gives every major
///     version a verdict, and writes <c>.tamma/report.json</c>.</item>
///   <item>Group (pure code, <see cref="DependencyGrouping"/>): security fixes, then patch
///     and minor, then each accepted major alone. Majors that need work become issues
///     (<c>tamma:deps-major</c>).</item>
///   <item>Apply (agent run, <c>developer / implement-fix</c>, task <c>deps-apply</c>): each
///     group in order, build and test after each, a failing group is reverted. Every group
///     failed → an issue, and the run ends.</item>
///   <item>Open the pull request (label <c>tamma:deps</c>) and post what went in; CI
///     (<c>ci-with-debug-retry</c>, no debug retries); CI failure → a person.</item>
///   <item>Human gate (<c>merge-approval</c>). Reject → the pull request is closed.</item>
/// </list>
///
/// <para>Dependabot's own pull requests are left alone. Every step is fail-closed: a run
/// without a readable report counts as failed. Inputs: <c>repository, tenantId,
/// baseBranch, mode (scheduled | security), alertsJson</c>. Outputs: <c>outcome</c>
/// (<see cref="DependencyUpdateOutcome"/>), <c>issueNumber</c>, <c>prNumber</c>,
/// <c>detail</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class DependencyUpdatesWorkflow : WorkflowBase
{
    public const string DefinitionId = "dependency-updates";

    /// <summary>The runner task of the scan run.</summary>
    public const string ScanTask = "deps-scan";

    /// <summary>The runner task of the apply run.</summary>
    public const string ApplyTask = "deps-apply";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Dependency Updates";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Scan, group, test and open one pull request of dependency updates; a critical CVE gets its own";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var mode = builder.WithVariable<string>("Mode", DependencyUpdateModes.Scheduled).Persisted();
        var alertsJson = builder.WithVariable<string>("AlertsJson", "[]").Persisted();
        var critical = builder.WithVariable<bool>("Critical", false).Persisted();
        var today = builder.WithVariable<string>("Today", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();

        var issueResult = builder.WithVariable<IDictionary<string, object>>("TrackingIssueResult", null!).Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var issueTitle = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var branchResult = builder.WithVariable<IDictionary<string, object>>("BranchResult", null!).Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();

        var scanOk = builder.WithVariable<bool>("ScanOk", false).Persisted();
        var scanReport = builder.WithVariable<string>("ScanReport", "").Persisted();
        var applyOk = builder.WithVariable<bool>("ApplyOk", false).Persisted();
        var applyReport = builder.WithVariable<string>("ApplyReport", "").Persisted();
        var agentError = builder.WithVariable<string>("AgentError", "").Persisted();
        var sessionSuffix = builder.WithVariable<string>("SessionSuffix", "").Persisted();

        var issuesResult = builder.WithVariable<IDictionary<string, object>>("IssuesResult", null!).Persisted();
        var prResult = builder.WithVariable<IDictionary<string, object>>("PrResult", null!).Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var ciResult = builder.WithVariable<IDictionary<string, object>>("CiResult", null!).Persisted();
        var gateResult = builder.WithVariable<IDictionary<string, object>>("GateResult", null!).Persisted();

        var outcome = builder.WithVariable<string>("Outcome", DependencyUpdateOutcome.Failed).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();

        IReadOnlyList<DependencyAlert> Alerts(ExpressionExecutionContext ctx) => DependencyAlerts.Parse(alertsJson.Get(ctx));
        DependencyPlan Plan(ExpressionExecutionContext ctx)
            => DependencyGrouping.Group(DependencyGrouping.ParseScanReport(scanReport.Get(ctx)) ?? [], critical.Get(ctx));
        DependencyApplyResult Applied(ExpressionExecutionContext ctx)
            => DependencyGrouping.ParseApplyReport(applyReport.Get(ctx), Plan(ctx).Groups)
               ?? new DependencyApplyResult([], []);

        var init = new SetVariable
        {
            Id = "InitDependencyUpdates",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                var m = ctx.GetInput<string>("mode");
                mode.Set(ctx, m == DependencyUpdateModes.Security ? DependencyUpdateModes.Security : DependencyUpdateModes.Scheduled);
                var alerts = DependencyAlerts.Parse(ctx.GetInput<string>("alertsJson"));
                alertsJson.Set(ctx, DependencyAlerts.ToJson(alerts));
                critical.Set(ctx, mode.Get(ctx) == DependencyUpdateModes.Security && DependencyAlerts.AnyCritical(alerts));
                today.Set(ctx, DateTime.UtcNow.ToString("yyyy-MM-dd", System.Globalization.CultureInfo.InvariantCulture));
                sessionSuffix.Set(ctx, SessionSuffix(ctx.GetWorkflowExecutionContext().Id));
                var (title, _) = DependencyGrouping.TrackingIssue(alerts, critical.Get(ctx));
                issueTitle.Set(ctx, title);
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        EmitDependencyUpdateEventActivity Event(string id, string name, string type, Func<ExpressionExecutionContext, object> data)
        {
            var e = new EmitDependencyUpdateEventActivity
            {
                Id = id,
                Name = name,
                EventType = new Input<string>(type),
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
                DataJson = new Input<string?>(ctx => JsonSerializer.Serialize(data(ctx))),
            };
            e.SetDisplayText(name);
            return e;
        }

        var emitStarted = Event("EmitDepsStarted", "Emit DEPS.UPDATE.STARTED", DependencyUpdateEvents.Started,
            ctx => new { mode = mode.Get(ctx), critical = critical.Get(ctx), alerts = Alerts(ctx).Count });

        var readConfig = new ReadRepoConventionsActivity
        {
            Id = "ReadDepsConfig",
            Name = "Read Repo Config",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            Conventions = new Output<string>(conventions),
        };
        readConfig.SetDisplayText("Read Repo Config");

        var trackingIssue = new DispatchWorkflow
        {
            Id = "DepsTrackingIssue",
            Name = "File Or Reuse Tracking Issue (create-issues)",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx =>
            {
                var (title, body) = DependencyGrouping.TrackingIssue(Alerts(ctx), critical.Get(ctx));
                return new Dictionary<string, object>
                {
                    ["repository"] = repository.Get(ctx),
                    ["issuesJson"] = JsonSerializer.Serialize(new[] { new { title, body, labels = new[] { DependencyUpdateLabels.Deps } } }),
                    ["tenantId"] = tenantId.Get(ctx),
                };
            }),
            WaitForCompletion = new(true),
            Result = new(issueResult),
        };
        trackingIssue.SetDisplayText("File Or Reuse Tracking Issue (create-issues)");

        var readIssue = new SetVariable
        {
            Id = "ReadTrackingIssue",
            Name = "Read Tracking Issue Number",
            Variable = issueNumber,
            Value = new Input<object?>(ctx => (object)FirstIssueNumber(issueResult.Get(ctx))),
        };
        readIssue.SetDisplayText("Read Tracking Issue Number");

        var issueOk = new FlowDecision(ctx => issueNumber.Get(ctx) > 0) { Id = "TrackingIssueOk", Name = "Tracking Issue?" };
        issueOk.SetDisplayText("Tracking Issue?");

        var createBranch = new DispatchWorkflow
        {
            Id = "DepsBranch",
            Name = "Create Or Reuse Branch (branch-creation)",
            WorkflowDefinitionId = new("branch-creation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = issueTitle.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                // Reuse the issue's branch: the open dependency pull request lives on it.
                ["conflictStrategy"] = "reuse",
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(branchResult),
        };
        createBranch.SetDisplayText("Create Or Reuse Branch (branch-creation)");

        var branchOk = new FlowDecision(ctx =>
        {
            var name = ReadString(branchResult.Get(ctx), "branchName");
            branchName.Set(ctx, name);
            return ReadFlag(branchResult.Get(ctx), "success") && !string.IsNullOrWhiteSpace(name);
        }) { Id = "DepsBranchOk", Name = "Branch Ready?" };
        branchOk.SetDisplayText("Branch Ready?");

        WaitForAgentRunActivity AgentRun(string id, string name, string task, string role, string action,
            Func<ExpressionExecutionContext, string> plan, Variable<bool> ok, Variable<string> report)
        {
            var run = new WaitForAgentRunActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                BranchName = new Input<string>(ctx => branchName.Get(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx)),
                Task = new Input<string>(task),
                Role = new Input<string?>(role),
                Action = new Input<string?>(action),
                PlanJson = new Input<string>(ctx => plan(ctx)),
                SessionId = new Input<string>(ctx => $"adl-{issueNumber.Get(ctx)}-{task}-{sessionSuffix.Get(ctx)}"),
                AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
                TimeoutMinutes = new Input<int>(30),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Success = new Output<bool>(ok),
                ErrorMessage = new Output<string?>(agentError),
                ReportJson = new Output<string?>(report),
            };
            run.SetDisplayText(name);
            return run;
        }

        var scan = AgentRun("DepsScan", "Scan And Review Majors (agent run)", ScanTask,
            AgentRole.Security.ToWire(), AgentAction.AuditDependencies.ToWire(),
            ctx => DependencyGrouping.ScanPlanJson(Alerts(ctx), critical.Get(ctx), baseBranch.Get(ctx)),
            scanOk, scanReport);

        var scanValid = new FlowDecision(ctx => scanOk.Get(ctx) && DependencyGrouping.ParseScanReport(scanReport.Get(ctx)) is not null)
        { Id = "DepsScanValid", Name = "Scan Report Readable?" };
        scanValid.SetDisplayText("Scan Report Readable?");

        var emitReviewed = Event("EmitDepsMajorReviewed", "Emit DEPS.MAJOR.REVIEWED", DependencyUpdateEvents.MajorReviewed, ctx =>
        {
            var p = Plan(ctx);
            return new
            {
                reviewed = p.MajorsReviewed,
                included = p.Groups.Sum(g => g.Packages.Count(c => c.IsMajor)),
                skipped = p.SkippedMajors.Count,
                needsWork = p.MajorsNeedingWork.Count,
                groups = p.Groups.Count,
            };
        });

        var nothingToDo = new FlowDecision(ctx => Plan(ctx).NothingToDo) { Id = "DepsNothingToDo", Name = "Nothing To Do?" };
        nothingToDo.SetDisplayText("Nothing To Do?");
        var emitNothing = Event("EmitDepsNothingToDo", "Emit DEPS.UPDATE.NOTHING_TO_DO", DependencyUpdateEvents.NothingToDo,
            ctx => new { mode = mode.Get(ctx) });

        var hasUpdates = new FlowDecision(ctx => Plan(ctx).HasUpdates) { Id = "DepsHasUpdates", Name = "Any Updates?" };
        hasUpdates.SetDisplayText("Any Updates?");

        var apply = AgentRun("DepsApply", "Apply And Test Groups (agent run)", ApplyTask,
            AgentRole.Developer.ToWire(), AgentAction.UpdateDependencies.ToWire(),
            ctx => DependencyGrouping.ApplyPlanJson(Plan(ctx), repository.Get(ctx) ?? "", baseBranch.Get(ctx)),
            applyOk, applyReport);

        var applyValid = new FlowDecision(ctx => applyOk.Get(ctx)
            && DependencyGrouping.ParseApplyReport(applyReport.Get(ctx), Plan(ctx).Groups) is not null)
        { Id = "DepsApplyValid", Name = "Apply Report Readable?" };
        applyValid.SetDisplayText("Apply Report Readable?");

        var anyFailed = new FlowDecision(ctx => Applied(ctx).Failed.Count > 0) { Id = "DepsAnyGroupFailed", Name = "Any Group Failed?" };
        anyFailed.SetDisplayText("Any Group Failed?");
        var emitGroupFailed = Event("EmitDepsGroupFailed", "Emit DEPS.GROUP.FAILED", DependencyUpdateEvents.GroupFailed,
            ctx => new { failed = Applied(ctx).Failed.Count, applied = Applied(ctx).Applied.Count, detail = string.Join("; ", Applied(ctx).Failed.Select(f => $"{f.Name}: {f.Reason}")) });

        var hasDrafts = new FlowDecision(ctx => IssueDrafts(Plan(ctx), Applied(ctx), today.Get(ctx)).Count > 0)
        { Id = "DepsHasIssues", Name = "Issues To File?" };
        hasDrafts.SetDisplayText("Issues To File?");

        var fileIssues = new DispatchWorkflow
        {
            Id = "DepsFileIssues",
            Name = "File Issues (create-issues)",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issuesJson"] = JsonSerializer.Serialize(IssueDrafts(Plan(ctx), Applied(ctx), today.Get(ctx))),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(issuesResult),
        };
        fileIssues.SetDisplayText("File Issues (create-issues)");
        var issuesOk = new FlowDecision(ctx => ReadFlag(issuesResult.Get(ctx), "success")) { Id = "DepsIssuesOk", Name = "Issues Filed?" };
        issuesOk.SetDisplayText("Issues Filed?");
        var emitIssueFiled = Event("EmitDepsIssueFiled", "Emit DEPS.ISSUE.FILED", DependencyUpdateEvents.IssueFiled, ctx => new
        {
            majorsNeedingWork = Plan(ctx).MajorsNeedingWork.Count,
            allGroupsFailed = !Applied(ctx).AnyApplied && Plan(ctx).HasUpdates,
            created = ReadInt(issuesResult.Get(ctx), "createdCount"),
            skipped = ReadInt(issuesResult.Get(ctx), "skippedCount"),
        });

        var anyApplied = new FlowDecision(ctx => Applied(ctx).AnyApplied) { Id = "DepsAnyApplied", Name = "Any Group Applied?" };
        anyApplied.SetDisplayText("Any Group Applied?");

        var openPr = new DispatchWorkflow
        {
            Id = "DepsPullRequest",
            Name = "Open Pull Request (pull-request)",
            WorkflowDefinitionId = new("pull-request"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = issueTitle.Get(ctx),
                ["planJson"] = DependencyGrouping.ApplyPlanJson(Plan(ctx), repository.Get(ctx) ?? "", baseBranch.Get(ctx)),
                ["issueLabelsJson"] = JsonSerializer.Serialize(new[] { DependencyUpdateLabels.Deps }),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(prResult),
        };
        openPr.SetDisplayText("Open Pull Request (pull-request)");

        var prOk = new FlowDecision(ctx =>
        {
            prNumber.Set(ctx, ReadInt(prResult.Get(ctx), "prNumber"));
            prUrl.Set(ctx, ReadString(prResult.Get(ctx), "prUrl"));
            return ReadFlag(prResult.Get(ctx), "success") && prNumber.Get(ctx) > 0;
        }) { Id = "DepsPrOk", Name = "Pull Request Open?" };
        prOk.SetDisplayText("Pull Request Open?");

        var emitPrOpened = Event("EmitDepsPrOpened", "Emit DEPS.PR.OPENED", DependencyUpdateEvents.PrOpened, ctx => new
        {
            critical = critical.Get(ctx),
            applied = Applied(ctx).Applied.Count,
            failed = Applied(ctx).Failed.Count,
            reused = ReadFlag(prResult.Get(ctx), "reused"),
        });

        PostPullRequestFindingsActivity PrComment(string id, string name, Func<ExpressionExecutionContext, string> body)
        {
            var post = new PostPullRequestFindingsActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
                Body = new Input<string?>(ctx => body(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            };
            post.SetDisplayText(name);
            return post;
        }

        var postSummary = PrComment("DepsPostSummary", "Post What Went In", ctx => DependencyGrouping.PullRequestSummary(Plan(ctx), Applied(ctx)));

        var ci = new DispatchWorkflow
        {
            Id = "DepsCi",
            Name = "CI (ci-with-debug-retry, no retries)",
            WorkflowDefinitionId = new("ci-with-debug-retry"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["maxRetries"] = 0,
            }),
            WaitForCompletion = new(true),
            Result = new(ciResult),
        };
        ci.SetDisplayText("CI (ci-with-debug-retry, no retries)");

        // Only a real pass: a platform that cannot run CI goes to a person too.
        var ciOk = new FlowDecision(ctx => ReadFlag(ciResult.Get(ctx), "passed")) { Id = "DepsCiOk", Name = "CI Passed?" };
        ciOk.SetDisplayText("CI Passed?");

        var postCiFailed = PrComment("DepsPostCiFailed", "Tell A Person On The PR",
            ctx => DependencyGrouping.CiFailedComment(ReadString(ciResult.Get(ctx), "errorMessage")));

        SetVariable Outcome(string id, string name, string value, Func<ExpressionExecutionContext, string> why)
        {
            var s = new SetVariable
            {
                Id = id,
                Name = name,
                Variable = outcome,
                Value = new Input<object?>(ctx =>
                {
                    detail.Set(ctx, why(ctx));
                    return (object)value;
                }),
            };
            s.SetDisplayText(name);
            return s;
        }

        var setCiFailed = Outcome("SetDepsCiFailed", "CI Failed", DependencyUpdateOutcome.NeedsHuman,
            ctx => $"CI failed on the dependency pull request: {ReadString(ciResult.Get(ctx), "errorMessage")}");
        var emitEscalated = Event("EmitDepsEscalated", "Emit DEPS.UPDATE.ESCALATED", DependencyUpdateEvents.Escalated,
            ctx => new { detail = detail.Get(ctx) });

        var gate = new DispatchWorkflow
        {
            Id = "DepsMergeApproval",
            Name = "Merge Approval (human)",
            WorkflowDefinitionId = new("merge-approval"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["prNumber"] = prNumber.Get(ctx),
                ["prUrl"] = prUrl.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                // The scheduled tracking issue stays open for the next run; a critical one closes.
                ["closeAssociatedIssue"] = critical.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(gateResult),
        };
        gate.SetDisplayText("Merge Approval (human)");

        var gateMerged = new FlowDecision(ctx => ReadString(gateResult.Get(ctx), "outcome") == "merge") { Id = "DepsGateMerged", Name = "Merged?" };
        gateMerged.SetDisplayText("Merged?");
        var gateRejected = new FlowDecision(ctx => ReadString(gateResult.Get(ctx), "outcome") == "reject") { Id = "DepsGateRejected", Name = "Rejected?" };
        gateRejected.SetDisplayText("Rejected?");

        var closePr = new ClosePullRequestActivity
        {
            Id = "DepsClosePr",
            Name = "Close Rejected Pull Request",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        closePr.SetDisplayText("Close Rejected Pull Request");

        var setMerged = Outcome("SetDepsMerged", "Merged", DependencyUpdateOutcome.Merged, _ => "a person approved and the pull request merged");
        var setRejected = Outcome("SetDepsRejected", "Rejected", DependencyUpdateOutcome.Rejected, _ => "a person rejected the pull request; it was closed");
        var setCloseFailed = Outcome("SetDepsCloseFailed", "Rejected, Close Failed", DependencyUpdateOutcome.NeedsHuman,
            _ => "a person rejected the pull request but it could not be closed; close it by hand");
        var setGateOther = Outcome("SetDepsGateOther", "Gate Needs A Person", DependencyUpdateOutcome.NeedsHuman,
            ctx => $"the merge gate ended with '{ReadString(gateResult.Get(ctx), "outcome")}'");
        var emitCompleted = Event("EmitDepsCompleted", "Emit DEPS.UPDATE.COMPLETED", DependencyUpdateEvents.Completed,
            ctx => new { outcome = outcome.Get(ctx), detail = detail.Get(ctx) });

        var setNothing = Outcome("SetDepsNothing", "Nothing To Do", DependencyUpdateOutcome.NothingToDo, _ => "every dependency is current");
        var setIssuesOnly = Outcome("SetDepsIssuesOnly", "Issues Filed, No PR", DependencyUpdateOutcome.IssuesFiled,
            ctx => Plan(ctx).HasUpdates ? "every update group failed; an issue was filed" : "only major versions that need work; issues were filed");

        var setIssueFailed = Outcome("SetDepsIssueFailed", "Tracking Issue Failed", DependencyUpdateOutcome.Failed, _ => "the tracking issue could not be filed or found");
        var setBranchFailed = Outcome("SetDepsBranchFailed", "Branch Failed", DependencyUpdateOutcome.Failed,
            ctx => $"the branch could not be created: {ReadString(branchResult.Get(ctx), "exitReason")}");
        var setScanFailed = Outcome("SetDepsScanFailed", "Scan Failed", DependencyUpdateOutcome.Failed,
            ctx => DescribeRunFailure("scan", agentError.Get(ctx)));
        var setApplyFailed = Outcome("SetDepsApplyFailed", "Apply Failed", DependencyUpdateOutcome.Failed,
            ctx => DescribeRunFailure("apply", agentError.Get(ctx)));
        var setIssuesFailed = Outcome("SetDepsIssuesFailed", "Issues Not Filed", DependencyUpdateOutcome.Failed,
            ctx => $"the follow-up issues could not be filed ({ReadInt(issuesResult.Get(ctx), "failedCount")} failed)");
        var setPrFailed = Outcome("SetDepsPrFailed", "Pull Request Failed", DependencyUpdateOutcome.Failed,
            ctx => $"the pull request could not be opened: {ReadString(prResult.Get(ctx), "errorCode")}");
        var emitFailed = Event("EmitDepsFailed", "Emit DEPS.UPDATE.FAILED", DependencyUpdateEvents.Failed,
            ctx => new { detail = detail.Get(ctx) });

        var outputs = new Sequence
        {
            Id = "SetDepsOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetDepsOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Set Outcome"),
                WithLabel(new SetOutput { Id = "SetDepsIssueNumber", OutputName = new("issueNumber"), OutputValue = new(ctx => (object)issueNumber.Get(ctx)) }, "Set Issue Number"),
                WithLabel(new SetOutput { Id = "SetDepsPrNumber", OutputName = new("prNumber"), OutputValue = new(ctx => (object)prNumber.Get(ctx)) }, "Set PR Number"),
                WithLabel(new SetOutput { Id = "SetDepsDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
            },
        };
        outputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "FinishDependencyUpdates", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "DependencyUpdatesFlowchart",
            Start = init,
            Activities =
            {
                init, emitStarted, readConfig, trackingIssue, readIssue, issueOk, createBranch, branchOk,
                scan, scanValid, emitReviewed, nothingToDo, emitNothing, hasUpdates, apply, applyValid,
                anyFailed, emitGroupFailed, hasDrafts, fileIssues, emitIssueFiled, anyApplied,
                issuesOk, setIssuesFailed, setCloseFailed,
                openPr, prOk, emitPrOpened, postSummary, ci, ciOk, postCiFailed, setCiFailed, emitEscalated,
                gate, gateMerged, gateRejected, closePr, setMerged, setRejected, setGateOther, emitCompleted,
                setNothing, setIssuesOnly, setIssueFailed, setBranchFailed, setScanFailed, setApplyFailed, setPrFailed,
                emitFailed, outputs, finish,
            },
            Connections =
            {
                Connect(init, emitStarted),
                Connect(emitStarted, readConfig),
                Connect(readConfig, trackingIssue),
                Connect(trackingIssue, readIssue),
                Connect(readIssue, issueOk),
                ConnectOutcome(issueOk, "False", setIssueFailed),
                ConnectOutcome(issueOk, "True", createBranch),
                Connect(createBranch, branchOk),
                ConnectOutcome(branchOk, "False", setBranchFailed),
                ConnectOutcome(branchOk, "True", scan),

                ConnectOutcome(scan, "Received", scanValid),
                ConnectOutcome(scan, "Timeout", setScanFailed),
                ConnectOutcome(scan, "Failed", setScanFailed),
                ConnectOutcome(scanValid, "False", setScanFailed),
                ConnectOutcome(scanValid, "True", emitReviewed),
                Connect(emitReviewed, nothingToDo),
                ConnectOutcome(nothingToDo, "True", emitNothing),
                Connect(emitNothing, setNothing),
                Connect(setNothing, outputs),
                ConnectOutcome(nothingToDo, "False", hasUpdates),
                ConnectOutcome(hasUpdates, "False", hasDrafts),
                ConnectOutcome(hasUpdates, "True", apply),

                ConnectOutcome(apply, "Received", applyValid),
                ConnectOutcome(apply, "Timeout", setApplyFailed),
                ConnectOutcome(apply, "Failed", setApplyFailed),
                ConnectOutcome(applyValid, "False", setApplyFailed),
                ConnectOutcome(applyValid, "True", anyFailed),
                ConnectOutcome(anyFailed, "True", emitGroupFailed),
                Connect(emitGroupFailed, hasDrafts),
                ConnectOutcome(anyFailed, "False", hasDrafts),

                ConnectOutcome(hasDrafts, "True", fileIssues),
                Connect(fileIssues, issuesOk),
                ConnectOutcome(issuesOk, "True", emitIssueFiled),
                ConnectOutcome(issuesOk, "False", setIssuesFailed),
                Connect(emitIssueFiled, anyApplied),
                ConnectOutcome(hasDrafts, "False", anyApplied),
                ConnectOutcome(anyApplied, "False", setIssuesOnly),
                Connect(setIssuesOnly, outputs),
                ConnectOutcome(anyApplied, "True", openPr),

                Connect(openPr, prOk),
                ConnectOutcome(prOk, "False", setPrFailed),
                ConnectOutcome(prOk, "True", emitPrOpened),
                Connect(emitPrOpened, postSummary),
                ConnectOutcome(postSummary, "Posted", ci),
                ConnectOutcome(postSummary, "Failed", ci),
                Connect(ci, ciOk),
                ConnectOutcome(ciOk, "False", setCiFailed),
                Connect(setCiFailed, postCiFailed),
                ConnectOutcome(postCiFailed, "Posted", emitEscalated),
                ConnectOutcome(postCiFailed, "Failed", emitEscalated),
                Connect(emitEscalated, outputs),

                ConnectOutcome(ciOk, "True", gate),
                Connect(gate, gateMerged),
                ConnectOutcome(gateMerged, "True", setMerged),
                ConnectOutcome(gateMerged, "False", gateRejected),
                ConnectOutcome(gateRejected, "True", closePr),
                ConnectOutcome(closePr, "Closed", setRejected),
                ConnectOutcome(closePr, "Error", setCloseFailed),
                Connect(setCloseFailed, emitCompleted),
                ConnectOutcome(gateRejected, "False", setGateOther),
                Connect(setMerged, emitCompleted),
                Connect(setRejected, emitCompleted),
                Connect(setGateOther, emitCompleted),
                Connect(emitCompleted, outputs),

                Connect(setIssueFailed, emitFailed),
                Connect(setBranchFailed, emitFailed),
                Connect(setScanFailed, emitFailed),
                Connect(setApplyFailed, emitFailed),
                Connect(setPrFailed, emitFailed),
                Connect(setIssuesFailed, emitFailed),
                Connect(emitFailed, outputs),

                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, setScanFailed, setApplyFailed, hasDrafts, anyApplied, ci, emitEscalated,
            emitCompleted, emitFailed, outputs);
        builder.Root = flowchart;
    }

    /// <summary>The issues a run files: majors that need work, plus one issue when every group failed.</summary>
    public static IReadOnlyList<object> IssueDrafts(DependencyPlan plan, DependencyApplyResult applied, string? today)
    {
        var drafts = new List<object>(DependencyGrouping.MajorIssueDrafts(plan.MajorsNeedingWork));
        if (plan.HasUpdates && !applied.AnyApplied && applied.Failed.Count > 0)
        {
            var date = DateOnly.TryParse(today, System.Globalization.CultureInfo.InvariantCulture, out var d)
                ? d : DateOnly.FromDateTime(DateTime.UtcNow);
            drafts.Add(DependencyGrouping.AllFailedIssueDraft(applied, date));
        }
        return drafts;
    }

    /// <summary>The issue number create-issues reported for the first draft (created or found by title); 0 when none.</summary>
    public static int FirstIssueNumber(IDictionary<string, object>? result)
    {
        var json = ReadString(result, "itemsJson");
        if (string.IsNullOrWhiteSpace(json)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return 0;
            foreach (var item in doc.RootElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("number", out var n) && n.TryGetInt32(out var number) && number > 0)
                    return number;
        }
        catch (JsonException)
        {
        }
        return 0;
    }

    /// <summary>Why an agent run failed, in words a person can act on.</summary>
    public static string DescribeRunFailure(string step, string? agentError)
        => string.IsNullOrWhiteSpace(agentError)
            ? $"the {step} run finished without a readable report"
            : $"the {step} run stopped: {agentError.Trim()}";

    /// <summary>A short, per-run suffix for the agent session ids.</summary>
    public static string SessionSuffix(string? workflowInstanceId)
    {
        var id = (workflowInstanceId ?? "").Replace("-", "", StringComparison.Ordinal);
        return id.Length > 12 ? id[..12] : id;
    }

    private static bool ReadFlag(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v)
           && (v is true || string.Equals(v?.ToString(), "True", StringComparison.OrdinalIgnoreCase));

    private static string ReadString(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    private static int ReadInt(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) && int.TryParse(v?.ToString(), out var n) ? n : 0;

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
