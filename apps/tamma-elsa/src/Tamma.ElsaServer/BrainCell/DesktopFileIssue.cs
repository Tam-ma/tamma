using System.Globalization;
using System.Text;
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

    /// <summary>Not filed: <c>unsupported</c> | <c>denied</c> | <c>failed</c> | <c>invalid_receipt</c>.</summary>
    public string? Reason { get; init; }

    public long? IssueNumber { get; init; }
    public string? IssueUrl { get; init; }
    public bool Reused { get; init; }
    public string? DocLocation { get; init; }

    /// <summary>The person approved filing after the client reported <c>needs_approval</c>.</summary>
    public bool Approved { get; init; }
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
    public const string Denied = "denied";
    public const string Failed = "failed";
    public const string InvalidReceipt = "invalid_receipt";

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
    /// The deferral and its issue, from the decided settle. The title is the dedupe key, so it is
    /// built from closed values only: the kind, the review and the finding ids. The issue's own
    /// title (<paramref name="subject"/>) is added when the flow has one.
    /// </summary>
    public static DesktopFiling Plan(
        string workflowId, string reviewLabel, ReviewSettle settle, string kind, string when, string by,
        string? suggestedFix, string? subject, string? tried)
    {
        var issues = settle.Issues ?? Array.Empty<SettleIssue>();
        var ids = issues.Select(i => i.Id).ToList();
        var priority = settle.Loop?.Priority ?? (kind == DesktopFindingRisk.TechDebt ? "p2" : "p3");
        var safeSubject = DesktopReviewSettle.Text(subject?.ReplaceLineEndings(" "), 80);
        var title = (kind == DesktopFindingRisk.TechDebt ? "Tech debt" : "Known issue") + $": {reviewLabel} findings "
                    + (ids.Count > 0 ? string.Join(", ", ids) : "without ids")
                    + (safeSubject is null ? string.Empty : $" in \"{safeSubject}\"");
        return new DesktopFiling
        {
            Kind = kind,
            When = when,
            By = by,
            Priority = priority,
            FindingIds = ids,
            Title = Truncate(title, MaxTitleChars),
            Body = Truncate(BodyOf(workflowId, reviewLabel, settle, kind, when, by, suggestedFix, tried), MaxBodyChars),
            Labels = new[] { LabelOf(kind), "tamma:" + priority },
        };
    }

    private static string BodyOf(
        string workflowId, string reviewLabel, ReviewSettle settle, string kind, string when, string by, string? suggestedFix, string? tried)
    {
        var sb = new StringBuilder();
        sb.Append("## Findings\n");
        var issues = settle.Issues ?? Array.Empty<SettleIssue>();
        if (issues.Count == 0) sb.Append("- The review gave no finding ids.\n");
        foreach (var i in issues) sb.Append("- ").Append(i.Id).Append(" (").Append(i.Severity).Append(", ").Append(i.Category).Append(")\n");
        sb.Append("\n## Risk\n");
        if (settle.Loop?.Assessment is { Count: > 0 } assessed)
            foreach (var a in assessed) sb.Append("- ").Append(DesktopFindingRisk.Describe(a)).Append('\n');
        else
            sb.Append("- Not rated.\n");
        sb.Append("\n## What was tried\n").Append(string.IsNullOrWhiteSpace(tried) ? "Not recorded." : tried.Trim()).Append('\n');
        sb.Append("\n## Decision\nDeferred as ").Append(Words(kind)).Append(" by the ")
          .Append(by == DesktopLoopSettle.ByOrchestrator ? "Orchestrator" : "person")
          .Append(when == DesktopFindingRisk.WhenFixNext ? ", to be fixed next" : ", for the backlog").Append('.');
        if (settle.Loop?.Rationale is { Length: > 0 } rationale) sb.Append(" Reason: \"").Append(rationale).Append("\".");
        sb.Append('\n');
        if (!string.IsNullOrWhiteSpace(suggestedFix)) sb.Append("\n## Suggested fix\n").Append(suggestedFix.Trim()).Append('\n');
        sb.Append("\n## Run\nWorkflow `").Append(workflowId).Append("`, ").Append(reviewLabel)
          .Append(", stopped because the loop was ").Append(settle.Trigger == DesktopReviewProgress.RoundCapReason ? "at its round cap" : "stuck")
          .Append(". The client adds the link to this run.\n");
        return sb.ToString();
    }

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
    /// asked (needs_approval, once), or not filed (denied, blocked "unsupported", failed, or a done
    /// receipt without a usable issue).
    /// </summary>
    public static (DesktopFiling Filing, bool NeedsApproval) Apply(DesktopFiling f, string outcome, StepReceipt? receipt)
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
            case WaitForDesktopStepActivity.OutcomeNeedsApproval when !f.Approved:
                return (f, true);
            case WaitForDesktopStepActivity.OutcomeNeedsApproval or WaitForDesktopStepActivity.OutcomeDenied:
                return (NotFiledAs(f, Denied), false);
            case WaitForDesktopStepActivity.OutcomeBlocked
                when receipt?.Notes?.Contains(Unsupported, StringComparison.OrdinalIgnoreCase) == true:
                return (NotFiledAs(f, Unsupported), false);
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

    /// <summary>The client asked before filing: the person approves it, or it is not filed.</summary>
    public static PendingHumanWait ApprovalWait(DesktopFiling f, string stage, int seq, int timeoutSeconds) => new()
    {
        WaitId = $"wait-{stage}-{seq.ToString(CultureInfo.InvariantCulture)}",
        Kind = "action_approval",
        ReasonCode = "action_approval_required",
        ActionKey = ActionKey,
        Question = $"File the issue \"{f.Title}\" ({string.Join(", ", f.Labels)}) for the deferred review findings?",
        Options = new[]
        {
            new DesktopWaitOption("approve", "File the issue"),
            new DesktopWaitOption("skip", "Don't file it (the deferral stands, not filed)"),
        },
        TimeoutSeconds = timeoutSeconds,
        OriginalReasonCode = "file_issue_denied",
    };

    public static bool IsApprovalWait(PendingHumanWait? w) => w is { Kind: "action_approval", ActionKey: ActionKey };

    /// <summary>The answer to <see cref="ApprovalWait"/>: approve files it; anything else (or expiry) leaves it not filed.</summary>
    public static DesktopFiling AfterApproval(DesktopFiling f, bool timedOut, string? choice)
        => !timedOut && string.Equals(choice?.Trim(), "approve", StringComparison.OrdinalIgnoreCase)
            ? f with { Approved = true }
            : NotFiledAs(f, Denied);

    // ── The outcome ─────────────────────────────────────────────────────

    /// <summary>Plain words for the run's outcome.</summary>
    public static string Summary(DesktopFiling f)
    {
        var when = f.When == DesktopFindingRisk.WhenFixNext ? "fix queued next" : "backlog";
        return f.Status == Filed
            ? $"Deferred as {Words(f.Kind)} #{f.IssueNumber?.ToString(CultureInfo.InvariantCulture)}{(f.Reused ? " (an existing issue)" : string.Empty)} ({when})."
            : $"Deferred as {Words(f.Kind)}, not filed ({f.Reason ?? Pending})."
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

    /// <summary>At the run's end: schedules the follow-up (fix next, filed, done) and returns the complete body's deferral JSON.</summary>
    public static string? Finish(ActivityExecutionContext context, string workflowId, DesktopFiling? f, bool runDone)
    {
        if (f is null) return null;
        var runId = context.WorkflowExecutionContext.Properties.TryGetValue(ElsaBrainCellBridgeService.PropRunId, out var r) ? r?.ToString() : null;
        var followUp = FollowUpOf(f, runDone, runId);
        if (followUp is not null)
        {
            DesktopEventLedger.Append(context, FollowUpScheduledLedgerKind, stageId: Stage, outcome: followUp.RunId,
                reasonCode: f.Kind);
            DesktopSettleEvents.Add(context, FollowUpScheduled, new Dictionary<string, object?>
            {
                ["workflowId"] = workflowId,
                ["kind"] = f.Kind,
                ["issueNumber"] = followUp.IssueNumber,
                ["when"] = followUp.When,
                ["followUpRunId"] = followUp.RunId,
                ["parentRunId"] = runId,
            }, Stage);
        }
        return BrainCellWire.Serialize(ResultOf(f, followUp));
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

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
