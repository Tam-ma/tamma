using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Tamma.Activities.ADL;
using FlowEndpoint = Elsa.Workflows.Activities.Flowchart.Models.Endpoint;
using FlowConnection = Elsa.Workflows.Activities.Flowchart.Models.Connection;
using static Tamma.ElsaServer.Workflows.ActivityDisplayTextExtensions;

namespace Tamma.ElsaServer.Workflows;

/// <summary>
/// Update Issue Status — post a status comment on a GitHub issue, manage labels,
/// and (when a merged PR is supplied) compose a PR-linked close comment, keeping
/// the issue a "living log" of the autonomous cycle.
///
/// <para>Story 2.10 build-out: the activity no longer <b>swallows</b> a failed
/// status update into a silent success. The workflow is now a real flowchart with
/// an EXPLICIT failure edge: on a genuine callback failure the activity surfaces a
/// <c>Failed</c> outcome that emits <c>ISSUE_STATUS.UPDATED.FAILED</c> (durable
/// DCB drain) and sets <c>success=false</c>; success emits
/// <c>ISSUE_STATUS.UPDATED.SUCCESS</c>. No <c>Failed</c> edge ever falls through
/// to the success outputs — no false success.</para>
///
/// Flow:
///   ReadInputs → UpdateIssue
///     ├─ Updated → EmitSuccess → Success Outputs → Finish
///     └─ Failed  → Failure Outputs (success=false) → EmitFailed → Finish
///
/// Inputs: repository, issueNumber, message, addLabels?, removeLabels?,
///         tenantId?, prNumber?, prUrl?, closeIssue?. With <c>closeIssue=true</c> the
///         update succeeds only once the platform reports the issue closed.
/// </summary>
public class UpdateIssueStatusWorkflow : WorkflowBase
{
    protected override void Build(IWorkflowBuilder builder)
    {
        builder.Name = "Update Issue Status";
        builder.DefinitionId = "update-issue-status";
        builder.Version = WorkflowVersions.ComputedVersion;
        builder.Description = "Update a GitHub issue (status comment, labels, PR-linked close) with an explicit failure path and durable DCB events";

        // ================================================================
        // Variables
        // ================================================================
        var repositoryVar = builder.WithVariable<string>("Repository", "").Persisted();
        var issueNumberVar = builder.WithVariable<int>("IssueNumber", 0).Persisted();
        var messageVar = builder.WithVariable<string>("Message", "").Persisted();
        var tenantIdVar = builder.WithVariable<string>("TenantId", "").Persisted();
        var prNumberVar = builder.WithVariable<int>("PrNumber", 0).Persisted();
        var prUrlVar = builder.WithVariable<string>("PrUrl", "").Persisted();
        var addLabelsVar = builder.WithVariable<string[]>("AddLabels", Array.Empty<string>()).Persisted();
        var removeLabelsVar = builder.WithVariable<string[]>("RemoveLabels", Array.Empty<string>()).Persisted();
        // Story 44-7 AC8 / Step 12 — native tracker branch inputs (optional; absent = platform-issue path).
        var workItemSourceVar = builder.WithVariable<string>("WorkItemSource", "").Persisted();
        var workItemKeyVar = builder.WithVariable<string>("WorkItemKey", "").Persisted();
        var targetStatusVar = builder.WithVariable<string>("TargetStatus", "").Persisted();
        var closeIssueVar = builder.WithVariable<bool>("CloseIssue", false).Persisted();

        var updatedVar = builder.WithVariable<bool>("Updated", false).Persisted();
        var noOpVar = builder.WithVariable<bool>("NoOp", false).Persisted();
        var errorCodeVar = builder.WithVariable<string>("ErrorCode", "").Persisted();
        var errorVar = builder.WithVariable<string>("Error", "").Persisted();
        var startedAtTicksVar = builder.WithVariable<long>("StartedAtTicks", 0).Persisted();

        // ================================================================
        // 1. Read inputs
        // ================================================================
        var readInputs = new SetVariable
        {
            Id = "ReadInputs", Name = "Read Inputs",
            Variable = repositoryVar,
            Value = new Input<object?>(ctx =>
            {
                var repo = ctx.GetInput<string>("repository") ?? "";
                issueNumberVar.Set(ctx, ctx.GetInput<int>("issueNumber"));
                messageVar.Set(ctx, ctx.GetInput<string>("message") ?? "");
                tenantIdVar.Set(ctx, ctx.GetInput<string>("tenantId") ?? "");
                prNumberVar.Set(ctx, ctx.GetInput<int?>("prNumber") ?? 0);
                prUrlVar.Set(ctx, ctx.GetInput<string>("prUrl") ?? "");
                addLabelsVar.Set(ctx, ctx.GetInput<string[]>("addLabels") ?? Array.Empty<string>());
                removeLabelsVar.Set(ctx, ctx.GetInput<string[]>("removeLabels") ?? Array.Empty<string>());
                workItemSourceVar.Set(ctx, ctx.GetInput<string>("workItemSource") ?? "");
                workItemKeyVar.Set(ctx, ctx.GetInput<string>("workItemKey") ?? "");
                targetStatusVar.Set(ctx, ctx.GetInput<string>("targetStatus") ?? "");
                closeIssueVar.Set(ctx, ReadCloseIssue(ctx.GetInput<object>("closeIssue")));
                startedAtTicksVar.Set(ctx, DateTime.UtcNow.Ticks);
                return (object)repo;
            })
        };
        readInputs.SetDisplayText("Read Inputs");

        // ================================================================
        // 1b. Route by WorkItem.Source (Story 44-7 AC8 / Step 12)
        // ================================================================
        var routeBySource = new FlowDecision(ctx =>
            string.Equals(workItemSourceVar.Get(ctx), "tracker", StringComparison.Ordinal))
        {
            Id = "IsTrackerWorkItem",
            Name = "Is Tracker Work Item?",
        };
        routeBySource.SetDisplayText("Is Tracker Work Item?");

        var updateWorkItem = new UpdateWorkItemStatusActivity
        {
            Id = "UpdateWorkItem", Name = "Update Work Item",
            WorkItemKey = new Input<string>(ctx => workItemKeyVar.Get(ctx)),
            TargetStatus = new Input<string>(ctx => targetStatusVar.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantIdVar.Get(ctx)),
            Actor = new Input<string>(_ => "loop"),
            Updated = new Output<bool>(updatedVar),
            NoOp = new Output<bool>(noOpVar),
            ErrorCode = new Output<string?>(errorCodeVar),
            Error = new Output<string?>(errorVar),
        };
        updateWorkItem.SetDisplayText("Update Work Item");

        // ================================================================
        // 2. Update the issue (outcome-bearing — Updated / Failed)
        // ================================================================
        var updateIssue = new UpdateIssueStatusActivity
        {
            Id = "UpdateIssue", Name = "Update Issue",
            Repository = new Input<string>(ctx => repositoryVar.Get(ctx)),
            IssueNumber = new Input<int>(ctx => issueNumberVar.Get(ctx)),
            Message = new Input<string>(ctx => messageVar.Get(ctx)),
            AddLabels = new Input<string[]?>(ctx => NullIfEmpty(addLabelsVar.Get(ctx))),
            RemoveLabels = new Input<string[]?>(ctx => NullIfEmpty(removeLabelsVar.Get(ctx))),
            TenantId = new Input<string?>(ctx => tenantIdVar.Get(ctx)),
            PrNumber = new Input<int>(ctx => prNumberVar.Get(ctx)),
            PrUrl = new Input<string?>(ctx => prUrlVar.Get(ctx)),
            CloseIssue = new Input<bool>(ctx => closeIssueVar.Get(ctx)),
            Updated = new Output<bool>(updatedVar),
            ErrorCode = new Output<string?>(errorCodeVar),
            Error = new Output<string?>(errorVar),
        };
        updateIssue.SetDisplayText("Update Issue");

        // ================================================================
        // 3. Success path — emit ISSUE_STATUS.UPDATED.SUCCESS + outputs
        // ================================================================
        var emitSuccess = new EmitIssueStatusEventActivity
        {
            Id = "EmitSuccess", Name = "Emit ISSUE_STATUS.UPDATED.SUCCESS",
            EventType = new Input<string>(_ => IssueStatusEvents.UpdatedSuccess),
            IssueNumber = new Input<int>(ctx => issueNumberVar.Get(ctx)),
            Repository = new Input<string>(ctx => repositoryVar.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantIdVar.Get(ctx)),
            DataJson = new Input<string?>(ctx => BuildSuccessData(
                messageVar.Get(ctx), addLabelsVar.Get(ctx), removeLabelsVar.Get(ctx),
                prNumberVar.Get(ctx),
                ElapsedMs(startedAtTicksVar.Get(ctx)))),
        };
        emitSuccess.SetDisplayText("Emit ISSUE_STATUS.UPDATED.SUCCESS");

        var successOutputs = new Sequence
        {
            Id = "SuccessOutputs", Name = "Success Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) }, "Output success"),
                WithLabel(new SetOutput { Id = "OutIssueNumber", OutputName = new("issueNumber"), OutputValue = new(ctx => (object)issueNumberVar.Get(ctx)) }, "Output issueNumber"),
            }
        };
        successOutputs.SetDisplayText("Success Outputs");

