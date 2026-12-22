using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Text with placeholders, <c>{"fill": "Tidy {plan.files} files?"}</c>. Only the client fills it, on its own
/// computer: the cell checks the placeholders when the flow loads and passes the template on as it is.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogFill
{
    [JsonPropertyName("fill")] public required string Fill { get; init; }
}

/// <summary>A flow text: plain, or a template the client fills.</summary>
[JsonConverter(typeof(CatalogTextConverter))]
public sealed record CatalogText(string? Plain, CatalogFill? Template = null)
{
    public static implicit operator CatalogText?(string? plain) => plain is null ? null : new CatalogText(plain);
}

public sealed class CatalogTextConverter : JsonConverter<CatalogText>
{
    public override CatalogText Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options) => reader.TokenType switch
    {
        JsonTokenType.String => new CatalogText(reader.GetString()),
        JsonTokenType.StartObject => new CatalogText(null, JsonSerializer.Deserialize<CatalogFill>(ref reader)),
        _ => throw new JsonException("a text is a string, or an object with fill"),
    };

    public override void Write(Utf8JsonWriter writer, CatalogText value, JsonSerializerOptions options)
    {
        if (value.Template is { } template) JsonSerializer.Serialize(writer, template);
        else writer.WriteStringValue(value.Plain);
    }
}

/// <summary>
/// The questions a gate or an <c>ask</c> shows: a list in the output that <see cref="Stage"/> left on the
/// computer. The cell gets the choice and nothing else.
/// </summary>
[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record CatalogQuestionsFrom
{
    [JsonPropertyName("stage")] public required string Stage { get; init; }

    /// <summary>A field of that stage's <c>output.local</c> with <c>max_items</c>.</summary>
    [JsonPropertyName("field")] public required string Field { get; init; }

    /// <summary>The client leaves out questions it already asked in this run.</summary>
    [JsonPropertyName("dedupe")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Dedupe { get; init; }
}

/// <summary>What a wait shows that only the client has. Saved with the wait.</summary>
public sealed record CatalogWaitText
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CatalogFill? Question { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public CatalogQuestionsFrom? QuestionsFrom { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] public List<string>? ReadsStages { get; init; }
}

/// <summary>Why the client could not fill a text or show the questions.</summary>
public static class CatalogFillReasons
{
    /// <summary>The filled text is over its cap. It is never cut short.</summary>
    public const string TooLong = "fill_too_long";
    /// <summary>The client no longer has an output the text needs.</summary>
    public const string MissingOutput = "missing_stage_output";

    public static bool IsKnown(string? reason) => reason is TooLong or MissingOutput;
}

/// <summary>The placeholders of a template: <c>{stage.field}</c> or <c>{input.name}</c>.</summary>
public static partial class CatalogPlaceholders
{
    /// <summary>The word before the dot that means a flow input.</summary>
    public const string Input = "input";

    /// <param name="Stage">Null for an input.</param>
    public sealed record Placeholder(string? Stage, string Name);

    [GeneratedRegex(@"\{([^{}]*)\}", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();

    public static bool HasBrace(string? text) => text?.AsSpan().IndexOfAny('{', '}') >= 0;

    /// <summary>Null when a brace is not part of a placeholder, or a placeholder is not a name, a dot and a name.</summary>
    public static IReadOnlyList<Placeholder>? Read(string template)
    {
        if (HasBrace(Pattern().Replace(template, string.Empty))) return null;
        var found = new List<Placeholder>();
        foreach (Match match in Pattern().Matches(template))
        {
            if (Split(match.Groups[1].Value) is not { } path) return null;
            found.Add(new Placeholder(path.Stage == Input ? null : path.Stage, path.Field));
        }
        return found;
    }

    /// <summary>The two names of <c>stage.field</c>. A stage id may hold dots, a field name never does.</summary>
    internal static (string Stage, string Field)? Split(string path)
        => path.LastIndexOf('.') is var dot and > 0 && CatalogIds.IsValid(path[(dot + 1)..]) ? (path[..dot], path[(dot + 1)..]) : null;
}
