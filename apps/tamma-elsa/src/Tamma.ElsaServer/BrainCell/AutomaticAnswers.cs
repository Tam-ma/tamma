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

    /// <summary>Set to <c>true</c> while the open wait was handed to the person (<see cref="PendingHumanWait.HandedOver"/>): only an explicit person answers it, for every client.</summary>
    public const string HandedOverProperty = "Tamma:BrainCell:WaitHandedOver";

    /// <summary>Stopping the work is always the person's.</summary>
    public const string Abort = "abort";

    /// <summary>"Hand it to a person". From the person it ends the run; from the Orchestrator it is the question that changes hands (<see cref="HandOver"/>).</summary>
    public const string Escalate = "escalate";

    /// <summary>Re-run Desktop's read-only <c>check_effect</c> on <c>risky_action_unverified</c> (never a blind repeat).</summary>
    public const string ChoiceCheckAgain = "check_again";

    /// <summary>Person-only confirmation that an unverified external action already happened, allowing the run to continue.</summary>
    public const string ChoiceConfirmDone = "confirm_done";

    /// <summary>Closed options for <c>risky_action_unverified</c> / <c>action_already_applied</c>: check again, person confirms done, or stop (NO blind retry).</summary>
    public static IReadOnlyList<DesktopWaitOption> RiskyUnverifiedOptions() => new[]
    {
        new DesktopWaitOption(ChoiceCheckAgain, "Check again whether the action happened"),
        new DesktopWaitOption(ChoiceConfirmDone, "Continue: I confirmed the action already happened"),
        new DesktopWaitOption(Abort, "Stop this work"),
    };

    /// <summary>
    /// The same wait, now the person's alone, when the Orchestrator chose to hand it over (explicit <c>escalate</c>),
    /// sent ANY explicit automatic answer (including <c>abort</c>, <c>stop</c>, <c>deny</c>, <c>decline</c>,
    /// <c>needs-human</c>, <c>skip</c>, etc.) on a <see cref="PendingHumanWait.PersonOnly"/> wait that has not been
    /// handed over yet (so released Desktops v0.1.70–v0.1.76 leave <c>RESPOND</c> and show the card to the person
    /// instead of getting stuck on HTTP 400), or when a pre-v0.1.66 authorless (<see cref="DesktopLoopSettle.ByUnknown"/>)
    /// non-stop retry hits a <see cref="PendingHumanWait.PersonOnly"/> wait at the retry limit; null for any other answer.
    /// </summary>
    public static PendingHumanWait? HandOver(PendingHumanWait? wait, bool timedOut, string? choice, string by)
        => !timedOut && wait is not null
           && ((by == DesktopLoopSettle.ByOrchestrator && IsEscalate(choice) && wait.Options.Any(o => IsEscalate(o.Id)))
               || (by == DesktopLoopSettle.ByOrchestrator && wait.PersonOnly && !wait.HandedOver)
               || (by == DesktopLoopSettle.ByUnknown && wait.PersonOnly && !wait.HandedOver && !IsStopChoice(choice) && !IsEscalate(choice)))
            ? wait with { PersonOnly = true, HandedOver = true } : null;

    /// <summary>True when <paramref name="choice"/> ends/stops the run (used only for authorless compatibility checks; explicit <c>auto</c> stops on <see cref="PendingHumanWait.PersonOnly"/> waits always hand over).</summary>
    public static bool IsStopChoice(string? choice)
        => choice?.Trim().ToLowerInvariant() is Abort or "stop" or "deny" or "decline" or "needs-human" or "needs_human";

    /// <summary>
    /// Reads the one saved rule (<see cref="DesktopStepMailbox.KeepCountsOnAutoRetryProperty"/>) for whether
    /// this run uses the #910 automatic-retry and same-result rules. Children of old parents receive <c>"false"</c>
    /// from the bridge so parent and child always agree.
    /// </summary>
    public static bool KeepCountsOnAutoRetry(ActivityExecutionContext context)
        => !context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.KeepCountsOnAutoRetryProperty, out var raw)
           || DesktopStepMailbox.ExtractString(raw) != "false";

    private static bool IsEscalate(string? choice) => string.Equals(choice?.Trim(), Escalate, StringComparison.OrdinalIgnoreCase);

    /// <summary>True when <paramref name="by"/> may pick <paramref name="choice"/>. A missing author is not a person.</summary>
    public static bool Allows(IEnumerable<DesktopWaitOption>? options, AnsweredBy? by, string choice)
        => by == AnsweredBy.User
           || (by == AnsweredBy.Auto && !IsAbort(choice)
               && options?.Any(o => o.Orchestrator && string.Equals(o.Id, choice, StringComparison.OrdinalIgnoreCase)) == true);

    public static bool IsAbort(string choice) => string.Equals(choice, Abort, StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The wait's options with the Orchestrator's marked. A wait that is not named here has none but <see cref="Escalate"/>,
    /// which is always there until the person has it, so a client that reads the marks never sends an answer the person must give.
    /// </summary>
    /// <param name="assumptions">What the wait shows as assumed (<see cref="DesktopAssumptions.WaitProperty"/>).</param>
    /// <param name="roundLeft">One more round here needs no person (<see cref="RoundProperty"/>).</param>
    /// <param name="personOnly">None is the Orchestrator's any more (<see cref="PersonOnlyProperty"/>).</param>
    public static IReadOnlyList<DesktopWaitOption> Mark(
        string? workflowId, DesktopStepDirective wait, IReadOnlyList<Assumption>? assumptions, bool roundLeft, bool personOnly = false)
        => (wait.Options ?? Array.Empty<DesktopWaitOption>())
            // Of a disputed refusal the flow's routes say it, so the run marked them itself.
            .Select(o => workflowId == DesktopCodingPolicy.WorkflowId && wait.WaitReasonCode == DesktopCodingPolicy.RefusalDisputed ? o
                : o with { Orchestrator = !personOnly && !IsAbort(o.Id) && (IsEscalate(o.Id) || MayPick(workflowId, wait, o.Id, assumptions, roundLeft)) })
            .ToList();

    private static bool MayPick(string? workflowId, DesktopStepDirective wait, string option, IReadOnlyList<Assumption>? assumptions, bool roundLeft)
        => (roundLeft && wait.WaitReasonCode == DesktopCyclePolicy.SameResultAfterAnswer
            && (option == DesktopLoopSettle.ChoiceRetry || option == ChoiceCheckAgain))
        || (IsRetryableLastingErrorReason(wait.WaitReasonCode) && option == DesktopLoopSettle.ChoiceRetry)
        || (wait.WaitReasonCode == StepErrorClassifier.RiskyActionUnverified && option == ChoiceCheckAgain)
        || workflowId switch
        {
            DesktopRequirementsPolicy.WorkflowId => (wait.WaitReasonCode, option) switch
            {
                (DesktopRequirementsPolicy.ReasonQuestions, DesktopRequirementsPolicy.ChoiceAnswer) => true,
                (DesktopRequirementsPolicy.ReasonUnsettled, DesktopRequirementsPolicy.ChoiceAnswer) => roundLeft,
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

    private static bool IsRetryableLastingErrorReason(string? reasonCode)
        => reasonCode is StepErrorClassifier.TemporaryErrorExhausted
            or StepErrorClassifier.RetryAfterExceedsWindow
            or StepErrorClassifier.ToolMissing
            or StepErrorClassifier.AccountLimit;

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
        if (wait?.HandedOver == true) context.WorkflowExecutionContext.Properties[HandedOverProperty] = "true";
        else context.WorkflowExecutionContext.Properties.Remove(HandedOverProperty);
    }

    /// <summary>True when the answer that resumed the run is not the person's and its client declared <c>marked_answers</c>. An older client's answers count as before.</summary>
    public static bool KeepsCounters(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropMarkedAnswers, out var marked)
           && DesktopStepMailbox.ExtractString(marked) == "true"
           && DesktopAuthors.Of(context) != DesktopLoopSettle.ByPerson;

    /// <summary>Reads and clears any lasting-error reason recorded by <see cref="WaitForDesktopStepActivity"/> for this step.</summary>
    public static string? ConsumeLastingErrorReason(ActivityExecutionContext context)
    {
        if (!context.WorkflowExecutionContext.Properties.TryGetValue(DesktopStepMailbox.LastingErrorReasonProperty, out var raw))
            return null;
        context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.LastingErrorReasonProperty);
        return DesktopStepMailbox.ExtractString(raw);
    }

    /// <summary>Builds a concise question for a lasting step error on a coded flow.</summary>
    public static string FormatLastingErrorQuestion(string stage, string reasonCode) => reasonCode switch
    {
        StepErrorClassifier.RiskyActionUnverified =>
            $"The {stage} step hit an error, and Tamma could not verify whether its external action already happened. Check again, confirm done (records your confirmation that '{stage}' completed externally without automated verification), or stop?",
        StepErrorClassifier.ActionAlreadyApplied =>
            $"The {stage} step's external action appears to have already happened, or normal step checks could not be confirmed. Check again, confirm done (records your confirmation that '{stage}' completed externally without automated verification), or stop?",
        StepErrorClassifier.RetryAfterExceedsWindow =>
            $"The {stage} step was asked to wait longer than its retry window allows. Fix what stops it or wait and continue, or stop?",
        StepErrorClassifier.TemporaryErrorExhausted =>
            $"The {stage} step still hit a temporary error after all automatic retries. Fix what stops it and continue, or stop?",
        StepErrorClassifier.ToolMissing =>
            $"The {stage} step failed because a required tool is missing. Install the tool on this computer and continue, or stop?",
        StepErrorClassifier.AccountLimit =>
            $"All usable accounts for the {stage} step hit their account limit. Restore or add an account and try again, or stop?",
        _ =>
            $"The {stage} step stopped with error '{reasonCode}'. Fix what stops it on this computer and continue, or stop?",
    };

    /// <summary>Also when the run went on with assumptions and none was listed: nobody said that they are harmless.</summary>
    private static bool MayChangeExisting(DesktopStepDirective wait, IReadOnlyList<Assumption>? assumptions)
        => assumptions is { Count: > 0 } ? assumptions.Any(a => !a.KeepsExisting) : wait.Assumed == true;
}
