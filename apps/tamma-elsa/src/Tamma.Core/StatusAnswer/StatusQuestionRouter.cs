using System.Text;
using System.Text.RegularExpressions;

namespace Tamma.Core.StatusAnswer;

/// <summary>
/// D15-26 flow-selection rule (port of Desktop's <c>is_status_question</c>): returns <c>true</c>
/// for status-shaped questions asked by a person, so they ALWAYS route to the
/// <c>status-answer</c> job rather than a direct model reply.
///
/// <para>A wrong route (a coding question answered from project records) costs more than a miss
/// (a status question answered by the normal turn), so when in doubt this says no. A status
/// question:</para>
/// <list type="bullet">
///   <item>is short, makes no request ("make …", "… can you fix it", "please fix …"; a trailing
///     "please" is fine), and is not about the product's status UI or about code;</item>
///   <item>has one of these shapes, matched word by word: an opening phrase ("what's waiting",
///     "why did the run fail", "where are we") followed by nothing, fillers ("yet", "on me") or
///     the work ("for D15"); "is/did/has/which/what/who &lt;work&gt; &lt;state&gt;"; "how's
///     &lt;work&gt; going?", "where is &lt;work&gt; at?", "what happened to &lt;work&gt;?"; a short whole
///     question with only fillers after it ("status?", "are we done?"); "did we decide &lt;short
///     name&gt;?";</item>
///   <item>or, in Arabic and only after every English guard, a status phrase followed by
///     nothing, fillers or the work, with no imperative, no code noun and no English word.</item>
/// </list>
/// <para>The work is a work noun ("the PR", "the project", "the pull request"; not "the
/// request") or an id (<c>D15</c>, <c>D15-26</c>, <c>#855</c>, <c>ISSUE-7</c>, <c>acme/shop#12</c>,
/// <c>wf-99</c>; not <c>s3</c>, <c>x86</c> or <c>i18n</c>).</para>
///
/// <para>Arabic is read word by word with diacritics, tatweel and invisible direction/joiner
/// controls (RLM/LRM, embeddings, overrides, isolates, BOM) stripped, so a bidi-wrapped word is
/// the same word. The text is only ever read, never executed or stored.</para>
/// </summary>
public static partial class StatusQuestionRouter
{
    /// <summary>Longest message (in words) still read as a status question.</summary>
    public const int MaxStatusQuestionWords = 24;

    private static readonly string[] Imperatives =
    [
        "fix ", "implement ", "build ", "create ", "add ", "refactor ", "delete ", "remove ", "update ",
        "write ", "merge ", "work on ", "address ", "run ", "deploy ", "make ", "change ", "show ",
        "rename ", "set ", "move ", "open ", "close ", "hide ", "display ", "please ", "please,",
        "can you ", "could you ", "would you ", "will you ", "let's ", "lets ", "i want ", "i need ",
        "we need ", "help ", "explain ", "start ", "stop ", "retry ", "restart ", "resume ", "cancel ",
        "approve ", "reject ", "review ", "test ", "check ", "draft ", "plan ", "design ", "use ",
        "put ", "turn ",
    ];

    private static readonly string[] CodeTopics =
    [
        "status code", "status bar", "status panel", "status icon", "status badge", "status field",
        "status column", "status enum", "status line", "status text", "status page", "function",
        "method", "()", "every push", "always",
    ];

    /// <summary>Requests made later in a message: it asks for work, even if it opens like a question.</summary>
    private static readonly string[] MidRequests =
    [
        "can you", "could you", "would you", "will you", "and fix", "then fix", "fix it", "fix this",
        "fix that", "and add", "and change", "and update", "and make", "and implement", "and write",
        "and remove", "and refactor", "and rename",
    ];

