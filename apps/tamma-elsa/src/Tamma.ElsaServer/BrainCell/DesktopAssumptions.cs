using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Workflows;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Security;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// One thing Tamma chose because nobody stated a preference. It is never an answer of the person.
/// What the cell sends always has <c>description</c> and <c>keeps_existing</c>; the rest is there when it is known.
/// </summary>
public sealed record Assumption
{
    /// <summary>One plain sentence saying what was chosen. Desktop 0.1.70 drops an assumption without it.</summary>
    [JsonPropertyName("description")] public required string Description { get; init; }

    [JsonPropertyName("about")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? About { get; init; }

    /// <summary>The question it stands in for, when one was asked.</summary>
    [JsonPropertyName("ask_id")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AskId { get; init; }

    [JsonPropertyName("chose")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Chose { get; init; }

    /// <summary>False when the choice changes behaviour the project already has, or when nobody said that it does not.</summary>
    [JsonPropertyName("keeps_existing")] public bool KeepsExisting { get; init; }

    /// <summary>What it changes.</summary>
    [JsonPropertyName("changes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Changes { get; init; }

    [JsonPropertyName("why")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Why { get; init; }
}

/// <summary>
/// Reads a list of assumptions without ever refusing the message it is in: unknown keys are ignored, a missing
/// or wrong field is left out, a plain string is a description, and anything that is not a list counts as none.
/// </summary>
public sealed class AssumptionListConverter : JsonConverter<List<Assumption>?>
{
    public override List<Assumption>? Read(ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        using var doc = JsonDocument.ParseValue(ref reader);
        return DesktopAssumptions.ReadList(doc.RootElement);
    }

    public override void Write(Utf8JsonWriter writer, List<Assumption>? value, JsonSerializerOptions options)
        => JsonSerializer.Serialize(writer, value, options);
}

/// <summary>
/// The assumptions a Desktop run carries, from requirements to review and acceptance: how they are read,
/// merged, handed on and shown in a brief, and the rules every brief states about them. The text is work
/// content: it goes into the run's state and briefs, never into a log or an event.
/// </summary>
public static partial class DesktopAssumptions
{
    public const int MaxCount = 16;
    public const int MaxAboutChars = 120;
    public const int MaxTextChars = 300;

    /// <summary>The longest a brief's assumptions section may get before its texts are shortened.</summary>
    private const int MaxSectionChars = 11_000;
    private const int ShortTextChars = 120;
    private const int ShortestTextChars = 50;
    private const int TinyTextChars = 20;

    /// <summary>The longest brief the engine writes. The gateway takes 32,000 characters.</summary>
    public const int MaxBriefChars = 31_500;
    private const int MaxNamedChars = 700;

    /// <summary>The most of one text that is read at all.</summary>
    private const int MaxReadChars = 4_000;

    private static readonly ErrorRedactor Redactor = new();

    /// <summary>Workflow property: the list the open question carries (an approval of requirements or a plan, final acceptance). Absent on every other wait.</summary>
    public const string WaitProperty = "Tamma:BrainCell:WaitAssumptions";

    // ── The words of the briefs ─────────────────────────────────────────

    /// <summary>Where an acceptance criterion comes from: the key and its values.</summary>
    public const string CriterionSourceKey = "source";
    public const string SourceRequest = "request";
    public const string SourceAnswer = "answer";
    public const string SourceExisting = "existing";
    public const string SourceAssumption = "assumption";

    /// <summary>For a step that may have to choose something.</summary>
    public const string RecordRule =
        " When nobody stated a preference (an answer such as \"no preference\" or \"use your judgment\", or a skipped question), "
        + "existing behaviour the request does not ask to change stays as it is. Report what Tamma chose in `assumptions`, a list at "
        + "the top level of the result, never as an answer of the person: [{\"description\" (one plain sentence saying what was chosen), "
        + "\"about\", \"chose\", \"keeps_existing\": true | false, \"why\"}], at most 16, with \"ask_id\" (the question's id) and \"changes\" (the existing behaviour it changes) where they apply.";

    /// <summary>For the step that owns the list: what it reports replaces what was there.</summary>
    public const string FullListRule = " Report the full list, without the ones an answer or a requested change has settled; an empty list when none is left.";

    /// <summary>For a step that may ask the person something.</summary>
    public const string AskRule = " Do not ask what the request or the repository already answers, and do not repeat a question that was answered.";

    /// <summary>For a step that writes acceptance criteria.</summary>
    public const string CriteriaRule =
        " Give each acceptance criterion a `" + CriterionSourceKey + "`: `" + SourceRequest + "`, `" + SourceAnswer + "`, `" + SourceExisting
        + "` (behaviour the project already has) or `" + SourceAssumption + "`.";

    /// <summary>For a step that judges the work.</summary>
    public const string CheckRule =
        " Compare the result with the original request and the existing behaviour, as well as with the acceptance criteria. An assumption is "
        + "Tamma's own choice, not something the person said: a criterion that rests on one (`" + CriterionSourceKey + "`: `" + SourceAssumption
        + "`) and conflicts with the request or with existing behaviour is a finding.";

    /// <summary>For the steps of a flow whose request never leaves the computer.</summary>
    public const string RequestOnComputer = " The original request is on this computer: read it, not only what was written from it.";

    // ── Reading ─────────────────────────────────────────────────────────

    [GeneratedRegex("^[A-Za-z0-9_-]{1,64}$")]
    private static partial Regex AskIdPattern();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Space();

    /// <summary>
    /// The list in <paramref name="json"/>, one line per text, cut to size, one entry per question or subject.
    /// Null when it is not a list, or has entries and none can be read. An entry with no text at all is left out,
    /// and secrets and personal data are redacted before anything is kept. One that does not say it keeps
    /// existing behaviour counts as one that may change it.
    /// </summary>
    internal static List<Assumption>? ReadList(JsonElement json)
    {
        if (json.ValueKind != JsonValueKind.Array) return null;
        var list = new List<Assumption>();
        foreach (var e in json.EnumerateArray())
        {
            string? Field(string name, int max)
                => e.ValueKind == JsonValueKind.Object && e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    ? Clean(v.GetString(), max) : null;
            var (about, chose, askId) = (Field("about", MaxAboutChars), Field("chose", MaxTextChars), Field("ask_id", MaxTextChars));
            var description = (e.ValueKind == JsonValueKind.String ? Clean(e.GetString(), MaxTextChars) : Field("description", MaxTextChars))
                ?? Text(string.Join(": ", new[] { about, chose }.Where(t => t is not null)), MaxTextChars);
            if (description is null) continue;
            list.Add(new Assumption
            {
                Description = description,
                About = about,
                AskId = askId is not null && AskIdPattern().IsMatch(askId) ? askId : null,
                Chose = chose,
                KeepsExisting = e.ValueKind == JsonValueKind.Object && e.TryGetProperty("keeps_existing", out var keeps) && keeps.ValueKind == JsonValueKind.True,
                Changes = Field("changes", MaxTextChars),
                Why = Field("why", MaxTextChars),
            });
        }
        return list.Count == 0 && json.GetArrayLength() > 0 ? null : Merge(null, list);
    }

    /// <summary>One line of a client's text, redacted before it is cut, so no half of a secret is left.</summary>
    private static string? Clean(string? text, int max)
        => Text(text, MaxReadChars) is { } line ? Text(Redactor.Redact(line), max) : null;

    /// <summary><paramref name="reported"/> added to <paramref name="known"/>; the same question or subject is updated in place.</summary>
    public static List<Assumption> Merge(IReadOnlyList<Assumption>? known, IReadOnlyList<Assumption>? reported)
    {
        var all = known?.ToList() ?? new List<Assumption>();
        foreach (var a in reported ?? Array.Empty<Assumption>())
        {
            var at = all.FindIndex(x => Same(x, a));
            if (at >= 0) all[at] = a;
            else all.Add(a);
        }
        if (all.Count <= MaxCount) return all;
        // Over the limit, the ones that may change existing behaviour are kept first, and one entry stands for the rest.
        var before = all.FirstOrDefault(a => a.About == NotListedAbout);
        var ordered = all.Where(a => a.About != NotListedAbout).OrderBy(a => a.KeepsExisting).ToList();
        var left = ordered.Skip(MaxCount - 1).ToList();
        return ordered.Take(MaxCount - 1).Append(new Assumption
        {
            Description = "Tamma assumed more than this list holds; the rest is not listed.",
            About = NotListedAbout,
            KeepsExisting = before?.KeepsExisting != false && left.All(a => a.KeepsExisting),
        }).ToList();
    }

    private const string NotListedAbout = "assumptions that are not listed";

    private static bool Same(Assumption a, Assumption b)
        => a.AskId is not null && b.AskId is not null
            ? a.AskId == b.AskId
            : DesktopRequirementsPolicy.QuestionKey(Subject(a)) == DesktopRequirementsPolicy.QuestionKey(Subject(b));

    private static string Subject(Assumption a) => a.About ?? a.Description;

    internal static string? Text(string? text, int max)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var line = Space().Replace(text, " ").Trim();
        return WireText.Length(line) <= max ? line : WireText.Cut(line, max - 1) + "…";
    }

    /// <summary>The list a receipt reports; null when it reports none.</summary>
    public static List<Assumption>? Of(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("assumptions", out var list)
                ? ReadList(list)
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static List<Assumption>? ReadList(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return ReadList(doc.RootElement);
        }
        catch (JsonException) { return null; }
    }

    // ── Handing on ──────────────────────────────────────────────────────

    /// <summary>The issue with <paramref name="list"/> in place of its own (left out when empty).</summary>
    public static IssueContext On(IssueContext issue, IReadOnlyList<Assumption>? list, string? originalRequest = null, List<string>? personSaid = null, bool commitSentBack = false) => new()
    {
        Title = DesktopRequest.TitleOf(issue),
        Summary = issue.Summary ?? string.Empty,
        Labels = issue.Labels,
        Language = issue.Language,
        Assumptions = list is { Count: > 0 } ? list.ToList() : null,
        OriginalRequest = originalRequest,
        PersonSaid = personSaid,
        CommitSentBack = commitSentBack,
    };

    /// <summary>
    /// The run's issue with what a step (<paramref name="receiptJson"/>) and its finished children
    /// (<paramref name="childResultsJson"/>) assumed added to it. Unchanged when they assumed nothing.
    /// </summary>
    public static string Add(string issueJson, string? receiptJson, string? childResultsJson = null)
    {
        var added = (Of(receiptJson) ?? new()).Concat(OfChildren(childResultsJson)).ToList();
        if (added.Count == 0) return issueJson;
        var issue = DesktopCyclePolicy.ParseIssue(issueJson);
        return BrainCellWire.Serialize(On(issue, Merge(issue.Assumptions, added), issue.OriginalRequest, issue.PersonSaid, issue.CommitSentBack));
    }

    private static IEnumerable<Assumption> OfChildren(string? childResultsJson)
    {
        if (string.IsNullOrWhiteSpace(childResultsJson)) return Array.Empty<Assumption>();
        try
        {
            return (JsonSerializer.Deserialize<List<DesktopChildResult>>(childResultsJson, DesktopStepMailbox.Json) ?? new())
                .SelectMany(r => ReadList(r.AssumptionsJson) ?? new());
        }
        catch (JsonException) { return Array.Empty<Assumption>(); }
    }

    /// <summary>
    /// Puts the list on the open question, or takes it off (null). It reaches the bridge as a property, so a
    /// flow version that knows nothing of it needs no change.
    /// </summary>
    public static void SetOnWait(ActivityExecutionContext context, IReadOnlyList<Assumption>? list)
    {
        if (Json(list) is { } json) context.WorkflowExecutionContext.Properties[WaitProperty] = json;
        else context.WorkflowExecutionContext.Properties.Remove(WaitProperty);
    }

    /// <summary>The issue a run was started with; null when it has none.</summary>
    public static IssueContext? OfIssue(ActivityExecutionContext context)
        => context.TryGetWorkflowInput<string>(DesktopStepMailbox.InputIssueJson, out var json) && !string.IsNullOrWhiteSpace(json)
            ? DesktopCyclePolicy.ParseIssue(json)
            : null;

    /// <summary>The list as JSON for a directive; null when it is empty.</summary>
    public static string? Json(IReadOnlyList<Assumption>? list) => list is { Count: > 0 } ? BrainCellWire.Serialize(list) : null;

    /// <summary>The list of a directive or a property; null when there is none.</summary>
    public static List<Assumption>? Read(string? json) => ReadList(json) is { Count: > 0 } list ? list : null;

    // ── Showing ─────────────────────────────────────────────────────────

    /// <summary>
    /// What a question of <paramref name="questionChars"/> characters adds: the assumptions that change existing
    /// behaviour, by subject. Empty when none does.
    /// </summary>
    public static string ChangesNote(IReadOnlyList<Assumption>? list, int questionChars = 0)
    {
        var changes = (list ?? Array.Empty<Assumption>()).Where(a => !a.KeepsExisting).Select(Subject).ToList();
        if (changes.Count == 0) return string.Empty;
        // The wait's own list has every one.
        const string opening = " Tamma assumed these, and they change existing behaviour or may do so: ";
        var room = Math.Min(MaxNamedChars, WireText.MaxQuestionChars - questionChars - opening.Length - "; and 16 more.".Length);
        var named = new List<string>();
        foreach (var change in changes.Select(c => Text(c, MaxAboutChars)!))
        {
            if (named.Sum(n => n.Length + 2) + change.Length > room) break;
            named.Add(change);
        }
        var more = changes.Count - named.Count;
        if (named.Count == 0)
            return $" Tamma assumed {more.ToString(CultureInfo.InvariantCulture)} thing(s) that change existing behaviour or may do so.";
        return opening + string.Join("; ", named)
            + (more > 0 ? $"; and {more.ToString(CultureInfo.InvariantCulture)} more" : string.Empty) + ".";
    }

    /// <summary>The brief's section on the assumptions; empty when there are none.</summary>
    /// <param name="room">What the rest of the brief leaves. What a person wrote is never shortened, so these texts are.</param>
    public static string Section(IReadOnlyList<Assumption>? list, int room = int.MaxValue)
    {
        if (list is not { Count: > 0 }) return string.Empty;
        if (Render(list, MaxTextChars) is var whole && WireText.Length(whole) <= Math.Min(MaxSectionChars, room)) return whole;
        foreach (var max in new[] { ShortTextChars, ShortestTextChars })
            if (Render(list, max) is var section && WireText.Length(section) <= room) return section;
        return Render(list, TinyTextChars);
    }

    private static string Render(IReadOnlyList<Assumption> list, int max)
    {
        var sb = new StringBuilder("\n## Assumptions\n\nTamma chose these. The person did not say them.\n\n");
        foreach (var a in list)
        {
            sb.Append("- ").Append(Text(a.Description, max));
            if (a.AskId is { } id) sb.Append(" (question ").Append(id).Append(')');
            if (a.About is { } about) sb.Append(" About: ").Append(about).Append('.');
            if (a.Chose is { } chose) sb.Append(" Chose: ").Append(Text(chose, max)).Append('.');
            sb.Append(a.KeepsExisting ? " Keeps existing behaviour." : " MAY CHANGE existing behaviour" + (a.Changes is { } changes ? ": " + Text(changes, max) + "." : "."));
            if (a.Why is { } why) sb.Append(" Why: ").Append(Text(why, max));
            sb.Append('\n');
        }
        return sb.ToString();
    }
}

/// <summary>One thing somebody told the run at a wait: what it was and who said it.</summary>
/// <param name="What">For example <c>answers to r1q1, r1q2</c> or <c>requested change 1</c>.</param>
/// <param name="By"><see cref="DesktopLoopSettle.ByPerson"/>, <see cref="DesktopLoopSettle.ByOrchestrator"/> or <see cref="DesktopLoopSettle.ByUnknown"/>.</param>
/// <param name="Text">What they said, only in the flows whose request reaches the cell. Where the request stays on the computer, so does this.</param>
public sealed record SaidAtWait(string What, string By, string? Text = null);

/// <summary>Who gave an answer or asked for a change, kept so that no later step takes the Orchestrator for the person.</summary>
public static class DesktopAuthors
{
    private const int MaxKept = 32;
    private const int MaxTextChars = 300;

    /// <summary>What a run keeps of the person's texts together. No brief could show more.</summary>
    private const int MaxPersonsTextsChars = 24_000;

    private const string GoesOn = " [cut here: the person wrote more]";

    /// <summary>The longest answer the next step gets: what a person writes is kept whole, up to what the client and the gateway take.</summary>
    public static int MaxAnswerChars(string by) => by == DesktopLoopSettle.ByPerson ? 4_000 : 2_000;

    /// <summary>The author of the response that resumed the run: the person only when the client said <c>user</c>.</summary>
    public static string Of(ActivityExecutionContext context)
        => From(context.WorkflowInput.TryGetValue(DesktopStepMailbox.InputHumanAnsweredBy, out var by) ? DesktopStepMailbox.ExtractString(by) : null);

    /// <summary>The author a wire <c>answered_by</c> names. Anything but <c>auto</c> and <c>user</c>, or nothing, is unknown.</summary>
    public static string From(string? answeredBy) => answeredBy switch
    {
        "auto" => DesktopLoopSettle.ByOrchestrator,
        "user" => DesktopLoopSettle.ByPerson,
        _ => DesktopLoopSettle.ByUnknown,
    };

    /// <summary>The author in a brief or a message, after "the".</summary>
    public static string Name(string? by) => by switch
    {
        DesktopLoopSettle.ByOrchestrator => "Orchestrator",
        DesktopLoopSettle.ByPerson => "person",
        _ => "unknown author",
    };

    public static IReadOnlyList<SaidAtWait> Add(IReadOnlyList<SaidAtWait> said, string what, string by)
        => Newest(said.Append(new SaidAtWait(what, by)));

    /// <summary>The newest entries. Where words of the person had to go, the first entry says so.</summary>
    private static List<SaidAtWait> Newest(IEnumerable<SaidAtWait> said)
    {
        var all = said.ToList();
        if (all.Count <= MaxKept) return all;
        var kept = all.TakeLast(MaxKept - 1).ToList();
        var gone = all.Take(all.Count - kept.Count).Any(s => s is { By: DesktopLoopSettle.ByPerson, Text: not null });
        return gone ? kept.Prepend(new SaidAtWait("earlier answers", DesktopLoopSettle.ByPerson, EarlierAreGone)).ToList() : all.TakeLast(MaxKept).ToList();
    }

    private const string EarlierAreGone = "[earlier answers are no longer kept here]";

    /// <summary>The person's texts <paramref name="before"/> this run and in <paramref name="said"/>, oldest first, with their direction whole.</summary>
    internal static List<string> PersonsTexts(IEnumerable<string>? before, IEnumerable<SaidAtWait> said, string? direction, string? directionBy)
    {
        var texts = (before ?? Array.Empty<string>()).Concat(said.Where(w => w is { By: DesktopLoopSettle.ByPerson, Text: not null }).Select(w => w.Text!)).ToList();
        if (directionBy != DesktopLoopSettle.ByPerson || DesktopLoopSettle.IsTammasSentence(direction) || Kept(direction, directionBy) is not { } whole || texts.Contains(whole))
            return texts;
        // A run from before kept the start of it only.
        var start = texts.FindIndex(t => t.EndsWith('…') && whole.StartsWith(t[..^1], StringComparison.Ordinal));
        if (start >= 0) texts[start] = whole;
        else texts.Insert(0, whole);
        return texts;
    }

    /// <summary>As above, with the text of the answer. Nothing is added when there is none.</summary>
    public static IReadOnlyList<SaidAtWait> Add(IReadOnlyList<SaidAtWait> said, string what, string by, string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return said;
        var all = Newest(said.Append(new SaidAtWait(what, by, Kept(text, by))));
        var over = all.Where(s => s.By == DesktopLoopSettle.ByPerson).Sum(s => WireText.Length(s.Text ?? string.Empty)) - MaxPersonsTextsChars;
        for (var i = 0; i < all.Count - 1 && over > 0; i++)
            if (all[i] is { By: DesktopLoopSettle.ByPerson, Text: { } old } && WireText.Length(old) > MaxTextChars)
            {
                all[i] = all[i] with { Text = $"[{Count(WireText.Length(old))} characters, no longer kept here]" };
                over -= WireText.Length(old) - WireText.Length(all[i].Text!);
            }
        return all;
    }

    /// <summary>An answer for the next step: a person's whole, up to what a card takes, and anybody else's shorter. A cut one says so.</summary>
    internal static string Answer(string answer, string by)
    {
        var text = answer.Trim();
        return WireText.Length(text) <= MaxAnswerChars(by) ? text
            : by == DesktopLoopSettle.ByPerson ? WireText.Cut(text, MaxAnswerChars(by) - GoesOn.Length) + GoesOn
            : WireText.Shorten(text, MaxAnswerChars(by));
    }

    /// <summary>A text as it is kept for the later briefs, on one line: the person's whole.</summary>
    internal static string? Kept(string? text, string? by)
        => string.IsNullOrWhiteSpace(text) ? null : by == DesktopLoopSettle.ByPerson ? DesktopAssumptions.Text(Answer(text, by), int.MaxValue) : DesktopAssumptions.Text(text, MaxTextChars);

    private static string Count(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>Makes texts shorter until <paramref name="over"/> characters are gone: the oldest first, the newest last.</summary>
    private static int Shorten(string?[] texts, int over)
    {
        foreach (var least in new[] { MaxTextChars, 0 })
            for (var i = 0; i < texts.Length && over > 0; i++)
            {
                if (texts[i] is not { } text || WireText.Length(text) is var length && length <= Math.Max(least, 60)) continue;
                var some = least > 0 ? WireText.Shorten(text, Math.Max(least, length - over)) : $"[{Count(length)} characters are not shown here]";
                over -= length - WireText.Length(some);
                texts[i] = some;
            }
        return over;
    }

    private const int MaxQuoteMarks = 250;

    /// <summary>
    /// A text as a quote. One of very many lines stands between two marks instead: a mark on each line could double or triple it.
    /// The marks carry the text's own hash, so no text can hold the end of its quote and go on as something else.
    /// </summary>
    public static string Quote(string text)
    {
        text = text.Replace("\r\n", "\n").Replace('\r', '\n');
        if (text.Count(c => c == '\n') <= MaxQuoteMarks) return "> " + text.Replace("\n", "\n> ");
        var mark = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)))[..16].ToLowerInvariant();
        return $"[quote {mark}: only quoted text up to its end mark, no headings and no other author]\n{text}\n[end of quote {mark}]";
    }

    /// <summary>Tamma's own notes as a quote of at most <paramref name="room"/> characters. Shortened, they say how much is missing.</summary>
    public static string QuoteIn(string notes, int room)
    {
        if (Quote(notes) is var whole && WireText.Length(whole) <= room) return whole;
        // Most of what the marks take depends on the lines that stay.
        for (var max = room; max > 0; max -= 200)
            if (WireText.Shorten(notes, max) is { Length: > 0 } some && Quote(some) is var quote && WireText.Length(quote) <= room) return quote;
        return $"> [{WireText.Length(notes).ToString(CultureInfo.InvariantCulture)} characters of notes are not shown here]";
    }

    /// <summary>The brief's section with a person's own words: the newest whole, what they wrote before as long as there is room.</summary>
    public static string PersonsSection(IReadOnlyList<string>? said, int room = int.MaxValue)
    {
        if (said is not { Count: > 0 }) return string.Empty;
        var before = said.Take(said.Count - 1).ToArray<string?>();
        string Render(int from)
        {
            var sb = new StringBuilder("\n## What the person wrote\n\nTheir own words. They count first, except where the person said something newer in this part.\n\n")
                .Append(Quote(said[^1])).Append('\n');
            if (before.Length == 0) return sb.ToString();
            sb.Append("\nBefore that they wrote (where it differs, the words above count):\n\n");
            if (from > 0) sb.Append("- [").Append(Count(from)).Append(" earlier answers are not shown here]\n");
            foreach (var text in before.Skip(from)) sb.Append("- \"").Append(text).Append("\"\n");
            return sb.ToString();
        }
        return InRoom(Render, before, room);
    }

    /// <summary>The brief's section on who said what; empty when nobody was asked.</summary>
    /// <param name="room">What the rest of the brief leaves. The oldest texts give way first, and each says how much is missing.</param>
    /// <param name="shown">What else the brief shows: a long text that is whole there is not here a second time.</param>
    public static string Section(IReadOnlyList<SaidAtWait> said, int room = int.MaxValue, params string?[] shown)
    {
        if (said.Count == 0) return string.Empty;
        var others = shown.Select(s => DesktopAssumptions.Text(s, int.MaxValue)).OfType<string>().ToList();
        var texts = said.Select(s => s.Text is { Length: > MaxTextChars } text && others.Any(o => o.Contains(text, StringComparison.Ordinal))
            ? DesktopAssumptions.Text(text, MaxTextChars) + " (whole in another place of this step)" : s.Text).ToArray();
        string Render(int from)
        {
            var sb = new StringBuilder("\n## Who said what\n\n");
            if (from > 0) sb.Append("- [").Append(Count(from)).Append(" earlier answers are not shown here]\n");
            for (var i = from; i < said.Count; i++)
                sb.Append("- ").Append(said[i].What).Append(": the ").Append(Name(said[i].By)).Append(texts[i] is null ? "" : $": \"{texts[i]}\"").Append('\n');
            if (said.Count >= MaxKept) sb.Append("\nOf what was said only the last ").Append(Count(MaxKept)).Append(" are kept.\n");
            sb.Append("\nKeep the author with each answer and each requested change in what you write. ")
                .Append("What the Orchestrator said is Tamma's own choice, not the person's.");
            if (said.Any(s => s.By is not (DesktopLoopSettle.ByPerson or DesktopLoopSettle.ByOrchestrator)))
                sb.Append(" Nobody recorded who the unknown author is: do not take that for the person, or for an approval of an assumption.");
            return sb.Append('\n').ToString();
        }
        return InRoom(Render, texts, room);
    }

    private static string InRoom(Func<int, string> render, string?[] texts, int room)
    {
        if (render(0) is var whole && WireText.Length(whole) <= room) return whole;
        Shorten(texts, WireText.Length(whole) - room);
        var from = 0;
        while (render(from) is var some && WireText.Length(some) > room && from < texts.Length) from++;
        return render(from);
    }

    /// <summary>For a reviewer who is told the direction: the person wrote something after it.</summary>
    internal static string NewerThanDirection(IReadOnlyList<SaidAtWait> said, string? direction)
    {
        var at = said.ToList().FindLastIndex(s => s.What.StartsWith("direction", StringComparison.Ordinal));
        return !string.IsNullOrWhiteSpace(direction) && at >= 0 && said.Skip(at + 1).Any(s => s is { By: DesktopLoopSettle.ByPerson, Text: not null })
            ? " After that the person wrote more (under \"Who said what\"): where the two differ, the newer words count."
            : string.Empty;
    }
}
