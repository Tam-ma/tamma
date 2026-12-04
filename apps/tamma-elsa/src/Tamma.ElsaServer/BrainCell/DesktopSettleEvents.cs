using Elsa.Extensions;
using Elsa.Workflows;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Records a review settle: <c>review.settled</c> on the run's ledger and <c>DOCUMENT.REVIEW.SETTLED</c>
/// in <c>tamma:events</c> (ids, counts, votes by slot, red-flag slots and <c>decided_by</c>; no text).
/// When a settle's accept goes ahead, the governing (stricter) action is audited as an
/// <c>action.outcome</c>.
/// </summary>
public static class DesktopSettleEvents
{
    public const string LedgerKind = "review.settled";

    public static void Record(ActivityExecutionContext context, string workflowId, ReviewSettle? before, ReviewSettle? after)
    {
        if (after is null) return;

        if (DesktopReviewSettle.JustDecided(before, after))
        {
            DesktopEventLedger.Append(context, LedgerKind, stageId: after.ReviewStage, actionKey: after.ActionKey,
                outcome: after.Decision, reasonCode: after.DecidedBy);

            var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
            var ev = new TammaEvent
            {
                EventType = DesktopReviewSettle.EventType,
                Status = "info",
                Timestamp = time.GetUtcNow().UtcDateTime,
                ActivityId = context.Activity.Id,
                ActivityName = context.Activity.Name ?? context.Activity.Type,
                WorkflowInstanceId = context.WorkflowExecutionContext.Id,
                Data = DesktopReviewSettle.EventData(workflowId, after),
                Tags = new Dictionary<string, object?> { ["component"] = "brain-cell", ["stage"] = after.ReviewStage },
            };
            var transient = context.WorkflowExecutionContext.TransientProperties;
            if (!transient.TryGetValue(EventDrain.EventsKey, out var existing) || existing is not List<TammaEvent> events)
            {
                events = new List<TammaEvent>();
                transient[EventDrain.EventsKey] = events;
            }
            events.Add(ev);
        }

        if (DesktopReviewSettle.JustAccepted(before, after))
            DesktopEventLedger.Append(context, DesktopRunEventKinds.ActionOutcome, stageId: after.ReviewStage,
                actionKey: after.GoverningActionKey, actionOutcome: "approved", reasonCode: DesktopReviewSettle.ReasonApproval);
    }
}
