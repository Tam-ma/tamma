using System.Text.Json;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>A stage whose model turn may only read (<c>read_only</c>, engine 17). The client refuses every action above a read in it.</summary>
public static partial class CatalogFlowPolicy
{
    /// <summary>True for a version whose client must know <c>read_only</c>.</summary>
    public static bool NeedsReadOnly(CatalogFlowSpec spec) => spec.Stages.Any(s => s.ReadOnly == true);

    private static void ValidateReadOnly(List<CatalogStageSpec> stages, string specJson, List<string> errors)
    {
        // The parsed stage does not tell null from a field that is left out.
        using var doc = JsonDocument.Parse(specJson);
        var written = doc.RootElement.GetProperty("stages").EnumerateArray().ToList();
        for (var i = 0; i < stages.Count; i++)
        {
            if (!written[i].TryGetProperty("read_only", out var value)) continue;
            var stage = stages[i];
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (value.ValueKind != JsonValueKind.True) Error("read_only is true or left out");
            // ValidateSubFlows refuses it on a stage without a step of its own.
            if (!stage.IsAiStage) Error("read_only is only allowed on work and review_vote stages");
            if (stage.AllowedTools?.Any(t => t?.Trim().ToLowerInvariant() is "write" or "edit") == true)
                Error("read_only cannot be used with write or edit in allowed_tools");
        }
    }
}
