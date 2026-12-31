using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Elsa.Extensions;
using Elsa.Workflows;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// A deferral of review findings (known issue or tech debt) and whether its tracker issue was
/// filed. Kept in the flow's state from the decision until the run finishes. Holds ids, closed
/// values and the issue text the cell built from them (already redacted); never review text.
/// </summary>
public sealed record DesktopFiling
{
    /// <summary><c>known_issue</c> | <c>tech_debt</c>.</summary>
    public required string Kind { get; init; }

    /// <summary><c>backlog</c> | <c>fix_next</c>.</summary>
    public required string When { get; init; }

    /// <summary><c>orchestrator</c> | <c>person</c>.</summary>
    public required string By { get; init; }

    public string? Priority { get; init; }
    public IReadOnlyList<string> FindingIds { get; init; } = Array.Empty<string>();
    public required string Title { get; init; }
    public required string Body { get; init; }
    public IReadOnlyList<string> Labels { get; init; } = Array.Empty<string>();

    /// <summary><c>pending</c> (the file_issue step is out) | <c>filed</c> | <c>not_filed</c>.</summary>
    public string Status { get; init; } = DesktopFileIssue.Pending;

    /// <summary>Not filed: <c>unsupported</c> | <c>denied</c> | <c>skipped</c> | <c>approval_expired</c> |
    /// <c>cannot_ask</c> | <c>timed_out</c> | <c>failed</c> | <c>invalid_receipt</c>.</summary>
    public string? Reason { get; init; }

    public long? IssueNumber { get; init; }
    public string? IssueUrl { get; init; }
    public bool Reused { get; init; }
    public string? DocLocation { get; init; }

    /// <summary>The person approved filing after the client reported <c>needs_approval</c>.</summary>
    public bool Approved { get; init; }

    /// <summary>
    /// Which question the text of the issue is from: <see cref="DesktopFileIssue.ShownAtReview"/> (it has only what the question about
    /// the review showed) or <see cref="DesktopFileIssue.ShownAtApproval"/>. Null in a run saved without this mark:
    /// its filing is made new, and the ordinary rule for a new text applies to it.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TextShown { get; init; }
}

/// <summary>
/// The <c>file_issue</c> client directive (v2, clients that declared the <c>file_issue</c>
/// capability): after review findings are deferred as a known issue or tech debt, the client files
/// (or reuses, by exact title) a tracker issue with the kind label and <c>tamma:pN</c>, documents it
/// where the project keeps such notes, and reports <c>filed_issue</c>. Denied, unsupported or failed:
/// the deferral stands, recorded loudly as "deferred, not filed". Pure, apart from the event helpers.
///
/// <code>
/// deferral decided → file_issue (supported)  → done: filed #N | needs_approval: ask | denied / blocked / failed: not filed
///                  → no capability or v1     → not filed (unsupported)
/// when fix_next, filed, and the run ends done → follow_up {issue_number, when: after_delivery, run_id}
/// </code>
/// </summary>
public static class DesktopFileIssue
{
    public const string Stage = "file_issue";
    public const string ActionKey = "file_issue";

    public const string Pending = "pending";
    public const string Filed = "filed";
    public const string NotFiled = "not_filed";

    public const string Unsupported = "unsupported";

    /// <summary>The client denied filing (its own dial or policy).</summary>
    public const string Denied = "denied";

    /// <summary>The person chose not to file it.</summary>
    public const string Skipped = "skipped";

    /// <summary>Nobody answered the filing question in time.</summary>
    public const string ApprovalExpired = "approval_expired";

    /// <summary>The client asked for approval in a child run, which cannot ask the person.</summary>
    public const string CannotAsk = "cannot_ask";

    /// <summary>The <c>file_issue</c> step was not finished in time.</summary>
    public const string TimedOut = "timed_out";

    public const string Failed = "failed";
    public const string InvalidReceipt = "invalid_receipt";

    public const string ShownAtReview = "review";
    public const string ShownAtApproval = "approval";

    public const string KnownIssueLabel = "known-issue";
    public const string TechDebtLabel = "tech-debt";
    public const string DocLocationHint = "project_conventions";

    public const int MaxTitleChars = 200;
    public const int MaxBodyChars = 8_000;
    public const int MaxUrlChars = 2_048;

    /// <summary>Where the client documented the issue.</summary>
    public static readonly IReadOnlySet<string> DocLocations = new HashSet<string>(StringComparer.Ordinal)
        { "dev_bugs", "wiki", "code_comment", "changelog", "pr_body", "none" };

