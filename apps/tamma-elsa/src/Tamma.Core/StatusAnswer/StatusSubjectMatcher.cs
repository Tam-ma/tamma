using System.Globalization;
using System.Text;

namespace Tamma.Core.StatusAnswer;

/// <summary>
/// Which records are about the thing the question names. Records are grouped by subject: a subject
/// is kept, with all its records, when any one of them names the thing. So a run whose start names
/// "D15" and whose completion carries only the run id is reported by its completion.
/// </summary>
public static class StatusSubjectMatcher
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "is", "are", "was", "were", "has", "have", "did", "do", "does", "what", "whats", "who", "whos", "why",
        "where", "when", "which", "how", "hows", "the", "a", "an", "on", "me", "us", "we", "it", "of",
        "for", "to", "in", "into", "in", "at", "by", "and", "or", "with", "from", "about", "this", "that", "there",
        "yet", "now", "our", "my", "you", "your", "be", "been", "done", "status", "waiting", "decided",
        "decide", "stop", "stopped", "next", "still", "any", "anything", "everything", "open",
        "pending", "run", "runs", "running", "workflow", "workflows", "plans", "plan", "project", "projects",
        "going", "coming", "along", "comes", "come", "update", "report", "stand", "blocked", "blockers", "finished",
        "finish", "complete", "completed", "merged", "merge", "approved", "approve", "landed", "green", "red", "fail",
        "failed", "failing", "pass", "passed", "passing", "checks", "check", "decision", "decisions", "approval",
        "approvals", "review", "reviews", "ready", "updates", "happened", "happening", "doing", "agents", "agent",
        "tasks", "task", "build", "builds", "broken", "stuck", "paused", "suspended", "cancelled", "closed", "shipped",
        "released", "deployed", "progress", "attention", "needs", "need", "left", "give", "show", "tell", "current",
        "live", "quick", "please", "far", "already", "today", "then", "here", "main", "new", "news", "pull", "request",
        "issue", "issues", "ticket", "tickets", "story", "stories", "epic", "epics", "work",
        // Arabic question and status words: "ما حالة المشروع؟" names no subject.
        "ما", "ماذا", "هل", "هي", "هو", "حالة", "الحالة", "وضع", "الوضع", "المشروع", "للمشروع", "العمل", "أين",
        "اين", "وين", "وصلنا", "الذي", "ينتظر", "المنتظر", "ينتظرني", "التالي", "بعد", "تم", "انتهى",
        "انتهت", "في", "على", "من", "إلى", "الى", "عن", "هذا", "هذه", "الآن", "الان", "حتى", "كل", "شيء",
        "لنا", "لي", "نحن", "المهام", "المهمة", "القرارات", "القرار", "فضلك", "دمج", "الطلب", "التشغيل", "البناء",
        "المراجعة", "الخطة", "النشر", "القصة", "القصص", "الملحمة", "التذكرة", "رجاء", "حاليا",
    };

    /// <summary>The words that name a subject: three letters or more, or an id with a digit. Empty for a broad question.</summary>
    public static IReadOnlyList<string> Tokens(string question)
    {
        var lower = StatusQuestionRouter.StripArabicMarks((question ?? string.Empty).ToLowerInvariant())
            .Replace('’', '\'').Replace('‘', '\'').Replace("'s", string.Empty, StringComparison.Ordinal);
        var tokens = new List<string>();
        foreach (var raw in Words(lower))
        {
            if (raw.Contains('/')) continue; // a repository: matched by name, not by its parts
            var tok = raw.Trim('-', '_', '#', '.');
            var keep = tok.Length >= 3 || (tok.Length >= 2 && tok.Any(char.IsAsciiDigit));
            if (keep && !StopWords.Contains(tok) && !tokens.Contains(tok))
                tokens.Add(tok);
        }
        return tokens;
    }

    /// <summary>Whether the question names something (a PR, an issue, a run, a repository or another word).</summary>
    public static bool NamesSubject(StatusClassification c) =>
        NamesId(c) || !string.IsNullOrWhiteSpace(c.Repository) || c.SubjectTokens is { Count: > 0 };

    private static bool NamesId(StatusClassification c) =>
        c.PullRequestNumber is not null || !string.IsNullOrWhiteSpace(c.IssueId) || !string.IsNullOrWhiteSpace(c.WorkflowInstanceId);

    /// <summary>The records about the question's subject; all of them for a broad question.</summary>
    /// <param name="records">What was read.</param>
    /// <param name="classification">What the question names.</param>
    /// <param name="extraText">More text a record was made from (its event's tags and data), or null.</param>
    public static IReadOnlyList<StatusSourceRecord> Filter(
        IReadOnlyList<StatusSourceRecord> records, StatusClassification classification, Func<StatusSourceRecord, string?>? extraText = null)
    {
        ArgumentNullException.ThrowIfNull(records);
        ArgumentNullException.ThrowIfNull(classification);
        if (!NamesSubject(classification)) return records;
        return records
            // Another repository's record never speaks for the one named, whatever subject it shares.
            .Where(r => SameRepository(r, classification))
            .GroupBy(r => r.SubjectKey, StringComparer.OrdinalIgnoreCase)
            .Where(g => g.Any(r => Matches(r, classification, extraText?.Invoke(r))))
            .SelectMany(g => g)
            .ToList();
    }

    private static bool SameRepository(StatusSourceRecord r, StatusClassification c) =>
        string.IsNullOrWhiteSpace(c.Repository) || string.IsNullOrWhiteSpace(r.Repository)
        || string.Equals(c.Repository, r.Repository, StringComparison.OrdinalIgnoreCase);

    private static bool Matches(StatusSourceRecord r, StatusClassification c, string? extra)
    {
        var text = $"{r.SourceId} {r.SubjectKey} {r.Title} {r.Summary} {extra}".ToLowerInvariant();
        if (NamesId(c))
        {
            if (c.PullRequestNumber is { } pr && (r.PullRequestNumber == pr || NamesNumber(text, pr))) return true;
            if (c.WorkflowInstanceId is { Length: > 0 } wf && StatusQuestionRouter.ContainsWord(text, wf.ToLowerInvariant())) return true;
            if (c.IssueId is not { Length: > 0 } issue) return false;
            if (SameIssue(issue, r.IssueId)) return true;
            return NumberOf(issue) is { } n
                ? (c.PullRequestNumber is null && r.PullRequestNumber == n) || NamesNumber(text, n)
                : StatusQuestionRouter.ContainsWord(text, issue.ToLowerInvariant());
        }
        if (c.SubjectTokens is { Count: > 0 } tokens)
            return tokens.Any(t => StatusQuestionRouter.ContainsWord(text, t));
        return !string.IsNullOrWhiteSpace(r.Repository) || StatusQuestionRouter.ContainsWord(text, c.Repository!.ToLowerInvariant());
    }

    /// <summary><c>#12</c>, <c>acme/shop#12</c> and <c>12</c> are the same issue; <c>#12</c> and <c>#2</c> are not.</summary>
    internal static bool SameIssue(string a, string? b)
    {
        if (string.IsNullOrWhiteSpace(b)) return false;
        if (string.Equals(a.Trim(), b.Trim(), StringComparison.OrdinalIgnoreCase)) return true;
        if (NumberOf(a) is not { } x || NumberOf(b) is not { } y || x != y) return false;
        var (repoA, repoB) = (RepoOf(a), RepoOf(b));
        return repoA.Length == 0 || repoB.Length == 0 || string.Equals(repoA, repoB, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>The number of <c>#12</c>, <c>acme/shop#12</c> or <c>12</c>; null for a tracker key.</summary>
    public static int? NumberOf(string issue)
    {
        var s = issue.Trim();
        var hash = s.LastIndexOf('#');
        return int.TryParse(hash >= 0 ? s[(hash + 1)..] : s, NumberStyles.None, CultureInfo.InvariantCulture, out var n) && n > 0 ? n : null;
    }

    private static string RepoOf(string issue) => issue.LastIndexOf('#') is > 0 and var at ? issue[..at].Trim() : string.Empty;

    private static bool NamesNumber(string text, int number)
    {
        var needle = "#" + number.ToString(CultureInfo.InvariantCulture);
        for (var at = text.IndexOf(needle, StringComparison.Ordinal); at >= 0; at = text.IndexOf(needle, at + 1, StringComparison.Ordinal))
            if (at + needle.Length == text.Length || !char.IsLetterOrDigit(text[at + needle.Length]))
                return true;
        return false;
    }

    private static IEnumerable<string> Words(string lower)
    {
        var sb = new StringBuilder();
        foreach (var c in lower)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '#' or '/' or '.')
                sb.Append(c);
            else if (sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
        }
        if (sb.Length > 0) yield return sb.ToString();
    }
}
