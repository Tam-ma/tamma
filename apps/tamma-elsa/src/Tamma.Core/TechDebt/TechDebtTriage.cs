using System.Text.Json;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.TechDebt;

/// <summary>One open tracker issue labelled <c>tech-debt</c> or <c>known-issue</c>.</summary>
public sealed record DebtIssue(int Number, string Title, string Body, IReadOnlyList<string> Labels, string Url);

/// <summary>
/// The issues one sweep triages, how many it skipped because triage already handled them,
/// how many are left for the next sweep because of the per-sweep limit, and how many were
/// reopened because their <c>tamma:triaging</c> mark had no active run behind it.
/// </summary>
public sealed record DebtSelection(IReadOnlyList<DebtIssue> Items, int AlreadyHandled, int LeftForNextRun, int StaleMarks = 0);

/// <summary>The labels to add to and remove from an issue after its triage.</summary>
public sealed record DebtLabelChange(IReadOnlyList<string> Add, IReadOnlyList<string> Remove);

/// <summary>How one item's triage run ended.</summary>
public enum DebtItemOutcome
{
    /// <summary>The decision was accepted: its labels are written.</summary>
    Accepted,
    /// <summary>The decision was rejected, or escalated to a person: a person decides.</summary>
    NotAccepted,
    /// <summary>The run itself failed (no result, drafts never valid, delivery failed): an error.</summary>
    RunFailed,
}

/// <summary>
/// Story 41-11 — the pure rules of the <c>tech-debt-triage</c> sweep. The sweep reads the open
/// issues labelled <c>tech-debt</c> or <c>known-issue</c> (the labels the <c>file_issue</c>
/// directive files deferred review findings under), triages each one that triage has not
/// handled yet, and writes the triage labels back.
///
/// <para>The labels are the record of what is done, the same rule <c>issue-triage</c> uses
/// (<see cref="TriageLabels.SkipTriage"/>): an issue with a <c>tamma:</c> kind and automation
/// label, one being triaged (<c>tamma:triaging</c>), one handed to a person, or one whose run
/// failed is skipped. An issue filed as debt (<see cref="IsDebtIssue"/>) belongs to this sweep
/// only: <c>issue-triage</c> leaves it alone, so the two sweeps never triage one issue.</para>
/// </summary>
public static class TechDebtTriage
{
    public const string TechDebtLabel = "tech-debt";
    public const string KnownIssueLabel = "known-issue";

    /// <summary>The labels the sweep reads issues by, one listing call each.</summary>
    public static readonly IReadOnlyList<string> SourceLabels = new[] { TechDebtLabel, KnownIssueLabel };

    /// <summary>
    /// The most items one sweep starts: a guard against a runaway sweep, not a pace. Nothing
    /// promises a next run (a person may start the sweep once), so by default a sweep starts
    /// every open item up to this guard and reports the rest (<c>leftForNextRun</c>).
    /// </summary>
    public const int MaxItemsCap = 100;

    /// <summary>Items one sweep starts when the trigger does not say: all of them, up to <see cref="MaxItemsCap"/>.</summary>
    public const int DefaultMaxItems = MaxItemsCap;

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
    ///
    /// <para><b>Stale marks.</b> An issue whose only handled label is <c>tamma:triaging</c>, and
    /// whose number is not in <paramref name="activeRunIssues"/> (the issues a triage run is
    /// working on now), was left marked by a run that died: it is triaged again, and its run
    /// removes the mark. When the active runs are not known (<c>null</c>), every mark is
    /// respected, so an issue is never triaged twice.</para>
    /// </summary>
    public static DebtSelection Select(IEnumerable<DebtIssue> issues, int maxItems, IReadOnlySet<int>? activeRunIssues = null)
    {
        var unique = issues
            .GroupBy(i => i.Number)
            .Select(g => g.OrderByDescending(i => i.Labels.Count).First())
            .ToList();
        var stale = 0;
        var open = new List<DebtIssue>();
        foreach (var issue in unique)
        {
            if (!TriageLabels.SkipTriage(issue.Labels))
                open.Add(issue);
            else if (activeRunIssues is not null && IsOnlyMarked(issue.Labels) && !activeRunIssues.Contains(issue.Number))
            {
                open.Add(issue);
                stale++;
            }
        }
        var ordered = open
            .OrderBy(i => PriorityRank(i.Labels))
            .ThenBy(i => i.Number)
            .ToList();
        var limit = ClampMaxItems(maxItems);
        var items = ordered.Take(limit).ToList();
        return new DebtSelection(items, unique.Count - open.Count, ordered.Count - items.Count, stale);
    }

    /// <summary>Handled only because of a <c>tamma:triaging</c> mark (nothing else would skip it).</summary>
    private static bool IsOnlyMarked(IReadOnlyList<string> labels)
        => labels.Any(l => string.Equals(l?.Trim(), TriageLabels.Triaging, StringComparison.OrdinalIgnoreCase))
           && !TriageLabels.SkipTriage(labels.Where(l => !string.Equals(l?.Trim(), TriageLabels.Triaging, StringComparison.OrdinalIgnoreCase)).ToList());

    /// <summary>The sweep's definition id, as schedules name it.</summary>
    public const string SweepDefinitionId = "tech-debt-triage";

