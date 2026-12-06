using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.Core.Text;

/// <summary>
/// Whether a model's reply has nothing to read (port of tamma-desktop #540, P0 #1 and
/// round 3). Such a reply must fail the call: passing it as a success lets a stage
/// advance on nothing.
///
/// <para>Before checking, it takes out what a person cannot read: Unicode format
/// characters (zero-width spaces, BOM), control characters other than whitespace,
/// terminal escapes (CSI, OSC, charset designations), invisible fillers (U+034F, the
/// Hangul fillers, the Braille blank), empty <c>&lt;think&gt;</c>/<c>&lt;thinking&gt;</c>
/// blocks and bare code-fence lines. What is left is empty when it is blank, or JSON
/// with nothing in it: <c>{}</c>, <c>[]</c>, <c>null</c>, a blank string, or a text
/// holder (<c>text</c>, <c>content</c>, <c>result</c>) that is blank, <c>null</c>,
/// <c>[]</c> or <c>{}</c>. Any other field set to <c>null</c> or <c>[]</c> is an answer:
/// <c>{"verdict":null,"findings":[]}</c> is a reply.</para>
/// </summary>
public static class EmptyReply
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(1);

    private static readonly string[] TextHolders = { "text", "content", "result" };

    // CSI: ESC [ params intermediates final. OSC: ESC ] ... BEL or ESC \ on one line.
    // Charset designation: ESC ( or ) and one character.
    private static readonly Regex TerminalEscape = new(
        @"\u001b\[[0-?]*[ -/]*[@-~]|\u001b\][^\u0007\u001b\n]*(?:\u0007|\u001b\\)|\u001b[()][0-9A-Za-z]",
        RegexOptions.CultureInvariant, Timeout);

    private static readonly Regex BareFenceLine = new(
        @"^[ \t]*(?:`{3,}|~{3,})[ \t]*(?:[\w+.#-]+[ \t]*)?$",
        RegexOptions.Multiline | RegexOptions.CultureInvariant, Timeout);

    /// <summary>True when the reply has nothing a person or the next stage could read.</summary>
    public static bool IsEmpty(string? reply)
    {
        if (reply is null) return true;
        string text;
        try
        {
            text = TerminalEscape.Replace(reply, string.Empty);
            text = StripInvisible(text);
            text = StripEmptyThinkBlocks(text);
            text = BareFenceLine.Replace(text, string.Empty);
        }
        catch (RegexMatchTimeoutException)
        {
            // Too odd to judge quickly: treat it as a reply, as before this check existed.
            return false;
        }

        text = text.Trim();
        if (text.Length == 0) return true;

        var first = text[0];
        if (first is not ('{' or '[' or '"' or 'n')) return false;
        try
        {
            using var doc = JsonDocument.Parse(text, new JsonDocumentOptions { MaxDepth = 64 });
            return IsEmptyValue(doc.RootElement, isTextHolder: true);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            // Not readable as JSON (or a lone surrogate escape such as "\ud83d"): a reply.
            return false;
        }
    }

    private static string StripInvisible(string text)
    {
        var sb = new StringBuilder(text.Length);
        // By code point, so invisible characters outside the basic plane (tag characters
        // U+E0000-E007F) are taken out too.
        foreach (var rune in text.EnumerateRunes())
        {
            if (rune.Value is 0x034F or 0x115F or 0x1160 or 0x3164 or 0xFFA0 or 0x2800 or 0x17B4 or 0x17B5) continue;
            var category = Rune.GetUnicodeCategory(rune);
            if (category == UnicodeCategory.Format) continue;
            if (category == UnicodeCategory.Control && !Rune.IsWhiteSpace(rune)) continue;
            sb.Append(rune.ToString());
        }
        return sb.ToString();
    }

    /// <summary>One pass with a stack: an open tag whose matching close holds only
    /// whitespace (or other empty think blocks) is removed, nesting included.</summary>
    private static string StripEmptyThinkBlocks(string text)
    {
        if (text.IndexOf('<') < 0) return text;
        var output = new StringBuilder(text.Length);
        // Each frame: where its open tag starts in output, and whether it held only whitespace.
        var frames = new Stack<(int Start, bool Blank)>();
        var i = 0;
        while (i < text.Length)
        {
            if (text[i] == '<')
            {
                var open = MatchTag(text, i, closing: false);
                if (open > 0)
                {
                    frames.Push((output.Length, true));
                    output.Append(text, i, open);
                    i += open;
                    continue;
                }
                var close = MatchTag(text, i, closing: true);
                if (close > 0 && frames.Count > 0)
                {
                    var frame = frames.Pop();
                    if (frame.Blank)
                    {
                        output.Length = frame.Start; // drop the whole empty block
                    }
                    else
                    {
                        output.Append(text, i, close);
                        if (frames.Count > 0) MarkNotBlank(frames);
                    }
                    i += close;
                    continue;
                }
            }
            if (frames.Count > 0 && !char.IsWhiteSpace(text[i])) MarkNotBlank(frames);
            output.Append(text[i]);
            i++;
        }
        // A block left open with nothing in it (a reply cut off right after `<think>`) is
        // dropped too; one with text stays, so a cut-off reasoning reply is still a reply.
        while (frames.Count > 0)
        {
            var frame = frames.Pop();
            if (frame.Blank) output.Length = frame.Start;
        }
        return output.ToString();
    }

    private static void MarkNotBlank(Stack<(int Start, bool Blank)> frames)
    {
        var top = frames.Pop();
        frames.Push((top.Start, false));
    }

    /// <summary>Length of a <c>&lt;think&gt;</c>/<c>&lt;thinking&gt;</c> tag (or its close)
    /// at <paramref name="at"/>, any case; 0 when there is none.</summary>
    private static int MatchTag(string text, int at, bool closing)
    {
        foreach (var name in new[] { "thinking", "think" })
        {
            var tag = closing ? "</" + name + ">" : "<" + name + ">";
            if (string.Compare(text, at, tag, 0, tag.Length, StringComparison.OrdinalIgnoreCase) == 0
                && at + tag.Length <= text.Length)
            {
                return tag.Length;
            }
        }
        return 0;
    }

    private static bool IsEmptyValue(JsonElement value, bool isTextHolder)
    {
        switch (value.ValueKind)
        {
            case JsonValueKind.String:
                return string.IsNullOrWhiteSpace(StripInvisible(value.GetString() ?? string.Empty));
            case JsonValueKind.Null:
                return isTextHolder;
            case JsonValueKind.Array:
            {
                var any = false;
                foreach (var item in value.EnumerateArray())
                {
                    any = true;
                    if (!IsEmptyValue(item, isTextHolder: true)) return false;
                }
                // [] is an answer in a named field, and nothing at all in a text holder.
                return any || isTextHolder;
            }
            case JsonValueKind.Object:
                return IsEmptyObject(value, isTextHolder);
            default:
                return false; // numbers and booleans are answers
        }
    }

    private static bool IsEmptyObject(JsonElement obj, bool isTextHolder)
    {
        var names = obj.EnumerateObject().Select(p => p.Name).ToList();
        if (names.Count == 0) return isTextHolder;

        var hasHolder = names.Any(n => TextHolders.Contains(n, StringComparer.Ordinal));
        if (!hasHolder)
        {
            // {"type":"text"} is a text part with its text missing; {"type":"bug"} is an answer.
            return names.Count == 1 && names[0] == "type"
                && obj.GetProperty("type") is { ValueKind: JsonValueKind.String } t
                && t.GetString() == "text";
        }

        foreach (var prop in obj.EnumerateObject())
        {
            if (TextHolders.Contains(prop.Name, StringComparer.Ordinal))
            {
                if (!IsEmptyValue(prop.Value, isTextHolder: true)) return false;
            }
            else if (prop.Name != "type")
            {
                return false; // another field carries an answer
            }
        }
        return true;
    }
}
