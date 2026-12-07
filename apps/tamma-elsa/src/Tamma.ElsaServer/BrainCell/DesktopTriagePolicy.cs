using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Types;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The state a <c>desktop-triage</c> run carries in one persisted variable. Immutable.
/// Holds only stage names, counters and closed label values — never issue text.
/// </summary>
public sealed record DesktopTriageState
{
    public required string Stage { get; init; }
    public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;

    public int Steps { get; init; }
    public IReadOnlyDictionary<string, int> Attempts { get; init; } = new Dictionary<string, int>();

    /// <summary>Review rounds the decision went through (draft → review → revise).</summary>
    public int ReviewRounds { get; init; }
    public int ReviewIndex { get; init; }
    public int ReviewApprovals { get; init; }
    public bool IsRevision { get; init; }

    /// <summary>The clarifying questions were not answered; triage carries on as written.</summary>
    public bool Assumed { get; init; }

    public string? Kind { get; init; }
    public string? Priority { get; init; }
    public string? Automation { get; init; }
    public bool Split { get; init; }
    public int ChildCount { get; init; }

    /// <summary>The decision says the issue is a bug whose cause is not known: work on it uses <c>desktop-debug</c>.</summary>
    public bool CauseUnknown { get; init; }

    /// <summary>The final label set written by <c>labels.write</c>.</summary>
    public IReadOnlyList<string> Labels { get; init; } = Array.Empty<string>();

    /// <summary>Why triage did not reach a decision (null on the happy path).</summary>
    public string? FallbackReason { get; init; }

    public PendingHumanWait? PendingWait { get; init; }
    public int WaitSeq { get; init; }

    public string? LastStage { get; init; }
    public string? ReasonCode { get; init; }
    public string? Message { get; init; }

    [JsonIgnore] public bool IsV2 => string.Equals(ProtocolVersion, "v2", StringComparison.OrdinalIgnoreCase);
    [JsonIgnore] public bool IsTerminal => DesktopTriagePolicy.IsTerminalStage(Stage);
}

/// <summary>
/// The rules of the Desktop triage flow, run in the cell one step at a time. Every model
/// call, the issue text, the questions, the answers and the documents stay on the
/// computer; the cell holds the graph, the counters and the closed label values.
///
/// <code>
/// triage.mark → triage.context → ambiguity.score
///   ├─ clear ───────────────────────────────────────────┐
///   └─ ambiguous → ambiguity.ask → WAIT (no timeout)     │
///          answer → ambiguity.fold ──────────────────────┤
///          skip   → carry on as written (assumed) ───────┤
///          needs-human → labels.write (tamma:needs-human)│
/// decision.ac → decision.draft → decision.review ◄───────┘
///   ├─ approved, split   → split.decompose → split.create → labels.write
///   ├─ approved          → labels.write
///   └─ not approved      → decision.draft (revise, ≤ 2 rounds) → else labels.write (tamma:needs-human)
/// labels.write → complete
/// </code>
/// A step that keeps failing ends at <c>labels.write</c> with <c>tamma:error</c>, so the
/// <c>tamma:triaging</c> marker is always removed. An issue that already has a
/// <c>tamma:</c> kind and automation label (a split child) is never triaged again.
/// </summary>
public static class DesktopTriagePolicy
{
    public const string WorkflowId = "desktop-triage";

    public const string Mark = "triage.mark";
    public const string Context = "triage.context";
    public const string Score = "ambiguity.score";
    public const string Ask = "ambiguity.ask";
    public const string Fold = "ambiguity.fold";
    public const string Criteria = "decision.ac";
    public const string Draft = "decision.draft";
    private const string ReviewPrefix = "decision.review.";
    private static readonly string[] s_panelRoles = ["developer", "tester", "security", "devops"];
    public const string Decompose = "split.decompose";
    public const string CreateChildren = "split.create";
    public const string WriteLabels = "labels.write";
    public const string Unmark = "triage.unmark";

    public const string Complete = DesktopCyclePolicy.Complete;
    public const string Escalate = DesktopCyclePolicy.Escalate;
    public const string Halt = DesktopCyclePolicy.Halt;

    public const int MaxSteps = 30;
    public const int MaxReviewRounds = 2;
    public const byte MaxRetries = 2;

