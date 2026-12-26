using System.Text.Json;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>A stage whose model turn may only read (<c>read_only</c>, engine 17). The client refuses every action above a read in it.</summary>
public static partial class CatalogFlowPolicy
{
    /// <summary>What a step that may only read can work with: the reading tools, those for git, the code host and the tracker included, and a shell, of which the client allows the reads.</summary>
    private static readonly IReadOnlyList<string> s_readOnlyTools = s_defaultAiTools.Concat(new[] { "bash", "git_read", "forge_read", "tracker_read" }).ToArray();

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
            if (stage.AllowedTools?.Any(t => !s_readOnlyTools.Contains(t, StringComparer.Ordinal)) == true)
                Error($"with read_only, allowed_tools has only {string.Join(", ", s_readOnlyTools)}");
            // A step that only reads has no action to prove or to approve.
            if (stage.ProofKind == CatalogProofKinds.ActionDone) Error("read_only cannot be used with proof_kind action_done");
            if (stage.HumanApprovalAction is not null) Error("read_only cannot be used with human_approval_action");
            if (stage.ActionKey is not null) Error("read_only cannot be used with action_key");
        }
    }

    /// <summary>
    /// <c>safe_to_repeat</c> in flow data only forbids automatic retry (<c>false</c>); <c>true</c> is not part of the schema.
    /// </summary>
    private static void ValidateSafeToRepeat(List<CatalogStageSpec> stages, string specJson, List<string> errors)
    {
        using var doc = JsonDocument.Parse(specJson);
        var written = doc.RootElement.GetProperty("stages").EnumerateArray().ToList();
        for (var i = 0; i < stages.Count; i++)
        {
            if (!written[i].TryGetProperty("safe_to_repeat", out var value)) continue;
            if (value.ValueKind != JsonValueKind.False)
                errors.Add($"stage '{stages[i].StageId}': safe_to_repeat is false or left out");
        }
    }
}
