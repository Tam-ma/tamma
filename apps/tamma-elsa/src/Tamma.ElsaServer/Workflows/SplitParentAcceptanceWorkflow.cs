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
using Tamma.Core.Acceptance;
using Tamma.Core.Documents.Types;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;

using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Split parent acceptance (definition <c>split-parent-acceptance</c>): closes a split
/// parent once its children are done. The ADL loop dispatches it when intake finds a
/// <c>tamma:split</c> issue with no open child ("Part of #N").
///
/// <code>
/// final-acceptance on the parent (its own criteria, checked against the base branch; no rework budget)
///   ├─ accept      → close the parent, remove tamma:split
///   ├─ needs-human → final acceptance already wrote the gaps + tamma:needs-human: stop
///   └─ no result   → comment + tamma:error on the parent (fail closed)
/// </code>
///
/// The parent is never triaged or split again. Inputs: <c>repository</c>, <c>issueNumber</c>,
/// <c>workItemJson</c>, <c>baseBranch</c>, <c>tenantId</c>. Outputs: <c>outcome</c>
/// (<c>closed</c> | <c>needs_human</c> | <c>error</c>) and <c>detail</c>.
/// </summary>
public class SplitParentAcceptanceWorkflow : WorkflowBase
{
    public const string DefinitionId = "split-parent-acceptance";

    public const string OutcomeClosed = "closed";
    public const string OutcomeNeedsHuman = "needs_human";
    public const string OutcomeError = "error";

    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Split Parent Acceptance";
        builder.DefinitionId = DefinitionId;
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "When every child of a split issue is closed, run final acceptance on the parent and close it, or hand it to a person";

        var repository = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumber = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var workItemJson = builder.WithVariable<string>("WorkItemJson", "").Persisted();
        var baseBranch = builder.WithVariable<string>("BaseBranch", "main").Persisted();
        // MUST be literally "TenantId" (EventPersistenceMiddleware reads it).
        var tenantId = builder.WithVariable<string>("TenantId", "").Persisted();

        var acceptanceResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var updateResult = builder.WithVariable<IDictionary<string, object>?>().Persisted();
        var decision = builder.WithVariable<string>("Decision", "").Persisted();
        var detail = builder.WithVariable<string>("Detail", "").Persisted();
        var outcome = builder.WithVariable<string>("Outcome", OutcomeError).Persisted();

        var init = new SetVariable
        {
            Id = "InitSplitParent",
            Name = "Init Inputs",
            Variable = repository,
            Value = new Input<object?>(ctx =>
            {
                issueNumber.Set(ctx, ctx.GetInput<int>("issueNumber"));
                workItemJson.Set(ctx, ctx.GetInput<string>("workItemJson") ?? "");
                var b = ctx.GetInput<string>("baseBranch");
                baseBranch.Set(ctx, string.IsNullOrWhiteSpace(b) ? "main" : b);
                tenantId.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                return (object)(ctx.GetInput<string>("repository") ?? "");
            }),
        };
        init.SetDisplayText("Init Inputs");

        var emitStarted = Emit("EmitSplitParentStarted", "Emit SPLIT_PARENT.ACCEPTANCE.STARTED",
            AcceptanceEvents.SplitParentStarted, _ => "started", _ => "every child issue is closed",
            issueNumber, repository, tenantId);

        // The parent's own criteria, checked against the base branch where the children landed.
        // No revision budget: gaps go to a person, never to rework or a new split.
        var finalAcceptance = new DispatchWorkflow
        {
            Id = "ParentFinalAcceptance",
            Name = "Final Acceptance On The Parent",
            WorkflowDefinitionId = new(FinalAcceptanceWorkflow.DefinitionId),
            Input = new(ctx => new Dictionary<string, object>
            {
                ["repository"] = repository.Get(ctx),
                ["issueNumber"] = issueNumber.Get(ctx),
                ["branchName"] = baseBranch.Get(ctx),
                ["baseBranch"] = baseBranch.Get(ctx),
                ["prNumber"] = 0,
                ["prUrl"] = "",
                ["workItemJson"] = workItemJson.Get(ctx) ?? "",
                ["conventions"] = "",
                ["tenantId"] = tenantId.Get(ctx) ?? "",
                ["testResults"] = "",
                ["canRevise"] = false,
                ["round"] = 0,
                ["diffNote"] = SplitParentAcceptance.ScopeNote(baseBranch.Get(ctx)),
            }),
            WaitForCompletion = new(true),
            Result = new(acceptanceResult),
        };
        finalAcceptance.SetDisplayText("Final Acceptance On The Parent");

