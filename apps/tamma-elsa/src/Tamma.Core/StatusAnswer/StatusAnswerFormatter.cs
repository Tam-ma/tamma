using System.Globalization;
using System.Text;
using Tamma.Core.Redaction;

namespace Tamma.Core.StatusAnswer;

/// <summary>
/// Step 4 (<c>answer</c>, <c>orchestrator</c>) deterministic formatter.
/// Builds a structured main-chat reply with:
/// <list type="bullet">
///   <item><b>Done</b> — completed / decided items with their full link.</item>
///   <item><b>Waiting (and on whom)</b> — pending / blocked / stopped items naming who they wait on.</item>
///   <item><b>What comes next</b> — running and planned items, and what the waiting items need.</item>
///   <item><b>Other activity</b> — records whose state says none of these.</item>
///   <item><b>Stale artifacts flagged</b> — every stale PR body / doc label detected in <c>reconcile</c>.</item>
///   <item>Last lines: how many items were left out, and which sources were not read.</item>
/// </list>
/// A question about one section (<see cref="StatusClassification.Focus"/>) gets that section. An
/// Arabic question gets Arabic headings. When nothing matches, the reply says "not found in X, Y".
/// Text from records is redacted, capped and stripped of control and direction characters.
/// </summary>
public static class StatusAnswerFormatter
{
    /// <summary>What the claim check looks for in a "nothing found" claim.</summary>
    internal const string NotFoundIn = "not found in";
    internal const string NotFoundInArabic = "غير موجود في";

    private static readonly string[] Sections = ["done", "waiting", "next", "other"];

    public static StatusAnswerDraft BuildDraft(
        Guid runId,
        StatusClassification classification,
        ReconcileResult reconciliation)
    {
        ArgumentNullException.ThrowIfNull(classification);
        ArgumentNullException.ThrowIfNull(reconciliation);

        var ar = classification.Arabic;
        var broad = !StatusSubjectMatcher.NamesSubject(classification);
        // "Why did the run stop?" may well be answered by "it was cancelled".
        bool AsksWhyItEnded(ReconciledFact f) =>
            classification.Intent == StatusQuestionIntent.RunStopReason && !classification.FailedOnly
            && StatusAnswerReconciler.HasEnded(f.WinningSource.State);
        var wanted = reconciliation.Facts
            .Where(f => classification.Focus is null || f.Section == classification.Focus || AsksWhyItEnded(f))
            .Where(f => !classification.FailedOnly || StatusAnswerReconciler.HasFailed(f.WinningSource.State))
            .Where(f => !broad || !StatusAnswerReconciler.HasEnded(f.WinningSource.State) || AsksWhyItEnded(f))
            .ToList();

        var claims = new List<StatusClaim>();
        var notes = new List<string>();
        if (wanted.Count == 0)
        {
            claims.Add(NothingFound(classification, reconciliation.CheckedSourceKinds));
        }
        else
        {
            foreach (var section in Sections)
            {
                var facts = wanted.Where(f => f.Section == section)
                    .OrderByDescending(f => f.WinningSource.ObservedAt).ToList();
                foreach (var fact in facts.Take(StatusAnswerPolicy.MaxFactsPerSection))
                    AddFact(claims, fact, ar);
                if (facts.Count - StatusAnswerPolicy.MaxFactsPerSection is > 0 and var more)
                    notes.Add(ar ? $"و{more} أخرى في «{Heading(section, ar)}»." : $"…and {more} more under \"{Heading(section, ar)}\".");
            }
        }

        var read = reconciliation.CheckedSourceKinds;
        if (read.Contains(StatusSourceKind.EventStore))
            notes.Add(ar ? $"بُحث في أحدث {StatusAnswerPolicy.EventRows} حدث." : $"Searched the newest {StatusAnswerPolicy.EventRows} events.");
        var unread = classification.TargetSources.Where(k => !read.Contains(k)).ToList();
        if (read.Count > 0 && unread.Count > 0)
            notes.Add((ar ? "لم يُفحص: " : "Not checked: ") + Names(unread, ar) + ".");

        var draft = new StatusAnswerDraft(runId, claims, string.Empty, notes, ar);
        return draft with { RenderedReply = RenderReply(draft, reconciliation.StaleArtifacts, staleFixes: null) };
    }

