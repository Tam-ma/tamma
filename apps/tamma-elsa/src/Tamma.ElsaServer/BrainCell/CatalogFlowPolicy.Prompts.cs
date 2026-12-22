using System.Collections.Frozen;
using System.Text.Json.Serialization;
using Tamma.Api.Services.Agents;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// A prompt of the prompt store, by name. The client finds the text, with the person's or the project's
/// edits, and fills it in: neither the text nor its variables go through the cell.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogStagePrompt
{
    [JsonPropertyName("role")] public required string Role { get; init; }
    [JsonPropertyName("action")] public required string Action { get; init; }
}

/// <summary>Why the client could not use a step's prompt. The dot is part of the code.</summary>
public static class CatalogPromptReasons
{
    public const string NotFound = "prompt.not_found";
    public const string TemplateInvalid = "prompt.template_invalid";

    public static bool IsKnown(string? reason) => reason is NotFound or TemplateInvalid;
}

/// <summary>A stage that names a stored prompt (<c>prompt</c>, engine 13).</summary>
public static partial class CatalogFlowPolicy
{
    /// <summary>The prompt store's list. Tamma.Api does not start unless it has exactly one prompt file for each of these.</summary>
    private static readonly FrozenSet<(string Role, string Action)> s_storedPrompts = RolePhaseMap.EligibleActions
        .SelectMany(role => role.Value.Select(action => (role.Key.ToWire(), action.ToWire()))).ToFrozenSet();

    /// <summary>True for a version whose client must know <c>prompt</c>.</summary>
    public static bool NeedsStagePrompts(CatalogFlowSpec spec) => spec.Stages.Any(s => s.Prompt is not null);

    private static void ValidatePrompts(List<CatalogStageSpec> stages, List<string> errors)
    {
        foreach (var stage in stages)
        {
            // ValidateSubFlows refuses it on a stage without a step of its own.
            if (stage.Prompt is not { } prompt || stage.SubFlow is not null) continue;
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (!stage.IsAiStage) Error("prompt is only allowed on work and review_vote stages");
            if (!s_storedPrompts.Contains((prompt.Role, prompt.Action))) Error("prompt names no prompt of the prompt store");
            if (stage.Brief?.Template is null && string.IsNullOrWhiteSpace(stage.Brief?.Plain)) Error("a stage with prompt needs a brief of its own");
        }
    }

    /// <summary>Why the client did not start the step, when it could not use its prompt. Not believed once something was done.</summary>
    private static string? PromptProblem(CatalogStageSpec stage, StepReceipt receipt)
        => receipt is { Status: ReceiptStatus.Failed, ActionOutcome: null } && stage.Prompt is not null && CatalogPromptReasons.IsKnown(receipt.ReasonCode)
           && (receipt.Items is null || !CatalogTargets.CountOf(receipt.Items).MayHaveChanged)
           && (receipt.Calls is null || StatusesIn(stage, receipt)?.All(s => s == CatalogCalls.Skipped) == true)
            ? receipt.ReasonCode
            : null;
}