    /// <summary>Opening phrases (contractions spelled out) that make a status question.</summary>
    private static readonly string[] StrictOpenings =
    [
        "what is waiting", "who is waiting", "what is blocked", "anything waiting", "anything blocked",
        "is anything running", "is anything waiting", "is anything blocked", "why did the run stop",
        "why did it stop", "why is the run stopped", "why is it stopped", "why did the workflow stop",
        "why did the run fail", "why did it fail", "why did the build fail", "why is ci red",
        "why is ci failing", "is ci green", "is ci red", "is ci passing", "are the checks green",
        "are checks passing", "did the build finish", "did the build pass", "did ci pass",
        "what is the status", "what is the project status", "what is the status update",
        "status update", "project status", "where are we", "where do we stand", "any open decisions",
        "any pending decisions", "any pending approvals", "are the plans waiting", "any updates",
        "any update", "any progress", "any blockers", "what is pending", "what is left",
        "what needs my attention", "what needs attention", "what is next", "what comes next",
        "what is done", "what is running", "what is in progress", "what is failing", "what is stuck",
        "what needs my approval", "what needs my review", "what needs my decision", "what needs approval",
        "what are we waiting", "who are we waiting", "who is it waiting",
    ];

    /// <summary>"Give me the status …" asks the same as "what is the status …".</summary>
    [GeneratedRegex(@"^(?:please\s+)?(?:give|show|tell)\s+me\s+(?:(?:a|an|the)\s+)?(?:(?:current|live|quick)\s+)?status\b(?:\s+(?:update|report)\b)?",
        RegexOptions.CultureInvariant)]
    private static partial Regex StatusCommand();

    /// <summary><c>owner/repo#12</c>.</summary>
    [GeneratedRegex(@"^[a-z0-9_.-]+/[a-z0-9_.-]+#\d+$", RegexOptions.CultureInvariant)]
    private static partial Regex RepoNumber();

    /// <summary><c>owner/repo</c>.</summary>
    [GeneratedRegex(@"^[a-z0-9_.-]+/[a-z0-9_.-]+$", RegexOptions.CultureInvariant)]
    private static partial Regex RepoPath();

    /// <summary>A slash pair that is not a repository.</summary>
    private static readonly HashSet<string> NotRepos = new(StringComparer.Ordinal)
    {
        "and/or", "ci/cd", "either/or", "on/off", "yes/no", "read/write", "input/output", "client/server", "front/back",
    };

    /// <summary>States "why did/is &lt;work&gt; …" asks about.</summary>
    private static readonly HashSet<string> WhyStates = new(StringComparer.Ordinal)
    {
        "fail", "failed", "failing", "stop", "stopped", "blocked", "stuck", "paused", "pause", "red",
        "waiting", "suspended", "cancelled", "canceled",
    };

    /// <summary>Nouns naming the work ("the run", not "the run button").</summary>
    private static readonly HashSet<string> WorkNouns = new(StringComparer.Ordinal)
    {
        "review", "reviews", "deploy", "deploys", "job", "jobs", "feature", "features", "work", "run",
        "runs", "build", "builds", "ci", "pr", "prs", "story", "stories", "task", "tasks", "epic",
        "epics", "issue", "issues", "ticket", "tickets", "workflow", "workflows", "plan", "plans",
        "spec", "decision", "decisions", "release", "deployment", "sprint", "pipeline", "branch",
        "migration", "agent", "agents", "checks", "project", "projects", "approval", "approvals", "adr", "adrs",
    };

    /// <summary>State words a status question asks about (each may be several words).</summary>
    private static readonly string[] AsksState =
    [
        "done", "finished", "finish", "merged", "decided", "approved", "landed", "blocked", "waiting",
        "stopped", "stop", "paused", "running", "in progress", "still open", "ready to merge",
        "complete", "completed", "shipped", "released", "green", "red", "passing", "failing", "failed",
        "fail", "pass", "doing", "succeed", "stuck", "suspended", "pending", "closed", "cancelled", "deployed",
    ];

    /// <summary>Words that may follow a state word (or an opening) without changing what is asked.</summary>
    private static readonly HashSet<string> Fillers = new(StringComparer.Ordinal)
    {
        "yet", "now", "already", "still", "today", "so", "far", "then", "please", "ok", "right", "or",
        "not", "me", "us", "you", "them", "anyone", "someone", "whom", "main", "here",
    };

    private static readonly HashSet<string> Prepositions = new(StringComparer.Ordinal)
    {
        "on", "for", "to", "into", "in", "at", "of", "by", "with", "from",
    };

    private static readonly HashSet<string> Determiners = new(StringComparer.Ordinal)
    {
        "the", "a", "an", "this", "that", "our", "my", "your", "these", "those",
    };

