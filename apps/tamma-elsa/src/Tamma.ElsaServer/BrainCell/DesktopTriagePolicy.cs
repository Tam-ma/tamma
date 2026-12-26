using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents.Types;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The state a <c>desktop-triage</c> run carries in one persisted variable. Immutable.
/// Holds only stage names, counters and closed label values — never issue text.
/// </summary>
public sealed record DesktopTriageState
{
    /// <summary>v1 step budget, from the flow definition (default <see cref="DesktopTriagePolicy.MaxSteps"/>).</summary>
    public int StepBudget { get; init; } = DesktopTriagePolicy.MaxSteps;

    /// <summary>Review rounds for the decision and the split, from the flow definition (default <see cref="DesktopTriagePolicy.MaxReviewRounds"/>).</summary>
    public int ReviewRoundLimit { get; init; } = DesktopTriagePolicy.MaxReviewRounds;

    /// <summary>Retries per stage, from the flow definition (default <see cref="DesktopTriagePolicy.MaxRetries"/>).</summary>
    public int RetryLimit { get; init; } = DesktopTriagePolicy.MaxRetries;

    public required string Stage { get; init; }
    public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;

    public int Steps { get; init; }
    public IReadOnlyDictionary<string, int> Attempts { get; init; } = new Dictionary<string, int>();

    /// <summary>Review rounds the decision went through (draft → review → revise).</summary>
    public int ReviewRounds { get; init; }
    public int ReviewIndex { get; init; }
    public int ReviewApprovals { get; init; }
    public bool IsRevision { get; init; }

    /// <summary>Review rounds the split decomposition went through (decompose → split.review.* → revise ≤2 → orchestrator).</summary>
    public int SplitReviewRounds { get; init; }
    public int SplitReviewIndex { get; init; }
    public int SplitReviewApprovals { get; init; }

    /// <summary>The clarifying questions were not answered; triage carries on as written.</summary>
    public bool Assumed { get; init; }

    /// <summary>What Tamma chose where nobody stated a preference. Never the person's answers.</summary>
    public IReadOnlyList<Assumption>? Assumptions { get; init; }

    /// <summary>Who gave each answer and asked for each change so far; never the text.</summary>
    public IReadOnlyList<SaidAtWait> Said { get; init; } = Array.Empty<SaidAtWait>();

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

    /// <summary>The last failed result as closed codes (stage, outcome).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastResultCode { get; init; }

    /// <summary>The result last answered with <c>retry</c>: the same result straight after asks the person.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnsweredResultCode { get; init; }

    /// <summary>An automatic retry keeps the counts and same-result checks apply (#910). Off on runs started before this change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeepCountsOnAutoRetry { get; init; }

    /// <summary>The result the Orchestrator already answered once (#910): if the exact same result returns again, only the person answers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SameResultAutoAnswered { get; init; }

    [JsonIgnore] public bool IsAtLeastV2 => BrainCellProtocolVersion.IsAtLeastV2(ProtocolVersion);
    [JsonIgnore] public bool IsV3 => BrainCellProtocolVersion.IsAtLeastV3(ProtocolVersion);
    /// <summary>True when the next visit to the current stage must run <c>check_effect</c> instead of blindly executing the step.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ForceEffectCheck { get; init; }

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
    public const string LegacySecurityReviewStage = "decision.review.security";
    public const string PentesterReviewStage = "decision.review.pentester";
    public const string ReviewVoteOutputSchema = "review_vote";

    private static readonly (string Name, BrainRole Role)[] s_panelSeats =
    [
        ("developer", BrainRole.Developer),
        ("tester", BrainRole.Tester),
        ("pentester", BrainRole.Pentester),
        ("devops", BrainRole.Devops),
    ];

    private const string SplitReviewPrefix = "split.review.";
    private static readonly (string Name, BrainRole Role)[] s_splitReviewSeats =
    [
        ("product_owner", BrainRole.ProductOwner),
        ("tester", BrainRole.Tester),
        ("pentester", BrainRole.Pentester),
        ("devops", BrainRole.Devops),
    ];

    internal static int PanelSeats => s_panelSeats.Length;
    internal static int SplitReviewSeats => s_splitReviewSeats.Length;

    public const string Decompose = "split.decompose";
    public const string SplitDecide = "split.decide";
    public const string CreateChildren = "split.create";
    public const string WriteLabels = "labels.write";
    public const string Unmark = "triage.unmark";

