using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Models;
using Elsa.Expressions.Models;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.CiHealth;
using Tamma.Api.Services.Agents;
using Tamma.Core.CiHealth;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// ci-health (definition <c>ci-health</c>): the steps of a broken or flaky main that need
/// a model or an agent. The API's <c>CiHealthService</c> watches finished runs on the
/// default branch, does the rerun and the flake record itself, sets <c>main_red</c>, and
/// starts this workflow once per failing commit (<c>mode=broken</c>) or once per flaky
/// job (<c>mode=quarantine</c>).
///
/// <para><b>broken</b>: devops diagnoses the cause from the log tail and the recent
/// commits (<c>diagnose-incident</c> step). A <c>tamma:ci-broken</c> issue is filed. If the
/// cause is one pull request Tamma merged, an agent reverts it on a branch and Tamma opens
/// the revert pull request; a person merges it. Otherwise, or if the revert fails, the
/// issue is ready work (<c>tamma-auto</c>, <c>priority-critical</c>).</para>
///
/// <para><b>quarantine</b>: a <c>tamma:flaky</c> issue is filed, then an agent marks the
/// flaky test skipped with a link to it (tester/<c>manage-regression</c>) and Tamma opens
/// the quarantine pull request (<c>tamma:quarantine</c>). If that fails, the issue stays.</para>
///
/// <para>Tamma never pushes to main: every change is a pull request a person merges.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity) })]
public class CiHealthWorkflow : WorkflowBase
{
    public const string DefinitionId = "ci-health";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "CI Health";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Broken or flaky main: diagnose, file the issue, and open a revert or quarantine pull request";

