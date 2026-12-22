using System.Text.RegularExpressions;
using Tamma.Activities.AgentDispatch.Models;

namespace Tamma.Activities.AgentDispatch;

/// <summary>
/// Why an agent run failed, as its events and logs say it: a reason code and fixed words. What
/// the agent, a provider or the platform wrote stays in the activity's <c>ErrorMessage</c>
/// output, for the workflow's next step.
/// </summary>
public static partial class AgentRunFailure
{
    public const string TimedOut = "timed_out";
    public const string SignalUnreadable = "signal_unreadable";
    public const string CollectFailed = "collect_failed";
    /// <summary>The run could not be sent; <c>errorCode</c> says more when the API gave one.</summary>
    public const string NotDispatched = MissingTool.NotDispatchedReason;
    public const string NotConfigured = "not_configured";
    public const string UnsupportedInPool = "unsupported_in_pool";
    public const string StoppedByPerson = "stopped_by_person";
    public const string NoAnswer = MissingTool.NoAnswerReason;

    /// <summary>The reason of a collected result: its failure kind, else what the result itself shows.</summary>
    public static string ReasonOf(AgentExecutionResult result) =>
        AgentFailureKinds.Normalize(result.FailureKind)
        ?? (result.ErrorMessage?.StartsWith(AgentResultCollectorService.CollectionUnavailableMarker, StringComparison.Ordinal) == true
            ? CollectFailed
            : AgentFailureKinds.AgentFailed);

    /// <summary>The reason in fixed words. An unknown one is only "The agent run failed.".</summary>
    public static string Describe(string? reason) => reason switch
    {
        TimedOut => "The agent run timed out with no completion signal.",
        SignalUnreadable => "The completion signal of the agent run was missing or unreadable.",
        CollectFailed => "The result of the agent run could not be collected.",
        NotDispatched => "The agent run could not be dispatched.",
        NotConfigured => "The engine has no service registered to run agents.",
        UnsupportedInPool => "This engine pool does not run agents on GitHub Actions.",
        StoppedByPerson => "A person stopped the task.",
        NoAnswer => "No answer was given in time, so the task ended.",
        MissingTool.AfterAnswerReason => "A program is missing again after the person's answer, so Tamma does not ask again.",
        AgentFailureKinds.QuotaExhausted => "The provider's usage limit is used up.",
        AgentFailureKinds.RateLimited => "The provider's rate limit was hit.",
        AgentFailureKinds.ModelUnavailable => "The model is not available to the key.",
        AgentFailureKinds.MissingTool => "The agent needed a program it could not install.",
        AgentFailureKinds.WaitingOnPerson => "The agent asked a person a question.",
        _ => "The agent run failed.",
    };

    /// <summary>The API's failure code (<c>RUNNER_OUTDATED</c>); null for anything that is not one.</summary>
    public static string? Code(string? errorCode) =>
        errorCode is not null && ErrorCode().IsMatch(errorCode) ? errorCode : null;

    [GeneratedRegex(@"\A[A-Z][A-Z0-9_]{0,63}\z")]
    private static partial Regex ErrorCode();
}
