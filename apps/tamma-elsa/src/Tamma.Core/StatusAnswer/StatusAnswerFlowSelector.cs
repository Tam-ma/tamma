using System.Globalization;
using System.Text.RegularExpressions;

namespace Tamma.Core.StatusAnswer;

/// <summary>
/// Story D15-26 Part A — deterministic flow-selection rule and Step 1 (<c>classify</c>)
/// classifier for <c>status-answer</c>.
///
/// <para>Any status-shaped question asked by a person over SaaS WebSocket chat
/// (e.g., <em>"is X done?"</em>, <em>"what's waiting on me?"</em>, <em>"did we decide Y?"</em>,
/// <em>"why did the run stop?"</em>) MUST route to <c>status-answer</c>, never to a direct
/// orchestrator answer from memory or stale PR bodies.</para>
/// </summary>
public static partial class StatusAnswerFlowSelector
{
    // Imperative work/action commands that are NOT status-shaped questions.
    [GeneratedRegex(
        @"^\s*(?:please\s+)?(?:implement|build|create|write|fix|refactor|deploy|merge|delete|remove|close|open|start|run|dispatch|trigger|summarize|summarise|explain|design|plan|triage|review|approve|reject|cancel|stop|reply|answer|show\s+me\s+the\s+secret)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex ImperativeCommandRegex();

    // A request for work anywhere in the message ("..., can you fix them?", "take a look",
    // "is there a way to ..."): the person wants something done, not a status read.
    [GeneratedRegex(
        @"\b(?:(?:can|could|would|will)\s+you\s+(?:please\s+)?(?:fix|add|write|implement|build|create|close|open|run|change|update|make|refactor|delete|remove|merge|deploy|start|review|look|retry|rerun|restart|cancel|stop|approve|reject|move|rename|redo|try)\b|"
        + @"take\s+a\s+look\b|have\s+a\s+look\b|is\s+there\s+(?:a|any)\s+way\b|how\s+(?:do|can|should|would)\s+(?:i|we|you)\b|"
        + @"(?:,|\band\b|\bthen\b)\s*(?:please\s+)?(?:fix|add|write|implement|build|create|close|open|run|merge|deploy|review|refactor|delete|remove)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WorkRequestRegex();

    // The question shape: a trailing '?', or a status question word opening the message.
    [GeneratedRegex(
        @"(?:\?\s*$|^\s*(?:is|are|was|were|has|have|did|does|do|what|what's|whats|who|who's|why|where|when|which|how's|status)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex QuestionShapeRegex();

    // A whole-message status request phrased as a command ("give me a status", "show me the status of X").
    [GeneratedRegex(
        @"^\s*(?:please\s+)?(?:give|show|tell)\s+me\s+(?:a\s+|the\s+)?(?:current\s+|live\s+|quick\s+)?status\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex StatusCommandRegex();

    // Completion / done checks ("is X done?", "has PR #42 merged?", "did #12 finish?", "are the checks passing?")
    [GeneratedRegex(
        @"\b(?:(?:is|are|was|were)\b[^?]{0,100}\b(?:done|finished|complete|completed|merged|closed|shipped|deployed|ready|live|passing|green|red|failing|failed|blocked|stuck|pending|waiting|running|stopped|paused|suspended|approved|decided|accepted|resolved)\b|"
        + @"(?:has|have)\b[^?]{0,100}\b(?:been\s+)?(?:done|finished|completed|merged|closed|shipped|deployed|approved|decided|accepted|resolved|stopped|failed|started|landed)\b|"
        + @"did\b[^?]{0,100}\b(?:finish|complete|merge|land|pass|fail|stop|ship|deploy|close|resolve)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CompletionCheckRegex();

    // Waiting / pending / blocked / inbox ("what's waiting on me?", "who are we waiting on?", "anything waiting on me?", "what needs my approval?")
    [GeneratedRegex(
        @"\b(?:what(?:'s|\s+is|\s+are)?\s+(?:currently\s+)?(?:waiting|pending|blocked|holding|stuck|needed|queued)\b|"
        + @"who(?:'s|\s+is|\s+are)?\s+(?:we\s+|it\s+|this\s+|that\s+)?waiting\s+(?:on|for)\b|"
        + @"(?:waiting|pending)\s+(?:on|for)\s+(?:me|us|approval|review|owner|human|someone|anyone)\b|"
        + @"(?:anything|everything|what)\s+(?:waiting|pending|needs?\s+(?:my|our)\s+(?:approval|review|input|answer|decision))\b|"
        + @"are\s+(?:we|there)\s+(?:any\s+)?(?:blocked|pending\s+(?:approvals?|decisions?|tasks?|reviews?))\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex WaitingOnPersonRegex();

    // Decision / approval / Lawh checks ("did we decide Y?", "what did we decide on X?", "was the ADR approved?")
    [GeneratedRegex(
        @"\b(?:did\s+(?:we|the\s+owner|they|you|[a-z]+)\s+(?:decide|approve|accept|reject|sign\s+off|answer)\b|"
        + @"what\s+(?:did\s+we\s+decide|was\s+decided|is\s+the\s+decision|decisions?\s+(?:are|were|have\s+been))\b|"
        + @"(?:have\s+we|was\s+\S+(?:\s+\S+){0,5})\s+(?:decided|approved|accepted|rejected)\b|"
        + @"\b(?:decision\s+board|lawh)\b.*\b(?:status|decided|pending|open|say|show|answer)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DecisionCheckRegex();

    // Run / workflow / CI stop & failure causes ("why did the run stop?", "what happened to workflow X?", "where is the run stuck?")
    [GeneratedRegex(
        @"\b(?:why\s+(?:did|has|is|was)\b[^?]{0,100}\b(?:stop|stopped|fail|failed|failing|halt|halted|pause|paused|suspend|suspended|stall|stalled|stuck|block|blocked|red|cancel|cancelled|canceled|error|fault|faulted)\b|"
        + @"what\s+(?:happened\s+to|stopped|blocked|broke|failed\s+in)\b|"
        + @"where\s+(?:is|did)\b[^?]{0,60}\b(?:stuck|stop|stopped|pause|paused|fail|failed|waiting)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex RunStopReasonRegex();

    // General status / progress / next steps ("status?", "what's the status of X?", "where are we on X?", "what comes next?", "status update")
    [GeneratedRegex(
        @"(?:^\s*(?:current\s+)?status\s*\??\s*$|"
        + @"\bwhat(?:'s|\s+is|\s+are)\s+(?:the\s+)?(?:current\s+|live\s+)?status\b|"
        + @"\bstatus\s+(?:of|for|on|update|check|report)\b|"
        + @"\bwhere\s+(?:are\s+we|do\s+we\s+stand)\s+(?:on|with|at)\b|"
        + @"\bhow\s+is\b[^?]{1,80}\b(?:going|progressing|looking|doing)\b|"
        + @"\bwhat(?:'s|\s+is|\s+are)?\s+(?:currently\s+)?(?:done|in\s+progress|running|active|left|remaining|next)\b|"
        + @"\bwhat\s+comes\s+next\b|"
        + @"\bgive\s+me\s+(?:a\s+|the\s+)?(?:current\s+|live\s+)?status\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex GeneralStatusRegex();

    // Entity extractors
    [GeneratedRegex(@"\b([A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+)(?:#(\d+))?\b", RegexOptions.CultureInvariant)]
    private static partial Regex RepoRefRegex();

    [GeneratedRegex(@"\b(?:pr|pull\s+request)\s*#?(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PrNumberRegex();

    [GeneratedRegex(@"\b(?:issue|ticket)\s*#?(\d+)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IssueNumberRegex();

    [GeneratedRegex(@"(?<!\w)#(\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex BareHashNumberRegex();

    [GeneratedRegex(@"\b([A-Z][A-Z0-9]{1,9}-\d+)\b", RegexOptions.CultureInvariant)]
    private static partial Regex TrackerKeyRegex();

    [GeneratedRegex(@"\b(?:wf-[A-Za-z0-9_-]+|[0-9a-fA-F]{8}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{4}-[0-9a-fA-F]{12})\b", RegexOptions.CultureInvariant)]
    private static partial Regex WorkflowIdRegex();

    private static readonly HashSet<string> NotRepositories = new(StringComparer.OrdinalIgnoreCase)
    {
        "and/or", "CI/CD", "either/or", "on/off", "yes/no", "read/write", "input/output", "client/server", "front/back",
    };

    /// <summary>
    /// Flow-selection rule: returns <c>true</c> iff <paramref name="messageText"/> is a status-shaped
    /// question that MUST route to <c>status-answer</c> rather than a direct orchestrator reply.
    /// </summary>
    public static bool IsStatusQuestion(string? messageText)
    {
        if (string.IsNullOrWhiteSpace(messageText))
            return false;

        var trimmed = messageText.Trim();
        if (trimmed.Length < 4)
            return false;

        // "give me / show me the status ..." is a status request even though it is phrased as a command.
        if (StatusCommandRegex().IsMatch(trimmed))
            return !WorkRequestRegex().IsMatch(trimmed);

        // A command ("run the tests and tell me what's next", "add a status update endpoint"), or a
        // request for work anywhere in the message, stays with the orchestrator.
        if (ImperativeCommandRegex().IsMatch(trimmed) || WorkRequestRegex().IsMatch(trimmed))
            return false;

        // Statements that describe a state ("the form is stuck") are not questions.
        if (!QuestionShapeRegex().IsMatch(trimmed))
            return false;

        return TryDetectIntent(trimmed) is not null;
    }

    /// <summary>
    /// Step 1 (<c>classify</c>, <c>orchestrator</c>): determine what the status question is about
    /// and which live sources bear on it.
    /// </summary>
    public static StatusClassification Classify(
        string question,
        string? defaultRepository = null,
        string? defaultIssueId = null,
        string? defaultWorkflowInstanceId = null)
    {
        var text = (question ?? string.Empty).Trim();
        var intent = TryDetectIntent(text) ?? StatusQuestionIntent.GeneralStatus;

        string? repository = string.IsNullOrWhiteSpace(defaultRepository) ? null : defaultRepository.Trim();
        string? issueId = string.IsNullOrWhiteSpace(defaultIssueId) ? null : defaultIssueId.Trim();
        int? prNumber = null;
        string? workflowInstanceId = string.IsNullOrWhiteSpace(defaultWorkflowInstanceId) ? null : defaultWorkflowInstanceId.Trim();
        var hints = new List<string>();

        foreach (Match m in RepoRefRegex().Matches(text))
        {
            var repo = m.Groups[1].Value;
            // Skip URL path segments like "https://..." or "http://..."
            if (repo.StartsWith("http", StringComparison.OrdinalIgnoreCase)) continue;
            if (m.Index > 0 && text[m.Index - 1] is '/' or '.' or ':') continue;
            if (NotRepositories.Contains(repo)) continue;
            if (repo.Contains(".com/", StringComparison.OrdinalIgnoreCase) || repo.Contains(".org/", StringComparison.OrdinalIgnoreCase)) continue;
            repository ??= repo;
            hints.Add(repo);
            if (m.Groups[2].Success && int.TryParse(m.Groups[2].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var num) && num > 0)
            {
                var fullRef = $"{repo}#{num}";
                issueId ??= fullRef;
                hints.Add(fullRef);
            }
        }

        var prMatch = PrNumberRegex().Match(text);
        if (prMatch.Success && int.TryParse(prMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedPr) && parsedPr > 0)
        {
            prNumber = parsedPr;
            hints.Add($"PR #{parsedPr}");
        }

        var issueMatch = IssueNumberRegex().Match(text);
        if (issueMatch.Success && int.TryParse(issueMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var parsedIssue) && parsedIssue > 0)
        {
            issueId ??= repository is not null ? $"{repository}#{parsedIssue}" : $"#{parsedIssue}";
            hints.Add($"issue #{parsedIssue}");
        }

        if (prNumber is null && issueId is null)
        {
            var bareMatch = BareHashNumberRegex().Match(text);
            if (bareMatch.Success && int.TryParse(bareMatch.Groups[1].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var bareNum) && bareNum > 0)
            {
                issueId = repository is not null ? $"{repository}#{bareNum}" : $"#{bareNum}";
                hints.Add($"#{bareNum}");
            }
        }

        foreach (Match tm in TrackerKeyRegex().Matches(text))
        {
            var key = tm.Groups[1].Value;
            issueId ??= key;
            hints.Add(key);
        }

        var wfMatch = WorkflowIdRegex().Match(text);
        if (wfMatch.Success)
        {
            workflowInstanceId ??= wfMatch.Value;
            hints.Add(wfMatch.Value);
        }

        var sources = SelectTargetSources(intent, text, repository, issueId, prNumber, workflowInstanceId);

        return new StatusClassification(
            Question: text,
            Intent: intent,
            TargetSources: sources,
            SubjectHints: hints.Distinct(StringComparer.OrdinalIgnoreCase).ToList(),
            Repository: repository,
            IssueId: issueId,
            PullRequestNumber: prNumber,
            WorkflowInstanceId: workflowInstanceId);
    }

    private static StatusQuestionIntent? TryDetectIntent(string trimmed)
    {
        if (WaitingOnPersonRegex().IsMatch(trimmed))
            return StatusQuestionIntent.WaitingOnPerson;
        if (DecisionCheckRegex().IsMatch(trimmed))
            return StatusQuestionIntent.DecisionCheck;
        if (RunStopReasonRegex().IsMatch(trimmed))
            return StatusQuestionIntent.RunStopReason;
        if (CompletionCheckRegex().IsMatch(trimmed))
            return StatusQuestionIntent.CompletionCheck;
        if (GeneralStatusRegex().IsMatch(trimmed))
            return StatusQuestionIntent.GeneralStatus;
        return null;
    }

    private static IReadOnlyList<StatusSourceKind> SelectTargetSources(
        StatusQuestionIntent intent,
        string text,
        string? repository,
        string? issueId,
        int? prNumber,
        string? workflowInstanceId)
    {
        var set = new HashSet<StatusSourceKind>
        {
            // DCB event store is always read — it is the system of record.
            StatusSourceKind.EventStore,
        };

        switch (intent)
        {
            case StatusQuestionIntent.WaitingOnPerson:
                set.Add(StatusSourceKind.DecisionBoard);
                set.Add(StatusSourceKind.ApprovalHistory);
                set.Add(StatusSourceKind.WorkflowRun);
                set.Add(StatusSourceKind.ThreadHistory);
                set.Add(StatusSourceKind.PullRequest);
                set.Add(StatusSourceKind.TrackerIssue);
                break;

            case StatusQuestionIntent.DecisionCheck:
                set.Add(StatusSourceKind.DecisionBoard);
                set.Add(StatusSourceKind.ApprovalHistory);
                set.Add(StatusSourceKind.ThreadHistory);
                set.Add(StatusSourceKind.PullRequest);
                break;

            case StatusQuestionIntent.RunStopReason:
                set.Add(StatusSourceKind.WorkflowRun);
                set.Add(StatusSourceKind.ApprovalHistory);
                set.Add(StatusSourceKind.DecisionBoard);
                set.Add(StatusSourceKind.ThreadHistory);
                set.Add(StatusSourceKind.PullRequest);
                break;

            case StatusQuestionIntent.CompletionCheck:
            case StatusQuestionIntent.GeneralStatus:
            default:
                set.Add(StatusSourceKind.DecisionBoard);
                set.Add(StatusSourceKind.WorkflowRun);
                set.Add(StatusSourceKind.ThreadHistory);
                set.Add(StatusSourceKind.PullRequest);
                set.Add(StatusSourceKind.TrackerIssue);
                set.Add(StatusSourceKind.ApprovalHistory);
                break;
        }

        if (prNumber is not null || text.Contains("pr", StringComparison.OrdinalIgnoreCase)
            || text.Contains("pull request", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ci", StringComparison.OrdinalIgnoreCase)
            || text.Contains("review", StringComparison.OrdinalIgnoreCase))
        {
            set.Add(StatusSourceKind.PullRequest);
        }

        if (issueId is not null || repository is not null
            || text.Contains("issue", StringComparison.OrdinalIgnoreCase)
            || text.Contains("story", StringComparison.OrdinalIgnoreCase)
            || text.Contains("epic", StringComparison.OrdinalIgnoreCase)
            || text.Contains("ticket", StringComparison.OrdinalIgnoreCase))
        {
            set.Add(StatusSourceKind.TrackerIssue);
        }

        if (workflowInstanceId is not null
            || text.Contains("run", StringComparison.OrdinalIgnoreCase)
            || text.Contains("workflow", StringComparison.OrdinalIgnoreCase))
        {
            set.Add(StatusSourceKind.WorkflowRun);
        }

        // Preserve canonical ordering matching D15-26 §3.2.
        return new[]
        {
            StatusSourceKind.EventStore,
            StatusSourceKind.DecisionBoard,
            StatusSourceKind.WorkflowRun,
            StatusSourceKind.ThreadHistory,
            StatusSourceKind.PullRequest,
            StatusSourceKind.TrackerIssue,
            StatusSourceKind.ApprovalHistory,
        }.Where(set.Contains).ToList();
    }
}
