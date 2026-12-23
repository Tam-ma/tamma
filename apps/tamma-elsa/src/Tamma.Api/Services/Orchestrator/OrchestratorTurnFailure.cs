using Tamma.Core.Providers;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Why an Orchestrator turn failed, in fixed words: what a decision and its saved reason may say. A provider's own error text
/// can quote the request, so it is never used.
/// </summary>
internal static class OrchestratorTurnFailure
{
    private static readonly IReadOnlyDictionary<string, string> Words = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["PROVIDER_ERROR"] = "the AI provider answered with an error",
        ["BUDGET_EXCEEDED"] = "the budget is used up",
        [ModelStanding.WeakerModelOnly] = "only a weaker model was available",
        [ModelStanding.ContextTooSmall] = "the conversation does not fit the model",
    };

    /// <summary>One sentence with the code. A code that is not listed is left out.</summary>
    public static string Text(string? code) => code is not null && Words.TryGetValue(code, out var why)
        ? $"The Orchestrator could not decide: {why} ({code}). A person must decide."
        : "The Orchestrator could not decide: its turn failed. A person must decide.";
}
