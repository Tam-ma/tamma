using Tamma.Core.Providers;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Why an Orchestrator turn failed, in fixed words: what a decision, its saved reason and a chat reply may say. A provider's
/// own error text can quote the request, so it is never used.
/// </summary>
internal static class OrchestratorTurnFailure
{
    private const string TryAgain = "Try again.";

    /// <summary>Per code: what went wrong, and what a person in the chat can do about it.</summary>
    private static readonly IReadOnlyDictionary<string, (string Why, string Next)> Words =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            ["PROVIDER_ERROR"] = ("the AI provider answered with an error", TryAgain),
            ["BUDGET_EXCEEDED"] = ("the budget is used up", "Try again later, or ask an admin about the spending limit."),
            ["PROVIDER_CREDENTIAL_UNAVAILABLE"] = ("there is no working key for the AI provider", "Ask an admin to check the provider's key."),
            ["SaasProviderNotAllowed"] = ("the chosen AI provider cannot be used here", "Ask an admin to choose another provider."),
            ["TenantNotEntitled"] = ("your organization may not use the chosen AI provider", "Ask an admin to choose another provider."),
            [ModelStanding.WeakerModelOnly] = ("only a weaker model was available", "Ask an admin to choose a model for the Orchestrator."),
            [ModelStanding.ContextTooSmall] = ("the conversation does not fit the model", "Ask an admin to choose a larger model for the Orchestrator."),
        };

    /// <summary>For a decision: one sentence with the code. A code that is not listed is left out.</summary>
    public static string Text(string? code) => code is not null && Words.TryGetValue(code, out var known)
        ? $"The Orchestrator could not decide: {known.Why} ({code}). A person must decide."
        : "The Orchestrator could not decide: its turn failed. A person must decide.";

    /// <summary>For a chat reply: what went wrong and what the person can do.</summary>
    public static string ChatText(string? code) => code is not null && Words.TryGetValue(code, out var known)
        ? $"I can't answer right now: {known.Why}. {known.Next}"
        : $"I can't answer right now: something went wrong. {TryAgain}";
}