    public const string KnownIssueCompleted = "KNOWN_ISSUE.RECORD.COMPLETED";
    public const string KnownIssueFailed = "KNOWN_ISSUE.RECORD.FAILED";
    public const string TechDebtCompleted = "TECH_DEBT.DEFER.COMPLETED";
    public const string TechDebtFailed = "TECH_DEBT.DEFER.FAILED";
    public const string FollowUpScheduled = "FOLLOW_UP.RUN.SCHEDULED";
    public const string FollowUpStarted = "FOLLOW_UP.RUN.STARTED";

    public const string FiledLedgerKind = "deferral.filed";
    public const string NotFiledLedgerKind = "deferral.not_filed";
    public const string FollowUpScheduledLedgerKind = "follow_up.scheduled";
    public const string FollowUpStartedLedgerKind = "follow_up.started";

    /// <summary>Workflow input: the client declared the <c>file_issue</c> capability.</summary>
    public const string InputSupported = "fileIssueSupported";

    /// <summary>Workflow input: the <see cref="FollowUpOf"/> JSON of a run that fixes another run's deferred issue.</summary>
    public const string InputFollowUpOf = "followUpOf";

    public static string LabelOf(string kind) => kind == DesktopFindingRisk.TechDebt ? TechDebtLabel : KnownIssueLabel;

    private static string Words(string kind) => kind == DesktopFindingRisk.TechDebt ? "tech debt" : "a known issue";

    // ── Plan ────────────────────────────────────────────────────────────

    /// <summary>
    /// The deferral and its issue, from the decided settle and the findings in <paramref name="shown"/>, the ones its question listed.
    /// The title is the dedupe key, so it is built from closed values only: the kind, the review and the finding ids. The issue's own
    /// title (<paramref name="subject"/>) is added when the flow has one and it fits; otherwise <paramref name="runMark"/> tells the
    /// issues of different work apart.
    /// </summary>
    public static DesktopFiling Plan(
        string workflowId, string reviewLabel, ReviewSettle settle, IReadOnlyList<SettleIssue> shown, string kind, string when, string by,
        string? suggestedFix, string? subject, string? tried, string? runMark)
    {
        var ids = shown.Select(i => i.Id).ToList();
        var priority = settle.Loop?.Priority ?? (kind == DesktopFindingRisk.TechDebt ? "p2" : "p3");
        return new DesktopFiling
        {
            Kind = kind,
            When = when,
            By = by,
            Priority = priority,
            FindingIds = ids,
            Title = TitleOf(kind, reviewLabel, ids, settle.Issues?.Count ?? 0, subject, runMark),
            Body = BodyOf(workflowId, reviewLabel, settle, shown, kind, when, by, suggestedFix, tried),
            Labels = new[] { LabelOf(kind), "tamma:" + priority },
            TextShown = ShownAtReview,
        };
    }

    /// <summary>The name of the work is there whole or not at all, and as many findings as fit. Without that name, all of it unchanged, the run's mark is there.</summary>
    private static string TitleOf(string kind, string reviewLabel, IReadOnlyList<string> ids, int total, string? subject, string? runMark)
    {
        var lead = (kind == DesktopFindingRisk.TechDebt ? "Tech debt" : "Known issue") + $": {reviewLabel} findings ";
        string Findings(int listed)
            => total == 0 ? "without ids"
                : listed == 0 ? $"({Count(total)} open)"
                : string.Join(", ", ids.Take(listed)) + (total > listed ? $" and {Count(total - listed)} more" : string.Empty);
        var name = subject?.ReplaceLineEndings(" ").Trim() ?? string.Empty;
        var safe = name.Length is 0 or > MaxTitleChars ? string.Empty : Inert(name, MaxTitleChars).Replace('"', '\'');
        var all = lead + Findings(ids.Count) + (safe.Length > 0 ? $" in \"{safe}\"" : string.Empty);
        if (safe.Length > 0 && safe == name && ids.Count == total && all.Length <= MaxTitleChars) return all;
        var mark = MarkText(runMark);
        if (all.Length + mark.Length <= MaxTitleChars) return all + mark;
        var listed = ids.Count;
        while (listed > 0 && (lead + Findings(listed) + mark).Length > MaxTitleChars) listed--;
        return lead + Findings(listed) + mark;
    }

    private static string MarkText(string? runMark) => string.IsNullOrEmpty(runMark) ? string.Empty : $" (run {runMark})";

    /// <summary>A mark of this run that says nothing about its content and is the same at every repeat. Letters only, so no redaction takes it for a number.</summary>
    public static string RunMarkOf(ActivityExecutionContext context) => RunMarkOf(context.WorkflowExecutionContext.Id);

    internal static string RunMarkOf(string instanceId)
        => string.Concat(SHA256.HashData(Encoding.UTF8.GetBytes(instanceId)).Take(5).SelectMany(b => new[] { (char)('a' + (b >> 4)), (char)('a' + (b & 15)) }));

