using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Repeats a stage's step once per target. The client reads the targets from its own output of
/// <see cref="FromStage"/>; the cell only sees how many there were and how each ended. The step carries the same object.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogForEach
{
    public const int MaxTargets = 32;
    public const string Sequential = "sequential";
    public const string Stop = "stop";

    [JsonPropertyName("from_stage")] public required string FromStage { get; init; }
    [JsonPropertyName("max")] public int Max { get; init; } = MaxTargets;
    [JsonPropertyName("mode")] public string Mode { get; init; } = Sequential;
    [JsonPropertyName("on_error")] public string OnError { get; init; } = Stop;
}

/// <summary>The items of a <c>for_each</c> receipt: which lists are well formed, and what they add up to.</summary>
public static class CatalogTargets
{
    public const string Succeeded = "succeeded";
    private const string Failed = "failed";
    private const string Skipped = "skipped";
    private const string Unknown = "unknown";

    /// <summary>Why a target did not succeed. For the ones marked true nobody can say whether it was changed.</summary>
    private static readonly IReadOnlyDictionary<string, bool> s_reasons = new Dictionary<string, bool>(StringComparer.Ordinal)
    {
        ["failed"] = false, ["skipped_after_failure"] = false, ["approval_denied"] = false, ["plan_changed"] = false,
        ["missing_stage_output"] = false, ["truncated_stage_output"] = false, ["governance_denied"] = false, ["too_many_items"] = false,
        ["cancelled"] = true, ["interrupted"] = true, ["timed_out"] = true, ["unreachable"] = true, ["unknown_state"] = true,
    };

    /// <summary>The ids are <c>target-0</c> up to the last one, each once, and every value is a known one.</summary>
    public static bool AreValid(IReadOnlyList<StepReceiptItem> items, int max)
        => items.Count <= max
           && items.All(i => i is not null && (i.Status == Succeeded
               ? i.ReasonCode is null
               : i.Status is Failed or Skipped or Unknown && i.ReasonCode is not null && s_reasons.ContainsKey(i.ReasonCode)))
           && items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal).SetEquals(Enumerable.Range(0, items.Count).Select(n => $"target-{n}"));

    public static TargetCounts CountOf(IReadOnlyList<StepReceiptItem>? items)
    {
        if (items is null) return new TargetCounts(Reported: false, 0, 0, 0, 0);
        var unknown = items.Count(IsUnknown);
        return new TargetCounts(Reported: true,
            items.Count(i => i.Status == Succeeded),
            items.Count(i => i.Status == Failed && !IsUnknown(i)),
            items.Count(i => i.Status == Skipped && !IsUnknown(i)),
            unknown);

        static bool IsUnknown(StepReceiptItem i) => i.Status == Unknown || (i.ReasonCode is { } code && s_reasons.GetValueOrDefault(code));
    }
}

/// <param name="Reported">False when the receipt had no items at all.</param>
public sealed record TargetCounts(bool Reported, int Succeeded, int Failed, int Skipped, int Unknown)
{
    public bool IsEmpty => Reported && Succeeded + Failed + Skipped + Unknown == 0;
    public bool AllSucceeded => Succeeded > 0 && Failed + Skipped + Unknown == 0;

    /// <summary>A target was changed, or may have been, so the step never runs again by itself.</summary>
    public bool MayHaveChanged => !Reported || Succeeded + Unknown > 0;

    public string Reason => !Reported ? CatalogFlowPolicy.ReasonItemsMissing
        : IsEmpty ? CatalogFlowPolicy.ReasonNoTargets
        : Unknown > 0 ? CatalogFlowPolicy.ReasonTargetsUnknown
        : CatalogFlowPolicy.ReasonTargetsFailed;

    public string Describe(string stageId) => !Reported
        ? $"Stage '{stageId}' did not report its targets."
        : $"Stage '{stageId}' did not finish all its targets: {Succeeded} succeeded, {Failed} failed, {Skipped} skipped, {Unknown} unknown.";
}

/// <summary>Stages whose step repeats once per target (<c>for_each</c>, engine 7).</summary>
public static partial class CatalogFlowPolicy
{
    public const string ReasonItemsMissing = "items_missing";
    public const string ReasonNoTargets = "no_targets";
    public const string ReasonTargetsFailed = "targets_failed";
    public const string ReasonTargetsUnknown = "targets_unknown";

