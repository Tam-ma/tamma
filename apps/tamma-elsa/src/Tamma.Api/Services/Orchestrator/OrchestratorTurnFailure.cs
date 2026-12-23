using Tamma.Api.Services.Agents;
using Tamma.Api.Services.PromptStore;
using Tamma.Core.Providers;
using Tamma.Core.Text;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Why an Orchestrator turn failed, in fixed words: what a decision, its saved reason and a chat reply may say. A provider's
/// own error text can quote the request, so it is never used.
/// </summary>
internal static class OrchestratorTurnFailure
{
    /// <summary>The provider could not be reached, or did not answer in time.</summary>
    public const string Unreachable = "PROVIDER_UNREACHABLE";

    /// <summary>The provider refused this model or request (HTTP 403 or 404), though not the key or the account.</summary>
    public const string RequestRefused = "PROVIDER_REQUEST_REFUSED";

    private const string TryAgain = "Try again.";
    private const string CheckKey = "Ask an admin to check the provider's key.";
    private const string CheckAccount = "Ask an admin to check the account at the provider.";
    private const string CheckPrompt = "Ask an admin to check the Orchestrator's prompt.";

    /// <summary>Per code: what went wrong, and what a person in the chat can do about it.</summary>
    private static readonly IReadOnlyDictionary<string, (string Why, string Next)> Words =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            [AgentRunFailureCodes.ProviderError] = ("the AI provider answered with an error", TryAgain),
            [Unreachable] = ("the AI provider could not be reached", TryAgain),
            [AgentRunFailureCodes.EmptyReply] = ("the AI provider gave an empty answer", TryAgain),
            [CodeOf(ProviderFailureReasons.KeyRefused)] = ("the AI provider did not accept its key", CheckKey),
            [CodeOf(ProviderFailureReasons.SignedOut)] = ("the AI provider's sign-in is missing or has expired", CheckAccount),
            [CodeOf(ProviderFailureReasons.PaymentPastDue)] = ("the AI provider reported a billing problem", CheckAccount),
            [CodeOf(ProviderFailureReasons.SubscriptionUnusable)] = ("the account at the AI provider cannot be used", CheckAccount),
            [CodeOf(ProviderFailureReasons.UsedUp)] = ("the usage limit at the AI provider is used up", CheckAccount),
            [RequestRefused] = ("the AI provider refused the chosen model or the request", "Ask an admin to check the Orchestrator's provider and model."),
            ["PROMPT.RESOLVE.NO_DEFAULT"] = ("the Orchestrator's prompt is missing", CheckPrompt),
            [PromptStoreService.UnavailableCode] = ("the Orchestrator's prompt could not be read", "Try again in a few minutes. If it keeps happening, ask an admin to check the Orchestrator's prompt."),
            ["BUDGET_EXCEEDED"] = ("the budget is used up", "Try again later, or ask an admin about the spending limit."),
            ["PROVIDER_CREDENTIAL_UNAVAILABLE"] = ("there is no working key for the AI provider", CheckKey),
            ["SaasProviderNotAllowed"] = ("the chosen AI provider cannot be used here", "Ask an admin to choose another provider."),
            ["TenantNotEntitled"] = ("your organization may not use the chosen AI provider", "Ask an admin to choose another provider."),
            [ModelStanding.WeakerModelOnly] = ("only a weaker model was available", "Ask an admin to choose a model for the Orchestrator."),
            [ModelStanding.ContextTooSmall] = ("the conversation does not fit the model", "Ask an admin to choose a larger model for the Orchestrator."),
        };

    /// <summary>The code of a failed provider call, from what was read where the provider's answer arrived. A lasting
    /// failure keeps its own code; <c>PROVIDER_ERROR</c> is one that may pass.</summary>
    public static string CodeOf(ProviderCallError? error)
    {
        var reason = ProviderFailureReasons.From(
            error?.Limit == ProviderLimitKind.UsedUp ? AgentRunFailureCodes.QuotaExhausted : null, error);
        if (reason != ProviderFailureReasons.Failed) return CodeOf(reason);
        return error?.Status switch
        {
            402 => CodeOf(ProviderFailureReasons.PaymentPastDue),
            403 or 404 => RequestRefused,
            _ => AgentRunFailureCodes.ProviderError,
        };
    }

    private static string CodeOf(string reason) => $"PROVIDER_{reason.ToUpperInvariant()}";

    /// <summary>For a decision: one sentence with the code. A code that is not listed is left out.</summary>
    public static string Text(string? code) => code is not null && Words.TryGetValue(code, out var known)
        ? $"The Orchestrator could not decide: {known.Why} ({code}). A person must decide."
        : "The Orchestrator could not decide: its turn failed. A person must decide.";

    /// <summary>For a chat reply: what went wrong and what the person can do.</summary>
    public static string ChatText(string? code) => code is not null && Words.TryGetValue(code, out var known)
        ? $"I can't answer right now: {known.Why}. {known.Next}"
        : $"I can't answer right now: something went wrong. {TryAgain}";
}
