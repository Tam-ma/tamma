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
using Tamma.Activities.ProjectSetup;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Resume;
using Tamma.Core.ProjectSetup;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Gets an existing repository ready for Tamma (definition <c>project-setup</c>). Started by a
/// tenant owner/admin (<c>POST /api/project-setup/start</c>); one run per repository; re-run it
/// to repair a setup. v1 attaches existing repositories only.
///
/// <list type="number">
///   <item><b>Scan</b> the repository: default branch, root file names (a suggested convention
///     template), the existing <c>.tamma/config.json</c> choices and the runner state.</item>
///   <item><b>Pick conventions</b> (a person): the flow emits
///     <c>PROJECT.CONVENTIONS.REQUESTED</c> with a request id and the suggestion, then waits. The
///     dashboard form answers through <c>POST /api/project-setup/conventions</c> with the
///     template key, the edited text and the environments (default local, prod), or cancels.
///     No answer: the setup stays pending and nothing is written.</item>
///   <item><b>Bootstrap pull request</b> from <c>tamma/project-setup</c>: <c>.tamma/config.json</c>
///     (conventions, template, environments) and the agent runner set (gated on
///     <c>effect:git.project-setup.bootstrap</c>). Nothing to change: no pull request.</item>
///   <item><b>Merge</b> (a person) on the platform. Tamma never merges it. No merge within the
///     merge SLA ends the run needs-human; run setup again to pick it back up.</item>
///   <item><b>CI and hygiene check</b>: a read-only agent run (<c>devops / check-project-setup</c>,
///     task <c>investigate</c>) on the default branch. The agent judges with the project's own
///     tools. Missing CI or a weak <c>.gitignore</c> files an issue (<c>tamma:setup</c>); Tamma
///     does not add them here.</item>
///   <item><b>Ready</b>. The GitHub App already delivers the repository's webhooks, so there is
///     nothing to register.</item>
/// </list>
/// <para>Inputs: <c>repository, tenantId</c>. Outputs: <c>outcome</c>
/// (<see cref="ProjectSetupOutcome"/>), <c>detail</c>, <c>prNumber</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity), typeof(WaitForProjectConventionsActivity) })]
public class ProjectSetupWorkflow : WorkflowBase
{
    public const string DefinitionId = "project-setup";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Project Setup";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Get a repository ready for Tamma: pick conventions, open one bootstrap PR (config + runner), wait for a human merge, check CI and .gitignore";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        // Named TenantId so the engine event drain stamps the events on the tenant.
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var requestId = builder.WithVariable<string>("RequestId", "").Persisted();

        var defaultBranch = builder.WithVariable<string>("DefaultBranch", "").Persisted();
        var suggested = builder.WithVariable<string>("SuggestedTemplate", "").Persisted();
        var currentTemplate = builder.WithVariable<string>("CurrentTemplate", "").Persisted();
        var currentEnvironments = builder.WithVariable<string>("CurrentEnvironmentsJson", "[]").Persisted();
        var runnerState = builder.WithVariable<string>("RunnerState", "").Persisted();
        var stepError = builder.WithVariable<string>("StepError", "").Persisted();

        var templateKey = builder.WithVariable<string>("TemplateKey", "").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var environments = builder.WithVariable<string>("EnvironmentsJson", "[]").Persisted();
        var approver = builder.WithVariable<string>("Approver", "").Persisted();

        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrl = builder.WithVariable<string>("PrUrl", "").Persisted();
        var fileCount = builder.WithVariable<int>("FileCount", 0).Persisted();
        var keptCount = builder.WithVariable<int>("KeptCount", 0).Persisted();
        var mergeSha = builder.WithVariable<string>("MergeSha", "").Persisted();

        var checkOk = builder.WithVariable<bool>("CheckOk", false).Persisted();
        var checkReport = builder.WithVariable<string>("CheckReport", "").Persisted();
        var agentError = builder.WithVariable<string>("AgentError", "").Persisted();
        var issuesResult = builder.WithVariable<IDictionary<string, object>>("IssuesResult", null!).Persisted();