    private static string Count(int n) => n.ToString(CultureInfo.InvariantCulture);

    /// <summary>At most this many findings and risk entries are listed; the rest are counted ("and M more").</summary>
    public const int MaxListedFindings = 20;
    public const int MaxRiskEntries = 10;
    /// <summary>Room for every entry a question can show whole.</summary>
    private const int MaxRiskEntryChars = 1_000;
    private const int MaxTriedChars = 500;
    private const int MaxRationaleChars = 1_000;
    /// <summary>Room for every fix a person may write: one character takes at most two units here.</summary>
    private const int MaxFixChars = 2 * DesktopLoopSettle.MaxPersonsFixChars;

    /// <summary>
    /// Each section has its own limit, so the body stays under <see cref="MaxBodyChars"/> without
    /// cutting the whole: Decision, Reason, Suggested fix and Run are always there and every fence closes.
    /// The risk block gets what is left, up to <see cref="MaxRiskEntries"/> entries.
    /// </summary>
    private static string BodyOf(
        string workflowId, string reviewLabel, ReviewSettle settle, IReadOnlyList<SettleIssue> shown, string kind, string when, string by, string? suggestedFix, string? tried)
    {
        var findings = new StringBuilder("## Findings\n");
        var unlisted = (settle.Issues?.Count ?? 0) - shown.Count;
        if (shown.Count + unlisted == 0) findings.Append("- The review gave no finding ids.\n");
        // Ids, severities and categories are closed values the cell checked.
        foreach (var i in shown.Take(MaxListedFindings))
            findings.Append("- `").Append(i.Id).Append("` (").Append(i.Severity).Append(", ").Append(i.Category).Append(")\n");
        if (shown.Count > MaxListedFindings) findings.Append("- and ").Append(Count(shown.Count - MaxListedFindings)).Append(" more\n");
        if (unlisted > 0) findings.Append("- ").Append(shown.Count > 0 ? "and " : string.Empty).Append(Count(unlisted)).Append(" more that the question did not list by name\n");

        var rest = new StringBuilder();
        rest.Append("\n## What was tried\n").Append(string.IsNullOrWhiteSpace(tried) ? "Not recorded." : Inert(tried, MaxTriedChars)).Append('\n');
        rest.Append(DecisionSection(kind, when, by));
        if (settle.Loop?.Rationale is { Length: > 0 } rationale) rest.Append("\nReason:\n").Append(Fenced(FenceText(rationale, MaxRationaleChars)));
        if (!string.IsNullOrWhiteSpace(suggestedFix)) rest.Append(FixHeader).Append(Fenced(FenceText(suggestedFix, MaxFixChars)));
        rest.Append("\n## Run\nWorkflow `").Append(workflowId).Append("`, ").Append(reviewLabel)
            .Append(", stopped because the loop was ").Append(settle.Trigger == DesktopReviewProgress.RoundCapReason ? "at its round cap" : "stuck")
            .Append(". The client adds the link to this run.\n");

        const string riskHeader = "\n## Risk\n";
        var budget = MaxBodyChars - findings.Length - riskHeader.Length - rest.Length;
        return findings + riskHeader + RiskBlock(settle.Loop?.Assessment?.Where(a => shown.Any(i => i.Id == a.Id)).ToList(), budget) + rest;
    }

    /// <summary>
    /// What was tried, for the issue: <paramref name="lead"/>, then why the last round failed. It names whole findings, as many of the
    /// ones in <paramref name="shown"/> as there is room for, and counts all the others.
    /// </summary>
    public static string TriedOf(string lead, ReviewLoop loop, IReadOnlyList<SettleIssue> shown)
    {
        string Tried(int most) => $"{lead}; last result: {DesktopReviewProgress.ExplainNamed(loop, shown, most)}.";
        var named = shown.Count;
        while (named > 0 && Inert(Tried(named), int.MaxValue).Length > MaxTriedChars) named--;
        return Tried(named);
    }

    private const string FixHeader = "\n## Suggested fix\n";

    private static string DecisionSection(string kind, string when, string by)
        => $"\n## Decision\nDeferred as {Words(kind)} by the {DesktopAuthors.Name(by)}{(when == DesktopFindingRisk.WhenFixNext ? ", to be fixed next" : ", for the backlog")}.\n";

    /// <summary>The suggested fix in an issue's text; null without one. A fence cannot be closed from inside, so its end is certain.</summary>
    private static string? FixIn(string body)
    {
        const string open = FixHeader + "```text\n";
        var at = body.IndexOf(open, StringComparison.Ordinal);
        if (at < 0) return null;
        var end = body.IndexOf("\n```", at + open.Length, StringComparison.Ordinal);
        return end < 0 ? null : body[(at + open.Length)..end];
    }