    /// <summary>What a passing receipt of <paramref name="stage"/> carries (<see cref="StageOutputs"/>); null for an unknown stage.</summary>
    public static IReadOnlyList<StageOutput>? OutputsOf(string stage)
    {
        var children = StageOutputs.Of("triage.child_count", TriageFlowLimits.MinChildren);
        return stage switch
        {
            Mark or Context or Ask or Fold or Criteria or WriteLabels or Unmark => StageOutputs.None,
            Score => new[] { StageOutputs.Of("triage.clarity", "clear") },
            Draft => new[]
            {
                StageOutputs.Of("triage.kind", TriageKind.Feature.ToWire()),
                StageOutputs.Of("triage.priority", TriagePriority.Normal.ToLabel()),
                StageOutputs.Of("triage.automation", TriageAutomation.TammaAuto.ToLabel()),
                StageOutputs.Of("triage.split", false),
                StageOutputs.Of("triage.cause_unknown", false),
            },
            Decompose or CreateChildren => new[] { children },
            _ when stage == SplitDecide
                   || s_panelSeats.Where((_, i) => stage == ReviewStage(i, v3: true) || stage == ReviewStage(i, v3: false)).Any()
                   || s_splitReviewSeats.Where((_, i) => stage == SplitReviewStage(i)).Any()
                => new[] { StageOutputs.ReviewApproved },
            _ => null,
        };
    }

    /// <summary>True for deterministic bookkeeping stages (orchestrator, zero LLM calls, <c>executed_role</c> omitted).</summary>
    public static bool IsBookkeepingStage(string? stage)
        => stage is Mark or CreateChildren or WriteLabels or Unmark;

    public const string Complete = DesktopCyclePolicy.Complete;
    public const string Escalate = DesktopCyclePolicy.Escalate;
    public const string Halt = DesktopCyclePolicy.Halt;

    public const int MaxSteps = 30;
    public const int MaxReviewRounds = 2;
    public const byte MaxRetries = 2;
    public const string SameResultAfterAnswer = "same_result_after_answer";

