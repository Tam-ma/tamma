using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.Core.Acceptance;

/// <summary>Where an asked item's words come from.</summary>
public enum AskedSourceKind
{
    /// <summary>The issue (or work item) the person filed.</summary>
    Issue,

    /// <summary>The person's answer to Tamma's clarifying questions.</summary>
    Answer,
}

/// <summary>One text the person wrote, with an id for tracing.</summary>
public sealed record AskedSource(string Id, AskedSourceKind Kind, string Text);

/// <summary>
/// One thing the person asked for, quoted as written. <see cref="Id"/> is <c>ASK-1</c>,
/// <c>ASK-2</c>, … in the order the person wrote them.
/// </summary>
public sealed record AskedItem(string Id, string Source, AskedSourceKind Kind, string Quote)
{
    /// <summary>The line the verifier and the product owner see, e.g. <c>(asked in the issue) "…"</c>.</summary>
    public string Line => Kind == AskedSourceKind.Answer
        ? $"(the person's answer on the issue) \"{Quote}\""
        : $"(asked in the issue) \"{Quote}\"";
}

/// <summary>
/// What the person asked for, item by item, in their own words (ported from Tamma Desktop's
/// asked items, tamma-desktop #574). Final acceptance checks every item next to the criteria
/// triage wrote, so a goal the criteria left out (or a later clarification rewrote away) still
/// has to be delivered before the work is accepted.
/// <list type="bullet">
///   <item>An issue's items are its list items (<c>-</c>, <c>*</c>, <c>+</c>, <c>1.</c>,
///   <c>1)</c>, task boxes), or its sentences when it has no list. Headings, questions and
///   fenced code are not items.</item>
///   <item>An answer's items are its sentences. A sentence that leaves the choice to Tamma
///   ("I don't know", "your call") is not an item.</item>
///   <item>Nothing paraphrases the words. Two items that read the same are one item. The same
///   words always give the same items with the same ids. Pure.</item>
/// </list>
/// </summary>
public static class AskedItems
{
    /// <summary>The header <c>CollectIssueAnswersActivity</c> writes before each answer.</summary>
    private static readonly Regex AnswerHeader = new(
        @"^Answer posted on the issue(?: by @\S+)?:\s*$", RegexOptions.Compiled | RegexOptions.Multiline);

    private static readonly string[] Defers =
    {
        "i don't know", "i do not know", "don't know", "doesn't say", "does not say",
        "best judgment", "best judgement", "your judgment", "your judgement",
        "keep to the original request", "no preference", "up to you", "you decide", "your call",
    };

    /// <summary>
    /// The person's texts for one issue: the work item's body (its title when there is no
    /// body), then each answer. <paramref name="answersText"/> is the answers as
    /// <c>CollectIssueAnswersActivity</c> formats them, or plain text (one answer).
    /// </summary>
    public static IReadOnlyList<AskedSource> FromIssue(string? workItemJson, string? answersText)
    {
        var sources = new List<AskedSource>();
        var (title, body) = ReadWorkItem(workItemJson);
        var issueText = !string.IsNullOrWhiteSpace(body) ? body : title;
        if (!string.IsNullOrWhiteSpace(issueText))
            sources.Add(new AskedSource("issue", AskedSourceKind.Issue, issueText!));

        if (!string.IsNullOrWhiteSpace(answersText))
        {
            var parts = JsonStrings(answersText) ?? AnswerHeader.Split(answersText);
            var n = 0;
            foreach (var part in parts)
            {
                if (string.IsNullOrWhiteSpace(part)) continue;
                n++;
                sources.Add(new AskedSource($"answer-{n}", AskedSourceKind.Answer, part.Trim()));
            }
        }
        return sources;
    }