    /// <summary>The client's own approval card shows this much of an issue's text.</summary>
    private const int MaxCardChars = 300;

    /// <summary>
    /// The filing of a run saved without <see cref="DesktopFiling.TextShown"/>, made new: it is not approved, its text is short enough for
    /// the client's card to show all of it, and it has the ids of the findings listed there. The ordinary rule for a new text applies to
    /// it: a question, or the level the person set for filing issues.
    /// </summary>
    private static DesktopFiling Renewed(DesktopFiling f, string? runMark)
    {
        string Findings(int listed)
            => "## Findings\n" + (f.FindingIds.Count == 0 ? "- The review gave no finding ids.\n"
                : string.Concat(f.FindingIds.Take(listed).Select(id => $"- `{id}`\n"))
                  + (f.FindingIds.Count > listed ? $"- {(listed > 0 ? "and " : string.Empty)}{Count(f.FindingIds.Count - listed)} more, not listed here\n" : string.Empty));
        bool Fits(string text) => WireText.Length(text.Trim()) <= MaxCardChars;

        var rest = DecisionSection(f.Kind, f.When, f.By);
        if (FixIn(f.Body) is { } fix)
            rest += Fits(Findings(0) + rest + FixHeader + Fenced(fix)) ? FixHeader + Fenced(fix) : "\nA suggested fix was left out: it is too long for this text.\n";
        var n = f.FindingIds.Count;
        while (n > 0 && !Fits(Findings(n) + rest)) n--;
        var mark = MarkText(runMark);
        return f with { Title = WireText.CutTitle(f.Title, MaxTitleChars - mark.Length) + mark, Body = (Findings(n) + rest).Trim(), Approved = false, TextShown = ShownAtApproval, FindingIds = f.FindingIds.Take(n).ToList() };
    }

    /// <summary>The risk entries that fit in <paramref name="budget"/>, at most <see cref="MaxRiskEntries"/>, fenced, then "and M more".</summary>
    private static string RiskBlock(IReadOnlyList<FindingAssessment>? assessed, int budget)
    {
        if (assessed is not { Count: > 0 }) return "Not rated.\n";
        var entries = assessed.Select(a => FenceText(DesktopFindingRisk.Describe(a), MaxRiskEntryChars)).ToList();
        string Block(int shown)
        {
            var more = entries.Count - shown;
            var tail = more == 0 ? string.Empty : shown == 0 ? $"{more} rated, not listed.\n" : $"and {more} more\n";
            return (shown > 0 ? Fenced(string.Join("\n", entries.Take(shown))) : string.Empty) + tail;
        }
        var n = Math.Min(MaxRiskEntries, entries.Count);
        while (n > 0 && Block(n).Length > budget) n--;
        return Block(n);
    }

    // ── Model text, made inert ──────────────────────────────────────────

