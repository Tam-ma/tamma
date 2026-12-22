using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>A prompt of the prompt store, by name.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogStagePrompt
{
    [JsonPropertyName("role")] public required string Role { get; init; }
    [JsonPropertyName("action")] public required string Action { get; init; }
}

/// <summary>The prompt of a step, in the order the client puts it together: the role's text, the action's, the step's own brief.</summary>
public sealed record InternalStepPrompt
{
    [JsonPropertyName("parts")] public required List<InternalPromptPart> Parts { get; init; }

    /// <summary>As the run keeps it: without the texts. The bridge adds them when it sends the step.</summary>
    internal static InternalStepPrompt? Of(CatalogStagePrompt? prompt) => prompt is null ? null : new InternalStepPrompt
    {
        Parts = new()
        {
            new() { Source = InternalPromptPart.FromRole, Role = prompt.Role },
            new() { Source = InternalPromptPart.FromAction, Role = prompt.Role, Action = prompt.Action },
            new() { Source = InternalPromptPart.FromStep },
        },
    };
}

public sealed record InternalPromptPart
{
    public const string FromRole = "role";
    public const string FromAction = "action";
    public const string FromStep = "step";

    [JsonPropertyName("source")] public required string Source { get; init; }

    [JsonPropertyName("role")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Role { get; init; }

    [JsonPropertyName("action")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Action { get; init; }

    /// <summary>With its <c>{{name}}</c> placeholders, which the client fills. Of the step: exactly its <c>brief</c>.</summary>
    [JsonPropertyName("text")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Text { get; init; }
}

/// <summary>A stage that names a stored prompt (<c>prompt</c>, engine 13).</summary>
public static partial class CatalogFlowPolicy
{
    /// <summary>The client could not complete the prompt's template. The dot is part of the code.</summary>
    public const string ReasonPromptInvalid = "prompt.template_invalid";

    [GeneratedRegex(@"\A[a-z0-9_-]{1,64}\z", RegexOptions.CultureInvariant)]
    private static partial Regex PromptNamePattern();

    private static void ValidatePrompts(List<CatalogStageSpec> stages, List<string> errors)
    {
        foreach (var stage in stages)
        {
            // ValidateSubFlows refuses it on a stage without a step of its own.
            if (stage.Prompt is not { } prompt || stage.SubFlow is not null) continue;
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (!stage.IsAiStage) Error("prompt is only allowed on work and review_vote stages");
            if (new[] { prompt.Role, prompt.Action }.Any(name => name is null || !PromptNamePattern().IsMatch(name)))
                Error("prompt.role and prompt.action are 1 to 64 characters of a-z, 0-9, - and _");
            if (stage.Brief?.Template is null && string.IsNullOrWhiteSpace(stage.Brief?.Plain)) Error("a stage with prompt needs a brief of its own");
        }
    }

    /// <summary>The brief a step is sent with after <paramref name="reviseRounds"/> revise rounds of the run.</summary>
    private static string BriefOf(CatalogStageSpec stage, int reviseRounds)
    {
        var brief = !string.IsNullOrWhiteSpace(stage.Brief?.Plain) ? stage.Brief!.Plain! : stage.Title;
        return reviseRounds > 0 && stage.IsAiStage ? $"{brief} (Revision round {reviseRounds}.)" : brief;
    }

    /// <summary>
    /// The longest brief the stage can be sent with. After a revise round the run goes on from the stage it went
    /// back to, so those before the first of these never carry the round; an undo can follow any round.
    /// </summary>
    internal static string LongestBriefOf(CatalogFlowSpec spec, CatalogStageSpec stage)
    {
        var first = spec.Stages.Where(s => !s.IsGate).Select(s => IndexOf(spec.Stages, s.OnReviseStage)).Where(i => i >= 0).DefaultIfEmpty(int.MaxValue).Min();
        var again = first < int.MaxValue && (stage.OnlyOnFail || spec.Stages.IndexOf(stage) >= first);
        return BriefOf(stage, again ? Math.Clamp(spec.MaxReviseRounds ?? DefaultMaxReviseRounds, 0, MaxReviseRounds) : 0);
    }

    /// <summary>The client did not start the step, since it could not complete its prompt. Not believed once something was done.</summary>
    private static bool PromptFailed(CatalogStageSpec stage, StepReceipt receipt)
        => receipt is { Status: ReceiptStatus.Failed, ActionOutcome: null, ReasonCode: ReasonPromptInvalid } && stage.Prompt is not null
           && (receipt.Items is null || !CatalogTargets.CountOf(receipt.Items).MayHaveChanged)
           && (receipt.Calls is null || StatusesIn(stage, receipt)?.All(s => s == CatalogCalls.Skipped) == true);
}
