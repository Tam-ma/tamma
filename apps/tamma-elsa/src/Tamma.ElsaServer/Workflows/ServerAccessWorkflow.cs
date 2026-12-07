using Elsa.Expressions.Models;
using Elsa.Extensions;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Activities.Flowchart.Models;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows;
using Tamma.Activities.ADL;
using Tamma.Activities.Access;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Policy;
using Tamma.Api.Services.Agents;
using Tamma.Core.Access;
using Tamma.Core.Actions;
using Tamma.Core.CiHealth;
using Tamma.Core.Debugging;
using Tamma.Core.Documents.Resume;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Gives one task a short shell session on a server (definition <c>server-access</c>). The
/// agent asks for the host, purpose, mode and duration it needs. Gates come from the
/// environment access table (<see cref="AccessTable"/>): local and dev may open alone when
/// the autonomy gate (<c>effect:shell.open</c>) also automates; qa, staging and prod wait for
/// a tenant owner or admin. Write mode is never offered on staging or prod: changes there go
/// through the hosting and deployment flows. An unlabelled environment is prod.
///
/// <para>The session runs in the customer's runner (devops / <c>access-server</c>, a
/// read-only git checkout) through the access path the project already uses; the agent picks
/// it. Tamma never holds or reads the keys. A project without a short-lived access path, audit
/// logging or a least-privilege account gets a <c>tamma:access</c> finding and no session. A
/// session that may still be open files an alert issue for a person.</para>
///
/// <para>Inputs: <c>repository, issueNumber, issueTitle, environment, host, purpose, mode
/// (read-only | write), durationMinutes, baseBranch, conventions, tenantId</c>. Outputs:
/// <c>success</c>, <c>status</c> (done | refused | rejected | needs-human | failed),
/// <c>environment</c>, <c>requestId</c>, <c>summary</c> (the agent's note, only when clean),
/// <c>findingIssue</c>, <c>reason</c>, <c>error</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity), typeof(WaitForAccessApprovalActivity) })]
public class ServerAccessWorkflow : AccessWorkflowBase
{
    public const string DefinitionId = "server-access";

    protected override string FlowDefinitionId => DefinitionId;
    protected override string FlowName => "Server Access";
    protected override string FlowDescription => "A short, approved shell session on a server through the project's own access path";

    private protected override AccessFlowSpec Spec => new AccessFlowSpec(
        Kind: "server",
        TargetInput: "host",
        ReasonInput: "purpose",
        SessionFlow: "sa",
        GateKey: $"effect:{ExternalEffect.ShellOpen.ToWire()}",
        Role: AgentRole.Devops.ToWire(),
        Action: AgentAction.AccessServer.ToWire(),
        CheckRequest: AccessFlows.CheckServerRequest,
        OpensAlone: AccessFlows.ServerOpensAlone,
        NeedsSecondPerson: (_, _) => false,
        PlanJson: AccessFlows.ServerPlanJson,
        Events: new AccessEventNames(
            ServerAccessEvents.Requested, ServerAccessEvents.Refused, ServerAccessEvents.Approved,
            ServerAccessEvents.Rejected, ServerAccessEvents.Opened, ServerAccessEvents.CommandRun,
            ServerAccessEvents.Blocked, ServerAccessEvents.Closed, ServerAccessEvents.CloseFailed,
            ServerAccessEvents.Failed));
}