    private static readonly Regex MarkdownLinkRe = new(@"!?\[([^\]]*)\]\([^)]*\)", RegexOptions.Compiled);
    private static readonly Regex HtmlRe = new(@"<[^>]*>?", RegexOptions.Compiled);
    private static readonly Regex UrlRe = new(@"\b(?:https?|ftp|file|javascript|data|vbscript|mailto):\S*", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex WwwRe = new(@"\bwww\.\S+", RegexOptions.Compiled | RegexOptions.IgnoreCase);
    private static readonly Regex MentionRe = new(@"@(?=[A-Za-z0-9_\-])", RegexOptions.Compiled);
    private static readonly Regex IssueRefRe = new(@"#(?=\d)", RegexOptions.Compiled);

    /// <summary>
    /// Model text outside a fence (the task title, what was tried) made safe for a tracker:
    /// secrets, home paths and emails redacted; links and HTML removed (link text kept); mentions and
    /// issue references broken with a zero-width joiner; backticks swapped so a fence cannot close.
    /// </summary>
    public static string Inert(string? raw, int max)
    {
        var t = DesktopReviewSettle.Text(raw, max);
        if (t is null) return string.Empty;
        t = MarkdownLinkRe.Replace(t, "$1");
        t = HtmlRe.Replace(t, string.Empty);
        t = UrlRe.Replace(t, "[link removed]");
        t = WwwRe.Replace(t, "[link removed]");
        t = t.Replace('`', '\'');
        t = MentionRe.Replace(t, "@‍");
        t = IssueRefRe.Replace(t, "#‍");
        return t.Trim();
    }

    /// <summary>
    /// Model text for a fenced block: secrets, home paths and emails redacted, and backticks swapped so
    /// the fence cannot close. Nothing else changes: inside a fence GitHub renders no markup, links or
    /// mentions, so code such as <c>Dictionary&lt;string,int&gt;</c> stays as written.
    /// </summary>
    public static string FenceText(string? raw, int max)
        => (DesktopReviewSettle.Text(raw, max) ?? string.Empty).Replace('`', '\'');

    /// <summary>A fenced block GitHub renders as plain text (no markup, links or mentions).</summary>
    private static string Fenced(string text) => "```text\n" + text + "\n```\n";

    /// <summary>A deferral that will not be filed (no capability, or a v1 run): recorded loudly as not filed.</summary>
    public static DesktopFiling NotFiledAs(DesktopFiling f, string reason) => f with { Status = NotFiled, Reason = reason };

    // ── The step and its receipt ────────────────────────────────────────

    public static InternalStep StepFor(DesktopFiling f) => new()
    {
        StageId = Stage,
        Role = BrainRole.Orchestrator,
        RecommendedTier = ModelTier.Fast,
        Brief = "# File the deferred review findings\n\n"
                + $"The review findings were deferred as {Words(f.Kind)}. File the issue in the call on the project's tracker, "
                + "or reuse an open issue with exactly the same title, with the labels given. Then document it where the project "
                + "keeps known issues and tech debt (doc_location_hint: project_conventions: follow .tamma/config.json and the docs "
                + "layout; otherwise a \"Known issues\" section in the PR body and a code comment `<PREFIX> #<number>: …` at the sites). "
                + "Report action_outcome done with filed_issue {number, url, reused, doc_location}, needs_approval, or denied. "
                + "A client that cannot file issues reports blocked with the note \"unsupported\". Change no code."
                + (f.Approved ? " The person approved filing it." : string.Empty),
        AcceptanceChecks = new List<string> { "action outcome reported (done | needs_approval | denied)", "filed_issue reported with done" },
        ExactCalls = new List<ExactCall>
        {
            new ExactCall.FileIssue(
                f.Kind == DesktopFindingRisk.TechDebt ? TechDebtLabel : KnownIssueLabel,
                f.Title, f.Body, f.Labels, DocLocationHint,
                new FileIssueCodeComment(f.Kind == DesktopFindingRisk.TechDebt ? "TECH-DEBT" : "KNOWN ISSUE", Array.Empty<string>()),
                f.When, f.FindingIds),
        },
        MaxRetries = 1,
    };

    /// <summary>
    /// Where a <c>file_issue</c> receipt leads: filed (done with a valid <c>filed_issue</c>), the person
    /// asked (needs_approval, once), or not filed (denied, blocked "unsupported", out of time, failed, or a done
    /// receipt without a usable issue). A filing without <see cref="DesktopFiling.TextShown"/> that needs an approval is still
    /// pending and made new: the step goes out again with it.
    /// </summary>
    public static (DesktopFiling Filing, bool NeedsApproval) Apply(DesktopFiling f, string outcome, StepReceipt? receipt, string? runMark)
    {
        switch (outcome)
        {
            case WaitForDesktopStepActivity.OutcomeSucceeded:
                return receipt?.FiledIssue is { } filed && IsValid(filed)
                    ? (f with
                    {
                        Status = Filed, Reason = null, IssueNumber = filed.Number, IssueUrl = filed.Url,
                        Reused = filed.Reused == true, DocLocation = filed.DocLocation,
                    }, false)
                    : (NotFiledAs(f, InvalidReceipt), false);
            case WaitForDesktopStepActivity.OutcomeNeedsApproval when f.TextShown is null:
                return (Renewed(f, runMark), false);
            case WaitForDesktopStepActivity.OutcomeNeedsApproval when !f.Approved:
                return (f, true);
            case WaitForDesktopStepActivity.OutcomeNeedsApproval or WaitForDesktopStepActivity.OutcomeDenied:
                return (NotFiledAs(f, Denied), false);
            case WaitForDesktopStepActivity.OutcomeBlocked
                when receipt?.Notes?.Contains(Unsupported, StringComparison.OrdinalIgnoreCase) == true:
                return (NotFiledAs(f, Unsupported), false);
            case WaitForDesktopStepActivity.OutcomeExpired:
                return (NotFiledAs(f, TimedOut), false);
            default:
                return (NotFiledAs(f, Failed), false);
        }
    }

    private static bool IsValid(FiledIssueReceipt i)
        => i.Number is > 0 and <= int.MaxValue
           && i.DocLocation is { } d && DocLocations.Contains(d)
           && (i.Url is null || (i.Url.Length <= MaxUrlChars
                                 && Uri.TryCreate(i.Url, UriKind.Absolute, out var u)
                                 && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)));

    public const string ChoiceApprove = "approve";
    public const string ChoiceSkip = "skip";

