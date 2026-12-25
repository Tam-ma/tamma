using Elsa.Workflows;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Which options of a coded flow's wait the client's Orchestrator may pick (<c>answered_by: auto</c>). Only for a run
/// whose client declared <see cref="BrainCellCapabilities.MarkedAnswers"/>: an older client sends unmarked answers its
/// autonomy level allows, and sends a refused one again for ever, so its waits stay as they were. A deadline changes
/// nothing: when it passes, the wait takes its own expiry path.
/// </summary>
public static class AutomaticAnswers
{
    /// <summary>Set to <c>true</c> while the open wait has a round left that needs no person (<see cref="PendingHumanWait.AutomaticRound"/>).</summary>
    public const string RoundProperty = "Tamma:BrainCell:WaitAutomaticRound";

    /// <summary>Set to <c>true</c> while the open wait is the person's alone (<see cref="PendingHumanWait.PersonOnly"/>).</summary>
    public const string PersonOnlyProperty = "Tamma:BrainCell:WaitPersonOnly";

    /// <summary>Stopping the work is always the person's.</summary>
    public const string Abort = "abort";

    /// <summary>True when <paramref name="by"/> may pick <paramref name="choice"/>. A missing author is not a person.</summary>
    public static bool Allows(IEnumerable<DesktopWaitOption>? options, AnsweredBy? by, string choice)
        => by == AnsweredBy.User
           || (by == AnsweredBy.Auto && !IsAbort(choice)
               && options?.Any(o => o.Orchestrator && string.Equals(o.Id, choice, StringComparison.OrdinalIgnoreCase)) == true);

    public static bool IsAbort(string choice) => string.Equals(choice, Abort, StringComparison.OrdinalIgnoreCase);

    /// <summary>The wait's options with the Orchestrator's marked. A wait that is not named here has none.</summary>
    /// <param name="assumptions">What the wait shows as assumed (<see cref="DesktopAssumptions.WaitProperty"/>).</param>
    /// <param name="roundLeft">One more round here needs no person (<see cref="RoundProperty"/>).</param>
    /// <param name="personOnly">None is the Orchestrator's any more (<see cref="PersonOnlyProperty"/>).</param>
    public static IReadOnlyList<DesktopWaitOption> Mark(
        string? workflowId, DesktopStepDirective wait, IReadOnlyList<Assumption>? assumptions, bool roundLeft, bool personOnly = false)
        => (wait.Options ?? Array.Empty<DesktopWaitOption>())
            // Of a disputed refusal the flow's routes say it, so the run marked them itself.
            .Select(o => workflowId == DesktopCodingPolicy.WorkflowId && wait.WaitReasonCode == DesktopCodingPolicy.RefusalDisputed ? o
                : o with { Orchestrator = !personOnly && !IsAbort(o.Id) && MayPick(workflowId, wait, o.Id, assumptions, roundLeft) })
            .ToList();

    private static bool MayPick(string? workflowId, DesktopStepDirective wait, string option, IReadOnlyList<Assumption>? assumptions, bool roundLeft)
        => workflowId switch
        {
            DesktopRequirementsPolicy.WorkflowId => (wait.WaitReasonCode, option) switch
            {
                (DesktopRequirementsPolicy.ReasonQuestions, DesktopRequirementsPolicy.ChoiceAnswer) => true,
                (DesktopRequirementsPolicy.ReasonUnsettled, DesktopRequirementsPolicy.ChoiceAnswer) => roundLeft,
                // Leaves it to the person, once; the run goes on. Always marked until then, so a client that reads the marks never sends an answer the person must give.
                (DesktopRequirementsPolicy.ReasonUnsettled, DesktopRequirementsPolicy.ChoiceEscalate) => true,
                ("requirements_review", DesktopRequirementsPolicy.ChoiceChange) => roundLeft,
                ("requirements_review", DesktopRequirementsPolicy.ChoiceApprove) => !MayChangeExisting(wait, assumptions),
                _ => false,
            },
            // More work within the limits only. Every other retry starts the attempts over, which is the person's.
            DesktopCodingPolicy.WorkflowId => option == DesktopLoopSettle.ChoiceRetry
                && (wait.WaitReasonCode == "needs_debug" || MayRetry(wait, roundLeft)),
            DesktopDebugPolicy.WorkflowId => option switch
            {
                DesktopDebugPolicy.ChoiceAnswer or DesktopDebugPolicy.ChoiceProceed or DesktopDebugPolicy.ChoiceNoRepro => true,
                DesktopDebugPolicy.ChoiceRetry => MayRetry(wait, roundLeft),
                _ => false,
            },
            _ => false,
        };

    /// <summary>One each: past a blocked step, where the counters stay (<see cref="KeepsCounters"/>), until a step succeeds; and in a stuck review.</summary>
    private static bool MayRetry(DesktopStepDirective wait, bool roundLeft)
        => roundLeft && wait.WaitReasonCode is ("blocked" or DesktopReviewProgress.StuckReason or DesktopReviewSettle.ReasonApproval);

    /// <summary>Puts on the run who may answer the open wait, or takes it off. A property, so a flow version that knows nothing of it needs no change.</summary>
    public static void SetOnWait(ActivityExecutionContext context, PendingHumanWait? wait)
    {
        if (wait?.AutomaticRound == true) context.WorkflowExecutionContext.Properties[RoundProperty] = "true";
        else context.WorkflowExecutionContext.Properties.Remove(RoundProperty);
        if (wait?.PersonOnly == true) context.WorkflowExecutionContext.Properties[PersonOnlyProperty] = "true";
        else context.WorkflowExecutionContext.Properties.Remove(PersonOnlyProperty);
    }

    /// <summary>True when the answer that resumed the run is not the person's and its client declared <c>marked_answers</c>. An older client's answers count as before.</summary>
    public static bool KeepsCounters(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropMarkedAnswers, out var marked)
           && DesktopStepMailbox.ExtractString(marked) == "true"
           && DesktopAuthors.Of(context) != DesktopLoopSettle.ByPerson;

    /// <summary>Also when the run went on with assumptions and none was listed: nobody said that they are harmless.</summary>
    private static bool MayChangeExisting(DesktopStepDirective wait, IReadOnlyList<Assumption>? assumptions)
        => assumptions is { Count: > 0 } ? assumptions.Any(a => !a.KeepsExisting) : wait.Assumed == true;
}
