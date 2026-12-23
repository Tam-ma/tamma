using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// What a step must hand back. The client checks the whole output on its own computer and sends only
/// <see cref="Report"/>, whose values are closed; the cell checks those again. The step carries the same object.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogOutput
{
    [JsonPropertyName("report")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, CatalogReportField>? Report { get; init; }

    /// <summary>The reported enum that is the step's <c>result</c>. Without it the receipt's own <c>result</c> counts.</summary>
    [JsonPropertyName("result_from")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ResultFrom { get; init; }

    /// <summary>The first rule that matches replaces the result, or fails the attempt.</summary>
    [JsonPropertyName("rules")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<CatalogOutputRule>? Rules { get; init; }

    /// <summary>Caps on the output that stays on the computer. Only the client checks them.</summary>
    [JsonPropertyName("local")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, JsonElement>? Local { get; init; }

    /// <summary>How often the client may ask the model to correct a result that does not fit, 0 to 3. Left out means 1. Only the client counts them.</summary>
    [JsonPropertyName("repair_turns")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? RepairTurns { get; init; }
}

/// <summary>The type of one reported value: exactly one of these.</summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogReportField
{
    [JsonPropertyName("enum")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<string>? Enum { get; init; }

    [JsonPropertyName("count")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Count { get; init; }

    [JsonPropertyName("bool")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Bool { get; init; }

    [JsonPropertyName("sha256")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Sha256 { get; init; }

    [JsonIgnore] public bool HasOneType => (Enum is null ? 0 : 1) + (Count ? 1 : 0) + (Bool ? 1 : 0) + (Sha256 ? 1 : 0) == 1;

    public bool Fits(JsonElement value) => this switch
    {
        { Enum: { } values } => value.ValueKind == JsonValueKind.String && values.Contains(value.GetString()!, StringComparer.Ordinal),
        { Count: true } => CatalogReport.CountOf(value) is not null,
        { Bool: true } => value.ValueKind is JsonValueKind.True or JsonValueKind.False,
        _ => value.ValueKind == JsonValueKind.String && CatalogReport.IsSha256(value.GetString()),
    };
}

/// <summary><c>{"if": {"eq": ["met", "criteria"]}, "result": "ready"}</c></summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogOutputRule
{
    [JsonPropertyName("if")] public required Dictionary<string, JsonElement> If { get; init; }
    [JsonPropertyName("result")] public required string Result { get; init; }
}

/// <summary>The closed values a receipt may report: an id, a sha256, a count or a bool.</summary>
public static class CatalogReport
{
    public const int MaxFields = 16;
    public const int MaxCount = 1_000_000;

    public static bool IsSha256(string? value) => value is { Length: 64 } && value.All(c => c is (>= '0' and <= '9') or (>= 'a' and <= 'f'));

    public static int? CountOf(JsonElement value)
        => value.ValueKind == JsonValueKind.Number && value.TryGetInt32(out var n) && n is >= 0 and <= MaxCount ? n : null;

    /// <summary>No name or value can hold free text. Whether the step declared them is the policy's to judge.</summary>
    public static bool IsWellFormed(IReadOnlyDictionary<string, JsonElement> report)
        => report.Count <= MaxFields && report.All(f => CatalogIds.IsValid(f.Key) && f.Value.ValueKind switch
        {
            JsonValueKind.String => f.Value.GetString() is var text && (CatalogIds.IsValid(text) || IsSha256(text)),
            JsonValueKind.Number => CountOf(f.Value) is not null,
            JsonValueKind.True or JsonValueKind.False => true,
            _ => false,
        });
}

/// <summary>Output contracts (<c>output</c>, engine 8).</summary>
public static partial class CatalogFlowPolicy
{
    public const int MaxOutputRules = 8;
    public const int MaxLocalFields = 16;
    public const int MaxLocalItems = 100;
    public const int MaxLocalChars = 10_000;
    public const int MaxRepairTurns = 3;

    public const string ReasonOutputInvalid = "output_invalid";

    /// <summary>A rule's result that fails the attempt.</summary>
    private const string RuleFailed = CatalogRouteKeys.Failed;

    private static readonly string[] s_countOperators = { "eq", "ne", "gt", "lte" };

    /// <summary>
    /// The step's result once its report fits the contract. <c>Fits</c> is false when a value is missing,
    /// not declared or of the wrong type, when the receipt contradicts itself, or when a rule fails it.
    /// </summary>
    private static (bool Fits, string? Result) JudgeOutput(CatalogStageSpec stage, StepReceipt receipt)
    {
        if (stage.Output is not { } output) return (true, receipt.Result);
        var declared = output.Report ?? new();
        var report = receipt.Report ?? new();
        if (report.Count != declared.Count || !declared.All(f => report.TryGetValue(f.Key, out var value) && f.Value.Fits(value))) return (false, null);

        var result = receipt.Result;
        if (output.ResultFrom is { } from)
        {
            result = report[from].GetString();
            if (receipt.Result is not null && receipt.Result != result) return (false, null);
        }
        // Without a result of its own there is nothing a rule could replace.
        if (stage.Result is not null && result is null) return (true, null);
        var rule = output.Rules?.FirstOrDefault(r => Matches(r, report));
        return rule is null ? (true, result) : rule.Result == RuleFailed ? (false, null) : (true, rule.Result);
    }

    private static bool Matches(CatalogOutputRule rule, IReadOnlyDictionary<string, JsonElement> report)
    {
        var (op, operands) = rule.If.Single();
        var value = report[operands[0].GetString()!];
        var other = operands[1];
        switch (op)
        {
            case "is": return value.GetBoolean() == other.GetBoolean();
            case "in": return other.EnumerateArray().Any(v => v.GetString() == value.GetString());
        }
        var left = CatalogReport.CountOf(value)!.Value;
        var right = CatalogReport.CountOf(other.ValueKind == JsonValueKind.String ? report[other.GetString()!] : other)!.Value;
        return op switch { "eq" => left == right, "ne" => left != right, "gt" => left > right, _ => left <= right };
    }

    // ── The checker ─────────────────────────────────────────────────────

    private static void ValidateOutputs(List<CatalogStageSpec> stages, List<string> errors)
    {
        foreach (var stage in stages)
        {
            if (stage.Output is not { } output) continue;
            void Error(string text) => errors.Add($"stage '{stage.StageId}': {text}");

            if (stage.IsGate) Error("a gate has no output");
            if (stage.OnlyOnFail && stage.ForEach is not null) Error("output cannot be used on an only_on_fail stage with for_each, which may have nothing to do");
            if (output.Report is null && output.Local is null) Error("output has a report, a local part or both");
            if (output.RepairTurns is < 0 or > MaxRepairTurns) Error($"output.repair_turns is 0 to {MaxRepairTurns}");

            var report = output.Report ?? new();
            if (output.Report is not null && report.Count is 0 or > CatalogReport.MaxFields) Error($"output.report has 1 to {CatalogReport.MaxFields} fields");
            if (!report.Keys.All(CatalogIds.IsValid)) Error("output.report: a name is lower-case letters, digits, _ and -, at most 32, starting with a letter");
            foreach (var field in report.Values)
            {
                if (field is not { HasOneType: true }) Error("output.report: a field is one of enum, count, bool or sha256");
                else if (field.Enum is { } values
                         && (values.Count is 0 or > MaxResults || !values.All(CatalogIds.IsValid) || values.Distinct(StringComparer.Ordinal).Count() != values.Count))
                    Error($"output.report: an enum lists 1 to {MaxResults} different ids");
            }

            if (output.ResultFrom is { } from
                && (report.GetValueOrDefault(from)?.Enum is not { } results || stage.Result is null || !results.ToHashSet(StringComparer.Ordinal).SetEquals(stage.Result)))
                Error("output.result_from names an enum of the report with the same values as the stage's result");

            if (output.Rules is { } rules)
            {
                if (rules.Count is 0 or > MaxOutputRules) Error($"output.rules has 1 to {MaxOutputRules} rules");
                foreach (var rule in rules)
                {
                    if (rule is null || !IsCondition(rule.If, report)) Error("output.rules: if is one of eq, ne, gt, lte (a count, and a count or a number), is (a bool, and true or false) or in (an enum, and some of its values)");
                    if (rule is not null && rule.Result != RuleFailed && stage.Result?.Contains(rule.Result, StringComparer.Ordinal) != true)
                        Error($"output.rules: a result is one the stage declares, or {RuleFailed}");
                }
            }
            if (output.Local is { } local) ValidateLocal(local, Error);
        }
    }

    private static bool IsCondition(Dictionary<string, JsonElement>? condition, Dictionary<string, CatalogReportField> report)
    {
        if (condition is not { Count: 1 }) return false;
        var (op, operands) = condition.Single();
        if (operands.ValueKind != JsonValueKind.Array || operands.GetArrayLength() != 2) return false;
        if (FieldOf(operands[0]) is not { } field) return false;
        var other = operands[1];
        if (s_countOperators.Contains(op, StringComparer.Ordinal))
            return field.Count && (CatalogReport.CountOf(other) is not null || FieldOf(other) is { Count: true });
        return op switch
        {
            "is" => field.Bool && other.ValueKind is JsonValueKind.True or JsonValueKind.False,
            "in" => field.Enum is not null && other.ValueKind == JsonValueKind.Array && other.GetArrayLength() > 0 && other.EnumerateArray().All(field.Fits),
            _ => false,
        };

        CatalogReportField? FieldOf(JsonElement name) => name.ValueKind == JsonValueKind.String ? report.GetValueOrDefault(name.GetString()!) : null;
    }

    private static void ValidateLocal(Dictionary<string, JsonElement> local, Action<string> error)
    {
        if (local.Count is 0 or > MaxLocalFields) error($"output.local has 1 to {MaxLocalFields} fields");
        foreach (var (name, value) in local)
        {
            if (!CatalogIds.IsValid(name)) error("output.local: a name is lower-case letters, digits, _ and -, at most 32, starting with a letter");
            else if (name is "sections" or "documents")
            {
                if (value.ValueKind != JsonValueKind.Array || value.GetArrayLength() is 0 or > MaxLocalFields
                    || !value.EnumerateArray().All(v => v.ValueKind == JsonValueKind.String && CatalogIds.IsValid(v.GetString())))
                    error($"output.local.{name} lists 1 to {MaxLocalFields} ids");
            }
            else if (value.ValueKind != JsonValueKind.Object || !value.EnumerateObject().Any()
                     || !value.EnumerateObject().All(p => p.Name is "max_items" or "max_chars" && CatalogReport.CountOf(p.Value) is { } n
                         && n >= 1 && n <= (p.Name == "max_items" ? MaxLocalItems : MaxLocalChars)))
                error($"output.local: a field has max_items (1 to {MaxLocalItems}), max_chars (1 to {MaxLocalChars}) or both");
        }
    }

    // ── Dry runs ────────────────────────────────────────────────────────

    /// <summary>Tries at most this many reports for a dry run.</summary>
    private const int MaxPassingTries = 20_000;

    /// <summary>A report that passes the contract, with <paramref name="wanted"/> as the result when the rules allow it.</summary>
    private static JsonObject PassingReport(CatalogStageSpec stage, string? wanted)
    {
        var fields = stage.Output!.Report!.ToList();
        var numbers = (stage.Output.Rules ?? new()).SelectMany(r => r.If.Values).SelectMany(o => o.EnumerateArray())
            .Select(CatalogReport.CountOf).OfType<int>().SelectMany(n => new[] { n, n + 1, n - 1 });
        var counts = numbers.Append(1).Append(0).Where(n => n is >= 0 and <= CatalogReport.MaxCount).Distinct().ToList();
        var choices = fields.Select(f => f.Value switch
        {
            { Enum: { } values } => (f.Key == stage.Output.ResultFrom && wanted is not null ? values.OrderBy(v => v != wanted) : values.AsEnumerable())
                .Select(v => JsonSerializer.SerializeToElement(v)).ToList(),
            { Count: true } => counts.Select(n => JsonSerializer.SerializeToElement(n)).ToList(),
            { Bool: true } => new() { JsonSerializer.SerializeToElement(true), JsonSerializer.SerializeToElement(false) },
            _ => new List<JsonElement> { JsonSerializer.SerializeToElement(StageOutputs.Sha256) },
        }).ToList();

        var at = new int[fields.Count];
        Dictionary<string, JsonElement> Current() => fields.Select((f, i) => (f.Key, Value: choices[i][at[i]])).ToDictionary(f => f.Key, f => f.Value);
        var first = Current();
        Dictionary<string, JsonElement>? passing = null;
        for (var tries = 0; tries < MaxPassingTries; tries++)
        {
            var report = Current();
            var (fits, result) = JudgeOutput(stage, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, Report = report, Result = stage.Output.ResultFrom is null ? wanted : null,
            });
            if (fits && result == wanted) return ToJson(report);
            if (fits) passing ??= report;

            var digit = 0;
            while (digit < at.Length && ++at[digit] == choices[digit].Count) at[digit++] = 0;
            if (digit == at.Length) break;
        }
        return ToJson(passing ?? first);

        static JsonObject ToJson(Dictionary<string, JsonElement> report) => JsonSerializer.SerializeToNode(report)!.AsObject();
    }
}
