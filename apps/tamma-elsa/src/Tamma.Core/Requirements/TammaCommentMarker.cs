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

    /// <summary>Whether <paramref name="body"/> carries the marker.</summary>
    public static bool IsMarked(string? body)
        => !string.IsNullOrEmpty(body) && body.Contains(Value, StringComparison.Ordinal);
}
