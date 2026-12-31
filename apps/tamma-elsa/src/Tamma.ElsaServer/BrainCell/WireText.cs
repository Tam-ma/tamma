using System.Globalization;
using System.Text;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Text lengths as the client and the gateway count them: one per character (a Unicode scalar), so an emoji is one and not
/// two. What does not fit is Tamma's own text, and it says how much is missing. A person's words are never shortened to make room.
/// </summary>
public static class WireText
{
    /// <summary>The gateway refuses a question over this, and the person would never see it.</summary>
    public const int MaxQuestionChars = 1_000;

    /// <summary>The longest closing sentence that is kept whole when a question is shortened.</summary>
    private const int MaxClosingChars = 300;

    public static int Length(string text)
    {
        var pairs = 0;
        for (var i = 1; i < text.Length; i++)
            if (char.IsSurrogatePair(text[i - 1], text[i])) { pairs++; i++; }
        return text.Length - pairs;
    }

    /// <summary>The first <paramref name="max"/> characters, never half of one.</summary>
    public static string Cut(string text, int max)
    {
        if (text.Length <= max) return text;
        var at = 0;
        for (var n = 0; n < max && at < text.Length; n++)
            at += char.IsHighSurrogate(text[at]) && at + 1 < text.Length && char.IsLowSurrogate(text[at + 1]) ? 2 : 1;
        return text[..at];
    }

    /// <summary>A title in at most <paramref name="max"/> characters; a shortened one ends with "…".</summary>
    public static string CutTitle(string title, int max)
        => Length(title) <= max ? title : Cut(title, max - 1).TrimEnd() + "…";

    /// <summary>One of Tamma's own texts in at most <paramref name="max"/> characters. A shortened one says how much is missing; empty when not even that fits.</summary>
    public static string Shorten(string text, int max)
    {
        var length = Length(text);
        if (length <= max) return text;
        var room = max - Missing(length).Length;
        return room <= 0 ? string.Empty : Cut(text, room) + Missing(length - room);
    }

    /// <summary>
    /// The question as the gateway takes it. Each builder leaves the right things out by itself (<see cref="QuestionText"/>); this is
    /// the last look at every one of them. The closing sentence, which says what is asked, stays.
    /// </summary>
    public static string FitQuestion(string question)
    {
        if (Length(question) <= MaxQuestionChars) return question;
        var ends = question.TrimEnd();
        var at = ends.Length < 2 ? -1 : ends.LastIndexOfAny(['.', '?', '!'], ends.Length - 2);
        while (at > 0 && !char.IsWhiteSpace(ends[at + 1])) at = ends.LastIndexOfAny(['.', '?', '!'], at - 1);
        var closing = at < 0 ? string.Empty : ends[(at + 1)..];
        if (Length(closing) > MaxClosingChars) closing = string.Empty;
        return Shorten(ends[..^closing.Length], MaxQuestionChars - Length(closing)) + closing;
    }

    private static string Missing(int chars) => $" [{chars.ToString(CultureInfo.InvariantCulture)} more characters are not shown here]";
}

/// <summary>
/// A question put together from what it must say and from context. When there is no room for all of it the context gets shorter,
/// the least important first, and says what is missing.
/// </summary>
internal sealed class QuestionText
{
    private readonly List<(string Text, int Importance, Func<int, string>? InRoom)> _parts = new();

    /// <summary>What the question cannot do without.</summary>
    public QuestionText Must(string? text) => Add(text, int.MaxValue, null);

    /// <summary>Context as running text.</summary>
    public QuestionText Context(int importance, string before, string? text, string after)
        => string.IsNullOrWhiteSpace(text) ? this
            : Add(before + text + after, importance, room => WireText.Shorten(text, room - WireText.Length(before + after)) is { Length: > 0 } some ? before + some + after : string.Empty);

    /// <summary>Context as a list: the first entries stay, and the rest is counted.</summary>
    public QuestionText List(int importance, string before, IReadOnlyList<string> items, string separator, string after)
        => Add(before + string.Join(separator, items) + after, importance, room =>
        {
            for (var n = items.Count - 1; n > 0; n--)
                if (Listed(before, items, separator, after, n) is var some && WireText.Length(some) <= room)
                    return some;
            return Listed(before, items, separator, after, 0);
        });

