using System.Text;
using System.Text.Json;

namespace Tamma.Core.Acceptance;

/// <summary>One criterion as the verifier judged it: <c>met</c>, <c>unmet</c> or <c>untested</c>.</summary>
public sealed record CriterionResult(string Id, string Status, string Evidence);

/// <summary>One gap the change still has: which criterion, and what is missing.</summary>
public sealed record AcceptanceGap(string CriterionId, string Missing);

/// <summary>The product owner's answer: <c>accept</c>, <c>gaps</c> or <c>unsure</c>, with the gap list.</summary>
public sealed record ProductOwnerDecision(string Decision, IReadOnlyList<AcceptanceGap> Gaps, string Summary);

/// <summary>What final acceptance decided, after the guard.</summary>
public sealed record AcceptanceOutcome(string Decision, IReadOnlyList<AcceptanceGap> Gaps, string Detail);

/// <summary>
/// The rules of final acceptance (workflow <c>final-acceptance</c>, Desktop stage <c>accept</c>).
/// Pure, so both products share them and tests can pin them.
/// <list type="bullet">
///   <item>The criteria triage wrote are checked, and so is each thing the person asked for
///   in the issue and their answers (<see cref="CheckList"/>, ids <c>ASK-n</c>). A result for
///   any other id is dropped. An entry with no result counts as <c>untested</c>.</item>
///   <item>Accept only when the product owner accepts and the verifier reported 0 unmet and
///   0 untested. Otherwise it is a gap.</item>
///   <item>Gaps go back to implement while the revision budget lasts. Out of budget, or an
///   unsure or unreadable decision, is needs-human.</item>
/// </list>
/// </summary>
public static class FinalAcceptance
{
    public const string Met = "met";
    public const string Unmet = "unmet";
    public const string Untested = "untested";

    public const string Accept = "accept";
    public const string Gaps = "gaps";
    public const string Unsure = "unsure";
    public const string NeedsHuman = "needs_human";

    /// <summary>The cycle's shared revision budget (review and acceptance rework together).</summary>
    public const int MaxRevisions = 2;

    public const string LabelAccepted = "tamma:accepted";
    public const string LabelGaps = "tamma:acceptance-gaps";
    public const string LabelNeedsHuman = "tamma:needs-human";

    /// <summary>What the issue author replies on the tracker to accept an unsure result.</summary>
    public const string AuthorAcceptCommand = "/tamma accept";

    public static IReadOnlyList<string> AllLabels { get; } = new[] { LabelAccepted, LabelGaps, LabelNeedsHuman };

    /// <summary>The tracker label for a decision.</summary>
    public static string LabelFor(string decision) => decision switch
    {
        Accept => LabelAccepted,
        Gaps => LabelGaps,
        _ => LabelNeedsHuman,
    };

    /// <summary>The acceptance labels to remove when <paramref name="decision"/>'s label is added.</summary>
    public static string[] LabelsToRemove(string decision)
        => AllLabels.Where(l => l != LabelFor(decision)).ToArray();

    /// <summary>
    /// The criteria in an accepted <c>acceptance-criteria</c> document, as (id, text) pairs.
    /// Empty when the document is missing, unreadable or has no criteria.
    /// </summary>
    public static IReadOnlyList<(string Id, string Text)> ReadCriteria(string? documentJson)
    {
        var list = new List<(string, string)>();
        if (string.IsNullOrWhiteSpace(documentJson)) return list;
        try
        {
            using var doc = JsonDocument.Parse(documentJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("criteria", out var criteria)
                || criteria.ValueKind != JsonValueKind.Array)
                return list;
            foreach (var c in criteria.EnumerateArray())
            {
                if (c.ValueKind != JsonValueKind.Object) return [];
                var id = Text(c, "id")?.Trim();
                if (string.IsNullOrWhiteSpace(id) || list.Any(item => item.Item1 == id)) return [];
                var statement = Text(c, "statement");
                if (Text(c, "form") == "given-when-then")
                {
                    var given = Text(c, "given");
                    var when = Text(c, "when");
                    var then = Text(c, "then");
                    if (string.IsNullOrWhiteSpace(given) || string.IsNullOrWhiteSpace(when) || string.IsNullOrWhiteSpace(then))
                        return [];
                    statement = $"Given {given}, when {when}, then {then}";
                }
                if (string.IsNullOrWhiteSpace(statement)) return [];
                list.Add((id, statement.Trim()));
            }
        }
        catch (JsonException)
        {
            list.Clear();
        }
        return list;
    }

