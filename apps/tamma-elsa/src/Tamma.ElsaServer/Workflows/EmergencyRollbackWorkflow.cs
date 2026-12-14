using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.IncidentStrategies;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime.Activities;
using Tamma.Activities.ADL;
using Tamma.Activities.Policy;
using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Deploy;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// <c>emergency-rollback</c> (Story 41-31) — rolls production back to the last known-good release
/// when a release that already shipped turns out to be bad. No deploy has to be in flight and no
/// merge commit or pull request is needed: <c>deployment-pipeline</c>'s own rollback only undoes
/// a production deploy that failed in the same run.
///
/// <para>Started by a tenant owner/admin (<c>POST /api/workflows/definitions/emergency-rollback/start</c>)
/// or dispatched by another workflow (incident response, 41-22). Inputs: <c>repository</c>,
/// <c>tenantId</c>, <c>reason</c>, optional <c>targetRef</c> (roll back to this commit),
/// <c>badRef</c> (the release being rolled back; default the one running in production),
/// <c>requireApproval</c> (default true), <c>correlationId</c>.</para>
///
/// <list type="number">
///   <item><b>Target.</b> Given, or found in the deploy history (the DCB stream): the last
///     production deploy that succeeded before the bad one. None found, or the history cannot be
///     read → ends <c>no_known_good_release</c> / <c>failed</c> with a loud
///     <c>DEPLOY.ROLLBACK.TARGET_UNRESOLVED</c>. It never rolls back to a guess.</item>
///   <item><b>Gate.</b> The action gate for <c>effect:deploy.rollback</c> (level 95). Denied → ends
///     <c>denied</c>. Otherwise a person approves unless the caller turned the approval off AND the
///     gate automates. The wait is bounded (<see cref="WaitForRollbackApprovalActivity"/>): reject →
///     <c>rejected</c>; no answer in time → <c>approval_timed_out</c>. Nothing runs on any of these.</item>
///   <item><b>Rollback.</b> The mediated <c>(devops, rollback)</c> <c>llm-call</c> with the target,
///     parsed fail-closed (success only on an explicit <c>status: "success"</c>) → <c>rolled_back</c>
///     or <c>failed</c>.</item>
/// </list>
///
/// <para>Events reuse <c>DEPLOY.ROLLBACK.*</c> with <c>source = standalone</c> in the data, so
/// deploy dashboards see this path with no change. Not a document producer: the record of the
/// decision is the event trail (and 41-22's postmortem).</para>
///
/// <para>Like the pipeline's rollback, the work itself runs inside the agent's tool loop, which
/// Epic 42 (42-8b) has yet to govern.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForRollbackApprovalActivity) })]
public class EmergencyRollbackWorkflow : WorkflowBase
{
    public const string DefinitionId = EmergencyRollback.DefinitionId;

    /// <summary>The action the gate asks about (already in the catalog at level 95).</summary>
    public static readonly string RollbackActionKey = "effect:" + ExternalEffect.DeployRollback.ToWire();

    /// <summary>The status until a terminal sets one: a fault never reads as a rollback.</summary>
    public const string DefaultStatus = EmergencyRollback.Status.Failed;

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Emergency Rollback";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Roll production back to the last known-good release: find it in the deploy history, ask a person, then run the devops rollback";
        builder.WorkflowOptions.IncidentStrategyType = typeof(ContinueWithIncidentsStrategy);

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        // Named TenantId so the engine event drain stamps the events on the tenant.
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var reason = builder.WithVariable<string>("Reason", "").Persisted();
        var correlationId = builder.WithVariable<string>("CorrelationId", "").Persisted();
        var requireApproval = builder.WithVariable<bool>("RequireApproval", true).Persisted();
        var targetRef = builder.WithVariable<string>("TargetRef", "").Persisted();
        var targetTag = builder.WithVariable<string>("TargetTag", "").Persisted();
        var fromRef = builder.WithVariable<string>("FromRef", "").Persisted();
        var resolveOutcome = builder.WithVariable<string>("ResolveOutcome", "").Persisted();
        var resolveReason = builder.WithVariable<string>("ResolveReason", "").Persisted();
        var gateOutcome = builder.WithVariable<string>("GateOutcome", "").Persisted();
        var gateEnforced = builder.WithVariable<bool>("GateEnforced", true).Persisted();
        var gateReason = builder.WithVariable<string>("GateReason", "").Persisted();
        var decision = builder.WithVariable<string>("Decision", "").Persisted();
        var approver = builder.WithVariable<string>("Approver", "").Persisted();
        var feedback = builder.WithVariable<string>("Feedback", "").Persisted();
        var rejectReason = builder.WithVariable<string>("RejectReason", "").Persisted();
        var rollbackStatus = builder.WithVariable<string>("RollbackStatus", "").Persisted();
        var rollbackError = builder.WithVariable<string>("RollbackError", "").Persisted();
        var llmResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var status = builder.WithVariable<string>("Status", DefaultStatus).Persisted();

