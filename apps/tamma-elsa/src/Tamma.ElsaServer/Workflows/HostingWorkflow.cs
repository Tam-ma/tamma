using System.Text.Json;
using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Context;
using Tamma.Activities.Hosting;
using Tamma.Activities.Policy;
using Tamma.Activities.Release;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.CiHealth;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;
using Tamma.Core.Hosting;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// <c>hosting</c> — chooses where a project is hosted, writes it down as code and a
/// deploy-target record, and does the first deploy. Also used for later hosting and config
/// changes (a <c>request</c>), which go through the same plan, pull request and apply steps
/// and never edit a live server.
///
/// <list type="number">
///   <item><b>Gate</b>: <c>effect:hosting.change</c>. Denied ends the run (refused). A person
///     always approves the change later, so the key can only refuse.</item>
///   <item><b>Plan</b> (setup mode): a read-only runner run, devops / <c>plan-deployment</c>.
///     The agent picks the host, the environments, domains, secret NAMES and the cost from
///     what the project already uses, and lists missing practices (backups, logging, CI).</item>
///   <item><b>Write</b>: a runner run, devops / <c>implement-infrastructure</c>, commits the
///     infrastructure code and the <c>hosting</c> record in <c>.tamma/config.json</c> on a
///     <c>tamma/hosting-…</c> branch.</item>
///   <item><b>Approve</b>: a pull request with the host, cost, environments and the secret
///     names to add; CI once. A person merging it approves the plan. Tamma never merges it.</item>
///   <item><b>Secrets</b>: a read-only run, devops / <c>monitor-health</c>, checks every named
///     secret exists in the project's store, by name only. Missing → an issue asking for
///     them, needs a person; nothing is deployed.</item>
///   <item><b>Apply</b>: <c>deployment-pipeline</c> on the merged commit. Each stage waits
///     for a person where the hosting access table says ask or human (dev, staging and prod);
///     prod is never automatic.</item>
///   <item><b>Verify</b>: a read-only run checks DNS, TLS and the health URL of each deployed
///     environment. A failure → an issue for a person (DNS is theirs).</item>
///   <item><b>Findings</b>: each missing practice the plan named becomes an issue
///     (<c>tamma:observability</c> for logging, <c>tamma:hosting</c> otherwise).</item>
/// </list>
///
/// <para>Mode <c>apply</c> skips the plan and the pull request and applies the record already
/// merged: run it after a person added the missing secrets or fixed DNS. Tamma never reads a
/// secret value; plans, reports, the PR, issues and events carry names only, and events carry
/// no secret names at all.</para>
///
/// <para>Inputs: <c>repository, baseBranch, tenantId, mode (setup | apply), request,
/// issueNumber</c> (required: the deploy approvals and the issues refer to it),
/// <c>issueTitle</c>. Outputs: <c>success, status</c> (completed | needs-human |
/// rejected | refused | failed), <c>reason, detail, prNumber, findingIssue,
/// environments</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class HostingWorkflow : WorkflowBase
{
    public const string DefinitionId = "hosting";

    /// <summary>The action key the start gate asks about.</summary>
    public static readonly string HostingActionKey = "effect:" + ExternalEffect.HostingChange.ToWire();

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Hosting";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Plan hosting, write it as code and a deploy-target record, open a PR for a person to merge, check secrets by name, then deploy and verify";
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        // Named TenantId so the engine event drain stamps the events on the tenant.
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var mode = builder.WithVariable<string>("Mode", "").Persisted();
        var request = builder.WithVariable<string>("Request", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var issueTitle = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var releaseConfigJson = builder.WithVariable<string>("ReleaseConfigJson", "").Persisted();
        var sessionPrefix = builder.WithVariable<string>("SessionPrefix", "").Persisted();

        var gateOutcome = builder.WithVariable<string>("GateOutcome", "").Persisted();
        var gateEnforced = builder.WithVariable<bool>("GateEnforced", true).Persisted();
        var gateReason = builder.WithVariable<string>("GateReason", "").Persisted();

        var runOk = builder.WithVariable<bool>("RunOk", false).Persisted();
        var runError = builder.WithVariable<string>("RunError", "").Persisted();
        var runReport = builder.WithVariable<string>("RunReport", "").Persisted();
        var runCommit = builder.WithVariable<string>("RunCommit", "").Persisted();

        var planJson = builder.WithVariable<string>("PlanJson", "").Persisted();
        var prBody = builder.WithVariable<string>("PrBody", "").Persisted();
        var practiceDraft = builder.WithVariable<string>("PracticeDraft", "").Persisted();
        var hostingBranch = builder.WithVariable<string>("HostingBranch", "").Persisted();
        var stepError = builder.WithVariable<string>("StepError", "").Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var mergeSha = builder.WithVariable<string>("MergeSha", "").Persisted();
        var subResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();

        var secretsStep = builder.WithVariable<string>("SecretsStep", "").Persisted();
        var environmentsJson = builder.WithVariable<string>("EnvironmentsJson", "[]").Persisted();
        var missingCount = builder.WithVariable<int>("MissingCount", 0).Persisted();
        var deploySha = builder.WithVariable<string>("DeploySha", "").Persisted();
        var completedStages = builder.WithVariable<string>("CompletedStages", "[]").Persisted();
        var verifyStep = builder.WithVariable<string>("VerifyStep", "").Persisted();
        var failedEnvironments = builder.WithVariable<string>("FailedEnvironments", "[]").Persisted();

        var status = builder.WithVariable<string>("Status", HostingFlows.Status.Failed).Persisted();
        var reason = builder.WithVariable<string>("Reason", "").Persisted();
        var findingDraft = builder.WithVariable<string>("FindingDraft", "").Persisted();
        var findingNumbersJson = builder.WithVariable<string>("FindingNumbersJson", "[]").Persisted();

        var readInputs = new SetVariable
        {
            Id = "ReadHostingInputs", Name = "Read Inputs", Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                var b = ReleaseWorkflow.ReadString(ctx.GetInput<object?>("baseBranch"));
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                tenantId.Set(ctx, Tamma.Activities.Core.TenantRunScope.Require(ReleaseWorkflow.ReadString(ctx.GetInput<object?>("tenantId"))).ToString("D"));
                mode.Set(ctx, HostingFlows.Mode.Normalize(ReleaseWorkflow.ReadString(ctx.GetInput<object?>("mode"))) ?? "");
                request.Set(ctx, ReleaseWorkflow.ReadString(ctx.GetInput<object?>("request")));
                issueNumber.Set(ctx, ReadInt(ctx.GetInput<object?>("issueNumber")));
                var t = ReleaseWorkflow.ReadString(ctx.GetInput<object?>("issueTitle"));
                issueTitle.Set(ctx, string.IsNullOrWhiteSpace(t) ? "Hosting" : t);
                sessionPrefix.Set(ctx, $"hosting-{ctx.GetWorkflowExecutionContext().Id}");
                return (object)ReleaseWorkflow.ReadString(ctx.GetInput<object?>("repository"));
            }),
        };
        readInputs.SetDisplayText("Read Inputs");

        EmitHostingEventActivity Event(string id, string type,
            Func<ExpressionExecutionContext, Dictionary<string, object?>>? extra = null)
        {
            var e = new EmitHostingEventActivity
            {
                Id = id,
                Name = "Emit " + type,
                EventType = new Input<string>(type),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                Mode = new Input<string>(ctx => mode.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                DataJson = new Input<string?>(ctx => JsonSerializer.Serialize(extra?.Invoke(ctx) ?? new Dictionary<string, object?>())),
            };
            e.SetDisplayText("Emit " + type);
            return e;
        }

        SetVariable End(string id, string name, string value, string why, Func<ExpressionExecutionContext, string>? draft = null)
        {
            var s = new SetVariable
            {
                Id = id, Name = name, Variable = status,
                Value = new Input<object?>(ctx =>
                {
                    reason.Set(ctx, why);
                    findingDraft.Set(ctx, draft?.Invoke(ctx) ?? "");
                    return (object)value;
                }),
            };
            s.SetDisplayText(name);
            return s;
        }

        WaitForAgentRunActivity Run(string id, string name, string task, AgentAction action,
            Func<ExpressionExecutionContext, string> branch, Func<ExpressionExecutionContext, string> plan, string suffix)
        {
            var r = new WaitForAgentRunActivity
            {
                Id = id, Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                BranchName = new Input<string>(ctx => branch(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx)),
                Task = new Input<string>(task),
                Role = new Input<string?>(AgentRole.Devops.ToWire()),
                Action = new Input<string?>(action.ToWire()),
                PlanJson = new Input<string>(ctx => plan(ctx)),
                SessionId = new Input<string>(ctx => $"{sessionPrefix.Get(ctx)}-{suffix}"),
                AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
                TimeoutMinutes = new Input<int>(30),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Success = new Output<bool>(runOk),
                ErrorMessage = new Output<string?>(runError),
                ReportJson = new Output<string?>(runReport),
                CommitSha = new Output<string>(runCommit),
            };
            r.SetDisplayText(name);
            return r;
        }

        // The deploy approvals are answered by issue number and commit, so a run needs an issue.
        var modeOk = new FlowDecision(ctx =>
            !string.IsNullOrEmpty(mode.Get(ctx)) && issueNumber.Get(ctx) > 0 && !string.IsNullOrWhiteSpace(repository.Get(ctx)))
        { Id = "HostingInputsOk", Name = "Inputs Usable?" };
        modeOk.SetDisplayText("Inputs Usable?");
        var setBadMode = End("SetHostingBadInput", "Bad Input", HostingFlows.Status.Failed, Reason.BadInput);

        var readConfig = new ReadRepoConventionsActivity
        {
            Id = "ReadHostingRepoConfig", Name = "Read Repo Config",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Conventions = new Output<string>(conventions),
            ReleaseConfigJson = new Output<string>(releaseConfigJson),
        };
        readConfig.SetDisplayText("Read Repo Config");

        // ── Gate: the key can only refuse; a person approves the change later either way ──
        var gate = new CheckActionGateActivity
        {
            Id = "CheckHostingGate", Name = "Check Hosting Gate",
            ActionKey = new Input<string>(HostingActionKey),
            Role = new Input<string?>(AgentRole.Devops.ToWire()),
            Operation = new Input<string?>(ctx => $"hosting:{mode.Get(ctx)}"),
            Target = new Input<string?>(ctx => repository.Get(ctx)),
            CorrelationId = new Input<string?>(ctx => ctx.GetWorkflowExecutionContext().Id),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Output<string?>(gateOutcome),
            Enforced = new Output<bool>(gateEnforced),
            Reason = new Output<string?>(gateReason),
        };
        gate.SetDisplayText("Check Hosting Gate");
        var setRefused = End("SetHostingRefused", "Hosting Changes Refused", HostingFlows.Status.Refused, Reason.Refused);
        var emitRefused = Event("EmitHostingRefused", HostingEvents.Refused, ctx => new() { ["gateOutcome"] = gateOutcome.Get(ctx) });

        // The shared gate takes its Automated edge when governance cannot be read; here that
        // fails closed, since an unreadable gate is not a grant.
        var gateRead = new FlowDecision(ctx => gateOutcome.Get(ctx) != CheckActionGateActivity.OutcomeUnavailable)
        { Id = "HostingGateRead", Name = "Gate Readable?" };
        gateRead.SetDisplayText("Gate Readable?");
        var setGateUnavailable = End("SetHostingGateUnavailable", "Gate Unavailable", HostingFlows.Status.Failed, Reason.GateUnavailable);

        var isSetup = new FlowDecision(ctx => mode.Get(ctx) == HostingFlows.Mode.Setup) { Id = "HostingIsSetup", Name = "Setup?" };
        isSetup.SetDisplayText("Setup?");

        // ── Plan (read-only) ──
        var planRun = Run("PlanHosting", "Plan Hosting (devops/plan-deployment, read-only)", HostingFlows.ReadTask,
            AgentAction.PlanDeployment, ctx => baseBranch.Get(ctx), ctx => HostingFlows.PlanRunJson(request.Get(ctx)), "plan");
        var readPlan = new SetVariable
        {
            Id = "ReadHostingPlan", Name = "Check Plan", Variable = planJson,
            Value = new Input<object?>(ctx =>
            {
                var plan = runOk.Get(ctx) ? HostingFlows.ParsePlan(runReport.Get(ctx)) : null;
                runReport.Set(ctx, "");
                if (plan is null) return (object)"";
                prBody.Set(ctx, HostingFlows.PullRequestBody(plan, request.Get(ctx)));
                practiceDraft.Set(ctx, plan.Missing.Count > 0 ? HostingFlows.PracticeFindingsJson(plan.Missing) : "");
                environmentsJson.Set(ctx, JsonSerializer.Serialize(plan.Environments.Select(e => e.Name)));
                return (object)plan.ToJson();
            }),
        };
        readPlan.SetDisplayText("Check Plan");
        var planOk = new FlowDecision(ctx => !string.IsNullOrEmpty(planJson.Get(ctx))) { Id = "HostingPlanOk", Name = "Plan Usable?" };
        planOk.SetDisplayText("Plan Usable?");
        var setPlanFailed = End("SetHostingPlanFailed", "Plan Failed", HostingFlows.Status.Failed, Reason.PlanFailed);
        var emitPlanFailed = Event("EmitHostingPlanFailed", HostingEvents.PlanFailed);

        // ── Write: infrastructure code + the hosting record on a tamma/ branch ──
        var createBranch = new ReleaseGitStepActivity
        {
            Id = "CreateHostingBranch", Name = "Create Hosting Branch",
            Operation = new Input<string>(ReleaseGitStepActivity.CreateBranch),
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string?>(ctx => BranchName(ctx.GetWorkflowExecutionContext().Id)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            CreatedBranch = new Output<string?>(hostingBranch),
            Error = new Output<string?>(stepError),
        };
        createBranch.SetDisplayText("Create Hosting Branch");
        var setBranchFailed = End("SetHostingBranchFailed", "No Branch", HostingFlows.Status.Failed, Reason.NoBranch);

        var writeRun = Run("WriteHosting", "Write Infrastructure And Record (devops/implement-infrastructure)", HostingFlows.WriteTask,
            AgentAction.ImplementInfrastructure, ctx => hostingBranch.Get(ctx),
            ctx => HostingFlows.WriteRunJson(HostingFlows.ParsePlan(planJson.Get(ctx))!, request.Get(ctx)), "write");
        // A run that pushed nothing wrote nothing: there is no record to merge.
        var writeLanded = new FlowDecision(ctx =>
        {
            var landed = runOk.Get(ctx) && !string.IsNullOrWhiteSpace(runCommit.Get(ctx));
            runReport.Set(ctx, "");
            return landed;
        }) { Id = "HostingWriteLanded", Name = "Committed?" };
        writeLanded.SetDisplayText("Committed?");
        var setWriteFailed = End("SetHostingWriteFailed", "Write Failed", HostingFlows.Status.Failed, Reason.WriteFailed);

        // ── Approve: a person merges the hosting pull request ──
        var openPr = new ReleaseGitStepActivity
        {
            Id = "OpenHostingPr", Name = "Open Hosting Pull Request",
            Operation = new Input<string>(ReleaseGitStepActivity.OpenPullRequest),
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string?>(ctx => hostingBranch.Get(ctx)),
            BaseBranch = new Input<string?>(ctx => baseBranch.Get(ctx)),
            Title = new Input<string?>(ctx => string.IsNullOrWhiteSpace(request.Get(ctx)) ? "Hosting setup" : "Hosting change"),
            Body = new Input<string?>(ctx => prBody.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            OpenedPrNumber = new Output<int>(prNumber),
            PrUrl = new Output<string?>(prUrl),
            Error = new Output<string?>(stepError),
        };
        openPr.SetDisplayText("Open Hosting Pull Request");
        var setPrFailed = End("SetHostingPrFailed", "PR Failed", HostingFlows.Status.Failed, Reason.PrFailed);
        var emitProposed = Event("EmitHostingProposed", HostingEvents.PlanProposed, ctx => new()
        {
            ["prNumber"] = prNumber.Get(ctx),
            ["environments"] = Names(environmentsJson.Get(ctx)),
        });

        var ciGate = new DispatchWorkflow
        {
            Id = "HostingCiGate", Name = "CI Gate (no debug retry)",
            WorkflowDefinitionId = new("ci-with-debug-retry"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["branchName"] = hostingBranch.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["maxRetries"] = 0,
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        ciGate.SetDisplayText("CI Gate (no debug retry)");
        // A platform that cannot run CI is not a failure: the human merge still applies.
        var ciOk = new FlowDecision(ctx => ReleaseWorkflow.GateFlag(subResult.Get(ctx), "passed") || ReleaseWorkflow.GateFlag(subResult.Get(ctx), "ciUnsupported"))
        { Id = "HostingCiOk", Name = "CI Passed?" };
        ciOk.SetDisplayText("CI Passed?");
        var setCiFailed = End("SetHostingCiFailed", "CI Failed", HostingFlows.Status.NeedsHuman, Reason.CiFailed);

        var waitMerged = new WaitForPRMergedActivity
        {
            Id = "WaitHostingPrMerged", Name = "Wait For A Person To Merge",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PRNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            MergeSha = new Output<string?>(mergeSha),
        };
        waitMerged.SetDisplayText("Wait For A Person To Merge");
        var emitAccepted = Event("EmitHostingAccepted", HostingEvents.PlanAccepted, ctx => new()
        {
            ["prNumber"] = prNumber.Get(ctx),
            ["mergeSha"] = mergeSha.Get(ctx),
        });
        var setNotMerged = End("SetHostingNotMerged", "Not Merged", HostingFlows.Status.Rejected, Reason.NotMerged);
        var emitRejected = Event("EmitHostingRejected", HostingEvents.PlanRejected, ctx => new() { ["prNumber"] = prNumber.Get(ctx) });

        // ── Secrets: by name only, on the merged record ──
        var secretsRun = Run("CheckHostingSecrets", "Check Secrets By Name (devops/monitor-health, read-only)", HostingFlows.ReadTask,
            AgentAction.MonitorHealth, ctx => baseBranch.Get(ctx), _ => HostingFlows.SecretsCheckJson(), "secrets");
        var readSecrets = new SetVariable
        {
            Id = "ReadHostingSecrets", Name = "Read Secret Check", Variable = secretsStep,
            Value = new Input<object?>(ctx =>
            {
                var check = runOk.Get(ctx) ? HostingFlows.ParseSecretsCheck(runReport.Get(ctx)) : null;
                runReport.Set(ctx, "");
                if (check is null) return (object)SecretsStep.Failed;
                environmentsJson.Set(ctx, JsonSerializer.Serialize(check.Environments.Select(e => e.Environment)));
                missingCount.Set(ctx, check.MissingCount);
                // Deploy exactly the commit whose record was checked: the runner's own checkout
                // (not a field the agent wrote), so a later merge cannot slip in unchecked.
                var sha = HostingFlows.IsCommitSha(runCommit.Get(ctx)) ? runCommit.Get(ctx)!.ToLowerInvariant() : "";
                deploySha.Set(ctx, sha);
                if (check.MissingCount > 0)
                {
                    findingDraft.Set(ctx, HostingFlows.MissingSecretsIssueJson(check));
                    return (object)SecretsStep.Missing;
                }
                return (object)(string.IsNullOrWhiteSpace(sha) ? SecretsStep.Failed : SecretsStep.Ok);
            }),
        };
        readSecrets.SetDisplayText("Read Secret Check");
        var secretsSwitch = new FlowSwitch
        {
            Id = "HostingSecretsSwitch", Name = "Secrets Present?",
            Cases =
            {
                new FlowSwitchCase(SecretsStep.Ok, ctx => secretsStep.Get(ctx) == SecretsStep.Ok),
                new FlowSwitchCase(SecretsStep.Missing, ctx => secretsStep.Get(ctx) == SecretsStep.Missing),
                new FlowSwitchCase(SecretsStep.Failed, _ => true),
            },
        };
        secretsSwitch.SetDisplayText("Secrets Present?");
        var emitSecretsChecked = Event("EmitHostingSecretsChecked", HostingEvents.SecretChecked, ctx => new()
        {
            ["environments"] = Names(environmentsJson.Get(ctx)),
            ["missing"] = 0,
        });
        // The issue draft was set by ReadHostingSecrets; keep it.
        var setSecretsMissing = new SetVariable
        {
            Id = "SetHostingSecretsMissing", Name = "Secrets Missing", Variable = status,
            Value = new Input<object?>(ctx =>
            {
                reason.Set(ctx, Reason.SecretsMissing);
                return (object)HostingFlows.Status.NeedsHuman;
            }),
        };
        setSecretsMissing.SetDisplayText("Secrets Missing");
        var emitSecretsMissing = Event("EmitHostingSecretsMissing", HostingEvents.SecretMissing, ctx => new()
        {
            ["environments"] = Names(environmentsJson.Get(ctx)),
            ["missing"] = missingCount.Get(ctx),
        });
        var setSecretsFailed = End("SetHostingSecretsFailed", "Secret Check Failed", HostingFlows.Status.Failed, Reason.SecretsCheckFailed);

        // ── Apply: the deployment pipeline, a person at every stage the access table names ──
        var covers = new FlowDecision(ctx => HostingFlows.PipelineCovers(Names(environmentsJson.Get(ctx))))
        { Id = "HostingPipelineCovers", Name = "Pipeline Can Deploy These Environments?" };
        covers.SetDisplayText("Pipeline Can Deploy These Environments?");
        var setNotCovered = End("SetHostingNotCovered", "Pipeline Cannot Deploy", HostingFlows.Status.NeedsHuman, Reason.PipelineCannotDeploy);

        var deploy = new DispatchWorkflow
        {
            Id = "HostingDeploy", Name = "First Deploy (deployment-pipeline)",
            WorkflowDefinitionId = new("deployment-pipeline"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["mergeSha"] = deploySha.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["branchName"] = baseBranch.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
                ["requireDevApproval"] = HostingAccess.NeedsPerson(DebugEnvironment.Dev),
                ["requireStagingApproval"] = HostingAccess.NeedsPerson(DebugEnvironment.Staging),
                ["requireProdApproval"] = HostingAccess.NeedsPerson(DebugEnvironment.Prod),
                ["skipRelease"] = true,
            }),
            WaitForCompletion = new(true),
            Result = new(subResult),
        };
        deploy.SetDisplayText("First Deploy (deployment-pipeline)");
        var deployOk = new FlowDecision(ctx =>
        {
            completedStages.Set(ctx, ReleaseWorkflow.GateString(subResult.Get(ctx), "completedStages"));
            return ReleaseWorkflow.GateString(subResult.Get(ctx), "deploymentStatus") == "success";
        }) { Id = "HostingDeployOk", Name = "Deployed?" };
        deployOk.SetDisplayText("Deployed?");
        var emitProvisioned = Event("EmitHostingProvisioned", HostingEvents.EnvProvisioned, ctx => new()
        {
            ["environments"] = Names(completedStages.Get(ctx)),
            ["mergeSha"] = deploySha.Get(ctx),
        });
        var setDeployFailed = End("SetHostingDeployFailed", "Deploy Failed", HostingFlows.Status.NeedsHuman, Reason.DeployFailed);
        var emitEnvFailed = Event("EmitHostingEnvFailed", HostingEvents.EnvFailed, ctx => new()
        {
            ["deploymentStatus"] = ReleaseWorkflow.GateString(subResult.Get(ctx), "deploymentStatus"),
            ["completedStages"] = Names(completedStages.Get(ctx)),
        });

        // ── Verify: DNS, TLS and health of each deployed environment ──
        var verifyRun = Run("VerifyHosting", "Verify DNS, TLS And Health (devops/monitor-health, read-only)", HostingFlows.ReadTask,
            AgentAction.MonitorHealth, ctx => baseBranch.Get(ctx), _ => HostingFlows.VerifyJson(HostingFlows.PipelineEnvironments), "verify");
        var readVerify = new SetVariable
        {
            Id = "ReadHostingVerify", Name = "Read Verify", Variable = verifyStep,
            Value = new Input<object?>(ctx =>
            {
                var checks = runOk.Get(ctx) ? HostingFlows.ParseVerify(runReport.Get(ctx), HostingFlows.PipelineEnvironments) : null;
                runReport.Set(ctx, "");
                if (checks is null) return (object)VerifyStep.Failed;
                var failed = checks.Where(c => !c.Ok).ToList();
                failedEnvironments.Set(ctx, JsonSerializer.Serialize(failed.Select(c => c.Environment)));
                if (failed.Count == 0) return (object)VerifyStep.Ok;
                findingDraft.Set(ctx, HostingFlows.DomainIssueJson(failed));
                return (object)VerifyStep.Domain;
            }),
        };
        readVerify.SetDisplayText("Read Verify");
        var verifySwitch = new FlowSwitch
        {
            Id = "HostingVerifySwitch", Name = "Reachable?",
            Cases =
            {
                new FlowSwitchCase(VerifyStep.Ok, ctx => verifyStep.Get(ctx) == VerifyStep.Ok),
                new FlowSwitchCase(VerifyStep.Domain, ctx => verifyStep.Get(ctx) == VerifyStep.Domain),
                new FlowSwitchCase(VerifyStep.Failed, _ => true),
            },
        };
        verifySwitch.SetDisplayText("Reachable?");
        var setCompleted = End("SetHostingCompleted", "Completed", HostingFlows.Status.Completed, Reason.Completed);
        var setDomainFailed = new SetVariable
        {
            Id = "SetHostingDomainFailed", Name = "Domain Check Failed", Variable = status,
            Value = new Input<object?>(ctx =>
            {
                reason.Set(ctx, Reason.DomainFailed);
                return (object)HostingFlows.Status.NeedsHuman;
            }),
        };
        setDomainFailed.SetDisplayText("Domain Check Failed");
        var emitDomainFailed = Event("EmitHostingDomainFailed", HostingEvents.DomainFailed, ctx => new() { ["environments"] = Names(failedEnvironments.Get(ctx)) });
        var setVerifyFailed = End("SetHostingVerifyFailed", "Verify Failed", HostingFlows.Status.NeedsHuman, Reason.VerifyFailed);

        // ── Findings: this run's issue plus the missing practices once the plan merged ──
        var collectFindings = new SetVariable
        {
            Id = "CollectHostingFindings", Name = "Collect Findings", Variable = findingDraft,
            Value = new Input<object?>(ctx => (object)HostingFlows.MergeDrafts(
                findingDraft.Get(ctx),
                string.IsNullOrWhiteSpace(mergeSha.Get(ctx)) ? null : practiceDraft.Get(ctx))),
        };
        collectFindings.SetDisplayText("Collect Findings");
        var needsFinding = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(findingDraft.Get(ctx))) { Id = "HostingNeedsFinding", Name = "File Issues?" };
        needsFinding.SetDisplayText("File Issues?");
        var fileFinding = new CreateIssuesActivity
        {
            Id = "FileHostingIssues", Name = "File Issues",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            IssuesJson = new Input<string>(ctx => findingDraft.Get(ctx) ?? "[]"),
            IssueNumbersJson = new Output<string>(findingNumbersJson),
        };
        fileFinding.SetDisplayText("File Issues");
        var emitFindingFiled = Event("EmitHostingFindingFiled", HostingEvents.FindingFiled, ctx => new()
        {
            ["reason"] = reason.Get(ctx),
            ["findingIssue"] = CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx)),
        });
        var emitFindingFailed = Event("EmitHostingFindingFailed", HostingEvents.FindingFailed, ctx => new() { ["reason"] = reason.Get(ctx) });

        // ── The one terminal event ──
        var succeeded = new FlowDecision(ctx => status.Get(ctx) == HostingFlows.Status.Completed) { Id = "HostingSucceeded", Name = "Completed?" };
        succeeded.SetDisplayText("Completed?");
        var emitCompleted = Event("EmitHostingCompleted", "", ctx => new()
        {
            ["environments"] = Names(completedStages.Get(ctx)),
            ["prNumber"] = prNumber.Get(ctx),
            ["findingIssue"] = CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx)),
        });
        // Setup with no request is a first setup; anything else changed an existing setup.
        emitCompleted.EventType = new Input<string>(ctx =>
            mode.Get(ctx) == HostingFlows.Mode.Setup && string.IsNullOrWhiteSpace(request.Get(ctx))
                ? HostingEvents.SetupCompleted
                : HostingEvents.ConfigChanged);
        var emitStopped = Event("EmitHostingStopped", HostingEvents.Stopped, ctx => new()
        {
            ["status"] = status.Get(ctx),
            ["reason"] = reason.Get(ctx),
            ["prNumber"] = prNumber.Get(ctx),
            ["findingIssue"] = CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx)),
        });

        var outputs = new Sequence
        {
            Id = "SetHostingOutputs", Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetHostingSuccess", OutputName = new("success"), OutputValue = new(ctx => (object)(status.Get(ctx) == HostingFlows.Status.Completed)) }, "Set Success"),
                WithLabel(new SetOutput { Id = "SetHostingStatus", OutputName = new("status"), OutputValue = new(ctx => (object)status.Get(ctx)) }, "Set Status"),
                WithLabel(new SetOutput { Id = "SetHostingReason", OutputName = new("reason"), OutputValue = new(ctx => (object)(reason.Get(ctx) ?? "")) }, "Set Reason"),
                WithLabel(new SetOutput { Id = "SetHostingDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)DetailFor(reason.Get(ctx) ?? "")) }, "Set Detail"),
                WithLabel(new SetOutput { Id = "SetHostingPr", OutputName = new("prNumber"), OutputValue = new(ctx => (object)prNumber.Get(ctx)) }, "Set PR Number"),
                WithLabel(new SetOutput { Id = "SetHostingFinding", OutputName = new("findingIssue"), OutputValue = new(ctx => (object)CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx))) }, "Set Finding Issue"),
                WithLabel(new SetOutput { Id = "SetHostingEnvironments", OutputName = new("environments"), OutputValue = new(ctx => (object)(environmentsJson.Get(ctx) ?? "[]")) }, "Set Environments"),
            },
        };
        outputs.SetDisplayText("Set Outputs");
        var finish = new Finish { Id = "FinishHosting", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "HostingFlowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, modeOk, setBadMode, readConfig, gate, gateRead, setGateUnavailable, setRefused, emitRefused, isSetup,
                planRun, readPlan, planOk, setPlanFailed, emitPlanFailed,
                createBranch, setBranchFailed, writeRun, writeLanded, setWriteFailed,
                openPr, setPrFailed, emitProposed, ciGate, ciOk, setCiFailed,
                waitMerged, emitAccepted, setNotMerged, emitRejected,
                secretsRun, readSecrets, secretsSwitch, emitSecretsChecked, setSecretsMissing, emitSecretsMissing, setSecretsFailed,
                covers, setNotCovered, deploy, deployOk, emitProvisioned, setDeployFailed, emitEnvFailed,
                verifyRun, readVerify, verifySwitch, setCompleted, setDomainFailed, emitDomainFailed, setVerifyFailed,
                collectFindings, needsFinding, fileFinding, emitFindingFiled, emitFindingFailed,
                succeeded, emitCompleted, emitStopped, outputs, finish,
            },
            Connections =
            {
                Connect(readInputs, modeOk),
                ConnectOutcome(modeOk, "False", setBadMode),
                ConnectOutcome(modeOk, "True", readConfig),
                Connect(readConfig, gate),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeAutomated, gateRead),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeRequiresHuman, gateRead),
                ConnectOutcome(gateRead, "True", isSetup),
                ConnectOutcome(gateRead, "False", setGateUnavailable),
                Connect(setGateUnavailable, collectFindings),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeDenied, setRefused),
                Connect(setRefused, emitRefused),
                Connect(emitRefused, collectFindings),
                ConnectOutcome(isSetup, "True", planRun),
                ConnectOutcome(isSetup, "False", secretsRun),

                // Plan.
                ConnectOutcome(planRun, WaitForAgentRunActivity.OutcomeReceived, readPlan),
                ConnectOutcome(planRun, WaitForAgentRunActivity.OutcomeTimeout, setPlanFailed),
                ConnectOutcome(planRun, WaitForAgentRunActivity.OutcomeFailed, setPlanFailed),
                Connect(readPlan, planOk),
                ConnectOutcome(planOk, "False", setPlanFailed),
                ConnectOutcome(planOk, "True", createBranch),
                Connect(setPlanFailed, emitPlanFailed),
                Connect(emitPlanFailed, collectFindings),

                // Write.
                ConnectOutcome(createBranch, "Error", setBranchFailed),
                ConnectOutcome(createBranch, "Done", writeRun),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeReceived, writeLanded),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeTimeout, setWriteFailed),
                ConnectOutcome(writeRun, WaitForAgentRunActivity.OutcomeFailed, setWriteFailed),
                ConnectOutcome(writeLanded, "False", setWriteFailed),
                ConnectOutcome(writeLanded, "True", openPr),

                // Approve.
                ConnectOutcome(openPr, "Error", setPrFailed),
                ConnectOutcome(openPr, "Done", emitProposed),
                Connect(emitProposed, ciGate),
                Connect(ciGate, ciOk),
                ConnectOutcome(ciOk, "False", setCiFailed),
                ConnectOutcome(ciOk, "True", waitMerged),
                ConnectOutcome(waitMerged, "Merged", emitAccepted),
                ConnectOutcome(waitMerged, "TimedOut", setNotMerged),
                Connect(setNotMerged, emitRejected),
                Connect(emitRejected, collectFindings),
                Connect(emitAccepted, secretsRun),

                // Secrets.
                ConnectOutcome(secretsRun, WaitForAgentRunActivity.OutcomeReceived, readSecrets),
                ConnectOutcome(secretsRun, WaitForAgentRunActivity.OutcomeTimeout, setSecretsFailed),
                ConnectOutcome(secretsRun, WaitForAgentRunActivity.OutcomeFailed, setSecretsFailed),
                Connect(readSecrets, secretsSwitch),
                ConnectOutcome(secretsSwitch, SecretsStep.Ok, emitSecretsChecked),
                ConnectOutcome(secretsSwitch, SecretsStep.Missing, setSecretsMissing),
                ConnectOutcome(secretsSwitch, SecretsStep.Failed, setSecretsFailed),
                Connect(setSecretsMissing, emitSecretsMissing),
                Connect(emitSecretsMissing, collectFindings),
                Connect(emitSecretsChecked, covers),

                // Apply.
                ConnectOutcome(covers, "False", setNotCovered),
                ConnectOutcome(covers, "True", deploy),
                Connect(deploy, deployOk),
                ConnectOutcome(deployOk, "True", emitProvisioned),
                ConnectOutcome(deployOk, "False", setDeployFailed),
                Connect(setDeployFailed, emitEnvFailed),
                Connect(emitEnvFailed, collectFindings),
                Connect(emitProvisioned, verifyRun),

                // Verify.
                ConnectOutcome(verifyRun, WaitForAgentRunActivity.OutcomeReceived, readVerify),
                ConnectOutcome(verifyRun, WaitForAgentRunActivity.OutcomeTimeout, setVerifyFailed),
                ConnectOutcome(verifyRun, WaitForAgentRunActivity.OutcomeFailed, setVerifyFailed),
                Connect(readVerify, verifySwitch),
                ConnectOutcome(verifySwitch, VerifyStep.Ok, setCompleted),
                ConnectOutcome(verifySwitch, VerifyStep.Domain, setDomainFailed),
                ConnectOutcome(verifySwitch, VerifyStep.Failed, setVerifyFailed),
                Connect(setDomainFailed, emitDomainFailed),
                Connect(emitDomainFailed, collectFindings),

                // Plain terminals.
                Connect(setBadMode, collectFindings),
                Connect(setBranchFailed, collectFindings),
                Connect(setWriteFailed, collectFindings),
                Connect(setPrFailed, collectFindings),
                Connect(setCiFailed, collectFindings),
                Connect(setSecretsFailed, collectFindings),
                Connect(setNotCovered, collectFindings),
                Connect(setVerifyFailed, collectFindings),
                Connect(setCompleted, collectFindings),

                Connect(collectFindings, needsFinding),
                ConnectOutcome(needsFinding, "True", fileFinding),
                ConnectOutcome(needsFinding, "False", succeeded),
                ConnectOutcome(fileFinding, "Success", emitFindingFiled),
                ConnectOutcome(fileFinding, "Failure", emitFindingFailed),
                Connect(emitFindingFiled, succeeded),
                Connect(emitFindingFailed, succeeded),
                ConnectOutcome(succeeded, "True", emitCompleted),
                ConnectOutcome(succeeded, "False", emitStopped),
                Connect(emitCompleted, outputs),
                Connect(emitStopped, outputs),
                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, gateRead, setPlanFailed, setWriteFailed, secretsRun, setSecretsFailed,
            setVerifyFailed, collectFindings, succeeded, outputs);
        builder.Root = flowchart;
    }

    /// <summary>The hosting branch for a run: <c>tamma/hosting-</c> plus the start of the run id.</summary>
    public static string BranchName(string? workflowInstanceId)
    {
        var id = new string((workflowInstanceId ?? "").Where(char.IsLetterOrDigit).ToArray()).ToLowerInvariant();
        return "tamma/hosting-" + (id.Length > 12 ? id[..12] : id.Length == 0 ? "run" : id);
    }

    /// <summary>The plain-English detail of a reason code. Never holds agent text or secret names.</summary>
    public static string DetailFor(string reason) => reason switch
    {
        Reason.BadInput => "a run needs a repository, an issue number and a mode of setup or apply",
        Reason.Refused => "hosting changes are turned off for this tenant (effect:hosting.change is denied)",
        Reason.GateUnavailable => "the hosting gate could not be read; nothing was changed. Run hosting again",
        Reason.PlanFailed => "the planning run did not finish or gave no usable plan",
        Reason.NoBranch => "the hosting branch could not be created",
        Reason.WriteFailed => "the run that writes the infrastructure code and the record did not commit",
        Reason.PrFailed => "the hosting pull request could not be opened",
        Reason.CiFailed => "CI failed on the hosting pull request",
        Reason.NotMerged => "nobody merged the hosting pull request; nothing was applied",
        Reason.SecretsMissing => "some named secrets are missing; an issue lists them. Add them, then run hosting with mode apply",
        Reason.SecretsCheckFailed => "the secret check did not finish, found no hosting record, or gave no usable report",
        Reason.PipelineCannotDeploy => "the deployment pipeline deploys dev, staging and prod, and the record does not name all three",
        Reason.DeployFailed => "the first deploy did not finish; see the deployment pipeline's events",
        Reason.DomainFailed => "DNS, TLS or the health check failed after the deploy; an issue lists what to fix",
        Reason.VerifyFailed => "the check after the deploy did not finish or gave no usable report",
        Reason.Completed => "hosting is set up and the first deploy passed its checks",
        _ => reason,
    };

    /// <summary>The reason codes recorded on the terminal event.</summary>
    public static class Reason
    {
        public const string BadInput = "bad-input";
        public const string Refused = "gate-denied";
        public const string GateUnavailable = "gate-unavailable";
        public const string PlanFailed = "plan-failed";
        public const string NoBranch = "no-branch";
        public const string WriteFailed = "write-failed";
        public const string PrFailed = "pr-failed";
        public const string CiFailed = "ci-failed";
        public const string NotMerged = "not-merged";
        public const string SecretsMissing = "secrets-missing";
        public const string SecretsCheckFailed = "secrets-check-failed";
        public const string PipelineCannotDeploy = "pipeline-cannot-deploy";
        public const string DeployFailed = "deploy-failed";
        public const string DomainFailed = "domain-failed";
        public const string VerifyFailed = "verify-failed";
        public const string Completed = "completed";
    }

    private static class SecretsStep
    {
        public const string Ok = "Ok";
        public const string Missing = "Missing";
        public const string Failed = "Failed";
    }

    private static class VerifyStep
    {
        public const string Ok = "Ok";
        public const string Domain = "Domain";
        public const string Failed = "Failed";
    }

    /// <summary>A JSON array of environment names; empty when unreadable.</summary>
    internal static IReadOnlyList<string> Names(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            return JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static int ReadInt(object? raw) => raw switch
    {
        int i => i,
        long l => (int)l,
        JsonElement { ValueKind: JsonValueKind.Number } e when e.TryGetInt32(out var n) => n,
        _ => int.TryParse(raw?.ToString(), out var p) ? p : 0,
    };

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