    /// <summary>The client asked before filing: the person approves it or skips it.</summary>
    public static PendingHumanWait ApprovalWait(DesktopFiling f, string stage, int seq, int timeoutSeconds, string prefix = "") => new()
    {
        WaitId = $"wait-{stage}-{seq.ToString(CultureInfo.InvariantCulture)}",
        Kind = "action_approval",
        Purpose = WaitPurposes.Approval,
        ReasonCode = "action_approval_required",
        ActionKey = ActionKey,
        Question = prefix + ApprovalQuestion(f),
        Options = new[]
        {
            new DesktopWaitOption(ChoiceApprove, "File the issue", ActionKey: ActionKey),
            new DesktopWaitOption(ChoiceSkip, "Don't file it (the deferral stands, not filed)"),
        },
        TimeoutSeconds = timeoutSeconds,
        OriginalReasonCode = "file_issue_needs_approval",
    };

    private static string ApprovalQuestion(DesktopFiling f)
        => $"File the issue \"{f.Title}\" ({string.Join(", ", f.Labels)}) for the deferred review findings?"
           + (f.TextShown == ShownAtApproval ? " This is its text:\n\n" + f.Body : string.Empty);

    public static bool IsApprovalWait(PendingHumanWait? w) => w is { Kind: "action_approval", ActionKey: ActionKey };

    /// <summary>
    /// The answer to <see cref="ApprovalWait"/>: approve files it; skip leaves it not filed (skipped);
    /// expiry leaves it not filed (approval_expired). Any other answer asks again (<c>AskAgain</c> is the
    /// prefix for the new question), so a typo never counts as skip.
    /// </summary>
    public static (DesktopFiling Filing, string? AskAgain) AfterApproval(DesktopFiling f, bool timedOut, string? choice)
    {
        if (timedOut) return (NotFiledAs(f, ApprovalExpired), null);
        var c = choice?.Trim() ?? string.Empty;
        if (string.Equals(c, ChoiceApprove, StringComparison.OrdinalIgnoreCase)) return (f with { Approved = true }, null);
        if (string.Equals(c, ChoiceSkip, StringComparison.OrdinalIgnoreCase)) return (NotFiledAs(f, Skipped), null);
        return (f, c.Length == 0 ? "No option was chosen. " : $"\"{DesktopReviewSettle.Text(c, 40)}\" is not one of the options. ");
    }

    /// <summary>
    /// The state's next filing and wait after an answer, the same in every flow: approved (step again),
    /// done (not filed), or the question again. The approval of a filing without <see cref="DesktopFiling.TextShown"/> is for its
    /// earlier text: it goes out made new, by the ordinary rule for a new text. A no ends the filing, also there.
    /// </summary>
    public static (DesktopFiling Filing, PendingHumanWait? Wait, bool Done) Answer(
        DesktopFiling f, bool timedOut, string? choice, string stage, int nextSeq, int timeoutSeconds, string? runMark)
    {
        var (after, askAgain) = AfterApproval(f, timedOut, choice);
        if (askAgain is not null) return (after, ApprovalWait(after, stage, nextSeq, timeoutSeconds, askAgain), false);
        return after is { Approved: true, TextShown: null } ? (Renewed(after, runMark), null, false) : (after, null, !after.Approved);
    }

    // ── The outcome ─────────────────────────────────────────────────────

    /// <summary>Plain words for the run's outcome. An issue that was not filed is named, so the person can file it.</summary>
    public static string Summary(DesktopFiling f)
    {
        var when = f.When == DesktopFindingRisk.WhenFixNext ? "fix queued next" : "backlog";
        return f.Status == Filed
            ? $"Deferred as {Words(f.Kind)} #{f.IssueNumber?.ToString(CultureInfo.InvariantCulture)}{(f.Reused ? " (an existing issue)" : string.Empty)} ({when})."
            : $"Deferred as {Words(f.Kind)}, not filed ({f.Reason ?? Pending})."
              + (f.Reason == TimedOut ? " The step that files it ran out of time." : string.Empty)
              + (f.Status == NotFiled ? $" The issue would have been: \"{f.Title}\"." : string.Empty)
              + (f.When == DesktopFindingRisk.WhenFixNext ? " Fix next was chosen, but no follow-up run can start without an issue." : string.Empty);
    }

    /// <summary>The follow-up run id: stable, so starting the same follow-up twice replays the first.</summary>
    public static string FollowUpRunId(string runId, long issueNumber)
        => $"{runId}.follow-up.{issueNumber.ToString(CultureInfo.InvariantCulture)}";

