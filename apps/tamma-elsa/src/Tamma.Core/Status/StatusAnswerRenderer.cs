using System.Globalization;
using System.Text;
using Tamma.Core.Redaction;

namespace Tamma.Core.Status;

/// <summary>
/// D15-26 step 4 (<c>answer</c>, port of Desktop's <c>render_answer</c>): the main-chat reply with
/// explicit Done / Waiting / Next / Stale sections and a full source link on every claim. Never
/// guesses: what was not found is stated as "not found in X, Y".
/// </summary>
public static class StatusAnswerRenderer
{
    /// <summary>Most claims listed per section; the rest are counted, not dropped silently.</summary>
    public const int MaxClaimsPerSection = 12;

    /// <summary>Longest single claim line, after redaction.</summary>
    public const int MaxClaimChars = 300;

    /// <summary>
    /// Redact credential shapes, keep one line, cap the length and drop control and bidi
    /// characters: text from stored records is never echoed raw into a chat reply.
    /// </summary>
    public static string Clean(string? text) =>
        StripControlAndBidi(CredentialRedactor.Clean((text ?? string.Empty).Replace('\n', ' '), MaxClaimChars));

    /// <summary>Removes control characters and invisible/bidirectional formatting characters.</summary>
    public static string StripControlAndBidi(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (char.IsControl(c))
                continue;
            var cat = CharUnicodeInfo.GetUnicodeCategory(c);
            if (cat is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    public static string Render(ReconciledStatus reconciled, string question)
    {
        ArgumentNullException.ThrowIfNull(reconciled);

        bool Wanted(ClaimBucket b) => reconciled.Focus is null || reconciled.Focus == b;
        List<StatusClaim> Pick(ClaimBucket b) =>
            !Wanted(b)
                ? []
                : reconciled.Claims
                    .Where(c => c.Bucket == b)
                    .Where(c => !reconciled.FailedOnly
                        || c.State.Trim().ToLowerInvariant() is "failed" or "rejected")
                    .ToList();

        var done = Pick(ClaimBucket.Done);
        var waiting = Pick(ClaimBucket.Waiting);
        var next = Pick(ClaimBucket.Next);
        var other = Pick(ClaimBucket.Other);

        var footer = new StringBuilder();
        if (reconciled.SourcesUnread.Count > 0)
            footer.Append("\nCould not read: ").Append(string.Join(", ", reconciled.SourcesUnread)).Append('.');
        foreach (var note in reconciled.Notes)
            footer.Append('\n').Append(Clean(note));

        if (done.Count == 0 && waiting.Count == 0 && next.Count == 0 && other.Count == 0)
        {
            // Nothing read means nothing known: never say "nothing is waiting" from no records.
            if (reconciled.SourcesChecked.Count == 0)
                return $"Could not read this workspace's records, so there is no status for \"{Clean(question)}\" yet.{footer}";

            var checkedList = string.Join(", ", reconciled.SourcesChecked);
            var what = reconciled.Focus switch
            {
                ClaimBucket.Waiting when reconciled.FailedOnly => "Nothing has failed",
                ClaimBucket.Waiting => "Nothing is waiting",
                ClaimBucket.Done => "Nothing finished",
                ClaimBucket.Next => "Nothing queued",
                _ => "No matching events, decisions, runs, or tasks",
            };
            return $"Not found in {checkedList} for \"{Clean(question)}\". {what} in this workspace's records.{footer}";
        }

        var sb = new StringBuilder();
        sb.Append("**Live status**\n");

        void Section(string title, List<StatusClaim> claims, bool isWaiting)
        {
            if (claims.Count == 0)
                return;
            sb.Append("\n**").Append(title).Append("**\n");
            foreach (var c in claims.Take(MaxClaimsPerSection))
            {
                if (isWaiting)
                {
                    sb.Append("- ").Append(Clean(c.Statement))
                        .Append(" [waiting on: ").Append(Clean(c.WaitingOn ?? "not recorded")).Append("] (source: ")
                        .Append(Clean(c.SourceLink)).Append(")\n");
                }
                else
                {
                    sb.Append("- ").Append(Clean(c.Statement)).Append(" (source: ").Append(Clean(c.SourceLink)).Append(")\n");
                }
            }
            if (claims.Count > MaxClaimsPerSection)
                sb.Append("- …and ").Append(claims.Count - MaxClaimsPerSection).Append(" more\n");
        }

        Section("Done", done, false);
        Section("Waiting", waiting, true);
        Section("Next", next, false);
        Section("Other activity", other, false);

        if (reconciled.StaleItems.Count > 0)
        {
            sb.Append("\n**Stale docs / PR bodies flagged**\n");
            foreach (var s in reconciled.StaleItems.Take(MaxClaimsPerSection))
            {
                sb.Append("- ").Append(Clean(s.StaleLink)).Append(" — live source ").Append(Clean(s.LiveLink))
                    .Append(" shows `").Append(Clean(s.LiveState)).Append("` (stale: ").Append(Clean(s.StaleClaim)).Append(")\n");
            }
        }

        sb.Append(footer);
        return sb.ToString().TrimEnd();
    }
}
