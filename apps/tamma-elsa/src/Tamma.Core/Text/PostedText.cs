namespace Tamma.Core.Text;

/// <summary>
/// Makes model- or scanner-written text safe to post in a pull request comment. That text
/// is untrusted: a diff can steer a reviewer into writing a mention or raw HTML.
/// </summary>
public static class PostedText
{
    /// <summary>A zero-width space: after an <c>@</c> it stops the platform reading a mention.</summary>
    private const string MentionBreak = "​";

    /// <summary>
    /// Escapes HTML (<c>&amp;</c>, <c>&lt;</c>, <c>&gt;</c>), breaks <c>@name</c> and
    /// <c>@org/team</c> mentions, and breaks markdown links and images (<c>[text](url)</c>),
    /// so the text notifies nobody, renders no markup of its own and links nowhere.
    /// </summary>
    public static string Escape(string? text)
        => (text ?? "")
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("@", "@" + MentionBreak, StringComparison.Ordinal)
            .Replace("](", "]\\(", StringComparison.Ordinal);

    /// <summary><see cref="Escape"/>, on one line, safe inside a markdown table cell.</summary>
    public static string OneLine(string? text)
        => Escape(text)
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Replace("|", "\\|", StringComparison.Ordinal)
            .Trim();
}