    /// <summary>A follow-up is scheduled only for fix next, a filed issue, and a run that ended done.</summary>
    public static FollowUp? FollowUpOf(DesktopFiling? f, bool runDone, string? runId)
        => f is { When: DesktopFindingRisk.WhenFixNext, Status: Filed, IssueNumber: { } n } && runDone && !string.IsNullOrEmpty(runId)
            ? new FollowUp { IssueNumber = n, RunId = FollowUpRunId(runId, n) }
            : null;

    public static DeferralResult ResultOf(DesktopFiling f, FollowUp? followUp) => new()
    {
        Kind = f.Kind,
        When = f.When,
        By = f.By,
        Priority = f.Priority,
        FindingIds = f.FindingIds.ToList(),
        Filed = f.Status == Filed,
        NotFiledReason = f.Status == NotFiled ? f.Reason : null,
        IssueNumber = f.IssueNumber,
        IssueUrl = f.IssueUrl,
        Reused = f.Reused,
        DocLocation = f.DocLocation,
        Summary = Summary(f),
        FollowUp = followUp,
    };

    // ── Events ──────────────────────────────────────────────────────────

    public static string EventTypeOf(DesktopFiling f) => (f.Kind, f.Status) switch
    {
        (DesktopFindingRisk.TechDebt, Filed) => TechDebtCompleted,
        (DesktopFindingRisk.TechDebt, _) => TechDebtFailed,
        (_, Filed) => KnownIssueCompleted,
        _ => KnownIssueFailed,
    };

    public static Dictionary<string, object?> EventData(string workflowId, DesktopFiling f) => new()
    {
        ["workflowId"] = workflowId,
        ["kind"] = f.Kind,
        ["when"] = f.When,
        ["by"] = f.By,
        ["priority"] = f.Priority,
        ["findingIds"] = f.FindingIds.ToList(),
        ["labels"] = f.Labels.ToList(),
        ["title"] = f.Title,
        ["filed"] = f.Status == Filed,
        ["notFiledReason"] = f.Status == NotFiled ? f.Reason : null,
        ["issueNumber"] = f.IssueNumber,
        ["reused"] = f.Reused,
        ["docLocation"] = f.DocLocation,
        ["summary"] = Summary(f),
    };

    /// <summary>Records a deferral when it is decided as filed or not filed (never silently).</summary>
    public static void Record(ActivityExecutionContext context, string workflowId, string stage, DesktopFiling? before, DesktopFiling? after)
    {
        if (after is null || after.Status == Pending) return;
        if (before is not null && before.Status == after.Status && before.Title == after.Title) return;
        DesktopEventLedger.Append(context, after.Status == Filed ? FiledLedgerKind : NotFiledLedgerKind,
            stageId: stage, actionKey: ActionKey, outcome: after.Kind, reasonCode: after.Status == Filed ? after.When : after.Reason);
        DesktopSettleEvents.Add(context, EventTypeOf(after), EventData(workflowId, after), stage);
    }

    /// <summary>What a finished run reports and schedules: its own deferral, the ones carried up from its
    /// children, and the follow-ups to start after delivery.</summary>
    public sealed record Concluded(DeferralResult? Own, IReadOnlyList<DeferralResult> Children, IReadOnlyList<FollowUp> Scheduled);

    /// <summary>
    /// Follow-ups are scheduled only by the root run, once it is done (delivered): for its own deferral
    /// and every carried child deferral filed with <c>fix_next</c>, one per issue. A child schedules
    /// nothing; it carries its deferrals up to its parent.
    /// </summary>
    public static Concluded Conclude(DesktopFiling? own, IReadOnlyList<DeferralResult> carried, bool isRoot, bool runDone, string? runId)
    {
        var schedules = isRoot && runDone && !string.IsNullOrEmpty(runId);
        var ownResult = own is null ? null : ResultOf(own, schedules ? FollowUpOf(own, runDone: true, runId) : null);
        var children = carried.Select(c => Copy(c,
            schedules && c is { When: DesktopFindingRisk.WhenFixNext, Filed: true, IssueNumber: { } n }
                ? new FollowUp { IssueNumber = n, RunId = FollowUpRunId(runId!, n) }
                : null)).ToList();
        var scheduled = new[] { ownResult?.FollowUp }.Concat(children.Select(c => c.FollowUp))
            .OfType<FollowUp>()
            .GroupBy(f => f.RunId, StringComparer.Ordinal)
            .Select(g => g.First())
            .ToList();
        return new Concluded(ownResult, children, scheduled);
    }

    private static DeferralResult Copy(DeferralResult c, FollowUp? followUp) => new()
    {
        Kind = c.Kind, When = c.When, By = c.By, Priority = c.Priority, FindingIds = c.FindingIds.ToList(), Filed = c.Filed,
        NotFiledReason = c.NotFiledReason, IssueNumber = c.IssueNumber, IssueUrl = c.IssueUrl, Reused = c.Reused,
        DocLocation = c.DocLocation, Summary = c.Summary, FollowUp = followUp,
    };

