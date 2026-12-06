using System.Text.Json;

namespace Tamma.Api.Services.Orchestrator.Tools;

/// <summary>
/// The workflow or document an Orchestrator tool call concerns, read from its arguments and result,
/// so its events can be tagged with it (a model taking over finds each one's information by tag).
/// </summary>
internal sealed record OrchestratorToolRefs(
    string? WorkflowInstanceId, string? DocumentId, bool Dispatched, string? WorkflowName, string? InitialTask)
{
    /// <summary>Longest initial task kept on a dispatch record.</summary>
    public const int MaxInitialTaskChars = 4000;

    private static readonly OrchestratorToolRefs None = new(null, null, false, null, null);

    public static OrchestratorToolRefs From(string toolName, string? argumentsJson, string? resultJson)
    {
        try
        {
            var args = Parse(argumentsJson);
            var result = Parse(resultJson);
            var instanceId = Str(result, "instanceId") ?? Str(args, "instanceId");
            var documentId = Str(args, "documentId") ?? Str(result, "documentId");
            var dispatched = string.Equals(toolName, "workflow_control", StringComparison.Ordinal)
                && result is { } r && r.TryGetProperty("dispatched", out var d) && d.ValueKind == JsonValueKind.True;
            string? initialTask = null;
            if (dispatched && args is { } a && a.TryGetProperty("input", out var input))
            {
                initialTask = input.GetRawText();
                if (initialTask.Length > MaxInitialTaskChars) initialTask = initialTask[..MaxInitialTaskChars] + "...";
            }
            return new(instanceId, documentId, dispatched,
                dispatched ? Str(result, "workflowName") ?? Str(args, "workflowName") : null, initialTask);
        }
        catch (JsonException)
        {
            return None;
        }
    }

    private static JsonElement? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.ValueKind == JsonValueKind.Object ? doc.RootElement.Clone() : null;
    }

    private static string? Str(JsonElement? obj, string name)
        => obj is { } o && o.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(v.GetString())
            ? v.GetString()
            : null;
}
