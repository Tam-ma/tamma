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

    /// <summary>A heading-like line: optional '#'s, then the heading's words in any case or spacing.</summary>
    private static readonly Regex HeadingLike = new(
        @"^[\s#]*previous\s+attempt\s+failed\s+validation\b",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    /// <summary>A builder-written heading line and its id.</summary>
    private static readonly Regex Marked = new(
        "^" + Regex.Escape(Heading) + @" \[feedback:([0-9a-f]{32})\]\r?$",
        RegexOptions.Compiled | RegexOptions.CultureInvariant);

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

        var lines = value.Split('\n');
        for (var i = 0; i < lines.Length; i++)
        {
            var line = lines[i];
            var marked = Marked.Match(line);
            if (marked.Success && trustedIds.Contains(marked.Groups[1].Value))
            {
                lines[i] = line.EndsWith('\r') ? Heading + "\r" : Heading;
            }
            else if (HeadingLike.IsMatch(line))
            {
                lines[i] = QuotedPrefix + line.TrimStart().TrimStart('#').TrimStart();
            }
        }
        return string.Join('\n', lines);
    }
}
