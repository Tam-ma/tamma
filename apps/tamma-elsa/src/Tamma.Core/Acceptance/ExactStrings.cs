using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tamma.Core.Acceptance;

/// <summary>A quoted string a check-list entry asks the program to show, exactly as written.</summary>
/// <param name="Id">The entry id plus its number in the entry: <c>ASK-3.1</c>.</param>
/// <param name="Item">The check-list entry (<c>AC-n</c> or <c>ASK-n</c>).</param>
/// <param name="Text">The string, as the person wrote it.</param>
public sealed record ExactString(string Id, string Item, string Text);

/// <summary>
/// The last verdict on an exact string, from its <c>AGENT_RUN.EXACT_STRING.CHECKED</c> event:
/// the string's hash, the outcome, the change it was checked on (the SHA-256 of the test
/// command and the whole diff, runner 1.18.0+), the files that held it, each with its hash,
/// and whether it was proven through the test lines the change added (runner 1.24.0+).
/// </summary>
public sealed record ExactVerdict(string TextSha256, string Outcome, int Places, bool CapHit,
    IReadOnlyList<(string Path, string Sha256)> Files, string ChangeSha256, bool InTests = false);

/// <summary>
/// Exact strings need runtime evidence (port of tamma-desktop #574, round 5). A quoted string
/// that an acceptance criterion or an asked item tells the program to show, print, return or
/// otherwise produce is sent to final acceptance's verify run. There the runner changes the
/// literal in the added code at three points, one at a time, and a test that passed before
/// must fail each time. A string it did not prove is a gap ("Not shown exact"), whatever the
/// verifier said. The strings are picked from the request text, never from the source.
/// </summary>
public static class ExactStrings
{
    /// <summary>Longest string checked character for character.</summary>
    public const int MaxChars = 200;

    /// <summary>The runner's outcome for a string it proved.</summary>
    public const string Proven = "proven";

    // "…", “…” or `…`; a quote may wrap onto one more line.
    private static readonly Regex Quote = new("\"([^\"\\n]+(?:\\n[^\"\\n]+)?)\"|“([^”]+)”|`([^`\\n]+)`", RegexOptions.CultureInvariant);