    /// <summary>A list with its first <paramref name="shown"/> entries.</summary>
    private static string Listed(string before, IReadOnlyList<string> items, string separator, string after, int shown)
        => before + (shown == items.Count ? string.Join(separator, items)
            : shown == 0 ? Count(items.Count)
            : string.Join(separator, items.Take(shown)) + $"{separator}and {Count(items.Count - shown)} more") + after;

    /// <summary>How many entries of a <see cref="List"/> stand in <paramref name="question"/>; none when the list is not there as it was built.</summary>
    public static int ShownIn(string question, string before, IReadOnlyList<string> items, string separator, string after)
    {
        for (var n = items.Count; n > 0; n--)
            if (question.Contains(Listed(before, items, separator, after, n), StringComparison.Ordinal)) return n;
        return 0;
    }

    private QuestionText Add(string? text, int importance, Func<int, string>? inRoom)
    {
        if (!string.IsNullOrEmpty(text)) _parts.Add((text, importance, inRoom));
        return this;
    }

    /// <summary>The question, and whether everything it must say is in it.</summary>
    public (string Text, bool Fits) Build()
    {
        var texts = _parts.Select(p => p.Text).ToList();
        foreach (var i in Enumerable.Range(0, _parts.Count).Where(i => _parts[i].InRoom is not null).OrderBy(i => _parts[i].Importance))
        {
            var over = texts.Sum(WireText.Length) - WireText.MaxQuestionChars;
            if (over <= 0) break;
            texts[i] = _parts[i].InRoom!(Math.Max(0, WireText.Length(texts[i]) - over));
        }
        var whole = string.Concat(texts);
        return (whole, WireText.Length(whole) <= WireText.MaxQuestionChars);
    }

    private static string Count(int n) => n.ToString(CultureInfo.InvariantCulture);
}

/// <summary>
/// A brief as it is put together. The rules, the task and the newest of what a person wrote go in as they are. The rest takes the
/// room that is left, the most important first: the notes, what the person wrote before, and the assumptions. The gateway refuses a
/// longer brief, and the run would stand still.
/// </summary>
internal sealed class BriefText
{
    private readonly List<StringBuilder> _fixed = new() { new() };
    private readonly List<(int Importance, Func<int, string> InRoom)> _shrinking = new();

    public BriefText Append(string? text) { _fixed[^1].Append(text); return this; }
    public BriefText Append(char c) { _fixed[^1].Append(c); return this; }

    /// <summary>The assumptions, which every brief shows in some form.</summary>
    public BriefText AppendAssumptions(IReadOnlyList<Assumption>? list) => Shrinking(1, room => DesktopAssumptions.Section(list, room));

    /// <summary>Who said what so far. <paramref name="shown"/>: what else the brief shows.</summary>
    public BriefText AppendSaid(IReadOnlyList<SaidAtWait> said, params string?[] shown) => Shrinking(2, room => DesktopAuthors.Section(said, room, shown));

    /// <summary>What the person wrote before this run, the newest always whole.</summary>
    public BriefText AppendPersons(IReadOnlyList<string>? said) => Shrinking(3, room => DesktopAuthors.PersonsSection(said, room));

    /// <summary>A step's or Tamma's own words as a quote. A person's go through <see cref="Append(string)"/>.</summary>
    public BriefText AppendNotes(string notes) => Shrinking(4, room => DesktopAuthors.QuoteIn(notes, room));

    private BriefText Shrinking(int importance, Func<int, string> inRoom)
    {
        _shrinking.Add((importance, inRoom));
        _fixed.Add(new());
        return this;
    }

    public override string ToString()
    {
        var left = DesktopAssumptions.MaxBriefChars - _fixed.Sum(f => WireText.Length(f.ToString()));
        var texts = new string[_shrinking.Count];
        var least = _shrinking.Select(s => WireText.Length(s.InRoom(0))).ToArray();
        // What is less important keeps its least.
        var others = least.Sum();
        foreach (var i in Enumerable.Range(0, _shrinking.Count).OrderByDescending(i => _shrinking[i].Importance))
        {
            others -= least[i];
            texts[i] = _shrinking[i].InRoom(Math.Max(0, left - others));
            left -= WireText.Length(texts[i]);
        }
        var sb = new StringBuilder(_fixed[0].ToString());
        for (var i = 0; i < texts.Length; i++) sb.Append(texts[i]).Append(_fixed[i + 1]);
        return sb.ToString();
    }
}