    public static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);

    public static bool IsTerminalStage(string stage) => stage is Complete or Escalate or Halt;

    // ── Start ───────────────────────────────────────────────────────────

    public static DesktopTriageState Initial(string issueJson, string? protocolVersion = null)
    {
        var issue = DesktopCyclePolicy.ParseIssue(issueJson);
        var state = new DesktopTriageState
        {
            Stage = Mark,
            ProtocolVersion = string.Equals(protocolVersion, "v2", StringComparison.OrdinalIgnoreCase) ? "v2" : BrainCellWire.ProtocolVersion,
        };
        // Children (and anything already triaged) are never triaged again.
        return TriageLabels.SkipTriage(issue.Labels)
            ? Terminal(state, Complete, "already_triaged", "The issue is already triaged or ineligible for triage.")
            : state;
    }

    // Forward a fixed eligibility marker in place of the issue fields. The original
    // issue and human labels are only needed by the local Desktop client.
    public static string SafeIssueJson(IssueContext issue)
        => BrainCellWire.Serialize(new IssueContext
        {
            Title = "Desktop triage issue",
            Labels = TriageLabels.SkipTriage(issue.Labels) ? [TriageLabels.NeedsHuman] : [],
        });

    public static string ReceiptJsonFor(StepReceipt receipt)
    {
        var triage = receipt.Triage;
        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = receipt.Status,
            ReviewApproved = receipt.ReviewApproved,
            Triage = triage is null ? null : new TriageReceipt
            {
                Clarity = triage.Clarity is "clear" or "ambiguous" ? triage.Clarity : null,
                Kind = TriageVocabulary.TryParseKind(triage.Kind, out var kind) ? kind.ToWire() : null,
                Priority = TriageVocabulary.TryParsePriority(triage.Priority, out var priority) ? priority.ToLabel() : null,
                Automation = TriageVocabulary.TryParseAutomation(triage.Automation, out var automation) ? automation.ToLabel() : null,
                Split = triage.Split,
                ChildCount = triage.ChildCount,
                CauseUnknown = triage.CauseUnknown,
            },
        });
    }

    private static string ReviewStage(int index) => ReviewPrefix + s_panelRoles[index];

    // ── What the current stage hands out ────────────────────────────────

    public static string? StepJsonFor(DesktopTriageState s)
        => s.IsTerminal || s.PendingWait is not null ? null : BrainCellWire.Serialize(StepFor(s));

    public static InternalStep StepFor(DesktopTriageState s)
    {
        var read = new[] { "read", "grep", "glob" };
        var (role, tier, goal, checks, calls) = s.Stage switch
        {
            Mark => (BrainRole.Orchestrator, ModelTier.Fast,
                $"Add the label `{TriageLabels.Triaging}` to the issue on the project's tracker.",
                new List<string> { "label added" },
                new List<ExactCall>()),
            Context => (BrainRole.Planner, ModelTier.Balanced,
                "Gather the context for triage: read the code and docs the issue touches and write a Findings document (affected areas, related code, risks). Keep it on this computer.",
                new List<string> { "findings document written" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Balanced, read, 24) }),
            Score => (BrainRole.Planner, ModelTier.Balanced,
                "Score how unclear the issue is, using the findings. Report triage.clarity = clear or ambiguous (ambiguous when a reasonable engineer would have to guess what is wanted).",
                new List<string> { "triage.clarity reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Balanced, read, 8) }),
            Ask => (BrainRole.Planner, ModelTier.Balanced,
                "Write 1 to 5 clarifying questions that would remove the guesswork, and show them to the user in the triage thread.",
                new List<string> { "1 to 5 questions shown to the user" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Balanced, read, 8) }),
            Fold => (BrainRole.Planner, ModelTier.Balanced,
                "Fold the user's answers into one clarified requirement document. Later steps read it instead of the raw issue.",
                new List<string> { "clarified requirement written" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Balanced, read, 8) }),
            Criteria => (BrainRole.Planner, ModelTier.Balanced,
                "If the issue has no acceptance criteria, write them (testable, one per line). If it already has them, report done.",
                new List<string> { "acceptance criteria exist" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Balanced, read, 8) }),
            Draft => (BrainRole.Planner, ModelTier.Frontier,
                "Draft the triage decision from the requirement, the findings and the acceptance criteria. Report triage.kind ("
                + KindList + "), triage.priority (p0..p3), triage.automation (auto | assist | needs-human), triage.split (true when the work has two or more parts that can be built and reviewed on their own) and triage.cause_unknown (true when the issue is a bug whose cause is not known). Labels people set on the issue are hints only.",
                new List<string> { "triage.kind, triage.priority, triage.automation and triage.split reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, read, 12) }),
            var stage when stage == ReviewStage(s.ReviewIndex) => (BrainRole.Reviewer, ModelTier.Frontier,
                $"Review the draft triage decision from the {s_panelRoles[s.ReviewIndex]} perspective. Report your own verdict as review_approved. Keep any concerns on this computer.",
                new List<string> { "review_approved reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, read, 16) }),
            Decompose => (BrainRole.Planner, ModelTier.Frontier,
                $"Break the issue into {TriageFlowLimits.MinChildren} to {TriageFlowLimits.MaxChildren} child issues that can each be built and reviewed on their own, each with its own acceptance criteria and the children it depends on. Reuse the findings; do not gather context again. Report triage.child_count.",
                new List<string> { "triage.child_count reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, read, 16) }),
            CreateChildren => (BrainRole.Orchestrator, ModelTier.Fast,
                "Create each child issue on the project's tracker, blockers first. Give every child these labels: "
                + string.Join(", ", ChildLabels(s)) + ". Link each child to this issue as its parent, and mark it blocked by the children it depends on. Then run a context scan scoped to each child and keep its findings with the child. Report triage.child_count = children created.",
                new List<string> { "every child created with labels, parent and blocked-by links", "triage.child_count reported" },
                new List<ExactCall>()),
            WriteLabels => (BrainRole.Orchestrator, ModelTier.Fast,
                LabelsGoal(s),
                new List<string> { "labels written" },
                new List<ExactCall>()),
            Unmark => (BrainRole.Orchestrator, ModelTier.Fast,
                $"Remove the label `{TriageLabels.Triaging}` from the issue on the project's tracker. Report success if it is already absent.",
                new List<string> { $"`{TriageLabels.Triaging}` is absent" },
                new List<ExactCall>()),
            _ => throw new InvalidOperationException($"Stage '{s.Stage}' has no step."),
        };

        return new InternalStep
        {
            StageId = s.Stage,
            Role = role,
            RecommendedTier = tier,
            Brief = Brief(s, goal),
            AcceptanceChecks = checks,
            ExactCalls = calls,
            MaxRetries = MaxRetries,
        };
    }

    // ── Where a receipt leads ───────────────────────────────────────────

    public static DesktopTriageState Advance(DesktopTriageState s, string outcome, string? receiptJson)
    {
        if (s.IsTerminal) return s;
        var next = s with { Steps = s.Steps + 1, PendingWait = null };

        if (outcome == WaitForDesktopStepActivity.OutcomeExpired)
        {
            var reason = s.IsV2 ? "wait_expired" : "run_expired";
            return s.Stage == Unmark
                ? Terminal(next, Escalate, "marker_not_removed", "Triage could not remove the tracker marker.")
                : Go(next with { ReasonCode = reason }, Unmark);
        }

        // v1 only: v2 triage has no step cap.
        if (!s.IsV2 && next.Steps > MaxSteps && s.Stage is not (WriteLabels or Unmark))
            return Fail(next, "step_budget_exhausted");

        if (outcome != WaitForDesktopStepActivity.OutcomeSucceeded)
            return Retry(next, outcome);

        var triage = ReadTriage(receiptJson);
        switch (s.Stage)
        {
            case Mark: return Go(next, Context);
            case Context: return Go(next, Score);

            case Score:
                if (triage.Clarity is not ("clear" or "ambiguous")) return Retry(next, WaitForDesktopStepActivity.OutcomeNeedsRevision);
                if (triage.Clarity == "clear") return Go(next, Criteria);
                // v1 clients cannot be asked: carry on as written.
                return s.IsV2 ? Go(next, Ask) : Go(next with { Assumed = true }, Criteria);

            case Ask:
                return PauseForAnswers(next);

            case Fold: return Go(next, Criteria);
            case Criteria: return Go(next, Draft);

            case Draft:
                if (!TriageVocabulary.TryParseKind(triage.Kind, out var kind)
                    || !TriageVocabulary.TryParsePriority(triage.Priority, out var priority)
                    || !TriageVocabulary.TryParseAutomation(triage.Automation, out var automation))
                    return Retry(next, WaitForDesktopStepActivity.OutcomeNeedsRevision);
                return Go(next with
                {
                    Kind = kind.ToWire(),
                    Priority = priority.ToLabel(),
                    Automation = automation.ToLabel(),
                    Split = triage.Split == true,
                    CauseUnknown = triage.CauseUnknown == true,
                    ReviewApprovals = 0,
                    ReviewIndex = 0,
                }, ReviewStage(0));

            case var stage when stage == ReviewStage(s.ReviewIndex):
                var vote = ReadReviewVote(receiptJson);
                if (vote is null) return Retry(next, WaitForDesktopStepActivity.OutcomeNeedsRevision);
                var approvals = next.ReviewApprovals + (vote.Value ? 1 : 0);
                var index = next.ReviewIndex + 1;
                if (index < s_panelRoles.Length)
                    return Go(next with { ReviewApprovals = approvals, ReviewIndex = index }, ReviewStage(index));
                if (approvals > s_panelRoles.Length / 2)
                {
                    var approved = next with { IsRevision = false };
                    return approved.Split && !string.Equals(TriageVocabulary.StripTammaPrefix(approved.Automation), "needs-human", StringComparison.Ordinal)
                        ? Go(approved, Decompose)
                        : ToLabels(approved, null);
                }
                return next.ReviewRounds >= MaxReviewRounds
                    ? ToLabels(next, "decision_not_accepted")
                    : Go(next with { ReviewRounds = next.ReviewRounds + 1, IsRevision = true }, Draft);

            case Decompose:
                // Fewer than 2 or more than 8 pieces: keep it as one issue.
                return triage.ChildCount is >= TriageFlowLimits.MinChildren and <= TriageFlowLimits.MaxChildren
                    ? Go(next with { ChildCount = triage.ChildCount.Value }, CreateChildren)
                    : ToLabels(next with { Split = false }, null);

            case CreateChildren:
                return triage.ChildCount == next.ChildCount
                    ? ToLabels(next, null)
                    : ToLabels(next, "step_failed");

            case WriteLabels:
                return Go(next, Unmark);

            case Unmark:
                return s.ReasonCode switch
                {
                    "wait_expired" or "run_expired" => Terminal(next, Halt, s.ReasonCode, "Client suspension window expired."),
                    "labels_not_written" => Terminal(next, Escalate, s.ReasonCode, "Triage could not write its labels."),
                    _ => Terminal(next, Complete, next.FallbackReason ?? "triaged", "Triage finished."),
                };

            default:
                return Terminal(next, Escalate, "unknown_stage", $"Unknown triage stage '{s.Stage}'.");
        }
    }

    /// <summary>The user's answer to the clarifying questions (no timeout on Desktop).</summary>
    public static DesktopTriageState ApplyHumanResponse(DesktopTriageState s, bool timedOut, string? choice)
    {
        if (s.IsTerminal) return s;
        var cleared = s with { PendingWait = null };
        if (timedOut || s.PendingWait is null)
            return Go(cleared with { Assumed = true }, Criteria);

        return (choice ?? "").Trim().ToLowerInvariant() switch
        {
            // The answer to a "step keeps failing" question: carry on with the counters starting over, or stop.
            "retry" => cleared with { IsRevision = true, Attempts = new Dictionary<string, int>() },
            "abort" => s.Stage switch
            {
                Unmark => Terminal(cleared, Escalate, "marker_not_removed", "Triage could not remove the tracker marker."),
                WriteLabels => Go(cleared with { ReasonCode = "labels_not_written" }, Unmark),
                _ => Fail(cleared, "step_failed"),
            },
            "answer" or "answered" => Go(cleared, Fold),
            "needs-human" or "needs_human" => ToLabels(cleared, "user_asked_for_human"),
            // skip (and anything else): carry on with the issue as written and note it.
            _ => Go(cleared with { Assumed = true }, Criteria),
        };
    }

    // ── Terminal directive ──────────────────────────────────────────────

    public static DesktopStepDirective TerminalDirective(DesktopTriageState s) => s.Stage switch
    {
        Complete => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Complete, StageId = "done",
            // Triage never starts work. It names desktop-debug for whoever starts work on the issue.
            // v1 clients keep the unit complete.
            NextWorkflowId = s.IsV2 && RoutesToDebug(s) ? DesktopDebugPolicy.WorkflowId : null,
        },
        Halt => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Halt, StageId = "done",
            ReasonCode = s.ReasonCode ?? "halted", Message = s.Message ?? "halted",
        },
        _ => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Escalate, StageId = s.LastStage ?? "done",
            ReasonCode = s.ReasonCode ?? "escalated", Message = s.Message ?? "escalated",
        },
    };

    /// <summary>A triaged (not fallback) decision for a bug whose cause is not known. A non-bug kind never routes.</summary>
    public static bool RoutesToDebug(DesktopTriageState s)
        => s.CauseUnknown && s.FallbackReason is null
           && TriageVocabulary.StripTammaPrefix(s.Kind) is "ui-bug" or "backend-bug" or "security-bug" or "investigation";

    public static string RunOutcomeOf(DesktopTriageState s) => s.Stage switch
    {
        Complete => "completed",
        Halt => "halted",
        _ => "escalated",
    };

    // ── Labels ──────────────────────────────────────────────────────────

    /// <summary>The labels for the state: the decision, or the fail-closed fallback.</summary>
    public static IReadOnlyList<string> LabelsFor(DesktopTriageState s, string? fallbackReason)
    {
        if (fallbackReason is "step_failed" or "step_budget_exhausted") return new[] { TriageLabels.Error };
        if (fallbackReason is not null) return new[] { TriageLabels.NeedsHuman };
        var labels = TriageLabels.ForDecision(s.Kind, s.Priority, s.Automation).ToList();
        if (s.Split && s.ChildCount > 0) labels.Add(TriageLabels.Split);
        return labels;
    }

    /// <summary>The labels each split child inherits: the parent's decision labels.</summary>
    public static IReadOnlyList<string> ChildLabels(DesktopTriageState s)
        => TriageLabels.ForDecision(s.Kind, s.Priority, s.Automation);

    // ── Helpers ─────────────────────────────────────────────────────────

    public static string Serialize(DesktopTriageState s) => JsonSerializer.Serialize(s, StateJson);

    public static DesktopTriageState Deserialize(string json)
        => JsonSerializer.Deserialize<DesktopTriageState>(json, StateJson)
           ?? throw new InvalidOperationException("Empty desktop triage state.");

    private const string KindList = "ui-bug | backend-bug | security-bug | feature | docs | design | test | investigation | chore | question";

    private static DesktopTriageState Go(DesktopTriageState s, string stage)
        => s with { Stage = stage, IsRevision = stage == s.Stage ? s.IsRevision : stage == Draft && s.IsRevision };

    private static DesktopTriageState ToLabels(DesktopTriageState s, string? fallbackReason)
        => s with
        {
            Stage = WriteLabels,
            FallbackReason = fallbackReason,
            Labels = LabelsFor(s, fallbackReason),
            IsRevision = false,
        };

    /// <summary>
    /// A step did not succeed: retry it up to <see cref="MaxRetries"/> times, then (v2) ask the
    /// person and carry on from the answer; "stop" or a v1 client fails closed to
    /// <c>labels.write</c> with <c>tamma:error</c>. A failing <c>labels.write</c>
    /// escalates (the marker could not be removed).
    /// </summary>
    private static DesktopTriageState Retry(DesktopTriageState s, string outcome)
    {
        var used = (s.Attempts.TryGetValue(s.Stage, out var a) ? a : 0) + 1;
        var attempts = new Dictionary<string, int>(s.Attempts) { [s.Stage] = used };
        var next = s with { Attempts = attempts, IsRevision = true };
        if (used <= MaxRetries) return next;
        // v2: ask the person and carry on from the answer, cleanup steps included.
        if (s.IsV2) return AskStepFailing(next);
        // v1 cannot be asked: fail closed as before.
        return s.Stage switch
        {
            Unmark => Terminal(next, Escalate, "marker_not_removed", "Triage could not remove the tracker marker."),
            WriteLabels => Go(next with { ReasonCode = "labels_not_written" }, Unmark),
            _ => Fail(next, "step_failed"),
        };
    }

    private static DesktopTriageState AskStepFailing(DesktopTriageState s)
    {
        var seq = s.WaitSeq + 1;
        return s with
        {
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{s.Stage}-{seq}",
                Kind = "escalation",
                ReasonCode = "step_failed",
                Question = $"Triage cannot get past its {s.Stage} step. Fix what stops it on this computer and continue, or stop and mark the issue with an error label?",
                Options = new[]
                {
                    new DesktopWaitOption("retry", "Continue: I fixed what stops it"),
                    new DesktopWaitOption("abort", "Stop triage"),
                },
                TimeoutSeconds = WaitForHumanResponseActivity.NoTimeout,
                OriginalReasonCode = "step_failed",
            },
        };
    }

    private static DesktopTriageState Fail(DesktopTriageState s, string reason)
        => ToLabels(s, reason);

    private static DesktopTriageState PauseForAnswers(DesktopTriageState s)
    {
        var seq = s.WaitSeq + 1;
        return s with
        {
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Ask}-{seq}",
                Kind = "question",
                ReasonCode = "clarifying_questions",
                Question = "Tamma has clarifying questions about this issue (shown in the triage thread). Answer them, skip to carry on as written, or hand the issue to a person.",
                Options = new[]
                {
                    new DesktopWaitOption("answer", "Answer the questions"),
                    new DesktopWaitOption("skip", "Skip: carry on as written"),
                    new DesktopWaitOption("needs-human", "Hand to a person"),
                },
                // The user answers when ready: no deadline on Desktop.
                TimeoutSeconds = WaitForHumanResponseActivity.NoTimeout,
            },
        };
    }

    private static DesktopTriageState Terminal(DesktopTriageState s, string stage, string reason, string message)
        => s with { Stage = stage, ReasonCode = reason, Message = message, LastStage = s.Stage, PendingWait = null };

    private sealed record TriageFields(string? Clarity, string? Kind, string? Priority, string? Automation, bool? Split, int? ChildCount, bool? CauseUnknown = null);

    private static TriageFields ReadTriage(string? receiptJson)
    {
        var empty = new TriageFields(null, null, null, null, null, null);
        if (string.IsNullOrWhiteSpace(receiptJson)) return empty;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("triage", out var t) || t.ValueKind != JsonValueKind.Object)
                return empty;
            string? Str(string name) => t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
            bool? Bool(string name) => t.TryGetProperty(name, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False ? v.GetBoolean() : null;
            int? Int(string name) => t.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var i) ? i : null;
            return new TriageFields(Str("clarity")?.Trim().ToLowerInvariant(), Str("kind"), Str("priority"), Str("automation"), Bool("split"), Int("child_count"), Bool("cause_unknown"));
        }
        catch (JsonException) { return empty; }
    }

    private static bool? ReadReviewVote(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("review_approved", out var r)
                   && r.ValueKind is JsonValueKind.True or JsonValueKind.False ? r.GetBoolean() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string LabelsGoal(DesktopTriageState s)
    {
        var sb = new StringBuilder();
        sb.Append("Write the triage result to the project's tracker. Add exactly these labels: ")
          .Append(string.Join(", ", s.Labels.Select(l => $"`{l}`")))
          .Append(". Do not add or remove any other label. ");
        sb.Append("Post one short comment that states the result");
        if (s.Assumed) sb.Append(" and notes that the clarifying questions were not answered, so triage took the issue as written");
        if (s.FallbackReason is not null) sb.Append(" and says a person needs to look at it");
        sb.Append('.');
        return sb.ToString();
    }

    /// <summary>The step brief: the goal and the run's closed values. No issue text — the computer has the issue.</summary>
    private static string Brief(DesktopTriageState s, string goal)
    {
        var sb = new StringBuilder();
        sb.Append("# Triage: ").Append(s.Stage).Append("\n\n").Append(goal).Append("\n\n");
        sb.Append("Triage never starts work on the issue. Work on the issue this run was started for.\n");
        if (s.Assumed) sb.Append("\nThe clarifying questions were not answered: take the issue as written.\n");
        if (s.Kind is not null)
            sb.Append("\nDecision so far: kind `").Append(s.Kind).Append("`, priority `").Append(s.Priority)
              .Append("`, automation `").Append(s.Automation).Append("`, split `")
              .Append(s.Split ? "true" : "false").Append("`.\n");
        if (s.IsRevision)
        {
            var attempt = Math.Max(s.ReviewRounds, s.Attempts.TryGetValue(s.Stage, out var a) ? a : 0);
            sb.Append("\n## Revision ").Append(attempt.ToString(CultureInfo.InvariantCulture))
              .Append("\n\nThe previous attempt was not accepted. Address the review concerns or report the missing fields.\n");
        }
        return sb.ToString();
    }
}

/// <summary>Split size limits shared by SaaS and Desktop triage.</summary>
public static class TriageFlowLimits
{
    public const int MinChildren = Workflows.Helpers.TriageFlowHelper.MinChildren;
    public const int MaxChildren = Workflows.Helpers.TriageFlowHelper.MaxChildren;
}
