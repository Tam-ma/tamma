using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Context;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Observability;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;
using static Tamma.ElsaServer.Workflows.LoggingFlowParts;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Adds missing logging where debugging or a review found a blind spot (definition
/// <c>add-logging</c>).
///
/// <list type="number">
///   <item>File (or reuse, by title) the tracking issue <c>Add missing logging: {where}</c>
///     (label <c>tamma:observability</c>) and create its <c>tamma/</c> branch.</item>
///   <item><b>Write</b>: an agent run as <c>developer/add-observability</c>. The agent uses the
///     project's own logger and conventions, logs only ids, counts, durations and codes,
///     and adds a test that the line is emitted.</item>
///   <item><b>Data check</b>: a read-only review run as <c>security/audit-secrets</c> over the
///     branch diff. Logs must never carry secrets or user data. Findings → rewrite.</item>
///   <item><b>Code review</b>: a read-only review run as <c>senior_developer/code-review</c>.
///     Changes → rewrite.</item>
///   <item>At most <see cref="LoggingFlow.MaxWrites"/> writes; still changes → needs-human.</item>
///   <item><b>Ship</b>: open the pull request, run CI once, wait for a person to merge it, then
///     <c>deployment-pipeline</c> (its <c>effect:deploy.prod</c> gate governs production).</item>
/// </list>
///
/// <para>Fail closed: a gap without <c>where</c> and <c>missing</c>, a run with no result, or
/// a review with no verdict ends the run. Every end that is not <c>added</c> comments on the
/// tracking issue and labels it <c>needs-human</c>.</para>
///
/// <para>Inputs: <c>repository, tenantId, baseBranch, gapJson</c> (<c>{where, missing, why,
/// sourceIssue}</c>). Outputs: <c>outcome</c> (added | needs-human | failed),
/// <c>issueNumber</c>, <c>prNumber</c>, <c>detail</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class AddLoggingWorkflow : WorkflowBase
{
    public const string DefinitionId = "add-logging";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Add Logging";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Add missing logging at a spot debugging found; a data check keeps secrets and user data out of logs";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var gapJson = builder.WithVariable<string>("GapJson", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var releaseConfigJson = builder.WithVariable<string>("ReleaseConfigJson", "").Persisted();
        var sessionSuffix = builder.WithVariable<string>("SessionSuffix", "").Persisted();

        var issueResult = builder.WithVariable<IDictionary<string, object>>("TrackingIssueResult", null!).Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var issueTitle = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var branchResult = builder.WithVariable<IDictionary<string, object>>("BranchResult", null!).Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();

        var writes = builder.WithVariable<int>("Writes", 0).Persisted();
        var writeOkVar = builder.WithVariable<bool>("WriteSuccess", false).Persisted();
        var writeError = builder.WithVariable<string>("WriteError", "").Persisted();
        var notes = builder.WithVariable<string>("ReviewNotes", "").Persisted();
        var nextStep = builder.WithVariable<string>("NextStep", LoggingFlow.Step.Write).Persisted();

        var reviewPlanJson = builder.WithVariable<string>("ReviewPlanJson", "").Persisted();
        var promptError = builder.WithVariable<string>("PromptError", "").Persisted();
        var reviewOk = builder.WithVariable<bool>("ReviewSuccess", false).Persisted();
        var reviewError = builder.WithVariable<string>("ReviewError", "").Persisted();
        var reviewDecision = builder.WithVariable<string>("ReviewDecision", "").Persisted();
        var reviewSummary = builder.WithVariable<string>("ReviewSummary", "").Persisted();
        var reviewComments = builder.WithVariable<string>("ReviewCommentsJson", "").Persisted();
        var reviews = builder.WithVariable<int>("Reviews", 0).Persisted();
        var verdict = builder.WithVariable<string>("Verdict", LoggingFlow.Verdict.None).Persisted();

        var prResult = builder.WithVariable<IDictionary<string, object>>("PrResult", null!).Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var ciResult = builder.WithVariable<IDictionary<string, object>>("CiResult", null!).Persisted();
        var mergeSha = builder.WithVariable<string>("MergeSha", "").Persisted();
        var deployResult = builder.WithVariable<IDictionary<string, object>>("DeployResult", null!).Persisted();

        var outcome = builder.WithVariable<string>("Outcome", LoggingFlow.Outcome.Failed).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();
        var endEvent = builder.WithVariable<string>("EndEvent", ObservabilityEvents.SignalFailed).Persisted();

        LoggingGap? Gap(Elsa.Expressions.Models.ExpressionExecutionContext ctx) => LoggingGap.Parse(gapJson.Get(ctx));

        var init = new SetVariable
        {
            Id = "InitAddLogging",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                gapJson.Set(ctx, ctx.GetInput<string>("gapJson") ?? "");
                var gap = LoggingGap.Parse(gapJson.Get(ctx));
                issueTitle.Set(ctx, gap is null ? "" : AddLogging.IssueTitle(gap));
                sessionSuffix.Set(ctx, SessionSuffix(ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        Tamma.Activities.Observability.EmitObservabilityEventActivity Ev(string id, string name,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> type,
            Func<Elsa.Expressions.Models.ExpressionExecutionContext, object> data)
            => Event(id, name, DefinitionId, type, repository, tenantId, issueNumber, prNumber, data);

        var gapOk = new FlowDecision(ctx => Gap(ctx) is not null && !string.IsNullOrWhiteSpace(repository.Get(ctx)))
        { Id = "AddLoggingGapOk", Name = "Gap Readable?" };
        gapOk.SetDisplayText("Gap Readable?");

        var emitPlanned = Ev("EmitLogSignalPlanned", "Emit LOG.SIGNAL.PLANNED", _ => ObservabilityEvents.SignalPlanned,
            ctx => new { where = Gap(ctx)?.Where, sourceIssue = Gap(ctx)?.SourceIssue ?? 0 });

        var readConfig = new ReadRepoConventionsActivity
        {
            Id = "ReadAddLoggingConfig",
            Name = "Read Repo Config",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Conventions = new Output<string>(conventions),
            ReleaseConfigJson = new Output<string>(releaseConfigJson),
        };
        readConfig.SetDisplayText("Read Repo Config");

        var trackingIssue = new DispatchWorkflow
        {
            Id = "AddLoggingTrackingIssue",
            Name = "File Or Reuse Tracking Issue (create-issues)",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issuesJson"] = LoggingFlow.IssueDraftJson(issueTitle.Get(ctx) ?? "", AddLogging.IssueBody(Gap(ctx)!)),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(issueResult),
        };
        trackingIssue.SetDisplayText("File Or Reuse Tracking Issue (create-issues)");

        var issueOk = new FlowDecision(ctx =>
        {
            issueNumber.Set(ctx, LoggingFlow.FirstIssueNumber(ReadString(issueResult.Get(ctx), "itemsJson")));
            return issueNumber.Get(ctx) > 0;
        }) { Id = "AddLoggingIssueOk", Name = "Tracking Issue?" };
        issueOk.SetDisplayText("Tracking Issue?");

        var createBranch = new DispatchWorkflow
        {
            Id = "AddLoggingBranch",
            Name = "Create Or Reuse Branch (branch-creation)",
            WorkflowDefinitionId = new("branch-creation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = issueTitle.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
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
        }) { Id = "AddLoggingBranchOk", Name = "Branch Ready?" };
        branchOk.SetDisplayText("Branch Ready?");

        // The loop header: every write and every review comes back here.
        var nextSwitch = new FlowSwitch
        {
            Id = "AddLoggingNextStep",
            Name = "Next Step",
            Cases =
            {
                new FlowSwitchCase(LoggingFlow.Step.Write, ctx => nextStep.Get(ctx) == LoggingFlow.Step.Write),
                new FlowSwitchCase(LoggingFlow.Step.DataCheck, ctx => nextStep.Get(ctx) == LoggingFlow.Step.DataCheck),
                new FlowSwitchCase(LoggingFlow.Step.CodeReview, ctx => nextStep.Get(ctx) == LoggingFlow.Step.CodeReview),
                new FlowSwitchCase(LoggingFlow.Step.Ship, ctx => nextStep.Get(ctx) == LoggingFlow.Step.Ship),
                new FlowSwitchCase(LoggingFlow.Step.NeedsHuman, ctx => nextStep.Get(ctx) == LoggingFlow.Step.NeedsHuman),
                new FlowSwitchCase(LoggingFlow.Step.Failed, _ => true),
            },
        };
        nextSwitch.SetDisplayText("Next Step");

        // ── Write ──
        var writeRun = new WaitForAgentRunActivity
        {
            Id = "WriteLogging",
            Name = "Add Logging (agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx)),
            Task = new Input<string>("implement"),
            Role = new Input<string?>(AgentRole.Developer.ToWire()),
            Action = new Input<string?>(AgentAction.AddObservability.ToWire()),
            PlanJson = new Input<string>(ctx => AddLogging.WritePlanJson(Gap(ctx)!, notes.Get(ctx))),
            SessionId = new Input<string>(ctx => $"adl-{issueNumber.Get(ctx)}-logging-{sessionSuffix.Get(ctx)}-w{writes.Get(ctx) + 1}"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(writeOkVar),
            ErrorMessage = new Output<string?>(writeError),
        };
        writeRun.SetDisplayText("Add Logging (agent run)");

        var writeOk = new FlowDecision(ctx => writeOkVar.Get(ctx)) { Id = "WriteLoggingOk", Name = "Logging Written?" };
        writeOk.SetDisplayText("Logging Written?");

        var countWrite = new SetVariable
        {
            Id = "CountLoggingWrite",
            Name = "Count Write",
            Variable = writes,
            Value = new Input<object?>(ctx =>
            {
                nextStep.Set(ctx, LoggingFlow.Step.DataCheck);
                return (object)(writes.Get(ctx) + 1);
            }),
        };
        countWrite.SetDisplayText("Count Write");
        var emitWritten = Ev("EmitLogSignalWritten", "Emit LOG.SIGNAL.WRITTEN", _ => ObservabilityEvents.SignalWritten,
            ctx => new { writes = writes.Get(ctx) });

        var setWriteFailed = End("SetLoggingWriteFailed", "Write Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SignalFailed, ctx => DescribeRunFailure("logging", writeError.Get(ctx)));

        // ── Review runs (data check, then code review) ──
        ResolveReviewPromptActivity Prompt(string id, string name, string role, string action)
        {
            var p = new ResolveReviewPromptActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                WorkItemJson = new Input<string?>(ctx => JsonSerializer.Serialize(new { title = issueTitle.Get(ctx), gap = Gap(ctx), dataRules = LoggingFlow.DataRules })),
                BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
                Conventions = new Input<string?>(ctx => conventions.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Role = new Input<string?>(role),
                Action = new Input<string?>(action),
                ReviewPlanJson = new Output<string?>(reviewPlanJson),
                Error = new Output<string?>(promptError),
            };
            p.SetDisplayText(name);
            return p;
        }

        WaitForAgentRunActivity ReviewRun(string id, string name, string tag)
        {
            var r = new WaitForAgentRunActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                BranchName = new Input<string>(ctx => branchName.Get(ctx)),
                // The base branch's copy of the runner reviews the branch; the branch is only data.
                WorkflowRef = new Input<string?>(ctx => baseBranch.Get(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx)),
                Task = new Input<string>("review"),
                PlanJson = new Input<string>(ctx => reviewPlanJson.Get(ctx) ?? "{}"),
                SessionId = new Input<string>(ctx => $"adl-{issueNumber.Get(ctx)}-logging-{sessionSuffix.Get(ctx)}-{tag}{reviews.Get(ctx) + 1}"),
                AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
                TimeoutMinutes = new Input<int>(30),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Success = new Output<bool>(reviewOk),
                ErrorMessage = new Output<string?>(reviewError),
                ReviewDecision = new Output<string?>(reviewDecision),
                ReviewSummary = new Output<string?>(reviewSummary),
                ReviewCommentsJson = new Output<string?>(reviewComments),
            };
            r.SetDisplayText(name);
            return r;
        }

        var dataPrompt = Prompt("ResolveDataCheckPrompt", "Resolve Data Check Prompt",
            AgentRole.Security.ToWire(), AgentAction.AuditSecrets.ToWire());
        var dataRun = ReviewRun("DataCheck", "Data Check (read-only run)", "d");
        var readData = ReadReview("ReadDataCheck", "Read Data Check", verdict, writes, reviews, reviewOk, reviewDecision,
            reviewSummary, reviewComments, reviewError, notes, detail, nextStep, LoggingFlow.Step.CodeReview, "data check");
        var dataNoVerdict = NoVerdict("DataCheckNoVerdict", "No Data Check Verdict", verdict, reviews, promptError, reviewError,
            detail, nextStep, "data check");
        var emitDataCheck = Ev("EmitDataCheck", "Emit LOG.DATA_CHECK.* / LOG.REDACTION.LEAK",
            ctx => LoggingFlow.DataCheckEventType(verdict.Get(ctx) ?? ""),
            // Verdict and count only: a reviewer's words may quote the very value that leaked.
            ctx => new { verdict = verdict.Get(ctx), writes = writes.Get(ctx) });

        var codePrompt = Prompt("ResolveLoggingReviewPrompt", "Resolve Code Review Prompt",
            AgentRole.SeniorDeveloper.ToWire(), AgentAction.CodeReview.ToWire());
        var codeRun = ReviewRun("LoggingCodeReview", "Code Review (read-only run)", "r");
        var readCode = ReadReview("ReadLoggingReview", "Read Code Review", verdict, writes, reviews, reviewOk, reviewDecision,
            reviewSummary, reviewComments, reviewError, notes, detail, nextStep, LoggingFlow.Step.Ship, "code review");
        var codeNoVerdict = NoVerdict("LoggingReviewNoVerdict", "No Code Review Verdict", verdict, reviews, promptError, reviewError,
            detail, nextStep, "code review");
        var emitReviewed = Ev("EmitLogSignalReviewed", "Emit LOG.SIGNAL.REVIEWED", _ => ObservabilityEvents.SignalReviewed,
            ctx => new { verdict = verdict.Get(ctx), writes = writes.Get(ctx) });

        // ── Ship ──
        var openPr = new DispatchWorkflow
        {
            Id = "AddLoggingPullRequest",
            Name = "Open Pull Request (pull-request)",
            WorkflowDefinitionId = new("pull-request"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = issueTitle.Get(ctx),
                ["planJson"] = AddLogging.WritePlanJson(Gap(ctx)!, null),
                ["issueLabelsJson"] = JsonSerializer.Serialize(new[] { LoggingFlow.Label }),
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
        }) { Id = "AddLoggingPrOk", Name = "Pull Request Open?" };
        prOk.SetDisplayText("Pull Request Open?");

        var ci = new DispatchWorkflow
        {
            Id = "AddLoggingCi",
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
        var ciOk = new FlowDecision(ctx => ReadFlag(ciResult.Get(ctx), "passed")) { Id = "AddLoggingCiOk", Name = "CI Passed?" };
        ciOk.SetDisplayText("CI Passed?");

        // A person reviews and merges the pull request on the platform. Tamma never merges it.
        var waitMerged = new WaitForPRMergedActivity
        {
            Id = "AddLoggingWaitMerged",
            Name = "Wait For A Person To Merge",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PRNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            MergeSha = new Output<string?>(mergeSha),
        };
        waitMerged.SetDisplayText("Wait For A Person To Merge");

        var deploy = new DispatchWorkflow
        {
            Id = "AddLoggingDeploy",
            Name = "Deploy (deployment-pipeline)",
            WorkflowDefinitionId = new("deployment-pipeline"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["mergeSha"] = mergeSha.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["requireProdApproval"] = false,
                ["skipRelease"] = !string.IsNullOrWhiteSpace(releaseConfigJson.Get(ctx)),
            }),
            WaitForCompletion = new(true),
            Result = new(deployResult),
        };
        deploy.SetDisplayText("Deploy (deployment-pipeline)");

        var deployOk = new FlowDecision(ctx => ReadString(deployResult.Get(ctx), "deploymentStatus") == "success")
        { Id = "AddLoggingDeployOk", Name = "Deployed?" };
        deployOk.SetDisplayText("Deployed?");

        var setAdded = End("SetLoggingAdded", "Logging Added", outcome, detail, endEvent,
            LoggingFlow.Outcome.Added, ObservabilityEvents.SignalAdded, _ => "the logging is merged and deployed");
        var emitAdded = Ev("EmitLogSignalAdded", "Emit LOG.SIGNAL.ADDED", _ => ObservabilityEvents.SignalAdded,
            ctx => new { where = Gap(ctx)?.Where, sourceIssue = Gap(ctx)?.SourceIssue ?? 0, mergeSha = mergeSha.Get(ctx), writes = writes.Get(ctx) });

        // ── Ends that are not "added" ──
        var setGapInvalid = End("SetLoggingGapInvalid", "Gap Not Readable", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SignalFailed, _ => "the gap needs a repository, 'where' and 'missing'");
        var setIssueFailed = End("SetLoggingIssueFailed", "Tracking Issue Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SignalFailed, _ => "the tracking issue could not be filed or found");
        var setBranchFailed = End("SetLoggingBranchFailed", "Branch Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SignalFailed,
            ctx => $"the branch could not be created: {ReadString(branchResult.Get(ctx), "exitReason")}");
        var setRejected = End("SetLoggingRejected", "Still Changes After Rewrites", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SignalRejected,
            ctx => $"the checks still asked for changes after {writes.Get(ctx)} writes; the last findings are in the review runs on the branch");
        var setReviewFailed = End("SetLoggingReviewFailed", "Review Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SignalFailed, null);
        var setPrFailed = End("SetLoggingPrFailed", "Pull Request Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SignalFailed,
            ctx => $"the pull request could not be opened: {ReadString(prResult.Get(ctx), "errorCode")}");
        var setCiFailed = End("SetLoggingCiFailed", "CI Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SignalFailed,
            ctx => $"CI did not pass on #{prNumber.Get(ctx)}: {ReadString(ciResult.Get(ctx), "errorMessage")}");
        var setMergeTimeout = End("SetLoggingMergeTimeout", "Not Merged In Time", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SignalFailed,
            ctx => $"nobody merged #{prNumber.Get(ctx)} in time");
        var setDeployFailed = End("SetLoggingDeployFailed", "Deploy Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SignalFailed,
            ctx => $"#{prNumber.Get(ctx)} merged but the deploy did not finish: {ReadString(deployResult.Get(ctx), "deploymentStatus")}");

        var hasIssue = new FlowDecision(ctx => issueNumber.Get(ctx) > 0) { Id = "AddLoggingHasIssue", Name = "Tracking Issue To Update?" };
        hasIssue.SetDisplayText("Tracking Issue To Update?");
        var notify = new UpdateIssueStatusActivity
        {
            Id = "AddLoggingNotifyIssue",
            Name = "Tell A Person On The Issue",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Message = new Input<string>(ctx => $"Tamma could not finish adding this logging ({outcome.Get(ctx)}): {detail.Get(ctx)}"),
            AddLabels = new Input<string[]?>(_ => new[] { LoggingFlow.NeedsHumanLabel }),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        notify.SetDisplayText("Tell A Person On The Issue");
        var emitEnded = Ev("EmitLogSignalEnded", "Emit LOG.SIGNAL.REJECTED / FAILED", ctx => endEvent.Get(ctx),
            ctx => new { outcome = outcome.Get(ctx), detail = detail.Get(ctx), writes = writes.Get(ctx) });

        var outputs = new Sequence
        {
            Id = "SetAddLoggingOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetAddLoggingOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Set Outcome"),
                WithLabel(new SetOutput { Id = "SetAddLoggingIssueNumber", OutputName = new("issueNumber"), OutputValue = new(ctx => (object)issueNumber.Get(ctx)) }, "Set Issue Number"),
                WithLabel(new SetOutput { Id = "SetAddLoggingPrNumber", OutputName = new("prNumber"), OutputValue = new(ctx => (object)prNumber.Get(ctx)) }, "Set PR Number"),
                WithLabel(new SetOutput { Id = "SetAddLoggingDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
            },
        };
        outputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "FinishAddLogging", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "AddLoggingFlowchart",
            Start = init,
            Activities =
            {
                init, gapOk, emitPlanned, readConfig, trackingIssue, issueOk, createBranch, branchOk, nextSwitch,
                writeRun, writeOk, countWrite, emitWritten, setWriteFailed,
                dataPrompt, dataRun, readData, dataNoVerdict, emitDataCheck,
                codePrompt, codeRun, readCode, codeNoVerdict, emitReviewed,
                openPr, prOk, ci, ciOk, waitMerged, deploy, deployOk, setAdded, emitAdded,
                setGapInvalid, setIssueFailed, setBranchFailed, setRejected, setReviewFailed, setPrFailed,
                setCiFailed, setMergeTimeout, setDeployFailed, hasIssue, notify, emitEnded, outputs, finish,
            },
            Connections =
            {
                Connect(init, gapOk),
                ConnectOutcome(gapOk, "False", setGapInvalid),
                ConnectOutcome(gapOk, "True", emitPlanned),
                Connect(emitPlanned, readConfig),
                Connect(readConfig, trackingIssue),
                Connect(trackingIssue, issueOk),
                ConnectOutcome(issueOk, "False", setIssueFailed),
                ConnectOutcome(issueOk, "True", createBranch),
                Connect(createBranch, branchOk),
                ConnectOutcome(branchOk, "False", setBranchFailed),
                ConnectOutcome(branchOk, "True", nextSwitch),

                ConnectOutcome(nextSwitch, LoggingFlow.Step.Write, writeRun),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.DataCheck, dataPrompt),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.CodeReview, codePrompt),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.Ship, openPr),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.NeedsHuman, setRejected),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.Failed, setReviewFailed),

                // Write → data check.
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeReceived, writeOk),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeTimeout, setWriteFailed),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeFailed, setWriteFailed),
                ConnectOutcome(writeOk, "False", setWriteFailed),
                ConnectOutcome(writeOk, "True", countWrite),
                Connect(countWrite, emitWritten),
                Connect(emitWritten, nextSwitch), // loop back

                // Data check → code review (or rewrite).
                ConnectOutcome(dataPrompt, "Resolved", dataRun),
                ConnectOutcome(dataPrompt, "Failed", dataNoVerdict),
                ConnectOutcome(dataRun, WaitForAgentRunActivity.OutcomeReceived, readData),
                ConnectOutcome(dataRun, WaitForAgentRunActivity.OutcomeTimeout, dataNoVerdict),
                ConnectOutcome(dataRun, WaitForAgentRunActivity.OutcomeFailed, dataNoVerdict),
                Connect(readData, emitDataCheck),
                Connect(dataNoVerdict, emitDataCheck),
                Connect(emitDataCheck, nextSwitch), // loop back

                // Code review → ship (or rewrite).
                ConnectOutcome(codePrompt, "Resolved", codeRun),
                ConnectOutcome(codePrompt, "Failed", codeNoVerdict),
                ConnectOutcome(codeRun, WaitForAgentRunActivity.OutcomeReceived, readCode),
                ConnectOutcome(codeRun, WaitForAgentRunActivity.OutcomeTimeout, codeNoVerdict),
                ConnectOutcome(codeRun, WaitForAgentRunActivity.OutcomeFailed, codeNoVerdict),
                Connect(readCode, emitReviewed),
                Connect(codeNoVerdict, emitReviewed),
                Connect(emitReviewed, nextSwitch), // loop back

                // Ship: PR → CI → a person merges → deploy.
                Connect(openPr, prOk),
                ConnectOutcome(prOk, "False", setPrFailed),
                ConnectOutcome(prOk, "True", ci),
                Connect(ci, ciOk),
                ConnectOutcome(ciOk, "False", setCiFailed),
                ConnectOutcome(ciOk, "True", waitMerged),
                ConnectOutcome(waitMerged, "Merged", deploy),
                ConnectOutcome(waitMerged, "TimedOut", setMergeTimeout),
                Connect(deploy, deployOk),
                ConnectOutcome(deployOk, "True", setAdded),
                ConnectOutcome(deployOk, "False", setDeployFailed),
                Connect(setAdded, emitAdded),
                Connect(emitAdded, outputs),

                // Every other end: tell a person on the tracking issue, then record it.
                Connect(setGapInvalid, hasIssue),
                Connect(setIssueFailed, hasIssue),
                Connect(setBranchFailed, hasIssue),
                Connect(setWriteFailed, hasIssue),
                Connect(setRejected, hasIssue),
                Connect(setReviewFailed, hasIssue),
                Connect(setPrFailed, hasIssue),
                Connect(setCiFailed, hasIssue),
                Connect(setMergeTimeout, hasIssue),
                Connect(setDeployFailed, hasIssue),
                ConnectOutcome(hasIssue, "True", notify),
                ConnectOutcome(hasIssue, "False", emitEnded),
                ConnectOutcome(notify, "Updated", emitEnded),
                ConnectOutcome(notify, "Failed", emitEnded),
                Connect(emitEnded, outputs),

                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, setWriteFailed, dataNoVerdict, emitDataCheck, codeNoVerdict, emitReviewed,
            hasIssue, emitEnded, outputs);
        builder.Root = flowchart;
    }
}