    /// <summary>
    /// Whether a schedule row runs the tech-debt sweep for <paramref name="repository"/>: its
    /// definition is <see cref="SweepDefinitionId"/> and its input names the repository (any case).
    /// </summary>
    public static bool ScheduleCovers(string? definitionId, string? inputJson, string repository)
    {
        if (!string.Equals(definitionId, SweepDefinitionId, StringComparison.Ordinal) || string.IsNullOrWhiteSpace(inputJson))
            return false;
        try
        {
            using var doc = JsonDocument.Parse(inputJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && string.Equals(Text(doc.RootElement, "repository").Trim(), (repository ?? "").Trim(), StringComparison.OrdinalIgnoreCase)
                   && !string.IsNullOrWhiteSpace(repository);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The <c>outcome</c> field of item events.</summary>
    public static string OutcomeWire(DebtItemOutcome outcome) => outcome switch
    {
        DebtItemOutcome.Accepted => "accepted",
        DebtItemOutcome.NotAccepted => "not-accepted",
        _ => "run-failed",
    };

    /// <summary>Whether an issue was filed as debt (<c>tech-debt</c> or <c>known-issue</c>, any case).</summary>
    public static bool IsDebtIssue(IEnumerable<string>? labels)
        => labels is not null && labels.Any(l => l is not null && SourceLabels.Any(s => string.Equals(l.Trim(), s, StringComparison.OrdinalIgnoreCase)));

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
    /// How an item's <c>document-lifecycle</c> run ended, from its <c>status</c> and
    /// <c>outcome</c>. Accepted is accepted. A rejection, or an escalation that needs a person
    /// (no answer in time, an undecidable review, too ambiguous, out of revision rounds), is not
    /// accepted. Anything else — no status, drafts that never validated, a failed delivery, a
    /// status this code does not know — is a failed run, never mistaken for a person's decision.
    /// </summary>
    public static DebtItemOutcome Classify(string? status, string? outcome)
    {
        var s = (status ?? "").Trim();
        if (string.Equals(s, "accepted", StringComparison.Ordinal)) return DebtItemOutcome.Accepted;
        if (string.Equals(s, "rejected", StringComparison.Ordinal)) return DebtItemOutcome.NotAccepted;
        if (string.Equals(s, "escalated", StringComparison.Ordinal))
        {
            return (outcome ?? "").Trim() switch
            {
                "decision-expired" or "review-undecidable" or "ambiguity-above-threshold" or "rounds-exhausted"
                    => DebtItemOutcome.NotAccepted,
                _ => DebtItemOutcome.RunFailed,
            };
        }
        return DebtItemOutcome.RunFailed;
    }

    /// <summary>
    /// The labels to write when an item's run ends. Every outcome removes
    /// <c>tamma:triaging</c>. An accepted decision writes its kind, priority and automation
    /// labels, and removes a different <c>tamma:</c> priority the issue was filed with; one with
    /// no readable kind also adds <c>tamma:needs-human</c>. A decision that was not accepted adds
    /// <c>tamma:needs-human</c>. A failed run adds <c>tamma:error</c>, as <c>issue-triage</c> does.
    /// Each of these stops a later sweep from picking the issue up again.
    /// </summary>
    public static DebtLabelChange LabelChange(DebtItemOutcome outcome, string? decisionJson, IEnumerable<string> currentLabels)
    {
        var remove = new List<string> { TriageLabels.Triaging };
        switch (outcome)
        {
            case DebtItemOutcome.NotAccepted:
                return new DebtLabelChange(new[] { TriageLabels.NeedsHuman }, remove);
            case DebtItemOutcome.RunFailed:
                return new DebtLabelChange(new[] { TriageLabels.Error }, remove);
        }

        var (kind, priority, automation) = ReadDecision(decisionJson);
        var add = TriageLabels.ForDecision(kind, priority, automation).ToList();
        if (!TriageVocabulary.TryParseKind(kind, out _) && !add.Contains(TriageLabels.NeedsHuman))
            add.Add(TriageLabels.NeedsHuman);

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
    public static string Message(DebtItemOutcome outcome, IEnumerable<string> added) => outcome switch
    {
        DebtItemOutcome.Accepted => $"Tamma's tech-debt sweep triaged this issue: {string.Join(", ", added)}.",
        DebtItemOutcome.NotAccepted => "Tamma's tech-debt sweep could not agree on how to handle this issue. A person should decide.",
        _ => $"Tamma's tech-debt sweep failed to triage this issue and marked it {TriageLabels.Error}. "
             + $"Remove {TriageLabels.Error} to let the next sweep try again.",
    };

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
        public const string ItemStarted = "TECH_DEBT.SWEEP.ITEM_STARTED";
        public const string Item = "TECH_DEBT.SWEEP.ITEM";
        /// <summary>The item's decision went to a person (not accepted): a decision, not a failure.</summary>
        public const string ItemNeedsHuman = "TECH_DEBT.SWEEP.ITEM_NEEDS_HUMAN";
        public const string ItemFailed = "TECH_DEBT.SWEEP.ITEM_FAILED";
        public const string Completed = "TECH_DEBT.SWEEP.COMPLETED";
        public const string SweepFailed = "TECH_DEBT.SWEEP.FAILED";

        public static bool IsFailureEvent(string type) => type is ItemFailed or SweepFailed;
    }
}
