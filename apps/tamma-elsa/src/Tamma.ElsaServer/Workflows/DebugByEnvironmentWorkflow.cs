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
using Tamma.Activities.Debug;
using Tamma.Api.Services.Agents;
using Tamma.Core.CiHealth;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Picks how to debug from where the bug lives (definition <c>debug-by-environment</c>).
/// The closer to prod, the less direct access. Gates come from the environment access
/// table (<see cref="DebugAccessTable"/>); an unlabelled environment is prod.
///
/// <list type="bullet">
///   <item><b>local</b>: reproduce in the runner (tester / <c>write-regression-test</c>,
///     a failing test on the branch; the agent may attach a debugger). Two tries, then a
///     person.</item>
///   <item><b>dev, qa, staging</b>: read logs, metrics and traces (devops /
///     <c>collect-telemetry</c>, read-only run). The agent may attach a debugger only
///     where the table says auto (dev). qa (ask) and staging (human) work from logs only
///     and record <c>DEBUG.ATTACH.DENIED</c>. No server shell is opened.</item>
///   <item><b>prod</b>: redacted logs, metrics and traces only, never an attach or a
///     shell. The evidence goes to <c>debug-without-data</c>, which reproduces it locally
///     with fake data.</item>
/// </list>
///
/// <para>The evidence and the reproduction then go to the existing <c>debugging</c>
/// workflow (hypotheses → <c>debug-diagnosis</c> → regression test → fix).</para>
///
/// <para>The agent picks the tools (log provider, debugger, telemetry query) from what the
/// project already uses. A project with no logs or telemetry gets a
/// <c>tamma:observability</c> finding and the bug goes to a person: Tamma never works
/// around it. A missing signal the agent names is filed the same way. Evidence that still
/// holds user data or a secret is dropped and filed as a finding. Events carry the
/// environment and outcomes only, never evidence.</para>
///
/// <para>Inputs: <c>repository, issueNumber, issueTitle, environment, symptom, branchName,
/// baseBranch, conventions, tenantId</c>. Outputs: <c>success</c>, <c>status</c>
/// (resolved | needs-human | failed), <c>environment</c>, <c>findingIssue</c>,
/// <c>detail</c>, <c>error</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class DebugByEnvironmentWorkflow : WorkflowBase
{
    public const string DefinitionId = "debug-by-environment";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Debug By Environment";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Pick how to debug from where the bug lives; prod is debugged from telemetry, then reproduced locally";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var issueTitle = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var environment = builder.WithVariable<string>("Environment", DebugEnvironment.Prod).Persisted();
        var symptom = builder.WithVariable<string>("Symptom", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var sessionPrefix = builder.WithVariable<string>("SessionPrefix", "").Persisted();

        var branchResult = builder.WithVariable<IDictionary<string, object>?>("BranchResult", null).Persisted();
        var runOk = builder.WithVariable<bool>("RunOk", false).Persisted();
        var runError = builder.WithVariable<string>("RunError", "").Persisted();
        var runReport = builder.WithVariable<string>("RunReport", "").Persisted();
        var runCommit = builder.WithVariable<string>("RunCommit", "").Persisted();
        var runFiles = builder.WithVariable<string>("RunFiles", "").Persisted();
        // The failing test the reproduction committed: debugging runs CI on it and fixes on top.
        var reproCommit = builder.WithVariable<string>("ReproCommit", "").Persisted();
        var reproFilesJson = builder.WithVariable<string>("ReproFilesJson", "[]").Persisted();
        var telemetryStep = builder.WithVariable<string>("TelemetryStep", "").Persisted();
        var evidence = builder.WithVariable<string>("Evidence", "").Persisted();
        var missingSignal = builder.WithVariable<string>("MissingSignal", "").Persisted();
        var tries = builder.WithVariable<int>("Tries", 0).Persisted();
        var reproduced = builder.WithVariable<bool>("Reproduced", false).Persisted();
        var reproduction = builder.WithVariable<string>("Reproduction", "").Persisted();
        var withoutDataResult = builder.WithVariable<IDictionary<string, object>?>("WithoutDataResult", null).Persisted();
        var debugResult = builder.WithVariable<IDictionary<string, object>?>("DebugResult", null).Persisted();

        var status = builder.WithVariable<string>("Status", DebugFlows.Status.Failed).Persisted();
        var reason = builder.WithVariable<string>("Reason", "").Persisted();
        var findingDraft = builder.WithVariable<string>("FindingDraft", "").Persisted();
        var findingNumbersJson = builder.WithVariable<string>("FindingNumbersJson", "[]").Persisted();
        var childFinding = builder.WithVariable<int>("ChildFinding", 0).Persisted();

        var init = new SetVariable
        {
            Id = "InitDebugByEnvironment",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                issueTitle.Set(ctx, ctx.GetInput<string>("issueTitle") ?? "");
                environment.Set(ctx, DebugEnvironment.Normalize(ctx.GetInput<string>("environment")));
                symptom.Set(ctx, ctx.GetInput<string>("symptom") ?? "");
                branchName.Set(ctx, ctx.GetInput<string>("branchName") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                sessionPrefix.Set(ctx, DebugWithoutDataWorkflow.SessionPrefix("dbe", ctx.GetInput<int>("issueNumber"), ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        EmitDebugFlowEventActivity Event(string id, string name, string type,
            Func<ExpressionExecutionContext, Dictionary<string, object?>>? extra = null)
        {
            var e = new EmitDebugFlowEventActivity
            {
                Id = id,
                Name = name,
                EventType = new Input<string>(type),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                Environment = new Input<string>(ctx => environment.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                DataJson = new Input<string?>(ctx =>
                {
                    var data = new Dictionary<string, object?>();
                    if (extra is not null)
                        foreach (var (k, v) in extra(ctx)) data[k] = v;
                    return System.Text.Json.JsonSerializer.Serialize(data);
                }),
            };
            e.SetDisplayText(name);
            return e;
        }

        SetVariable End(string id, string name, string value, string why, Func<ExpressionExecutionContext, string>? draft = null)
        {
            var s = new SetVariable
            {
                Id = id,
                Name = name,
                Variable = status,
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

        var emitSelected = Event("EmitEnvSelected", "Emit DEBUG.ENV.SELECTED", DebugFlowEvents.EnvSelected,
            ctx => new()
            {
                ["firstStep"] = DebugFlows.FirstStep(environment.Get(ctx)),
                ["attach"] = DebugAccessTable.Attach(environment.Get(ctx)).ToWire(),
                ["telemetry"] = DebugAccessTable.Telemetry(environment.Get(ctx)).ToWire(),
            });

        // ── Branch: the reproduction, fixtures and fix live on a tamma/ branch ──
        var hasBranch = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(branchName.Get(ctx))) { Id = "HasDebugBranch", Name = "Branch Given?" };
        hasBranch.SetDisplayText("Branch Given?");

        var createBranch = new DispatchWorkflow
        {
            Id = "CreateDebugBranch",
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
        }) { Id = "DebugBranchOk", Name = "Branch Ready?" };
        branchOk.SetDisplayText("Branch Ready?");
        var setNoBranch = End("SetNoBranch", "No Branch", DebugFlows.Status.Failed, Reason.NoBranch);

        var firstStep = new FlowSwitch
        {
            Id = "DebugFirstStep",
            Name = "Where Does The Bug Live?",
            Cases =
            {
                new FlowSwitchCase(DebugFlows.Step.Reproduce, ctx => DebugFlows.FirstStep(environment.Get(ctx)) == DebugFlows.Step.Reproduce),
                new FlowSwitchCase(DebugFlows.Step.Telemetry, _ => true),
            },
        };
        firstStep.SetDisplayText("Where Does The Bug Live?");

        // ── Telemetry (dev, qa, staging, prod) ──
        var mayAttach = new FlowDecision(ctx => DebugFlows.MayAttach(environment.Get(ctx))) { Id = "MayAttach", Name = "Attach Allowed?" };
        mayAttach.SetDisplayText("Attach Allowed?");
        var emitAttachDenied = Event("EmitAttachDenied", "Emit DEBUG.ATTACH.DENIED", DebugFlowEvents.AttachDenied,
            ctx => new() { ["access"] = DebugAccessTable.Attach(environment.Get(ctx)).ToWire(), ["fallback"] = "logs-only" });

        var telemetryRun = new WaitForAgentRunActivity
        {
            Id = "CollectTelemetry",
            Name = "Collect Telemetry (read-only agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            // Read-only: the base branch's checkout; the run never commits.
            BranchName = new Input<string>(ctx => baseBranch.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx)),
            Task = new Input<string>(DebugFlows.InvestigateTask),
            Role = new Input<string?>(AgentRole.Devops.ToWire()),
            Action = new Input<string?>(AgentAction.CollectTelemetry.ToWire()),
            PlanJson = new Input<string>(ctx => DebugFlows.TelemetryPlanJson(environment.Get(ctx), symptom.Get(ctx))),
            SessionId = new Input<string>(ctx => $"{sessionPrefix.Get(ctx)}-telemetry"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(runOk),
            ErrorMessage = new Output<string?>(runError),
            ReportJson = new Output<string?>(runReport),
        };
        telemetryRun.SetDisplayText("Collect Telemetry (read-only agent run)");

        var readTelemetry = new SetVariable
        {
            Id = "ReadTelemetry",
            Name = "Read Telemetry",
            Variable = telemetryStep,
            Value = new Input<object?>(ctx =>
            {
                var report = runOk.Get(ctx) ? DebugFlows.ParseTelemetry(runReport.Get(ctx)) : null;
                var step = DebugFlows.AfterTelemetry(environment.Get(ctx), report);
                // Evidence is kept only when it is clean; a leak is never stored.
                evidence.Set(ctx, step is DebugFlows.Step.Diagnose or DebugFlows.Step.WithoutData ? report!.Evidence : "");
                missingSignal.Set(ctx, RedactionCheck.CleanOrEmpty(report?.MissingSignal));
                if (step == DebugFlows.Step.Leak)
                    reason.Set(ctx, report!.Unredacted ? "unredacted-at-source" : string.Join(",", RedactionCheck.Find(report.Evidence)));
                runReport.Set(ctx, ""); // the raw report may hold a leak; drop it
                return (object)step;
            }),
        };
        readTelemetry.SetDisplayText("Read Telemetry");

        var telemetrySwitch = new FlowSwitch
        {
            Id = "AfterTelemetry",
            Name = "After Telemetry",
            Cases =
            {
                new FlowSwitchCase(DebugFlows.Step.Diagnose, ctx => telemetryStep.Get(ctx) == DebugFlows.Step.Diagnose),
                new FlowSwitchCase(DebugFlows.Step.WithoutData, ctx => telemetryStep.Get(ctx) == DebugFlows.Step.WithoutData),
                new FlowSwitchCase(DebugFlows.Step.NoTelemetry, ctx => telemetryStep.Get(ctx) == DebugFlows.Step.NoTelemetry),
                new FlowSwitchCase(DebugFlows.Step.Leak, ctx => telemetryStep.Get(ctx) == DebugFlows.Step.Leak),
                new FlowSwitchCase(DebugFlows.Step.Failed, _ => true),
            },
        };
        telemetrySwitch.SetDisplayText("After Telemetry");

        var emitCollected = Event("EmitTelemetryCollected", "Emit DEBUG.TELEMETRY.COLLECTED", DebugFlowEvents.TelemetryCollected,
            ctx => new() { ["next"] = telemetryStep.Get(ctx), ["missingSignal"] = !string.IsNullOrWhiteSpace(missingSignal.Get(ctx)) });
        var isProd = new FlowDecision(ctx => telemetryStep.Get(ctx) == DebugFlows.Step.WithoutData) { Id = "IsProdEvidence", Name = "Prod?" };
        isProd.SetDisplayText("Prod?");

        var setNoTelemetry = End("SetNoTelemetry", "No Telemetry", DebugFlows.Status.NeedsHuman, Reason.NoTelemetry,
            ctx => DebugFlows.NoTelemetryFindingJson(environment.Get(ctx), issueNumber.Get(ctx)));
        var emitMissing = Event("EmitTelemetryMissing", "Emit DEBUG.TELEMETRY.MISSING", DebugFlowEvents.TelemetryMissing);

        var leakKinds = builder.WithVariable<string>("LeakKinds", "").Persisted();
        var setLeak = new SetVariable
        {
            Id = "SetTelemetryLeak",
            Name = "Telemetry Leaks Data",
            Variable = leakKinds,
            Value = new Input<object?>(ctx =>
            {
                var kinds = reason.Get(ctx) ?? "";
                status.Set(ctx, DebugFlows.Status.NeedsHuman);
                findingDraft.Set(ctx, DebugFlows.LeakFindingJson(environment.Get(ctx),
                    kinds.Split(',', StringSplitOptions.RemoveEmptyEntries), issueNumber.Get(ctx)));
                reason.Set(ctx, Reason.Leak);
                return (object)kinds;
            }),
        };
        setLeak.SetDisplayText("Telemetry Leaks Data");
        var emitLeak = Event("EmitTelemetryLeak", "Emit LOG.REDACTION.LEAK", DebugFlowEvents.RedactionLeak,
            ctx => new() { ["kinds"] = (leakKinds.Get(ctx) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries) });

        var setTelemetryFailed = End("SetTelemetryFailed", "Telemetry Run Failed", DebugFlows.Status.Failed, Reason.TelemetryFailed);
        var emitTelemetryFailed = Event("EmitTelemetryFailed", "Emit DEBUG.TELEMETRY.FAILED", DebugFlowEvents.TelemetryFailed);

        // ── Prod: reproduce locally without prod data ──
        var withoutData = new DispatchWorkflow
        {
            Id = "DebugWithoutData",
            Name = "Reproduce Without Prod Data (debug-without-data)",
            WorkflowDefinitionId = new(DebugWithoutDataWorkflow.DefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = issueTitle.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["symptom"] = symptom.Get(ctx),
                ["evidence"] = evidence.Get(ctx),
                ["environment"] = environment.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                ["tenantId"] = tenantId.Get(ctx),
            }),
            WaitForCompletion = new(true),
            Result = new(withoutDataResult),
        };
        withoutData.SetDisplayText("Reproduce Without Prod Data (debug-without-data)");

        var withoutDataOk = new FlowDecision(ctx =>
        {
            var r = withoutDataResult.Get(ctx);
            childFinding.Set(ctx, ReadInt(r, "findingIssue"));
            reproduction.Set(ctx, ReadString(r, "reproduction"));
            reproCommit.Set(ctx, ReadString(r, "regressionCommitSha"));
            var childFiles = ReadString(r, "regressionTestFilesJson");
            reproFilesJson.Set(ctx, string.IsNullOrWhiteSpace(childFiles) ? "[]" : childFiles);
            return ReadFlag(r, "success");
        }) { Id = "WithoutDataOk", Name = "Reproduced Locally?" };
        withoutDataOk.SetDisplayText("Reproduced Locally?");
        // The child already filed its own finding when one was needed.
        var setWithoutDataFailed = End("SetWithoutDataFailed", "Not Reproduced Locally", DebugFlows.Status.NeedsHuman, Reason.NotReproduced);

        // ── Local: reproduce in the runner (two tries) ──
        var reproduceRun = new WaitForAgentRunActivity
        {
            Id = "ReproduceLocally",
            Name = "Reproduce Locally (agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx)),
            BranchName = new Input<string>(ctx => branchName.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx)),
            Task = new Input<string>(DebugFlows.WriteTask),
            Role = new Input<string?>(AgentRole.Tester.ToWire()),
            Action = new Input<string?>(AgentAction.WriteRegressionTest.ToWire()),
            PlanJson = new Input<string>(ctx => DebugFlows.ReproducePlanJson(symptom.Get(ctx), evidence.Get(ctx),
                tries.Get(ctx) + 1, tries.Get(ctx) > 0 ? reproduction.Get(ctx) : null)),
            SessionId = new Input<string>(ctx => $"{sessionPrefix.Get(ctx)}-repro{tries.Get(ctx)}"),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(runOk),
            ErrorMessage = new Output<string?>(runError),
            ReportJson = new Output<string?>(runReport),
            CommitSha = new Output<string>(runCommit),
            FilesChangedJson = new Output<string>(runFiles),
        };
        reproduceRun.SetDisplayText("Reproduce Locally (agent run)");

        var readReproduce = new SetVariable
        {
            Id = "ReadLocalReproduce",
            Name = "Read Reproduction",
            Variable = reproduced,
            Value = new Input<object?>(ctx =>
            {
                tries.Set(ctx, tries.Get(ctx) + 1);
                var r = runOk.Get(ctx) ? DebugFlows.ParseReproduce(runReport.Get(ctx)) : null;
                reproduction.Set(ctx, r is null
                    ? (string.IsNullOrWhiteSpace(runError.Get(ctx)) ? "the run gave no readable report" : runError.Get(ctx)!)
                    : r.How);
                // Reproduced means a failing test was committed; a run that committed nothing is not one.
                var files = DebugFixRun.ParseFiles(runFiles.Get(ctx));
                var committed = !string.IsNullOrWhiteSpace(runCommit.Get(ctx)) && files.Count > 0;
                if (r?.Reproduced == true && committed)
                {
                    reproCommit.Set(ctx, runCommit.Get(ctx)!.Trim());
                    reproFilesJson.Set(ctx, System.Text.Json.JsonSerializer.Serialize(files));
                }
                runCommit.Set(ctx, "");
                return (object)(r?.Reproduced == true && committed);
            }),
        };
        readReproduce.SetDisplayText("Read Reproduction");

        var reproSwitch = new FlowSwitch
        {
            Id = "LocalReproduced",
            Name = "Reproduced?",
            Cases =
            {
                new FlowSwitchCase("Reproduced", ctx => reproduced.Get(ctx)),
                new FlowSwitchCase("TryAgain", ctx => tries.Get(ctx) < DebugFlows.MaxReproduceTries),
                new FlowSwitchCase("GiveUp", _ => true),
            },
        };
        reproSwitch.SetDisplayText("Reproduced?");

        var emitReproduced = Event("EmitReproduced", "Emit DEBUG.REPRODUCED.SUCCESS", DebugFlowEvents.ReproducedSuccess,
            ctx => new() { ["tries"] = tries.Get(ctx) });
        var emitReproTry = Event("EmitReproduceTryFailed", "Emit DEBUG.REPRODUCED.FAILED (try)", DebugFlowEvents.ReproducedFailed,
            ctx => new() { ["tries"] = tries.Get(ctx), ["final"] = false });
        var setNotReproduced = End("SetNotReproduced", "Not Reproduced", DebugFlows.Status.NeedsHuman, Reason.NotReproduced);
        var emitNotReproduced = Event("EmitNotReproduced", "Emit DEBUG.REPRODUCED.FAILED", DebugFlowEvents.ReproducedFailed,
            ctx => new() { ["tries"] = tries.Get(ctx), ["final"] = true });
        var setReproduceRunFailed = End("SetReproduceRunFailed", "Reproduce Run Failed", DebugFlows.Status.Failed, Reason.RunFailed);

        // ── Diagnose: the existing debugging workflow ──
        var diagnose = new DispatchWorkflow
        {
            Id = "DiagnoseWithDebugging",
            Name = "Diagnose And Fix (debugging)",
            WorkflowDefinitionId = new("debugging"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["sessionId"] = Guid.NewGuid(),
                ["storyId"] = $"adl-{issueNumber.Get(ctx)}",
                ["debugContextMode"] = "BugInvestigation",
                // No file list is known up front; an explicit empty list keeps the child's code
                // collector input bound (a missing input faults it).
                ["relevantFiles"] = "[]",
                ["errorOutput"] = DebugFlows.DebuggingInput(environment.Get(ctx), symptom.Get(ctx), evidence.Get(ctx), reproduction.Get(ctx)),
                ["repositoryUrl"] = repository.Get(ctx),
                ["branchName"] = branchName.Get(ctx),
                ["skillLevel"] = 5,
                ["tenantId"] = tenantId.Get(ctx),
                // The fix is an agent run on this branch, filed against this issue.
                ["issueNumber"] = issueNumber.Get(ctx),
                ["issueTitle"] = issueTitle.Get(ctx),
                ["conventions"] = conventions.Get(ctx),
                // The failing test already committed (local or prod path); empty on dev/qa/staging,
                // where debugging writes and commits one itself.
                ["regressionTestFilesJson"] = reproFilesJson.Get(ctx) ?? "[]",
                ["regressionCommitSha"] = reproCommit.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(debugResult),
        };
        diagnose.SetDisplayText("Diagnose And Fix (debugging)");

        // Resolved only when debugging committed a fix and CI passed on that commit; otherwise
        // its reason (no commit, CI on another commit, missing evidence...) goes into the detail.
        var debugWhy = builder.WithVariable<string>("DebugWhy", "").Persisted();
        var debugOk = new FlowDecision(ctx =>
        {
            var resolved = DebuggingWorkflow.IsResolved(debugResult.Get(ctx));
            debugWhy.Set(ctx, resolved ? "" : DebuggingWorkflow.DescribeEscalation(debugResult.Get(ctx)));
            return resolved;
        }) { Id = "DebuggingResolved", Name = "Resolved?" };
        debugOk.SetDisplayText("Resolved?");
        // A missing signal the telemetry run named becomes a finding either way.
        var setResolved = End("SetResolved", "Resolved", DebugFlows.Status.Resolved, Reason.Resolved, BlindSpot);
        var setEscalated = End("SetEscalated", "Debugging Escalated", DebugFlows.Status.NeedsHuman, Reason.Escalated, BlindSpot);

        string BlindSpot(ExpressionExecutionContext ctx)
            => string.IsNullOrWhiteSpace(missingSignal.Get(ctx))
                ? ""
                : DebugFlows.BlindSpotFindingJson(issueNumber.Get(ctx), missingSignal.Get(ctx));

        // ── Finding, then the completed event ──
        var needsFinding = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(findingDraft.Get(ctx))) { Id = "NeedsDebugFinding", Name = "File A Finding?" };
        needsFinding.SetDisplayText("File A Finding?");
        var fileFinding = new CreateIssuesActivity
        {
            Id = "FileEnvDebugFinding",
            Name = "File Finding",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            IssuesJson = new Input<string>(ctx => findingDraft.Get(ctx) ?? "[]"),
            IssueNumbersJson = new Output<string>(findingNumbersJson),
        };
        fileFinding.SetDisplayText("File Finding");
        var emitFindingFiled = Event("EmitEnvFindingFiled", "Emit DEBUG.FINDING.FILED", DebugFlowEvents.FindingFiled,
            ctx => new() { ["reason"] = reason.Get(ctx), ["findingIssue"] = CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx)) });
        var emitFindingFailed = Event("EmitEnvFindingFailed", "Emit DEBUG.FINDING.FAILED", DebugFlowEvents.FindingFailed,
            ctx => new() { ["reason"] = reason.Get(ctx) });

        var emitCompleted = Event("EmitEnvCompleted", "Emit DEBUG.ENV.COMPLETED", DebugFlowEvents.EnvCompleted,
            ctx => new()
            {
                ["status"] = status.Get(ctx),
                ["reason"] = reason.Get(ctx),
                ["tries"] = tries.Get(ctx),
                ["findingIssue"] = FindingIssue(ctx),
            });

        int FindingIssue(ExpressionExecutionContext ctx)
        {
            var own = CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx));
            return own > 0 ? own : childFinding.Get(ctx);
        }

        string Detail(ExpressionExecutionContext ctx)
        {
            var d = DetailFor(reason.Get(ctx) ?? "", environment.Get(ctx));
            return reason.Get(ctx) == Reason.Escalated && !string.IsNullOrWhiteSpace(debugWhy.Get(ctx))
                ? $"{d}: {debugWhy.Get(ctx)}"
                : d;
        }

        var outputs = new Sequence
        {
            Id = "SetDebugByEnvironmentOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetDbeSuccess", OutputName = new("success"), OutputValue = new(ctx => (object)(status.Get(ctx) == DebugFlows.Status.Resolved)) }, "Set Success"),
                WithLabel(new SetOutput { Id = "SetDbeStatus", OutputName = new("status"), OutputValue = new(ctx => (object)status.Get(ctx)) }, "Set Status"),
                WithLabel(new SetOutput { Id = "SetDbeEnvironment", OutputName = new("environment"), OutputValue = new(ctx => (object)environment.Get(ctx)) }, "Set Environment"),
                WithLabel(new SetOutput { Id = "SetDbeFinding", OutputName = new("findingIssue"), OutputValue = new(ctx => (object)FindingIssue(ctx)) }, "Set Finding Issue"),
                WithLabel(new SetOutput { Id = "SetDbeDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)Detail(ctx)) }, "Set Detail"),
                WithLabel(new SetOutput { Id = "SetDbeError", OutputName = new("error"), OutputValue = new(ctx => (object)(status.Get(ctx) == DebugFlows.Status.Resolved ? "" : Detail(ctx))) }, "Set Error"),
            },
        };
        outputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "FinishDebugByEnvironment", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "DebugByEnvironmentFlowchart",
            Start = init,
            Activities =
            {
                init, emitSelected, hasBranch, createBranch, branchOk, setNoBranch, firstStep,
                mayAttach, emitAttachDenied, telemetryRun, readTelemetry, telemetrySwitch, emitCollected, isProd,
                setNoTelemetry, emitMissing, setLeak, emitLeak, setTelemetryFailed, emitTelemetryFailed,
                withoutData, withoutDataOk, setWithoutDataFailed,
                reproduceRun, readReproduce, reproSwitch, emitReproduced, emitReproTry, setNotReproduced, emitNotReproduced, setReproduceRunFailed,
                diagnose, debugOk, setResolved, setEscalated,
                needsFinding, fileFinding, emitFindingFiled, emitFindingFailed, emitCompleted, outputs, finish,
            },
            Connections =
            {
                Connect(init, emitSelected),
                Connect(emitSelected, hasBranch),
                ConnectOutcome(hasBranch, "True", firstStep),
                ConnectOutcome(hasBranch, "False", createBranch),
                Connect(createBranch, branchOk),
                ConnectOutcome(branchOk, "True", firstStep),
                ConnectOutcome(branchOk, "False", setNoBranch),
                ConnectOutcome(firstStep, DebugFlows.Step.Reproduce, reproduceRun),
                ConnectOutcome(firstStep, DebugFlows.Step.Telemetry, mayAttach),

                // Telemetry.
                ConnectOutcome(mayAttach, "True", telemetryRun),
                ConnectOutcome(mayAttach, "False", emitAttachDenied),
                Connect(emitAttachDenied, telemetryRun),
                ConnectOutcome(telemetryRun, WaitForAgentRunActivity.OutcomeReceived, readTelemetry),
                ConnectOutcome(telemetryRun, WaitForAgentRunActivity.OutcomeTimeout, setTelemetryFailed),
                ConnectOutcome(telemetryRun, WaitForAgentRunActivity.OutcomeFailed, setTelemetryFailed),
                Connect(readTelemetry, telemetrySwitch),
                ConnectOutcome(telemetrySwitch, DebugFlows.Step.Diagnose, emitCollected),
                ConnectOutcome(telemetrySwitch, DebugFlows.Step.WithoutData, emitCollected),
                ConnectOutcome(telemetrySwitch, DebugFlows.Step.NoTelemetry, setNoTelemetry),
                ConnectOutcome(telemetrySwitch, DebugFlows.Step.Leak, setLeak),
                ConnectOutcome(telemetrySwitch, DebugFlows.Step.Failed, setTelemetryFailed),
                Connect(emitCollected, isProd),
                ConnectOutcome(isProd, "True", withoutData),
                ConnectOutcome(isProd, "False", diagnose),
                Connect(setNoTelemetry, emitMissing),
                Connect(emitMissing, needsFinding),
                Connect(setLeak, emitLeak),
                Connect(emitLeak, needsFinding),
                Connect(setTelemetryFailed, emitTelemetryFailed),
                Connect(emitTelemetryFailed, needsFinding),

                // Prod → local without prod data.
                Connect(withoutData, withoutDataOk),
                ConnectOutcome(withoutDataOk, "True", diagnose),
                ConnectOutcome(withoutDataOk, "False", setWithoutDataFailed),
                Connect(setWithoutDataFailed, needsFinding),

                // Local reproduction.
                ConnectOutcome(reproduceRun, WaitForAgentRunActivity.OutcomeReceived, readReproduce),
                ConnectOutcome(reproduceRun, WaitForAgentRunActivity.OutcomeTimeout, setReproduceRunFailed),
                ConnectOutcome(reproduceRun, WaitForAgentRunActivity.OutcomeFailed, setReproduceRunFailed),
                Connect(readReproduce, reproSwitch),
                ConnectOutcome(reproSwitch, "Reproduced", emitReproduced),
                ConnectOutcome(reproSwitch, "TryAgain", emitReproTry),
                Connect(emitReproTry, reproduceRun), // loop back: second try with the first try's notes
                ConnectOutcome(reproSwitch, "GiveUp", setNotReproduced),
                Connect(setNotReproduced, emitNotReproduced),
                Connect(emitNotReproduced, needsFinding),
                Connect(setReproduceRunFailed, needsFinding),
                Connect(emitReproduced, diagnose),

                // Diagnose.
                Connect(diagnose, debugOk),
                ConnectOutcome(debugOk, "True", setResolved),
                ConnectOutcome(debugOk, "False", setEscalated),
                Connect(setResolved, needsFinding),
                Connect(setEscalated, needsFinding),
                Connect(setNoBranch, needsFinding),

                ConnectOutcome(needsFinding, "True", fileFinding),
                ConnectOutcome(needsFinding, "False", emitCompleted),
                ConnectOutcome(fileFinding, "Success", emitFindingFiled),
                ConnectOutcome(fileFinding, "Failure", emitFindingFailed),
                Connect(emitFindingFiled, emitCompleted),
                Connect(emitFindingFailed, emitCompleted),
                Connect(emitCompleted, outputs),
                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, firstStep, telemetryRun, emitCollected, setTelemetryFailed, setReproduceRunFailed,
            diagnose, needsFinding, emitCompleted);
        builder.Root = flowchart;
    }

    /// <summary>The plain-English detail of a reason code. Never holds agent or evidence text.</summary>
    public static string DetailFor(string reason, string? environment) => reason switch
    {
        Reason.NoBranch => "the debug branch could not be created",
        Reason.NoTelemetry => $"the project has no logs or telemetry Tamma can read in {DebugEnvironment.Normalize(environment)}; an observability finding was drafted",
        Reason.Leak => "the telemetry still held data that looks like user data or a secret; it was dropped and an observability finding was drafted",
        Reason.TelemetryFailed => "the telemetry run did not finish or gave no readable report",
        Reason.NotReproduced => "the failure was not reproduced locally",
        Reason.RunFailed => "the reproduction run did not finish",
        Reason.Resolved => "diagnosed and fixed by the debugging workflow",
        Reason.Escalated => "the debugging workflow could not resolve it",
        _ => reason,
    };

    /// <summary>The reason codes recorded on <c>DEBUG.ENV.COMPLETED</c>.</summary>
    public static class Reason
    {
        public const string NoBranch = "no-branch";
        public const string NoTelemetry = "no-telemetry";
        public const string Leak = "leak";
        public const string TelemetryFailed = "telemetry-failed";
        public const string NotReproduced = "not-reproduced";
        public const string RunFailed = "run-failed";
        public const string Resolved = "resolved";
        public const string Escalated = "escalated";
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
