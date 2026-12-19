using System.Text;

namespace Tamma.Core.Status;

/// <summary>
/// D15-26 step 1 (<c>classify</c>, port of Desktop's <c>classify_question</c>): determine the
/// subject tokens and which live sources bear on the question. Pure and deterministic.
/// </summary>
public static class StatusClassifier
{
    private static readonly HashSet<string> StopWords = new(StringComparer.Ordinal)
    {
        "is", "are", "was", "were", "has", "have", "did", "do", "does", "what", "whats", "who", "why",
        "where", "when", "which", "how", "hows", "the", "a", "an", "on", "me", "us", "we", "it", "of",
        "for", "to", "in", "at", "by", "and", "or", "with", "from", "about", "this", "that", "there",
        "yet", "now", "our", "my", "you", "your", "be", "been", "done", "status", "waiting", "decided",
        "decide", "stop", "stopped", "next", "still", "any", "anything", "everything", "open",
        "pending", "run", "running", "workflow", "plans", "plan", "project", "going", "coming", "along",
        "comes", "update", "stand", "blocked", "finished", "finish", "complete", "completed", "merged",
        "approved", "landed", "green", "red", "fail", "failed", "failing", "pass", "passed", "passing",
        "checks", "check", "decisions", "approvals", "ready", "updates", "happened", "doing", "agents",
        "agent", "tasks", "task", "build", "broken",
        // Arabic question and status words: "ما حالة المشروع؟" is a broad question.
        "ما", "ماذا", "هل", "هي", "هو", "حالة", "الحالة", "وضع", "الوضع", "المشروع", "العمل", "أين",
        "اين", "وين", "وصلنا", "الذي", "ينتظر", "المنتظر", "ينتظرني", "التالي", "بعد", "تم", "انتهى",
        "انتهت", "في", "على", "من", "إلى", "الى", "عن", "هذا", "هذه", "الآن", "الان", "حتى", "كل", "شيء",
        "لنا", "لي", "نحن", "المهام", "المهمة", "القرارات",
    };

    private static readonly string[] WaitingPhrases =
    [
        "waiting", "blocked", "blockers", "pending", "attention", "pending decisions",
        "pending approvals", "open decisions", "ينتظر", "المنتظر",
    ];

    private static readonly string[] FailureWords = ["fail", "failed", "failing", "red", "broken", "فشل", "فشلت"];

    private static readonly string[] NextPhrases =
        ["what's next", "whats next", "what is next", "what comes next", "ما التالي", "ماذا بعد"];

    public static StatusClassification Classify(string question)
    {
        var lower = (question ?? string.Empty).ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'');

        // Subject tokens: words of three letters or more, or ids with a digit (d15, #855).
        // Two-letter words such as "ci" or "ui" would match nearly every record.
        var tokens = new List<string>();
        foreach (var raw in SplitTokens(lower))
        {
            var tok = raw.Trim('-', '_', '#');
            var keep = RuneCount(tok) >= 3 || (tok.Length >= 2 && tok.Any(c => c is >= '0' and <= '9'));
            if (keep && !StopWords.Contains(tok) && !tokens.Contains(tok))
                tokens.Add(tok);
        }

        // The part of the answer asked for:
        // - Waiting (and failed-only for "fail"/"red"/"broken") only for a broad question, one with no
        //   subject tokens: "is D15 still waiting?" shows D15 whatever its state.
        // - Done for "what's done…" and Next for "what's next…", with or without subject tokens.
        // - Otherwise every part.
        var broad = tokens.Count == 0;
        var asksFailure = broad && FailureWords.Any(w => StatusQuestionRouter.ContainsWord(lower, w));
        ClaimBucket? focus;
        if (broad
            && (WaitingPhrases.Any(p => lower.Contains(p, StringComparison.Ordinal))
                || asksFailure
                || new[] { "stop", "stopped" }.Any(w => StatusQuestionRouter.ContainsWord(lower, w))))
            focus = ClaimBucket.Waiting;
        else if (new[] { "what's done", "whats done", "what is done" }.Any(p => lower.Contains(p, StringComparison.Ordinal)))
            focus = ClaimBucket.Done;
        else if (NextPhrases.Any(p => lower.Contains(p, StringComparison.Ordinal)))
            focus = ClaimBucket.Next;
        else
            focus = null;

        // Always include the core live truth sources; prioritize specific ones mentioned.
        var sources = new SortedSet<LiveSourceKind>
        {
            LiveSourceKind.EventStore,
            LiveSourceKind.DecisionBoard,
            LiveSourceKind.WorkflowRuns,
            LiveSourceKind.Approvals,
        };
        if (new[] { "pr", "prs", "pull", "ci", "merge", "merged", "checks", "build" }
                .Any(w => StatusQuestionRouter.ContainsWord(lower, w))
            || lower.Contains('#'))
            sources.Add(LiveSourceKind.PullRequests);
        if (new[] { "thread", "threads", "chat", "message", "messages", "agent", "agents" }
            .Any(w => StatusQuestionRouter.ContainsWord(lower, w)))
            sources.Add(LiveSourceKind.ThreadHistory);
        if (new[] { "issue", "issues", "story", "stories", "epic", "ticket", "tickets" }
                .Any(w => StatusQuestionRouter.ContainsWord(lower, w))
            || StatusQuestionRouter.HasWorkRef(lower))
            sources.Add(LiveSourceKind.TrackerIssues);

        // Broad status questions check every source.
        if (tokens.Count == 0
            || lower.Contains("waiting", StringComparison.Ordinal)
            || lower.Contains("status", StringComparison.Ordinal)
            || lower.Contains("where are we", StringComparison.Ordinal)
            || lower.Contains("what's done", StringComparison.Ordinal)
            || lower.Contains("what is done", StringComparison.Ordinal))
        {
            foreach (var kind in Enum.GetValues<LiveSourceKind>())
                sources.Add(kind);
        }

        return new StatusClassification
        {
            Question = (question ?? string.Empty).Trim(),
            SubjectTokens = tokens,
            SourcesToRead = sources.ToList(),
            Focus = focus,
            FailedOnly = asksFailure,
        };
    }

    /// <summary>
    /// Whether a record bears on the question: any subject token appears in it as a whole word (so
    /// "pr" never matches "project"). No tokens means a broad question: every record bears.
    /// </summary>
    public static bool MatchesSubject(IReadOnlyList<string> tokens, string text)
    {
        if (tokens.Count == 0)
            return true;
        var lower = (text ?? string.Empty).ToLowerInvariant();
        return tokens.Any(t => StatusQuestionRouter.ContainsWord(lower, t));
    }

    private static IEnumerable<string> SplitTokens(string lower)
    {
        var sb = new StringBuilder();
        foreach (var c in lower)
        {
            if (char.IsLetterOrDigit(c) || c is '-' or '_' or '#')
            {
                sb.Append(c);
            }
            else if (sb.Length > 0)
            {
                yield return sb.ToString();
                sb.Clear();
            }
        }
        if (sb.Length > 0)
            yield return sb.ToString();
    }

    private static int RuneCount(string s) => s.EnumerateRunes().Count();
}
