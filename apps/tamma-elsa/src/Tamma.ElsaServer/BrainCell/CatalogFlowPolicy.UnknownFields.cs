using System.Reflection;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Fields nobody knows. The spec, a stage and its <c>on_fail</c> are read without them, so a misspelled
/// <c>read_only</c> would leave a step free to change things. Every other object of a spec refuses them when it is read.
/// </summary>
public static partial class CatalogFlowPolicy
{
    /// <summary>The first engine whose versions may not have a field the engine does not know.</summary>
    private const int UnknownFieldsRefusedSince = 17;

    private static readonly IReadOnlySet<string> s_specFields = FieldsOf(typeof(CatalogFlowSpec));
    private static readonly IReadOnlySet<string> s_stageFields = FieldsOf(typeof(CatalogStageSpec));
    private static readonly IReadOnlySet<string> s_onFailFields = FieldsOf(typeof(CatalogOnFail));

    /// <summary>The refusals for a version that says it needs engine 17, whatever fields it uses. Older ones stay as they were published.</summary>
    public static IReadOnlyList<string> UnknownFieldProblems(string? specJson, int declaredEngine)
    {
        var problems = new List<string>();
        if (declaredEngine < UnknownFieldsRefusedSince || string.IsNullOrWhiteSpace(specJson)) return problems;
        try
        {
            using var doc = JsonDocument.Parse(specJson);
            var spec = doc.RootElement;
            Check(spec, s_specFields, "catalog spec: ");
            if (spec.ValueKind != JsonValueKind.Object || !spec.TryGetProperty("stages", out var stages) || stages.ValueKind != JsonValueKind.Array) return problems;
            foreach (var stage in stages.EnumerateArray().Where(s => s.ValueKind == JsonValueKind.Object))
            {
                var place = $"stage '{(stage.TryGetProperty("stage_id", out var id) ? JsonEncodedText.Encode(id.ToString()) : null)}': ";
                Check(stage, s_stageFields, place);
                if (stage.TryGetProperty("on_fail", out var onFail)) Check(onFail, s_onFailFields, place + "on_fail: ");
            }
        }
        catch (JsonException)
        {
            // ValidateSpec says what is wrong with it.
        }
        return problems;

        void Check(JsonElement e, IReadOnlySet<string> known, string place)
        {
            if (e.ValueKind != JsonValueKind.Object) return;
            problems.AddRange(e.EnumerateObject().Where(p => !known.Contains(p.Name))
                .Select(p => $"{place}there is no field '{JsonEncodedText.Encode(p.Name)}'"));
        }
    }

    /// <summary>Names the first stage that cannot be read, for the serializer's message, which does not. Empty when it is not a stage.</summary>
    private static string UnreadableStage(string specJson)
    {
        try
        {
            using var doc = JsonDocument.Parse(specJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object || !doc.RootElement.TryGetProperty("stages", out var stages) || stages.ValueKind != JsonValueKind.Array) return string.Empty;
            foreach (var stage in stages.EnumerateArray())
            {
                try { stage.Deserialize<CatalogStageSpec>(); }
                catch (JsonException)
                {
                    return stage.ValueKind == JsonValueKind.Object && stage.TryGetProperty("stage_id", out var id) ? $"stage '{JsonEncodedText.Encode(id.ToString())}': " : string.Empty;
                }
            }
        }
        catch (JsonException)
        {
            // Not JSON at all.
        }
        return string.Empty;
    }

    private static HashSet<string> FieldsOf(Type type) => type.GetProperties()
        .Select(p => p.GetCustomAttribute<JsonPropertyNameAttribute>()?.Name).OfType<string>().ToHashSet(StringComparer.Ordinal);
}