    /// <summary>Words that make a subject a clause, not a noun phrase naming the work.</summary>
    private static readonly HashSet<string> ClauseWords = new(StringComparer.Ordinal)
    {
        "when", "if", "to", "does", "do", "did", "make", "get", "there", "way", "possible", "while",
        "because", "should", "would", "could", "can", "will", "i", "we", "how", "why", "what", "which",
        "who", "it",
    };

    /// <summary>Auxiliaries and adverbs around a subject ("which tasks ARE blocked").</summary>
    private static readonly HashSet<string> Aux = new(StringComparer.Ordinal)
    {
        "is", "are", "was", "were", "has", "have", "been", "being", "be", "still", "already", "all",
        "really", "finally",
    };

    private static readonly HashSet<string> OpeningWords = new(StringComparer.Ordinal)
    {
        "is", "are", "has", "have", "did", "was", "were", "which", "what", "who",
    };

    private static readonly string[] NotKeys = ["utf", "sha", "iso", "rfc", "ipv", "aes", "md", "ucs"];

    /// <summary>Whether <paramref name="text"/> is a status-shaped question (see the type docs).</summary>
    public static bool IsStatusQuestion(string? text)
    {
        var trimmed = text?.Trim();
        if (string.IsNullOrEmpty(trimmed))
            return false;

        var lower = trimmed.ToLowerInvariant().Replace('’', '\'').Replace('‘', '\'');
        if (CountWords(lower) > MaxStatusQuestionWords || lower.Contains('\n'))
            return false;

        lower = StatusCommand().Replace(lower, "what is the status");

        // Requests, even ones that mention status ("make the status panel collapsible").
        foreach (var imperative in Imperatives)
            if (lower.StartsWith(imperative, StringComparison.Ordinal))
                return false;

        // About the product's own status UI or code, not about the work.
        foreach (var topic in CodeTopics)
            if (lower.Contains(topic, StringComparison.Ordinal))
                return false;

        // A request later in the message ("…, and can you fix it").
        foreach (var request in MidRequests)
            if (ContainsWord(lower, request))
                return false;

        var words = QuestionWords(lower);
        if (words.Length == 0)
            return false;

        // "Please" asks for something unless it closes the question ("what's the status please?").
        var pleaseAt = Array.IndexOf(words, "please");
        if (pleaseAt >= 0 && pleaseAt + 1 < words.Length)
            return false;

        // Arabic, after every English guard: "ما الحالة؟ can you fix it" is a request.
        if (IsArabicStatusQuestion(lower))
            return true;

        var w = words;

        // Opening phrases, then nothing, fillers, or the work.
        foreach (var opening in StrictOpenings)
            if (StripWords(w, opening) is { } rest && TailIsAboutTheWork(rest))
                return true;

        // Short whole questions: only fillers may follow ("what's new in the release?" asks about
        // a release's contents, not the project's status).
        foreach (var whole in new[] { "status", "are we done", "what is new", "anything new", "any news" })
            if (StripWords(w, whole) is { } rest && rest.All(Fillers.Contains))
                return true;

        // Decisions are named by anything ("did we decide model-routing?"), but by a short name
        // only: not a clause ("to use rust") or a thing in another thing ("on a color for the button").
        foreach (var opening in new[] { "did we decide", "have we decided", "was it decided", "has it been decided" })
        {
            if (StripWords(w, opening) is not { } rest)
                continue;
            if (rest.Length > 0 && rest[0] is "on" or "about")
                rest = rest[1..];
            var named = rest.Where(x => !Fillers.Contains(x)).ToArray();
            if (named.Length is > 0 and <= 4
                && named.All(x => !Prepositions.Contains(x) && !ClauseWords.Contains(x)))
                return true;
        }

        // "How's D15 going?", "how is the PR coming along?"
        if (StripWords(w, "how is") is { } howRest)
        {
            foreach (var end in new[] { "going", "coming along" })
            {
                var endWords = end.Split(' ');
                var pos = FindWords(howRest, endWords);
                if (pos >= 0
                    && IsWorkSubject(howRest[..pos], itAllowed: false)
                    && TailIsAboutTheWork(howRest[(pos + endWords.Length)..]))
                    return true;
            }
        }

        // "Where is the PR for D14 at?"
        if (StripWords(w, "where is") is { } whereRest
            && whereRest.Length > 0 && whereRest[^1] == "at"
            && IsWorkSubject(whereRest[..^1], itAllowed: false))
            return true;

        // "Why did workflow wf-99 fail?", "why is D15 blocked?"
        if (w.Length > 3 && w[0] == "why" && w[1] is ("did" or "is" or "was" or "has" or "are" or "were"))
        {
            for (var k = w.Length - 1; k >= 3; k--)
                if (WhyStates.Contains(w[k]) && TailIsAboutTheWork(w[(k + 1)..]) && IsWorkSubject(w[2..k], itAllowed: false))
                    return true;
        }

        // "What happened to the run?"
        foreach (var opening in new[] { "what happened", "what is happening" })
        {
            if (StripWords(w, opening) is not { } rest)
                continue;
            if (rest.Length > 0 && rest[0] is "to" or "with" or "on" or "in")
                rest = rest[1..];
            if (IsWorkSubject(rest, itAllowed: false))
                return true;
        }

        // "Is <work> done?", "which tasks are blocked?", "did the agent finish?"
        var first = w[0];
        if (!OpeningWords.Contains(first))
            return false;

        // The state word that ends the question (the last one whose tail is fillers or work).
        var stateAt = -1;
        for (var k = w.Length - 1; k >= 1 && stateAt < 0; k--)
        {
            foreach (var stateText in AsksState)
            {
                var s = stateText.Split(' ');
                if (!StartsWith(w, k, s))
                    continue;
                var tail = w[(k + s.Length)..];
                // "Is D15 running?" asks about the work; "what is the build running on?" asks what
                // it runs on, so after "running" only fillers may follow. "What is CI running?"
                // asks what it runs, not whether it is.
                var tailOk = s.Length == 1 && s[0] == "running"
                    ? first != "what" && tail.All(Fillers.Contains)
                    : TailIsAboutTheWork(tail);
                if (tailOk)
                {
                    stateAt = k;
                    break;
                }
            }
        }
        if (stateAt < 0)
            return false;

        var itAllowed = first is "is" or "has" or "did" or "was";
        return IsWorkSubject(w[1..stateAt], itAllowed);
    }

