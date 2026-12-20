using System.Text.Json;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Reads the policy values a Brain flow definition hands its Init activity as JSON text
/// (Studio and the flow editor edit them as plain strings). A value that does not parse is a
/// defect in the definition: the run stops at Init with the input's name, never guesses.
/// </summary>
public static class DesktopFlowSettings
{
    public const string DefaultFanOutLabelsJson = "[\"fanout\",\"epic\",\"tamma:fanout\"]";

    public const string DefaultStageRetriesJson =
        "{\"plan\":2,\"implement\":3,\"verify\":3,\"repair\":3,\"sync\":3,\"review\":2,\"accept\":2,"
        + "\"push\":1,\"open_pull_request\":1,\"merge\":1}";

    /// <summary>A JSON array of labels; null or blank text means "the built-in list".</summary>
    public static IReadOnlyList<string>? ReadLabels(string? json, string inputName)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var labels = JsonSerializer.Deserialize<List<string>>(json);
            if (labels is null || labels.Any(string.IsNullOrWhiteSpace))
                throw new InvalidOperationException($"{inputName} must be a JSON array of non-empty labels");
            return labels;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{inputName} is not a JSON array of labels: {ex.Message}", ex);
        }
    }

    /// <summary>A JSON object of whole-number budgets by stage; null or blank text means "the built-in budgets".</summary>
    public static IReadOnlyDictionary<string, int>? ReadBudgets(string? json, string inputName)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            var budgets = JsonSerializer.Deserialize<Dictionary<string, int>>(json);
            if (budgets is null || budgets.Values.Any(v => v < 0))
                throw new InvalidOperationException($"{inputName} must be a JSON object of budgets of 0 or more");
            return budgets;
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{inputName} is not a JSON object of stage budgets: {ex.Message}", ex);
        }
    }
}
