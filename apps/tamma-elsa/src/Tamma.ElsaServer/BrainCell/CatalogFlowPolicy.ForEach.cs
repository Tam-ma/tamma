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
    /// <summary>With <c>sub_flow</c> the client works on every target at the same time, so there are fewer.</summary>
    public const int MaxFlows = 8;
    public const string Sequential = "sequential";
    /// <summary>Only with <c>sub_flow</c>.</summary>
    public const string Parallel = "parallel";
    public const string Stop = "stop";
    /// <summary>Only with <c>sub_flow</c>.</summary>
    public const string Continue = "continue";

    [JsonPropertyName("from_stage")] public required string FromStage { get; init; }
    [JsonPropertyName("max")] public int Max { get; init; } = MaxTargets;
    [JsonPropertyName("mode")] public string Mode { get; init; } = Sequential;
    [JsonPropertyName("on_error")] public string OnError { get; init; } = Stop;
}

/// <summary>What the <c>for_each</c> stages of a run reported. Target numbers and counts only, at most <see cref="CatalogForEach.MaxTargets"/> each.</summary>
public sealed record CatalogTargetState
{
    /// <summary>How many targets a list has, by the stage that made it: the first count a client reported since then.</summary>
    public Dictionary<string, int> Counts { get; init; } = new(StringComparer.Ordinal);

    /// <summary>
    /// The same, but only as the listing step itself reported it (<c>targets</c>). Only this number starts flows:
    /// one counted from items never does. Null in a flow without such a stage.
    /// </summary>
    public Dictionary<string, int>? Listed { get; init; }

    /// <summary>By <c>for_each</c> stage: what it changed, or may have. A stage that changed nothing is not here.</summary>
    public Dictionary<string, CatalogChangedTargets> Changed { get; init; } = new(StringComparer.Ordinal);

    /// <summary>By stage that runs a flow per target: which of them ended, and how. Null in a flow without one.</summary>
    public Dictionary<string, CatalogParts>? Parts { get; init; }
}

public sealed record CatalogChangedTargets
{
    /// <summary>The numbers of the targets that were changed, or may have been.</summary>
    public List<int> Targets { get; init; } = new();

    /// <summary>The stage did not say what happened to its targets, so any of them may have been changed.</summary>
    public bool Unreported { get; init; }

    /// <summary>Some changes belong to another list than the one the numbers follow now, so no undo can be known to cover them.</summary>
    public bool OtherList { get; init; }
}

/// <summary>The items of a <c>for_each</c> receipt: which lists are well formed, and what they add up to.</summary>
public static class CatalogTargets
{
    public const string Succeeded = "succeeded";
    public const string Failed = "failed";
    private const string Skipped = "skipped";
    public const string Unknown = "unknown";

    /// <summary>Of a child flow that completed: the client could not bring its part together with the others.</summary>
    public const string MergeConflict = "merge_conflict";

    public static string IdOf(int target) => $"target-{target}";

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

    /// <summary>One item for each of the child flows that ran, and every value is a known one. A flow that ran was not skipped.</summary>
    public static bool AreValidFor(IReadOnlyList<StepReceiptItem> items, IReadOnlyList<int> targets)
        => items.Count == targets.Count
           && items.All(i => i is not null && (i.Status == Succeeded
               ? i.ReasonCode is null
               : i.ReasonCode is not null && ((i.Status == Failed && i.ReasonCode == MergeConflict)
                   || (i.Status is Failed or Unknown && s_reasons.ContainsKey(i.ReasonCode)))))
           && items.Select(i => i.Id).ToHashSet(StringComparer.Ordinal).SetEquals(targets.Select(IdOf));

    public static TargetCounts CountOf(IReadOnlyList<StepReceiptItem>? items)
    {
        if (items is null) return new TargetCounts(Reported: false, 0, 0, 0, 0);
        var unknown = items.Count(IsUnknown);
        return new TargetCounts(Reported: true,
            items.Count(i => i.Status == Succeeded),
            items.Count(i => i.Status == Failed && !IsUnknown(i)),
            items.Count(i => i.Status == Skipped && !IsUnknown(i)),
            unknown);

    }

    /// <summary>The numbers of the targets that were changed, or may have been.</summary>
    public static IEnumerable<int> ChangedIn(IReadOnlyList<StepReceiptItem> items)
        => items.Where(i => i.Status == Succeeded || IsUnknown(i)).Select(NumberOf);

    /// <summary>Every target was undone; one may be skipped only when <paramref name="mustUndo"/> does not name it.</summary>
    public static bool AreUndone(IReadOnlyList<StepReceiptItem> items, Func<int, bool> mustUndo)
        => items.All(i => i.Status == Succeeded || (i.Status == Skipped && !IsUnknown(i) && !mustUndo(NumberOf(i))));

