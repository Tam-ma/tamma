using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// One closed input of a flow. In JSON it is the list of its values, or an object that also has
/// <c>from_labels</c>. The client evaluates that mapping on its own computer; the cell only gets the value.
/// </summary>
[JsonConverter(typeof(CatalogInputConverter))]
public sealed record CatalogInput(IReadOnlyList<string> Values, IReadOnlyDictionary<string, string>? FromLabels = null)
{
    /// <summary>
    /// What a client gives for these labels: the first entry in the file's order whose label is there, else
    /// <c>*</c>. Labels are compared exactly. The cell itself never calls this; the flow runner stands in for a client.
    /// </summary>
    public string ValueFor(IReadOnlyCollection<string> labels)
        => FromLabels is null ? Values[0]
            : FromLabels.Where(l => l.Key != CatalogFlowPolicy.AnyLabel && labels.Contains(l.Key, StringComparer.Ordinal)).Select(l => l.Value).FirstOrDefault()
              ?? FromLabels[CatalogFlowPolicy.AnyLabel];
}

public sealed class CatalogInputConverter : JsonConverter<CatalogInput>
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Shape
    {
        [JsonPropertyName("values")] public required List<string> Values { get; init; }

        [JsonPropertyName("from_labels")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public Dictionary<string, string>? FromLabels { get; init; }
    }

    public override CatalogInput Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.StartArray)
            return new CatalogInput(JsonSerializer.Deserialize<List<string>>(ref reader)!);
        if (reader.TokenType != JsonTokenType.StartObject) throw new JsonException("an input is a list of values, or an object with values and from_labels");
        var shape = JsonSerializer.Deserialize<Shape>(ref reader)!;
        return new CatalogInput(shape.Values, shape.FromLabels);
    }

    public override void Write(Utf8JsonWriter writer, CatalogInput value, JsonSerializerOptions options)
    {
        if (value.FromLabels is null) JsonSerializer.Serialize(writer, value.Values);
        else JsonSerializer.Serialize(writer, new Shape { Values = value.Values.ToList(), FromLabels = new(value.FromLabels) });
    }
}

