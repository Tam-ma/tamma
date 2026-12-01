namespace Tamma.Core.Requirements;

/// <summary>
/// A hidden marker appended to every issue comment Tamma posts through the git mediation
/// seam. The issue-comment webhook ignores marked comments, so Tamma's own comments can never
/// be read back as a person's answer — on every platform, including ones whose webhooks do not
/// flag bot accounts.
/// </summary>
public static class TammaCommentMarker
{
    /// <summary>The marker. An HTML comment, so platforms do not render it.</summary>
    public const string Value = "<!-- tamma:bot-comment -->";

    /// <summary>Returns <paramref name="body"/> with the marker appended (once).</summary>
    public static string Append(string? body)
    {
        var text = body ?? string.Empty;
        return IsMarked(text) ? text : $"{text}\n\n{Value}";
    }

    /// <summary>
    /// Marks a clarification round on the issue: the questions comment and the hand-off
    /// comment. Answers are the people's comments after the latest such Tamma comment, so a
    /// re-queued cycle can read replies that arrived while no wait was listening.
    /// </summary>
    public const string ClarifyAnchor = "<!-- tamma:clarify-round -->";

    /// <summary>Returns <paramref name="body"/> with the clarify anchor appended (once).</summary>
    public static string AppendClarifyAnchor(string? body)
    {
        var text = body ?? string.Empty;
        return IsClarifyAnchor(text) ? text : $"{text}\n\n{ClarifyAnchor}";
    }

    /// <summary>Whether <paramref name="body"/> carries the clarify anchor.</summary>
    public static bool IsClarifyAnchor(string? body)
        => !string.IsNullOrEmpty(body) && body.Contains(ClarifyAnchor, StringComparison.Ordinal);

    /// <summary>Whether <paramref name="body"/> carries the marker.</summary>
    public static bool IsMarked(string? body)
        => !string.IsNullOrEmpty(body) && body.Contains(Value, StringComparison.Ordinal);
}
