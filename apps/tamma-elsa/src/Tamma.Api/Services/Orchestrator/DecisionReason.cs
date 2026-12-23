using Tamma.Api.Services.Compliance;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// The short reason of an Orchestrator decision, as it is saved with the request it decided (<c>channel_outbox</c>) and shown
/// to people who may see that request's document or issue. It does not depend on the transcript setting.
/// </summary>
public static class DecisionReason
{
    public const int MaxLength = 2000;

    /// <summary>What people read when a decision has no saved reason.</summary>
    public const string NotSaved = "No reason was saved for this decision.";

    /// <summary>
    /// The id of the Orchestrator's decision an event is about (<c>decisionId</c>: the id of the request's row), or null when
    /// it is about none. An event that names only the turn's transcript is an Orchestrator's too; it has no saved reason.
    /// </summary>
    public static string? IdIn(Func<string, string?> field) => field("decisionId") ?? field("transcript");

    /// <summary>The reason without secrets and personal data (the transcripts' rules), at most <see cref="MaxLength"/> characters.</summary>
    public static string? ToSave(string? reasoning)
    {
        if (string.IsNullOrWhiteSpace(reasoning)) return null;
        // The database refuses a null character, and half a character at the cut.
        var text = TranscriptMasker.Mask(reasoning)!.Replace("\0", "").Trim();
        if (text.Length > MaxLength)
            text = text[..(char.IsHighSurrogate(text[MaxLength - 2]) ? MaxLength - 2 : MaxLength - 1)] + "…";
        return text.Length == 0 ? null : text;
    }
}