    /// <summary>
    /// Everything final acceptance checks: the criteria triage wrote, then each thing the
    /// person asked for in the issue and in their answers (<see cref="AskedItems"/>), so a goal
    /// the criteria left out is still checked and its gap blocks acceptance. Empty when there
    /// are no criteria: the run then goes to a person, as before.
    /// </summary>
    public static IReadOnlyList<(string Id, string Text)> CheckList(string? criteriaDocumentJson, string? workItemJson, string? answersText)
        => CheckList(criteriaDocumentJson, workItemJson, answersText, a => a.Line);

    /// <summary>
    /// The same check list with each asked item's own words, without the line that frames it
    /// for the verifier, so a quoted string in what the person wrote is read as they wrote it
    /// (<see cref="ExactStrings"/>).
    /// </summary>
    public static IReadOnlyList<(string Id, string Text)> CheckListAsWritten(string? criteriaDocumentJson, string? workItemJson, string? answersText)
        => CheckList(criteriaDocumentJson, workItemJson, answersText, a => a.Quote);

    private static IReadOnlyList<(string Id, string Text)> CheckList(
        string? criteriaDocumentJson, string? workItemJson, string? answersText, Func<AskedItem, string> text)
    {
        var criteria = ReadCriteria(criteriaDocumentJson);
        if (criteria.Count == 0) return criteria;
        var ids = new HashSet<string>(criteria.Select(c => c.Id), StringComparer.Ordinal);
        var asked = AskedItems.Build(AskedItems.FromIssue(workItemJson, answersText))
            .Where(a => !ids.Contains(a.Id))
            .Select(a => (a.Id, text(a)));
        return criteria.Concat(asked).ToList();
    }

    /// <summary>How many of the check list's entries are asked items (ids <c>ASK-n</c>).</summary>
    public static int CountAsked(IReadOnlyList<(string Id, string Text)> checkList)
        => checkList.Count(c => c.Id.StartsWith("ASK-", StringComparison.Ordinal));

    /// <summary>The criteria as a numbered list for the prompts.</summary>
    public static string FormatCriteria(IReadOnlyList<(string Id, string Text)> criteria)
        => string.Join("\n", criteria.Select(c => $"- {c.Id}: {c.Text}"));