/// <summary>
/// The only way Tamma touches real user data (definition <c>user-data-access</c>,
/// break-glass). The agent asks for the reason, scope, mode and duration it needs. Local, dev
/// and qa hold no real user data, so a request there is refused. Staging and prod always wait
/// for a tenant owner or admin (<see cref="AccessTable"/>); in prod, when the org has more
/// than one person, the approver must not be the person who asked for the task. The autonomy
/// gate (<c>effect:user-data.access</c>) can only refuse; it never skips the person. An
/// unlabelled environment is prod.
///
/// <para>The access is used in the customer's runner (developer / <c>access-user-data</c>, a
/// read-only git checkout) through the access path the project already uses; the agent picks
/// it. Tamma never holds or reads the keys, and nothing but counts comes back: no rows,
/// values or scope details reach events, issues or outputs. A project without a short-lived
/// scoped access path, query audit logging, a least-privilege account or (before a write) a
/// recent backup gets a <c>tamma:access</c> finding and no access. Access that may still be
/// open files an alert issue for a person.</para>
///
/// <para>Inputs: <c>repository, issueNumber, issueTitle, environment, reason, scope, mode
/// (read-only | write), durationMinutes, requestedBy (user id of the person who asked for the
/// task; required for prod in an org of more than one person, or no approval counts), baseBranch, conventions, tenantId</c>. Outputs: <c>success</c>, <c>status</c>
/// (done | refused | rejected | needs-human | failed), <c>environment</c>, <c>requestId</c>,
/// <c>summary</c> (the agent's note, only when clean), <c>findingIssue</c>, <c>reason</c>,
/// <c>error</c>.</para>
/// </summary>
[ResumeBehavior(ResumeMode.BookmarkSuspend, SuspendActivities = new[] { typeof(WaitForAgentRunActivity), typeof(WaitForAccessApprovalActivity) })]
public class UserDataAccessWorkflow : AccessWorkflowBase
{
    public const string DefinitionId = "user-data-access";

    protected override string FlowDefinitionId => DefinitionId;
    protected override string FlowName => "User Data Access";
    protected override string FlowDescription => "Break-glass: approved, scoped, short-lived access to real user data; counts only come back";

    private protected override AccessFlowSpec Spec => new AccessFlowSpec(
        Kind: "user data",
        TargetInput: "scope",
        ReasonInput: "reason",
        SessionFlow: "uda",
        GateKey: $"effect:{ExternalEffect.UserDataAccess.ToWire()}",
        Role: AgentRole.Developer.ToWire(),
        Action: AgentAction.AccessUserData.ToWire(),
        CheckRequest: AccessFlows.CheckUserDataRequest,
        // Never alone: a person always approves real user data.
        OpensAlone: _ => false,
        NeedsSecondPerson: AccessTable.NeedsSecondPerson,
        PlanJson: AccessFlows.UserDataPlanJson,
        Events: new AccessEventNames(
            UserDataAccessEvents.Requested, UserDataAccessEvents.Refused, UserDataAccessEvents.Approved,
            UserDataAccessEvents.Rejected, UserDataAccessEvents.Granted, UserDataAccessEvents.QueryRun,
            UserDataAccessEvents.Blocked, UserDataAccessEvents.Closed, UserDataAccessEvents.RevokeFailed,
            UserDataAccessEvents.Failed));
}

/// <summary>The parts that differ between <c>server-access</c> and <c>user-data-access</c>.</summary>
internal sealed record AccessFlowSpec(
    string Kind,
    string TargetInput,
    string ReasonInput,
    string SessionFlow,
    string GateKey,
    string Role,
    string Action,
    Func<string, string, string, string, int, string> CheckRequest,
    Func<string, bool> OpensAlone,
    Func<string, int, bool> NeedsSecondPerson,
    Func<string, string, string, string, int, string> PlanJson,
    AccessEventNames Events);

/// <summary>The event types one access flow emits.</summary>
internal sealed record AccessEventNames(
    string Requested, string Refused, string Approved, string Rejected, string Opened, string Ran,
    string Blocked, string Closed, string CloseFailed, string Failed);

