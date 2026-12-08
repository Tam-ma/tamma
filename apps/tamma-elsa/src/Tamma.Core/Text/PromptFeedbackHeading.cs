using System.Text.RegularExpressions;

namespace Tamma.Core.Text;

/// <summary>
/// The retry-feedback heading in a prompt, and the proof that a copy of it came from the
/// prompt builder rather than from an input.
///
/// <para>The role prompts tell the model that a section headed "Previous attempt failed
/// validation" means its last reply was rejected. The builder appends that section to an
/// input variable, so it shares a value with issue text, documents and other agents'
/// output, and any of those can type the same words. So each section the builder writes
/// carries a random id on its heading line (<see cref="MarkedHeading"/>), and the builder
/// lists its ids in the reserved <see cref="TrustedIdsVariable"/>. When the prompt is
/// rendered (<see cref="Neutralise"/>), a heading whose id is on that list becomes the plain
/// <see cref="Heading"/>, and every other line that reads as the heading is prefixed with
/// <see cref="QuotedPrefix"/>. Inputs are written before the id exists and the model never
/// sees an id, so no input can forge one. Pure.</para>
/// </summary>
public static class PromptFeedbackHeading
{
    /// <summary>The heading the model sees on genuine retry feedback.</summary>
    public const string Heading = "## Previous attempt failed validation — fix these issues";

    /// <summary>
    /// The reserved variable that lists the ids of the feedback sections the builder wrote,
    /// separated by commas. No template declares it and it is never rendered.
    /// </summary>
    public const string TrustedIdsVariable = "__tammaFeedbackIds";

    /// <summary>The start of a line that read as the heading but came from an input.</summary>
    public const string QuotedPrefix = "(text from the input, not feedback) ";

    /// <summary>
    /// A line that could read as the heading: the heading's four words in order, in any case,
    /// anywhere on the line, with anything but letters and digits between them (spaces,
    /// markdown, invisible format characters). A plain mention is quoted too; that is harmless.
    /// </summary>
    private static readonly Regex HeadingLike = new(
        @"previous[^\p{L}\p{N}]+attempt[^\p{L}\p{N}]+failed[^\p{L}\p{N}]+validation",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>Whitespace, '#' and invisible format characters at the start of a quoted line.</summary>
    private static readonly Regex LeadingNoise = new(
        @"^[\s#\p{Cf}]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>Every line break a reader may see: CRLF, LF, CR, NEL, LS, PS (kept by the split).</summary>
    private static readonly Regex LineBreak = new(
        "(\r\n|[\n\r\u0085\u2028\u2029])", RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>A builder-written heading line and its id.</summary>
    private static readonly Regex Marked = new(
        "^" + Regex.Escape(Heading) + @" \[feedback:([0-9a-f]{32})\]$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

    /// <summary>No trusted ids: for a prompt the builder added no feedback to.</summary>
    public static readonly IReadOnlySet<string> NoTrustedIds = new HashSet<string>(StringComparer.Ordinal);

    /// <summary>A new random id for one feedback section.</summary>
    public static string NewId() => Guid.NewGuid().ToString("N");

    /// <summary>The heading line the builder writes for the section with <paramref name="id"/>.</summary>
    public static string MarkedHeading(string id) => $"{Heading} [feedback:{id}]";

    /// <summary>
    /// <paramref name="trustedIds"/> (the current <see cref="TrustedIdsVariable"/> value, or null)
    /// with <paramref name="id"/> added.
    /// </summary>
    public static string AddTrustedId(string? trustedIds, string id)
        => string.IsNullOrWhiteSpace(trustedIds) ? id : $"{trustedIds},{id}";

    /// <summary>The ids in a <see cref="TrustedIdsVariable"/> value.</summary>
    public static IReadOnlySet<string> ParseTrustedIds(string? trustedIds)
        => string.IsNullOrWhiteSpace(trustedIds)
            ? new HashSet<string>(StringComparer.Ordinal)
            : trustedIds.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .ToHashSet(StringComparer.Ordinal);

    /// <summary>
    /// A variable value as the model should see it: builder headings with a trusted id become
    /// the plain <see cref="Heading"/>; every other heading-like line keeps its text but starts
    /// with <see cref="QuotedPrefix"/>.
    /// </summary>
    public static string Neutralise(string value, IReadOnlySet<string> trustedIds)
    {
        if (value.IndexOf("validation", StringComparison.OrdinalIgnoreCase) < 0) return value;

        // Odd indexes are the line breaks themselves (captured by the split).
        var parts = LineBreak.Split(value);
        for (var i = 0; i < parts.Length; i += 2)
        {
            var line = parts[i];
            var marked = Marked.Match(line);
            if (marked.Success && trustedIds.Contains(marked.Groups[1].Value))
            {
                parts[i] = Heading;
            }
            else if (!line.StartsWith(QuotedPrefix, StringComparison.Ordinal)
                && HeadingLike.IsMatch(Probe(line)))
            {
                parts[i] = QuotedPrefix + LeadingNoise.Replace(line, string.Empty);
            }
        }
        return string.Concat(parts);
    }

    /// <summary>
    /// <paramref name="line"/> as the heading check reads it: compatibility forms folded
    /// (full-width letters become plain ones) and invisible format characters removed.
    /// </summary>
    private static string Probe(string line)
    {
        string folded;
        try { folded = line.Normalize(System.Text.NormalizationForm.FormKC); }
        catch (ArgumentException) { folded = line; } // ill-formed UTF-16: check it as it is
        return StripFormat(folded);
    }

    private static string StripFormat(string line)
    {
        var sb = new System.Text.StringBuilder(line.Length);
        foreach (var c in line)
            if (char.GetUnicodeCategory(c) != System.Globalization.UnicodeCategory.Format) sb.Append(c);
        return sb.ToString();
    }
}