        // ================================================================
        // 4. Failure path — success=false, emit ISSUE_STATUS.UPDATED.FAILED
        // ================================================================
        var failureOutputs = new Sequence
        {
            Id = "FailureOutputs", Name = "Failure Outputs",
            Activities =
            {
                WithLabel(new SetOutput { Id = "OutFailSuccess", OutputName = new("success"), OutputValue = new(_ => (object)false) }, "Output success=false"),
                WithLabel(new SetOutput { Id = "OutFailErrorCode", OutputName = new("errorCode"), OutputValue = new(ctx => (object)(errorCodeVar.Get(ctx) ?? "issue-update-failed")) }, "Output errorCode"),
                // Surface the activity's rich human Error reason (not a duplicate of
                // errorCode) so callers/observability see WHY it failed; fall back to
                // the stable constant only when no reason was captured.
                WithLabel(new SetOutput { Id = "OutFailReason", OutputName = new("exitReason"), OutputValue = new(ctx => (object)(NullIfBlank(errorVar.Get(ctx)) ?? "issue-update-failed")) }, "Output exitReason"),
            }
        };
        failureOutputs.SetDisplayText("Failure Outputs");

        var emitFailed = new EmitIssueStatusEventActivity
        {
            Id = "EmitFailed", Name = "Emit ISSUE_STATUS.UPDATED.FAILED",
            EventType = new Input<string>(_ => IssueStatusEvents.UpdatedFailed),
            IssueNumber = new Input<int>(ctx => issueNumberVar.Get(ctx)),
            Repository = new Input<string>(ctx => repositoryVar.Get(ctx)),
            TenantId = new Input<string?>(ctx => tenantIdVar.Get(ctx)),
            DataJson = new Input<string?>(ctx => BuildFailureData(
                errorCodeVar.Get(ctx), errorVar.Get(ctx), issueNumberVar.Get(ctx),
                ElapsedMs(startedAtTicksVar.Get(ctx)))),
        };
        emitFailed.SetDisplayText("Emit ISSUE_STATUS.UPDATED.FAILED");