/// <summary>
/// The shared flowchart of the two access flows:
/// <code>
/// check request ─ invalid ─────────────────────────────────────────────► refused
///      └ valid → REQUESTED → gate (effect key)
///           ├ Denied ───────────────────────────────────────────────────► refused
///           ├ Automated and the table says auto ───────────────► session run
///           └ otherwise → approval comment on the issue → wait for a person
///                 ├ rejected (or prod self-approval) ───────────────────► rejected
///                 └ approved → APPROVED ───────────────────────► session run
/// session run (the customer's runner, read-only on git, the project's own access path)
///      ├ done → OPENED/GRANTED → COMMAND_RUN/QUERY_RUN → CLOSED
///      ├ blocked (a basic practice is missing) → BLOCKED → finding
///      ├ not closed / out of scope / no report → CLOSE_FAILED → alert issue
///      └ failed → FAILED
/// </code>
/// Events carry the environment, mode, duration, outcomes and counts only.
/// </summary>
public abstract class AccessWorkflowBase : WorkflowBase
{
    protected abstract string FlowDefinitionId { get; }
    protected abstract string FlowName { get; }
    protected abstract string FlowDescription { get; }
    private protected abstract AccessFlowSpec Spec { get; }

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = FlowName;
        builder.DefinitionId = FlowDefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = FlowDescription;
        var spec = Spec;

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var issueTitle = builder.WithVariable<string>("IssueTitle", "").Persisted();
        var environment = builder.WithVariable<string>("Environment", DebugEnvironment.Prod).Persisted();
        var target = builder.WithVariable<string>("Target", "").Persisted();
        var why = builder.WithVariable<string>("Why", "").Persisted();
        var rawMode = builder.WithVariable<string>("RawMode", "").Persisted();
        var mode = builder.WithVariable<string>("Mode", AccessMode.ReadOnly).Persisted();
        var duration = builder.WithVariable<int>("DurationMinutes", 0).Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        var conventions = builder.WithVariable<string>("Conventions", "").Persisted();
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();
        var requestedBy = builder.WithVariable<string>("RequestedBy", "").Persisted();
        var requestId = builder.WithVariable<string>("RequestId", "").Persisted();
        var sessionId = builder.WithVariable<string>("SessionId", "").Persisted();

        var refusal = builder.WithVariable<string>("Refusal", "").Persisted();
        var gateOutcome = builder.WithVariable<string?>("GateOutcome", null).Persisted();
        var gateEnforced = builder.WithVariable<bool>("GateEnforced", true).Persisted();
        var gateReason = builder.WithVariable<string?>("GateReason", null).Persisted();
        var decision = builder.WithVariable<string?>("DecisionRaw", null).Persisted();
        var approverUserId = builder.WithVariable<string?>("ApproverUserId", null).Persisted();
        var memberCount = builder.WithVariable<int>("MemberCount", 0).Persisted();
        var checkedDecision = builder.WithVariable<string>("Decision", "").Persisted();
        var runOk = builder.WithVariable<bool>("RunOk", false).Persisted();
        var runError = builder.WithVariable<string?>("RunError", null).Persisted();
        var runReport = builder.WithVariable<string?>("RunReport", null).Persisted();
        var step = builder.WithVariable<string>("Step", "").Persisted();
        var commands = builder.WithVariable<int>("Commands", 0).Persisted();
        var failedCommands = builder.WithVariable<int>("FailedCommands", 0).Persisted();
        var rows = builder.WithVariable<int>("Rows", 0).Persisted();
        var missing = builder.WithVariable<string>("Missing", "").Persisted();
        var summary = builder.WithVariable<string>("Summary", "").Persisted();
        var summaryDropped = builder.WithVariable<bool>("SummaryDropped", false).Persisted();

        var status = builder.WithVariable<string>("Status", AccessFlows.Status.Failed).Persisted();
        var reason = builder.WithVariable<string>("Reason", "").Persisted();
        var findingDraft = builder.WithVariable<string>("FindingDraft", "").Persisted();
        var findingNumbersJson = builder.WithVariable<string>("FindingNumbersJson", "[]").Persisted();