    /// <summary>Running this stage again could change a target twice.</summary>
    private static bool RepeatsChanges(CatalogStageSpec stage) => stage.ForEach is not null && ChangesSomething(stage);

    private static void ValidateForEach(List<CatalogStageSpec> stages, List<string> errors)
    {
        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            if (stage.ForEach is not { } each) continue;
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (each.Max is < 1 or > CatalogForEach.MaxTargets) Error($"for_each.max is 1 to {CatalogForEach.MaxTargets}");
            if (each.Mode != CatalogForEach.Sequential) Error($"for_each.mode is {CatalogForEach.Sequential}; this engine has no other");
            if (each.OnError != CatalogForEach.Stop) Error($"for_each.on_error is {CatalogForEach.Stop}; this engine has no other");
            if (stage.SubFlow is not null) Error("for_each cannot be used with sub_flow");
            else if (stage.Kind != CatalogStageKinds.Work) Error("for_each is only allowed on a work stage");
            if (stage.Finally) Error("a finally stage cannot have for_each");

            // The name reaches the client: an id only, and a malformed one is not repeated here.
            if (each.FromStage is null || SanitizeIdentifier(each.FromStage) != each.FromStage)
            {
                Error("for_each.from_stage is not a stage id (letters, digits, . _ - :, at most 64)");
                continue;
            }
            var at = $"for_each.from_stage '{each.FromStage}'";
            var from = IndexOf(stages, each.FromStage);
            if (from < 0) Error($"{at} does not match any stage_id");
            else if (from >= i) Error($"{at} must be an earlier stage");
            else if (stages[from].IsGate) Error($"{at} is a gate, which has no output");
            else if (stages[from].Finally) Error($"{at} runs only at the end");
            else if (!stage.OnlyOnFail && stages[from].OnlyOnFail) Error($"{at} runs only after a failure");
            else if (stage.OnlyOnFail && !UndoneBy(stages, stage).Any()) Error($"{at} must name the for_each stage it undoes, or the stage that listed its targets");
        }
    }

    /// <summary>The list must be there whichever way the run came. This needs every target of a route to exist.</summary>
    private static void ValidateTargetsAreListed(CatalogFlowSpec spec, List<string> errors)
    {
        if (spec.Stages.All(s => s.ForEach is null)) return;
        var graph = new StageGraph(spec);
        for (var i = 0; i < spec.Stages.Count; i++)
        {
            if (spec.Stages[i].ForEach is { } each && graph.CanSkip(IndexOf(spec.Stages, each.FromStage), i))
                errors.Add($"stage '{spec.Stages[i].StageId}': for_each.from_stage '{each.FromStage}' can be skipped on the way here");
        }
    }

    /// <summary>The <c>for_each</c> stages an undo stage undoes: the one it names, or the ones that share its list.</summary>
    private static IEnumerable<CatalogStageSpec> UndoneBy(List<CatalogStageSpec> stages, CatalogStageSpec undo)
        => stages.Where(s => !s.OnlyOnFail && s.ForEach is { } each
            && (s.StageId == undo.ForEach!.FromStage || each.FromStage == undo.ForEach.FromStage));

    /// <summary>An undo without targets is done only when no target it undoes was changed.</summary>
    private static bool NothingToUndo(CatalogFlowState state, CatalogStageSpec stage)
        => stage.OnlyOnFail && !UndoneBy(state.Spec.Stages, stage).Any(s => state.ChangedStages?.Contains(s.StageId, StringComparer.Ordinal) == true);

    private static CatalogFlowState WithChanges(CatalogFlowState state, CatalogStageSpec stage)
        => state.ChangedStages?.Contains(stage.StageId, StringComparer.Ordinal) == true
            ? state
            : state with { ChangedStages = (state.ChangedStages ?? new()).Append(stage.StageId).ToList() };

    /// <summary>Not every target is done, and the step does not run again by itself.</summary>
    private static CatalogFlowState FailTargets(CatalogFlowState state, CatalogStageSpec stage, TargetCounts targets)
        => Fail(state, stage, targets.Reason, targets.Describe(stage.StageId));
}