    public static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);

    public static bool IsTerminalStage(string stage) => stage is Complete or Escalate or Halt;

    // ── Start ───────────────────────────────────────────────────────────

    /// <summary>Safety ceilings the flow definition cannot raise past.</summary>
    public const int MaxStepBudget = 500;
    public const int MaxReviewRoundLimit = 10;
    public const int MaxRetryLimit = 10;

    public static DesktopTriageState Initial(
        string issueJson,
        string? protocolVersion = null,
        int stepBudget = MaxSteps,
        int reviewRoundLimit = MaxReviewRounds,
        int retryLimit = MaxRetries,
        bool keepCountsOnAutoRetry = true)
    {
        var issue = DesktopCyclePolicy.ParseIssue(issueJson);
        var state = new DesktopTriageState
        {
            Stage = Mark,
            Assumptions = issue.Assumptions,
            ProtocolVersion = BrainCellProtocolVersion.Normalize(protocolVersion),
            StepBudget = Math.Clamp(stepBudget, 1, MaxStepBudget),
            ReviewRoundLimit = Math.Clamp(reviewRoundLimit, 0, MaxReviewRoundLimit),
            RetryLimit = Math.Clamp(retryLimit, 0, MaxRetryLimit),
            KeepCountsOnAutoRetry = keepCountsOnAutoRetry,
        };
        // Children (and anything already triaged) are never triaged again.
        return TriageLabels.SkipTriage(issue.Labels)
            ? Terminal(state, Complete, "already_triaged", "The issue is already triaged or ineligible for triage.")
            : state;
    }

    // Forward a fixed eligibility marker, and what was assumed so far, in place of the issue fields. The original
    // issue and human labels are only needed by the local Desktop client.
    public static string SafeIssueJson(IssueContext issue)
        => BrainCellWire.Serialize(new IssueContext
        {
            Title = "Desktop triage issue",
            Labels = TriageLabels.SkipTriage(issue.Labels) ? [TriageLabels.NeedsHuman] : [],
            Assumptions = issue.Assumptions,
        });

    public static string ReceiptJsonFor(StepReceipt receipt, string? stageId = null)
    {
        var triage = receipt.Triage;
        // D15-1 / D15-2: preserve executed_role on AI turns; omit (null) on bookkeeping steps.
        var executedRole = stageId is not null && IsBookkeepingStage(stageId)
            ? null
            : receipt.ExecutedRole;
        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = receipt.Status,
            ReviewApproved = receipt.ReviewApproved,
            ExecutedRole = executedRole,
            Assumptions = receipt.Assumptions,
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

    /// <summary>
    /// The stage id of decision-review seat <paramref name="index"/>. v1/v2 Desktops only know
    /// <c>decision.review.security</c> for the third seat (Desktop's triage.rs drops a vote on any
    /// other id), so they keep it; v3 runs get the canonical <c>decision.review.pentester</c>.
    /// </summary>
    public static string ReviewStage(int index, bool v3)
        => !v3 && s_panelSeats[index].Role == BrainRole.Pentester
            ? LegacySecurityReviewStage
            : ReviewPrefix + s_panelSeats[index].Name;
    public static string SplitReviewStage(int index) => SplitReviewPrefix + s_splitReviewSeats[index].Name;

    private static bool IsCurrentDecisionReviewStage(string stage, int reviewIndex)
        => reviewIndex >= 0 && reviewIndex < s_panelSeats.Length
           && (string.Equals(stage, ReviewPrefix + s_panelSeats[reviewIndex].Name, StringComparison.Ordinal)
               || (s_panelSeats[reviewIndex].Role == BrainRole.Pentester
                   && string.Equals(stage, LegacySecurityReviewStage, StringComparison.Ordinal)));

    private static bool IsCurrentSplitReviewStage(string stage, int splitReviewIndex)
        => splitReviewIndex >= 0 && splitReviewIndex < s_splitReviewSeats.Length
           && string.Equals(stage, SplitReviewStage(splitReviewIndex), StringComparison.Ordinal);

    private static bool IsVoteStage(string stage, int reviewIndex, int splitReviewIndex)
        => IsCurrentDecisionReviewStage(stage, reviewIndex)
           || IsCurrentSplitReviewStage(stage, splitReviewIndex)
           || string.Equals(stage, SplitDecide, StringComparison.Ordinal);

    private static string TriageLensFor(string seatName)
    {
        var agentRole = AgentRoleExtensions.Parse(seatName);
        return RolePhaseMap.GetTriageActionForRole(agentRole).ToWire();
    }

    // ── What the current stage hands out ────────────────────────────────

    public static string? StepJsonFor(DesktopTriageState s)
        => s.IsTerminal || s.PendingWait is not null ? null : BrainCellWire.Serialize(StepFor(s));

    public static InternalStep StepFor(DesktopTriageState s)
    {
        var read = new[] { "read", "grep", "glob" };
        bool? reviewVote = null;
        string? outputSchema = null;
        IReadOnlyList<string>? labels = null;
        var (role, tier, goal, checks, calls) = s.Stage switch
        {
            Mark => (BrainRole.Orchestrator, ModelTier.Fast,
                $"Add the label `{TriageLabels.Triaging}` to the issue on the project's tracker.",
                new List<string> { "label added" },
                new List<ExactCall>()),
            Context => (BrainRole.Developer, ModelTier.Balanced,
                "Gather the context for triage (`triage-context-scan`): read the code and docs the issue touches and write a Findings document (affected areas, related code, risks). Keep it on this computer.",
                new List<string> { "findings document written" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Balanced, read) }),
            Score => (BrainRole.ProductOwner, ModelTier.Balanced,
                "Score how unclear the issue is, using the findings. Report triage.clarity = clear or ambiguous (ambiguous when a reasonable engineer would have to guess what is wanted).",
                new List<string> { "triage.clarity reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.ProductOwner, ModelTier.Balanced, read) }),
            Ask => (BrainRole.ProductOwner, ModelTier.Balanced,
                "Write 1 to 5 clarifying questions that would remove the guesswork, and show them to the user in the triage thread." + DesktopAssumptions.AskRule,
                new List<string> { "1 to 5 questions shown to the user" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.ProductOwner, ModelTier.Balanced, read) }),
            Fold => (BrainRole.ProductOwner, ModelTier.Balanced,
                $"Fold the {DesktopAuthors.Name(s.Said.LastOrDefault()?.By)}'s answers into one clarified requirement document. Later steps read it with the original issue."
                + DesktopAssumptions.RecordRule,
                new List<string> { "clarified requirement written" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.ProductOwner, ModelTier.Balanced, read) }),
            Criteria => (BrainRole.ProductOwner, ModelTier.Balanced,
                "If the issue has no acceptance criteria, write them (testable, one per line). If it already has them, report done."
                + DesktopAssumptions.CriteriaRule + DesktopAssumptions.RecordRule,
                new List<string> { "acceptance criteria exist" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.ProductOwner, ModelTier.Balanced, read) }),
            Draft => (BrainRole.ProductOwner, ModelTier.Frontier,
                "Draft the triage decision from the requirement, the findings and the acceptance criteria. Report triage.kind ("
                + KindList + "), triage.priority (p0..p3), triage.automation (auto | assist | needs-human), triage.split (true when the work has two or more parts that can be built and reviewed on their own) and triage.cause_unknown (true when the issue is a bug whose cause is not known). Labels people set on the issue are hints only."
                + DesktopAssumptions.RecordRule,
                new List<string> { "triage.kind, triage.priority, triage.automation and triage.split reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.ProductOwner, ModelTier.Frontier, read) }),
            var stage when IsCurrentDecisionReviewStage(stage, s.ReviewIndex) => BuildDecisionReviewStep(s.ReviewIndex, s.IsV3, read, out reviewVote, out outputSchema),
            Decompose => (BrainRole.Developer, ModelTier.Frontier,
                $"Break the issue into {TriageFlowLimits.MinChildren} to {TriageFlowLimits.MaxChildren} ordered child issues that can each be built and reviewed on their own, each with its own acceptance criteria and the children it depends on. Reuse the findings; do not gather context again. Report triage.child_count."
                + " Give each child the assumptions it rests on, marked as Tamma's own choices.",
                new List<string> { "triage.child_count reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Developer, ModelTier.Frontier, read) }),
            var stage when IsCurrentSplitReviewStage(stage, s.SplitReviewIndex) => BuildSplitReviewStep(s.SplitReviewIndex, read, out reviewVote, out outputSchema),
            SplitDecide => BuildSplitDecideStep(read, out reviewVote, out outputSchema),
            CreateChildren => (BrainRole.Orchestrator, ModelTier.Fast,
                "Create each child issue on the project's tracker, blockers first. Give every child these labels: "
                + string.Join(", ", ChildLabels(s)) + ". Link each child to this issue as its parent, and mark it blocked by the children it depends on. Then run a context scan scoped to each child and keep its findings with the child. Report triage.child_count = children created.",
                new List<string> { "every child created with labels, parent and blocked-by links", "triage.child_count reported" },
                new List<ExactCall>()),
            WriteLabels => BuildWriteLabelsStep(s, out labels),
            Unmark => (BrainRole.Orchestrator, ModelTier.Fast,
                $"Remove the label `{TriageLabels.Triaging}` from the issue on the project's tracker. Report success if it is already absent.",
                new List<string> { $"`{TriageLabels.Triaging}` is absent" },
                new List<ExactCall>()),
            _ => throw new InvalidOperationException($"Stage '{s.Stage}' has no step."),
        };

        // v1/v2 Desktop builds only know planner/reviewer/orchestrator and no review_vote,
        // output_schema, or structured labels: they keep the exact v2 wire. Canonical seats
        // and Brain-supplied labels go to v3 runs only.
        if (!s.IsV3)
        {
            var legacy = LegacyRole(role, reviewVote == true);
            role = legacy;
            calls = calls.Select(c => c is ExactCall.ProviderTurn t ? t with { Role = legacy } : c).ToList();
            reviewVote = null;
            outputSchema = null;
            labels = null;
        }

        return new InternalStep
        {
            StageId = s.Stage,
            Role = role,
            RecommendedTier = tier,
            Brief = Brief(s, goal),
            AcceptanceChecks = checks,
            ExactCalls = calls,
            MaxRetries = (byte)s.RetryLimit,
            ReviewVote = reviewVote,
            OutputSchema = outputSchema,
            Labels = labels,
        };
    }

    private static (BrainRole Role, ModelTier Tier, string Goal, List<string> Checks, List<ExactCall> Calls)
        BuildWriteLabelsStep(DesktopTriageState s, out IReadOnlyList<string>? labels)
    {
        var validated = TriageLabels.ValidateFinalLabels(s.Labels);
        labels = validated;
        var goalLabels = s.IsV3 ? validated : s.Labels;
        return (BrainRole.Orchestrator, ModelTier.Fast,
            LabelsGoal(s, goalLabels),
            new List<string> { "labels written" },
            new List<ExactCall>());
    }

    /// <summary>The v1/v2 role for a step: bookkeeping stays orchestrator, votes are reviewer, the rest planner.</summary>
    private static BrainRole LegacyRole(BrainRole role, bool isVote)
        => role == BrainRole.Orchestrator && !isVote ? BrainRole.Orchestrator
            : isVote ? BrainRole.Reviewer
            : BrainRole.Planner;

    private static (BrainRole Role, ModelTier Tier, string Goal, List<string> Checks, List<ExactCall> Calls)
        BuildDecisionReviewStep(int reviewIndex, bool v3, string[] readTools, out bool? reviewVote, out string? outputSchema)
    {
        var (seatName, seatRole) = s_panelSeats[reviewIndex];
        reviewVote = true;
        outputSchema = ReviewVoteOutputSchema;
        // v1/v2: the brief as those Desktops always had it (the seat is `security` there).
        var goal = v3
            ? $"Review the draft triage decision from the {seatName} perspective (`{TriageLensFor(seatName)}`). Report your own verdict as review_approved. Keep any concerns on this computer."
            : $"Review the draft triage decision from the {(seatRole == BrainRole.Pentester ? "security" : seatName)} perspective. Report your own verdict as review_approved. Keep any concerns on this computer.";
        return (seatRole, ModelTier.Frontier,
            goal + DesktopAssumptions.CheckRule + DesktopAssumptions.RequestOnComputer,
            new List<string> { "review_approved reported" },
            new List<ExactCall> { new ExactCall.ProviderTurn(seatRole, ModelTier.Frontier, readTools) });
    }

    private static (BrainRole Role, ModelTier Tier, string Goal, List<string> Checks, List<ExactCall> Calls)
        BuildSplitReviewStep(int splitReviewIndex, string[] readTools, out bool? reviewVote, out string? outputSchema)
    {
        var (seatName, seatRole) = s_splitReviewSeats[splitReviewIndex];
        reviewVote = true;
        outputSchema = ReviewVoteOutputSchema;
        return (seatRole, ModelTier.Frontier,
            $"Review the proposed split decomposition from the {seatName} perspective. Verify the child issues are well-scoped, properly ordered, and independently testable. Report your verdict as review_approved."
            + DesktopAssumptions.CheckRule + DesktopAssumptions.RequestOnComputer,
            new List<string> { "review_approved reported" },
            new List<ExactCall> { new ExactCall.ProviderTurn(seatRole, ModelTier.Frontier, readTools) });
    }

    private static (BrainRole Role, ModelTier Tier, string Goal, List<string> Checks, List<ExactCall> Calls)
        BuildSplitDecideStep(string[] readTools, out bool? reviewVote, out string? outputSchema)
    {
        reviewVote = true;
        outputSchema = ReviewVoteOutputSchema;
        return (BrainRole.Orchestrator, ModelTier.Frontier,
            "The triage team did not reach majority agreement on the split decomposition after the review rounds. Decide whether to proceed with the proposed split (review_approved: true) or keep this as a single issue (review_approved: false)."
            + DesktopAssumptions.CheckRule + DesktopAssumptions.RequestOnComputer,
            new List<string> { "review_approved reported" },
            new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Orchestrator, ModelTier.Frontier, readTools) });
    }

    // ── Where a receipt leads ───────────────────────────────────────────

    public static DesktopTriageState Advance(
        DesktopTriageState s, string outcome, string? receiptJson, string? lastingErrorReason = null)
    {
        if (s.IsTerminal) return s;
        var next = s with { Steps = s.Steps + 1, PendingWait = null };

        if (outcome == WaitForDesktopStepActivity.OutcomeExpired)
        {
            var reason = s.IsAtLeastV2 ? "wait_expired" : "run_expired";
            return s.Stage == Unmark
                ? Terminal(next, Escalate, "marker_not_removed", "Triage could not remove the tracker marker.")
                : Go(next with { ReasonCode = reason }, Unmark);
        }

        if (outcome == WaitForDesktopStepActivity.OutcomeFailed && !string.IsNullOrWhiteSpace(lastingErrorReason))
        {
            var route = LastingErrorRouter.Route(lastingErrorReason, orchestratorAuthorized: false);
            var result = $"{s.Stage}|{route.ReasonCode}";
            var same = s.KeepCountsOnAutoRetry && s.AnsweredResultCode == result;
            var tracked = next with
            {
                ForceEffectCheck = false,
                LastResultCode = s.KeepCountsOnAutoRetry ? result : s.LastResultCode,
                AnsweredResultCode = same ? result : null,
                SameResultAutoAnswered = s.SameResultAutoAnswered == result ? result : null,
            };
            if (route.Target == LastingErrorTarget.Stop)
                return s.Stage == Unmark
                    ? Terminal(tracked, Escalate, "marker_not_removed", "Triage could not remove the tracker marker.")
                    : Fail(tracked, route.ReasonCode);
            var isRiskyStop = route.ReasonCode is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied;
            var options = isRiskyStop ? AutomaticAnswers.RiskyUnverifiedOptions() : null;
            if (s.IsAtLeastV2)
            {
                if (same)
                {
                    var personOnly = s.SameResultAutoAnswered == result;
                    return AskStepWait(tracked, SameResultAfterAnswer,
                        AutomaticAnswers.FormatLastingErrorQuestion(s.Stage, route.ReasonCode),
                        personOnly: personOnly, automaticRound: !personOnly, options: options, originalReason: route.ReasonCode);
                }
                return AskStepWait(tracked, route.ReasonCode, AutomaticAnswers.FormatLastingErrorQuestion(s.Stage, route.ReasonCode),
                    options: options, originalReason: route.ReasonCode);
            }
            return s.Stage switch
            {
                Unmark => Terminal(tracked, Escalate, "marker_not_removed", "Triage could not remove the tracker marker."),
                WriteLabels => Go(tracked with { ReasonCode = "labels_not_written" }, Unmark),
                _ => Fail(tracked, route.ReasonCode),
            };
        }

        // v1 only: v2+ triage has no step cap.
        if (!s.IsAtLeastV2 && next.Steps > s.StepBudget && s.Stage is not (WriteLabels or Unmark))
            return Fail(next, "step_budget_exhausted");

        // WaitForDesktopStepActivity routes a succeeded receipt with review_approved: false to
        // OutcomeNeedsRevision; on vote stages that is a valid reject vote, not a step failure.
        var isValidVoteRejection = IsVoteStage(s.Stage, s.ReviewIndex, s.SplitReviewIndex)
            && outcome == WaitForDesktopStepActivity.OutcomeNeedsRevision
            && string.Equals(ReadReceiptStatus(receiptJson), "succeeded", StringComparison.Ordinal)
            && ReadReviewVote(receiptJson) == false;
        if (outcome != WaitForDesktopStepActivity.OutcomeSucceeded && !isValidVoteRejection)
            return Retry(next, outcome);
        // v3: a vote cast under another seat's role is not this seat's vote.
        if (s.IsV3 && ExpectedVoteRole(s) is { } seatRole
            && ReadExecutedRole(receiptJson) is { } executed && executed != seatRole)
            return Retry(next, WaitForDesktopStepActivity.OutcomeNeedsRevision);

        if (DesktopAssumptions.Of(receiptJson) is { Count: > 0 } assumed)
            next = next with { Assumptions = DesktopAssumptions.Merge(s.Assumptions, assumed) };
        var triage = ReadTriage(receiptJson);
        switch (s.Stage)
        {
            case Mark: return Go(next, Context);
            case Context: return Go(next, Score);

            case Score:
                if (triage.Clarity is not ("clear" or "ambiguous")) return Retry(next, WaitForDesktopStepActivity.OutcomeNeedsRevision);
                if (triage.Clarity == "clear") return Go(next, Criteria);
                // v1 clients cannot be asked: carry on as written.
                return s.IsAtLeastV2 ? Go(next, Ask) : Go(next with { Assumed = true }, Criteria);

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
                }, ReviewStage(0, s.IsV3));

            case var stage when IsCurrentDecisionReviewStage(stage, s.ReviewIndex):
            {
                var vote = ReadReviewVote(receiptJson);
                if (vote is null) return Retry(next, WaitForDesktopStepActivity.OutcomeNeedsRevision);
                var approvals = next.ReviewApprovals + (vote.Value ? 1 : 0);
                var index = next.ReviewIndex + 1;
                if (index < s_panelSeats.Length)
                    return Go(next with { ReviewApprovals = approvals, ReviewIndex = index }, ReviewStage(index, s.IsV3));
                if (approvals > s_panelSeats.Length / 2)
                {
                    var approved = next with { IsRevision = false, SplitReviewRounds = 0, SplitReviewIndex = 0, SplitReviewApprovals = 0 };
                    return approved.Split && !string.Equals(TriageVocabulary.StripTammaPrefix(approved.Automation), "needs-human", StringComparison.Ordinal)
                        ? Go(approved, Decompose)
                        : ToLabels(approved, null);
                }
                return next.ReviewRounds >= s.ReviewRoundLimit
                    ? ToLabels(next, "decision_not_accepted")
                    : Go(next with { ReviewRounds = next.ReviewRounds + 1, IsRevision = true }, Draft);
            }

            case Decompose:
                // Fewer than 2 or more than 8 pieces: keep it as one issue.
                if (triage.ChildCount is not (>= TriageFlowLimits.MinChildren and <= TriageFlowLimits.MaxChildren))
                    return ToLabels(next with { Split = false, ChildCount = 0 }, null);
                // v1/v2 Desktops have no split.review.* or split.decide stages: create the children
                // straight away, as they always did. The split review panel is v3 only.
                if (!s.IsV3)
                    return Go(next with { ChildCount = triage.ChildCount.Value }, CreateChildren);
                return Go(next with
                    {
                        ChildCount = triage.ChildCount.Value,
                        SplitReviewApprovals = 0,
                        SplitReviewIndex = 0,
                        IsRevision = false,
                    }, SplitReviewStage(0));

            case var stage when IsCurrentSplitReviewStage(stage, s.SplitReviewIndex):
            {
                var splitVote = ReadReviewVote(receiptJson);
                if (splitVote is null) return Retry(next, WaitForDesktopStepActivity.OutcomeNeedsRevision);
                var splitApprovals = next.SplitReviewApprovals + (splitVote.Value ? 1 : 0);
                var splitIndex = next.SplitReviewIndex + 1;
                if (splitIndex < s_splitReviewSeats.Length)
                    return Go(next with { SplitReviewApprovals = splitApprovals, SplitReviewIndex = splitIndex }, SplitReviewStage(splitIndex));
                if (splitApprovals > s_splitReviewSeats.Length / 2)
                    return Go(next with { IsRevision = false }, CreateChildren);
                return next.SplitReviewRounds >= s.ReviewRoundLimit
                    ? Go(next with { IsRevision = false }, SplitDecide)
                    : Go(next with { SplitReviewRounds = next.SplitReviewRounds + 1, IsRevision = true }, Decompose);
            }

            case SplitDecide:
            {
                var decideVote = ReadReviewVote(receiptJson);
                if (decideVote is null) return Retry(next, WaitForDesktopStepActivity.OutcomeNeedsRevision);
                return decideVote.Value
                    ? Go(next with { IsRevision = false }, CreateChildren)
                    : ToLabels(next with { Split = false, ChildCount = 0 }, null);
            }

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
    public static DesktopTriageState ApplyHumanResponse(
        DesktopTriageState s, bool timedOut, string? choice, string by = DesktopLoopSettle.ByPerson)
    {
        if (s.IsTerminal) return s;
        if (AutomaticAnswers.HandOver(s.PendingWait, timedOut, choice, by) is { } handed)
            return s with { PendingWait = handed };
        var cleared = s with { PendingWait = null };
        if (timedOut || s.PendingWait is null)
            return Go(cleared with { Assumed = true }, Criteria);

        var normalized = (choice ?? "").Trim().ToLowerInvariant();
        var isRiskyWait = s.PendingWait.OriginalReasonCode is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied
            || s.PendingWait.ReasonCode is StepErrorClassifier.RiskyActionUnverified or StepErrorClassifier.ActionAlreadyApplied;
        if (isRiskyWait)
        {
            if (normalized == AutomaticAnswers.ChoiceCheckAgain)
                return cleared with
                {
                    ForceEffectCheck = true,
                    AnsweredResultCode = s.LastResultCode,
                    SameResultAutoAnswered = s.KeepCountsOnAutoRetry && by != DesktopLoopSettle.ByPerson ? s.LastResultCode : null,
                };
            if (normalized == AutomaticAnswers.ChoiceConfirmDone && by == DesktopLoopSettle.ByPerson)
            {
                var confirmNote = $"Person confirmed external action at '{s.Stage}' already completed without automated verification.";
                var confirmed = cleared with
                {
                    ForceEffectCheck = false,
                    Said = DesktopAuthors.Add(cleared.Said, confirmNote, by),
                    AnsweredResultCode = null,
                    SameResultAutoAnswered = null,
                };
                return s.Stage switch
                {
                    Mark => Go(confirmed, Context),
                    WriteLabels => Go(confirmed, Unmark),
                    Unmark => Terminal(confirmed, Complete, "completed", "Triage completed after person confirmation."),
                    _ => confirmed with { IsRevision = true },
                };
            }
            return s.Stage switch
            {
                Unmark => Terminal(cleared, Escalate, "marker_not_removed", "Triage could not remove the tracker marker."),
                WriteLabels => Go(cleared with { ReasonCode = "labels_not_written" }, Unmark),
                _ => Fail(cleared, s.PendingWait.OriginalReasonCode ?? s.PendingWait.ReasonCode ?? "step_failed"),
            };
        }

        return normalized switch
        {
            // Only the person's retry starts the counts over (#910); an automatic retry keeps them.
            "retry" when !s.KeepCountsOnAutoRetry => cleared with { IsRevision = true, Attempts = new Dictionary<string, int>() },
            "retry" when by == DesktopLoopSettle.ByPerson => cleared with
            {
                IsRevision = true, Attempts = new Dictionary<string, int>(),
                AnsweredResultCode = s.PendingWait.Purpose == WaitPurposes.TechnicalStop ? s.LastResultCode : null,
                SameResultAutoAnswered = null,
            },
            "retry" => cleared with
            {
                IsRevision = true,
                AnsweredResultCode = s.PendingWait.Purpose == WaitPurposes.TechnicalStop ? s.LastResultCode : null,
                SameResultAutoAnswered = s.PendingWait.Purpose == WaitPurposes.TechnicalStop ? s.LastResultCode : null,
            },
            "abort" => s.Stage switch
            {
                Unmark => Terminal(cleared, Escalate, "marker_not_removed", "Triage could not remove the tracker marker."),
                WriteLabels => Go(cleared with { ReasonCode = "labels_not_written" }, Unmark),
                _ => Fail(cleared, "step_failed"),
            },
            "answer" or "answered" => Go(cleared with { Said = DesktopAuthors.Add(s.Said, "answers to the clarifying questions", by) }, Fold),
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
            NextWorkflowId = s.IsAtLeastV2 && RoutesToDebug(s) ? DesktopDebugPolicy.WorkflowId : null,
            AssumptionsJson = s.IsAtLeastV2 ? DesktopAssumptions.Json(s.Assumptions) : null,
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
        => s.CauseUnknown && s.FallbackReason is null && IsBugOrInvestigationKind(s.Kind);

    private static bool IsBugOrInvestigationKind(string? kind)
        => TriageVocabulary.StripTammaPrefix(kind) is "ui-bug" or "backend-bug" or "security-bug" or "investigation";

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
        if (s.IsV3 && s.CauseUnknown && IsBugOrInvestigationKind(s.Kind)) labels.Add(TriageLabels.CauseUnknown);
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

    /// <summary>
    /// Moves to <paramref name="stage"/>. Entering a stage anew (the next seat, or the same seat in
    /// a later review round) starts it with a fresh retry budget: <see cref="DesktopTriageState.Attempts"/>
    /// is keyed by stage id, so without the reset a seat's malformed votes from an earlier round
    /// would count against it in the next one.
    /// </summary>
    private static DesktopTriageState Go(DesktopTriageState s, string stage)
    {
        if (stage == s.Stage)
            return s with { Stage = stage };
        var attempts = s.Attempts;
        if (attempts.ContainsKey(stage))
        {
            var fresh = new Dictionary<string, int>(attempts);
            fresh.Remove(stage);
            attempts = fresh;
        }
        var clearedAnswered = s.AnsweredResultCode is { } r && r.StartsWith(s.Stage + "|", StringComparison.Ordinal) ? null : s.AnsweredResultCode;
        var clearedSameAuto = s.SameResultAutoAnswered is { } sr && sr.StartsWith(s.Stage + "|", StringComparison.Ordinal) ? null : s.SameResultAutoAnswered;
        return s with { Stage = stage, Attempts = attempts, AnsweredResultCode = clearedAnswered, SameResultAutoAnswered = clearedSameAuto, IsRevision = stage is Draft or Decompose && s.IsRevision };
    }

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
        var result = $"{s.Stage}|{outcome}";
        var same = s.KeepCountsOnAutoRetry && s.AnsweredResultCode == result;
        var next = s with
        {
            Attempts = attempts, IsRevision = true,
            LastResultCode = s.KeepCountsOnAutoRetry ? result : s.LastResultCode,
            AnsweredResultCode = same ? result : null,
            SameResultAutoAnswered = s.SameResultAutoAnswered == result ? result : null,
        };
        if (same && s.IsAtLeastV2)
        {
            var personOnly = s.SameResultAutoAnswered == result;
            return AskStepWait(next, SameResultAfterAnswer,
                $"Triage's {s.Stage} step came back the same right after your answer. Fix what stops it on this computer and continue, or stop and mark the issue with an error label?",
                personOnly: personOnly, automaticRound: !personOnly);
        }
        if (used <= s.RetryLimit) return next;
        // v2+: ask the person and carry on from the answer, cleanup steps included.
        if (s.IsAtLeastV2) return AskStepFailing(next);
        // v1 cannot be asked: fail closed as before.
        return s.Stage switch
        {
            Unmark => Terminal(next, Escalate, "marker_not_removed", "Triage could not remove the tracker marker."),
            WriteLabels => Go(next with { ReasonCode = "labels_not_written" }, Unmark),
            _ => Fail(next, "step_failed"),
        };
    }

    private static DesktopTriageState AskStepFailing(DesktopTriageState s) => AskStepWait(s, "step_failed", null);

    private static DesktopTriageState AskStepWait(
        DesktopTriageState s, string reason, string? question, bool personOnly = false, bool? automaticRound = null,
        IReadOnlyList<DesktopWaitOption>? options = null, string? originalReason = null)
    {
        var seq = s.WaitSeq + 1;
        return s with
        {
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{s.Stage}-{seq}",
                Kind = "escalation",
                Purpose = WaitPurposes.TechnicalStop,
                ReasonCode = reason,
                Question = question ?? $"Triage cannot get past its {s.Stage} step. Fix what stops it on this computer and continue, or stop and mark the issue with an error label?",
                Options = options ?? new[]
                {
                    new DesktopWaitOption("retry", "Continue: I fixed what stops it"),
                    new DesktopWaitOption("abort", "Stop triage"),
                },
                TimeoutSeconds = WaitForHumanResponseActivity.NoTimeout,
                OriginalReasonCode = originalReason ?? reason,
                PersonOnly = personOnly,
                AutomaticRound = automaticRound,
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
                Purpose = WaitPurposes.Question,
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

    /// <summary>The role the current vote stage's seat runs under, or <c>null</c> off vote stages.</summary>
    private static BrainRole? ExpectedVoteRole(DesktopTriageState s)
    {
        if (IsCurrentDecisionReviewStage(s.Stage, s.ReviewIndex)) return s_panelSeats[s.ReviewIndex].Role;
        if (IsCurrentSplitReviewStage(s.Stage, s.SplitReviewIndex)) return s_splitReviewSeats[s.SplitReviewIndex].Role;
        return s.Stage == SplitDecide ? BrainRole.Orchestrator : null;
    }

    private static BrainRole? ReadExecutedRole(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("executed_role", out var r)
                   && r.ValueKind == JsonValueKind.String
                   && BrainRoles.TryParseWire(r.GetString(), out var role) ? role : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? ReadReceiptStatus(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("status", out var s)
                   && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
        }
        catch (JsonException) { return null; }
    }

    private static string LabelsGoal(DesktopTriageState s, IReadOnlyList<string> labels)
    {
        var sb = new StringBuilder();
        sb.Append("Write the triage result to the project's tracker. Add exactly these labels: ")
          .Append(string.Join(", ", labels.Select(l => $"`{l}`")))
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
        sb.Append(DesktopAuthors.Section(s.Said)).Append(DesktopAssumptions.Section(s.Assumptions));
        if (s.IsRevision)
        {
            var attempt = Math.Max(Math.Max(s.ReviewRounds, s.SplitReviewRounds), s.Attempts.TryGetValue(s.Stage, out var a) ? a : 0);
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