    private static readonly Regex OutputVerb = new(
        @"\b(show|shows|showing|shown|display|displays|displaying|print|prints|printing|say|says|saying|read|reads|reading|"
        + @"output|outputs|outputting|render|renders|rendering|format|formats|formatting|label|labels|message|messages|"
        + @"title|titles|reply|replies|replying|respond|responds|responding|return|returns|returning|produce|produces|producing|emit|emits|emitting)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // Verbs that may be output, when they come before the string.
    private static readonly Regex MaybeOutputVerb = new(
        @"\b(put|puts|write|writes|writing|written|log|logs|logging|send|sends|sending|echo|echoes|alert|alerts|notify|notifies|warn|warns|toast|announce|announces)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    // A string named before a passive output verb: "… is shown".
    private static readonly Regex PassiveAfter = new(
        @"^\s*(is|are|be|gets?)\s+(shown|displayed|printed|returned|rendered|output|written|logged)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex Exactly = new(@"\bexactly\b|\bverbatim\b|character for character", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex ClauseTurn = new(@", |; |: |\s(and|but|now|then|while|whereas|so)\s", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly HashSet<string> Negations = new(StringComparer.OrdinalIgnoreCase)
    {
        "not", "no", "never", "don't", "dont", "doesn't", "mustn't", "shouldn't", "cannot", "can't", "won't", "without",
    };

    /// <summary>The quoted strings in <paramref name="text"/> that it asks the program to show, in order.</summary>
    public static IReadOnlyList<string> ToShow(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return Array.Empty<string>();
        var quotes = Quote.Matches(text).Cast<Match>().ToList();
        if (quotes.Count == 0) return Array.Empty<string>();

        // Quotes become placeholders, so their own punctuation turns no clause or sentence.
        var masked = new System.Text.StringBuilder();
        var at = new List<(int Start, int End)>();
        var last = 0;
        foreach (var q in quotes)
        {
            masked.Append(text, last, q.Index - last);
            var start = masked.Length;
            masked.Append('\u0001');
            at.Add((start, masked.Length));
            last = q.Index + q.Length;
        }
        masked.Append(text, last, text.Length - last);
        var m = masked.ToString().Replace('’', '\'');

        var shown = new List<string>();
        for (var k = 0; k < quotes.Count; k++)
        {
            var (start, end) = at[k];
            var sentenceStart = SentenceStart(m, start);
            var sentenceEnd = SentenceEnd(m, end);
            var before = m[sentenceStart..start];
            var turns = ClauseTurn.Matches(before).Cast<Match>().ToList();
            var clause = turns.Count == 0 ? before : before[(turns[^1].Index + turns[^1].Length)..];
            var after = m[end..sentenceEnd];
            var afterTurn = ClauseTurn.Match(after);
            var afterClause = afterTurn.Success ? after[..afterTurn.Index] : after;

            var verb = OutputVerb.Matches(clause).Cast<Match>().LastOrDefault()
                ?? MaybeOutputVerb.Matches(clause).Cast<Match>().LastOrDefault();
            // "exactly" marks the string only before it in its own sentence (a ";" ends one) or
            // right after it: "Undo puts it back exactly as it was; … `npm run calc` agrees"
            // marks nothing about `npm run calc` (port of tamma-desktop #627).
            var semi = before.LastIndexOf(';');
            var markedBefore = Exactly.IsMatch(semi < 0 ? before : before[(semi + 1)..]);
            // "\"Saved\", exactly." and "\"OK\" (verbatim)": punctuation may come between.
            var semiAfter = after.IndexOf(';');
            var markedAfter = Exactly.Match((semiAfter < 0 ? after : after[..semiAfter]).TrimStart(AfterQuote)) is { Success: true, Index: 0 };
            // An output word after the string asks for it, unless the string is what shows
            // something else: "`npm run calc` must keep showing the same value".
            var afterWords = Words(afterClause);
            var gated = verb is not null && !Negated(clause, verb.Index)
                || PassiveAfter.IsMatch(afterClause) && !Negated(afterClause, afterClause.Length)
                || AsksOutputAfter(afterWords) && !ShowsAnother(afterWords)
                || (markedBefore || markedAfter) && !Negated(clause, clause.Length);
            if (gated)
            {
                var q = quotes[k];
                shown.Add(q.Groups[1].Success ? q.Groups[1].Value : q.Groups[2].Success ? q.Groups[2].Value : q.Groups[3].Value);
            }
        }
        return shown;
    }

    /// <summary>Most strings sent to one verify run; the runner and the result keep no more.</summary>
    public const int MaxStrings = 50;

    // An entry id the runner's result can carry back: AC-1, ASK-12.
    private static readonly Regex EntryId = new(@"^[A-Za-z]{1,16}-[0-9]{1,6}$", RegexOptions.CultureInvariant);

    private static readonly Regex LineWrap = new(@"[ \t]*\r?\n[ \t]*", RegexOptions.CultureInvariant);

    /// <summary>
    /// The gated strings of every check-list entry, numbered per entry, at most
    /// <see cref="MaxStrings"/>. A quote wrapped onto a second line is read as one line (the
    /// break becomes a space). Longer strings, and entries whose id the result cannot carry,
    /// are left out.
    /// </summary>
    public static IReadOnlyList<ExactString> FromCheckList(IReadOnlyList<(string Id, string Text)> checkList)
        => checkList.Where(c => EntryId.IsMatch(c.Id))
            .SelectMany(c => ToShow(c.Text)
                .Select(s => LineWrap.Replace(s, " "))
                .Where(s => s.Length <= MaxChars)
                .Select((s, i) => new ExactString($"{c.Id}.{i + 1}", c.Id, s)))
            .Take(MaxStrings)
            .ToList();

    /// <summary>
    /// The verify run's plan with <c>exactStrings</c> (<c>[{id, item, text}]</c>) added for the
    /// runner. Unchanged when there are none or the plan is not a JSON object.
    /// </summary>
    public static string PlanWith(string? planJson, IReadOnlyList<ExactString> strings)
    {
        var plan = string.IsNullOrWhiteSpace(planJson) ? "{}" : planJson;
        if (strings.Count == 0) return plan;
        try
        {
            if (JsonNode.Parse(plan) is not JsonObject root) return plan;
            root["exactStrings"] = new JsonArray(strings
                .Select(s => (JsonNode)new JsonObject { ["id"] = s.Id, ["item"] = s.Item, ["text"] = s.Text })
                .ToArray());
            return root.ToJsonString();
        }
        catch (JsonException)
        {
            return plan;
        }
    }

    /// <summary>
    /// The verifier's results with each entry holding a string the runner did not prove made
    /// <c>unmet</c>, saying why. <paramref name="checkJson"/> is the runner's
    /// <c>exact_check</c> (<c>[{id, outcome}]</c>); a string it does not list is not proven.
    /// </summary>
    public static IReadOnlyList<CriterionResult> Apply(
        IReadOnlyList<CriterionResult> results, IReadOnlyList<ExactString> strings, string? checkJson)
    {
        if (strings.Count == 0) return results;
        var outcomes = ReadOutcomes(checkJson);
        var notShown = strings
            .Where(s => !(outcomes.TryGetValue(s.Id, out var o) && o == Proven))
            .GroupBy(s => s.Item, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => string.Join(" ", g.Select(s =>
                $"Not shown exact: add an enabled test that asserts the produced output equals or contains {s.Item}'s \"{s.Text}\" written literally ({Why(outcomes.GetValueOrDefault(s.Id))}).")),
                StringComparer.Ordinal);
        return results
            .Select(r => notShown.TryGetValue(r.Id, out var evidence) ? new CriterionResult(r.Id, FinalAcceptance.Unmet, evidence) : r)
            .ToList();
    }

    /// <summary>Whether the plan carries any exact string (read as JSON, as the runner reads it).</summary>
    public static bool HasExactStrings(string? planJson)
    {
        if (string.IsNullOrWhiteSpace(planJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(planJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.EnumerateObject().Any(p => p.Name == "exactStrings"
                    && p.Value.ValueKind == JsonValueKind.Array && p.Value.GetArrayLength() > 0);
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Outcomes kept while the files holding the string do not change: the two that cost test
    /// runs. <c>no_literal</c> runs no test, so it is simply looked up again.
    /// </summary>
    public static readonly IReadOnlyList<string> Reusable = new[] { Proven, "not_proven" };

    /// <summary>Lower-case hex SHA-256 of the string's UTF-8 bytes (the runner hashes the same bytes).</summary>
    public static string Sha256(string text)
        => Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(text))).ToLowerInvariant();

    /// <summary>
    /// The verdict in one <c>AGENT_RUN.EXACT_STRING.CHECKED</c> event's data, or null when it
    /// cannot be kept: an outcome that is not kept, no string hash, no change hash (a verdict
    /// from before runner 1.18.0), or no file holding the string.
    /// </summary>
    public static ExactVerdict? ReadVerdict(string? dataJson)
    {
        if (string.IsNullOrWhiteSpace(dataJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(dataJson);
            var d = doc.RootElement;
            if (d.ValueKind != JsonValueKind.Object
                || !d.TryGetProperty("textSha256", out var t) || t.ValueKind != JsonValueKind.String || !IsSha256(t.GetString())
                || !d.TryGetProperty("changeSha256", out var ch) || ch.ValueKind != JsonValueKind.String || !IsSha256(ch.GetString())
                || !d.TryGetProperty("outcome", out var o) || o.ValueKind != JsonValueKind.String || !Reusable.Contains(o.GetString()!)
                || !d.TryGetProperty("files", out var fs) || fs.ValueKind != JsonValueKind.Array)
                return null;
            var files = new List<(string, string)>();
            foreach (var f in fs.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object
                    || !f.TryGetProperty("path", out var p) || p.ValueKind != JsonValueKind.String
                    || !f.TryGetProperty("sha256", out var h) || h.ValueKind != JsonValueKind.String || !IsSha256(h.GetString()))
                    return null;
                files.Add((p.GetString()!, h.GetString()!));
            }
            if (files.Count == 0) return null;
            var places = d.TryGetProperty("places", out var pl) && pl.ValueKind == JsonValueKind.Number && pl.TryGetInt32(out var n) && n is >= 0 and <= 3 ? n : 0;
            var cap = d.TryGetProperty("capHit", out var c) && c.ValueKind == JsonValueKind.True;
            var inTests = d.TryGetProperty("inTests", out var it) && it.ValueKind == JsonValueKind.True;
            return new ExactVerdict(t.GetString()!, o.GetString()!, places, cap, files, ch.GetString()!, inTests);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The verify plan with each exact string's last verdict added as <c>previous</c>
    /// (<c>{outcome, places, cap_hit, change_sha256, in_tests, files:[{path, sha256}]}</c>), matched by the string's hash.
    /// <paramref name="newestFirst"/> holds the verdicts newest first; the first per hash wins.
    /// The runner keeps a previous verdict only for the same change (test command and whole diff)
    /// while the files holding the string are unchanged.
    /// Unchanged when the plan has no exact strings or is not a JSON object.
    /// </summary>
    public static string WithPrevious(string planJson, IEnumerable<ExactVerdict> newestFirst)
    {
        try
        {
            if (JsonNode.Parse(planJson) is not JsonObject root || root["exactStrings"] is not JsonArray strings) return planJson;
            var latest = new Dictionary<string, ExactVerdict>(StringComparer.Ordinal);
            foreach (var v in newestFirst) latest.TryAdd(v.TextSha256, v);
            foreach (var s in strings.OfType<JsonObject>())
            {
                s.Remove("previous");
                if (s["text"] is not JsonValue tv || !tv.TryGetValue<string>(out var text)
                    || !latest.TryGetValue(Sha256(text), out var v)) continue;
                s["previous"] = new JsonObject
                {
                    ["outcome"] = v.Outcome,
                    ["places"] = v.Places,
                    ["cap_hit"] = v.CapHit,
                    ["change_sha256"] = v.ChangeSha256,
                    ["in_tests"] = v.InTests,
                    ["files"] = new JsonArray(v.Files.Select(f => (JsonNode)new JsonObject { ["path"] = f.Path, ["sha256"] = f.Sha256 }).ToArray()),
                };
            }
            return root.ToJsonString();
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return planJson;
        }
    }

    private static bool IsSha256(string? s) => s is { Length: 64 } && s.All(ch => ch is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static string Why(string? outcome) => outcome switch
    {
        "not_proven" => "the runner changed the literal and a test that passes did not fail each time",
        "no_literal" => "neither the code nor the test lines the change added hold it as written",
        "baseline_failing" => "the tests failed before any change, so nothing could be shown",
        "not_measured" => "the tests could not be run",
        _ => "the runner did not report on it",
    };

    private static Dictionary<string, string> ReadOutcomes(string? checkJson)
    {
        var outcomes = new Dictionary<string, string>(StringComparer.Ordinal);
        if (string.IsNullOrWhiteSpace(checkJson)) return outcomes;
        try
        {
            using var doc = JsonDocument.Parse(checkJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return outcomes;
            foreach (var e in doc.RootElement.EnumerateArray())
                if (e.ValueKind == JsonValueKind.Object
                    && e.TryGetProperty("id", out var id) && id.ValueKind == JsonValueKind.String
                    && e.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String)
                    outcomes[id.GetString()!] = o.GetString()!;
        }
        catch (JsonException)
        {
            outcomes.Clear();
        }
        return outcomes;
    }

    // A quoted string after the output word stays a word (its placeholder), so "`npm run calc`
    // prints \"42\"" sees that the command prints something else.
    private static readonly Regex Word = new(@"[\p{L}\p{N}']+|\u0001", RegexOptions.CultureInvariant);

    private static readonly char[] AfterQuote = { ' ', '\t', ',', '(', '[', ':', '-', '\u2013', '\u2014' };

    private static IReadOnlyList<string> Words(string text)
        => Word.Matches(text).Select(w => w.Value.ToLowerInvariant()).ToList();

    private static readonly string[] OutputStems =
    {
        "show", "display", "print", "say", "read", "output", "render", "format", "label",
        "message", "title", "reply", "respond", "error", "return", "produce", "emit",
    };

    private static readonly HashSet<string> OutputEndings = new(StringComparer.Ordinal)
        { "", "s", "es", "ing", "ed", "d", "n", "ted", "ting", "led", "ling" };

    // Desktop's output_word: an output stem with a verb ending.
    private static bool OutputWord(string w)
        => w is "replies" or "replied" or "producing"
            || OutputStems.Any(v => w.StartsWith(v, StringComparison.Ordinal) && OutputEndings.Contains(w[v.Length..]));

    // An output word in the string's clause after it, with no negation in the three words before it.
    private static bool AsksOutputAfter(IReadOnlyList<string> after)
        => after.Select((w, i) => (w, i)).Any(x => OutputWord(x.w)
            && !after.Skip(Math.Max(0, x.i - 3)).Take(x.i - Math.Max(0, x.i - 3)).Any(n => Negations.Contains(n) || n is "isn't" or "aren't" or "doesnt"));

    private static readonly HashSet<string> Be = new(StringComparer.Ordinal)
        { "is", "are", "be", "been", "being", "was", "were", "get", "gets", "got", "gotten" };

    private static readonly HashSet<string> Object = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "another", "yet", "same", "its", "their", "his", "her", "our", "your", "this", "that",
        "these", "those", "every", "each", "all", "some", "any", "no", "both", "different", "other", "one", "two",
        "what", "whatever",
    };

    // Right after the string, a bare output word is a noun the string names ("the `Saved` message").
    private static readonly HashSet<string> Nouns = new(StringComparer.Ordinal)
        { "message", "title", "label", "error", "output", "reply", "format", "read", "print" };

    private static readonly HashSet<string> Every = new(StringComparer.Ordinal) { "every", "each", "all", "any" };

    private static readonly HashSet<string> Time = new(StringComparer.Ordinal)
        { "time", "times", "moment", "instant", "while", "day", "week" };

    /// <summary>
    /// Whether the words after a quoted string (in its clause) make the string the one that shows
    /// something else (port of tamma-desktop #627): their first output word is active (not
    /// "shown", "displayed", nor after "is", "be" or "gets") and has an object of its own right
    /// after it. "`npm run calc` must keep showing the same value" names a command that shows a
    /// value; "`Saved` is shown", "`Saved` shows when it ends" and "`Saved` should show under the
    /// button" still ask for <c>Saved</c>.
    /// </summary>
    private static bool ShowsAnother(IReadOnlyList<string> after)
    {
        var at = -1;
        for (var i = 0; i < after.Count; i++)
            if (OutputWord(after[i]) && !(i == 0 && Nouns.Contains(after[i]))) { at = i; break; }
        if (at < 0) return false;
        var verb = after[at];
        var participle = verb.EndsWith("ed", StringComparison.Ordinal) || verb.EndsWith("wn", StringComparison.Ordinal) || verb == "read";
        // "is shown" is passive; "is showing the wrong number" is active.
        var passive = participle
            || !verb.EndsWith("ing", StringComparison.Ordinal) && after.Skip(Math.Max(0, at - 2)).Take(at - Math.Max(0, at - 2)).Any(Be.Contains);
        // "shows every time the user saves": when, not what. "prints the run time" names what.
        var when = at + 1 < after.Count && Every.Contains(after[at + 1])
            && after.Skip(at + 2).Take(2).Any(Time.Contains);
        return !passive && !when && at + 1 < after.Count
            && (Object.Contains(after[at + 1]) || char.IsAsciiDigit(after[at + 1][0]) || after[at + 1] == "\u0001");
    }

    // A negation in the three words before the verb (or the clause's end) rules it out.
    private static bool Negated(string clause, int verbIndex)
    {
        var words = clause[..verbIndex].Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        return words.TakeLast(3).Any(w => Negations.Contains(w.Trim(',', '.', ';', ':')));
    }

    // A sentence ends at . ! ? before a space, or at a line break that does not follow a
    // lead-in colon (so "…like this:\n\n`X`" stays one sentence).
    private static int SentenceStart(string text, int index)
    {
        for (var i = index - 1; i >= 0; i--)
        {
            if (text[i] == '\n' && !AfterColon(text, i)) return i + 1;
            if (text[i] is '.' or '!' or '?' && i + 1 < text.Length && char.IsWhiteSpace(text[i + 1])) return i + 1;
        }
        return 0;
    }

    private static int SentenceEnd(string text, int index)
    {
        for (var i = index; i < text.Length; i++)
        {
            if (text[i] == '\n' && !AfterColon(text, i)) return i;
            if (text[i] is '.' or '!' or '?' && (i + 1 == text.Length || char.IsWhiteSpace(text[i + 1]))) return i;
        }
        return text.Length;
    }

    private static bool AfterColon(string text, int newline)
    {
        for (var i = newline - 1; i >= 0; i--)
        {
            if (char.IsWhiteSpace(text[i])) continue;
            return text[i] == ':';
        }
        return false;
    }
}
