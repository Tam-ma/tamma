using System.Text.Json;
using Elsa.Expressions.Models;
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
using Tamma.Activities.Policy;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Observability;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;
using static Tamma.ElsaServer.Workflows.LoggingFlowParts;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Sets up production logging for a project once, then checks that it still works
/// (definition <c>prod-logging-setup</c>).
///
/// <para><b>Mode.</b> <c>setup</c> or <c>check</c> when the caller says so; otherwise
/// <c>check</c> when the repo's <c>.tamma/config.json</c> records an <c>observability</c>
/// section, else <c>setup</c>. A tenant schedule runs it with <c>mode=check</c>.</para>
///
/// <para><b>Setup</b>:
/// <list type="number">
///   <item>File (or reuse) the tracking issue and its <c>tamma/</c> branch.</item>
///   <item><b>Plan</b>: an agent run as <c>devops/plan-observability</c>. The agent picks the
///     backend from what the project and its host already use, and plans redaction,
///     retention, alerts, dashboards and cost. A plan without a backend fails the run.</item>
///   <item><b>Implement</b>: an agent run as <c>devops/implement-infrastructure</c>: everything as
///     code, redaction at the source and in the pipeline, a test that a fake secret and a
///     fake email arrive redacted, and the setup recorded in <c>.tamma/config.json</c>.</item>
///   <item><b>Data check</b>: a read-only review run as <c>security/audit-secrets</c>. Findings →
///     implement again, at most <see cref="LoggingFlow.MaxWrites"/> times, then needs-human.</item>
///   <item>Open the pull request with the plan and its cost, run CI once, and wait for a
///     person to merge it. The merge is the plan's approval.</item>
///   <item><b>Governance gate</b> (<c>effect:observability.setup</c>, Seam E): only an automated
///     answer deploys through <c>deployment-pipeline</c>. Otherwise a person deploys it.</item>
/// </list></para>
///
/// <para><b>Check</b>: a read-only run as <c>devops/monitor-health</c> on the base branch:
/// logs arriving, alerts wired, the redaction test, retention. Pass → <c>OBS.CHECK.PASSED</c>.
/// Anything else (no verdict included) files the <c>Production logging check failed</c> issue
/// (<c>tamma:observability</c>) → <c>OBS.CHECK.FAILED</c>.</para>
///
/// <para>Inputs: <c>repository, tenantId, baseBranch, mode</c>. Outputs: <c>outcome</c>
/// (set-up | check-passed | check-failed | needs-human | failed), <c>mode</c>,
/// <c>issueNumber</c>, <c>prNumber</c>, <c>detail</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class ProdLoggingSetupWorkflow : WorkflowBase
{
    public const string DefinitionId = "prod-logging-setup";

    /// <summary>The catalog key the setup's governance gate asks about.</summary>
    public static readonly string SetupActionKey = "effect:" + ExternalEffect.ObservabilitySetup.ToWire();

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Production Logging Setup";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Set up production logging as code once (plan, data check, human merge, governance gate), then check it on a schedule";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var requestedMode = builder.WithVariable<string>("RequestedMode", "").Persisted();
        var mode = builder.WithVariable<string>("Mode", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var releaseConfigJson = builder.WithVariable<string>("ReleaseConfigJson", "").Persisted();
        var observabilityConfigJson = builder.WithVariable<string>("ObservabilityConfigJson", "").Persisted();
        var sessionSuffix = builder.WithVariable<string>("SessionSuffix", "").Persisted();

        var issueResult = builder.WithVariable<IDictionary<string, object>>("TrackingIssueResult", null!).Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var branchResult = builder.WithVariable<IDictionary<string, object>>("BranchResult", null!).Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();

        var planOk = builder.WithVariable<bool>("PlanSuccess", false).Persisted();
        var planReport = builder.WithVariable<string>("PlanReport", "").Persisted();
        var agentError = builder.WithVariable<string>("AgentError", "").Persisted();
        var writes = builder.WithVariable<int>("Writes", 0).Persisted();
        var writeOkVar = builder.WithVariable<bool>("WriteSuccess", false).Persisted();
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
        var ciResult = builder.WithVariable<IDictionary<string, object>>("CiResult", null!).Persisted();
        var mergeSha = builder.WithVariable<string>("MergeSha", "").Persisted();
        var gateOutcome = builder.WithVariable<string>("GateOutcome", "").Persisted();
        var gateEnforced = builder.WithVariable<bool>("GateEnforced", false).Persisted();
        var gateReason = builder.WithVariable<string>("GateReason", "").Persisted();
        var gateAuthorizationId = builder.WithVariable<string>("GateAuthorizationId", "").Persisted();
        var deployResult = builder.WithVariable<IDictionary<string, object>>("DeployResult", null!).Persisted();
        var checkIssueResult = builder.WithVariable<IDictionary<string, object>>("CheckIssueResult", null!).Persisted();

        var outcome = builder.WithVariable<string>("Outcome", LoggingFlow.Outcome.Failed).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();
        var endEvent = builder.WithVariable<string>("EndEvent", ObservabilityEvents.SetupFailed).Persisted();

        ObservabilityPlan? Plan(ExpressionExecutionContext ctx) => ObservabilityPlan.Parse(planReport.Get(ctx));

        var init = new SetVariable
        {
            Id = "InitProdLogging",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                requestedMode.Set(ctx, ctx.GetInput<string>("mode") ?? "");
                sessionSuffix.Set(ctx, SessionSuffix(ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        Tamma.Activities.Observability.EmitObservabilityEventActivity Ev(string id, string name,
            Func<ExpressionExecutionContext, string> type, Func<ExpressionExecutionContext, object> data)
            => Event(id, name, DefinitionId, type, repository, tenantId, issueNumber, prNumber, data);

        var repoOk = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(repository.Get(ctx))) { Id = "ProdLoggingRepoOk", Name = "Repository Given?" };
        repoOk.SetDisplayText("Repository Given?");

        var readConfig = new ReadRepoConventionsActivity
        {
            Id = "ReadProdLoggingConfig",
            Name = "Read Repo Config",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Conventions = new Output<string>(conventions),
            ReleaseConfigJson = new Output<string>(releaseConfigJson),
            ObservabilityConfigJson = new Output<string>(observabilityConfigJson),
        };
        readConfig.SetDisplayText("Read Repo Config");

        var resolveMode = new SetVariable
        {
            Id = "ResolveProdLoggingMode",
            Name = "Setup Or Check?",
            Variable = mode,
            Value = new Input<object?>(ctx => (object)ProdLogging.ResolveMode(requestedMode.Get(ctx), observabilityConfigJson.Get(ctx))),
        };
        resolveMode.SetDisplayText("Setup Or Check?");

        var isCheck = new FlowDecision(ctx => mode.Get(ctx) == ProdLogging.ModeCheck) { Id = "ProdLoggingIsCheck", Name = "Check Mode?" };
        isCheck.SetDisplayText("Check Mode?");

        // ── Review runs (the setup's data check, and the scheduled check) ──
        ResolveReviewPromptActivity Prompt(string id, string name, string role, string action, Func<ExpressionExecutionContext, object> workItem)
        {
            var p = new ResolveReviewPromptActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                WorkItemJson = new Input<string?>(ctx => JsonSerializer.Serialize(workItem(ctx))),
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

        WaitForAgentRunActivity ReviewRun(string id, string name, string tag, Func<ExpressionExecutionContext, string> branch)
        {
            var r = new WaitForAgentRunActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                BranchName = new Input<string>(ctx => branch(ctx)),
                // The base branch's copy of the runner reviews; the branch is only data.
                WorkflowRef = new Input<string?>(ctx => baseBranch.Get(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                IssueTitle = new Input<string>(ProdLogging.SetupIssueTitle),
                Task = new Input<string>("review"),
                PlanJson = new Input<string>(ctx => reviewPlanJson.Get(ctx) ?? "{}"),
                SessionId = new Input<string>(ctx => $"adl-{issueNumber.Get(ctx)}-obs-{sessionSuffix.Get(ctx)}-{tag}{reviews.Get(ctx) + 1}"),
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

        WaitForAgentRunActivity AgentRun(string id, string name, string role, string action, string tag,
            Func<ExpressionExecutionContext, string> plan, Elsa.Workflows.Memory.Variable<bool> ok, Elsa.Workflows.Memory.Variable<string>? report)
        {
            var run = new WaitForAgentRunActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                BranchName = new Input<string>(ctx => branchName.Get(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                IssueTitle = new Input<string>(ProdLogging.SetupIssueTitle),
                Task = new Input<string>("implement"),
                Role = new Input<string?>(role),
                Action = new Input<string?>(action),
                PlanJson = new Input<string>(ctx => plan(ctx)),
                SessionId = new Input<string>(ctx => $"adl-{issueNumber.Get(ctx)}-obs-{sessionSuffix.Get(ctx)}-{tag}{writes.Get(ctx) + 1}"),
                AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
                TimeoutMinutes = new Input<int>(30),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Success = new Output<bool>(ok),
                ErrorMessage = new Output<string?>(agentError),
            };
            if (report is not null) run.ReportJson = new Output<string?>(report);
            run.SetDisplayText(name);
            return run;
        }

        // ── Check ──
        var checkPrompt = Prompt("ResolveObsCheckPrompt", "Resolve Check Prompt",
            AgentRole.Devops.ToWire(), AgentAction.MonitorHealth.ToWire(),
            ctx => new { title = "Check production logging", observability = observabilityConfigJson.Get(ctx), dataRules = LoggingFlow.DataRules });
        var checkRun = ReviewRun("ObsCheck", "Check Production Logging (read-only run)", "c", ctx => baseBranch.Get(ctx));
        var readCheck = ReadReview("ReadObsCheck", "Read Check", verdict, writes, reviews, reviewOk, reviewDecision,
            reviewSummary, reviewComments, reviewError, notes, detail, nextStep, LoggingFlow.Step.Ship, "logging check");
        var checkNoVerdict = NoVerdict("ObsCheckNoVerdict", "No Check Verdict", verdict, reviews, promptError, reviewError,
            detail, nextStep, "logging check");
        var checkPassed = new FlowDecision(ctx => verdict.Get(ctx) == LoggingFlow.Verdict.Approve) { Id = "ObsCheckPassed", Name = "Check Passed?" };
        checkPassed.SetDisplayText("Check Passed?");
        var setCheckPassed = End("SetObsCheckPassed", "Check Passed", outcome, detail, endEvent,
            LoggingFlow.Outcome.CheckPassed, ObservabilityEvents.CheckPassed, null);
        var emitCheckPassed = Ev("EmitObsCheckPassed", "Emit OBS.CHECK.PASSED", _ => ObservabilityEvents.CheckPassed,
            ctx => new { detail = detail.Get(ctx) });
        var setCheckFailed = End("SetObsCheckFailed", "Check Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.CheckFailed, ObservabilityEvents.CheckFailed, null);
        var fileCheckIssue = new DispatchWorkflow
        {
            Id = "FileObsCheckIssue",
            Name = "File Check Issue (create-issues)",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issuesJson"] = LoggingFlow.IssueDraftJson(ProdLogging.CheckIssueTitle, ProdLogging.CheckIssueBody(detail.Get(ctx), notes.Get(ctx))),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(checkIssueResult),
        };
        fileCheckIssue.SetDisplayText("File Check Issue (create-issues)");
        var emitCheckFailed = Ev("EmitObsCheckFailed", "Emit OBS.CHECK.FAILED", _ => ObservabilityEvents.CheckFailed, ctx => new
        {
            detail = detail.Get(ctx),
            checkIssue = LoggingFlow.FirstIssueNumber(ReadString(checkIssueResult.Get(ctx), "itemsJson")),
        });

        // ── Setup ──
        var emitStarted = Ev("EmitObsSetupStarted", "Emit OBS.SETUP.STARTED", _ => ObservabilityEvents.SetupStarted,
            ctx => new { requestedMode = requestedMode.Get(ctx) });

        var trackingIssue = new DispatchWorkflow
        {
            Id = "ObsTrackingIssue",
            Name = "File Or Reuse Tracking Issue (create-issues)",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issuesJson"] = LoggingFlow.IssueDraftJson(ProdLogging.SetupIssueTitle, ProdLogging.SetupIssueBody),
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
        }) { Id = "ObsIssueOk", Name = "Tracking Issue?" };
        issueOk.SetDisplayText("Tracking Issue?");

        var createBranch = new DispatchWorkflow
        {
            Id = "ObsBranch",
            Name = "Create Or Reuse Branch (branch-creation)",
            WorkflowDefinitionId = new("branch-creation"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = ProdLogging.SetupIssueTitle,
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
        }) { Id = "ObsBranchOk", Name = "Branch Ready?" };
        branchOk.SetDisplayText("Branch Ready?");

        var planRun = AgentRun("PlanObservability", "Plan Observability (agent run)",
            AgentRole.Devops.ToWire(), AgentAction.PlanObservability.ToWire(), "p",
            _ => ProdLogging.PlanPlanJson(), planOk, planReport);
        var planValid = new FlowDecision(ctx => planOk.Get(ctx) && Plan(ctx) is not null) { Id = "ObsPlanValid", Name = "Plan Readable?" };
        planValid.SetDisplayText("Plan Readable?");
        var emitPlanned = Ev("EmitObsSetupPlanned", "Emit OBS.SETUP.PLANNED", _ => ObservabilityEvents.SetupPlanned,
            ctx => new { backend = Plan(ctx)?.Backend, cost = Plan(ctx)?.Cost, planPath = Plan(ctx)?.PlanPath });

        // The loop header: every implement run and every data check comes back here.
        var nextSwitch = new FlowSwitch
        {
            Id = "ObsNextStep",
            Name = "Next Step",
            Cases =
            {
                new FlowSwitchCase(LoggingFlow.Step.Write, ctx => nextStep.Get(ctx) == LoggingFlow.Step.Write),
                new FlowSwitchCase(LoggingFlow.Step.DataCheck, ctx => nextStep.Get(ctx) == LoggingFlow.Step.DataCheck),
                new FlowSwitchCase(LoggingFlow.Step.Ship, ctx => nextStep.Get(ctx) == LoggingFlow.Step.Ship),
                new FlowSwitchCase(LoggingFlow.Step.NeedsHuman, ctx => nextStep.Get(ctx) == LoggingFlow.Step.NeedsHuman),
                new FlowSwitchCase(LoggingFlow.Step.Failed, _ => true),
            },
        };
        nextSwitch.SetDisplayText("Next Step");

        var implementRun = AgentRun("ImplementObservability", "Implement Observability (agent run)",
            AgentRole.Devops.ToWire(), AgentAction.ImplementInfrastructure.ToWire(), "w",
            ctx => ProdLogging.ImplementPlanJson(Plan(ctx), notes.Get(ctx)), writeOkVar, null);
        var implementOk = new FlowDecision(ctx => writeOkVar.Get(ctx)) { Id = "ImplementObservabilityOk", Name = "Implemented?" };
        implementOk.SetDisplayText("Implemented?");
        var countWrite = new SetVariable
        {
            Id = "CountObsWrite",
            Name = "Count Write",
            Variable = writes,
            Value = new Input<object?>(ctx =>
            {
                nextStep.Set(ctx, LoggingFlow.Step.DataCheck);
                return (object)(writes.Get(ctx) + 1);
            }),
        };
        countWrite.SetDisplayText("Count Write");
        var emitImplemented = Ev("EmitObsSetupImplemented", "Emit OBS.SETUP.IMPLEMENTED", _ => ObservabilityEvents.SetupImplemented,
            ctx => new { writes = writes.Get(ctx) });

        var dataPrompt = Prompt("ResolveObsDataCheckPrompt", "Resolve Data Check Prompt",
            AgentRole.Security.ToWire(), AgentAction.AuditSecrets.ToWire(),
            ctx => new { title = ProdLogging.SetupIssueTitle, plan = Plan(ctx), dataRules = LoggingFlow.DataRules });
        var dataRun = ReviewRun("ObsDataCheck", "Data Check (read-only run)", "d", ctx => branchName.Get(ctx));
        var readData = ReadReview("ReadObsDataCheck", "Read Data Check", verdict, writes, reviews, reviewOk, reviewDecision,
            reviewSummary, reviewComments, reviewError, notes, detail, nextStep, LoggingFlow.Step.Ship, "data check");
        var dataNoVerdict = NoVerdict("ObsDataCheckNoVerdict", "No Data Check Verdict", verdict, reviews, promptError, reviewError,
            detail, nextStep, "data check");
        var emitDataCheck = Ev("EmitObsDataCheck", "Emit LOG.DATA_CHECK.* / LOG.REDACTION.LEAK",
            ctx => LoggingFlow.DataCheckEventType(verdict.Get(ctx) ?? ""),
            // Verdict and count only: a reviewer's words may quote the very value that leaked.
            ctx => new { verdict = verdict.Get(ctx), writes = writes.Get(ctx) });

        var openPr = new DispatchWorkflow
        {
            Id = "ObsPullRequest",
            Name = "Open Pull Request (pull-request)",
            WorkflowDefinitionId = new("pull-request"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = ProdLogging.SetupIssueTitle,
                ["planJson"] = ProdLogging.ImplementPlanJson(Plan(ctx), null),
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
            return ReadFlag(prResult.Get(ctx), "success") && prNumber.Get(ctx) > 0;
        }) { Id = "ObsPrOk", Name = "Pull Request Open?" };
        prOk.SetDisplayText("Pull Request Open?");

        // The plan and its cost go on the pull request: merging it is the approval.
        var postPlan = new PostPullRequestFindingsActivity
        {
            Id = "ObsPostPlan",
            Name = "Post Plan And Cost",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            Body = new Input<string?>(ctx => ProdLogging.PlanComment(Plan(ctx))),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        postPlan.SetDisplayText("Post Plan And Cost");

        var ci = new DispatchWorkflow
        {
            Id = "ObsCi",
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
        var ciOk = new FlowDecision(ctx => ReadFlag(ciResult.Get(ctx), "passed")) { Id = "ObsCiOk", Name = "CI Passed?" };
        ciOk.SetDisplayText("CI Passed?");

        var waitMerged = new WaitForPRMergedActivity
        {
            Id = "ObsWaitMerged",
            Name = "Wait For A Person To Merge (approval)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PRNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            MergeSha = new Output<string?>(mergeSha),
        };
        waitMerged.SetDisplayText("Wait For A Person To Merge (approval)");

        var gate = new CheckActionGateActivity
        {
            Id = "CheckObsSetupGate",
            Name = "Check Setup Gate",
            ActionKey = new Input<string>(SetupActionKey),
            Role = new Input<string?>(AgentRole.Devops.ToWire()),
            Operation = new Input<string?>("observability-setup"),
            Target = new Input<string?>(ctx => repository.Get(ctx)),
            CorrelationId = new Input<string?>(ctx => ctx.GetWorkflowExecutionContext().Id),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Output<string?>(gateOutcome),
            Enforced = new Output<bool>(gateEnforced),
            Reason = new Output<string?>(gateReason),
            AuthorizationId = new Output<string?>(gateAuthorizationId),
        };
        gate.SetDisplayText("Check Setup Gate");
        // Only an explicit automated answer deploys, enforced or not. An unreachable gate is not a grant.
        var gateAutomates = new FlowDecision(ctx => ProdLogging.GateAutomates(gateOutcome.Get(ctx)))
        { Id = "ObsGateAutomates", Name = "Setup Automated?" };
        gateAutomates.SetDisplayText("Setup Automated?");

        var deploy = new DispatchWorkflow
        {
            Id = "ObsDeploy",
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
        { Id = "ObsDeployOk", Name = "Deployed?" };
        deployOk.SetDisplayText("Deployed?");

        var setSetUp = End("SetObsSetUp", "Set Up", outcome, detail, endEvent,
            LoggingFlow.Outcome.SetUp, ObservabilityEvents.SetupCompleted, _ => "production logging is merged and deployed");
        var emitCompleted = Ev("EmitObsSetupCompleted", "Emit OBS.SETUP.COMPLETED", _ => ObservabilityEvents.SetupCompleted,
            ctx => new { backend = Plan(ctx)?.Backend, mergeSha = mergeSha.Get(ctx), writes = writes.Get(ctx) });

        // ── Ends that are not set up ──
        var setRepoMissing = End("SetObsRepoMissing", "No Repository", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SetupFailed, _ => "no repository was given");
        var setIssueFailed = End("SetObsIssueFailed", "Tracking Issue Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SetupFailed, _ => "the tracking issue could not be filed or found");
        var setBranchFailed = End("SetObsBranchFailed", "Branch Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SetupFailed,
            ctx => $"the branch could not be created: {ReadString(branchResult.Get(ctx), "exitReason")}");
        var setPlanFailed = End("SetObsPlanFailed", "Plan Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SetupFailed,
            ctx => planOk.Get(ctx) ? "the plan run gave no plan with a backend and a summary" : DescribeRunFailure("plan", agentError.Get(ctx)));
        var setImplementFailed = End("SetObsImplementFailed", "Implement Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SetupFailed, ctx => DescribeRunFailure("implement", agentError.Get(ctx)));
        var setRejected = End("SetObsRejected", "Still Changes After Rewrites", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SetupFailed,
            ctx => $"the data check still found problems after {writes.Get(ctx)} writes; the last findings are in the review runs on the branch");
        var setReviewFailed = End("SetObsReviewFailed", "Data Check Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SetupFailed, null);
        var setPrFailed = End("SetObsPrFailed", "Pull Request Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.Failed, ObservabilityEvents.SetupFailed,
            ctx => $"the pull request could not be opened: {ReadString(prResult.Get(ctx), "errorCode")}");
        var setPlanNotPosted = End("SetObsPlanNotPosted", "Plan Not Posted", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SetupFailed,
            ctx => $"the plan and its cost could not be posted on #{prNumber.Get(ctx)}, so merging it cannot count as approval");
        var setCiFailed = End("SetObsCiFailed", "CI Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SetupFailed,
            ctx => $"CI did not pass on #{prNumber.Get(ctx)}: {ReadString(ciResult.Get(ctx), "errorMessage")}");
        var setMergeTimeout = End("SetObsMergeTimeout", "Not Merged In Time", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SetupFailed, ctx => $"nobody merged #{prNumber.Get(ctx)} in time");
        var setBlocked = End("SetObsBlocked", "Gate Needs A Person", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SetupBlocked,
            ctx => $"#{prNumber.Get(ctx)} is merged, but the governance gate for {SetupActionKey} answered '{gateOutcome.Get(ctx)}' ({gateReason.Get(ctx)}). A person deploys it.");
        var setDeployFailed = End("SetObsDeployFailed", "Deploy Failed", outcome, detail, endEvent,
            LoggingFlow.Outcome.NeedsHuman, ObservabilityEvents.SetupFailed,
            ctx => $"#{prNumber.Get(ctx)} merged but the deploy did not finish: {ReadString(deployResult.Get(ctx), "deploymentStatus")}");

        var hasIssue = new FlowDecision(ctx => issueNumber.Get(ctx) > 0) { Id = "ObsHasIssue", Name = "Tracking Issue To Update?" };
        hasIssue.SetDisplayText("Tracking Issue To Update?");
        var notify = new UpdateIssueStatusActivity
        {
            Id = "ObsNotifyIssue",
            Name = "Tell A Person On The Issue",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Message = new Input<string>(ctx => $"Tamma could not finish the production logging setup ({outcome.Get(ctx)}): {detail.Get(ctx)}"),
            AddLabels = new Input<string[]?>(_ => new[] { LoggingFlow.NeedsHumanLabel }),
            PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        notify.SetDisplayText("Tell A Person On The Issue");
        var emitEnded = Ev("EmitObsSetupEnded", "Emit OBS.SETUP.FAILED / BLOCKED", ctx => endEvent.Get(ctx) ?? ObservabilityEvents.SetupFailed, ctx => new
        {
            outcome = outcome.Get(ctx),
            detail = detail.Get(ctx),
            gateOutcome = gateOutcome.Get(ctx),
            gateReason = gateReason.Get(ctx),
            authorizationId = gateAuthorizationId.Get(ctx),
        });

        var outputs = new Sequence
        {
            Id = "SetProdLoggingOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetProdLoggingOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Set Outcome"),
                WithLabel(new SetOutput { Id = "SetProdLoggingMode", OutputName = new("mode"), OutputValue = new(ctx => (object)(mode.Get(ctx) ?? "")) }, "Set Mode"),
                WithLabel(new SetOutput { Id = "SetProdLoggingIssueNumber", OutputName = new("issueNumber"), OutputValue = new(ctx => (object)issueNumber.Get(ctx)) }, "Set Issue Number"),
                WithLabel(new SetOutput { Id = "SetProdLoggingPrNumber", OutputName = new("prNumber"), OutputValue = new(ctx => (object)prNumber.Get(ctx)) }, "Set PR Number"),
                WithLabel(new SetOutput { Id = "SetProdLoggingDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
            },
        };
        outputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "FinishProdLogging", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "ProdLoggingSetupFlowchart",
            Start = init,
            Activities =
            {
                init, repoOk, readConfig, resolveMode, isCheck,
                checkPrompt, checkRun, readCheck, checkNoVerdict, checkPassed, setCheckPassed, emitCheckPassed,
                setCheckFailed, fileCheckIssue, emitCheckFailed,
                emitStarted, trackingIssue, issueOk, createBranch, branchOk, planRun, planValid, emitPlanned, nextSwitch,
                implementRun, implementOk, countWrite, emitImplemented,
                dataPrompt, dataRun, readData, dataNoVerdict, emitDataCheck,
                openPr, prOk, postPlan, ci, ciOk, waitMerged, gate, gateAutomates, deploy, deployOk, setSetUp, emitCompleted,
                setRepoMissing, setIssueFailed, setBranchFailed, setPlanFailed, setImplementFailed, setRejected, setReviewFailed,
                setPrFailed, setPlanNotPosted, setCiFailed, setMergeTimeout, setBlocked, setDeployFailed, hasIssue, notify, emitEnded, outputs, finish,
            },
            Connections =
            {
                Connect(init, repoOk),
                ConnectOutcome(repoOk, "False", setRepoMissing),
                ConnectOutcome(repoOk, "True", readConfig),
                Connect(readConfig, resolveMode),
                Connect(resolveMode, isCheck),
                ConnectOutcome(isCheck, "True", checkPrompt),
                ConnectOutcome(isCheck, "False", emitStarted),

                // ── Check: pass → quiet; anything else → an issue ──
                ConnectOutcome(checkPrompt, "Resolved", checkRun),
                ConnectOutcome(checkPrompt, "Failed", checkNoVerdict),
                ConnectOutcome(checkRun, WaitForAgentRunActivity.OutcomeReceived, readCheck),
                ConnectOutcome(checkRun, WaitForAgentRunActivity.OutcomeTimeout, checkNoVerdict),
                ConnectOutcome(checkRun, WaitForAgentRunActivity.OutcomeFailed, checkNoVerdict),
                Connect(readCheck, checkPassed),
                Connect(checkNoVerdict, checkPassed),
                ConnectOutcome(checkPassed, "True", setCheckPassed),
                Connect(setCheckPassed, emitCheckPassed),
                Connect(emitCheckPassed, outputs),
                ConnectOutcome(checkPassed, "False", setCheckFailed),
                Connect(setCheckFailed, fileCheckIssue),
                Connect(fileCheckIssue, emitCheckFailed),
                Connect(emitCheckFailed, outputs),

                // ── Setup: issue, branch, plan ──
                Connect(emitStarted, trackingIssue),
                Connect(trackingIssue, issueOk),
                ConnectOutcome(issueOk, "False", setIssueFailed),
                ConnectOutcome(issueOk, "True", createBranch),
                Connect(createBranch, branchOk),
                ConnectOutcome(branchOk, "False", setBranchFailed),
                ConnectOutcome(branchOk, "True", planRun),
                ConnectOutcome(planRun, WaitForAgentRunActivity.OutcomeReceived, planValid),
                ConnectOutcome(planRun, WaitForAgentRunActivity.OutcomeTimeout, setPlanFailed),
                ConnectOutcome(planRun, WaitForAgentRunActivity.OutcomeFailed, setPlanFailed),
                ConnectOutcome(planValid, "False", setPlanFailed),
                ConnectOutcome(planValid, "True", emitPlanned),
                Connect(emitPlanned, nextSwitch),

                ConnectOutcome(nextSwitch, LoggingFlow.Step.Write, implementRun),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.DataCheck, dataPrompt),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.Ship, openPr),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.NeedsHuman, setRejected),
                ConnectOutcome(nextSwitch, LoggingFlow.Step.Failed, setReviewFailed),

                // Implement → data check.
                ConnectOutcome(implementRun, WaitForAgentRunActivity.OutcomeReceived, implementOk),
                ConnectOutcome(implementRun, WaitForAgentRunActivity.OutcomeTimeout, setImplementFailed),
                ConnectOutcome(implementRun, WaitForAgentRunActivity.OutcomeFailed, setImplementFailed),
                ConnectOutcome(implementOk, "False", setImplementFailed),
                ConnectOutcome(implementOk, "True", countWrite),
                Connect(countWrite, emitImplemented),
                Connect(emitImplemented, nextSwitch), // loop back

                // Data check → ship (or implement again).
                ConnectOutcome(dataPrompt, "Resolved", dataRun),
                ConnectOutcome(dataPrompt, "Failed", dataNoVerdict),
                ConnectOutcome(dataRun, WaitForAgentRunActivity.OutcomeReceived, readData),
                ConnectOutcome(dataRun, WaitForAgentRunActivity.OutcomeTimeout, dataNoVerdict),
                ConnectOutcome(dataRun, WaitForAgentRunActivity.OutcomeFailed, dataNoVerdict),
                Connect(readData, emitDataCheck),
                Connect(dataNoVerdict, emitDataCheck),
                Connect(emitDataCheck, nextSwitch), // loop back

                // Ship: PR + plan → CI → a person merges → governance gate → deploy.
                Connect(openPr, prOk),
                ConnectOutcome(prOk, "False", setPrFailed),
                ConnectOutcome(prOk, "True", postPlan),
                ConnectOutcome(postPlan, "Posted", ci),
                ConnectOutcome(postPlan, "Failed", setPlanNotPosted),
                Connect(ci, ciOk),
                ConnectOutcome(ciOk, "False", setCiFailed),
                ConnectOutcome(ciOk, "True", waitMerged),
                ConnectOutcome(waitMerged, "Merged", gate),
                ConnectOutcome(waitMerged, "TimedOut", setMergeTimeout),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeAutomated, gateAutomates),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeRequiresHuman, setBlocked),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeDenied, setBlocked),
                ConnectOutcome(gateAutomates, "True", deploy),
                ConnectOutcome(gateAutomates, "False", setBlocked),
                Connect(deploy, deployOk),
                ConnectOutcome(deployOk, "True", setSetUp),
                ConnectOutcome(deployOk, "False", setDeployFailed),
                Connect(setSetUp, emitCompleted),
                Connect(emitCompleted, outputs),

                // Every other setup end: tell a person on the tracking issue, then record it.
                Connect(setRepoMissing, hasIssue),
                Connect(setIssueFailed, hasIssue),
                Connect(setBranchFailed, hasIssue),
                Connect(setPlanFailed, hasIssue),
                Connect(setImplementFailed, hasIssue),
                Connect(setRejected, hasIssue),
                Connect(setReviewFailed, hasIssue),
                Connect(setPrFailed, hasIssue),
                Connect(setCiFailed, hasIssue),
                Connect(setMergeTimeout, hasIssue),
                Connect(setBlocked, hasIssue),
                Connect(setPlanNotPosted, hasIssue),
                Connect(setDeployFailed, hasIssue),
                ConnectOutcome(hasIssue, "True", notify),
                ConnectOutcome(hasIssue, "False", emitEnded),
                ConnectOutcome(notify, "Updated", emitEnded),
                ConnectOutcome(notify, "Failed", emitEnded),
                Connect(emitEnded, outputs),

                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, checkNoVerdict, checkPassed, setPlanFailed, setImplementFailed, dataNoVerdict, emitDataCheck,
            setBlocked, hasIssue, emitEnded, outputs);
        builder.Root = flowchart;
    }
}