    /// <summary>
    /// Reads the verifier's results from a read-only review run's comments
    /// (<c>[{file, line, comment, severity}]</c>: <c>file</c> carries the criterion id,
    /// <c>severity</c> the status, <c>comment</c> the evidence). Every criterion gets exactly
    /// one result; one the verifier did not report is <c>untested</c>. Results for other ids
    /// are dropped (the verifier may not add criteria).
    /// </summary>
    public static IReadOnlyList<CriterionResult> ReadVerification(
        IReadOnlyList<(string Id, string Text)> criteria, string? commentsJson)
    {
        var reported = new Dictionary<string, CriterionResult>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(commentsJson))
        {
            try
            {
                using var doc = JsonDocument.Parse(commentsJson);
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    foreach (var c in doc.RootElement.EnumerateArray())
                    {
                        if (c.ValueKind != JsonValueKind.Object) continue;
                        var id = (Text(c, "File") ?? Text(c, "file"))?.Trim();
                        if (string.IsNullOrWhiteSpace(id)) continue;
                        var status = (Text(c, "Severity") ?? Text(c, "severity") ?? "").Trim().ToLowerInvariant();
                        if (status is not (Met or Unmet or Untested)) status = Untested;
                        var evidence = (Text(c, "Comment") ?? Text(c, "comment") ?? "").Trim();
                        if (status == Met && evidence.Length == 0) status = Untested;
                        if (!reported.TryAdd(id, new CriterionResult(id, status, evidence)))
                            reported[id] = new CriterionResult(id, Untested, "The verifier reported this criterion more than once.");
                    }
                }
            }
            catch (JsonException)
            {
                reported.Clear();
            }
        }

        return criteria
            .Select(c => reported.TryGetValue(c.Id, out var r)
                ? r with { Id = c.Id }
                : new CriterionResult(c.Id, Untested, "The verifier did not report on this criterion."))
            .ToList();
    }

    public static int Count(IReadOnlyList<CriterionResult> results, string status)
        => results.Count(r => r.Status == status);

    /// <summary>
    /// Reads the product owner's JSON answer (<c>{decision, gaps:[{criterionId, missing}], summary}</c>),
    /// the last JSON object in the text, fenced or not. Null when there is none or the decision is unknown.
    /// </summary>
    public static ProductOwnerDecision? ReadDecision(string? llmResponse)
    {
        if (string.IsNullOrWhiteSpace(llmResponse)) return null;
        if (llmResponse.Length > 20_000) return null;
        var text = llmResponse.TrimEnd();
        // The answer is the last thing in the reply, or the last complete fenced block
        // (```json … ```), whatever prose follows that block (port of tamma-desktop #505).
        // A stray closing fence opens nothing, so text after it is never skipped.
        if (!text.EndsWith('}')) text = LastFencedBlock(text)?.TrimEnd() ?? "";
        if (!text.EndsWith('}')) return null;

        for (var start = text.IndexOf('{'); start >= 0; start = text.IndexOf('{', start + 1))
        {
            try
            {
                using var doc = JsonDocument.Parse(text[start..]);
                return ParseDecision(doc.RootElement);
            }
            catch (JsonException)
            {
                // A brace in leading prose is not the start of the final object.
            }
        }
        return null;
    }

    /// <summary>
    /// The content of the last complete fenced block: a line starting with ``` opens it and the
    /// next such line closes it. Null when the text has none.
    /// </summary>
    private static string? LastFencedBlock(string text)
    {
        var lines = text.Split('\n');
        string? last = null;
        var open = -1;
        for (var i = 0; i < lines.Length; i++)
        {
            if (!lines[i].TrimStart().StartsWith("```", StringComparison.Ordinal)) continue;
            if (open < 0)
            {
                open = i;
                continue;
            }
            last = string.Join('\n', lines[(open + 1)..i]);
            open = -1;
        }
        return last;
    }

    private static ProductOwnerDecision? ParseDecision(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        var decision = (Text(root, "decision") ?? "").Trim().ToLowerInvariant();
        if (decision is not (Accept or Gaps or Unsure)) return null;
        var gaps = new List<AcceptanceGap>();
        if (root.TryGetProperty("gaps", out var g) && g.ValueKind == JsonValueKind.Array)
        {
            foreach (var gap in g.EnumerateArray())
            {
                if (gap.ValueKind != JsonValueKind.Object) continue;
                var id = Text(gap, "criterionId")?.Trim();
                var missing = Text(gap, "missing")?.Trim();
                if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(missing))
                    gaps.Add(new AcceptanceGap(id, missing));
            }
        }
        return new ProductOwnerDecision(decision, gaps, (Text(root, "summary") ?? "").Trim());
    }

    /// <summary>
    /// The guard. Accept only with the product owner's accept AND 0 unmet AND 0 untested.
    /// Gaps keep only the triage criteria; the verifier's unmet/untested criteria are always
    /// gaps. Gaps with no budget left, unsure, or no readable decision → needs-human. Gaps naming
    /// exactly the criteria in <paramref name="previousOpen"/> (the last repair round's) →
    /// needs-human too: another round would get the same gaps (port of Desktop #505).
    /// </summary>
    public static AcceptanceOutcome Decide(
        IReadOnlyList<CriterionResult> results, ProductOwnerDecision? po, bool canRevise,
        IReadOnlyList<(string Id, string Text)>? checkList = null,
        IReadOnlyCollection<string>? previousOpen = null)
    {
        if (po is null)
            return new AcceptanceOutcome(NeedsHuman, Array.Empty<AcceptanceGap>(),
                "The product owner's decision could not be read.");
        if (po.Decision == Unsure)
            return new AcceptanceOutcome(NeedsHuman, Array.Empty<AcceptanceGap>(),
                Prefix("The product owner is unsure.", po.Summary));

        var ids = new HashSet<string>(results.Select(r => r.Id), StringComparer.Ordinal);
        var gaps = new List<AcceptanceGap>();
        foreach (var r in results.Where(r => r.Status != Met))
        {
            var said = po.Gaps.FirstOrDefault(g => string.Equals(g.CriterionId, r.Id, StringComparison.Ordinal));
            var missing = said?.Missing
                ?? (r.Status == Unmet ? $"Not met. {r.Evidence}".Trim() : $"No test or evidence shows this works. {r.Evidence}".Trim());
            // An asked item's gap carries the person's words, so the fix run knows what to build.
            var asked = checkList?.FirstOrDefault(c => c.Id == r.Id && c.Id.StartsWith("ASK-", StringComparison.Ordinal));
            if (asked is { } a && !string.IsNullOrEmpty(a.Text) && !missing.Contains(a.Text, StringComparison.Ordinal))
                missing = $"{missing} Asked: {a.Text}";
            gaps.Add(new AcceptanceGap(r.Id, missing));
        }
        foreach (var g in po.Gaps)
        {
            if (!ids.Contains(g.CriterionId)) continue; // never a criterion triage did not write
            if (gaps.Any(x => string.Equals(x.CriterionId, g.CriterionId, StringComparison.Ordinal))) continue;
            gaps.Add(g with { CriterionId = results.First(r => string.Equals(r.Id, g.CriterionId, StringComparison.Ordinal)).Id });
        }

        if (po.Decision == Accept && gaps.Count == 0 && AllMet(results))
            return new AcceptanceOutcome(Accept, gaps, Prefix("Every acceptance criterion is met.", po.Summary));

        if (gaps.Count == 0)
            // The product owner named gaps, but none for a real criterion: not a usable decision.
            return new AcceptanceOutcome(NeedsHuman, gaps,
                Prefix("The product owner reported gaps that match no acceptance criterion.", po.Summary));

        // Port of Desktop #505: a repair round that leaves the same work open is held. Another
        // round would get the same gaps, so a person decides instead of the budget running out.
        if (canRevise && IsSameOpenWork(gaps, previousOpen))
            return new AcceptanceOutcome(NeedsHuman, gaps,
                $"{gaps.Count} acceptance criteria are not done: {string.Join(", ", gaps.Select(g => g.CriterionId))} "
                + $"({SameWorkStillOpen}).");

        return canRevise
            ? new AcceptanceOutcome(Gaps, gaps, $"{gaps.Count} acceptance criteria are not done yet. Sending the change back to implement.")
            : new AcceptanceOutcome(NeedsHuman, gaps, $"{gaps.Count} acceptance criteria are not done and the revision budget is spent.");
    }

    /// <summary>The reason a repair round is not started again (port of Desktop #505).</summary>
    public const string SameWorkStillOpen = "the same work is still open after the last repair round";

    /// <summary>True when the open criteria and asked items are exactly the ones the last round was sent to fix.</summary>
    public static bool IsSameOpenWork(IReadOnlyList<AcceptanceGap> gaps, IReadOnlyCollection<string>? previousOpen)
        => previousOpen is { Count: > 0 } && gaps.Count > 0
           && new HashSet<string>(gaps.Select(g => g.CriterionId), StringComparer.Ordinal).SetEquals(previousOpen);

    /// <summary>The criterion ids in a <see cref="SerializeGaps"/> list; empty when unreadable.</summary>
    public static IReadOnlyCollection<string> ReadGapIds(string? gapsJson)
    {
        var ids = new HashSet<string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(gapsJson)) return ids;
        try
        {
            using var doc = JsonDocument.Parse(gapsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return ids;
            foreach (var g in doc.RootElement.EnumerateArray())
                if (g.ValueKind == JsonValueKind.Object && Text(g, "criterionId")?.Trim() is { Length: > 0 } id)
                    ids.Add(id);
        }
        catch (JsonException)
        {
        }
        return ids;
    }

    public static bool AllMet(IReadOnlyList<CriterionResult> results)
        => results.Count > 0 && results.All(r => r.Status == Met);

    /// <summary>Whether the full issue reply is the acceptance command.</summary>
    public static bool IsAuthorAccept(string? reply)
        => string.Equals(reply?.Trim(), AuthorAcceptCommand, StringComparison.OrdinalIgnoreCase);

    /// <summary>The tracker comment: the decision, then one row per criterion.</summary>
    public static string BuildComment(
        AcceptanceOutcome outcome, IReadOnlyList<CriterionResult> results, bool unsure)
    {
        var sb = new StringBuilder();
        sb.Append("## Tamma final acceptance: ").Append(outcome.Decision switch
        {
            Accept => "accepted",
            Gaps => "gaps found",
            _ => "needs a person",
        }).Append("\n\n");
        sb.Append(outcome.Detail).Append("\n\n");
        if (results.Count > 0)
        {
            sb.Append("| Criterion | Result | Evidence |\n|---|---|---|\n");
            foreach (var r in results)
                sb.Append("| ").Append(Cell(r.Id)).Append(" | ").Append(r.Status).Append(" | ").Append(Cell(r.Evidence)).Append(" |\n");
            sb.Append('\n');
        }
        if (outcome.Gaps.Count > 0)
        {
            sb.Append("### Gaps\n\n");
            foreach (var g in outcome.Gaps) sb.Append("- **").Append(g.CriterionId).Append("**: ").Append(g.Missing).Append('\n');
            sb.Append('\n');
        }
        if (unsure)
            sb.Append("If you opened this issue and the change does what you asked, reply `")
              .Append(AuthorAcceptCommand).Append("` to accept it.\n");
        return sb.ToString();
    }

    /// <summary>The gap list as JSON (for the rework run and the workflow output).</summary>
    public static string SerializeGaps(IReadOnlyList<AcceptanceGap> gaps)
        => JsonSerializer.Serialize(gaps.Select(g => new { criterionId = g.CriterionId, missing = g.Missing }));

    /// <summary>The per-criterion results as JSON (the product owner's input).</summary>
    public static string SerializeResults(IReadOnlyList<CriterionResult> results)
        => JsonSerializer.Serialize(results.Select(r => new { id = r.Id, status = r.Status, evidence = r.Evidence }));

    private static string Prefix(string head, string? tail)
        => string.IsNullOrWhiteSpace(tail) ? head : $"{head} {tail}";

    private static string Cell(string s)
    {
        var flat = s.Replace("\r", " ").Replace("\n", " ").Replace("|", "\\|");
        return flat.Length <= 300 ? flat : flat[..300] + "…";
    }

    private static string? Text(JsonElement e, string name)
        => e.TryGetProperty(name, out var v)
            ? v.ValueKind switch
            {
                JsonValueKind.String => v.GetString(),
                JsonValueKind.Number => v.GetRawText(),
                _ => null,
            }
            : null;
}