/// <summary>One clause of <c>when</c>: a flow input, or the latest result of an earlier stage, is one of these values.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogCondition
{
    [JsonPropertyName("input")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Input { get; init; }

    [JsonPropertyName("stage")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Stage { get; init; }

    [JsonPropertyName("in")] public required List<string> In { get; init; }
}

/// <summary>Flow <c>inputs</c> and conditional stages (<c>when</c>), engine 8.</summary>
public static partial class CatalogFlowPolicy
{
    public const int MaxInputs = 16;
    public const int MaxInputValues = 16;
    public const int MaxInputLabels = 32;
    public const int MaxLabelLength = 100;

    /// <summary>The entry of <c>from_labels</c> for when no label matches.</summary>
    public const string AnyLabel = "*";
    public const int MaxConditions = 4;

    /// <summary>Workflow input: the run's closed input values, a JSON object of name to value.</summary>
    public const string FlowInputs = "catalogFlowInputs";

    // ── Inputs ──────────────────────────────────────────────────────────

    /// <summary>Names and values are ids. Which ones the flow declares is for <see cref="InputsProblem"/>.</summary>
    public static bool AreWellFormedInputs(IReadOnlyDictionary<string, string>? inputs)
        => inputs is null || (inputs.Count <= MaxInputs && inputs.All(i => CatalogIds.IsValid(i.Key) && CatalogIds.IsValid(i.Value)));

    /// <summary>
    /// What is wrong with the inputs a run starts with, as a closed code. A missing one is refused too:
    /// treating it as "does not hold" could leave out an approval without anyone noticing.
    /// </summary>
    public static string? InputsProblem(CatalogFlowSpec? spec, IReadOnlyDictionary<string, string>? inputs)
    {
        if (spec?.Inputs is not { } declared) return inputs is { Count: > 0 } ? "unexpected_inputs" : null;
        var given = inputs ?? new Dictionary<string, string>();
        if (given.Any(i => declared.GetValueOrDefault(i.Key)?.Values.Contains(i.Value, StringComparer.Ordinal) != true)) return "invalid_inputs";
        return declared.Keys.All(given.ContainsKey) ? null : "missing_inputs";
    }

    /// <summary>The fixed inputs of a <c>sub_flow</c> that may be values of the child's own <c>inputs</c>; other text stays out of the child's state.</summary>
    public static string? ClosedInputsJson(IReadOnlyDictionary<string, string>? inputs)
        => inputs?.Where(i => CatalogIds.IsValid(i.Key) && CatalogIds.IsValid(i.Value)).ToDictionary(i => i.Key, i => i.Value) is { Count: > 0 } closed
            ? JsonSerializer.Serialize(closed)
            : null;

    // ── Skipping ────────────────────────────────────────────────────────

    private static bool Holds(CatalogFlowState state, CatalogStageSpec stage)
        => stage.When is null || stage.When.All(c =>
            (c.Input is { } input ? state.Inputs?.GetValueOrDefault(input) : state.Results?.GetValueOrDefault(c.Stage!)) is { } value
            && c.In.Contains(value, StringComparer.Ordinal));

    /// <summary>
    /// Goes to a normal stage, or past it when its <c>when</c> does not hold. A skipped stage has no
    /// result, not even the one of an earlier turn. Past the last stage the run is complete.
    /// </summary>
    private static CatalogFlowState Arrive(CatalogFlowState state, int index)
    {
        var stages = state.Spec.Stages;
        for (; index != TheEnd && !Holds(state, stages[index]); index = NextNormal(stages, index))
        {
            var id = stages[index].StageId;
            state = WithoutResult(state, id) with
            {
                SkippedStages = (state.SkippedStages ?? new()).Where(s => s != id).Append(id).ToList(),
                JustSkipped = state.JustSkipped.Append(id).ToList(),
            };
        }
        if (index == TheEnd) return End(state, DesktopDirectiveKinds.Complete, null, null);
        var stage = stages[index];
        var left = state.SkippedStages?.Where(s => s != stage.StageId).ToList();
        state = MoveTo(NewAttempt(state, stage.StageId), index) with { SkippedStages = left is { Count: > 0 } ? left : null };
        // Before the step starts, and before its own approval is asked.
        return MatchProblem(state, stage) is { } problem
            ? Take(state, stage, new Cause(CatalogRouteKeys.HashChanged, ReasonHashChanged, problem, CanUndo: false))
            : state;
    }

    private static CatalogFlowState WithResultOf(CatalogFlowState state, CatalogStageSpec stage, string result)
        => state with { Results = new Dictionary<string, string>(state.Results ?? new(), StringComparer.Ordinal) { [stage.StageId] = result } };

    private static CatalogFlowState WithoutResult(CatalogFlowState state, string stageId)
    {
        if (state.Results?.ContainsKey(stageId) != true) return state;
        var left = state.Results.Where(r => r.Key != stageId).ToDictionary(r => r.Key, r => r.Value, StringComparer.Ordinal);
        return state with { Results = left.Count > 0 ? left : null };
    }

    /// <summary>What an earlier attempt of the stage reported no longer holds: not its result, and not the hash it locked.</summary>
    private static CatalogFlowState NewAttempt(CatalogFlowState state, string stageId) => WithoutLock(WithoutResult(state, stageId), stageId);

    private static bool WasSkipped(CatalogFlowState state, string stageId)
        => state.SkippedStages?.Contains(stageId, StringComparer.Ordinal) == true;

    // ── The checker ─────────────────────────────────────────────────────

    /// <summary>True when a run that goes to <paramref name="from"/> can end without running any stage: every one from there on is conditional.</summary>
    private static bool MayRunNothing(List<CatalogStageSpec> stages, int from)
    {
        for (var i = from; i != TheEnd; i = NextNormal(stages, i))
            if (stages[i].When is null) return false;
        return true;
    }

    private static void ValidateInputs(CatalogFlowSpec spec, List<string> errors)
    {
        if (spec.Inputs is not { } inputs) return;
        if (inputs.Count is 0 or > MaxInputs) errors.Add($"inputs: 1 to {MaxInputs}");
        foreach (var (name, input) in inputs)
        {
            if (!CatalogIds.IsValid(name)) errors.Add("inputs: a name is lower-case letters, digits, _ and -, at most 32, starting with a letter");
            if (input?.Values is not { Count: > 0 and <= MaxInputValues } values || !values.All(CatalogIds.IsValid)
                || values.Distinct(StringComparer.Ordinal).Count() != values.Count)
            {
                errors.Add($"inputs: each lists 1 to {MaxInputValues} different ids");
                continue;
            }
            if (input.FromLabels is not { } labels) continue;
            if (labels.Count is 0 or > MaxInputLabels) errors.Add($"inputs: from_labels maps 1 to {MaxInputLabels} labels");
            if (labels.Keys.Any(l => string.IsNullOrWhiteSpace(l) || l.Length > MaxLabelLength || l.Any(char.IsControl)))
                errors.Add($"inputs: a label is one line of 1 to {MaxLabelLength} characters");
            if (!labels.ContainsKey(AnyLabel)) errors.Add($"inputs: from_labels needs a \"{AnyLabel}\" entry, the value to use when no label matches");
            if (labels.Values.Any(v => !values.Contains(v, StringComparer.Ordinal))) errors.Add("inputs: from_labels gives a value the input does not list");
        }
    }

    private static void ValidateWhen(CatalogFlowSpec spec, List<string> errors)
    {
        var stages = spec.Stages;
        for (var i = 0; i < stages.Count; i++)
        {
            var stage = stages[i];
            if (stage.When is not { } when) continue;
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (when.Count is 0 or > MaxConditions) Error($"when has 1 to {MaxConditions} clauses");
            if (stage.OnlyOnFail || stage.Finally) Error("when is not allowed on an only_on_fail or finally stage");
            foreach (var clause in when)
            {
                if (clause is null || clause.Input is null == clause.Stage is null)
                {
                    Error("when: a clause names one input or one stage");
                    continue;
                }
                IReadOnlyCollection<string>? values;
                if (clause.Input is { } input)
                {
                    values = spec.Inputs?.GetValueOrDefault(input)?.Values;
                    if (values is null) Error("when names an input the flow does not declare");
                }
                else
                {
                    var read = IndexOf(stages, clause.Stage);
                    values = read >= 0 && read < i && stages[read] is { OnlyOnFail: false, Finally: false } from && (from.Result is not null || from.SubFlow is not null)
                        ? DeclaredKeysOf(from).ToList()
                        : null;
                    if (values is null) Error("when names a stage that is not an earlier one with a result");
                }
                if (values is null) continue;
                if (clause.In is not { Count: > 0 } wanted || wanted.Distinct(StringComparer.Ordinal).Count() != wanted.Count
                    || wanted.Any(v => !values.Contains(v, StringComparer.Ordinal)))
                    Error("when: in lists one or more different values that the input or stage declares");
            }
        }
        if (NextNormal(stages, -1) is var first and not TheEnd && MayRunNothing(stages, first))
            errors.Add("catalog spec needs at least one normal stage without when");
    }
}
