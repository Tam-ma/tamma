using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>What a stage does with one of the flow's <c>hashes</c>: exactly one of these.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogHash
{
    /// <summary>The step reports this hash and the engine keeps it. A later lock replaces it.</summary>
    [JsonPropertyName("lock")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Lock { get; init; }

    /// <summary>The step reports this hash and it must equal the kept one.</summary>
    [JsonPropertyName("match")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Match { get; init; }

    [JsonIgnore] public string Name => (Lock ?? Match)!;
}

/// <summary>A person's answer at a gate that <c>binds</c> a hash, kept with the hash it was given for.</summary>
public sealed record CatalogBoundAnswer(string StageId, string Name, string Sha256, string Choice);

/// <summary>Hash locks (<c>hashes</c>, <c>hash</c>, <c>binds</c>, engine 8). A hash is opaque; the cell never sees what it is of.</summary>
public static partial class CatalogFlowPolicy
{
    public const int MaxHashes = 4;

    public const string ReasonHashChanged = "hash_changed";
    public const string ReasonHashMissing = "hash_missing";
    public const string ReasonHashNotDeclared = "hash_not_declared";

    public static bool AreWellFormedHashes(IReadOnlyDictionary<string, string> hashes)
        => hashes.Count <= MaxHashes && hashes.All(h => CatalogIds.IsValid(h.Key) && CatalogReport.IsSha256(h.Value));

    private static string? KeptHash(CatalogFlowState state, string name) => state.Hashes?.GetValueOrDefault(name);

    /// <summary>The step worked on something else than what was locked. Running it again by itself would not change that.</summary>
    private static bool HashDiffers(CatalogFlowState state, CatalogStageSpec stage, StepReceipt receipt)
        => stage.Hash?.Match is { } name && receipt.Hashes?.GetValueOrDefault(name) is { } reported && reported != KeptHash(state, name);

    /// <summary>What keeps a step that says it succeeded from counting, as a reason; null when its hash is there.</summary>
    private static string? HashProblem(CatalogStageSpec stage, StepReceipt receipt)
    {
        if (stage.Hash is not { } hash) return null;
        if (receipt.Hashes?.ContainsKey(hash.Name) != true) return ReasonHashMissing;
        return receipt.Hashes.Count > 1 ? ReasonHashNotDeclared : null;
    }

    /// <summary>Keeps the hash the stage locked. An answer that was given for another value of it is dropped for good.</summary>
    private static CatalogFlowState WithLock(CatalogFlowState state, CatalogStageSpec stage, StepReceipt receipt)
    {
        if (stage.Hash?.Lock is not { } name) return state;
        var sha256 = receipt.Hashes![name];
        var answers = state.BoundAnswers?.Where(b => b.Name != name || b.Sha256 == sha256).ToList();
        return state with
        {
            Hashes = new Dictionary<string, string>(state.Hashes ?? new(), StringComparer.Ordinal) { [name] = sha256 },
            LockedBy = new Dictionary<string, string>(state.LockedBy ?? new(), StringComparer.Ordinal) { [name] = stage.StageId },
            BoundAnswers = answers is { Count: > 0 } ? answers : null,
        };
    }

    private static CatalogFlowState WithoutLock(CatalogFlowState state, string stageId)
    {
        if (state.LockedBy?.ContainsValue(stageId) != true) return state;
        var kept = state.LockedBy.Where(l => l.Value != stageId).ToDictionary(l => l.Key, l => l.Value, StringComparer.Ordinal);
        var hashes = state.Hashes?.Where(h => kept.ContainsKey(h.Key)).ToDictionary(h => h.Key, h => h.Value, StringComparer.Ordinal);
        return state with { LockedBy = kept.Count > 0 ? kept : null, Hashes = hashes is { Count: > 0 } ? hashes : null };
    }

    /// <summary>
    /// Why a stage with <c>match</c> may not start: nothing is locked, or a gate of the flow binds the
    /// hash and the latest answer to what is locked now is not an approval.
    /// </summary>
    private static string? MatchProblem(CatalogFlowState state, CatalogStageSpec stage)
    {
        if (stage.Hash?.Match is not { } name) return null;
        if (KeptHash(state, name) is not { } sha256) return $"Stage '{stage.StageId}' has no locked hash to match.";
        if (state.Spec.Stages.All(s => s.Binds != name)) return null;
        var latest = state.BoundAnswers?.LastOrDefault(b => b.Name == name);
        return latest is not null && latest.Sha256 == sha256
               && IndexOf(state.Spec.Stages, latest.StageId) is var gate and >= 0 && Approves(state.Spec.Stages, gate, latest.Choice)
            ? null
            : $"Stage '{stage.StageId}' has no approval of what is locked now.";
    }

    /// <summary>
    /// True when an answer lets the run go on: approve on a plain gate, or a choice that goes to the next or
    /// a later stage. Going back, asking again and ending the run are not approvals.
    /// </summary>
    private static bool Approves(List<CatalogStageSpec> stages, int gate, string choice)
        => stages[gate].Choices is null
            ? choice == ChoiceApprove
            : stages[gate].Routes?.GetValueOrDefault(choice) is { } route
              && (route.Kind == CatalogRouteKind.Next || (route.Kind == CatalogRouteKind.Goto && IndexOf(stages, route.Target) > gate));

    private static CatalogFlowState WithBoundAnswer(CatalogFlowState state, CatalogStageSpec stage, string choice)
        => stage.Binds is { } name && KeptHash(state, name) is { } sha256
            ? state with
            {
                BoundAnswers = (state.BoundAnswers ?? new()).Where(b => b.StageId != stage.StageId)
                    .Append(new CatalogBoundAnswer(stage.StageId, name, sha256, choice)).ToList(),
            }
            : state;

    private static InternalStepHash? StepHashOf(CatalogFlowState state, CatalogStageSpec stage)
        => stage.Hash is not { } hash ? null
            : new InternalStepHash { Lock = hash.Lock, Match = hash.Match, Sha256 = hash.Match is { } name ? KeptHash(state, name) : null };

    // ── The checker ─────────────────────────────────────────────────────

    private static void ValidateHashes(CatalogFlowSpec spec, List<string> errors)
    {
        if (spec.Hashes is { } names)
        {
            if (names.Count is 0 or > MaxHashes) errors.Add($"hashes: 1 to {MaxHashes} names");
            if (!names.All(CatalogIds.IsValid) || names.Distinct(StringComparer.Ordinal).Count() != names.Count)
                errors.Add("hashes: a name is lower-case letters, digits, _ and -, at most 32, starting with a letter, each once");
        }
        foreach (var stage in spec.Stages)
        {
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");
            void Declared(string field, string? name)
            {
                if (name is null || spec.Hashes?.Contains(name, StringComparer.Ordinal) != true) Error($"{field} names a hash the flow does not declare");
            }

            if (stage.Hash is { } hash)
            {
                if (hash.Lock is null == hash.Match is null) Error("hash has either lock or match");
                else Declared("hash", hash.Name);
                if (stage.IsGate || stage.OnlyOnFail || stage.Finally) Error("hash is not allowed on a gate, an only_on_fail or a finally stage");
            }
            if (stage.Binds is not null)
            {
                Declared("binds", stage.Binds);
                if (!stage.IsGate || stage.OnlyOnFail) Error("binds is only allowed on a gate that is not only_on_fail");
            }
        }
    }

    /// <summary>Whichever way the run came, the hash was locked by a stage that passed.</summary>
    private static void ValidateHashesAreLocked(CatalogFlowSpec spec, StageGraph graph, List<string> errors)
    {
        for (var i = 0; i < spec.Stages.Count; i++)
        {
            var stage = spec.Stages[i];
            if ((stage.Hash?.Match ?? stage.Binds) is not { } name) continue;
            if (graph.CanMissLock(name, i))
                errors.Add($"stage '{stage.StageId}': hash '{name}' may not be locked yet on the way here");
            else if (stage.Hash?.Match is not null && spec.Stages.Any(s => s.Binds == name) && graph.CanMissApproval(name, i))
                errors.Add($"stage '{stage.StageId}': hash '{name}' may not be approved yet on the way here, and a gate binds it");
        }
    }
}
