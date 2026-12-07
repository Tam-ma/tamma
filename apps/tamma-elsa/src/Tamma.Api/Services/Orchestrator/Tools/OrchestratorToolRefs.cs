using System.Text.Json;
using Tamma.Core.Redaction;

namespace Tamma.Api.Services.Orchestrator.Tools;

/// <summary>
/// The workflow or document a successful Orchestrator tool call concerns, read from its arguments and
/// result, so its events can be tagged with it (a model taking over finds each one's information by tag).
/// </summary>
internal sealed record OrchestratorToolRefs(
    string? WorkflowInstanceId, string? DocumentId, bool Dispatched, string? WorkflowName, string? InitialTask,
    string? Repository = null)
{
    /// <summary>Longest initial task kept on a dispatch record.</summary>
    public const int MaxInitialTaskChars = 4000;

    /// <summary>Longest id kept as a tag; longer values are not ids and are dropped.</summary>
    public const int MaxIdChars = 64;

    private static readonly OrchestratorToolRefs None = new(null, null, false, null, null);
    private static readonly string[] InstanceIdNames = { "instanceId", "workflowInstanceId" };

    /// <summary>
    /// A failed call concerns nothing (its arguments are only what the model asked for). Ids that are
    /// not short plain ids are dropped. The initial task (the dispatch input, or the whole arguments
    /// when there is no input) has credentials redacted and is capped.
    /// </summary>
    public static OrchestratorToolRefs From(string toolName, string? argumentsJson, string? resultJson, bool success = true)
    {
        if (!success) return None;
        try
        {
            var args = Parse(argumentsJson);
            var result = Parse(resultJson);
            var instanceId = Id(result, InstanceIdNames) ?? Id(args, InstanceIdNames);
            var documentId = Id(args, "documentId") ?? Id(result, "documentId");
            var dispatched = string.Equals(toolName, "workflow_control", StringComparison.Ordinal)
                && result is { } r && Get(r, "dispatched") is { ValueKind: JsonValueKind.True };
            string? initialTask = null;
            string? repository = null;
            if (dispatched && args is { } a)
            {
                repository = Str(args, "repo") ?? Str(args, "repository")
                    ?? (Get(a, "input") is { ValueKind: JsonValueKind.Object } inp ? Str(inp, "repository") ?? Str(inp, "repo") : null);
                var raw = Get(a, "input") is { } input ? input.GetRawText() : a.GetRawText();
                initialTask = Clip(CredentialRedactor.RedactJsonStrings(raw) ?? "", MaxInitialTaskChars);
            }
            return new(instanceId, documentId, dispatched,
                dispatched ? Str(result, "workflowName") ?? Str(args, "workflowName") : null, initialTask,
                repository is not null && repository.Length <= 200 ? repository : null);
        }
        catch (JsonException)
        {
            return None;
        }
    }

    /// <summary>Cuts <paramref name="text"/> to at most <paramref name="max"/> characters plus "...", never inside a surrogate pair.</summary>
    internal static string Clip(string text, int max)
    {
        if (text.Length <= max) return text;
        var cut = Math.Max(0, max);
        if (cut > 0 && char.IsHighSurrogate(text[cut - 1])) cut--;
        return text[..cut] + "...";
    }

    private static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
    }

    private static JsonElement? Get(JsonElement obj, string name)
    {
        foreach (var p in obj.EnumerateObject())
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase))
                return p.Value;
        return null;
    }

    private static string? Str(JsonElement? obj, string name)
        => obj is { } o && Get(o, name) is { ValueKind: JsonValueKind.String } v && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;

    private static string? Id(JsonElement? obj, params string[] names)
    {
        foreach (var name in names)
            if (Str(obj, name) is { } v && IsPlainId(v))
                return v;
        return null;
    }

    private static bool IsPlainId(string value)
        => value.Length <= MaxIdChars && value.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_' or '.' or ':');
}
