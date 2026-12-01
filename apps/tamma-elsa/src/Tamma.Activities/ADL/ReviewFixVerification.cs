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

    /// <summary>
    /// Actionable items from <paramref name="analysisJson"/> that <paramref name="fixResult"/>
    /// did not address. Evidence is per comment: a fix description on the same file that
    /// names the same line or quotes the same comment. A bare "file was touched" only counts
    /// for a file that has exactly one comment, so one fix in a file cannot clear every
    /// comment on it.
    /// </summary>
    public static IReadOnlyList<ReviewFixItem> Unaddressed(string? analysisJson, ReviewFixResult? fixResult)
    {
        var items = ReadItems(analysisJson);
        if (items.Count == 0) return items;
        if (fixResult is null || !fixResult.Success) return items;

        var commentsPerFile = items
            .Where(i => !string.IsNullOrWhiteSpace(i.FilePath))
            .GroupBy(i => Normalize(i.FilePath), StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => g.Count(), StringComparer.OrdinalIgnoreCase);
        var touched = new HashSet<string>(
            fixResult.FilesFixed.Concat(fixResult.FixDescriptions.Select(d => d.FilePath))
                .Where(p => !string.IsNullOrWhiteSpace(p)).Select(Normalize),
            StringComparer.OrdinalIgnoreCase);

        return items.Where(i => !IsAddressed(i, fixResult.FixDescriptions, touched, commentsPerFile)).ToList();
    }

    private static bool IsAddressed(
        ReviewFixItem item, IReadOnlyList<ReviewFixDescription> descriptions,
        HashSet<string> touched, IReadOnlyDictionary<string, int> commentsPerFile)
    {
        var comment = item.Comment.Trim();
        var file = string.IsNullOrWhiteSpace(item.FilePath) ? null : Normalize(item.FilePath);

        foreach (var d in descriptions)
        {
            var sameFile = file is null
                ? string.IsNullOrWhiteSpace(d.FilePath)
                : string.Equals(Normalize(d.FilePath ?? ""), file, StringComparison.OrdinalIgnoreCase);
            var sameComment = !string.IsNullOrWhiteSpace(d.OriginalComment)
                && string.Equals(d.OriginalComment.Trim(), comment, StringComparison.Ordinal);
            var sameLine = item.Line is not null && d.Line == item.Line;
            if ((sameFile && (sameLine || sameComment)) || (file is null && sameComment)) return true;
        }

        return file is not null && touched.Contains(file)
            && commentsPerFile.TryGetValue(file, out var n) && n == 1;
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
