using System.Globalization;
using System.Text;
using System.Text.Json;
using Tamma.Core.Redaction;

namespace Tamma.Core.StatusAnswer;

/// <summary>A heading and the text under it.</summary>
public sealed record StatusSourceSection(string Heading, string Text);

/// <summary>
/// The text of a document or an event for its source page. Same rules as the chat reply
/// (<see cref="StatusAnswerFormatter.Clean"/>): credentials redacted, no control or direction
/// characters, and a limit; only the line breaks stay.
/// </summary>
public static class StatusSourceText
{
    /// <summary>A stored document body, one section per field.</summary>
    public static IReadOnlyList<StatusSourceSection> Document(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var body = JsonDocument.Parse(json);
            return body.RootElement.ValueKind == JsonValueKind.Object
                ? Fields(body.RootElement.EnumerateObject().Select(p => (p.Name, p.Value)))
                : Bound([new StatusSourceSection("Text", Render(null, body.RootElement, 0))]);
        }
        catch (JsonException)
        {
            return Plain("Text", CredentialRedactor.Withheld);
        }
    }

    public static IReadOnlyList<StatusSourceSection> Fields(IEnumerable<(string Name, JsonElement Value)> fields) =>
        Bound(fields.Select(f => new StatusSourceSection(StatusAnswerWords.Name(f.Name), Render(f.Name, f.Value, 0))));

    public static IReadOnlyList<StatusSourceSection> Plain(string heading, string? text) =>
        Bound([new StatusSourceSection(heading, text ?? string.Empty)]);

    private static List<StatusSourceSection> Bound(IEnumerable<StatusSourceSection> sections)
    {
        var kept = new List<StatusSourceSection>();
        var left = StatusAnswerPolicy.MaxPageChars;
        foreach (var section in sections)
        {
            var text = CleanLines(section.Text);
            if (text.Length == 0) continue;
            if (left <= 0) break;
            kept.Add(section with { Heading = StatusAnswerFormatter.Clean(section.Heading), Text = text.Length <= left ? text : text[..left] + "…" });
            left -= text.Length;
        }
        return kept;
    }

    /// <summary>
    /// A value as text. The stored name decides first: the value of <c>apiKey</c> is never shown, and
    /// only a state, role or type is said in words. Anything else stays as stored. Every string is
    /// redacted before it is reworded or joined, so no part of a credential can be left over.
    /// </summary>
    private static string Render(string? name, JsonElement value, int depth)
    {
        if (CredentialRedactor.NamesCredential(name) && value.ValueKind is not (JsonValueKind.Null or JsonValueKind.True or JsonValueKind.False))
            return CredentialRedactor.Placeholder;
        var indent = new string(' ', depth * 2);
        switch (value.ValueKind)
        {
            case JsonValueKind.Object:
                return string.Join('\n', value.EnumerateObject()
                    .Select(p => (p.Name, Text: Render(p.Name, p.Value, depth + 1), Nested: Nested(p.Value)))
                    .Where(p => !string.IsNullOrWhiteSpace(p.Text))
                    .Select(p => $"{indent}{StatusAnswerWords.Name(p.Name)}: {(p.Nested && p.Text != CredentialRedactor.Placeholder ? "\n" : string.Empty)}{p.Text}"));
            case JsonValueKind.Array:
                return string.Join('\n', value.EnumerateArray()
                    .Select(item => (Text: Render(name, item, depth + 1), Nested: Nested(item)))
                    .Where(i => !string.IsNullOrWhiteSpace(i.Text))
                    .Select(i => $"{indent}- {(i.Nested ? i.Text.TrimStart() : i.Text)}"));
            case JsonValueKind.String:
                return StatusAnswerWords.Field(name, CredentialRedactor.RedactKeepLines(value.GetString())!);
            case JsonValueKind.True: return "Yes";
            case JsonValueKind.False: return "No";
            case JsonValueKind.Number: return value.GetRawText();
            default: return string.Empty;
        }
    }

    private static bool Nested(JsonElement value) => value.ValueKind is JsonValueKind.Object or JsonValueKind.Array;

    private static string CleanLines(string text)
    {
        var sb = new StringBuilder();
        foreach (var c in CredentialRedactor.RedactKeepLines(text.Replace("\r\n", "\n")) ?? string.Empty)
        {
            if (c is not ('\n' or '\t') && char.IsControl(c)) continue;
            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            sb.Append(c);
        }
        return sb.ToString().TrimEnd().TrimStart('\n');
    }
}