        var route = new FlowSwitch
        {
            Id = "ParentAcceptanceRoute",
            Name = "Acceptance Result",
            Cases =
            {
                new FlowSwitchCase("Close", ctx => Route(ctx) == SplitParentAcceptance.Close),
                new FlowSwitchCase("NeedsHuman", ctx => Route(ctx) == SplitParentAcceptance.HandOff),
                new FlowSwitchCase("Error", ctx => Route(ctx) == SplitParentAcceptance.Fail),
            },
        };
        route.SetDisplayText("Acceptance Result");

        string Route(Elsa.Expressions.Models.ExpressionExecutionContext ctx)
        {
            var result = acceptanceResult.Get(ctx);
            decision.Set(ctx, ReadString(result, "decision"));
            detail.Set(ctx, ReadString(result, "detail"));
            return SplitParentAcceptance.Route(decision.Get(ctx), ReadBool(result, "recorded"));
        }

        DispatchWorkflow Update(string id, string name, Func<Elsa.Expressions.Models.ExpressionExecutionContext, Dictionary<string, object>> extra)
        {
            var update = new DispatchWorkflow
            {
                Id = id,
                Name = name,
                WorkflowDefinitionId = new("update-issue-status"),
                Input = new(ctx =>
                {
                    var input = new Dictionary<string, object>
                    {
                        ["repository"] = repository.Get(ctx),
                        ["issueNumber"] = issueNumber.Get(ctx),
                        ["tenantId"] = tenantId.Get(ctx) ?? "",
                    };
                    foreach (var (k, v) in extra(ctx)) input[k] = v;
                    return input;
                }),
                WaitForCompletion = new(true),
                Result = new(updateResult),
            };
            update.SetDisplayText(name);
            return update;
        }

        // Accept → close the parent. tamma:split stays, so a parent that fails to close is
        // never picked up as a normal issue.
        var closeParent = Update("CloseParent", "Close The Parent", _ => new()
        {
            ["message"] = SplitParentAcceptance.ClosedComment,
            ["closeIssue"] = true,
        });

        var closedOk = new FlowDecision(ctx => ReadBool(updateResult.Get(ctx), "success"))
        { Id = "ParentClosedOk", Name = "Closed?" };
        closedOk.SetDisplayText("Closed?");

        var emitClosed = Emit("EmitSplitParentClosed", "Emit SPLIT_PARENT.CLOSE.SUCCESS",
            AcceptanceEvents.SplitParentClosed, _ => OutcomeClosed, _ => "final acceptance passed; the parent is closed",
            issueNumber, repository, tenantId);
        var setClosed = SetOutcome("SetOutcomeClosed", "Set Closed", outcome, detail, OutcomeClosed,
            _ => "Final acceptance passed and the parent issue is closed.");

        var setCloseFailed = SetOutcome("SetOutcomeCloseFailed", "Set Error (not closed)", outcome, detail, OutcomeError,
            ctx => "Final acceptance passed, but the tracker did not confirm the parent issue was closed: "
                   + (ReadString(updateResult.Get(ctx), "exitReason") is { Length: > 0 } why ? why : "no reason given"));
        var emitCloseFailed = Emit("EmitSplitParentCloseFailed", "Emit SPLIT_PARENT.CLOSE.FAILED",
            AcceptanceEvents.SplitParentCloseFailed, _ => OutcomeError, ctx => detail.Get(ctx),
            issueNumber, repository, tenantId);

        // Needs a person → final acceptance already wrote the gaps and tamma:needs-human.
        var emitNeedsHuman = Emit("EmitSplitParentNeedsHuman", "Emit SPLIT_PARENT.ACCEPTANCE.NEEDS_HUMAN",
            AcceptanceEvents.SplitParentNeedsHuman, _ => OutcomeNeedsHuman, ctx => detail.Get(ctx),
            issueNumber, repository, tenantId);
        var setNeedsHuman = SetOutcome("SetOutcomeNeedsHuman", "Set Needs Human", outcome, detail, OutcomeNeedsHuman,
            ctx => detail.Get(ctx) ?? "");

