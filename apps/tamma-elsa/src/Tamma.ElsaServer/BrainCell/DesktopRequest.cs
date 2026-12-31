using System.Text;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The request as a brief, a question or a part's title shows it. A client may start a run without any of its text; then the
/// text has a place in the brief, which the client fills, and nothing else mentions a title.
/// </summary>
public static class DesktopRequest
{
    /// <summary>Stands where the request would.</summary>
    public const string OnComputer = "The request is on this computer. Tamma Desktop adds it to this step.";

    /// <summary>What a client sends as the title when a server still asks for one.</summary>
    private const string NoTitle = "-";

    /// <summary>The title, empty when the client gave none.</summary>
    public static string TitleOf(IssueContext issue)
        => string.IsNullOrWhiteSpace(issue.Title) || issue.Title.Trim() == NoTitle ? string.Empty : issue.Title.Trim();

    /// <summary><paramref name="lead"/> before the title, or alone.</summary>
    public static string Titled(string lead, IssueContext issue)
        => TitleOf(issue) is { Length: > 0 } title ? $"{lead}: {title}" : lead;

    /// <summary>The client keeps the request to itself.</summary>
    public static bool IsOnComputer(IssueContext issue) => TextOf(issue) == OnComputer;

    /// <summary>The request's text, or the place for it when the client sent neither a title nor a text.</summary>
    public static string TextOf(IssueContext issue)
        => !string.IsNullOrWhiteSpace(issue.Summary) ? issue.Summary
            : TitleOf(issue).Length == 0 && string.IsNullOrWhiteSpace(issue.OriginalRequest) ? OnComputer : string.Empty;

    /// <summary>Title and text for a brief, each only when there is one.</summary>
    public static string Section(IssueContext issue)
    {
        var sb = new StringBuilder();
        if (TitleOf(issue) is { Length: > 0 } title) sb.Append("**").Append(WireText.CutTitle(title, 256)).Append("**\n\n");
        if (TextOf(issue) is { Length: > 0 } text) sb.Append(WireText.Shorten(text, 4_000)).Append("\n\n");
        return sb.ToString();
    }
}
