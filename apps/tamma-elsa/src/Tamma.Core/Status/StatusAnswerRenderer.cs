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

    /// <summary>
    /// <see cref="Clean"/> plus a backslash before every markdown-significant character
    /// (<c>\ ` * [ ] ( ) &lt; &gt;</c>): text from a stored record is shown as text, and can never
    /// forge a link, bold run or tag in the reply. The dashboard chat un-escapes it for display.
    /// </summary>
    public static string Text(string? text)
    {
        var clean = Clean(text);
        var sb = new StringBuilder(clean.Length + 8);
        foreach (var c in clean)
        {
            if (c is '\\' or '`' or '*' or '[' or ']' or '(' or ')' or '<' or '>')
                sb.Append('\\');
            sb.Append(c);
        }
        return sb.ToString();
    }

    /// <summary>
    /// A link target safe to put inside <c>[label](target)</c>: redacted, one line, and with every
    /// character that could end or extend the target percent-encoded.
    /// </summary>
    public static string LinkTarget(string? link)
    {
        var clean = Clean(link);
        var sb = new StringBuilder(clean.Length);
        foreach (var c in clean)
        {
            switch (c)
            {
                case ' ': sb.Append("%20"); break;
                case '(': sb.Append("%28"); break;
                case ')': sb.Append("%29"); break;
                case '<': sb.Append("%3C"); break;
                case '>': sb.Append("%3E"); break;
                case '\\': sb.Append("%5C"); break;
                case '[': sb.Append("%5B"); break;
                case ']': sb.Append("%5D"); break;
                default: sb.Append(c); break;
            }
        }
        return sb.ToString();
    }

    private static string Link(string label, string? target) => $"[{label}]({LinkTarget(target)})";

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
            footer.Append('\n').Append(Text(note));

        if (done.Count == 0 && waiting.Count == 0 && next.Count == 0 && other.Count == 0)
        {
            // Nothing read means nothing known: never say "nothing is waiting" from no records.
            if (reconciled.SourcesChecked.Count == 0)
                return $"Could not read this workspace's records, so there is no status for \"{Text(question)}\" yet.{footer}";

            var checkedList = string.Join(", ", reconciled.SourcesChecked);
            var what = reconciled.Focus switch
            {
                ClaimBucket.Waiting when reconciled.FailedOnly => "Nothing has failed",
                ClaimBucket.Waiting => "Nothing is waiting",
                ClaimBucket.Done => "Nothing finished",
                ClaimBucket.Next => "Nothing queued",
                _ => "No matching events, decisions, runs, or tasks",
            };
            return $"Not found in {checkedList} for \"{Text(question)}\". {what} in this workspace's records.{footer}";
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
                    sb.Append("- ").Append(Text(c.Statement))
                        .Append(" \\[waiting on: ").Append(Text(c.WaitingOn ?? "not recorded")).Append("\\] (")
                        .Append(Link("source", c.SourceLink)).Append(")\n");
                }
                else
                {
                    sb.Append("- ").Append(Text(c.Statement)).Append(" (").Append(Link("source", c.SourceLink)).Append(")\n");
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
                sb.Append("- ").Append(Link("stale source", s.StaleLink)).Append(" — ").Append(Link("live source", s.LiveLink))
                    .Append(" shows \\`").Append(Text(s.LiveState)).Append("\\` (stale: ").Append(Text(s.StaleClaim)).Append(")\n");
            }
        }

        sb.Append(footer);
        return sb.ToString().TrimEnd();
    }
}