        var init = new SetVariable
        {
            Id = "InitAccess",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                issueTitle.Set(ctx, ctx.GetInput<string>("issueTitle") ?? "");
                environment.Set(ctx, DebugEnvironment.Normalize(ctx.GetInput<string>("environment")));
                target.Set(ctx, (ctx.GetInput<string>(spec.TargetInput) ?? "").Trim());
                why.Set(ctx, (ctx.GetInput<string>(spec.ReasonInput) ?? "").Trim());
                rawMode.Set(ctx, ctx.GetInput<string>("mode") ?? "");
                mode.Set(ctx, AccessMode.Normalize(ctx.GetInput<string>("mode")) ?? AccessMode.ReadOnly);
                duration.Set(ctx, ctx.GetInput<int>("durationMinutes"));
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                conventions.Set(ctx, ctx.GetInput<string>("conventions") ?? "");
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                requestedBy.Set(ctx, ctx.GetInput<string>("requestedBy") ?? "");
                requestId.Set(ctx, Guid.NewGuid().ToString("N"));
                sessionId.Set(ctx, DebugWithoutDataWorkflow.SessionPrefix(spec.SessionFlow, ctx.GetInput<int>("issueNumber"),
                    ctx.GetWorkflowExecutionContext().Id));
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        EmitAccessEventActivity Event(string id, string name, string type,
            Func<ExpressionExecutionContext, Dictionary<string, object?>>? extra = null)
        {
            var e = new EmitAccessEventActivity
            {
                Id = id,
                Name = name,
                EventType = new Input<string>(type),
                IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
                Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
                Environment = new Input<string>(ctx => environment.Get(ctx) ?? DebugEnvironment.Prod),
                RequestId = new Input<string>(ctx => requestId.Get(ctx) ?? ""),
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

        SetVariable End(string id, string name, string value, Func<ExpressionExecutionContext, string> why2)
        {
            var s = new SetVariable
            {
                Id = id,
                Name = name,
                Variable = status,
                Value = new Input<object?>(ctx =>
                {
                    reason.Set(ctx, why2(ctx));
                    return (object)value;
                }),
            };
            s.SetDisplayText(name);
            return s;
        }

        // ── Request ──
        var check = new SetVariable
        {
            Id = "CheckAccessRequest",
            Name = "Check Request",
            Variable = refusal,
            Value = new Input<object?>(ctx =>
            {
                var r = spec.CheckRequest(environment.Get(ctx) ?? "", target.Get(ctx) ?? "", why.Get(ctx) ?? "",
                    rawMode.Get(ctx) ?? "", duration.Get(ctx));
                // The approval is asked on the task's issue, so a request needs one.
                if (r == "" && issueNumber.Get(ctx) <= 0) r = AccessFlows.Refusal.MissingField;
                return (object)r;
            }),
        };
        check.SetDisplayText("Check Request");
        var valid = new FlowDecision(ctx => string.IsNullOrEmpty(refusal.Get(ctx))) { Id = "AccessRequestValid", Name = "Request Valid?" };
        valid.SetDisplayText("Request Valid?");
        var setRefused = End("SetAccessRefused", "Refused", AccessFlows.Status.Refused, ctx => refusal.Get(ctx) ?? "");
        var emitRefused = Event("EmitAccessRefused", "Emit REFUSED", spec.Events.Refused,
            ctx => new() { ["reason"] = reason.Get(ctx) });

        var emitRequested = Event("EmitAccessRequested", "Emit REQUESTED", spec.Events.Requested,
            ctx => new() { ["mode"] = mode.Get(ctx), ["durationMinutes"] = duration.Get(ctx) });

        // ── Gate ──
        var gate = new CheckActionGateActivity
        {
            Id = "CheckAccessGate",
            Name = "Check Access Gate",
            ActionKey = new Input<string>(spec.GateKey),
            Operation = new Input<string?>(ctx => $"{spec.SessionFlow}:{environment.Get(ctx)}"),
            Target = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Output<string?>(gateOutcome),
            Enforced = new Output<bool>(gateEnforced),
            Reason = new Output<string?>(gateReason),
        };
        gate.SetDisplayText("Check Access Gate");
        var setGateDenied = End("SetAccessGateDenied", "Gate Denied", AccessFlows.Status.Refused, _ => Reason.GateDenied);
        // An unreadable gate ("unavailable" still takes the Automated edge) is not a grant: a
        // person decides.
        var opensAlone = new FlowDecision(ctx => spec.OpensAlone(environment.Get(ctx) ?? DebugEnvironment.Prod)
            && gateOutcome.Get(ctx) != CheckActionGateActivity.OutcomeUnavailable)
        { Id = "AccessOpensAlone", Name = "Table Says Auto?" };
        opensAlone.SetDisplayText("Table Says Auto?");

        // ── Approval ──
        var askApproval = new UpdateIssueStatusActivity
        {
            Id = "AskAccessApproval",
            Name = "Ask For Approval On The Issue",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Message = new Input<string>(ctx => AccessFlows.ApprovalComment(spec.Kind, requestId.Get(ctx) ?? "",
                environment.Get(ctx) ?? "", target.Get(ctx) ?? "", mode.Get(ctx) ?? "", duration.Get(ctx), why.Get(ctx) ?? "",
                spec.NeedsSecondPerson(environment.Get(ctx) ?? "", 2))),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
        };
        askApproval.SetDisplayText("Ask For Approval On The Issue");
        var setAskFailed = End("SetAccessAskFailed", "Approval Request Not Posted", AccessFlows.Status.Failed, _ => Reason.AskFailed);

        var waitApproval = new WaitForAccessApprovalActivity
        {
            Id = "WaitAccessApproval",
            Name = "Wait For A Person",
            RequestId = new Input<string>(ctx => requestId.Get(ctx) ?? ""),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Decision = new Output<string?>(decision),
            ApproverUserId = new Output<string?>(approverUserId),
            MemberCount = new Output<int>(memberCount),
        };
        waitApproval.SetDisplayText("Wait For A Person");
        var readDecision = new SetVariable
        {
            Id = "ReadAccessDecision",
            Name = "Check Decision",
            Variable = checkedDecision,
            Value = new Input<object?>(ctx => (object)AccessFlows.CheckDecision(decision.Get(ctx),
                spec.NeedsSecondPerson(environment.Get(ctx) ?? "", memberCount.Get(ctx)), requestedBy.Get(ctx), approverUserId.Get(ctx))),
        };
        readDecision.SetDisplayText("Check Decision");
        var approved = new FlowDecision(ctx => checkedDecision.Get(ctx) == AccessFlows.Decision.Approved) { Id = "AccessApproved", Name = "Approved?" };
        approved.SetDisplayText("Approved?");
        var emitApproved = Event("EmitAccessApproved", "Emit APPROVED", spec.Events.Approved,
            ctx => new() { ["approverUserId"] = approverUserId.Get(ctx) ?? "" });
        var setRejected = End("SetAccessRejected", "Rejected", AccessFlows.Status.Rejected, ctx => checkedDecision.Get(ctx) ?? "");
        var emitRejected = Event("EmitAccessRejected", "Emit REJECTED", spec.Events.Rejected,
            ctx => new() { ["reason"] = reason.Get(ctx) });

        // ── Session (the customer's runner; Tamma never holds the keys) ──
        var session = new WaitForAgentRunActivity
        {
            Id = "RunAccessSession",
            Name = "Use The Access (agent run)",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            // No commit: the run checks out the base branch and returns a report only.
            BranchName = new Input<string>(ctx => baseBranch.Get(ctx) ?? "main"),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            IssueTitle = new Input<string>(ctx => issueTitle.Get(ctx) ?? ""),
            Task = new Input<string>(AccessFlows.RunnerTask),
            Role = new Input<string?>(spec.Role),
            Action = new Input<string?>(spec.Action),
            PlanJson = new Input<string>(ctx => spec.PlanJson(environment.Get(ctx) ?? "", target.Get(ctx) ?? "", why.Get(ctx) ?? "",
                mode.Get(ctx) ?? AccessMode.ReadOnly, duration.Get(ctx))),
            SessionId = new Input<string>(ctx => sessionId.Get(ctx) ?? ""),
            AgentConfigJson = new Input<string?>(ctx => conventions.Get(ctx)),
            // The agent was asked to finish inside its duration; the extra half hour covers
            // the runner queue and checkout.
            TimeoutMinutes = new Input<int>(ctx => duration.Get(ctx) + 30),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Success = new Output<bool>(runOk),
            ErrorMessage = new Output<string?>(runError),
            ReportJson = new Output<string?>(runReport),
        };
        session.SetDisplayText("Use The Access (agent run)");

        var readSession = new SetVariable
        {
            Id = "ReadAccessSession",
            Name = "Read Session Report",
            Variable = step,
            Value = new Input<object?>(ctx =>
            {
                var report = runOk.Get(ctx) ? AccessFlows.ParseReport(runReport.Get(ctx)) : null;
                var s = AccessFlows.AfterSession(report, mode.Get(ctx) ?? AccessMode.ReadOnly);
                commands.Set(ctx, report?.Commands ?? 0);
                failedCommands.Set(ctx, report?.FailedCommands ?? 0);
                rows.Set(ctx, report?.Rows ?? 0);
                missing.Set(ctx, string.Join(",", report?.Missing ?? Array.Empty<string>()));
                var safe = AccessFlows.SafeSummary(report?.Summary);
                summary.Set(ctx, safe);
                summaryDropped.Set(ctx, !string.IsNullOrWhiteSpace(report?.Summary) && string.IsNullOrEmpty(safe));
                runReport.Set(ctx, ""); // the raw report may hold a leak; drop it

                var env = environment.Get(ctx) ?? "";
                var tgt = target.Get(ctx) ?? "";
                findingDraft.Set(ctx, s switch
                {
                    AccessFlows.Step.CloseFailed or AccessFlows.Step.OutOfScope or AccessFlows.Step.Unknown =>
                        AccessFlows.AlertIssueJson(spec.Kind, env, tgt, requestId.Get(ctx) ?? "", s, issueNumber.Get(ctx)),
                    _ when report is { Missing.Count: > 0 } =>
                        AccessFlows.MissingPracticeFindingJson(spec.Kind, env, tgt, report.Missing, issueNumber.Get(ctx)),
                    _ => "",
                });
                return (object)s;
            }),
        };
        readSession.SetDisplayText("Read Session Report");

        var afterSession = new FlowSwitch
        {
            Id = "AfterAccessSession",
            Name = "After The Session",
            Cases =
            {
                new FlowSwitchCase(AccessFlows.Step.Done, ctx => step.Get(ctx) == AccessFlows.Step.Done),
                new FlowSwitchCase(AccessFlows.Step.Blocked, ctx => step.Get(ctx) == AccessFlows.Step.Blocked),
                new FlowSwitchCase(AccessFlows.Step.Failed, ctx => step.Get(ctx) == AccessFlows.Step.Failed),
                new FlowSwitchCase(Alert, _ => true),
            },
        };
        afterSession.SetDisplayText("After The Session");

        var emitOpened = Event("EmitAccessOpened", "Emit OPENED", spec.Events.Opened,
            ctx => new() { ["mode"] = mode.Get(ctx), ["durationMinutes"] = duration.Get(ctx) });
        var emitRan = Event("EmitAccessRan", "Emit RAN", spec.Events.Ran,
            ctx => new() { ["count"] = commands.Get(ctx), ["failed"] = failedCommands.Get(ctx), ["rows"] = rows.Get(ctx) });
        var emitClosed = Event("EmitAccessClosed", "Emit CLOSED", spec.Events.Closed,
            ctx => new() { ["summaryDropped"] = summaryDropped.Get(ctx), ["missing"] = Missing(ctx) });
        var setDone = End("SetAccessDone", "Done", AccessFlows.Status.Done, _ => Reason.Done);

        var emitBlocked = Event("EmitAccessBlocked", "Emit BLOCKED", spec.Events.Blocked,
            ctx => new() { ["missing"] = Missing(ctx) });
        var setBlocked = End("SetAccessBlocked", "Blocked By A Missing Practice", AccessFlows.Status.NeedsHuman, _ => Reason.Blocked);

        var emitCloseFailed = Event("EmitAccessCloseFailed", "Emit CLOSE_FAILED", spec.Events.CloseFailed,
            ctx => new() { ["step"] = step.Get(ctx) });
        var setAlert = End("SetAccessAlert", "A Person Must Check The Access", AccessFlows.Status.NeedsHuman, ctx => step.Get(ctx) ?? "");

        var emitFailed = Event("EmitAccessFailed", "Emit FAILED", spec.Events.Failed);
        var setFailed = End("SetAccessFailed", "Session Not Opened", AccessFlows.Status.Failed, _ => Reason.NotOpened);

        string[] Missing(ExpressionExecutionContext ctx)
            => (missing.Get(ctx) ?? "").Split(',', StringSplitOptions.RemoveEmptyEntries);

        // ── Finding or alert issue ──
        var needsFinding = new FlowDecision(ctx => !string.IsNullOrWhiteSpace(findingDraft.Get(ctx))) { Id = "NeedsAccessFinding", Name = "File An Issue?" };
        needsFinding.SetDisplayText("File An Issue?");
        var fileFinding = new CreateIssuesActivity
        {
            Id = "FileAccessFinding",
            Name = "File Finding Or Alert",
            Repository = new Input<string>(ctx => repository.Get(ctx) ?? ""),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            IssuesJson = new Input<string>(ctx => findingDraft.Get(ctx) ?? "[]"),
            IssueNumbersJson = new Output<string>(findingNumbersJson),
        };
        fileFinding.SetDisplayText("File Finding Or Alert");
        var emitFindingFiled = Event("EmitAccessFindingFiled", "Emit ACCESS.FINDING.FILED", AccessEvents.FindingFiled,
            ctx => new() { ["reason"] = reason.Get(ctx), ["findingIssue"] = CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx)) });
        var emitFindingFailed = Event("EmitAccessFindingFailed", "Emit ACCESS.FINDING.FAILED", AccessEvents.FindingFailed,
            ctx => new() { ["reason"] = reason.Get(ctx) });

        var outputs = new Sequence
        {
            Id = "SetAccessOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SetAccessSuccess", OutputName = new("success"), OutputValue = new(ctx => (object)(status.Get(ctx) == AccessFlows.Status.Done)) }, "Set Success"),
                WithLabel(new SetOutput { Id = "SetAccessStatus", OutputName = new("status"), OutputValue = new(ctx => (object)(status.Get(ctx) ?? "")) }, "Set Status"),
                WithLabel(new SetOutput { Id = "SetAccessEnvironment", OutputName = new("environment"), OutputValue = new(ctx => (object)(environment.Get(ctx) ?? "")) }, "Set Environment"),
                WithLabel(new SetOutput { Id = "SetAccessRequestId", OutputName = new("requestId"), OutputValue = new(ctx => (object)(requestId.Get(ctx) ?? "")) }, "Set Request Id"),
                WithLabel(new SetOutput { Id = "SetAccessSummary", OutputName = new("summary"), OutputValue = new(ctx => (object)(summary.Get(ctx) ?? "")) }, "Set Summary"),
                WithLabel(new SetOutput { Id = "SetAccessFinding", OutputName = new("findingIssue"), OutputValue = new(ctx => (object)CiHealthPlan.FirstIssueNumber(findingNumbersJson.Get(ctx))) }, "Set Finding Issue"),
                WithLabel(new SetOutput { Id = "SetAccessReason", OutputName = new("reason"), OutputValue = new(ctx => (object)(reason.Get(ctx) ?? "")) }, "Set Reason"),
                WithLabel(new SetOutput { Id = "SetAccessError", OutputName = new("error"), OutputValue = new(ctx => (object)(status.Get(ctx) == AccessFlows.Status.Done ? "" : reason.Get(ctx) ?? "")) }, "Set Error"),
            },
        };
        outputs.SetDisplayText("Set Outputs");
        var finish = new Finish { Id = "FinishAccess", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "AccessFlowchart",
            Start = init,
            Activities =
            {
                init, check, valid, setRefused, emitRefused, emitRequested,
                gate, setGateDenied, opensAlone,
                askApproval, setAskFailed, waitApproval, readDecision, approved, emitApproved, setRejected, emitRejected,
                session, readSession, afterSession,
                emitOpened, emitRan, emitClosed, setDone,
                emitBlocked, setBlocked, emitCloseFailed, setAlert, emitFailed, setFailed,
                needsFinding, fileFinding, emitFindingFiled, emitFindingFailed, outputs, finish,
            },
            Connections =
            {
                Connect(init, check),
                Connect(check, valid),
                ConnectOutcome(valid, "False", setRefused),
                ConnectOutcome(valid, "True", emitRequested),
                Connect(setRefused, emitRefused),
                Connect(emitRefused, outputs),

                Connect(emitRequested, gate),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeDenied, setGateDenied),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeAutomated, opensAlone),
                ConnectOutcome(gate, CheckActionGateActivity.EdgeRequiresHuman, askApproval),
                Connect(setGateDenied, emitRefused),
                ConnectOutcome(opensAlone, "True", session),
                ConnectOutcome(opensAlone, "False", askApproval),

                ConnectOutcome(askApproval, "Updated", waitApproval),
                ConnectOutcome(askApproval, "Failed", setAskFailed),
                Connect(setAskFailed, outputs),
                ConnectOutcome(waitApproval, WaitForAccessApprovalActivity.OutcomeDecided, readDecision),
                Connect(readDecision, approved),
                ConnectOutcome(approved, "True", emitApproved),
                ConnectOutcome(approved, "False", setRejected),
                Connect(emitApproved, session),
                Connect(setRejected, emitRejected),
                Connect(emitRejected, outputs),

                ConnectOutcome(session, WaitForAgentRunActivity.OutcomeReceived, readSession),
                ConnectOutcome(session, WaitForAgentRunActivity.OutcomeTimeout, readSession),
                ConnectOutcome(session, WaitForAgentRunActivity.OutcomeFailed, readSession),
                Connect(readSession, afterSession),
                ConnectOutcome(afterSession, AccessFlows.Step.Done, emitOpened),
                Connect(emitOpened, emitRan),
                Connect(emitRan, emitClosed),
                Connect(emitClosed, setDone),
                Connect(setDone, needsFinding),
                ConnectOutcome(afterSession, AccessFlows.Step.Blocked, emitBlocked),
                Connect(emitBlocked, setBlocked),
                Connect(setBlocked, needsFinding),
                ConnectOutcome(afterSession, Alert, emitCloseFailed),
                Connect(emitCloseFailed, setAlert),
                Connect(setAlert, needsFinding),
                ConnectOutcome(afterSession, AccessFlows.Step.Failed, emitFailed),
                Connect(emitFailed, setFailed),
                Connect(setFailed, needsFinding),

                ConnectOutcome(needsFinding, "True", fileFinding),
                ConnectOutcome(needsFinding, "False", outputs),
                ConnectOutcome(fileFinding, "Success", emitFindingFiled),
                ConnectOutcome(fileFinding, "Failure", emitFindingFailed),
                Connect(emitFindingFiled, outputs),
                Connect(emitFindingFailed, outputs),
                Connect(outputs, finish),
            },
        };
        FlowJoins.WaitAny(flowchart, emitRefused, askApproval, session, readSession, needsFinding, outputs);
        builder.Root = flowchart;
    }

    /// <summary>The switch case for every step a person must check (not closed, out of scope,
    /// no readable report).</summary>
    public const string Alert = "Alert";

    /// <summary>Reason codes recorded on the outputs and events.</summary>
    public static class Reason
    {
        public const string GateDenied = "gate-denied";
        public const string AskFailed = "approval-not-posted";
        public const string Done = "done";
        public const string Blocked = "missing-practice";
        public const string NotOpened = "not-opened";
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
