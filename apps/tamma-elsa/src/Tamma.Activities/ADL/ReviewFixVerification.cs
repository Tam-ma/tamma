using System.Text.Json;
using Tamma.Activities.ADL.Models;

namespace Tamma.Activities.ADL;

/// <summary>
/// Checks a review-fix round against the analysis it was asked to address: every actionable
/// review item must have an applied fix for its file (or, for an item without a file, a fix
/// description naming its comment). Items without one are returned so the next round works
/// on what is left. This is evidence the round covered each comment; it is not a test run.
/// </summary>
public static class ReviewFixVerification
{
    private static readonly JsonSerializerOptions Options = new() { PropertyNameCaseInsensitive = true };

    /// <summary>Actionable items from <paramref name="analysisJson"/> that <paramref name="fixResult"/> did not address.</summary>
    public static IReadOnlyList<ReviewFixItem> Unaddressed(string? analysisJson, ReviewFixResult? fixResult)
    {
        var items = ReadItems(analysisJson);
        if (items.Count == 0) return items;
        if (fixResult is null || !fixResult.Success) return items;

        var fixedFiles = new HashSet<string>(
            fixResult.FilesFixed.Concat(fixResult.FixDescriptions.Select(d => d.FilePath))
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(Normalize),
            StringComparer.OrdinalIgnoreCase);
        var fixedComments = new HashSet<string>(
            fixResult.FixDescriptions.Select(d => d.OriginalComment).Where(c => !string.IsNullOrWhiteSpace(c)).Select(c => c.Trim()),
            StringComparer.Ordinal);

        return items.Where(i => string.IsNullOrWhiteSpace(i.FilePath)
                ? !fixedComments.Contains(i.Comment.Trim())
                : !fixedFiles.Contains(Normalize(i.FilePath)))
            .ToList();
    }

    /// <summary>An analysis JSON holding only <paramref name="remaining"/>, for the next round.</summary>
    public static string Narrow(string? analysisJson, IReadOnlyList<ReviewFixItem> remaining)
    {
        ReviewAnalysisResult? analysis = null;
        try { analysis = string.IsNullOrWhiteSpace(analysisJson) ? null : JsonSerializer.Deserialize<ReviewAnalysisResult>(analysisJson, Options); }
        catch (JsonException) { }
        analysis ??= new ReviewAnalysisResult();
        analysis.FixItems = remaining.ToList();
        analysis.ActionableComments = remaining.Count;
        analysis.HasActionableComments = remaining.Count > 0;
        return JsonSerializer.Serialize(analysis);
    }

    private static List<ReviewFixItem> ReadItems(string? analysisJson)
    {
        if (string.IsNullOrWhiteSpace(analysisJson)) return new List<ReviewFixItem>();
        try
        {
            var analysis = JsonSerializer.Deserialize<ReviewAnalysisResult>(analysisJson, Options);
            return analysis?.FixItems?.Where(i => ReviewCommentCategory.IsActionable(i.Category)).ToList()
                   ?? new List<ReviewFixItem>();
        }
        catch (JsonException)
        {
            return new List<ReviewFixItem>();
        }
    }

    private static string Normalize(string path) => path.Trim().TrimStart('.', '/').Replace('\\', '/');
}
