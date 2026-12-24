using Elsa.Extensions;
using Elsa.Workflows;
using Microsoft.Extensions.Logging;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Records what happened to a disputed refusal: <c>refusal.*</c> on the run's ledger and <c>REFUSAL.*</c> in
/// <c>tamma:events</c>. Ids, closed codes, counts and hashes; the claim never comes here.
/// </summary>
public static class DesktopRefusalEvents
{
    /// <summary>Set while a <c>needs_debug</c> question is open that has a measured failure to hand on.</summary>
    public const string MeasuredFailureProperty = "Tamma:BrainCell:WaitMeasuredFailure";

    public static void Record(ActivityExecutionContext context, IReadOnlyList<RefusalEvent> events)
    {
        foreach (var e in events)
        {
            DesktopEventLedger.Append(context, "refusal." + e.Kind, stageId: e.Stage, outcome: e.Outcome, reasonCode: e.Reason);
            DesktopSettleEvents.Add(context, "REFUSAL." + e.Kind.ToUpperInvariant(), new Dictionary<string, object?>(e.Data) { ["outcome"] = e.Outcome, ["reason"] = e.Reason }, e.Stage);
            if (e.Kind == RefusalEvent.ToolHashInvalid)
                context.GetService<ILoggerFactory>()?.CreateLogger(typeof(DesktopRefusalEvents)).LogWarning(
                    "Instance {InstanceId} sent a tool_sha256 that does not count, on the fact {FactCode} at {Stage}; it is ignored",
                    context.WorkflowExecutionContext.Id, e.Reason, e.Stage);
            if (e.Data.GetValueOrDefault("onlyCell") is string[] cell && e.Data.GetValueOrDefault("onlyClient") is string[] client && cell.Length + client.Length > 0)
                context.GetService<ILoggerFactory>()?.CreateLogger(typeof(DesktopRefusalEvents)).LogWarning(
                    "Disputed refusal {RefusalId} of instance {InstanceId}: the outcomes differ. Only the cell allows [{OnlyCell}], only the client [{OnlyClient}]; neither counts",
                    e.Data.GetValueOrDefault("refusalId"), context.WorkflowExecutionContext.Id, string.Join(",", cell), string.Join(",", client));
        }
    }

    /// <summary>The bridge takes the support off the run when its client stops declaring it.</summary>
    public static DesktopCodingState WithClientSupport(ActivityExecutionContext context, DesktopCodingState state)
    {
        return state with
        {
            RefusalDisputeSupported = state.RefusalDisputeSupported && !TakenOff(ElsaBrainCellBridgeService.PropRefusalDispute),
            RefusalFlowsSupported = state.RefusalFlowsSupported && !TakenOff(ElsaBrainCellBridgeService.PropRefusalFlows),
        };

        bool TakenOff(string property)
            => context.WorkflowExecutionContext.Properties.TryGetValue(property, out var on) && DesktopStepMailbox.ExtractString(on) != "true";
    }

    public static void SetMeasuredFailure(ActivityExecutionContext context, MeasuredFailure? failure)
    {
        if (failure is not null) context.WorkflowExecutionContext.Properties[MeasuredFailureProperty] = BrainCellWire.Serialize(failure);
        else context.WorkflowExecutionContext.Properties.Remove(MeasuredFailureProperty);
    }
}
