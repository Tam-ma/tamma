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

/// <summary>
/// Routing for lasting errors (Rule D): carries the closed error reason and routes to the Orchestrator when
/// authorized, otherwise to the person. Does NOT invent the non-existent install action or install-tool flow;
/// <c>tool_missing</c> carries its reason and flags <see cref="LastingErrorRoute.MissingInstallAutomation"/>.
/// Pure and self-contained so it carries directly into the real-activity flow rebuild.
/// </summary>
public static class LastingErrorRouter
{
    /// <summary>
    /// Decides the lasting-error route for <paramref name="reasonCode"/>.
    /// Refusals (<c>action_denied</c>), unverified/already-applied risky actions, and repeated identical
    /// results (<c>same_result_after_answer</c>) always require the person regardless of authorization.
    /// </summary>
    public static LastingErrorRoute Route(
        string? reasonCode,
        bool orchestratorAuthorized,
        bool riskyActionUnverified = false)
    {
        var reason = string.IsNullOrWhiteSpace(reasonCode) ? StepErrorClassifier.StepFailed : reasonCode;

        // Unverified or already-applied risky actions must never be blindly retried by the Orchestrator.
        if (riskyActionUnverified || reason is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied)
            return new LastingErrorRoute(reason, LastingErrorTarget.Person);

        // Refusals and repeated identical results are never routed to the Orchestrator.
        if (reason is StepErrorClassifier.ActionDenied or "same_result_after_answer")
            return new LastingErrorRoute(reason, LastingErrorTarget.Person);

        // Missing tool: install action and install-tool flow do not exist yet — do not invent them.
        // Carry the reason; route to the Orchestrator only when the flow has an authorized path, else ask the person.
        if (reason == StepErrorClassifier.ToolMissing)
            return new LastingErrorRoute(
                reason,
                orchestratorAuthorized ? LastingErrorTarget.Orchestrator : LastingErrorTarget.Person,
                MissingInstallAutomation: true);

        return new LastingErrorRoute(
            reason,
            orchestratorAuthorized ? LastingErrorTarget.Orchestrator : LastingErrorTarget.Person);
    }
}