        var finish = new Finish { Id = "Finish", Name = "Complete" };
        finish.SetDisplayText("Complete");

        // ================================================================
        // Flowchart
        // ================================================================
        builder.Root = new Flowchart
        {
            Id = "UpdateIssueStatusFlowchart",
            Name = "Update Issue Status Flowchart",
            Start = readInputs,
            Activities =
            {
                readInputs, routeBySource, updateIssue, updateWorkItem,
                emitSuccess, successOutputs,
                failureOutputs, emitFailed, finish,
            },
            Connections =
            {
                Connect(readInputs, routeBySource),
                ConnectOutcome(routeBySource, "False", updateIssue),
                ConnectOutcome(routeBySource, "True", updateWorkItem),

                // Updated → success path (both platform-issue and native tracker branches)
                ConnectOutcome(updateIssue, "Updated", emitSuccess),
                ConnectOutcome(updateWorkItem, "Updated", emitSuccess),
                Connect(emitSuccess, successOutputs),
                Connect(successOutputs, finish),

                // Failed → explicit failure path (NO fall-through to success)
                ConnectOutcome(updateIssue, "Failed", failureOutputs),
                ConnectOutcome(updateWorkItem, "Failed", failureOutputs),
                Connect(failureOutputs, emitFailed),
                Connect(emitFailed, finish),
            }
        };
    }

    /// <summary>
    /// Reads the <c>closeIssue</c> input. Callers pass a bool, but a JSON round-trip can
    /// hand back a string or a <see cref="System.Text.Json.JsonElement"/>. Anything that
    /// is not clearly <c>true</c> means "do not close".
    /// </summary>
    /// <summary>An optional bool input; <paramref name="fallback"/> when absent or unreadable.</summary>
    internal static bool ReadOptionalBool(object? raw, bool fallback) => raw switch
    {
        null => fallback,
        bool b => b,
        string s when bool.TryParse(s, out var parsed) => parsed,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True } => true,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.False } => false,
        _ => fallback,
    };

    internal static bool ReadCloseIssue(object? raw) => raw switch
    {
        bool b => b,
        string s => bool.TryParse(s, out var parsed) && parsed,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.True } => true,
        System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.String } e
            => bool.TryParse(e.GetString(), out var parsed) && parsed,
        _ => false,
    };

    private static string[]? NullIfEmpty(string[]? labels)
        => labels is { Length: > 0 } ? labels : null;

    private static string? NullIfBlank(string? s)
        => string.IsNullOrWhiteSpace(s) ? null : s;

    private static long ElapsedMs(long startedAtTicks)
    {
        if (startedAtTicks <= 0) return 0;
        var elapsed = DateTime.UtcNow.Ticks - startedAtTicks;
        return elapsed > 0 ? elapsed / TimeSpan.TicksPerMillisecond : 0;
    }

    private static string BuildSuccessData(
        string message, string[]? addLabels, string[]? removeLabels,
        int prNumber, long durationMs)
    {
        var data = new Dictionary<string, object?>
        {
            ["message"] = Truncate(message, 280),
            ["addLabels"] = addLabels ?? Array.Empty<string>(),
            ["removeLabels"] = removeLabels ?? Array.Empty<string>(),
            ["prNumber"] = prNumber,
            ["durationMs"] = durationMs,
        };
        return JsonSerializer.Serialize(data);
    }

    private static string BuildFailureData(
        string? errorCode, string? error, int issueNumber, long durationMs)
    {
        var data = new Dictionary<string, object?>
        {
            ["issueNumber"] = issueNumber,
            ["errorCode"] = errorCode ?? "issue-update-failed",
            ["error"] = Truncate(error, 280),
            ["durationMs"] = durationMs,
        };
        return JsonSerializer.Serialize(data);
    }

    private static string Truncate(string? s, int max)
    {
        if (string.IsNullOrEmpty(s)) return "";
        return s.Length <= max ? s : s[..max];
    }

    private static FlowConnection Connect(IActivity source, IActivity target)
        => new(new FlowEndpoint(source), new FlowEndpoint(target));

    private static FlowConnection ConnectOutcome(IActivity source, string outcome, IActivity target)
        => new(new FlowEndpoint(source, outcome), new FlowEndpoint(target));
}
