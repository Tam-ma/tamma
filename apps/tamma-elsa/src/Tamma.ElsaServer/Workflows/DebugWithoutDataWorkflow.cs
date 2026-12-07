using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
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
/// Reproduces a prod failure locally without prod data (definition <c>debug-without-data</c>).
/// The input is only redacted telemetry plus the schema in the repo. No prod rows, no
/// shell and no break-glass are used, and no prod value is ever copied.
///
/// <list type="number">
///   <item><b>Leak check</b>: the evidence is checked for user data and secrets
///     (<see cref="RedactionCheck"/>). A leak drops the evidence, records
///     <c>LOG.REDACTION.LEAK</c>, files a <c>tamma:observability</c> finding and stops.</item>
///   <item><b>Rebuild</b> (developer / <c>plan-debugging</c>, read-only run): the request
///     sequence, code path and data shape. Not enough signal → a finding, then a person.</item>
///   <item><b>Fake data</b> (tester / <c>generate-test-data</c>): fixtures built from the
///     shape only, seeded and replayed on the runner. Two tries; the second gets the
///     first's notes. Still not reproduced → a finding, then a person.</item>
///   <item><b>Regression test</b> (tester / <c>write-regression-test</c>): a test that fails
///     now. The fixtures and the test are commits on the branch, so they get reviewed.</item>
/// </list>
///
/// <para>A missing signal files a finding. Adding the logging is a person's call until the
/// add-logging flow exists; Tamma never works around it.</para>
///
/// <para>Inputs: <c>repository, issueNumber, issueTitle, branchName, baseBranch, symptom,
/// evidence, environment, conventions, tenantId</c>. Outputs: <c>success</c>,
/// <c>status</c> (reproduced | not-reproduced | leak | failed), <c>reproduction</c>,
/// <c>regressionCommitSha</c> and <c>regressionTestFilesJson</c> (the committed failing test,
/// when reproduced), <c>findingIssue</c>, <c>detail</c>, <c>error</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class DebugWithoutDataWorkflow : WorkflowBase
{
    public const string DefinitionId = "debug-without-data";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Debug Without Data";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Reproduce a prod failure locally from redacted telemetry and fake data; prod data is never copied";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var issueTitle = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var symptom = builder.WithVariable<string>("Symptom", "").Persisted();
        var evidence = builder.WithVariable<string>("Evidence", "").Persisted();
        var environment = builder.WithVariable<string>("Environment", DebugEnvironment.Prod).Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var sessionPrefix = builder.WithVariable<string>("SessionPrefix", "").Persisted();

        var runOk = builder.WithVariable<bool>("RunOk", false).Persisted();
        var runError = builder.WithVariable<string>("RunError", "").Persisted();
        var runReport = builder.WithVariable<string>("RunReport", "").Persisted();
        var runCommit = builder.WithVariable<string>("RunCommit", "").Persisted();
        var runFiles = builder.WithVariable<string>("RunFiles", "").Persisted();
        var rebuildJson = builder.WithVariable<string>("RebuildJson", "").Persisted();
        var tries = builder.WithVariable<int>("Tries", 0).Persisted();
        var reproNotes = builder.WithVariable<string>("ReproNotes", "").Persisted();
        var reproduced = builder.WithVariable<bool>("Reproduced", false).Persisted();

        var status = builder.WithVariable<string>("Status", DebugFlows.ReproStatus.Failed).Persisted();
        var reason = builder.WithVariable<string>("Reason", "").Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();
        var findingDraft = builder.WithVariable<string>("FindingDraft", "").Persisted();
        var findingNumbersJson = builder.WithVariable<string>("FindingNumbersJson", "[]").Persisted();

        var init = new SetVariable
        {
            Id = "InitDebugWithoutData",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                issueTitle.Set(ctx, ctx.GetInput<string>("issueTitle") ?? "");
                branchName.Set(ctx, ctx.GetInput<string>("branchName") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                symptom.Set(ctx, ctx.GetInput<string>("symptom") ?? "");
                evidence.Set(ctx, ctx.GetInput<string>("evidence") ?? "");
                environment.Set(ctx, DebugEnvironment.Normalize(ctx.GetInput<string>("environment") ?? DebugEnvironment.Prod));
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                sessionPrefix.Set(ctx, SessionPrefix("dwd", ctx.GetInput<int>("issueNumber"), ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        EmitDebugFlowEventActivity Event(string id, string name, Func<ExpressionExecutionContext, string> type,
            Func<ExpressionExecutionContext, Dictionary<string, object?>>? extra = null)
        {
            var e = new EmitDebugFlowEventActivity
            {
                Id = id,
                Name = name,
                EventType = new Input<string>(ctx => type(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                Environment = new Input<string>(ctx => environment.Get(ctx)),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                DataJson = new Input<string?>(ctx =>
                {
                    var data = new Dictionary<string, object?> { ["tries"] = tries.Get(ctx) };
                    if (extra is not null)
                        foreach (var (k, v) in extra(ctx)) data[k] = v;
                    return System.Text.Json.JsonSerializer.Serialize(data);
                }),
            };
            e.SetDisplayText(name);
            return e;
        }

        WaitForAgentRunActivity Run(string id, string name, string task, string role, string action,
            Func<ExpressionExecutionContext, string> branch, Func<ExpressionExecutionContext, string> plan, string step)
        {
            var run = new WaitForAgentRunActivity
            {
                Id = id,
                Name = name,
                Repository = new Input<string>(ctx => repository.Get(ctx)),
                BranchName = new Input<string>(ctx => branch(ctx)),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx)),
                Task = new Input<string>(task),
                Role = new Input<string?>(role),
                Action = new Input<string?>(action),
                PlanJson = new Input<string>(ctx => plan(ctx)),
                SessionId = new Input<string>(ctx => $"{sessionPrefix.Get(ctx)}-{step}{tries.Get(ctx)}"),
                AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
                TimeoutMinutes = new Input<int>(30),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                Success = new Output<bool>(runOk),
                ErrorMessage = new Output<string?>(runError),
                ReportJson = new Output<string?>(runReport),
                CommitSha = new Output<string>(runCommit),
                FilesChangedJson = new Output<string>(runFiles),
            };
            run.SetDisplayText(name);
            return run;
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
                    detail.Set(ctx, DetailFor(why));
                    findingDraft.Set(ctx, draft?.Invoke(ctx) ?? "");
                    return (object)value;
                }),
            };
            s.SetDisplayText(name);
            return s;
        }

        // ── Leak check ──
        var clean = new FlowDecision(ctx => RedactionCheck.IsClean(evidence.Get(ctx)))
        { Id = "EvidenceClean", Name = "Evidence Clean?" };
        clean.SetDisplayText("Evidence Clean?");

        var hasEvidence = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(evidence.Get(ctx)) && !string.IsNullOrWhiteSpace(branchName.Get(ctx)))
        { Id = "HasEvidenceAndBranch", Name = "Evidence And Branch?" };
        hasEvidence.SetDisplayText("Evidence And Branch?");

        var leakKinds = builder.WithVariable<string>("LeakKinds", "").Persisted();
        var setLeak = End("SetLeak", "Evidence Leaks Data", DebugFlows.ReproStatus.Leak, Reason.Leak,
            ctx =>
            {
                var kinds = RedactionCheck.Find(evidence.Get(ctx));
                leakKinds.Set(ctx, string.Join(",", kinds));
                evidence.Set(ctx, ""); // dropped: never used or stored past this point
                return DebugFlows.LeakFindingJson(environment.Get(ctx), kinds, issueNumber.Get(ctx));
            });
        var emitLeak = Event("EmitRedactionLeak", "Emit LOG.REDACTION.LEAK", _ => DebugFlowEvents.RedactionLeak,
            ctx => new() { ["kinds"] = (leakKinds.Get(ctx) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries) });

        var setNoInput = End("SetNoInput", "No Evidence Or Branch", DebugFlows.ReproStatus.Failed, Reason.NoInput);

        var emitStarted = Event("EmitReproStarted", "Emit DEBUG.REPRO.STARTED", _ => DebugFlowEvents.ReproStarted);

        // ── Rebuild (read-only) ──
        var rebuild = Run("RebuildPath", "Rebuild The Failing Path (agent run)", DebugFlows.InvestigateTask,
            AgentRole.Developer.ToWire(), AgentAction.PlanDebugging.ToWire(),
            ctx => baseBranch.Get(ctx), ctx => DebugFlows.RebuildPlanJson(symptom.Get(ctx), evidence.Get(ctx)), "rebuild");

        var rebuildStep = builder.WithVariable<string>("RebuildStep", "").Persisted();
        var readRebuild = new SetVariable
        {
            Id = "ReadRebuild",
            Name = "Read Rebuild",
            Variable = rebuildStep,
            Value = new Input<object?>(ctx =>
            {
                var r = runOk.Get(ctx) ? DebugFlows.ParseRebuild(runReport.Get(ctx)) : null;
                if (r is null) return (object)"Unreadable";
                rebuildJson.Set(ctx, r.Json);
                reproNotes.Set(ctx, r.MissingSignal);
                return (object)(r.EnoughSignal ? "Enough" : "NotEnough");
            }),
        };
        readRebuild.SetDisplayText("Read Rebuild");

        var rebuildSwitch = new FlowSwitch
        {
            Id = "EnoughSignal",
            Name = "Enough Signal?",
            Cases =
            {
                new FlowSwitchCase("Enough", ctx => rebuildStep.Get(ctx) == "Enough"),
                new FlowSwitchCase("NotEnough", ctx => rebuildStep.Get(ctx) == "NotEnough"),
                new FlowSwitchCase("Unreadable", _ => true),
            },
        };
        rebuildSwitch.SetDisplayText("Enough Signal?");

        var setNoSignal = End("SetNoSignal", "Not Enough Signal", DebugFlows.ReproStatus.NotReproduced, Reason.NoSignal,
            ctx => DebugFlows.BlindSpotFindingJson(issueNumber.Get(ctx), reproNotes.Get(ctx)));
        var setRebuildFailed = End("SetRebuildFailed", "Rebuild Failed", DebugFlows.ReproStatus.Failed, Reason.RebuildFailed);

        // ── Fake data + reproduce (two tries) ──
        var generate = Run("GenerateFakeData", "Generate Fake Data And Reproduce (agent run)", DebugFlows.WriteTask,
            AgentRole.Tester.ToWire(), AgentAction.GenerateTestData.ToWire(),
            ctx => branchName.Get(ctx),
            ctx => DebugFlows.GenerateDataPlanJson(symptom.Get(ctx), rebuildJson.Get(ctx), tries.Get(ctx) + 1, tries.Get(ctx) > 0 ? reproNotes.Get(ctx) : null),
            "data");

        var readGenerate = new SetVariable
        {
            Id = "ReadReproduce",
            Name = "Read Reproduction",
            Variable = reproduced,
            Value = new Input<object?>(ctx =>
            {
                tries.Set(ctx, tries.Get(ctx) + 1);
                var r = runOk.Get(ctx) ? DebugFlows.ParseReproduce(runReport.Get(ctx)) : null;
                reproNotes.Set(ctx, r is null
                    ? (string.IsNullOrWhiteSpace(runError.Get(ctx)) ? "the run gave no readable report" : runError.Get(ctx)!)
                    : r.How);
                return (object)(r?.Reproduced == true);
            }),
        };
        readGenerate.SetDisplayText("Read Reproduction");

        var reproSwitch = new FlowSwitch
        {
            Id = "Reproduced",
            Name = "Reproduced?",
            Cases =
            {
                new FlowSwitchCase("Reproduced", ctx => reproduced.Get(ctx)),
                new FlowSwitchCase("TryAgain", ctx => tries.Get(ctx) < DebugFlows.MaxReproduceTries),
                new FlowSwitchCase("GiveUp", _ => true),
            },
        };
        reproSwitch.SetDisplayText("Reproduced?");

        var emitTry = Event("EmitReproTryFailed", "Emit DEBUG.REPRODUCED.FAILED (try)", _ => DebugFlowEvents.ReproducedFailed,
            _ => new() { ["final"] = false });

        var setNotReproduced = End("SetNotReproduced", "Not Reproduced", DebugFlows.ReproStatus.NotReproduced, Reason.NotReproduced,
            ctx => DebugFlows.BlindSpotFindingJson(issueNumber.Get(ctx), DebugFlows.ParseRebuild(rebuildJson.Get(ctx))?.MissingSignal));
        var setGenerateFailed = End("SetGenerateFailed", "Fake Data Run Failed", DebugFlows.ReproStatus.Failed, Reason.RunFailed);

        // ── Regression test ──
        var regression = Run("WriteRegressionTest", "Write Regression Test (agent run)", DebugFlows.WriteTask,
            AgentRole.Tester.ToWire(), AgentAction.WriteRegressionTest.ToWire(),
            ctx => branchName.Get(ctx), ctx => DebugFlows.RegressionPlanJson(symptom.Get(ctx), reproNotes.Get(ctx)), "test");
        // A run that committed nothing wrote no test, so it is not a pass.
        var regressionOk = new FlowDecision(ctx => runOk.Get(ctx) && !string.IsNullOrWhiteSpace(runCommit.Get(ctx))
                                                   && DebugFixRun.ParseFiles(runFiles.Get(ctx)).Count > 0)
            { Id = "RegressionTestOk", Name = "Test Written?" };
        regressionOk.SetDisplayText("Test Written?");

        var setReproduced = End("SetReproduced", "Reproduced", DebugFlows.ReproStatus.Reproduced, Reason.Reproduced);
        var setRegressionFailed = End("SetRegressionFailed", "Regression Test Failed", DebugFlows.ReproStatus.Failed, Reason.RunFailed);
        var emitSuccess = Event("EmitReproSuccess", "Emit DEBUG.REPRO.SUCCESS", _ => DebugFlowEvents.ReproSuccess);

        // ── Finding, then the failed event ──
        var needsFinding = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(findingDraft.Get(ctx)))
        { Id = "NeedsFinding", Name = "File A Finding?" };
        needsFinding.SetDisplayText("File A Finding?");

        var fileFinding = new CreateIssuesActivity
        {
            Id = "FileDebugFinding",
            Name = "File Finding",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            IssuesJson = new Input<string>(ctx => findingDraft.Get(ctx) ?? "[]"),
            IssueNumbersJson = new Output<string>(findingNumbersJson),
        };
        fileFinding.SetDisplayText("File Finding");
        var emitFindingFiled = Event("EmitFindingFiled", "Emit DEBUG.FINDING.FILED", _ => DebugFlowEvents.FindingFiled,
            ctx => new() { ["reason"] = reason.Get(ctx), ["findingIssue"] = CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx)) });
        var emitFindingFailed = Event("EmitFindingFailed", "Emit DEBUG.FINDING.FAILED", _ => DebugFlowEvents.FindingFailed,
            ctx => new() { ["reason"] = reason.Get(ctx) });

        var emitFailed = Event("EmitReproFailed", "Emit DEBUG.REPRO.FAILED", _ => DebugFlowEvents.ReproFailed,
            ctx => new()
            {
                ["status"] = status.Get(ctx),
                ["reason"] = reason.Get(ctx),
                ["findingIssue"] = CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx)),
            });

        var outputs = new Sequence
        {
            Id = "SetDebugWithoutDataOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetDwdSuccess", OutputName = new("success"), OutputValue = new(ctx => (object)(status.Get(ctx) == DebugFlows.ReproStatus.Reproduced)) }, "Set Success"),
                WithLabel(new SetOutput { Id = "SetDwdStatus", OutputName = new("status"), OutputValue = new(ctx => (object)status.Get(ctx)) }, "Set Status"),
                WithLabel(new SetOutput { Id = "SetDwdReproduction", OutputName = new("reproduction"), OutputValue = new(ctx => (object)(status.Get(ctx) == DebugFlows.ReproStatus.Reproduced ? reproNotes.Get(ctx) ?? "" : "")) }, "Set Reproduction"),
                // The committed regression test, so debugging runs CI on it instead of writing another.
                WithLabel(new SetOutput { Id = "SetDwdRegressionCommit", OutputName = new("regressionCommitSha"), OutputValue = new(ctx => (object)(status.Get(ctx) == DebugFlows.ReproStatus.Reproduced ? runCommit.Get(ctx) ?? "" : "")) }, "Set Regression Commit"),
                WithLabel(new SetOutput { Id = "SetDwdRegressionFiles", OutputName = new("regressionTestFilesJson"), OutputValue = new(ctx => (object)(status.Get(ctx) == DebugFlows.ReproStatus.Reproduced ? System.Text.Json.JsonSerializer.Serialize(DebugFixRun.ParseFiles(runFiles.Get(ctx))) : "[]")) }, "Set Regression Test Files"),
                WithLabel(new SetOutput { Id = "SetDwdFinding", OutputName = new("findingIssue"), OutputValue = new(ctx => (object)CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx))) }, "Set Finding Issue"),
                WithLabel(new SetOutput { Id = "SetDwdDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
                WithLabel(new SetOutput { Id = "SetDwdError", OutputName = new("error"), OutputValue = new(ctx => (object)(status.Get(ctx) == DebugFlows.ReproStatus.Reproduced ? "" : detail.Get(ctx) ?? "")) }, "Set Error"),
            },
        };
        outputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "FinishDebugWithoutData", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "DebugWithoutDataFlowchart",
            Start = init,
            Activities =
            {
                init, hasEvidence, setNoInput, clean, setLeak, emitLeak, emitStarted,
                rebuild, readRebuild, rebuildSwitch, setNoSignal, setRebuildFailed,
                generate, readGenerate, reproSwitch, emitTry, setNotReproduced, setGenerateFailed,
                regression, regressionOk, setReproduced, setRegressionFailed, emitSuccess,
                needsFinding, fileFinding, emitFindingFiled, emitFindingFailed, emitFailed, outputs, finish,
            },
            Connections =
            {
                Connect(init, hasEvidence),
                ConnectOutcome(hasEvidence, "False", setNoInput),
                ConnectOutcome(hasEvidence, "True", clean),
                ConnectOutcome(clean, "False", setLeak),
                Connect(setLeak, emitLeak),
                Connect(emitLeak, needsFinding),
                ConnectOutcome(clean, "True", emitStarted),
                Connect(emitStarted, rebuild),

                ConnectOutcome(rebuild, WaitForAgentRunActivity.OutcomeReceived, readRebuild),
                ConnectOutcome(rebuild, WaitForAgentRunActivity.OutcomeTimeout, setRebuildFailed),
                ConnectOutcome(rebuild, WaitForAgentRunActivity.OutcomeFailed, setRebuildFailed),
                Connect(readRebuild, rebuildSwitch),
                ConnectOutcome(rebuildSwitch, "Enough", generate),
                ConnectOutcome(rebuildSwitch, "NotEnough", setNoSignal),
                ConnectOutcome(rebuildSwitch, "Unreadable", setRebuildFailed),

                ConnectOutcome(generate, WaitForAgentRunActivity.OutcomeReceived, readGenerate),
                ConnectOutcome(generate, WaitForAgentRunActivity.OutcomeTimeout, setGenerateFailed),
                ConnectOutcome(generate, WaitForAgentRunActivity.OutcomeFailed, setGenerateFailed),
                Connect(readGenerate, reproSwitch),
                ConnectOutcome(reproSwitch, "Reproduced", regression),
                ConnectOutcome(reproSwitch, "TryAgain", emitTry),
                Connect(emitTry, generate), // loop back: second try with the first try's notes
                ConnectOutcome(reproSwitch, "GiveUp", setNotReproduced),

                ConnectOutcome(regression, WaitForAgentRunActivity.OutcomeReceived, regressionOk),
                ConnectOutcome(regression, WaitForAgentRunActivity.OutcomeTimeout, setRegressionFailed),
                ConnectOutcome(regression, WaitForAgentRunActivity.OutcomeFailed, setRegressionFailed),
                ConnectOutcome(regressionOk, "True", setReproduced),
                ConnectOutcome(regressionOk, "False", setRegressionFailed),
                Connect(setReproduced, emitSuccess),
                Connect(emitSuccess, outputs),

                Connect(setNoInput, needsFinding),
                Connect(setNoSignal, needsFinding),
                Connect(setRebuildFailed, needsFinding),
                Connect(setNotReproduced, needsFinding),
                Connect(setGenerateFailed, needsFinding),
                Connect(setRegressionFailed, needsFinding),
                ConnectOutcome(needsFinding, "True", fileFinding),
                ConnectOutcome(needsFinding, "False", emitFailed),
                ConnectOutcome(fileFinding, "Success", emitFindingFiled),
                ConnectOutcome(fileFinding, "Failure", emitFindingFailed),
                Connect(emitFindingFiled, emitFailed),
                Connect(emitFindingFailed, emitFailed),
                Connect(emitFailed, outputs),
                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, setRebuildFailed, setGenerateFailed, setRegressionFailed, needsFinding, emitFailed, outputs);
        builder.Root = flowchart;
    }

    /// <summary>The plain-English detail of a reason code. Never holds agent or evidence text.</summary>
    public static string DetailFor(string reason) => reason switch
    {
        Reason.Leak => "the evidence still held data that looks like user data or a secret; it was dropped and an observability finding was drafted",
        Reason.NoInput => "debug-without-data needs redacted evidence and a branch",
        Reason.NoSignal => "the redacted evidence was not enough to rebuild the failing path; an observability finding asking for more signal was drafted",
        Reason.NotReproduced => $"the failure did not reproduce with fake data after {DebugFlows.MaxReproduceTries} tries; an observability finding asking for more signal was drafted",
        Reason.RebuildFailed => "the rebuild run did not finish or gave no readable report",
        Reason.RunFailed => "an agent run did not finish",
        Reason.Reproduced => "reproduced locally with fake data; a regression test is on the branch",
        _ => reason,
    };

    /// <summary>Agent session id prefix, unique per run so a second run never resumes the first one's wait.</summary>
    public static string SessionPrefix(string flow, int issueNumber, string? workflowInstanceId)
    {
        var id = (workflowInstanceId ?? "").Replace("-", "", StringComparison.Ordinal);
        var suffix = id.Length > 12 ? id[..12] : id;
        return string.Create(System.Globalization.CultureInfo.InvariantCulture, $"adl-{issueNumber}-{flow}-{suffix}");
    }

    /// <summary>The reason codes recorded on the terminal event.</summary>
    public static class Reason
    {
        public const string Leak = "leak";
        public const string NoInput = "no-input";
        public const string NoSignal = "no-signal";
        public const string NotReproduced = "not-reproduced";
        public const string RebuildFailed = "rebuild-failed";
        public const string RunFailed = "run-failed";
        public const string Reproduced = "reproduced";
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
