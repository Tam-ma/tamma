using System.Text.Json;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.TechDebt;

/// <summary>One open tracker issue labelled <c>tech-debt</c> or <c>known-issue</c>.</summary>
public sealed record DebtIssue(int Number, string Title, string Body, IReadOnlyList<string> Labels, string Url);

/// <summary>
/// The issues one sweep triages, how many it skipped because triage already handled them,
/// and how many are left for the next sweep because of the per-sweep limit.
/// </summary>
public sealed record DebtSelection(IReadOnlyList<DebtIssue> Items, int AlreadyHandled, int LeftForNextRun);

/// <summary>The labels to add to and remove from an issue after its triage.</summary>
public sealed record DebtLabelChange(IReadOnlyList<string> Add, IReadOnlyList<string> Remove);

/// <summary>
/// Story 41-11 — the pure rules of the <c>tech-debt-triage</c> sweep. The sweep reads the open
/// issues labelled <c>tech-debt</c> or <c>known-issue</c> (the labels the <c>file_issue</c>
/// directive files deferred review findings under), triages each one that triage has not
/// handled yet, and writes the triage labels back.
///
/// <para>The labels are the record of what is done, the same rule <c>issue-triage</c> uses
/// (<see cref="TriageLabels.SkipTriage"/>): an issue with a <c>tamma:</c> kind and automation
/// label, or one handed to a person, is skipped. So the two sweeps never triage the same issue
/// twice, whichever runs first.</para>
/// </summary>
public static class TechDebtTriage
{
    public const string TechDebtLabel = "tech-debt";
    public const string KnownIssueLabel = "known-issue";

    /// <summary>The labels the sweep reads issues by, one listing call each.</summary>
    public static readonly IReadOnlyList<string> SourceLabels = new[] { TechDebtLabel, KnownIssueLabel };

    /// <summary>Items one sweep triages when the trigger does not say. Each one is a reviewed
    /// document with model cost, so the default is modest; the rest wait for the next sweep.</summary>
    public const int DefaultMaxItems = 20;

    public const int MaxItemsCap = 100;

    private const int UnsetPriorityRank = 4;

    /// <summary>
    /// Read one <c>/api/engine/issues</c> page (<c>{"issues":[…]}</c>). Labels may be strings or
    /// <c>{"name":…}</c> objects. Returns <c>null</c> when the page cannot be read, so the sweep
    /// fails loudly instead of reporting no debt.
    /// </summary>
    public static IReadOnlyList<DebtIssue>? ParseIssuePage(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("issues", out var issues)
                || issues.ValueKind != JsonValueKind.Array)
                return null;

            var list = new List<DebtIssue>();
            foreach (var issue in issues.EnumerateArray())
            {
                if (issue.ValueKind != JsonValueKind.Object) continue;
                var number = issue.TryGetProperty("number", out var n) && n.ValueKind == JsonValueKind.Number
                    && n.TryGetInt32(out var parsed) ? parsed : 0;
                if (number <= 0) continue;
                list.Add(new DebtIssue(
                    number,
                    Text(issue, "title"),
                    Text(issue, "body"),
                    Labels(issue),
                    Text(issue, "html_url") is { Length: > 0 } url ? url : Text(issue, "url")));
            }
            return list;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The issues to triage: one per issue number, not yet handled by triage, highest filed
    /// priority first (unset last), then the oldest (lowest number). At most
    /// <paramref name="maxItems"/> (clamped); the rest are counted as left for the next sweep.
    /// </summary>
    public static DebtSelection Select(IEnumerable<DebtIssue> issues, int maxItems)
    {
        var unique = issues
            .GroupBy(i => i.Number)
            .Select(g => g.OrderByDescending(i => i.Labels.Count).First())
            .ToList();
        var open = unique.Where(i => !TriageLabels.SkipTriage(i.Labels)).ToList();
        var ordered = open
            .OrderBy(i => PriorityRank(i.Labels))
            .ThenBy(i => i.Number)
            .ToList();
        var limit = ClampMaxItems(maxItems);
        var items = ordered.Take(limit).ToList();
        return new DebtSelection(items, unique.Count - open.Count, ordered.Count - items.Count);
    }

    /// <summary>The per-sweep item limit: the default when unset or not positive, at most <see cref="MaxItemsCap"/>.</summary>
    public static int ClampMaxItems(int asked)
        => asked <= 0 ? DefaultMaxItems : Math.Min(asked, MaxItemsCap);

    /// <summary>
    /// The lifecycle key of one item: the repository and the issue number. A later sweep that
    /// reaches the same issue finds the same lifecycle instance and reuses its accepted decision.
    /// </summary>
    public static string ItemIssueId(string repository, int number)
        => $"techdebt:{(repository ?? "").Trim().ToLowerInvariant()}#{number}";