        // No recorded result → mark the parent tamma:error so the loop stops picking it.
        var setError = SetOutcome("SetOutcomeError", "Set Error (no acceptance result)", outcome, detail, OutcomeError,
            ctx => string.IsNullOrWhiteSpace(detail.Get(ctx))
                ? "Final acceptance gave no result for the parent issue."
                : $"Final acceptance did not finish: {detail.Get(ctx)}");
        var markError = Update("MarkParentError", "Mark The Parent tamma:error", ctx => new()
        {
            ["message"] = SplitParentAcceptance.ErrorComment(detail.Get(ctx)),
            ["addLabels"] = new[] { TriageLabels.Error },
        });
        var emitError = Emit("EmitSplitParentError", "Emit SPLIT_PARENT.ACCEPTANCE.ERROR",
            AcceptanceEvents.SplitParentError, _ => OutcomeError, ctx => detail.Get(ctx),
            issueNumber, repository, tenantId);

        var outputs = new Sequence
        {
            Id = "SplitParentOutputs",
            Name = "Set Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "SplitParentOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)outcome.Get(ctx)) }, "Set Outcome"),
                WithLabel(new SetOutput { Id = "SplitParentDetail", OutputName = new("detail"), OutputValue = new(ctx => (object)(detail.Get(ctx) ?? "")) }, "Set Detail"),
            },
        };
        outputs.SetDisplayText("Set Outputs");

        var finish = new Finish { Id = "FinishSplitParent", Name = "Complete" };
        finish.SetDisplayText("Complete");

        var flowchart = new Flowchart
        {
            Id = "SplitParentAcceptanceFlowchart",
            Start = init,
            Activities =
            {
                init, emitStarted, finalAcceptance, route,
                closeParent, closedOk, emitClosed, setClosed, setCloseFailed, emitCloseFailed,
                emitNeedsHuman, setNeedsHuman,
                setError, markError, emitError,
                outputs, finish,
            },
            Connections =
            {
                Connect(init, emitStarted),
                Connect(emitStarted, finalAcceptance),
                Connect(finalAcceptance, route),

                ConnectOutcome(route, "Close", closeParent),
                Connect(closeParent, closedOk),
                ConnectOutcome(closedOk, "True", emitClosed),
                Connect(emitClosed, setClosed),
                Connect(setClosed, outputs),
                ConnectOutcome(closedOk, "False", setCloseFailed),
                Connect(setCloseFailed, emitCloseFailed),
                // Not closed → tamma:error, so the loop stops re-running acceptance.
                Connect(emitCloseFailed, markError),

                ConnectOutcome(route, "NeedsHuman", emitNeedsHuman),
                Connect(emitNeedsHuman, setNeedsHuman),
                Connect(setNeedsHuman, outputs),

                ConnectOutcome(route, "Error", setError),
                Connect(setError, emitError),
                Connect(emitError, markError),
                Connect(markError, outputs),

                Connect(outputs, finish),
            },
        };
        // Mutually exclusive branches meet here (FlowJoins).
        FlowJoins.WaitAny(flowchart, markError, outputs);
        builder.Root = flowchart;
    }

    internal static string ReadString(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && v is not null
            ? v is JsonElement { ValueKind: JsonValueKind.String } e ? e.GetString() ?? "" : v.ToString() ?? ""
            : "";

    internal static bool ReadBool(IDictionary<string, object>? result, string key)
        => result != null && result.TryGetValue(key, out var v) && FinalAcceptanceWorkflow.ReadBool(v);

    private static SetVariable SetOutcome(
        string id, string name,
        Elsa.Workflows.Memory.Variable<string> outcome, Elsa.Workflows.Memory.Variable<string> detail,
        string value, Func<Elsa.Expressions.Models.ExpressionExecutionContext, string> detailText)
    {
        var set = new SetVariable
        {
            Id = id,
            Name = name,
            Variable = outcome,
            Value = new Input<object?>(ctx =>
            {
                detail.Set(ctx, detailText(ctx));
                return (object)value;
            }),
        };
        set.SetDisplayText(name);
        return set;
    }

    private static EmitReviewGateEventActivity Emit(
        string id, string name, string type,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?> outcome,
        Func<Elsa.Expressions.Models.ExpressionExecutionContext, string?> detail,
        Elsa.Workflows.Memory.Variable<int> issueNumber,
        Elsa.Workflows.Memory.Variable<string> repository, Elsa.Workflows.Memory.Variable<string> tenantId)
    {
        var emit = new EmitReviewGateEventActivity
        {
            Id = id,
            Name = name,
            EventType = new Input<string>(type),
            IssueNumber = new Input<int>(ctx => issueNumber.Get(ctx)),
            Repository = new Input<string?>(ctx => repository.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantId.Get(ctx)),
            Outcome = new Input<string?>(ctx => outcome(ctx)),
            Detail = new Input<string?>(ctx => detail(ctx)),
        };
        emit.SetDisplayText(name);
        return emit;
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
