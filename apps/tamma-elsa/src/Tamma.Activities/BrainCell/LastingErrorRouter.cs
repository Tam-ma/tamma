namespace Tamma.Activities.BrainCell;

/// <summary>Who handles a lasting step error once automatic retries stop.</summary>
public enum LastingErrorTarget
{
    /// <summary>The Orchestrator tries first when it has authority; falls back to the person.</summary>
    Orchestrator,

    /// <summary>Only the person may decide (explicit policy denial, or same result repeated after Orchestrator already answered).</summary>
    Person,

    /// <summary>Stop/escalate immediately without asking anyone (e.g. account_limit before Desktop changes account).</summary>
    Stop,
}

/// <param name="ReasonCode">Closed lasting error reason code to carry on the wait or escalation.</param>
/// <param name="Target">Who handles the stop.</param>
/// <param name="MissingInstallAutomation">True when the reason is <c>tool_missing</c> (handled via <c>tool-availability</c> flow; install action lives in Desktop).</param>
public sealed record LastingErrorRoute(
    string ReasonCode,
    LastingErrorTarget Target,
    bool MissingInstallAutomation = false);

/// <summary>What the cell should do after the <c>brain/tool-availability/1.0.1.json</c> flow finishes.</summary>
public enum ToolAvailabilityAction
{
    /// <summary>Repeat the step that needed the tool (tool is ready, alternative found, proceed without, or person requested install).</summary>
    RepeatStep,

    /// <summary>Ask the person how to proceed (tool is not available, or install_requested without person approval).</summary>
    AskPerson,

    /// <summary>Stop the run cleanly (the person explicitly chose to stop in the tool-availability flow).</summary>
    StopRun,
}

/// <param name="Outcome">Closed outcome reported by <c>brain/tool-availability/1.0.1.json</c>.</param>
/// <param name="Action">Whether to repeat the step, ask the person, or stop the run.</param>
/// <param name="StepNote">Optional closed note carried into the repeated step brief.</param>
public sealed record ToolAvailabilityRoute(
    string Outcome,
    ToolAvailabilityAction Action,
    string? StepNote = null);

/// <summary>
/// Routes lasting step errors per <c>POINT2.md</c> and Round-3 rules:
/// <list type="bullet">
///   <item><c>account_limit</c>: never leads to a check or a question before Desktop changes the account (<see cref="LastingErrorTarget.Stop"/>).</item>
///   <item>Every other stop: Orchestrator tries first when authorized, then the person.</item>
///   <item>Same result again: Orchestrator may answer once; if it comes back again, the person decides.</item>
///   <item>Missing tool: carries <c>tool_missing</c>; accepts all 6 outcomes of <c>brain/tool-availability/1.0.1.json</c> and repeats the step where allowed.</item>
/// </list>
/// </summary>
public static class LastingErrorRouter
{
    public const string ToolOutcomeAvailable = "available";
    public const string ToolOutcomeAlternative = "alternative";
    public const string ToolOutcomeProceedWithout = "proceed_without";
    public const string ToolOutcomeInstallRequested = "install_requested";
    public const string ToolOutcomeNotAvailable = "not_available";
    public const string ToolOutcomeStoppedByPerson = "stopped_by_person";

    public static LastingErrorRoute Route(
        string? reasonCode,
        bool orchestratorAuthorized,
        bool sameResultAlreadyAutoAnswered = false)
    {
        var reason = string.IsNullOrWhiteSpace(reasonCode) ? StepErrorClassifier.StepFailed : reasonCode;

        // Round-4 Point 8: account_limit means ALL usable accounts are exhausted (Desktop already switched accounts locally);
        // it waits as a lasting error (Orchestrator if authorized and not already auto-answered on same result, else person) with "retry".
        // Explicit policy refusals and second occurrence of the same result after Orchestrator already answered go to the person.
        if (reason == StepErrorClassifier.ActionDenied || sameResultAlreadyAutoAnswered)
            return new LastingErrorRoute(reason, LastingErrorTarget.Person);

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
    /// <c>install_requested</c> and <c>stopped_by_person</c> are honored ONLY when <paramref name="endedByPerson"/> is true.
    /// </summary>
    public static ToolAvailabilityRoute RouteToolAvailabilityResult(
        string? result,
        bool endedByPerson,
        bool allowInstallRequested = true)
        => result switch
        {
            ToolOutcomeAvailable => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.RepeatStep,
                "The missing tool was looked into (available): it can be used. Go on with it."),
            ToolOutcomeAlternative => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.RepeatStep,
                "The missing tool was looked into (alternative): use the other tool that was named."),
            ToolOutcomeProceedWithout => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.RepeatStep,
                "The missing tool was looked into (proceed_without): go on without the checks that need it."),
            ToolOutcomeInstallRequested when allowInstallRequested && endedByPerson => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.RepeatStep,
                "The person chose to install the missing tool (install_requested). Install it the way they chose, as a normal action under the run's action levels, then go on with it."),
            ToolOutcomeStoppedByPerson when endedByPerson => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.StopRun),
            ToolOutcomeNotAvailable => new ToolAvailabilityRoute(
                result, ToolAvailabilityAction.AskPerson),
            _ => new ToolAvailabilityRoute(
                string.IsNullOrWhiteSpace(result) ? ToolOutcomeNotAvailable : result,
                ToolAvailabilityAction.AskPerson),
        };
}