    /// <summary>Adds the deferrals the cell recorded for finished children (its fan-in results) to those carried so far.</summary>
    public static IReadOnlyList<DeferralResult> Carry(IReadOnlyList<DeferralResult> carried, string? childResultsJson)
    {
        if (string.IsNullOrWhiteSpace(childResultsJson)) return carried;
        List<DesktopChildResult>? results;
        try { results = System.Text.Json.JsonSerializer.Deserialize<List<DesktopChildResult>>(childResultsJson, DesktopStepMailbox.Json); }
        catch (System.Text.Json.JsonException) { return carried; }
        var all = carried.ToList();
        foreach (var r in results ?? new())
        {
            if (string.IsNullOrWhiteSpace(r.DeferralsJson)) continue;
            try { all.AddRange(BrainCellWire.Deserialize<List<DeferralResult>>(r.DeferralsJson)); }
            catch (System.Text.Json.JsonException) { }
        }
        return all;
    }

    /// <summary>Every deferral a finished run reported (its own, then its children's): what a parent carries up.</summary>
    public static List<DeferralResult> AllOf(DesktopStepDirective? d)
    {
        var all = new List<DeferralResult>();
        if (d?.DeferralJson is { } own) all.Add(BrainCellWire.Deserialize<DeferralResult>(own));
        if (d?.ChildDeferralsJson is { } children) all.AddRange(BrainCellWire.Deserialize<List<DeferralResult>>(children));
        return all;
    }

    /// <summary>
    /// At the run's end: concludes the deferrals (follow-ups only on a root that is done), records
    /// <c>FOLLOW_UP.RUN.SCHEDULED</c> for each follow-up, and returns the directive with the deferral JSON.
    /// </summary>
    public static DesktopStepDirective Finish(
        ActivityExecutionContext context, string workflowId, DesktopStepDirective directive,
        DesktopFiling? own, IReadOnlyList<DeferralResult> carried, bool runDone)
    {
        if (own is null && carried.Count == 0) return directive;
        var runId = context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropRunId, out var r) ? r?.ToString() : null;
        var isRoot = string.IsNullOrEmpty(context.WorkflowExecutionContext.ParentWorkflowInstanceId);
        var concluded = Conclude(own, carried, isRoot, runDone, runId);
        foreach (var followUp in concluded.Scheduled)
        {
            DesktopEventLedger.Append(context, FollowUpScheduledLedgerKind, stageId: Stage, outcome: followUp.RunId,
                reasonCode: followUp.IssueNumber.ToString(CultureInfo.InvariantCulture));
            DesktopSettleEvents.Add(context, FollowUpScheduled, new Dictionary<string, object?>
            {
                ["workflowId"] = workflowId,
                ["issueNumber"] = followUp.IssueNumber,
                ["when"] = followUp.When,
                ["followUpRunId"] = followUp.RunId,
                ["parentRunId"] = runId,
            }, Stage);
        }
        return directive with
        {
            DeferralJson = concluded.Own is null ? null : BrainCellWire.Serialize(concluded.Own),
            ChildDeferralsJson = concluded.Children.Count == 0 ? null : BrainCellWire.Serialize(concluded.Children.ToList()),
        };
    }

    /// <summary>The run's input says the client declared <c>file_issue</c>.</summary>
    public static bool IsSupported(ActivityExecutionContext context)
        => context.TryGetWorkflowInput<bool>(InputSupported, out var supported) && supported;

    /// <summary>At the start of a follow-up run: links it to the run whose deferred issue it fixes.</summary>
    public static void RecordFollowUpStart(ActivityExecutionContext context, string workflowId)
    {
        if (!context.TryGetWorkflowInput<string>(InputFollowUpOf, out var json) || string.IsNullOrWhiteSpace(json)) return;
        FollowUpOf? of;
        try { of = BrainCellWire.Deserialize<FollowUpOf>(json); }
        catch (System.Text.Json.JsonException) { return; }
        if (of is null) return;
        var runId = context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropRunId, out var r) ? r?.ToString() : null;
        DesktopEventLedger.Append(context, FollowUpStartedLedgerKind, outcome: of.RunId,
            reasonCode: of.IssueNumber.ToString(CultureInfo.InvariantCulture));
        DesktopSettleEvents.Add(context, FollowUpStarted, new Dictionary<string, object?>
        {
            ["workflowId"] = workflowId,
            ["issueNumber"] = of.IssueNumber,
            ["parentRunId"] = of.RunId,
            ["followUpRunId"] = runId,
        }, Stage);
    }
}