    /// <summary>Builds the asked items from the person's texts.</summary>
    public static IReadOnlyList<AskedItem> Build(IEnumerable<AskedSource> sources)
    {
        var items = new List<AskedItem>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var s in sources)
        {
            var units = s.Kind == AskedSourceKind.Answer
                ? Sentences(s.Text).Where(u => !IsDeferral(u))
                : MessageUnits(s.Text);
            foreach (var quote in units)
            {
                var key = Normal(quote);
                if (key.Length == 0 || !seen.Add(key)) continue;
                items.Add(new AskedItem($"ASK-{items.Count + 1}", s.Id, s.Kind, quote));
            }
        }
        return items;
    }

    private static (string? Title, string? Body) ReadWorkItem(string? workItemJson)
    {
        if (string.IsNullOrWhiteSpace(workItemJson)) return (null, null);
        try
        {
            using var doc = JsonDocument.Parse(workItemJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return (null, null);
            return (Prop(doc.RootElement, "title"), Prop(doc.RootElement, "body") ?? Prop(doc.RootElement, "description"));
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? Prop(JsonElement e, string name)
    {
        foreach (var p in e.EnumerateObject())
        {
            if (string.Equals(p.Name, name, StringComparison.OrdinalIgnoreCase) && p.Value.ValueKind == JsonValueKind.String)
                return p.Value.GetString();
        }
        return null;
    }

    /// <summary>Answers handed over as JSON: every string value in it, in order. Null when the text is not JSON.</summary>
    private static string[]? JsonStrings(string text)
    {
        var t = text.TrimStart();
        if (!(t.StartsWith('{') || t.StartsWith('['))) return null;
        try
        {
            using var doc = JsonDocument.Parse(t);
            var values = new List<string>();
            void Walk(JsonElement e)
            {
                switch (e.ValueKind)
                {
                    case JsonValueKind.String: values.Add(e.GetString() ?? ""); break;
                    case JsonValueKind.Array: foreach (var x in e.EnumerateArray()) Walk(x); break;
                    case JsonValueKind.Object: foreach (var p in e.EnumerateObject()) Walk(p.Value); break;
                }
            }
            Walk(doc.RootElement);
            return values.ToArray();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly Regex HtmlComment = new(@"<!--.*?-->", RegexOptions.Compiled | RegexOptions.Singleline);
    private static readonly Regex LinkOrImageOnly = new(@"^!?\[[^\]]*\]\([^)]*\)$", RegexOptions.Compiled);
    private static readonly Regex BareUrl = new(@"^<?https?://\S+>?$", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex BoldOnly = new(@"^(\*\*|__)[^*_]+(\*\*|__):?$", RegexOptions.Compiled);
    private static readonly Regex Rule = new(@"^([-*_])(\s*\1){2,}$", RegexOptions.Compiled);

    /// <summary>
    /// The lines the person wrote as prose: not in fenced code or an HTML comment, and not a
    /// table row, a rule, a lone link, image or URL, or a bold label (template scaffolding).
    /// </summary>
    private static IEnumerable<string> ProseLines(string text)
    {
        var inFence = false;
        text = HtmlComment.Replace(text.Replace("\r\n", "\n"), "");
        foreach (var raw in text.Split('\n'))
        {
            var t = raw.Trim();
            if (t.StartsWith("```", StringComparison.Ordinal) || t.StartsWith("~~~", StringComparison.Ordinal))
            {
                inFence = !inFence;
                continue;
            }
            if (inFence) continue;
            if (t.StartsWith('|') || Rule.IsMatch(t) || LinkOrImageOnly.IsMatch(t) || BareUrl.IsMatch(t) || BoldOnly.IsMatch(t))
            {
                yield return "";
                continue;
            }
            yield return raw;
        }
    }

    private static string? ListItem(string line)
    {
        var t = line.TrimStart();
        string? rest = null;
        foreach (var marker in new[] { "- ", "* ", "+ " })
        {
            if (t.StartsWith(marker, StringComparison.Ordinal))
            {
                rest = t[marker.Length..];
                break;
            }
        }
        if (rest is null)
        {
            var digits = 0;
            while (digits < t.Length && char.IsAsciiDigit(t[digits])) digits++;
            if (digits > 0 && t.Length > digits + 1 && (t[digits] == '.' || t[digits] == ')') && t[digits + 1] == ' ')
                rest = t[(digits + 2)..];
        }
        if (rest is null) return null;
        rest = rest.Trim();
        // A task box: "- [ ] do X" / "- [x] do X".
        if (rest.Length >= 3 && rest[0] == '[' && rest[2] == ']' && (rest[1] is ' ' or 'x' or 'X'))
            rest = rest[3..].Trim();
        return rest;
    }

    private static bool IsQuestion(string unit) => unit.TrimEnd('*', '_', ' ').EndsWith('?');

    /// <summary>
    /// An issue's items: its list items (questions left out; an indented line right under an
    /// item continues it), or its sentences when it has none.
    /// </summary>
    private static IEnumerable<string> MessageUnits(string text)
    {
        var listed = new List<string>();
        var open = false;
        foreach (var line in ProseLines(text))
        {
            var item = ListItem(line);
            if (item is not null)
            {
                listed.Add(item);
                open = true;
            }
            else if (open && line.Length > 0 && char.IsWhiteSpace(line[0]) && line.Trim().Length > 0)
            {
                listed[^1] = (listed[^1] + " " + line.Trim()).Trim();
            }
            else
            {
                open = false;
            }
        }
        listed = listed.Where(u => u.Any(char.IsLetterOrDigit) && !IsQuestion(u)).ToList();
        return listed.Count > 0 ? listed : Sentences(text);
    }

    /// <summary>The sentences of a text (headings, questions and fenced code left out).</summary>
    private static List<string> Sentences(string text)
    {
        var output = new List<string>();
        foreach (var raw in ProseLines(text))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            line = ListItem(line) ?? line;
            var start = 0;
            for (var i = 0; i < line.Length; i++)
            {
                if (line[i] is not ('.' or '!' or '?')) continue;
                if (i + 1 < line.Length && !char.IsWhiteSpace(line[i + 1])) continue;
                var next = i + 1;
                while (next < line.Length && char.IsWhiteSpace(line[next])) next++;
                if (next < line.Length && !(char.IsUpper(line[next]) || line[next] is '"' or '“' or '*' or '('))
                    continue;
                Push(output, line[start..(i + 1)]);
                start = i + 1;
            }
            if (start < line.Length) Push(output, line[start..]);
        }
        return output;
    }

    private static void Push(List<string> output, string s)
    {
        s = s.Trim();
        if (s.Length > 0 && !IsQuestion(s) && s.Any(char.IsLetterOrDigit)) output.Add(s);
    }

    private static bool IsDeferral(string sentence)
    {
        var s = sentence.ToLowerInvariant().Replace('’', '\'');
        return Defers.Any(d => s.Contains(d, StringComparison.Ordinal));
    }

    /// <summary>Lowercase words joined by one space: two quotes that read the same are one item.</summary>
    private static string Normal(string s)
    {
        var sb = new StringBuilder();
        var word = false;
        foreach (var c in s)
        {
            if (char.IsLetterOrDigit(c))
            {
                if (!word && sb.Length > 0) sb.Append(' ');
                sb.Append(char.ToLowerInvariant(c));
                word = true;
            }
            else
            {
                word = false;
            }
        }
        return sb.ToString();
    }
}
