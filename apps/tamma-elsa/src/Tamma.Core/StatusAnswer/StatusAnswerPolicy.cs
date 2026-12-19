using Tamma.Core.Actions;

namespace Tamma.Core.StatusAnswer;

/// <summary>
/// Story D15-26 Part A — action policy for the <c>status-answer</c> job:
/// <list type="bullet">
///   <item><c>gather</c> and <c>reconcile</c> (<c>researcher</c>) are strictly read-only (level 0 / 3).</item>
///   <item><c>agent.ask.person</c> is FORBIDDEN throughout <c>status-answer</c> — this flow answers the person,
///     never asks them clarifying questions.</item>
///   <item><c>fix-stale</c> performs orchestrator bookkeeping at normal matrix levels.</item>
/// </list>
/// </summary>
public static class StatusAnswerPolicy
{
    public const string WorkflowDefinitionId = "status-answer";

    /// <summary>Action key forbidden across the entire <c>status-answer</c> flow.</summary>
    public static readonly string AskPersonActionKey = ExternalEffect.AgentAskPerson.ToWire(); // "agent.ask.person"

    /// <summary>All action keys strictly forbidden during <c>status-answer</c>.</summary>
    public static readonly IReadOnlySet<string> ForbiddenActions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            ExternalEffect.AgentAskPerson.ToWire(),
            "effect:agent.ask.person",
            "workflow.ask_person",
        };

    /// <summary>Read-only action keys permitted during <c>gather</c> and <c>reconcile</c>.</summary>
    public static readonly IReadOnlySet<string> GatherReadOnlyActions =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "fs.read",
            "git.read",
            "forge.read",
            "tracker.read",
            "event_store.read",
            "decision_board.read",
            "workflow.inspect",
            "thread.read",
            "approval.read",
        };

    /// <summary>Whether <paramref name="actionKey"/> is forbidden during <c>status-answer</c>.</summary>
    public static bool IsForbidden(string? actionKey) =>
        !string.IsNullOrWhiteSpace(actionKey) && ForbiddenActions.Contains(actionKey.Trim());

    /// <summary>Whether <paramref name="actionKey"/> is permitted in read-only <c>gather</c>/<c>reconcile</c>.</summary>
    public static bool IsAllowedInGather(string? actionKey) =>
        !string.IsNullOrWhiteSpace(actionKey)
        && !IsForbidden(actionKey)
        && GatherReadOnlyActions.Contains(actionKey.Trim());

    /// <summary>Fail loud if a step attempts a forbidden action (e.g. <c>agent.ask.person</c>).</summary>
    public static void EnsureActionAllowed(string actionKey, string stepName)
    {
        if (IsForbidden(actionKey))
        {
            throw new InvalidOperationException(
                $"Action '{actionKey}' is forbidden during '{WorkflowDefinitionId}' (step '{stepName}'): " +
                "status-answer answers the person from live sources and must never ask the person.");
        }

        if ((string.Equals(stepName, "gather", StringComparison.OrdinalIgnoreCase)
             || string.Equals(stepName, "reconcile", StringComparison.OrdinalIgnoreCase))
            && !IsAllowedInGather(actionKey))
        {
            throw new InvalidOperationException(
                $"Action '{actionKey}' is not permitted in read-only step '{stepName}' of '{WorkflowDefinitionId}'.");
        }
    }
}