        var mode = builder.WithVariable<string>("Mode", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var defaultBranch = builder.WithVariable<string>("DefaultBranch", "main").Persisted();
        var runId = builder.WithVariable<string>("RunId", "").Persisted();
        var runUrl = builder.WithVariable<string>("RunUrl", "").Persisted();
        var headSha = builder.WithVariable<string>("HeadSha", "").Persisted();
        var logTail = builder.WithVariable<string>("LogTail", "").Persisted();
        var commitsJson = builder.WithVariable<string>("CommitsJson", "").Persisted();
        var tammaMergesJson = builder.WithVariable<string>("TammaMergesJson", "").Persisted();
        var job = builder.WithVariable<string>("Job", "").Persisted();
        var flakeCount = builder.WithVariable<int>("FlakeCount", 0).Persisted();

        var diagnosisLlm = builder.WithVariable<IDictionary<string, object>?>("DiagnosisLlm", null).Persisted();
        var cause = builder.WithVariable<string>("Cause", "unknown").Persisted();
        var culpritSha = builder.WithVariable<string>("CulpritSha", "").Persisted();
        var summary = builder.WithVariable<string>("Summary", "").Persisted();
        var revertSha = builder.WithVariable<string>("RevertSha", "").Persisted();
        var revertPr = builder.WithVariable<int>("RevertPr", 0).Persisted();

        var issueNumbersJson = builder.WithVariable<string>("IssueNumbersJson", "[]").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var branchName = builder.WithVariable<string>("BranchName", "").Persisted();
        var agentSuccess = builder.WithVariable<bool>("AgentSuccess", false).Persisted();
        var agentCommit = builder.WithVariable<string>("AgentCommit", "").Persisted();
        var agentError = builder.WithVariable<string>("AgentError", "").Persisted();
        var agentCommitIsItsOwn = builder.WithVariable<bool>("AgentCommitIsItsOwn", false).Persisted();
        var headBefore = builder.WithVariable<string>("HeadBefore", "").Persisted();
        var headAfter = builder.WithVariable<string>("HeadAfter", "").Persisted();
        // Why the agent run's commit does not count (a TddTaskRun reason), or empty.
        var commitProblem = builder.WithVariable<string>("CommitProblem", "").Persisted();
        var prNumber = builder.WithVariable<int>("PrNumber", 0).Persisted();

        var init = new SetVariable
        {
            Id = "InitCiHealth",
            Name = "Init Inputs",
            Variable = mode,
            Value = new Input<object?>(ctx =>
            {
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                repository.Set(ctx, ctx.GetInput<string>("repository") ?? "");
                var b = ctx.GetInput<string>("defaultBranch");
                defaultBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                runId.Set(ctx, ctx.GetInput<string>("runId") ?? "");
                runUrl.Set(ctx, ctx.GetInput<string>("runUrl") ?? "");
                headSha.Set(ctx, ctx.GetInput<string>("headSha") ?? "");
                logTail.Set(ctx, ctx.GetInput<string>("logTail") ?? "");
                commitsJson.Set(ctx, ctx.GetInput<string>("commitsJson") ?? "");
                tammaMergesJson.Set(ctx, ctx.GetInput<string>("tammaMergesJson") ?? "");
                job.Set(ctx, ctx.GetInput<string>("job") ?? "");
                flakeCount.Set(ctx, ReadInt(ctx.GetInput<object>("flakeCount")));
                return (object)(ctx.GetInput<string>("mode") ?? CiHealthPlan.ModeBroken);
            }),
        };
        init.SetDisplayText("Init Inputs");

        var isQuarantine = new FlowDecision(ctx => mode.Get(ctx) == CiHealthPlan.ModeQuarantine)
        { Id = "IsQuarantine", Name = "Quarantine?" };
        isQuarantine.SetDisplayText("Quarantine?");

        // ── the agent run's commit ─────────────────────────────────────
        // As in tdd-cycle: a pull request is opened only for a commit this run made. The branch's
        // head is read before and after, and the run's own result must name the new head.
        ReadBranchHeadActivity ReadHead(string id, string name, Variable<string> into)
        {
            var read = new ReadBranchHeadActivity
            {
                Id = id,
                Name = name,
                Repository = new(ctx => repository.Get(ctx) ?? ""),
                BranchName = new(ctx => branchName.Get(ctx) ?? ""),
                TenantId = new(ctx => tenantId.Get(ctx)),
                Sha = new Output<string>(into),
            };
            read.SetDisplayText(name);
            return read;
        }

        // Without a starting commit a new one could not be proved: no agent run is spent.
        SetVariable<string> CheckStart(string id)
        {
            var check = new SetVariable<string>(commitProblem, ctx =>
                string.IsNullOrWhiteSpace(headBefore.Get(ctx)) ? TddTaskRun.Reason.BranchUnreadable : "") { Id = id, Name = "Check Starting Commit" };
            check.SetDisplayText("Check Starting Commit");
            return check;
        }

        SetVariable<string> CheckCommit(string id)
        {
            var check = new SetVariable<string>(commitProblem, ctx => !agentSuccess.Get(ctx) ? "" : TddTaskRun.JudgePush(
                headBefore.Get(ctx), headAfter.Get(ctx), agentCommitIsItsOwn.Get(ctx) ? agentCommit.Get(ctx) : null) ?? "") { Id = id, Name = "Check The Commit" };
            check.SetDisplayText("Check The Commit");
            return check;
        }

        FlowDecision StartKnown(string id)
        {
            var known = new FlowDecision(ctx => string.IsNullOrEmpty(commitProblem.Get(ctx))) { Id = id, Name = "Starting Commit Known?" };
            known.SetDisplayText("Starting Commit Known?");
            return known;
        }

        string WhyNoCommit(ExpressionExecutionContext ctx) => commitProblem.Get(ctx) is { Length: > 0 } problem
            ? TddTaskRun.Describe(problem) : agentError.Get(ctx) ?? "";

        // ── broken: diagnose ───────────────────────────────────────────
        var diagnose = new DispatchWorkflow
        {
            Id = "DiagnoseIncident",
            Name = "Diagnose (devops)",
            WorkflowDefinitionId = new("llm-call"),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["agentRole"] = AgentRole.Devops.ToWire(),
                ["action"] = AgentAction.DiagnoseCiFailure.ToWire(),
                ["variables"] = CiHealthPlan.DiagnosisVariables(
                    headSha.Get(ctx) ?? "", runUrl.Get(ctx), logTail.Get(ctx), commitsJson.Get(ctx)),
                ["repository"] = repository.Get(ctx) ?? "",
                ["sessionId"] = $"ci-health-{CiHealthPlan.ShortSha(headSha.Get(ctx))}",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
            }),
            WaitForCompletion = new(true),
            Result = new(diagnosisLlm),
        };
        diagnose.SetDisplayText("Diagnose (devops)");

        var parseDiagnosis = new SetVariable
        {
            Id = "ParseDiagnosis",
            Name = "Read Diagnosis",
            Variable = cause,
            Value = new Input<object?>(ctx =>
            {
                var d = ReadDiagnosis(diagnosisLlm.Get(ctx));
                culpritSha.Set(ctx, d.CulpritSha ?? "");
                summary.Set(ctx, d.Summary);
                var revert = CiHealthPlan.PickRevert(d, CiHealthPlan.ParseTammaMerges(tammaMergesJson.Get(ctx)));
                revertSha.Set(ctx, revert?.Sha ?? "");
                revertPr.Set(ctx, revert?.PrNumber ?? 0);
                return (object)d.Cause;
            }),
        };
        parseDiagnosis.SetDisplayText("Read Diagnosis");

        var emitDiagnosed = Emit("EmitDiagnosed", CiHealthEvents.Diagnosed, repository, tenantId, runId, headSha,
            detail: ctx => $"cause={cause.Get(ctx)}; culprit={culpritSha.Get(ctx)}; revertPr={revertPr.Get(ctx)}");

        var fileBroken = new CreateIssuesActivity
        {
            Id = "FileCiBrokenIssue",
            Name = "File ci-broken Issue",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            IssuesJson = new Input<string>(ctx => CiHealthPlan.BrokenIssueDraftJson(
                headSha.Get(ctx) ?? "", runUrl.Get(ctx), CurrentDiagnosis(ctx, cause, culpritSha, summary),
                revertPr.Get(ctx) > 0 ? new TammaMerge(revertSha.Get(ctx) ?? "", revertPr.Get(ctx)) : null)),
            IssueNumbersJson = new Output<string>(issueNumbersJson),
        };
        fileBroken.SetDisplayText("File ci-broken Issue");

        var readBrokenNumber = ReadIssueNumber("ReadCiBrokenIssueNumber", issueNumber, issueNumbersJson);
        var hasBrokenIssue = new FlowDecision(ctx => issueNumber.Get(ctx) > 0) { Id = "HasCiBrokenIssue", Name = "Issue Filed?" };
        hasBrokenIssue.SetDisplayText("Issue Filed?");
        var emitBrokenIssue = Emit("EmitCiBrokenIssueFiled", CiHealthEvents.IssueFiled, repository, tenantId, runId, headSha,
            issue: issueNumber, kind: CiHealthEvents.KindCiBroken);
        var emitBrokenIssueFailed = Emit("EmitCiBrokenIssueFailed", CiHealthEvents.Failed, repository, tenantId, runId, headSha,
            detail: _ => "the ci-broken issue was not filed (a create-issues event has the reason)");

        var willRevert = new FlowDecision(ctx => revertPr.Get(ctx) > 0) { Id = "WillRevert", Name = "Revert A Tamma Merge?" };
        willRevert.SetDisplayText("Revert A Tamma Merge?");

        var revertBranch = Branch("CreateRevertBranch", "Create Revert Branch", repository, defaultBranch, tenantId, issueNumber,
            ctx => $"revert {CiHealthPlan.ShortSha(revertSha.Get(ctx))}", branchName);
        var revertRun = AgentRun("RevertRun", "Revert (agent run)", AgentRole.Developer, AgentAction.RevertChange, repository, branchName, issueNumber, tenantId,
            ctx => CiHealthPlan.RevertPlanJson(new TammaMerge(revertSha.Get(ctx) ?? "", revertPr.Get(ctx)), headSha.Get(ctx) ?? ""),
            ctx => $"ci-health-revert-{CiHealthPlan.ShortSha(revertSha.Get(ctx))}",
            agentSuccess, agentCommit, agentCommitIsItsOwn, agentError);
        var revertHeadBefore = ReadHead("ReadRevertHeadBefore", "Read Branch Head (before)", headBefore);
        var revertCheckStart = CheckStart("CheckRevertStart");
        var revertStartKnown = StartKnown("RevertStartKnown");
        var revertHeadAfter = ReadHead("ReadRevertHeadAfter", "Read Branch Head (after)", headAfter);
        var revertCheckCommit = CheckCommit("CheckRevertCommit");
        var revertOk = new FlowDecision(ctx => agentSuccess.Get(ctx) && string.IsNullOrEmpty(commitProblem.Get(ctx)))
        { Id = "RevertChanged", Name = "Revert Committed?" };
        revertOk.SetDisplayText("Revert Committed?");
        var revertPrNode = PullRequest("OpenRevertPr", "Open Revert PR", repository, branchName, defaultBranch, tenantId, issueNumber,
            ctx => $"Revert #{revertPr.Get(ctx)} to fix CI on main",
            ctx => CiHealthPlan.RevertPrBody(new TammaMerge(revertSha.Get(ctx) ?? "", revertPr.Get(ctx)), headSha.Get(ctx) ?? "",
                issueNumber.Get(ctx), CurrentDiagnosis(ctx, cause, culpritSha, summary)),
            labelsJson: $"[\"{CiHealthLabels.CiBroken}\"]", prNumber);
        var emitRevert = Emit("EmitRevertProposed", CiHealthEvents.RevertProposed, repository, tenantId, runId, headSha,
            issue: issueNumber, pr: prNumber, detail: ctx => $"reverts #{revertPr.Get(ctx)} ({revertSha.Get(ctx)})");

        // The revert did not happen: the issue becomes ready work at top priority.
        var makeReady = new UpdateIssueStatusActivity
        {
            Id = "MakeCiBrokenIssueReady",
            Name = "Make Issue Ready",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Message = new Input<string>(_ =>
                "Tamma could not open the revert pull request, so this issue is now ready work for the normal cycle."),
            AddLabels = new Input<string[]?>(_ => CiHealthLabels.Ready.ToArray()),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        makeReady.SetDisplayText("Make Issue Ready");
        var emitRevertFailed = Emit("EmitRevertFailed", CiHealthEvents.Failed, repository, tenantId, runId, headSha,
            issue: issueNumber, detail: ctx => $"revert not opened: {WhyNoCommit(ctx)}");

        // ── quarantine ─────────────────────────────────────────────────
        var fileFlaky = new CreateIssuesActivity
        {
            Id = "FileFlakyIssue",
            Name = "File flaky Issue",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            IssuesJson = new Input<string>(ctx => CiHealthPlan.FlakyIssueDraftJson(job.Get(ctx) ?? "", flakeCount.Get(ctx), runUrl.Get(ctx))),
            IssueNumbersJson = new Output<string>(issueNumbersJson),
        };
        fileFlaky.SetDisplayText("File flaky Issue");
        var readFlakyNumber = ReadIssueNumber("ReadFlakyIssueNumber", issueNumber, issueNumbersJson);
        var hasFlakyIssue = new FlowDecision(ctx => issueNumber.Get(ctx) > 0) { Id = "HasFlakyIssue", Name = "Issue Filed?" };
        hasFlakyIssue.SetDisplayText("Issue Filed?");
        var emitFlakyIssue = Emit("EmitFlakyIssueFiled", CiHealthEvents.IssueFiled, repository, tenantId, runId, null,
            issue: issueNumber, kind: CiHealthEvents.KindFlaky, job: job);

        var quarantineBranch = Branch("CreateQuarantineBranch", "Create Quarantine Branch", repository, defaultBranch, tenantId, issueNumber,
            ctx => $"quarantine {job.Get(ctx)}", branchName);
        var quarantineRun = AgentRun("QuarantineRun", "Quarantine Test (agent run)", AgentRole.Tester, AgentAction.QuarantineTest, repository, branchName, issueNumber, tenantId,
            ctx => CiHealthPlan.QuarantinePlanJson(job.Get(ctx) ?? "", issueNumber.Get(ctx), logTail.Get(ctx)),
            ctx => $"ci-health-quarantine-{issueNumber.Get(ctx)}",
            agentSuccess, agentCommit, agentCommitIsItsOwn, agentError);
        var quarantineHeadBefore = ReadHead("ReadQuarantineHeadBefore", "Read Branch Head (before)", headBefore);
        var quarantineCheckStart = CheckStart("CheckQuarantineStart");
        var quarantineStartKnown = StartKnown("QuarantineStartKnown");
        var quarantineHeadAfter = ReadHead("ReadQuarantineHeadAfter", "Read Branch Head (after)", headAfter);
        var quarantineCheckCommit = CheckCommit("CheckQuarantineCommit");
        var quarantineOk = new FlowDecision(ctx => agentSuccess.Get(ctx) && string.IsNullOrEmpty(commitProblem.Get(ctx)))
        { Id = "QuarantineChanged", Name = "Quarantine Committed?" };
        quarantineOk.SetDisplayText("Quarantine Committed?");
        var quarantinePr = PullRequest("OpenQuarantinePr", "Open Quarantine PR", repository, branchName, defaultBranch, tenantId, issueNumber,
            ctx => $"Quarantine flaky test in {job.Get(ctx)}",
            ctx => CiHealthPlan.QuarantinePrBody(job.Get(ctx) ?? "", issueNumber.Get(ctx)),
            labelsJson: $"[\"{CiHealthLabels.Quarantine}\"]", prNumber);
        var emitQuarantined = Emit("EmitTestQuarantined", CiHealthEvents.TestQuarantined, repository, tenantId, runId, null,
            issue: issueNumber, pr: prNumber, job: job);
        var emitQuarantineFailed = Emit("EmitQuarantineFailed", CiHealthEvents.Failed, repository, tenantId, runId, null,
            issue: issueNumber, job: job, detail: ctx => $"quarantine pull request not opened; the flaky issue stays. {WhyNoCommit(ctx)}");

        var flowchart = new Flowchart
        {
            Id = "CiHealthFlowchart",
            Start = init,
            Activities =
            {
                init, isQuarantine,
                diagnose, parseDiagnosis, emitDiagnosed, fileBroken, readBrokenNumber, hasBrokenIssue, emitBrokenIssue,
                emitBrokenIssueFailed, willRevert, revertBranch, revertHeadBefore, revertCheckStart,
                revertStartKnown, revertRun, revertHeadAfter, revertCheckCommit, revertOk, revertPrNode, emitRevert, makeReady,
                emitRevertFailed,
                fileFlaky, readFlakyNumber, hasFlakyIssue, emitFlakyIssue, quarantineBranch, quarantineHeadBefore,
                quarantineCheckStart, quarantineStartKnown, quarantineRun, quarantineHeadAfter, quarantineCheckCommit, quarantineOk,
                quarantinePr, emitQuarantined, emitQuarantineFailed,
            },
            Connections =
            {
                Connect(init, isQuarantine),
                ConnectOutcome(isQuarantine, "False", diagnose),
                ConnectOutcome(isQuarantine, "True", fileFlaky),

                // broken
                Connect(diagnose, parseDiagnosis),
                Connect(parseDiagnosis, emitDiagnosed),
                Connect(emitDiagnosed, fileBroken),
                ConnectOutcome(fileBroken, "Success", readBrokenNumber),
                ConnectOutcome(fileBroken, "Failure", readBrokenNumber),
                Connect(readBrokenNumber, hasBrokenIssue),
                ConnectOutcome(hasBrokenIssue, "True", emitBrokenIssue),
                ConnectOutcome(hasBrokenIssue, "False", emitBrokenIssueFailed),
                Connect(emitBrokenIssue, willRevert),
                ConnectOutcome(willRevert, "True", revertBranch),
                ConnectOutcome(revertBranch, "Created", revertHeadBefore),
                Connect(revertHeadBefore, revertCheckStart),
                Connect(revertCheckStart, revertStartKnown),
                ConnectOutcome(revertStartKnown, "True", revertRun),
                ConnectOutcome(revertStartKnown, "False", makeReady),
                ConnectOutcome(revertBranch, "Error", makeReady),
                ConnectOutcome(revertRun, WaitForAgentRunActivity.OutcomeReceived, revertHeadAfter),
                Connect(revertHeadAfter, revertCheckCommit),
                Connect(revertCheckCommit, revertOk),
                ConnectOutcome(revertRun, WaitForAgentRunActivity.OutcomeTimeout, makeReady),
                ConnectOutcome(revertRun, WaitForAgentRunActivity.OutcomeFailed, makeReady),
                ConnectOutcome(revertOk, "True", revertPrNode),
                ConnectOutcome(revertOk, "False", makeReady),
                ConnectOutcome(revertPrNode, "Created", emitRevert),
                ConnectOutcome(revertPrNode, "Updated", emitRevert),
                ConnectOutcome(revertPrNode, "Error", makeReady),
                ConnectOutcome(makeReady, "Updated", emitRevertFailed),
                ConnectOutcome(makeReady, "Failed", emitRevertFailed),

                // quarantine
                ConnectOutcome(fileFlaky, "Success", readFlakyNumber),
                ConnectOutcome(fileFlaky, "Failure", readFlakyNumber),
                Connect(readFlakyNumber, hasFlakyIssue),
                ConnectOutcome(hasFlakyIssue, "True", emitFlakyIssue),
                ConnectOutcome(hasFlakyIssue, "False", emitQuarantineFailed),
                Connect(emitFlakyIssue, quarantineBranch),
                ConnectOutcome(quarantineBranch, "Created", quarantineHeadBefore),
                Connect(quarantineHeadBefore, quarantineCheckStart),
                Connect(quarantineCheckStart, quarantineStartKnown),
                ConnectOutcome(quarantineStartKnown, "True", quarantineRun),
                ConnectOutcome(quarantineStartKnown, "False", emitQuarantineFailed),
                ConnectOutcome(quarantineBranch, "Error", emitQuarantineFailed),
                ConnectOutcome(quarantineRun, WaitForAgentRunActivity.OutcomeReceived, quarantineHeadAfter),
                Connect(quarantineHeadAfter, quarantineCheckCommit),
                Connect(quarantineCheckCommit, quarantineOk),
                ConnectOutcome(quarantineRun, WaitForAgentRunActivity.OutcomeTimeout, emitQuarantineFailed),
                ConnectOutcome(quarantineRun, WaitForAgentRunActivity.OutcomeFailed, emitQuarantineFailed),
                ConnectOutcome(quarantineOk, "True", quarantinePr),
                ConnectOutcome(quarantineOk, "False", emitQuarantineFailed),
                ConnectOutcome(quarantinePr, "Created", emitQuarantined),
                ConnectOutcome(quarantinePr, "Updated", emitQuarantined),
                ConnectOutcome(quarantinePr, "Error", emitQuarantineFailed),
            },
        };
        FlowJoins.WaitAny(flowchart,
            readBrokenNumber, makeReady, emitRevert, emitRevertFailed,
            readFlakyNumber, emitQuarantineFailed, emitQuarantined);
        builder.Root = flowchart;
    }

    /// <summary>The diagnosis from the llm-call result. A failed or unreadable call is <see cref="CiDiagnosis.NotDiagnosed"/>.</summary>
    public static CiDiagnosis ReadDiagnosis(IDictionary<string, object>? result)
    {
        if (result is null || !result.TryGetValue("success", out var s) || !ResumeInput.AsBool(s)) return CiDiagnosis.NotDiagnosed;
        var text = result.TryGetValue("llmResponse", out var r) ? r?.ToString() : null;
        return CiHealthPlan.ParseDiagnosis(text);
    }

    private static CiDiagnosis CurrentDiagnosis(
        ExpressionExecutionContext ctx, Variable<string> cause, Variable<string> culprit, Variable<string> summary)
        => new(cause.Get(ctx) ?? "unknown",
            string.IsNullOrEmpty(culprit.Get(ctx)) ? null : culprit.Get(ctx),
            summary.Get(ctx) ?? "");

    private static int ReadInt(object? value) => value switch
    {
        int i => i,
        long l => (int)l,
        string s when int.TryParse(s, out var n) => n,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } e when e.TryGetInt32(out var n) => n,
        _ => 0,
    };

    private static SetVariable ReadIssueNumber(string id, Variable<int> issueNumber, Variable<string> issueNumbersJson)
    {
        var node = new SetVariable
        {
            Id = id,
            Name = "Read Issue Number",
            Variable = issueNumber,
            Value = new Input<object?>(ctx => (object)CiHealthPlan.FirstIssueNumber(issueNumbersJson.Get(ctx))),
        };
        node.SetDisplayText("Read Issue Number");
        return node;
    }

    private static EmitCiHealthEventActivity Emit(
        string id, string type, Variable<string> repository, Variable<string> tenantId, Variable<string> runId,
        Variable<string>? sha, Variable<int>? issue = null, string? kind = null, Variable<int>? pr = null,
        Variable<string>? job = null, Func<ExpressionExecutionContext, string?>? detail = null)
    {
        var node = new EmitCiHealthEventActivity
        {
            Id = id,
            Name = $"Emit {type}",
            EventType = new Input<string>(type),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            RunId = new Input<string?>(ctx => runId.Get(ctx)),
            Sha = new Input<string?>(ctx => sha?.Get(ctx)),
            Job = new Input<string?>(ctx => job?.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issue?.Get(ctx) ?? 0),
            Kind = new Input<string?>(kind),
            PrNumber = new Input<int>(ctx => pr?.Get(ctx) ?? 0),
            Detail = new Input<string?>(ctx => detail?.Invoke(ctx)),
        };
        node.SetDisplayText($"Emit {type}");
        return node;
    }

    private static CreateBranchActivity Branch(
        string id, string name, Variable<string> repository, Variable<string> baseBranch, Variable<string> tenantId,
        Variable<int> issueNumber, Func<ExpressionExecutionContext, string> title, Variable<string> branchName)
    {
        var node = new CreateBranchActivity
        {
            Id = id,
            Name = name,
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(title),
            BaseBranch = new Input<string>(ctx => baseBranch.Get(ctx) ?? "main"),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            BranchName = new Output<string?>(branchName),
        };
        node.SetDisplayText(name);
        return node;
    }

    private static WaitForAgentRunActivity AgentRun(
        string id, string name, AgentRole role, AgentAction action,
        Variable<string> repository, Variable<string> branchName, Variable<int> issueNumber,
        Variable<string> tenantId, Func<ExpressionExecutionContext, string> planJson, Func<ExpressionExecutionContext, string> sessionId,
        Variable<bool> success, Variable<string> commitSha, Variable<bool> commitIsItsOwn, Variable<string> error)
    {
        var node = new WaitForAgentRunActivity
        {
            Id = id,
            Name = name,
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(_ => ""),
            Task = new Input<string>("implement"),
            Role = new Input<string?>(role.ToWire()),
            Action = new Input<string?>(action.ToWire()),
            PlanJson = new Input<string>(planJson),
            SessionId = new Input<string>(sessionId),
            AgentProvider = new Input<string>("claude-code"),
            TimeoutMinutes = new Input<int>(30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(success),
            CommitSha = new Output<string>(commitSha),
            CommitShaFromResult = new Output<bool>(commitIsItsOwn),
            ErrorMessage = new Output<string?>(error),
        };
        node.SetDisplayText(name);
        return node;
    }

    private static CreatePullRequestActivity PullRequest(
        string id, string name, Variable<string> repository, Variable<string> branchName, Variable<string> baseBranch,
        Variable<string> tenantId, Variable<int> issueNumber, Func<ExpressionExecutionContext, string> title,
        Func<ExpressionExecutionContext, string> body, string labelsJson, Variable<int> prNumber)
    {
        var node = new CreatePullRequestActivity
        {
            Id = id,
            Name = name,
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            BranchName = new Input<string>(ctx => branchName.Get(ctx) ?? ""),
            BaseBranch = new Input<string>(ctx => baseBranch.Get(ctx) ?? "main"),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(title),
            AiBody = new Input<string?>(ctx => body(ctx)),
            Draft = new Input<bool>(false),
            IssueLabelsJson = new Input<string?>(labelsJson),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            PrNumber = new Output<int>(prNumber),
        };
        node.SetDisplayText(name);
        return node;
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
