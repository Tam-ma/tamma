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
    /// <c>safe_to_repeat</c> in flow data can only forbid (<c>false</c>), never allow a non-reading step:
    /// <c>safe_to_repeat: true</c> on a stage that is not reading-only is refused when the flow is loaded.
    /// </summary>
    private static void ValidateSafeToRepeat(List<CatalogStageSpec> stages, List<string> errors)
    {
        foreach (var stage in stages)
        {
            if (stage.SafeToRepeat != true) continue;
            if (!IsReadingOnlyStage(stage))
                errors.Add($"stage '{stage.StageId}': safe_to_repeat cannot be true on a stage that is not reading-only");
        }
    }

    private static bool IsReadingOnlyStage(CatalogStageSpec stage)
    {
        if (stage.SubFlow is not null || stage.ForEach is not null
            || stage.ActionKey is not null || stage.HumanApprovalAction is not null
            || stage.ProofKind == CatalogProofKinds.ActionDone
            || stage.Kind == CatalogStageKinds.HumanGate)
            return false;

        if (stage.Call is { } call)
            return !call.Changes;

        if (!stage.IsAiStage)
            return false;

        var tools = stage.AllowedTools ?? s_defaultAiTools;
        if (tools.Count == 0 || tools.Any(t => !Tamma.Activities.BrainCell.SafeStepRetryPolicy.IsReadingTool(t)))
            return false;

        if (stage.After is { Count: > 0 } after && after.Any(c => c.Changes))
            return false;

        return true;
    }
}