        var outcome = builder.WithVariable<string>("Outcome", ProjectSetupOutcome.Failed).Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();

        ProjectCiCheckReport? Check(ExpressionExecutionContext ctx) => ProjectSetupWork.ParseCheck(checkReport.Get(ctx));
        IReadOnlyList<string> Envs(ExpressionExecutionContext ctx) => OpenBootstrapPrActivity.ParseEnvironments(environments.Get(ctx));

        var init = new SetVariable
        {
            Id = "InitProjectSetup",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                tenantId.Set(ctx, (ctx.GetInput<string>("tenantId") ?? "").Trim());
                requestId.Set(ctx, DependencyUpdatesWorkflow.SessionSuffix(ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "").Trim();
            }),
        };
        init.SetDisplayText("Init Inputs");

        EmitProjectSetupEventActivity Event(string id, string type, Func<ExpressionExecutionContext, object> data)
        {
            var e = new EmitProjectSetupEventActivity
            {
                Id = id,
                Name = $"Emit {type}",
                EventType = new Input<string>(type),
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                PrNumber = new Input<int>(ctx => prNumber.Get(ctx)),
                DataJson = new Input<string?>(ctx => JsonSerializer.Serialize(data(ctx))),
            };
            e.SetDisplayText($"Emit {type}");
            return e;
        }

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

        FlowDecision Decide(string id, string name, Func<ExpressionExecutionContext, bool> predicate)
        {
            var d = new FlowDecision(predicate) { Id = id, Name = name };
            d.SetDisplayText(name);
            return d;
        }

        // ── Inputs ────────────────────────────────────────────────────────
        var inputsOk = Decide("ProjectSetupInputsOk", "Inputs Valid?",
            ctx => ProjectSetupWork.InputsValid(repository.Get(ctx), tenantId.Get(ctx)) is null);
        var setInvalid = Outcome("SetProjectSetupInvalid", "Invalid Inputs", ProjectSetupOutcome.Failed,
            ctx => ProjectSetupWork.InputsValid(repository.Get(ctx), tenantId.Get(ctx)) ?? "");
        var emitStarted = Event("EmitProjectSetupStarted", ProjectSetupEvents.Started, _ => new { });

        // ── Scan ──────────────────────────────────────────────────────────
        var scan = new ScanProjectActivity
        {
            Id = "ScanProject",
            Name = "Scan The Repository",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            DefaultBranch = new Output<string>(defaultBranch),
            SuggestedTemplate = new Output<string>(suggested),
            CurrentTemplate = new Output<string>(currentTemplate),
            CurrentEnvironmentsJson = new Output<string>(currentEnvironments),
            RunnerState = new Output<string>(runnerState),
            Error = new Output<string?>(stepError),
        };
        scan.SetDisplayText("Scan The Repository");
        var setScanFailed = Outcome("SetProjectScanFailed", "Scan Failed", ProjectSetupOutcome.Failed,
            ctx => $"could not read the repository: {stepError.Get(ctx)}");

        // ── Pick conventions (a person) ───────────────────────────────────
        var emitRequested = Event("EmitProjectConventionsRequested", ProjectSetupEvents.ConventionsRequested, ctx => new
        {
            requestId = requestId.Get(ctx),
            suggestedTemplate = suggested.Get(ctx),
            currentTemplate = currentTemplate.Get(ctx),
            currentEnvironments = currentEnvironments.Get(ctx),
            defaultEnvironments = ProjectEnvironments.Default,
            runnerState = runnerState.Get(ctx),
        });
        var wait = new WaitForProjectConventionsActivity
        {
            Id = "WaitProjectConventions",
            Name = "Wait For A Person (pick conventions)",
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            RequestId = new Input<string?>(ctx => requestId.Get(ctx)),
            TemplateKey = new Output<string?>(templateKey),
            Conventions = new Output<string?>(conventions),
            EnvironmentsJson = new Output<string?>(environments),
            Approver = new Output<string?>(approver),
        };
        wait.SetDisplayText("Wait For A Person (pick conventions)");
        var emitSelected = Event("EmitProjectConventionsSelected", ProjectSetupEvents.ConventionsSelected, ctx => new
        {
            template = templateKey.Get(ctx),
            suggested = suggested.Get(ctx),
            environments = Envs(ctx),
            conventionsChars = (conventions.Get(ctx) ?? "").Length,
            approver = approver.Get(ctx),
        });
        var setCancelled = Outcome("SetProjectSetupCancelled", "Cancelled", ProjectSetupOutcome.Cancelled,
            _ => "a person cancelled setup; nothing was written");
        var setBadAnswer = Outcome("SetProjectSetupBadAnswer", "Unusable Answer", ProjectSetupOutcome.Failed,
            _ => "the conventions answer was not a usable select or cancel; nothing was written");

        // ── Bootstrap pull request ────────────────────────────────────────
        var bootstrap = new OpenBootstrapPrActivity
        {
            Id = "OpenBootstrapPr",
            Name = "Open The Bootstrap Pull Request",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            TemplateKey = new Input<string>(ctx => templateKey.Get(ctx) ?? ""),
            Conventions = new Input<string>(ctx => conventions.Get(ctx) ?? ""),
            EnvironmentsJson = new Input<string>(ctx => environments.Get(ctx) ?? "[]"),
            PrNumber = new Output<int>(prNumber),
            PrUrl = new Output<string?>(prUrl),
            FileCount = new Output<int>(fileCount),
            KeptCount = new Output<int>(keptCount),
            Error = new Output<string?>(stepError),
        };
        bootstrap.SetDisplayText("Open The Bootstrap Pull Request");
        var emitPrOpened = Event("EmitProjectBootstrapPrOpened", ProjectSetupEvents.BootstrapPrOpened, ctx => new
        {
            changed = true,
            files = fileCount.Get(ctx),
            kept = keptCount.Get(ctx),
            prUrl = prUrl.Get(ctx),
        });
        var emitUnchanged = Event("EmitProjectBootstrapUnchanged", ProjectSetupEvents.BootstrapPrOpened, ctx => new
        {
            changed = false,
            files = 0,
            kept = keptCount.Get(ctx),
        });
        var setBootstrapFailed = Outcome("SetProjectBootstrapFailed", "Bootstrap Failed", ProjectSetupOutcome.Failed,
            ctx => $"the bootstrap pull request could not be opened: {stepError.Get(ctx)}");

        var waitMerged = new WaitForPRMergedActivity
        {
            Id = "WaitBootstrapMerged",
            Name = "Wait For A Person To Merge",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            PRNumber = new Input<int>(ctx => prNumber.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            MergeSha = new Output<string?>(mergeSha),
        };
        waitMerged.SetDisplayText("Wait For A Person To Merge");
        var setMergeTimeout = Outcome("SetProjectMergeTimedOut", "Not Merged In Time", ProjectSetupOutcome.NeedsHuman,
            ctx => $"pull request #{prNumber.Get(ctx)} was not merged in time; merge it, then run setup again");

        // ── CI and hygiene check (read-only agent run) ────────────────────
        var check = new WaitForAgentRunActivity
        {
            Id = "CheckCiAndHygiene",
            Name = "Check CI And .gitignore (read-only agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => defaultBranch.Get(ctx)),
            WorkflowRef = new Input<string?>(ctx => defaultBranch.Get(ctx)),
            IssueNumber = new Input<int>(0),
            IssueTitle = new Input<string>("Project setup check"),
            Task = new Input<string>(ProjectSetupWork.CheckTask),
            Role = new Input<string?>(AgentRole.Devops.ToWire()),
            Action = new Input<string?>(AgentAction.CheckProjectSetup.ToWire()),
            PlanJson = new Input<string>(ctx => ProjectSetupWork.CheckPlanJson(templateKey.Get(ctx) ?? "", Envs(ctx))),
            SessionId = new Input<string>(ctx => $"project-setup-check-{requestId.Get(ctx)}"),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(checkOk),
            ErrorMessage = new Output<string?>(agentError),
            ReportJson = new Output<string?>(checkReport),
        };
        check.SetDisplayText("Check CI And .gitignore (read-only agent run)");
        var checkValid = Decide("ProjectCheckValid", "Check Report Readable?", ctx => checkOk.Get(ctx) && Check(ctx) is not null);
        var setCheckFailed = Outcome("SetProjectCheckFailed", "Check Failed", ProjectSetupOutcome.NeedsHuman, ctx =>
            "config and runner are on the default branch, but the CI check did not report back"
            + (string.IsNullOrWhiteSpace(agentError.Get(ctx)) ? "" : $" ({agentError.Get(ctx)!.Trim()})")
            + "; add the ANTHROPIC_API_KEY repository secret if it is missing, then run setup again");
        var anyMissing = Decide("ProjectAnythingMissing", "CI Or .gitignore Missing?",
            ctx => Check(ctx) is { } r && ProjectSetupWork.FollowUpIssues(r, templateKey.Get(ctx) ?? "").Count > 0);
        var fileIssues = new DispatchWorkflow
        {
            Id = "ProjectFileSetupIssues",
            Name = "File Setup Issues (create-issues)",
            WorkflowDefinitionId = new("create-issues"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issuesJson"] = ProjectSetupWork.FollowUpIssuesJson(Check(ctx)!, templateKey.Get(ctx) ?? ""),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(issuesResult),
        };
        fileIssues.SetDisplayText("File Setup Issues (create-issues)");
        var issuesFiled = Decide("ProjectIssuesFiled", "Setup Issues Filed?", ctx => ReadFlag(issuesResult.Get(ctx), "success"));
        var setIssuesFailed = Outcome("SetProjectIssuesFailed", "Issues Not Filed", ProjectSetupOutcome.NeedsHuman, ctx =>
            "config and runner are on the default branch, but the setup issues for what is missing could not be filed "
            + $"({ReadInt(issuesResult.Get(ctx), "failedCount")} failed); a create-issues event has the reason");
        var emitCi = Event("EmitProjectCiConfigured", ProjectSetupEvents.CiConfigured, ctx => new
        {
            ci = Check(ctx)?.CiPresent == true ? "present" : "missing",
            ciFiles = Check(ctx)?.CiFiles.Count ?? 0,
            gitignore = Check(ctx)?.GitignoreOk == true ? "ok" : "missing",
            issuesFiled = ReadInt(issuesResult.Get(ctx), "createdCount"),
        });

        // ── Ready / end ───────────────────────────────────────────────────
        var setReady = Outcome("SetProjectReady", "Ready", ProjectSetupOutcome.Ready, ctx =>
            Check(ctx) is { } r && ProjectSetupWork.FollowUpIssues(r, templateKey.Get(ctx) ?? "").Count > 0
                ? $"ready; {ReadInt(issuesResult.Get(ctx), "createdCount")} setup issue(s) filed for what is missing"
                : "ready; CI and .gitignore are in place");
        var emitReady = Event("EmitProjectSetupReady", ProjectSetupEvents.Ready, ctx => new
        {
            template = templateKey.Get(ctx),
            environments = Envs(ctx),
            detail = detail.Get(ctx),
        });
        var emitFailed = Event("EmitProjectSetupFailed", ProjectSetupEvents.Failed, ctx => new
        {
            outcome = outcome.Get(ctx),
            detail = detail.Get(ctx),
        });

        var outputs = new Sequence
        {
            Id = "SetProjectSetupOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetProjectSetupOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Set Outcome"),
                WithLabel(new SetOutput { Id = "SetProjectSetupDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
                WithLabel(new SetOutput { Id = "SetProjectSetupPrNumber", OutputName = new("prNumber"), OutputValue = new(ctx => (object)prNumber.Get(ctx)) }, "Set PR Number"),
            },
        };
        outputs.SetDisplayText("Set Outputs");
        var finish = new Finish { Id = "FinishProjectSetup", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "ProjectSetupFlowchart",
            Start = init,
            Activities =
            {
                init, inputsOk, setInvalid, emitStarted, scan, setScanFailed,
                emitRequested, wait, emitSelected, setCancelled, setBadAnswer,
                bootstrap, emitPrOpened, emitUnchanged, setBootstrapFailed, waitMerged, setMergeTimeout,
                check, checkValid, setCheckFailed, anyMissing, fileIssues, issuesFiled, setIssuesFailed, emitCi,
                setReady, emitReady, emitFailed, outputs, finish,
            },
            Connections =
            {
                Connect(init, inputsOk),
                ConnectOutcome(inputsOk, "False", setInvalid),
                Connect(setInvalid, emitFailed),
                ConnectOutcome(inputsOk, "True", emitStarted),
                Connect(emitStarted, scan),
                ConnectOutcome(scan, "Error", setScanFailed),
                Connect(setScanFailed, emitFailed),
                ConnectOutcome(scan, "Done", emitRequested),

                Connect(emitRequested, wait),
                ConnectOutcome(wait, WaitForProjectConventionsActivity.OutcomeSelected, emitSelected),
                ConnectOutcome(wait, WaitForProjectConventionsActivity.OutcomeCancelled, setCancelled),
                ConnectOutcome(wait, WaitForProjectConventionsActivity.OutcomeInvalid, setBadAnswer),
                Connect(setCancelled, emitFailed),
                Connect(setBadAnswer, emitFailed),

                Connect(emitSelected, bootstrap),
                ConnectOutcome(bootstrap, OpenBootstrapPrActivity.OutcomeOpened, emitPrOpened),
                ConnectOutcome(bootstrap, OpenBootstrapPrActivity.OutcomeUnchanged, emitUnchanged),
                ConnectOutcome(bootstrap, OpenBootstrapPrActivity.OutcomeError, setBootstrapFailed),
                Connect(setBootstrapFailed, emitFailed),
                Connect(emitPrOpened, waitMerged),
                ConnectOutcome(waitMerged, "Merged", check),
                ConnectOutcome(waitMerged, "TimedOut", setMergeTimeout),
                Connect(setMergeTimeout, emitFailed),
                Connect(emitUnchanged, check),

                ConnectOutcome(check, WaitForAgentRunActivity.OutcomeReceived, checkValid),
                ConnectOutcome(check, WaitForAgentRunActivity.OutcomeTimeout, setCheckFailed),
                ConnectOutcome(check, WaitForAgentRunActivity.OutcomeFailed, setCheckFailed),
                ConnectOutcome(checkValid, "False", setCheckFailed),
                Connect(setCheckFailed, emitFailed),
                ConnectOutcome(checkValid, "True", anyMissing),
                ConnectOutcome(anyMissing, "True", fileIssues),
                ConnectOutcome(anyMissing, "False", emitCi),
                Connect(fileIssues, issuesFiled),
                ConnectOutcome(issuesFiled, "True", emitCi),
                ConnectOutcome(issuesFiled, "False", setIssuesFailed),
                Connect(setIssuesFailed, emitFailed),

                Connect(emitCi, setReady),
                Connect(setReady, emitReady),
                Connect(emitReady, outputs),
                Connect(emitFailed, outputs),
                Connect(outputs, finish),
            },
        };

        // Every branch here is exclusive, so each convergence point proceeds on the first branch.
        var graph = new FlowGraph(flowchart.Connections, flowchart.Start);
        FlowJoins.WaitAny(flowchart, flowchart.Activities
            .Where(a => graph.GetForwardInboundConnections(a).Count >= 2).ToArray());
        builder.Root = flowchart;
    }

    private static bool ReadFlag(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) && bool.TryParse(v?.ToString(), out var b) && b;

    private static int ReadInt(IDictionary<string, object>? result, string key)
        => result is not null && result.TryGetValue(key, out var v) && int.TryParse(v?.ToString(), out var n) ? n : 0;

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