    /// <summary>The sources were read and nothing matched, or (with none read) nothing is known.</summary>
    private static StatusClaim NothingFound(StatusClassification c, IReadOnlyList<StatusSourceKind> checkedKinds)
    {
        // With no source read at all, say so: "not found" would claim reads that never happened
        // (the claim check fails this answer, and the reply still tells the person plainly).
        var question = Clean(c.Question);
        string statement;
        if (checkedKinds.Count == 0)
        {
            statement = c.Arabic
                ? $"حالة «{question}» غير معروفة: تعذّرت قراءة أي مصدر مباشر."
                : $"Status for \"{question}\" is unknown: no live source could be read.";
        }
        else
        {
            var what = (c.Focus, c.Arabic) switch
            {
                ("waiting", false) => c.FailedOnly ? "Nothing has failed" : "Nothing is waiting",
                ("done", false) => "Nothing finished",
                ("next", false) => "Nothing is running or planned",
                ("waiting", true) => c.FailedOnly ? "لم يفشل شيء" : "لا شيء ينتظر",
                ("done", true) => "لم ينتهِ شيء",
                ("next", true) => "لا شيء قيد التنفيذ أو مخطط",
                _ => null,
            };
            var names = Names(checkedKinds, c.Arabic);
            statement = c.Arabic
                ? $"{(what is null ? string.Empty : what + ". ")}جواب «{question}» {NotFoundInArabic}: {names}."
                : $"{(what is null ? string.Empty : what + ". ")}Status for \"{question}\" was {NotFoundIn} {names}.";
        }
        return new StatusClaim("next", statement, SourceId: null, SourceLink: null, IsUnknownNotFound: true, CheckedWhenUnknown: checkedKinds);
    }

    private static void AddFact(List<StatusClaim> claims, ReconciledFact fact, bool ar)
    {
        var src = fact.WinningSource;
        var waiting = string.IsNullOrWhiteSpace(fact.WaitingOn) ? string.Empty
            : ar ? $" (بانتظار {Clean(fact.WaitingOn)})" : $" (waiting on {Clean(fact.WaitingOn)})";
        var summary = string.IsNullOrWhiteSpace(src.Summary) ? string.Empty : $" — {Clean(src.Summary)}";
        claims.Add(new StatusClaim(
            Section: fact.Section,
            Statement: $"{Clean(src.Title)}: {State(src.State, ar)}{waiting}{summary}",
            SourceId: src.SourceId,
            SourceLink: src.Link,
            WaitingOn: fact.WaitingOn));

        // What a waiting item needs. A done item needs nothing, and a running one is already under "next".
        var next = fact.Section != "waiting" ? null : ar ? src.NextStep : fact.NextAction;
        if (!string.IsNullOrWhiteSpace(next))
            claims.Add(new StatusClaim("next", Clean(next), src.SourceId, src.Link));
    }

    /// <summary>The reply text of a draft, with the stale artifacts found and what was done about them.</summary>
    public static string RenderReply(
        StatusAnswerDraft draft,
        IReadOnlyList<StaleArtifact> staleArtifacts,
        IReadOnlyList<StaleFixRecord>? staleFixes)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(staleArtifacts);
        var ar = draft.Arabic;
        var sb = new StringBuilder();

        // "Nothing found" is one sentence, not a section.
        foreach (var c in draft.Claims.Where(c => c.IsUnknownNotFound))
            sb.Append(c.Statement).Append("\n\n");

        foreach (var section in Sections)
        {
            var claims = draft.Claims
                .Where(c => !c.IsUnknownNotFound && string.Equals(c.Section, section, StringComparison.OrdinalIgnoreCase)).ToList();
            if (claims.Count == 0) continue;
            sb.Append("**").Append(Heading(section, ar)).Append("**\n");
            foreach (var c in claims)
            {
                sb.Append("- ").Append(c.Statement);
                if (!string.IsNullOrWhiteSpace(c.SourceLink))
                    sb.Append(ar ? " (المصدر: " : " (source: ").Append(Link(c.SourceLink)).Append(')');
                sb.Append('\n');
            }
            sb.Append('\n');
        }