    /// <summary>False when the client never had the list, so the number of items says nothing about it.</summary>
    public static bool HadTheList(IReadOnlyList<StepReceiptItem> items)
        => items.Count > 0 && (ChangedIn(items).Any()
            || !items.Any(i => i.ReasonCode is "missing_stage_output" or "truncated_stage_output" or "too_many_items"));

    private static int NumberOf(StepReceiptItem item) => int.Parse(item.Id!["target-".Length..], System.Globalization.CultureInfo.InvariantCulture);

    private static bool IsUnknown(StepReceiptItem i) => i.Status == Unknown || (i.ReasonCode is { } code && s_reasons.GetValueOrDefault(code));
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
        // An undo can report nothing but successes and still not cover what was changed.
        : Unknown > 0 || AllSucceeded ? CatalogFlowPolicy.ReasonTargetsUnknown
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
    public const string ReasonPlanChanged = "plan_changed";

    /// <summary>Running this stage again could change a target twice, or make a call twice.</summary>
    private static bool RepeatsChanges(CatalogStageSpec stage) => (stage.ForEach is not null && ChangesSomething(stage)) || CallsChange(stage);

    internal static bool HasRepeatedChanges(CatalogFlowSpec spec) => spec.Stages.Any(RepeatsChanges);

    /// <summary>True when the run can come back to a stage without a person who chose to.</summary>
    internal static bool RunsAgainByItself(CatalogFlowSpec spec, CatalogStageSpec stage)
        => new StageGraph(spec).RunsAgainByItself(IndexOf(spec.Stages, stage.StageId));