    /// <summary>The prompt's <c>debtItemJson</c>: the issue, its debt kind and its filed priority.</summary>
    public static string ItemJson(DebtIssue issue)
        => JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["number"] = issue.Number,
            ["title"] = issue.Title,
            ["body"] = issue.Body,
            ["labels"] = issue.Labels,
            ["url"] = issue.Url,
            ["debtKind"] = DebtKind(issue.Labels),
            ["filedPriority"] = FiledPriority(issue.Labels) is { } p ? p.ToLabel() : "",
        });

    /// <summary>
    /// The labels to write after triage. An accepted decision writes its kind, priority and
    /// automation labels, and removes a different <c>tamma:</c> priority the issue was filed
    /// with. A decision that was not accepted, or has no readable kind, adds
    /// <c>tamma:needs-human</c>, so a person decides and no later sweep picks it up again.
    /// </summary>
    public static DebtLabelChange LabelChange(bool accepted, string? decisionJson, IEnumerable<string> currentLabels)
    {
        if (!accepted) return new DebtLabelChange(new[] { TriageLabels.NeedsHuman }, Array.Empty<string>());

        var (kind, priority, automation) = ReadDecision(decisionJson);
        var add = TriageLabels.ForDecision(kind, priority, automation).ToList();
        if (!TriageVocabulary.TryParseKind(kind, out _) && !add.Contains(TriageLabels.NeedsHuman))
            add.Add(TriageLabels.NeedsHuman);

        var remove = new List<string>();
        if (TriageVocabulary.TryParsePriority(priority, out var decided))
        {
            remove.AddRange(currentLabels
                .Where(l => TriageLabels.IsTammaLabel(l)
                            && TriageVocabulary.TryParsePriority(l, out var filed)
                            && filed != decided)
                .Select(l => l.Trim()));
        }
        return new DebtLabelChange(add, remove);
    }

    /// <summary>The short issue comment written with the labels.</summary>
    public static string Message(bool accepted, IEnumerable<string> added)
        => accepted
            ? $"Tamma's tech-debt sweep triaged this issue: {string.Join(", ", added)}."
            : "Tamma's tech-debt sweep could not agree on how to handle this issue. A person should decide.";

    private static string DebtKind(IReadOnlyList<string> labels)
        => labels.Any(l => string.Equals(l.Trim(), TechDebtLabel, StringComparison.OrdinalIgnoreCase))
            ? TechDebtLabel
            : KnownIssueLabel;

    private static TriagePriority? FiledPriority(IEnumerable<string> labels)
    {
        TriagePriority? best = null;
        foreach (var label in labels.Where(TriageLabels.IsTammaLabel))
            if (TriageVocabulary.TryParsePriority(label, out var p) && (best is null || p < best))
                best = p;
        return best;
    }

    private static int PriorityRank(IEnumerable<string> labels)
        => FiledPriority(labels) is { } p ? (int)p : UnsetPriorityRank;

    private static (string? Kind, string? Priority, string? Automation) ReadDecision(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, null, null);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null, null);
            return (Text(doc.RootElement, "kind"), Text(doc.RootElement, "priority"), Text(doc.RootElement, "automation"));
        }
        catch (JsonException)
        {
            return (null, null, null);
        }
    }

    private static string Text(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static IReadOnlyList<string> Labels(JsonElement issue)
    {
        if (!issue.TryGetProperty("labels", out var labels) || labels.ValueKind != JsonValueKind.Array)
            return Array.Empty<string>();
        var list = new List<string>();
        foreach (var label in labels.EnumerateArray())
        {
            var name = label.ValueKind switch
            {
                JsonValueKind.String => label.GetString(),
                JsonValueKind.Object => Text(label, "name"),
                _ => null,
            };
            if (!string.IsNullOrWhiteSpace(name)) list.Add(name!);
        }
        return list;
    }

    /// <summary>
    /// <c>TECH_DEBT.SWEEP.*</c> events. Tags carry the repository and tenant; item events also
    /// carry the issue number. The deferral events from <c>file_issue</c>
    /// (<c>TECH_DEBT.DEFER.*</c>) are separate.
    /// </summary>
    public static class Events
    {
        public const string Started = "TECH_DEBT.SWEEP.STARTED";
        public const string Item = "TECH_DEBT.SWEEP.ITEM";
        public const string ItemFailed = "TECH_DEBT.SWEEP.ITEM_FAILED";
        public const string Completed = "TECH_DEBT.SWEEP.COMPLETED";
        public const string SweepFailed = "TECH_DEBT.SWEEP.FAILED";

        public static bool IsFailureEvent(string type) => type is ItemFailed or SweepFailed;
    }
}