        if (staleArtifacts.Count > 0)
        {
            sb.Append("**").Append(ar ? "مستندات أو أوصاف طلبات دمج قديمة" : "Stale docs / PR bodies flagged").Append("**\n");
            foreach (var stale in staleArtifacts)
            {
                var fix = staleFixes?.FirstOrDefault(f =>
                    string.Equals(f.Artifact.ArtifactSourceId, stale.ArtifactSourceId, StringComparison.Ordinal));
                var fixNote = fix is not null ? $" (fix-stale: {fix.ActionTaken})" : string.Empty;
                sb.Append(ar
                    ? $"- {Clean(stale.ArtifactTitle)} ({Link(stale.ArtifactLink)}) ما زال يقول «{Clean(stale.StaleClaim)}»، والحالة الحالية `{State(stale.AuthoritativeState, ar)}` (المصدر: {Link(stale.AuthoritativeLink)}){fixNote}.\n"
                    : $"- {Clean(stale.ArtifactTitle)} ({Link(stale.ArtifactLink)}) still says \"{Clean(stale.StaleClaim)}\", superseded by live state `{Clean(stale.AuthoritativeState)}` (source: {Link(stale.AuthoritativeLink)}){fixNote}.\n");
            }
            sb.Append('\n');
        }

        foreach (var note in draft.Notes ?? Array.Empty<string>())
            sb.Append(note).Append('\n');
        return sb.ToString().Trim();
    }

    /// <summary>
    /// One line of a record's text for the reply: credential shapes redacted, capped, and without
    /// control, zero-width or direction characters, so stored text cannot reorder or hide the reply.
    /// </summary>
    public static string Clean(string? text)
    {
        var sb = new StringBuilder();
        foreach (var c in (text ?? string.Empty).Replace('\n', ' ').Replace('\r', ' '))
        {
            if (char.IsControl(c)) continue;
            if (CharUnicodeInfo.GetUnicodeCategory(c) is UnicodeCategory.Format or UnicodeCategory.LineSeparator or UnicodeCategory.ParagraphSeparator)
                continue;
            sb.Append(c);
        }
        return CredentialRedactor.Clean(sb.ToString(), StatusAnswerPolicy.MaxRecordChars).Trim();
    }

    /// <summary>A link with no character that could end it early.</summary>
    private static string Link(string link) =>
        new string(link.Trim().Where(c => !char.IsControl(c)).ToArray())
            .Replace(" ", "%20", StringComparison.Ordinal)
            .Replace("(", "%28", StringComparison.Ordinal)
            .Replace(")", "%29", StringComparison.Ordinal);

    private static string Names(IEnumerable<StatusSourceKind> kinds, bool ar) =>
        string.Join(ar ? "، " : ", ", kinds.Select(k => ar ? k.ToArabicName() : k.ToDisplayName()));

    private static string Heading(string section, bool ar) => (section, ar) switch
    {
        ("done", false) => "Done",
        ("waiting", false) => "Waiting",
        ("next", false) => "What comes next",
        (_, false) => "Other activity",
        ("done", true) => "منجز",
        ("waiting", true) => "بانتظار",
        ("next", true) => "التالي",
        (_, true) => "نشاط آخر",
    };

    private static string State(string state, bool ar) => !ar ? Clean(state) : state.Trim().ToLowerInvariant() switch
    {
        "done" or "completed" or "finished" => "مكتمل",
        "merged" => "مدموج",
        "closed" => "مغلق",
        "decided" or "approved" or "accepted" => "تمت الموافقة",
        "rejected" => "مرفوض",
        "failed" or "faulted" => "فشل",
        "stopped" => "متوقف",
        "cancelled" or "canceled" => "ملغى",
        "waiting" or "pending" or "suspended" => "بالانتظار",
        "awaiting_approval" => "بانتظار الموافقة",
        "awaiting_review" => "بانتظار المراجعة",
        "blocked" => "معطّل",
        "running" or "in_progress" => "قيد التنفيذ",
        "open" => "مفتوح",
        "draft" => "مسودة",
        _ => Clean(state),
    };
}