        var defaultOutcome = new SetOutput { Id = "DefaultOutcome", OutputName = new("status"), OutputValue = new(_ => (object)DefaultStatus) };
        defaultOutcome.SetDisplayText("Default Status = failed");

        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs", Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                tenantId.Set(ctx, Tamma.Activities.Core.TenantRunScope.Require(ReleaseWorkflow.ReadString(ctx.GetInput<object?>("tenantId"))).ToString("D"));
                reason.Set(ctx, EmergencyRollback.CleanReason(ReleaseWorkflow.ReadString(ctx.GetInput<object?>("reason"))));
                targetRef.Set(ctx, ReleaseWorkflow.ReadString(ctx.GetInput<object?>("targetRef")).Trim());
                fromRef.Set(ctx, ReleaseWorkflow.ReadString(ctx.GetInput<object?>("badRef")));
                requireApproval.Set(ctx, EmergencyRollback.ReadRequireApproval(ctx.GetInput<object?>("requireApproval")));
                var corr = ReleaseWorkflow.ReadString(ctx.GetInput<object?>("correlationId"));
                correlationId.Set(ctx, corr.Length > 0 ? corr : ctx.GetWorkflowExecutionContext().Id);
                return (object)ReleaseWorkflow.ReadString(ctx.GetInput<object?>("repository"));
            }),
        };
        readInputs.SetDisplayText("Read Inputs");

        EmitDeploymentEventActivity Emit(string id, string type, Func<Elsa.Expressions.Models.ExpressionExecutionContext, Dictionary<string, object?>> extra)
        {
            var e = new EmitDeploymentEventActivity
            {
                Id = id, Name = "Emit " + type,
                EventType = new Input<string>(_ => type),
                IssueNumber = new Input<int>(0),
                Repository = new Input<string?>(ctx => repository.Get(ctx)),
                // Like the pipeline's rollback events: mergeSha is the release being rolled back.
                MergeSha = new Input<string?>(ctx => fromRef.Get(ctx)),
                Stage = new Input<string?>(RollbackTarget.ProductionStage),
                TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
                DataJson = new Input<string?>(ctx =>
                {
                    var data = new Dictionary<string, object?>
                    {
                        ["source"] = RollbackTarget.SourceStandalone,
                        ["reason"] = reason.Get(ctx),
                        ["targetRef"] = targetRef.Get(ctx),
                        ["targetTag"] = targetTag.Get(ctx),
                        ["correlationId"] = correlationId.Get(ctx),
                    };
                    foreach (var (k, v) in extra(ctx)) data[k] = v;
                    return JsonSerializer.Serialize(data);
                }),
            };
            e.SetDisplayText("Emit " + type);
            return e;
        }

        // ── 1. Target ──
        // The target goes into a tool-enabled prompt: a value that is not a commit SHA or tag
        // name ends the run here, before the gate, the approval or the rollback.
        var targetRefValid = new FlowDecision(ctx => EmergencyRollback.IsValidTargetRef(targetRef.Get(ctx)))
        { Id = "TargetRefValid", Name = "Target Is A Ref?" };
        targetRefValid.SetDisplayText("Target Is A Ref?");
        var setInvalidTarget = Assign(rejectReason,
            _ => "targetRef is not a commit SHA or tag name; nothing was rolled back", "SetInvalidTarget", "Target Not A Ref");
        var setInvalidTargetStatus = Assign(status, _ => EmergencyRollback.Status.Failed, "SetInvalidTargetStatus", "Status = failed");

        var hasExplicitTarget = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(targetRef.Get(ctx)))
        { Id = "HasExplicitTarget", Name = "Target Given?" };
        hasExplicitTarget.SetDisplayText("Target Given?");

        var emitExplicitTarget = Emit("EmitExplicitTarget", DeployEvents.RollbackTargetResolved, _ => new()
        {
            ["outcome"] = RollbackTarget.OutcomeResolved,
            ["explicit"] = true,
        });

        var resolveTarget = new ResolveLastKnownGoodReleaseActivity
        {
            Id = "ResolveTarget", Name = "Find Last Known-Good Release",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            BadRef = new Input<string?>(ctx => fromRef.Get(ctx)),
            Mode = new Input<string>(ResolveLastKnownGoodReleaseActivity.ModeLeaveLive),
            Source = new Input<string>(RollbackTarget.SourceStandalone),
            Outcome = new Output<string>(resolveOutcome),
            TargetRef = new Output<string>(targetRef),
            TargetTag = new Output<string>(targetTag),
            FromRef = new Output<string>(fromRef),
            Reason = new Output<string>(resolveReason),
        };
        resolveTarget.SetDisplayText("Find Last Known-Good Release");

        var targetResolved = new FlowDecision(ctx =>
            resolveOutcome.Get(ctx) == RollbackTarget.OutcomeResolved && !string.IsNullOrWhiteSpace(targetRef.Get(ctx)))
        { Id = "TargetResolved", Name = "Target Found?" };
        targetResolved.SetDisplayText("Target Found?");
        var setNoTarget = Assign(status, ctx => EmergencyRollback.StatusForUnresolved(resolveOutcome.Get(ctx)), "SetNoTarget", "Status = no target");

        // ── 2. Gate ──
        var checkGate = new CheckActionGateActivity
        {
            Id = "CheckRollbackGate", Name = "Check Rollback Gate",
            ActionKey = new Input<string>(RollbackActionKey),
            Role = new Input<string?>(AgentRole.Devops.ToWire()),
            Operation = new Input<string?>(DefinitionId),
            Target = new Input<string?>(ctx => $"{repository.Get(ctx)}@{targetRef.Get(ctx)}"),
            CorrelationId = new Input<string?>(ctx => correlationId.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Output<string?>(gateOutcome),
            Enforced = new Output<bool>(gateEnforced),
            Reason = new Output<string?>(gateReason),
        };
        checkGate.SetDisplayText("Check Rollback Gate");

        // An unreadable gate is not a grant (the pipeline's fail-closed reading).
        var needsApproval = new FlowDecision(ctx => EmergencyRollback.NeedsApproval(
            requireApproval.Get(ctx),
            DeploymentPipelineWorkflow.ProductionGateAutomates(gateEnforced.Get(ctx), gateOutcome.Get(ctx))))
        { Id = "NeedsApproval", Name = "Person Must Approve?" };
        needsApproval.SetDisplayText("Person Must Approve?");

        var setGateDenied = Assign(rejectReason,
            ctx => "refused by the action gate" + (string.IsNullOrWhiteSpace(gateReason.Get(ctx)) ? "" : ": " + gateReason.Get(ctx)!.Trim()),
            "SetGateDenied", "Gate Denied");
        var setDeniedStatus = Assign(status, _ => EmergencyRollback.Status.Denied, "SetDeniedStatus", "Status = denied");

        var emitApprovalRequested = Emit("EmitApprovalRequested", DeployEvents.RollbackApprovalRequested, ctx => new()
        {
            ["approvalId"] = ctx.GetWorkflowExecutionContext().Id,
            ["gateOutcome"] = gateOutcome.Get(ctx),
            ["resumeWith"] = new[] { WaitForRollbackApprovalActivity.DecisionApprove, WaitForRollbackApprovalActivity.DecisionReject },
        });

        var waitApproval = new WaitForRollbackApprovalActivity
        {
            Id = "WaitRollbackApproval", Name = "Wait For A Person",
            ApprovalId = new Input<string>(ctx => ctx.GetWorkflowExecutionContext().Id),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Decision = new Output<string?>(decision),
            Approver = new Output<string?>(approver),
            Feedback = new Output<string?>(feedback),
        };
        waitApproval.SetDisplayText("Wait For A Person");

        var emitApproved = Emit("EmitRollbackApproved", DeployEvents.RollbackApproved, ctx => new()
        {
            ["approver"] = approver.Get(ctx),
            ["feedback"] = feedback.Get(ctx),
        });
        var setRejected = Assign(rejectReason, _ => "rejected by a person", "SetRejected", "Rejected");
        var setRejectedStatus = Assign(status, _ => EmergencyRollback.Status.Rejected, "SetRejectedStatus", "Status = rejected");
        var setTimedOut = Assign(rejectReason, _ => "nobody approved the rollback in time", "SetApprovalTimedOut", "Approval Timed Out");
        var setTimedOutStatus = Assign(status, _ => EmergencyRollback.Status.ApprovalTimedOut, "SetTimedOutStatus", "Status = approval timed out");

        var emitRejected = Emit("EmitRollbackRejected", DeployEvents.RollbackRejected, ctx => new()
        {
            ["status"] = status.Get(ctx),
            ["reason"] = rejectReason.Get(ctx),
            ["decision"] = decision.Get(ctx),
            ["approver"] = approver.Get(ctx),
            ["feedback"] = feedback.Get(ctx),
            ["gateOutcome"] = gateOutcome.Get(ctx),
        });

        // ── 3. Rollback ──
        var emitStarted = Emit("EmitRollbackStarted", DeployEvents.RollbackStarted, _ => new() { ["status"] = "started" });
        var rollbackCall = new DispatchWorkflow
        {
            Id = "RollbackProd", Name = "Rollback Prod (devops/rollback)",
            WorkflowDefinitionId = new("llm-call"),
            Input = new(ctx => BuildRollbackDispatchInput(
                tenantId.Get(ctx) ?? "", repository.Get(ctx) ?? "", fromRef.Get(ctx) ?? "",
                targetRef.Get(ctx) ?? "", targetTag.Get(ctx) ?? "", reason.Get(ctx) ?? "")),
            WaitForCompletion = new(true),
            Result = new(llmResult),
        };
        rollbackCall.SetDisplayText("Rollback Prod (devops/rollback)");

        var extractRollback = new SetVariable
        {
            Id = "ExtractRollback", Name = "Extract Rollback Result", Variable = rollbackStatus,
            Value = new Input<object?>(ctx =>
            {
                var (s, error) = DeploymentPipelineWorkflow.ParseStageStatus(llmResult.Get(ctx));
                rollbackError.Set(ctx, error);
                return (object)s;
            }),
        };
        extractRollback.SetDisplayText("Extract Rollback Result");
        var rollbackOk = new FlowDecision(ctx => rollbackStatus.Get(ctx) == "success") { Id = "RollbackOk", Name = "Rollback OK?" };
        rollbackOk.SetDisplayText("Rollback OK?");
        var emitSuccess = Emit("EmitRollbackSuccess", DeployEvents.RollbackSuccess, _ => new() { ["status"] = "success" });
        var emitFailed = Emit("EmitRollbackFailed", DeployEvents.RollbackFailed, ctx => new()
        {
            ["status"] = "failed",
            ["error"] = rollbackError.Get(ctx),
        });
        var setRolledBack = Assign(status, _ => EmergencyRollback.Status.RolledBack, "SetRolledBack", "Status = rolled back");
        var setRollbackFailed = Assign(status, _ => EmergencyRollback.Status.Failed, "SetRollbackFailed", "Status = failed");

        // ── Output ──
        var output = new Sequence
        {
            Id = "OutputResult", Name = "Output Result",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutputStatus", OutputName = new("status"), OutputValue = new(ctx => (object)(status.Get(ctx) ?? DefaultStatus)) }, "Output status"),
                WithLabel(new SetOutput { Id = "OutputTargetRef", OutputName = new("targetRef"), OutputValue = new(ctx => (object)(targetRef.Get(ctx) ?? "")) }, "Output targetRef"),
                WithLabel(new SetOutput { Id = "OutputTargetTag", OutputName = new("targetTag"), OutputValue = new(ctx => (object)(targetTag.Get(ctx) ?? "")) }, "Output targetTag"),
                WithLabel(new SetOutput { Id = "OutputFromRef", OutputName = new("fromRef"), OutputValue = new(ctx => (object)(fromRef.Get(ctx) ?? "")) }, "Output fromRef"),
                WithLabel(new SetOutput
                {
                    Id = "OutputReason", OutputName = new("reason"),
                    OutputValue = new(ctx => (object)FirstNonEmpty(rejectReason.Get(ctx), resolveReason.Get(ctx), rollbackError.Get(ctx))),
                }, "Output reason"),
            },
        };
        output.SetDisplayText("Output Result");

        var flowchart = new Flowchart
        {
            Id = "EmergencyRollbackFlowchart", Name = "Emergency Rollback Flowchart",
            Start = defaultOutcome,
            Activities =
            {
                defaultOutcome, readInputs,
                targetRefValid, setInvalidTarget, setInvalidTargetStatus,
                hasExplicitTarget, emitExplicitTarget, resolveTarget, targetResolved, setNoTarget,
                checkGate, needsApproval, setGateDenied, setDeniedStatus,
                emitApprovalRequested, waitApproval, emitApproved,
                setRejected, setRejectedStatus, setTimedOut, setTimedOutStatus, emitRejected,
                emitStarted, rollbackCall, extractRollback, rollbackOk, emitSuccess, emitFailed, setRolledBack, setRollbackFailed,
                output,
            },
            Connections =
            {
                Connect(defaultOutcome, readInputs),
                Connect(readInputs, targetRefValid),
                ConnectOutcome(targetRefValid, "True", hasExplicitTarget),
                ConnectOutcome(targetRefValid, "False", setInvalidTarget),
                Connect(setInvalidTarget, setInvalidTargetStatus),
                Connect(setInvalidTargetStatus, output),

                ConnectOutcome(hasExplicitTarget, "True", emitExplicitTarget),
                Connect(emitExplicitTarget, checkGate),
                ConnectOutcome(hasExplicitTarget, "False", resolveTarget),
                ConnectOutcome(resolveTarget, ResolveLastKnownGoodReleaseActivity.OutcomeDone, targetResolved),
                ConnectOutcome(targetResolved, "True", checkGate),
                ConnectOutcome(targetResolved, "False", setNoTarget),
                Connect(setNoTarget, output),

                ConnectOutcome(checkGate, CheckActionGateActivity.EdgeAutomated, needsApproval),
                ConnectOutcome(checkGate, CheckActionGateActivity.EdgeRequiresHuman, needsApproval),
                ConnectOutcome(checkGate, CheckActionGateActivity.EdgeDenied, setGateDenied),
                Connect(setGateDenied, setDeniedStatus),
                Connect(setDeniedStatus, emitRejected),

                ConnectOutcome(needsApproval, "True", emitApprovalRequested),
                Connect(emitApprovalRequested, waitApproval),
                ConnectOutcome(waitApproval, WaitForRollbackApprovalActivity.OutcomeApprove, emitApproved),
                ConnectOutcome(waitApproval, WaitForRollbackApprovalActivity.OutcomeReject, setRejected),
                ConnectOutcome(waitApproval, WaitForRollbackApprovalActivity.OutcomeTimedOut, setTimedOut),
                Connect(setRejected, setRejectedStatus),
                Connect(setRejectedStatus, emitRejected),
                Connect(setTimedOut, setTimedOutStatus),
                Connect(setTimedOutStatus, emitRejected),
                Connect(emitRejected, output),

                Connect(emitApproved, emitStarted),
                ConnectOutcome(needsApproval, "False", emitStarted),
                Connect(emitStarted, rollbackCall),
                Connect(rollbackCall, extractRollback),
                Connect(extractRollback, rollbackOk),
                ConnectOutcome(rollbackOk, "True", emitSuccess),
                Connect(emitSuccess, setRolledBack),
                Connect(setRolledBack, output),
                ConnectOutcome(rollbackOk, "False", emitFailed),
                Connect(emitFailed, setRollbackFailed),
                Connect(setRollbackFailed, output),
            },
        };

        // Explicit joins where mutually exclusive branches meet (Elsa 3.5's implicit join would
        // wait for branches that never run).
        FlowJoins.WaitAny(flowchart, checkGate, emitRejected, emitStarted, output);
        builder.Root = flowchart;
    }

    /// <summary>The <c>llm-call</c> input for the <c>(devops, rollback)</c> cell. Same shape as the
    /// pipeline's rollback dispatch, plus the resolved target and the reason.</summary>
    public static Dictionary<string, object> BuildRollbackDispatchInput(
        string tenantId, string repository, string fromRef, string targetRef, string targetTag, string reason)
        => new()
        {
            ["role"] = AgentRole.Devops.ToWire(),
            ["action"] = AgentAction.Rollback.ToWire(),
            ["tenantId"] = tenantId,
            ["variables"] = new Dictionary<string, object>
            {
                ["stage"] = RollbackTarget.ProductionStage,
                ["operation"] = "rollback",
                ["repository"] = repository,
                ["mergeSha"] = fromRef,
                ["targetRef"] = targetRef,
                ["targetTag"] = targetTag,
                ["reason"] = reason,
                ["issueNumber"] = 0,
                ["branchName"] = "",
                ["completedStages"] = "[]",
            },
            ["enableTools"] = true,
        };

    private static string FirstNonEmpty(params string?[] values)
        => values.FirstOrDefault(v => !string.IsNullOrWhiteSpace(v)) ?? "";

    private static SetVariable Assign<T>(Variable<T> variable, Func<Elsa.Expressions.Models.ExpressionExecutionContext, T> value, string id, string name)
    {
        var a = new SetVariable { Id = id, Name = name, Variable = variable, Value = new Input<object?>(ctx => (object?)value(ctx)) };
        a.SetDisplayText(name);
        return a;
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
