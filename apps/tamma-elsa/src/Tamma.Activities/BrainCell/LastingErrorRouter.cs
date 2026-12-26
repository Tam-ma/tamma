namespace Tamma.Activities.BrainCell;

/// <summary>Who handles a lasting step error when no automatic fix action/flow is wired yet.</summary>
public enum LastingErrorTarget
{
    /// <summary>The Orchestrator is authorized to handle or route the error.</summary>
    Orchestrator,

    /// <summary>The person must decide.</summary>
    Person,
}

/// <param name="ReasonCode">Closed lasting-error reason carried to the wait, event, or escalation.</param>
/// <param name="Target">Whether the Orchestrator may handle it or the person must be asked.</param>
/// <param name="MissingInstallAutomation">
/// True when the error is <c>tool_missing</c> and neither a known install action nor the install-tool flow exists yet.
/// </param>
public sealed record LastingErrorRoute(
    string ReasonCode,
    LastingErrorTarget Target,
    bool MissingInstallAutomation = false);

/// <summary>What to do with the result of <c>brain/tool-availability/1.0.1.json</c>.</summary>
public enum ToolAvailabilityAction
{
    /// <summary>Repeat the step that needed the tool (tool available, alternative found, proceed without, or person requested install).</summary>
    RepeatStep,

    /// <summary>Tool is not available or outcome is not person-verified: ask the person (do not repeat blindly).</summary>
    AskPerson,

    /// <summary>The person explicitly stopped the work in <c>tool-availability</c>.</summary>
    StopRun,
}

/// <param name="Outcome">Declared outcome from <c>tool-availability</c> (<c>available</c>, <c>alternative</c>, <c>proceed_without</c>, <c>install_requested</c>, <c>not_available</c>, <c>stopped_by_person</c>).</param>
/// <param name="Action">Whether the caller repeats the step, asks the person, or stops the run.</param>
/// <param name="StepNote">Guidance passed into the repeated step when <paramref name="Action"/> is <see cref="ToolAvailabilityAction.RepeatStep"/>.</param>
public sealed record ToolAvailabilityRoute(string Outcome, ToolAvailabilityAction Action, string? StepNote = null);

/// <summary>
/// Routing for lasting errors (updated owner rules, POINT2.md):
/// <list type="bullet">
///   <item>Order for every stop: Orchestrator first if authorized (and not already tried on this same result), then the person.</item>
///   <item>Unverified / already-applied risky actions (after Desktop's <c>check_effect</c>): Orchestrator first if authorized, then person; never blindly repeated.</item>
///   <item>Missing tool: carries <c>tool_missing</c> and accepts the 6 outcomes of <c>brain/tool-availability/1.0.1.json</c>
///   (<c>available</c>, <c>alternative</c>, <c>proceed_without</c>, <c>install_requested</c>, <c>not_available</c>, <c>stopped_by_person</c>);
///   never invents an install action or flow.</item>
/// </list>
/// Pure and self-contained so it carries directly into the real-activity flow rebuild.
/// </summary>
public static class LastingErrorRouter
{
    public const string ToolOutcomeAvailable = "available";
    public const string ToolOutcomeAlternative = "alternative";
    public const string ToolOutcomeProceedWithout = "proceed_without";
    public const string ToolOutcomeInstallRequested = "install_requested";
    public const string ToolOutcomeNotAvailable = "not_available";
    public const string ToolOutcomeStoppedByPerson = "stopped_by_person";

    /// <summary>
    /// Decides the lasting-error route for <paramref name="reasonCode"/>.
    /// Explicit policy refusals (<c>action_denied</c>) and repeated same results where the Orchestrator already used its
    /// single answer (<paramref name="sameResultAlreadyAutoAnswered"/> = true) always require the person.
    /// For every other stop (including <c>risky_action_unverified</c> and <c>action_already_applied</c> after Desktop check),
    /// the Orchestrator tries first if authorized, then the person.
    /// </summary>
    public static LastingErrorRoute Route(
        string? reasonCode,
        bool orchestratorAuthorized,
        bool sameResultAlreadyAutoAnswered = false)
    {
        var reason = string.IsNullOrWhiteSpace(reasonCode) ? StepErrorClassifier.StepFailed : reasonCode;

        // Explicit policy refusals and second occurrence of the same result after Orchestrator already answered go to the person.
        if (reason == StepErrorClassifier.ActionDenied || sameResultAlreadyAutoAnswered)
            return new LastingErrorRoute(reason, LastingErrorTarget.Person);

        // Missing tool: pass on the reason; tool-availability/1.0.1.json handles lookup/install request (install action lives in Desktop).
        if (reason == StepErrorClassifier.ToolMissing)
            return new LastingErrorRoute(
                reason,
                orchestratorAuthorized ? LastingErrorTarget.Orchestrator : LastingErrorTarget.Person,
                MissingInstallAutomation: true);

        return new LastingErrorRoute(
            reason,
            orchestratorAuthorized ? LastingErrorTarget.Orchestrator : LastingErrorTarget.Person);
    }

    /// <summary>
    /// Interprets the declared outcome of <c>brain/tool-availability/1.0.1.json</c> and decides whether to repeat the step.
    /// <c>install_requested</c> and <c>stopped_by_person</c> are honored ONLY when <paramref name="endedByPerson"/> is true
    /// (matching <c>desktop-coding</c> 2.0.0's safety rule).
    /// </summary>
    public static ToolAvailabilityRoute RouteToolAvailabilityResult(string? result, bool endedByPerson)
        => result switch
        {
            ToolOutcomeAvailable => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.RepeatStep,
                "The missing tool was looked into (available): it can be used. Repeat the step with it."),
            ToolOutcomeAlternative => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.RepeatStep,
                "The missing tool was looked into (alternative): use the alternative tool that was found."),
            ToolOutcomeProceedWithout => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.RepeatStep,
                "The missing tool was looked into (proceed_without): repeat the step without the skipped checks."),
            ToolOutcomeInstallRequested when endedByPerson => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.RepeatStep,
                "The person chose to install the missing tool (install_requested). Run the install action under the run's approval rules, then repeat the step."),
            ToolOutcomeStoppedByPerson when endedByPerson => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.StopRun),
            ToolOutcomeNotAvailable => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.AskPerson),
            _ => new ToolAvailabilityRoute(
                string.IsNullOrWhiteSpace(result) ? ToolOutcomeNotAvailable : result,
                ToolAvailabilityAction.AskPerson),
        };
}