    private static void ValidateForEach(List<CatalogStageSpec> stages, List<string> errors)
    {
        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            if (stage.ForEach is not { } each) continue;
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            var max = stage.SubFlow is null ? CatalogForEach.MaxTargets : CatalogForEach.MaxFlows;
            if (each.Max < 1 || each.Max > max) Error($"for_each.max is 1 to {max}{(stage.SubFlow is null ? "" : " with sub_flow, and must be given")}");
            if (stage.SubFlow is not null)
            {
                if (each.Mode is not (CatalogForEach.Sequential or CatalogForEach.Parallel)) Error($"for_each.mode is {CatalogForEach.Sequential} or {CatalogForEach.Parallel}");
                if (each.OnError is not (CatalogForEach.Stop or CatalogForEach.Continue)) Error($"for_each.on_error is {CatalogForEach.Stop} or {CatalogForEach.Continue}");
            }
            else
            {
                if (each.Mode != CatalogForEach.Sequential) Error($"for_each.mode is {CatalogForEach.Sequential}; only a stage with sub_flow has another");
                if (each.OnError != CatalogForEach.Stop) Error($"for_each.on_error is {CatalogForEach.Stop}; only a stage with sub_flow has another");
            }
            if (stage.Kind != CatalogStageKinds.Work) Error("for_each is only allowed on a work stage");
            if (stage.Finally) Error("a finally stage cannot have for_each");

            // The name reaches the client: an id only, and a malformed one is not repeated here.
            if (each.FromStage is null || SanitizeIdentifier(each.FromStage) != each.FromStage)
            {
                Error("for_each.from_stage is not a stage id (ASCII letters, digits, . _ - :, at most 64)");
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

    /// <summary>The stages a <c>for_each</c> stage takes its targets from, the last one being the stage that listed them.</summary>
    private static IEnumerable<string> SourcesOf(List<CatalogStageSpec> stages, CatalogStageSpec stage)
    {
        // A valid flow only names earlier stages; the count keeps a broken one from going around.
        for (var i = 0; stage.ForEach is { } each && i < stages.Count; i++)
        {
            yield return each.FromStage;
            if (IndexOf(stages, each.FromStage) is var from and >= 0) stage = stages[from];
            else yield break;
        }
    }

    private static string ListOf(List<CatalogStageSpec> stages, CatalogStageSpec stage) => SourcesOf(stages, stage).Last();

    /// <summary>The <c>for_each</c> stages an undo stage undoes: the one it names, and the ones that change targets taken from there.</summary>
    private static IEnumerable<CatalogStageSpec> UndoneBy(List<CatalogStageSpec> stages, CatalogStageSpec undo)
        => stages.Where(s => !s.OnlyOnFail && s.ForEach is not null
            && (s.StageId == undo.ForEach!.FromStage || (RepeatsChanges(s) && SourcesOf(stages, s).Contains(undo.ForEach.FromStage, StringComparer.Ordinal))));

    private static List<CatalogChangedTargets> ToUndo(CatalogFlowState state, CatalogStageSpec undo)
        => UndoneBy(state.Spec.Stages, undo).Select(s => state.Targets?.Changed.GetValueOrDefault(s.StageId)).OfType<CatalogChangedTargets>().ToList();

    /// <summary>Skips every undo that repeats over targets of which none was changed: sending it would only invite a mistake.</summary>
    private static CatalogFlowState PastEmptyUndos(CatalogFlowState state)
    {
        while (state is { IsTerminal: false, PendingAsk: null, FailedStageId: not null }
               && state.CurrentStage is { OnlyOnFail: true, ForEach: not null } undo && ToUndo(state, undo).Count == 0)
        {
            state = (state.Spec.UsesRoutes ? Take(state, undo, CatalogRouteKeys.Pass) : AdvanceToNextStage(state))
                // It never ran, so it has no output to read.
                with { StagesWithResult = state.StagesWithResult };
        }
        return state;
    }

    private static bool MayHaveChanged(CatalogFlowState state, CatalogStageSpec stage) => state.Targets?.Changed.ContainsKey(stage.StageId) == true;

    /// <summary>The number of targets differs from what the client reported for the same list before.</summary>
    private static bool IsOtherCount(CatalogFlowState state, CatalogStageSpec stage, IReadOnlyList<StepReceiptItem>? items)
        => items is not null && CatalogTargets.HadTheList(items)
           && state.Targets?.Counts.TryGetValue(ListOf(state.Spec.Stages, stage), out var count) == true && count != items.Count;

    /// <summary>Keeps what a <c>for_each</c> stage reported. What was changed once stays on record, also when the stage runs again.</summary>
    private static CatalogFlowState WithTargets(CatalogFlowState state, CatalogStageSpec stage, IReadOnlyList<StepReceiptItem>? items)
    {
        var targets = state.Targets ?? new();
        var counts = new Dictionary<string, int>(targets.Counts, StringComparer.Ordinal);
        if (items is not null && CatalogTargets.HadTheList(items)) counts.TryAdd(ListOf(state.Spec.Stages, stage), items.Count);

        var changed = new Dictionary<string, CatalogChangedTargets>(targets.Changed, StringComparer.Ordinal);
        var now = items is null ? new List<int>() : CatalogTargets.ChangedIn(items).ToList();
        if (items is null || now.Count > 0)
        {
            var before = changed.GetValueOrDefault(stage.StageId) ?? new();
            changed[stage.StageId] = new CatalogChangedTargets
            {
                Targets = before.Targets.Union(now).Order().ToList(),
                Unreported = before.Unreported || items is null,
                OtherList = before.OtherList || IsOtherCount(state, stage, items),
            };
        }
        return state with { Targets = targets with { Counts = counts, Changed = changed } };
    }

    /// <summary>The stage made its list again: the next count may differ, and the numbers so far belong to the old list.</summary>
    private static CatalogFlowState WithNewList(CatalogFlowState state, CatalogStageSpec listing)
    {
        if (state.Targets is not { } targets || listing.ForEach is not null) return state;
        var stages = state.Spec.Stages;
        return state with
        {
            Targets = targets with
            {
                Counts = targets.Counts.Where(c => c.Key != listing.StageId).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal),
                Listed = targets.Listed?.Where(c => c.Key != listing.StageId).ToDictionary(c => c.Key, c => c.Value, StringComparer.Ordinal),
                Changed = targets.Changed.ToDictionary(c => c.Key,
                    c => ListOf(stages, stages[IndexOf(stages, c.Key)]) == listing.StageId ? c.Value with { OtherList = true } : c.Value,
                    StringComparer.Ordinal),
                Parts = targets.Parts?.Where(p => ListOf(stages, stages[IndexOf(stages, p.Key)]) != listing.StageId).ToDictionary(p => p.Key, p => p.Value, StringComparer.Ordinal),
            },
        };
    }

    /// <summary>Every target is done. For an undo: every one that was changed, or may have been, was undone.</summary>
    private static bool AllDone(CatalogFlowState state, CatalogStageSpec stage, TargetCounts targets, IReadOnlyList<StepReceiptItem>? items)
    {
        if (!stage.OnlyOnFail) return targets.AllSucceeded;
        var changed = ToUndo(state, stage);
        return items is { Count: > 0 }
            && !changed.Any(c => c.OtherList)
            && changed.SelectMany(c => c.Targets).All(n => n < items.Count)
            && CatalogTargets.AreUndone(items, n => changed.Any(c => c.Unreported || c.Targets.Contains(n)));
    }

    /// <summary>Not every target is done, and the step does not run again by itself.</summary>
    private static CatalogFlowState FailTargets(CatalogFlowState state, CatalogStageSpec stage, TargetCounts targets)
        => Fail(state, stage, targets.Reason, targets.Describe(stage.StageId));
}
