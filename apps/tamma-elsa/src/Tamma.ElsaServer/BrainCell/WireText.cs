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
                if (before + string.Join(separator, items.Take(n)) + $"{separator}and {Count(items.Count - n)} more" + after is var some && WireText.Length(some) <= room)
                    return some;
            return before + Count(items.Count) + after;
        });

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
/// A brief as it is put together. The rules, the task and what a person wrote go in as they are. The assumptions, and then the
/// notes that are Tamma's own, take the room that is left: the gateway refuses a longer brief, and the run would stand still.
/// </summary>
internal sealed class BriefText
{
    private readonly List<StringBuilder> _fixed = new() { new() };
    private readonly List<(int After, Func<int, string> InRoom)> _shrinking = new();

    public BriefText Append(string? text) { _fixed[^1].Append(text); return this; }
    public BriefText Append(char c) { _fixed[^1].Append(c); return this; }

    /// <summary>The assumptions, which every brief shows in some form.</summary>
    public BriefText AppendAssumptions(IReadOnlyList<Assumption>? list) => Shrinking(room => DesktopAssumptions.Section(list, room));

    /// <summary>A step's or Tamma's own words as a quote. A person's go through <see cref="Append(string)"/>.</summary>
    public BriefText AppendNotes(string notes) => Shrinking(room => DesktopAuthors.QuoteIn(notes, room));

    private BriefText Shrinking(Func<int, string> inRoom)
    {
        _shrinking.Add((_fixed.Count - 1, inRoom));
        _fixed.Add(new());
        return this;
    }

    public override string ToString()
    {
        var left = DesktopAssumptions.MaxBriefChars - _fixed.Sum(f => WireText.Length(f.ToString()));
        // The last ones first: they are what the step has to act on.
        var texts = new string[_shrinking.Count];
        for (var i = _shrinking.Count - 1; i >= 0; i--)
        {
            // What comes earlier keeps its least.
            var least = Enumerable.Range(0, i).Sum(j => WireText.Length(_shrinking[j].InRoom(0)));
            texts[i] = _shrinking[i].InRoom(Math.Max(0, left - least));
            left -= WireText.Length(texts[i]);
        }
        var sb = new StringBuilder(_fixed[0].ToString());
        for (var i = 0; i < texts.Length; i++) sb.Append(texts[i]).Append(_fixed[i + 1]);
        return sb.ToString();
    }
}