    // ── word helpers ─────────────────────────────────────────────────────

    private static int CountWords(string lower) =>
        lower.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries).Length;

    /// <summary>
    /// The message as words, lower case, contractions spelled out ("what's" → "what is"),
    /// punctuation trimmed from each word's ends ("next.js" stays one word).
    /// </summary>
    internal static string[] QuestionWords(string lower)
    {
        var result = new List<string>();
        var raws = lower.Split(
            lower.Where(c => char.IsWhiteSpace(c) || c == ',' || c == ';').Distinct().ToArray(),
            StringSplitOptions.None);
        foreach (var raw in raws)
        {
            var word = raw.Trim('?', '!', '.', ':', '(', ')', '"', '\'', '`', '«', '»');
            if (word.Length == 0)
                continue;
            switch (word)
            {
                case "what's" or "whats": result.Add("what"); result.Add("is"); break;
                case "how's" or "hows": result.Add("how"); result.Add("is"); break;
                case "where's": result.Add("where"); result.Add("is"); break;
                case "who's": result.Add("who"); result.Add("is"); break;
                default: result.Add(word); break;
            }
        }
        return result.ToArray();
    }

    private static bool StartsWith(string[] w, int at, string[] phrase)
    {
        if (at + phrase.Length > w.Length)
            return false;
        for (var i = 0; i < phrase.Length; i++)
            if (w[at + i] != phrase[i])
                return false;
        return true;
    }

    /// <summary><paramref name="w"/> without the opening <paramref name="phrase"/>, if it opens with it.</summary>
    private static string[]? StripWords(string[] w, string phrase)
    {
        var p = phrase.Split(' ');
        return StartsWith(w, 0, p) ? w[p.Length..] : null;
    }

    private static int FindWords(string[] w, string[] needle)
    {
        for (var i = 0; i < w.Length; i++)
            if (StartsWith(w, i, needle))
                return i;
        return -1;
    }

    /// <summary>A story/epic id, an issue/PR number, or a number right after a work noun ("run 1").</summary>
    private static bool IsWorkWord(string[] w, int i)
    {
        var word = w[i];
        // "the pull request", never "the request" alone (an HTTP request is not the work).
        if (word is "request" or "requests")
            return i > 0 && w[i - 1] is "pull" or "merge" or "change";
        return WorkNouns.Contains(word)
            || HasWorkRef(word)
            || (RepoPath().IsMatch(word) && !NotRepos.Contains(word))
            || (word.All(IsAsciiDigit) && i > 0 && WorkNouns.Contains(w[i - 1]));
    }

    /// <summary>
    /// What may follow a state word or an opening: nothing, fillers, or more of the work ("on
    /// me", "for D15", "into the release branch"). Anything else ("on port 8080", "in rust", "to
    /// compile") makes it a question about something else.
    /// </summary>
    private static bool TailIsAboutTheWork(string[] tail)
    {
        // "to" leads to the work ("merged to main", "assigned to me"), never to a verb: "how is the
        // build going to run?" asks about a design, not the work's status.
        for (var i = 0; i < tail.Length; i++)
        {
            if (tail[i] == "to" && i + 1 < tail.Length)
            {
                var next = tail[i + 1];
                if (!Fillers.Contains(next) && !Determiners.Contains(next) && !HasWorkRef(next))
                    return false;
            }
        }
        for (var i = 0; i < tail.Length; i++)
        {
            var x = tail[i];
            if (!(Fillers.Contains(x) || Prepositions.Contains(x) || Determiners.Contains(x) || IsWorkWord(tail, i)))
                return false;
        }
        return true;
    }

    /// <summary>
    /// Whether <paramref name="subject"/> names the work: a short noun phrase whose last word is a
    /// work noun or id ("the PR for D15": every part's last word), or "it"/"anything" alone when
    /// <paramref name="itAllowed"/>.
    /// </summary>
    private static bool IsWorkSubject(string[] subject, bool itAllowed)
    {
        var start = 0;
        var end = subject.Length;
        while (start < end && (Aux.Contains(subject[start]) || Determiners.Contains(subject[start])))
            start++;
        while (end > start && Aux.Contains(subject[end - 1]))
            end--;
        var s = subject[start..end];

        if (s.Length == 1 && s[0] is "it" or "anything" or "everything")
            return itAllowed;
        if (s.Length == 0 || s.Length > 6 || s.Any(ClauseWords.Contains))
            return false;

        // Each part ("the PR" / "D15" in "the PR for D15") ends on the work.
        var partStart = 0;
        for (var i = 0; i <= s.Length; i++)
        {
            if (i == s.Length || Prepositions.Contains(s[i]))
            {
                var len = i - partStart;
                if (len <= 0)
                    return false;
                if (!IsWorkWord(s, partStart + len - 1))
                    return false;
                partStart = i + 1;
            }
        }
        return true;
    }

    // ── Arabic ───────────────────────────────────────────────────────────

    private static readonly string[] ArabicPhrases =
    [
        "ما الحالة", "ما هي الحالة", "وين وصلنا", "أين وصلنا", "اين وصلنا", "ماذا ينتظر",
        "ما الذي ينتظر", "ما المنتظر", "هل انتهى", "هل انتهت",
    ];

    private static readonly string[] ArabicNeedWork = ["ما حالة", "ما هي حالة", "ما التالي", "هل تم", "ماذا بعد"];

    private static readonly string[] ArabicWork =
    [
        "المشروع", "العمل", "المهمة", "المهام", "التشغيل", "البناء", "القصة", "القصص", "المراجعة",
        "القرار", "القرارات", "الخطة", "الميزة", "الإصدار", "النشر", "الدمج", "الفرع", "الوكيل",
        "الوكلاء", "الاختبارات", "الملحمة", "التذكرة",
    ];

    /// <summary>Words that may follow a phrase without changing what is asked.</summary>
    private static readonly HashSet<string> ArabicFillers = new(StringComparer.Ordinal)
    {
        "من", "فضلك", "رجاء", "لو", "سمحت", "الآن", "الان", "حاليا", "حتى", "لي", "لنا", "في", "على",
        "عن", "مع", "إلى", "الى", "يا", "هنا",
    };

    /// <summary>Imperatives and requests ("من فضلك" alone is only politeness).</summary>
    private static readonly HashSet<string> ArabicRequests = new(StringComparer.Ordinal)
    {
        "اكتب", "اشرح", "احذف", "امسح", "غير", "عدل", "حدث", "شغل", "ساعدني", "أنشئ", "انشئ", "أصلح",
        "اصلح", "أضف", "اضف", "نفذ", "افتح", "أغلق", "اغلق", "انقل", "أعد", "اعد", "استخدم", "اجعل",
        "ابن", "ابحث", "راجع", "اختبر", "أوقف", "اوقف", "ألغ", "الغ", "وضح", "أرني", "ارني", "أريد",
        "اريد", "أضيف", "اضيف", "يمكنك", "نحتاج",
    };

    /// <summary>Code, not work: "ما حالة المتغير في الدالة؟" is a programming question.</summary>
    private static readonly string[] ArabicCode =
    [
        "متغير", "متغيرات", "دالة", "دوال", "تسلسل", "ملف", "كود", "شيفرة", "زر", "مستخدم", "مصفوفة",
        "خادم", "صفحة", "كائن", "مكون", "قائمة",
    ];

    /// <summary>
    /// Arabic status questions, read word by word with diacritics ignored. Like English, the
    /// message opens with a status phrase and what follows is nothing, fillers or the work;
    /// "ما حالة", "ما التالي", "هل تم" and "ماذا بعد" also need the work. An imperative, a code noun
    /// or any Latin word that is not an id makes it something else. Proclitics (و, ف, ب, ل, لل,
    /// ال) are stripped before nouns are compared.
    /// </summary>
    internal static bool IsArabicStatusQuestion(string lower)
    {
        var plain = StripArabicMarks(lower);
        var words = plain.Split(
            plain.Where(c => char.IsWhiteSpace(c) || c is '؟' or '?' or '،' or ',' or '.' or '!' or '؛' or ';' or ':')
                .Distinct().ToArray(),
            StringSplitOptions.RemoveEmptyEntries);

        if (!words.Any(w => w.Any(IsArabicLetter)))
            return false;

        // A Latin word is fine only as an id ("ما حالة D15؟"), never as English ("… fix it").
        if (words.Any(w => w.Any(IsAsciiAlpha) && !HasWorkRef(w)))
            return false;

        if (words.Any(w => ArabicRequests.Contains(w) || InSet(w, ArabicCode)))
            return false;

        bool IsWork(string[] tail, int i)
        {
            var w = tail[i];
            return InSet(w, ArabicWork)
                || HasWorkRef(w)
                || (w.All(IsAsciiDigit) && i > 0 && InSet(tail[i - 1], ArabicWork))
                // "الطلب" alone is any request or order; after "دمج"/"سحب" it is the pull request.
                || (InSet(w, ["الطلب"]) && i > 0 && InSet(tail[i - 1], ["دمج", "سحب"]));
        }

        bool TailOk(string[] tail)
        {
            for (var i = 0; i < tail.Length; i++)
                if (!(ArabicFillers.Contains(tail[i]) || IsWork(tail, i)))
                    return false;
            return true;
        }

        bool HasWork(string[] tail)
        {
            for (var i = 0; i < tail.Length; i++)
                if (IsWork(tail, i))
                    return true;
            return false;
        }

        foreach (var phrase in ArabicPhrases)
            if (StripWords(words, phrase) is { } tail && TailOk(tail))
                return true;
        foreach (var phrase in ArabicNeedWork)
            if (StripWords(words, phrase) is { } tail && TailOk(tail) && HasWork(tail))
                return true;
        return false;
    }

    /// <summary>
    /// Arabic diacritics (fatha … sukun, shadda), the tatweel and invisible direction or joiner
    /// marks do not change the word.
    /// </summary>
    internal static string StripArabicMarks(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var c in text)
        {
            if (c is >= 'ً' and <= 'ْ'
                || c == 'ـ'
                || c is '؜'
                || c is >= '​' and <= '‏'
                || c is >= '‪' and <= '‮'
                || c is >= '⁦' and <= '⁩'
                || c == '﻿')
                continue;
            sb.Append(c);
        }
        return sb.ToString();
    }

    private static bool InSet(string word, string[] set)
    {
        var stems = ArabicStems(word);
        foreach (var entry in set)
        {
            var entryStems = ArabicStems(entry);
            foreach (var stem in stems)
                if (stem.Length > 0 && entryStems.Contains(stem))
                    return true;
        }
        return false;
    }

    /// <summary>
    /// A word and its forms without proclitics: "وللمشروع" → "مشروع", "المشروع" → "مشروع". The
    /// word's own form is kept too, so a word that starts with ب or ل is still itself.
    /// </summary>
    internal static List<string> ArabicStems(string word)
    {
        var forms = new List<string> { word };
        foreach (var conj in new[] { "و", "ف" })
            if (word.StartsWith(conj, StringComparison.Ordinal) && word[conj.Length..].Length >= 3)
                forms.Add(word[conj.Length..]);

        var result = new List<string>(forms);
        foreach (var form in forms)
            foreach (var prefix in new[] { "بال", "كال", "لل", "ال", "ب", "ل", "ك" })
                if (form.StartsWith(prefix, StringComparison.Ordinal) && form[prefix.Length..].Length >= 2)
                    result.Add(form[prefix.Length..]);
        return result;
    }

    /// <summary>Whether the text has an Arabic word.</summary>
    internal static bool IsArabic(string? text) => text?.Any(IsArabicLetter) == true;

    private static bool IsArabicLetter(char c) => c is >= 'ء' and <= 'ي';
    private static bool IsAsciiAlpha(char c) => c is >= 'a' and <= 'z' or >= 'A' and <= 'Z';
    private static bool IsAsciiDigit(char c) => c is >= '0' and <= '9';

    // ── ids and whole-word matching (shared with the classifier) ─────────

    /// <summary>
    /// An id naming the work: a story or epic (<c>d15</c>, <c>d15-26</c>), an issue or PR number
    /// (<c>#855</c>), or a tracker key (<c>issue-7</c>, <c>abc-123</c>). Not any letter with
    /// digits: <c>s3</c>, <c>x86</c>, <c>m1</c>, <c>k8s</c>, <c>h100</c> and <c>i18n</c> are
    /// things, not work.
    /// </summary>
    internal static bool HasWorkRef(string text)
    {
        var lower = text.ToLowerInvariant();
        if (RepoNumber().IsMatch(lower))
            return true;
        var tokens = lower.Split(
            lower.Where(c => !char.IsLetterOrDigit(c) && c != '-' && c != '#').Distinct().ToArray(),
            StringSplitOptions.None);
        foreach (var raw in tokens)
        {
            var tok = raw.Trim('-');
            if (tok.StartsWith('#'))
            {
                var n = tok[1..];
                if (n.Length > 0 && n.All(IsAsciiDigit))
                    return true;
                continue;
            }

            if ((tok.StartsWith("wf-", StringComparison.Ordinal) && tok.Length > 3) || Guid.TryParseExact(tok, "D", out _))
                return true;

            static bool DigitsParts(string s) =>
                s.Length > 0 && s.Split('-').All(p => p.Length > 0 && p.All(IsAsciiDigit));

            if (tok.StartsWith('d') && DigitsParts(tok[1..]))
                return true;

            var dash = tok.IndexOf('-');
            if (dash >= 0)
            {
                var key = tok[..dash];
                var num = tok[(dash + 1)..];
                if (key.Length is >= 2 and <= 10
                    && key.All(c => c is >= 'a' and <= 'z')
                    && !NotKeys.Contains(key)
                    && DigitsParts(num))
                    return true;
            }
        }
        return false;
    }

    internal static bool ContainsWord(string haystack, string needle)
    {
        if (needle.Length == 0)
            return false;
        var start = 0;
        while (start < haystack.Length)
        {
            var idx = haystack.IndexOf(needle, start, StringComparison.Ordinal);
            if (idx < 0)
                return false;
            start = idx + 1;
            var beforeOk = idx == 0 || !IsWordChar(haystack[idx - 1]);
            var after = idx + needle.Length;
            var afterOk = after >= haystack.Length || !IsWordChar(haystack[after]);
            if (beforeOk && afterOk)
                return true;
        }
        return false;
    }

    private static bool IsWordChar(char c) => char.IsLetterOrDigit(c) || c == '_';
}
