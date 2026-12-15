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

    /// <summary>A stuck or capped review loop was resolved (who, and how).</summary>
    public const string LoopLedgerKind = "review.loop_resolved";
    public const string LoopEventType = "REVIEW.LOOP.RESOLVED";

    public static void Record(ActivityExecutionContext context, string workflowId, ReviewSettle? before, ReviewSettle? after)
    {
        if (after is null) return;

        if (DesktopReviewSettle.JustDecided(before, after))
        {
            DesktopEventLedger.Append(context, LedgerKind, stageId: after.ReviewStage, actionKey: after.ActionKey,
                outcome: after.Decision, reasonCode: after.DecidedBy);

            Add(context, DesktopReviewSettle.EventType, DesktopReviewSettle.EventData(workflowId, after), after.ReviewStage);
        }

        if (after.ResolvedBy is not null && (before is null || before.Seq != after.Seq || before.ResolvedBy is null))
        {
            // A stuck (or capped) review loop was resolved: by whom (orchestrator | person) and how
            // (direction | known_issue | tech_debt | cancel | handed_to_parent). Never silent.
            DesktopEventLedger.Append(context, LoopLedgerKind, stageId: after.ReviewStage, actionKey: after.ActionKey,
                outcome: after.Resolution, reasonCode: after.ResolvedBy);
            Add(context, LoopEventType, DesktopReviewSettle.EventData(workflowId, after), after.ReviewStage);
        }

        if (DesktopReviewSettle.JustAccepted(before, after))
            DesktopEventLedger.Append(context, DesktopRunEventKinds.ActionOutcome, stageId: after.ReviewStage,
                actionKey: after.GoverningActionKey, actionOutcome: "approved", reasonCode: DesktopReviewSettle.ReasonApproval);
    }

    public const string RoundLedgerKind = "review.round_judged";
    public const string RoundEventType = "REVIEW.LOOP.ROUND_JUDGED";

    /// <summary>
    /// Records one judged review round when <paramref name="after"/> has a round <paramref name="before"/>
    /// did not: progress or why not, the strikes, and whether the test-count and change checks ran or
    /// were skipped because the client did not report them (never skipped silently).
    /// </summary>
    public static void RecordRound(ActivityExecutionContext context, string workflowId, string stage, ReviewLoop? before, ReviewLoop? after)
    {
        // Each judged round raises the count; a direction resets it to 0 (no round judged then).
        if (after is null || after.Rounds == 0 || (before is not null && before.Rounds == after.Rounds)) return;
        DesktopEventLedger.Append(context, RoundLedgerKind, stageId: stage,
            outcome: after.LastReason ?? "progress", reasonCode: after.Strikes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        Add(context, RoundEventType, RoundData(workflowId, stage, after), stage);
    }

    public static Dictionary<string, object?> RoundData(string workflowId, string stage, ReviewLoop loop) => new()
    {
        ["workflowId"] = workflowId,
        ["stage"] = stage,
        ["round"] = loop.Rounds,
        ["strikes"] = loop.Strikes,
        ["progress"] = loop.LastReason is null,
        ["reason"] = loop.LastReason,
        ["openIds"] = loop.OpenIds.ToList(),
        ["repeatedIds"] = loop.Repeated.ToList(),
        ["testsCountCheck"] = loop.TestsCountChecked ? "checked" : "skipped",
        ["changeCheck"] = loop.ChangeChecked ? "checked" : "skipped",
    };

    internal static void Add(ActivityExecutionContext context, string eventType, Dictionary<string, object?> data, string stage)
    {
        var time = context.GetService<TimeProvider>() ?? TimeProvider.System;
        var ev = new TammaEvent
        {
            EventType = eventType,
            Status = "info",
            Timestamp = time.GetUtcNow().UtcDateTime,
            ActivityId = context.Activity.Id,
            ActivityName = context.Activity.Name ?? context.Activity.Type,
            WorkflowInstanceId = context.WorkflowExecutionContext.Id,
            Data = data,
            Tags = new Dictionary<string, object?> { ["component"] = "brain-cell", ["stage"] = stage },
        };
        var transient = context.WorkflowExecutionContext.TransientProperties;
        if (!transient.TryGetValue(EventDrain.EventsKey, out var existing) || existing is not List<TammaEvent> events)
        {
            events = new List<TammaEvent>();
            transient[EventDrain.EventsKey] = events;
        }
        events.Add(ev);
    }
}
