using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tamma.Activities.BrainCell;
using Tamma.Core.Debugging;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>One hypothesis of the current round: its id, rank and experiment result (null = not tested yet).</summary>
public sealed record DebugHypothesis(string Id, int Rank, string? Result = null);

/// <summary>
/// The state a <c>desktop-debug</c> run carries in one persisted variable. Immutable.
/// Holds stage names, counters, closed values, hypothesis ids and document hashes. Never the
/// symptom, the evidence, the hypotheses' text, the reproduction command or its output: those
/// stay on the computer.
/// </summary>
public sealed record DesktopDebugState
{
    /// <summary>The measured failure of the coding run that handed over: counts, ids and hashes. Null when a person started from a symptom.</summary>
    public MeasuredFailure? MeasuredFailure { get; init; }

    public required string Stage { get; init; }
    public string ProtocolVersion { get; init; } = BrainCellProtocolVersion.V2;

    [JsonIgnore] public bool IsAtLeastV2 => BrainCellProtocolVersion.IsAtLeastV2(ProtocolVersion);
    [JsonIgnore] public bool IsV3 => BrainCellProtocolVersion.IsAtLeastV3(ProtocolVersion);

    /// <summary>The fix's commit asks for approval, and the person can ask for a change there (<see cref="BrainCell.ApprovalChanges"/>). Without it such a receipt is an attempt that failed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApprovalChanges { get; init; }

    /// <summary>The change the person asked for at the fix's approval, until the fix is done.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApprovalRework? Rework { get; init; }

    /// <summary>The person approved the commit of the fix, which the step now makes.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CommitApproved { get; init; }

    /// <summary>The person wanted a change before the commit: the next approval of one is theirs, whether the work changed or not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CommitSentBack { get; init; }

    public int Steps { get; init; }

    /// <summary>Failed or unreadable receipts per stage (not "could not reproduce").</summary>
    public IReadOnlyDictionary<string, int> Attempts { get; init; } = new Dictionary<string, int>();
    public bool IsRevision { get; init; }

    public int WaitTimeoutSeconds { get; init; } = DesktopDebugPolicy.DefaultWaitTimeoutSeconds;

    // intake
    /// <summary><c>local</c> | <c>target_runtime</c> | <c>staging</c> | <c>prod</c>, once intake reported it.</summary>
    public string? Environment { get; init; }
    public int IntakeRounds { get; init; }
    public IReadOnlyList<DesktopWaitQuestion> OpenQuestions { get; init; } = Array.Empty<DesktopWaitQuestion>();
    public IReadOnlyList<string> AskedKeys { get; init; } = Array.Empty<string>();

    // gather ⇄ instrument
    public int InstrumentRounds { get; init; }
    public int MaxInstrumentRounds { get; init; } = DesktopDebugPolicy.DefaultMaxInstrumentRounds;

    /// <summary>Temporary traces or log lines were added for the hunt; the fix must say whether they were removed or kept.</summary>
    public bool InstrumentationAdded { get; init; }

    /// <summary><c>removed</c> | <c>kept</c>, as the fix reported.</summary>
    public string? InstrumentationDisposition { get; init; }

    /// <summary>What the last receipt was missing (closed codes), shown in the revision brief.</summary>
    public IReadOnlyList<string> Missing { get; init; } = Array.Empty<string>();

    /// <summary>The last result that was not accepted, as closed codes (stage, why, what was
    /// missing), never the reply's text: a reworded reply is still the same result.</summary>
    public string? LastResultCode { get; init; }

    /// <summary>The result the person answered "continue" to. If that result comes back before
    /// its stage succeeds or another result comes in between, Tamma asks again at once instead of
    /// spending a new round of attempts on it (port of tamma-desktop #538).</summary>
    public string? AnsweredResultCode { get; init; }

    /// <summary>Stages where an answer that was not the person's went past "blocked", since the last step that succeeded. There the next one is the person's.</summary>
    public IReadOnlyList<string> AutoRetriedStages { get; init; } = Array.Empty<string>();

    /// <summary>An automatic retry keeps the counts for any client; only the person's retry resets them (#910). Off on runs started before this change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeepCountsOnAutoRetry { get; init; }

    /// <summary>The result the Orchestrator already answered once (#910): if the exact same result returns again, only the person answers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SameResultAutoAnswered { get; init; }

    /// <summary>The client declared <see cref="BrainCellCapabilities.SettleChoices"/> at start.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SettleChoices { get; init; }

    /// <summary>The client declared <see cref="BrainCellCapabilities.MarkedAnswers"/> at start.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool MarkedAnswers { get; init; }

    /// <summary>What Tamma chose where nobody stated a preference. Never the person's answers.</summary>
    public IReadOnlyList<Assumption>? Assumptions { get; init; }

    /// <summary>
    /// The original request, only for a child of <c>desktop-coding</c>, which has it already. The report of a run
    /// a person starts stays on the computer (<see cref="DesktopDebugPolicy.SafeIssueJson"/>).
    /// </summary>
    public string? OriginalRequest { get; init; }

    /// <summary>Who gave each answer and asked for each change so far; never the text.</summary>
    public IReadOnlyList<SaidAtWait> Said { get; init; } = Array.Empty<SaidAtWait>();

    // reproduce
    public int ReproAttempts { get; init; }
    public int MaxReproAttempts { get; init; } = DesktopDebugPolicy.DefaultMaxReproAttempts;

    /// <summary>The user chose to go on without a reproduction.</summary>
    public bool NoRepro { get; init; }

    /// <summary>Who chose <see cref="NoRepro"/>; null in a run from before it was kept.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? NoReproBy { get; init; }

    /// <summary>The regression test and its failing run (hash only).</summary>
    public DesktopDocumentRef? Reproduction { get; init; }

    // hypothesize ⇄ experiment
    /// <summary>Hypothesis rounds started so far (shown as <c>round</c> by <c>/workflows/active</c>).</summary>
    public int Rounds { get; init; }
    public int MaxRounds { get; init; } = DesktopDebugPolicy.DefaultMaxRounds;
    public IReadOnlyList<DebugHypothesis> Hypotheses { get; init; } = Array.Empty<DebugHypothesis>();

    /// <summary>Hypotheses ruled out in earlier rounds (count only).</summary>
    public int RuledOut { get; init; }

    public string? ConfirmedId { get; init; }

    /// <summary>The experiment log that confirmed the cause (hash only).</summary>
    public DesktopDocumentRef? Evidence { get; init; }

    /// <summary>The root-cause document (hash only).</summary>
    public DesktopDocumentRef? RootCause { get; init; }

    /// <summary>The independent reviewer sent the root cause back.</summary>
    public bool RootCauseRejected { get; init; }

    /// <summary>
    /// The person sent a root cause back: no fix starts for another one until they approve it. A round that was only a proposed one
    /// does not set it. Always written: a saved run without it counts as sent back.
    /// </summary>
    public bool RootCauseRefusedByPerson { get; init; } = true;

    // fix ⇄ verify ⇄ review
    /// <summary>Times the fix was sent back by verify or review.</summary>
    public int FixRounds { get; init; }
    public int MaxFixRounds { get; init; } = DesktopDebugPolicy.DefaultMaxFixRounds;
    public DesktopDocumentRef? Fix { get; init; }

    /// <summary>Why the last fix was sent back (closed codes, e.g. <c>masking:catch_all</c>).</summary>
    public IReadOnlyList<string> Rejection { get; init; } = Array.Empty<string>();

    /// <summary>The review→fix loop (progress rule, <see cref="DesktopReviewProgress"/>): a review that
    /// sends a progressing fix back spends no fix round.</summary>
    public ReviewLoop? ReviewLoop { get; init; }

    /// <summary>The runaway guard for the review→fix loop (config; a last resort, not the normal stop).</summary>
    public int MaxReviewRounds { get; init; } = DesktopReviewProgress.DefaultMaxRounds;

    /// <summary>Clarify rounds at intake before gathering starts anyway, from the flow definition (default <see cref="DesktopDebugPolicy.MaxIntakeRounds"/>).</summary>
    public int IntakeRoundLimit { get; init; } = DesktopDebugPolicy.MaxIntakeRounds;

    /// <summary>Retries per stage before the run asks the person, from the flow definition (default <see cref="DesktopDebugPolicy.MaxRetries"/>).</summary>
    public int RetryLimit { get; init; } = DesktopDebugPolicy.MaxRetries;

    /// <summary>
    /// The fix kept being rejected and the flow went back to hypothesize. Cleared when the person answers.
    /// While set, the fix running out of rounds again asks the person.
    /// </summary>
    public bool Rehypothesized { get; init; }

    // settle (a capped review the reviewer still rejects)
    /// <summary>The current or last settle; ids, counts and closed values only.</summary>
    public ReviewSettle? Settle { get; init; }

    /// <summary>Extra revision rounds granted by settle, per reviewed stage (at most <see cref="DesktopReviewSettle.ExtraRounds"/>).</summary>
    public IReadOnlyDictionary<string, int> SettleExtraRounds { get; init; } = new Dictionary<string, int>();

    /// <summary>The direction a stuck fix-review loop carries on with (Orchestrator or person), kept in later fix briefs.</summary>
    public string? LoopDirection { get; init; }

    /// <summary>Who gave <see cref="LoopDirection"/>.</summary>
    public string? LoopDirectionBy { get; init; }

    /// <summary>The fix review's open findings were deferred: known_issue | tech_debt (null when not).</summary>
    public string? DeferredAs { get; init; }

    /// <summary>With <see cref="DeferredAs"/>: backlog | fix_next.</summary>
    public string? FixWhen { get; init; }

    /// <summary>With <see cref="DeferredAs"/>: orchestrator | person.</summary>
    public string? DeferredBy { get; init; }

    /// <summary>The client declared the <c>file_issue</c> capability: a deferral is filed as a tracker issue.</summary>
    public bool FileIssueSupported { get; init; }

    /// <summary>Tells this run's issue apart from another's (<see cref="DesktopFileIssue.RunMarkOf(Elsa.Workflows.ActivityExecutionContext)"/>). Set from the running flow each time, never saved.</summary>
    [JsonIgnore]
    public string? RunMark { get; init; }

    /// <summary>The deferral's tracker issue: planned, filed or not filed (<see cref="DesktopFileIssue"/>).</summary>
    public DesktopFiling? Filing { get; init; }

    /// <summary>The completion message while the <c>file_issue</c> step is out.</summary>
    public string? DeferMessage { get; init; }

    public PendingHumanWait? PendingWait { get; init; }
    public int WaitSeq { get; init; }

    public string? LastStage { get; init; }
    public string? ReasonCode { get; init; }
    public string? Message { get; init; }

    /// <summary>The person stopped this run.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EndedByPerson { get; init; }

    [JsonIgnore] public bool IsTerminal => DesktopDebugPolicy.IsTerminalStage(Stage);
}

/// <summary>
/// The rules of the Desktop debugging flow: for a bug whose cause is not known (for example
/// "works locally, broken on Cloudflare Workers"). Every step runs on the computer; the cell
/// holds the graph, the counters, the hypothesis ids and the document hashes.
///
/// <code>
/// intake (product_owner triage-intake)         → ready | clarify
///   clarify → WAIT questions: answer → intake | proceed → gather | escalate
/// gather (devops collect-telemetry): logs, data, config, changes, traces → enough | thin
///   thin → instrument (developer add-observability) → gather; at most MaxInstrumentRounds (2)
/// reproduce (tester write-regression-test)     → reproduced → hypothesize
///   not reproduced → reproduce again; after MaxReproAttempts (2)
///   → WAIT: more_info → reproduce | no_repro → hypothesize | escalate
/// hypothesize (senior_developer debug-rootcause) → ranked hypotheses (ids)
/// experiment (developer debug)                  → a result per hypothesis
///   confirmed (with evidence) → root_cause
///   none confirmed → hypothesize (new round); after MaxRounds (4)
///   → WAIT: more_info → hypothesize (one more round) | escalate
/// root_cause (senior_developer summarize-technical) → root_cause_review (independent reviewer)
///   rejected → hypothesize (new round, same cap)
/// fix (developer implement-fix) → verify → review → @complete
///   verify rejects a fix that masks the symptom, misses the root cause, or fails the
///   reproduction or the suite → fix. After MaxFixRounds (3) verify rejections: hypothesize again (the
///   cause may be wrong), and the second time → WAIT: the person.
///   review asks for changes → fix, with no round limit while each round makes progress
///   (<see cref="DesktopReviewProgress"/>: its findings gone, tests green, a new patch). No progress once →
///   fix with a different approach; again → settle. More than MaxReviewRounds (10) → settle (runaway guard).
/// root_cause_review or review hits its cap and still asks for changes → settle (<see cref="SettleBy"/>,
///   <see cref="DesktopReviewSettle"/>): accept → fix / @complete with follow-ups | revise → one more
///   round | person → WAIT.
/// </code>
/// Every investigation, fix and verify receipt carries an evidence document (the commands and
/// their summarized output, kept on the computer) and the stage's checks (<see cref="RequiredChecks"/>);
/// a receipt without them is sent back. Experiments change one variable at a time, each with a
/// prediction written before it runs. The flow names the checks; the agent picks the project's
/// own and the runtime's tools for them.
/// The flow does not end unfinished on its own: a step that keeps failing (MaxRetries), a blocked
/// step, and a fix that keeps being rejected all end in a question to the person (retry | abort),
/// and the flow carries on from the answer with the counters starting over. No step cap.
/// A question waits until answered (no timeout unless one was set). Ends: @complete, the person
/// stopping it (escalate / abort at a question, or cancel → halt cancelled).
/// </summary>
public static partial class DesktopDebugPolicy
{
    public const string WorkflowId = "desktop-debug";

    public const string Intake = "intake";
    public const string Gather = "gather";
    public const string Instrument = "instrument";
    public const string Reproduce = "reproduce";
    public const string Hypothesize = "hypothesize";
    public const string Experiment = "experiment";
    public const string RootCauseStage = "root_cause";
    public const string RootCauseReview = "root_cause_review";
    public const string Fix = "fix";
    public const string FileIssue = DesktopFileIssue.Stage;
    public const string Verify = "verify";
    public const string Review = "review";
    public const string Settle = DesktopReviewSettle.TeamStage;
    public const string SettleOrchestrator = DesktopReviewSettle.OrchestratorStage;

    /// <summary>The stages whose review has a round cap.</summary>
    public static readonly IReadOnlySet<string> CappedReviewStages = new HashSet<string>(StringComparer.Ordinal) { RootCauseReview, Review };

    /// <summary>Who settles each capped review (<c>team</c> | <c>orchestrator</c>). A test fails when a capped stage has none.</summary>
    public static readonly IReadOnlyDictionary<string, string> SettleBy = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [RootCauseReview] = DesktopReviewSettle.Team,
        [Review] = DesktopReviewSettle.Team,
    };

    public const string Complete = DesktopCyclePolicy.Complete;
    public const string Escalate = DesktopCyclePolicy.Escalate;
    public const string Halt = DesktopCyclePolicy.Halt;

    public const int DefaultMaxReproAttempts = 2;
    public const int DefaultMaxInstrumentRounds = 2;
    public const int DefaultMaxRounds = 4;
    public const int DefaultMaxFixRounds = 3;
    public const int MaxIntakeRounds = 2;
    public const int DefaultWaitTimeoutSeconds = WaitForHumanResponseActivity.NoTimeout;
    public const byte MaxRetries = 2;
    public const int MaxHypotheses = 5;

    public const string VerdictReady = "ready";
    public const string VerdictClarify = "clarify";

    public const string EnvLocal = "local";
    public const string EnvTargetRuntime = "target_runtime";
    public const string EnvStaging = "staging";
    public const string EnvProd = "prod";

    public const string EvidenceEnough = "enough";
    public const string EvidenceThin = "thin";

    public const string Removed = "removed";
    public const string Kept = "kept";

    public const string CheckDone = DebugChecklist.Done;
    public const string CheckFailed = DebugChecklist.Failed;
    public const string CheckUnavailable = DebugChecklist.Unavailable;
    public const string CheckNotApplicable = DebugChecklist.NotApplicable;

    public const string Confirmed = "confirmed";
    public const string RuledOutResult = "ruled_out";
    public const string Inconclusive = "inconclusive";

    /// <summary>Ways a fix hides the symptom instead of removing its cause. Any one rejects the fix.
    /// Shared with the SaaS <c>debugging</c> fix run (<see cref="DebugChecklist"/>).</summary>
    public static readonly IReadOnlySet<string> MaskingCodes = DebugChecklist.MaskingCodes;

    /// <summary>
    /// The checks each stage must report, and which of them must have run (<c>done</c> or
    /// <c>failed</c>, with at least one command). The others may be <c>unavailable</c> or
    /// <c>not_applicable</c> (a project with no traces, a static site with no stored data).
    /// </summary>
    public static readonly IReadOnlyDictionary<string, (string[] Report, string[] MustRun)> RequiredChecks =
        new Dictionary<string, (string[], string[])>(StringComparer.Ordinal)
        {
            // the app and runtime logs; stored state, requests and responses; config, env and
            // bindings; what changed between "works" and "broken"; existing traces and metrics
            [Gather] = (new[] { "logs", "data", "config", "changes", "traces" }, new[] { "logs", "changes" }),
            // temporary traces or log lines at the suspect boundaries; request ids to correlate
            [Instrument] = (new[] { "instrumentation", "request_ids" }, new[] { "instrumentation" }),
            [Reproduce] = (new[] { "repro" }, new[] { "repro" }),
            // The fix and verify checklists are shared with the SaaS debugging fix run (DebugChecklist).
            [Fix] = (DebugChecklist.FixReport.ToArray(), DebugChecklist.FixMustRun.ToArray()),
            [Verify] = (DebugChecklist.VerifyReport.ToArray(), DebugChecklist.VerifyMustRun.ToArray()),
        };

    /// <summary>
    /// Must-run checks that a stage also accepts as <see cref="CheckNotApplicable"/> when at least
    /// one command ran to check whether it applies. The engine sees only codes and counts, so the
    /// fix review judges the written evidence.
    /// </summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlySet<string>> MustRunAllowingNotApplicable =
        new Dictionary<string, IReadOnlySet<string>>(StringComparer.Ordinal)
        {
            [Fix] = new HashSet<string>(DebugChecklist.FixAllowNotApplicableWithCommands, StringComparer.Ordinal),
        };

    /// <summary>What a passing receipt of <paramref name="stage"/> carries (<see cref="StageOutputs"/>); null for an unknown stage.</summary>
    public static IReadOnlyList<StageOutput>? OutputsOf(string stage)
    {
        const string hypothesis = "h1";
        var evidence = StageOutputs.Documents("summary");
        IReadOnlyList<StageOutput>? outputs = stage switch
        {
            Intake => new[] { evidence, StageOutputs.Of("debug.verdict", VerdictReady), StageOutputs.Of("debug.environment", EnvLocal) },
            Gather => new[] { evidence, StageOutputs.Of("debug.evidence", EvidenceEnough) },
            Instrument => new[] { evidence, StageOutputs.Of("debug.instrumentation_added", true) },
            Reproduce => new[] { StageOutputs.Documents("test_report"), StageOutputs.Of("debug.reproduced", true) },
            Hypothesize => new[]
            {
                evidence,
                StageOutputs.Of("debug.hypotheses", new JsonArray(new JsonObject { ["id"] = hypothesis, ["rank"] = 1 })),
            },
            Experiment => new[]
            {
                evidence,
                StageOutputs.Of("debug.instrumentation_added", false),
                StageOutputs.Of("debug.results", new JsonArray(new JsonObject
                {
                    ["id"] = hypothesis, ["result"] = Confirmed, ["predicted"] = true, ["variables"] = 1,
                })),
            },
            RootCauseStage => new[] { evidence, StageOutputs.Strings("debug.sections", RootCauseSections) },
            RootCauseReview or Review => new[] { StageOutputs.ReviewApproved },
            Fix => new[]
            {
                StageOutputs.Documents("patch", "test_report"), StageOutputs.TestsPassed,
                StageOutputs.Of("debug.repro_passed", true),
                StageOutputs.Of("debug.instrumentation", Removed),
            },
            Verify => new[]
            {
                evidence, StageOutputs.TestsPassed, StageOutputs.LintPassed,
                StageOutputs.Of("debug.repro_passed", true),
                StageOutputs.Of("debug.matches_root_cause", true),
                StageOutputs.Strings("debug.masking", Array.Empty<string>()),
            },
            _ => StageOutputs.Shared(stage),
        };
        return outputs is null || !RequiredChecks.TryGetValue(stage, out var required) ? outputs : outputs.Append(StageOutputs.Of("debug.checks",
            new JsonArray(required.Report.Select(code => (JsonNode)new JsonObject
            {
                ["check"] = code, ["status"] = CheckDone, ["commands"] = 1,
            }).ToArray()))).ToList();
    }

    /// <summary>Every check code a receipt may name.</summary>
    public static readonly IReadOnlySet<string> CheckCodes = RequiredChecks.Values
        .SelectMany(c => c.Report).ToHashSet(StringComparer.Ordinal);

    /// <summary>The sections the root-cause document must have.</summary>
    public static readonly IReadOnlyList<string> RootCauseSections = new[]
    {
        "cause", "evidence", "ruled_out", "blast_radius", "instrumentation", "observability_followups",
    };

    /// <summary>Stages whose receipt must carry an evidence document.</summary>
    public static readonly IReadOnlySet<string> EvidenceStages = new HashSet<string>(StringComparer.Ordinal)
    {
        Intake, Gather, Instrument, Reproduce, Hypothesize, Experiment, RootCauseStage, Fix, Verify,
    };

    public const string ChoiceAnswer = "answer";
    public const string ChoiceProceed = "proceed";
    public const string ChoiceEscalate = "escalate";
    public const string ChoiceMoreInfo = "more_info";
    public const string ChoiceNoRepro = "no_repro";
    public const string ChoiceRetry = "retry";
    public const string ChoiceStop = "abort";

    /// <summary>The reason code of a question asked because the result right after the person's
    /// answer was the same as the one they answered.</summary>
    public const string SameResultAfterAnswer = "same_result_after_answer";

    /// <summary>The prompt-store cell (role/action) each stage runs on the computer.</summary>
    public static readonly IReadOnlyDictionary<string, (string Role, string Action)> StagePrompts =
        new Dictionary<string, (string, string)>(StringComparer.Ordinal)
        {
            [Intake] = ("product_owner", "triage-intake"),
            [Gather] = ("devops", "collect-telemetry"),
            [Instrument] = ("developer", "add-observability"),
            [Reproduce] = ("tester", "write-regression-test"),
            [Hypothesize] = ("senior_developer", "debug-rootcause"),
            [Experiment] = ("developer", "debug"),
            [RootCauseStage] = ("senior_developer", "summarize-technical"),
            [RootCauseReview] = ("senior_developer", "plan-review"),
            [Fix] = ("developer", "implement-fix"),
            [Verify] = ("tester", "verify-acceptance"),
            [Review] = ("senior_developer", "code-review"),
        };

    public static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);

    public static bool IsTerminalStage(string stage) => stage is Complete or Escalate or Halt;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex IdPattern();

    /// <summary>Hypothesis ids are opaque (<c>h1</c> … <c>h99</c>) so no text can ride in them.</summary>
    [GeneratedRegex("^h[0-9]{1,2}$")]
    private static partial Regex HypothesisIdPattern();

    // ── Routing (desktop-requirements and desktop-triage) ───────────────

    /// <summary>A bug report whose cause is not known goes to <c>desktop-debug</c>; everything else to the issue cycle.</summary>
    public static string RouteFor(bool causeUnknown)
        => causeUnknown ? WorkflowId : DesktopCyclePolicy.RootWorkflowId;

    // ── Start ───────────────────────────────────────────────────────────

    public static DesktopDebugState Initial(
        int maxReproAttempts = DefaultMaxReproAttempts,
        int maxRounds = DefaultMaxRounds,
        int maxFixRounds = DefaultMaxFixRounds,
        int waitTimeoutSeconds = DefaultWaitTimeoutSeconds,
        int maxInstrumentRounds = DefaultMaxInstrumentRounds,
        int maxReviewRounds = DesktopReviewProgress.DefaultMaxRounds,
        bool fileIssueSupported = false,
        string? protocolVersion = null,
        int intakeRoundLimit = MaxIntakeRounds,
        int retryLimit = MaxRetries,
        IReadOnlyList<Assumption>? assumptions = null, string? originalRequest = null, string? measuredFailureJson = null,
        bool approvalChanges = false,
        bool keepCountsOnAutoRetry = true,
        bool settleChoices = false,
        bool markedAnswers = false,
        bool commitSentBack = false,
        IReadOnlyList<string>? personSaid = null)
        => new()
        {
            Said = (personSaid ?? Array.Empty<string>()).Aggregate((IReadOnlyList<SaidAtWait>)Array.Empty<SaidAtWait>(),
                (all, words) => DesktopAuthors.Add(all, "answer before this debugging", DesktopLoopSettle.ByPerson, words)),
            CommitSentBack = commitSentBack,
            RootCauseRefusedByPerson = false,
            ApprovalChanges = approvalChanges && BrainCellProtocolVersion.IsAtLeastV2(BrainCellProtocolVersion.Normalize(protocolVersion ?? BrainCellProtocolVersion.V2)),
            MeasuredFailure = measuredFailureJson is null ? null : BrainCellWire.Deserialize<MeasuredFailure>(measuredFailureJson),
            Stage = Intake,
            OriginalRequest = originalRequest,
            Assumptions = assumptions,
            IntakeRoundLimit = Math.Clamp(intakeRoundLimit, 0, 10),
            RetryLimit = Math.Clamp(retryLimit, 0, 10),
            KeepCountsOnAutoRetry = keepCountsOnAutoRetry,
            SettleChoices = settleChoices,
            MarkedAnswers = markedAnswers,
            ProtocolVersion = BrainCellProtocolVersion.Normalize(protocolVersion ?? BrainCellProtocolVersion.V2),
            FileIssueSupported = fileIssueSupported,
            MaxReviewRounds = DesktopReviewProgress.ClampMaxRounds(maxReviewRounds),
            MaxInstrumentRounds = Math.Clamp(maxInstrumentRounds < 0 ? DefaultMaxInstrumentRounds : maxInstrumentRounds, 0, 5),
            MaxReproAttempts = Math.Clamp(maxReproAttempts <= 0 ? DefaultMaxReproAttempts : maxReproAttempts, 1, 5),
            MaxRounds = Math.Clamp(maxRounds <= 0 ? DefaultMaxRounds : maxRounds, 1, 10),
            MaxFixRounds = Math.Clamp(maxFixRounds <= 0 ? DefaultMaxFixRounds : maxFixRounds, 1, 10),
            WaitTimeoutSeconds = waitTimeoutSeconds is WaitForHumanResponseActivity.NoTimeout
                ? WaitForHumanResponseActivity.NoTimeout
                : waitTimeoutSeconds <= 0
                    ? WaitForHumanResponseActivity.NoTimeout
                    : Math.Clamp(waitTimeoutSeconds, 60, WaitForHumanResponseActivity.MaxTimeoutSeconds),
        };

    /// <summary>The cell keeps a fixed marker in place of the bug report, and what was assumed so far; the computer has the report.</summary>
    public static string SafeIssueJson(IssueContext issue)
        => BrainCellWire.Serialize(new IssueContext { Title = "Desktop bug report", Assumptions = issue.Assumptions });

    /// <summary>
    /// The receipt fields this flow reads, and nothing else (no notes, no document summaries).
    /// Null when the receipt breaks the limits or uses an unknown value: the bridge refuses it (400).
    /// </summary>
    public static string? ReceiptJsonFor(StepReceipt receipt) => ReceiptJsonFor(receipt, null);

    /// <summary>
    /// As above, for the step at <paramref name="stageId"/>: only <c>file_issue</c> keeps its action outcome and issue, and with
    /// <paramref name="approvalChanges"/> the fix keeps the outcome of its commit.
    /// </summary>
    public static string? ReceiptJsonFor(StepReceipt receipt, string? stageId, bool approvalChanges = false)
    {
        var d = receipt.Debug;
        if (d is not null)
        {
            if (d.Verdict is { } v && v is not (VerdictReady or VerdictClarify)) return null;
            if (d.Environment is { } e && e is not (EnvLocal or EnvTargetRuntime or EnvStaging or EnvProd)) return null;
            if (d.Questions is { } qs && !AreValidQuestions(qs)) return null;
            if (d.Hypotheses is { } hs)
            {
                if (hs.Count > MaxHypotheses) return null;
                if (hs.Any(h => h is null || !HypothesisIdPattern().IsMatch(h.Id) || h.Rank is < 1 or > MaxHypotheses)) return null;
                if (hs.Select(h => h.Id).Distinct(StringComparer.Ordinal).Count() != hs.Count) return null;
                if (hs.Select(h => h.Rank).Distinct().Count() != hs.Count) return null;
            }
            if (d.Results is { } rs)
            {
                if (rs.Count > MaxHypotheses) return null;
                if (rs.Any(r => r is null || !HypothesisIdPattern().IsMatch(r.Id) || r.Result is not (Confirmed or RuledOutResult or Inconclusive))) return null;
            }
            if (d.Masking is { } ms && (ms.Count > MaskingCodes.Count || ms.Any(m => m is null || !MaskingCodes.Contains(m)))) return null;
            if (d.Checks is { } cs)
            {
                if (cs.Count > CheckCodes.Count) return null;
                if (cs.Any(c => c is null || !CheckCodes.Contains(c.Check)
                                || c.Status is not (CheckDone or CheckFailed or CheckUnavailable or CheckNotApplicable)
                                || c.Commands is < 0 or > 1000))
                    return null;
            }
            if (d.Evidence is { } ev && ev is not (EvidenceEnough or EvidenceThin)) return null;
            if (d.Instrumentation is { } ins && ins is not (Removed or Kept)) return null;
            if (d.Sections is { } ss && (ss.Count > RootCauseSections.Count || ss.Any(x => x is null || !RootCauseSections.Contains(x)))) return null;
            if (d.Results is { } rr && rr.Any(r => r.Variables is < 0 or > 100)) return null;
        }
        if (receipt.Documents.Any(doc => !IsSha256(doc.Sha256))) return null;
        if (!DesktopReviewSettle.IsValidWire(receipt)) return null;

        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = receipt.Status,
            ReviewIssues = DesktopReviewSettle.FilterIssues(receipt.ReviewIssues),
            Settle = DesktopReviewSettle.Filter(receipt.Settle),
            TestsPassed = receipt.TestsPassed,
            LintPassed = receipt.LintPassed,
            ReviewApproved = receipt.ReviewApproved,
            // Only the file_issue step reports an action outcome (done | needs_approval | denied) and its issue.
            ActionOutcome = stageId == FileIssue || (approvalChanges && stageId == Fix) ? receipt.ActionOutcome : null,
            Changed = approvalChanges && stageId == Fix ? receipt.Changed : null,
            FiledIssue = stageId == FileIssue ? receipt.FiledIssue : null,
            // The client's fixed words can decide something. No other text is kept.
            Notes = stageId == FileIssue && receipt.Status == ReceiptStatus.Blocked
                    && receipt.Notes?.Contains(DesktopFileIssue.Unsupported, StringComparison.OrdinalIgnoreCase) == true ? DesktopFileIssue.Unsupported : DesktopResultWords.Only(receipt.Notes),
            Documents = receipt.Documents
                .Select(doc => new DocumentSummary { Kind = doc.Kind, Sha256 = doc.Sha256.ToLowerInvariant(), ByteLen = doc.ByteLen })
                .ToList(),
            Assumptions = receipt.Assumptions,
            Debug = d is null ? null : new DebugReceipt
            {
                Verdict = d.Verdict,
                Environment = d.Environment,
                Questions = d.Questions?.Select(q => new WaitQuestion
                {
                    Id = q.Id,
                    Text = q.Text.Trim(),
                    Options = (q.Options ?? new()).Select(o => o.Trim()).ToList(),
                }).ToList(),
                Reproduced = d.Reproduced,
                Hypotheses = d.Hypotheses?.Select(h => new DebugHypothesisRef { Id = h.Id, Rank = h.Rank }).ToList(),
                Results = d.Results?.Select(r => new DebugExperimentResult
                {
                    Id = r.Id, Result = r.Result, Predicted = r.Predicted, Variables = r.Variables,
                }).ToList(),
                ReproPassed = d.ReproPassed,
                Masking = d.Masking?.Distinct(StringComparer.Ordinal).ToList(),
                MatchesRootCause = d.MatchesRootCause,
                Checks = d.Checks?.Select(c => new DebugCheck { Check = c.Check, Status = c.Status, Commands = c.Commands }).ToList(),
                Evidence = d.Evidence,
                InstrumentationAdded = d.InstrumentationAdded,
                Instrumentation = d.Instrumentation,
                Sections = d.Sections?.Distinct(StringComparer.Ordinal).ToList(),
            },
        });
    }

    private static bool AreValidQuestions(IReadOnlyList<WaitQuestion> qs)
    {
        if (qs.Count > DesktopRequirementsPolicy.MaxQuestions) return false;
        foreach (var q in qs)
        {
            if (q is null || string.IsNullOrWhiteSpace(q.Text) || q.Text.Length > DesktopRequirementsPolicy.MaxQuestionChars) return false;
            if (q.Id is not null && !IdPattern().IsMatch(q.Id)) return false;
            if ((q.Options?.Count ?? 0) > DesktopRequirementsPolicy.MaxOptions) return false;
            if ((q.Options ?? new()).Any(o => string.IsNullOrWhiteSpace(o) || o.Length > DesktopRequirementsPolicy.MaxOptionChars)) return false;
        }
        return true;
    }

    private static bool IsSha256(string? s) => s is { Length: 64 } && s.All(Uri.IsHexDigit);

    // ── The evidence rule ───────────────────────────────────────────────

    /// <summary>
    /// What a successful receipt for this stage is missing, as closed codes; empty when complete.
    /// A receipt that is missing anything is sent back (it counts as a failed attempt):
    /// <list type="bullet">
    ///   <item><c>evidence_document</c>: no evidence document (the commands and their summarized output).</item>
    ///   <item><c>check:&lt;code&gt;</c>: a required check was not reported, or a must-run check did not run.</item>
    ///   <item><c>commands:&lt;code&gt;</c>: a check reported as run with no command.</item>
    ///   <item><c>prediction:&lt;id&gt;</c> / <c>one_variable:&lt;id&gt;</c>: an experiment without a prior prediction, or changing more than one variable.</item>
    ///   <item><c>section:&lt;code&gt;</c>: a root-cause document section is missing.</item>
    ///   <item><c>instrumentation_disposition</c>: the hunt added instrumentation and the fix did not say removed or kept.</item>
    /// </list>
    /// </summary>
    public static IReadOnlyList<string> MissingEvidence(DesktopDebugState s, StepReceipt? receipt)
    {
        var missing = new List<string>();
        if (receipt is null) return new[] { "receipt" };
        var d = receipt.Debug;

        if (EvidenceStages.Contains(s.Stage) && !receipt.Documents.Any(x => x.ByteLen > 0))
            missing.Add("evidence_document");
        if (receipt.Documents.Any(x => x.ByteLen == 0))
            missing.Add("empty_document");

        if (RequiredChecks.TryGetValue(s.Stage, out var required))
        {
            MustRunAllowingNotApplicable.TryGetValue(s.Stage, out var allowNotApplicable);
            var reported = (d?.Checks ?? new()).GroupBy(c => c.Check, StringComparer.Ordinal)
                .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
            foreach (var code in required.Report)
            {
                var mustRun = required.MustRun.Contains(code) && !(code == "repro" && s.NoRepro);
                if (!reported.TryGetValue(code, out var c)) { missing.Add("check:" + code); continue; }
                var ran = c.Status is CheckDone or CheckFailed;
                var allowedNotApplicable = c.Status == CheckNotApplicable && allowNotApplicable?.Contains(code) == true;
                if (mustRun && !ran && !allowedNotApplicable) missing.Add("check:" + code);
                else if ((ran || allowedNotApplicable) && c.Commands < 1) missing.Add("commands:" + code);
                // The fix's own checks must pass; verify reports failures on purpose (they send the fix back).
                if (s.Stage == Fix && c.Status == CheckFailed) missing.Add("failed:" + code);
            }
        }

        switch (s.Stage)
        {
            case Reproduce:
                if (d?.Reproduced == true && !receipt.Documents.Any(x => x.Kind == DocumentKind.TestReport && x.ByteLen > 0))
                    missing.Add("test_report");
                break;
            case Experiment:
                if (d?.InstrumentationAdded is null) missing.Add("instrumentation_added");
                foreach (var r in d?.Results ?? new())
                {
                    if (!r.Predicted) missing.Add("prediction:" + r.Id);
                    if (r.Variables != 1) missing.Add("one_variable:" + r.Id);
                }
                break;
            case RootCauseStage:
                foreach (var section in RootCauseSections)
                    if (!(d?.Sections ?? new()).Contains(section)) missing.Add("section:" + section);
                break;
            case Fix:
                if (s.InstrumentationAdded && d?.Instrumentation is not (Removed or Kept))
                    missing.Add("instrumentation_disposition");
                if (!receipt.Documents.Any(x => x.Kind == DocumentKind.Patch && x.ByteLen > 0)) missing.Add("patch");
                if (!receipt.Documents.Any(x => x.Kind != DocumentKind.Patch && x.ByteLen > 0)) missing.Add("evidence_document");
                if (receipt.TestsPassed == false) missing.Add("tests_passing");
                if (!s.NoRepro && d?.ReproPassed == false) missing.Add("repro_passing");
                break;
        }
        return missing;
    }

    // ── The masking rule ────────────────────────────────────────────────

    /// <summary>
    /// Why <c>verify</c> rejects the fix, as closed codes; empty when it passes. A fix that masks
    /// the symptom (any <see cref="MaskingCodes"/>) or does not change what the root-cause
    /// document names is rejected even when every check is green.
    /// </summary>
    public static IReadOnlyList<string> VerifyRejection(DesktopDebugState s, StepReceipt receipt)
    {
        var d = receipt.Debug;
        var reasons = new List<string>();
        foreach (var code in d?.Masking ?? new())
            reasons.Add("masking:" + code);
        if (d?.MatchesRootCause != true) reasons.Add("does_not_match_root_cause");
        if (!s.NoRepro && d?.ReproPassed != true) reasons.Add("repro_failing");
        if (receipt.TestsPassed != true) reasons.Add("tests_failing");
        if (receipt.LintPassed == false) reasons.Add("lint_failing");
        // logs still show the error, new noise or a secret; corrupted records left; the trace
        // does not show the fixed path
        foreach (var c in d?.Checks ?? new())
            if (c.Status == CheckFailed && !(c.Check == "repro" && s.NoRepro)) reasons.Add("check_failed:" + c.Check);
        return reasons;
    }

    // ── What the current stage hands out ────────────────────────────────

    public static string? StepJsonFor(DesktopDebugState s)
        => s.IsTerminal || s.PendingWait is not null ? null : BrainCellWire.Serialize(StepFor(s));

    public static InternalStep StepFor(DesktopDebugState s)
    {
        if (s.Stage == FileIssue && s.Filing is { } filing) return DesktopFileIssue.StepFor(filing);
        if (DesktopReviewSettle.IsSettleStage(s.Stage) && s.Settle is { } settle)
            return DesktopReviewSettle.StepFor("Debug", s.Stage, settle, ReviewLabel(settle.ReviewStage), (byte)s.RetryLimit);
        var read = new[] { "read", "grep", "glob" };
        var run = new[] { "read", "grep", "glob", "bash" };
        var edit = new[] { "read", "grep", "glob", "edit", "write", "bash" };
        var (role, tier, goal, checks, calls) = s.Stage switch
        {
            Intake => (BrainRole.Planner, ModelTier.Balanced,
                "Write the bug report from the user's request: the symptom, where it happens (local, a named target runtime such as "
                + "\"Cloudflare Workers via wrangler dev\", staging or prod), what changed, and the evidence the user gave (logs and screenshots, "
                + "as document references). Report debug.environment (local | target_runtime | staging | prod) and debug.verdict: `ready`, "
                + $"or `clarify` with 1 to {DesktopRequirementsPolicy.MaxQuestions} plain questions in debug.questions when the report is too thin "
                + "to reproduce. Keep the report on this computer and report it as one document."
                + DesktopAssumptions.AskRule + DesktopAssumptions.RecordRule,
                new List<string> { "debug.verdict and debug.environment reported", "bug report document reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Balanced, read) }),
            Gather => (BrainRole.Tester, ModelTier.Balanced,
                "Gather the evidence before any hypothesis, in the environment where the bug shows, using the project's own tools and the "
                + "runtime's (for Cloudflare Workers, the `wrangler dev` / workerd output). Change no application code. Check, and report each "
                + "as debug.checks ({\"check\", \"status\": done | failed | unavailable | not_applicable, \"commands\"}):\n"
                + "- `logs`: the app logs and the runtime logs: errors, warnings and timing around the symptom;\n"
                + "- `data`: the actual stored state, requests and responses: malformed or unexpected records;\n"
                + "- `config`: config, env vars and bindings in that environment;\n"
                + "- `changes`: the version and deploy differences between where it works and where it breaks;\n"
                + "- `traces`: the existing traces and metrics, where the project has them.\n"
                + "Copy no user data or secret: describe values by their shape and keep redaction markers. Write the commands you ran and a "
                + "summary of their output to one evidence document. Report debug.evidence = `enough`, or `thin` when the logs and traces "
                + "do not show the failing path.",
                new List<string> { "logs and changes checked with commands", "every check reported", "evidence document reported", "debug.evidence reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Tester, ModelTier.Balanced, run) }),
            Instrument => (BrainRole.Implementer, ModelTier.Balanced,
                "The evidence is thin. Add temporary instrumentation with the project's own logging and tracing: traces or log lines at the "
                + "suspect boundaries, and request ids to correlate them. Log no user data or secret. Mark each addition as temporary for the "
                + "hunt; the fix decides later whether it is removed or kept as permanent observability. Report debug.instrumentation_added, "
                + "the checks `instrumentation` and `request_ids`, and the evidence document (what you added, where, and the commands).",
                new List<string> { "instrumentation added at the suspect boundaries", "evidence document reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced, edit) }),
            Reproduce => (BrainRole.Tester, ModelTier.Balanced,
                ReproduceGoal(s),
                new List<string>
                {
                    "the reproduction ran in the stated runtime",
                    "debug.reproduced and the `repro` check reported",
                    "when reproduced: one test_report document with the reproduction command and its failing output summary",
                },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Tester, ModelTier.Balanced, edit) }),
            Hypothesize => (BrainRole.Planner, ModelTier.Frontier,
                "From the bug report, the reproduction and every experiment so far, write ranked hypotheses for the root cause (most likely first, "
                + $"at most {MaxHypotheses}). For each one give the evidence for it, the evidence against it, and one cheap experiment that would confirm "
                + "or rule it out. Do not repeat a hypothesis already ruled out. Change no file. Keep the hypotheses on this computer and report "
                + "their ids and ranks as debug.hypotheses ([{\"id\": \"h1\", \"rank\": 1}]).",
                new List<string> { "debug.hypotheses reported with unique ids and ranks", "each hypothesis has a cheap experiment" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, read) }),
            Experiment => (BrainRole.Implementer, ModelTier.Balanced,
                "Run the experiments, one hypothesis at a time in rank order: instrumentation, bisect or narrowing the input. "
                + "Change one variable per experiment, and write down its prediction before you run it. Record each result as `confirmed`, "
                + "`ruled_out` or `inconclusive` with the evidence (the commands and the summarized output), and stop at the first confirmed one. "
                + "Do not fix the bug. Leave instrumentation you added in place for now and report debug.instrumentation_added. Hypotheses to test: "
                + string.Join(", ", s.Hypotheses.Where(h => h.Result is null).OrderBy(h => h.Rank).Select(h => h.Id))
                + ". Report debug.results ([{\"id\": \"h1\", \"result\": \"ruled_out\", \"predicted\": true, \"variables\": 1}]) "
                + "and the experiment log as one document.",
                new List<string>
                {
                    "one result per tested hypothesis",
                    "each experiment changed one variable and had a prediction written first",
                    "a confirmed result has its evidence in the experiment log",
                },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced, edit) }),
            RootCauseStage => (BrainRole.Planner, ModelTier.Frontier,
                "Write the root-cause document, short, with these sections, and report their codes as debug.sections: "
                + "`cause` (file and line), `evidence` (the log excerpts and data samples that confirm it, redacted), `ruled_out` (what was "
                + "ruled out and why), `blast_radius` (what else the cause affects), `instrumentation` (what was added for the hunt) and "
                + "`observability_followups` (the logs, traces or metrics that would have shown this bug sooner). Keep it on this computer "
                + "and report it as one document.",
                new List<string> { "root-cause document reported", "every section reported in debug.sections" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, read) }),
            RootCauseReview => (BrainRole.Reviewer, ModelTier.Frontier,
                "Review the root-cause document independently. Approve it only when the evidence confirms the cause and rules out the "
                + "alternatives; otherwise list what is not shown. Report review_approved.",
                new List<string> { "review_approved reported" },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, read) }),
            Fix => (BrainRole.Implementer, ModelTier.Balanced,
                FixGoal(s) + DesktopAssumptions.RecordRule,
                new List<string>
                {
                    s.NoRepro ? "a regression test covers the root cause" : "the reproduction passes in the target runtime",
                    "the failure at the root cause is loud and handled, not swallowed",
                    "logging is reported as done with the log statement and run output in the evidence document, or as not_applicable with the reason in the evidence document and at least one inspection command",
                    "the failure path has tests",
                    "the full test suite passes",
                    "no test was skipped, deleted or weakened",
                },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced, edit),
                    new ExactCall.GitAction("commit"),
                }),
            Verify => (BrainRole.Tester, ModelTier.Balanced,
                (s.NoRepro ? "Run the full test suite. " : "Run the reproduction in the target runtime and the full test suite. ")
                + "Then check, and report each in debug.checks (`failed` when you find a problem): `repro` (it passes in the target runtime), "
                + "`logs` (the error is gone, there is no new noise and no secret in the logs), `data` (no corrupted records are left; "
                + "a repair or migration exists if one is needed) and `traces` (the trace shows the fixed path). Read the diff against "
                + "the root-cause document. Report debug.masking with every way the fix hides the symptom instead of removing the cause ("
                + string.Join(" | ", MaskingCodes) + "; empty when none), debug.matches_root_cause (the diff changes what the document "
                + "names), debug.repro_passed, tests_passed, and the commands with their summarized output as one evidence document."
                + DesktopAssumptions.CheckRule + DesktopAssumptions.RequestOnComputer,
                new List<string>
                {
                    "repro and logs checked with commands",
                    "debug.masking, debug.matches_root_cause, debug.repro_passed and tests_passed reported",
                    "evidence document reported",
                },
                new List<ExactCall>
                {
                    new ExactCall.VerifyGate("verify", new[] { "build", "test", "lint" }),
                    new ExactCall.ProviderTurn(BrainRole.Tester, ModelTier.Balanced, run),
                }),
            // The engine sees only codes and counts, so the reviewer reads the evidence document
            // of the latest fix try and judges the logging report against the diff and code.
            Review => (BrainRole.Reviewer, ModelTier.Frontier,
                "Review the fix against the root-cause document and the regression test. "
                + "Check the `logging` report in the evidence document of the latest fix try. "
                + "For `not_applicable`, judge whether the written reason holds (no log statement is expected). "
                + "For `done`, find the named log statement in the diff or code and check that the run output contains it. "
                + "For `done`, if the log statement or its run output is missing, report it as a finding with a stable id. "
                + "For `not_applicable`, if the reason is wrong, report that as a finding with a stable id. "
                + "Approve it, or list the changes it needs. "
                + FixReviewRules + RecheckOnly(s) + DesktopLoopSettle.DirectionForReview(s.LoopDirection, s.LoopDirectionBy) + DesktopAuthors.NewerThanDirection(s.Said, s.LoopDirection) + DesktopAssumptions.CheckRule + DesktopAssumptions.RequestOnComputer,
                new List<string>
                {
                    "the fix removes the documented cause",
                    "the logging report in the latest fix try's evidence document is checked (for done: log statement and run output; for not_applicable: written reason)",
                    "review_approved reported",
                    "every finding in review_issues with a stable id",
                },
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, read) }),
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
            MaxRetries = (byte)s.RetryLimit,
            Rework = s.Rework?.OnStep,
        };
    }

    /// <summary>How the fix review reports its findings, so the review→fix loop can track progress by id.</summary>
    public const string FixReviewRules =
        "Report every finding in review_issues as {\"id\", \"severity\", \"category\"}: id is short and stable (letters, digits, _ or -); "
        + "a new finding gets an id not used before in this run, and an earlier finding keeps its id when you see it again; "
        + "severity is critical | blocking | major | minor | nit; category is correctness | regression | security | edge_case | test | "
        + "maintainability | style | documentation | performance | other. Report everything at once: when you find a problem, look for "
        + "every other place with the same pattern and report each instance now, not in a later round.";

    /// <summary>On a later fix-review round: re-check the earlier findings and what the latest fix touched.</summary>
    private static string RecheckOnly(DesktopDebugState s)
        => s.ReviewLoop is not { SeenIds.Count: > 0 } loop
            ? string.Empty
            : " This is a re-check. Re-check every earlier finding (" + DesktopReviewProgress.NewestIds(loop)
              + ") and keep their ids, and review everything the latest fix touched for the same kind of problem.";

    private static string ReproduceGoal(DesktopDebugState s)
    {
        var where = s.Environment switch
        {
            EnvProd => "The bug was seen in prod: never run anything against prod. Rebuild the failure from the redacted evidence and "
                       + "reproduce it in the closest runtime you can run here (the same runtime as prod, run locally). ",
            EnvStaging => "The bug was seen in staging: reproduce it in the same runtime, run locally, unless the project already gives you a safe way to run against staging. ",
            EnvTargetRuntime => "Reproduce it in the named target runtime (for example `wrangler dev` for Cloudflare Workers), not only in the default test runner. ",
            _ => "Reproduce it where the user saw it. ",
        };
        var retry = s.ReproAttempts > 0
            ? $"\n\nAttempt {(s.ReproAttempts + 1).ToString(CultureInfo.InvariantCulture)}: the previous attempt did not reproduce the bug. Try a different approach."
            : string.Empty;
        return "Reproduce the symptom and write a failing test or script that shows it. " + where
               + "Do not fix the bug. Report debug.reproduced = true only when it ran and failed for the reported reason, and report the "
               + "reproduction command and its failing output summary as one test_report document." + retry;
    }

    private static string FixGoal(DesktopDebugState s)
    {
        var sb = new StringBuilder("Fix the root cause in the reviewed root-cause document with the smallest change. ");
        sb.Append(s.NoRepro
            ? "There is no reproduction: add a regression test for the root cause. "
            : "The regression test from the reproduce stage must now pass in the target runtime. ");
        sb.Append("Run the full test suite too. Do not catch-all, disable the feature, or skip or weaken a test. ");
        // The engine sees only check codes and command counts, so the fix step records the full
        // evidence in its evidence document for the reviewer to judge.
        sb.Append("Report each of these in debug.checks: `error_handling` (at the root cause the failure is loud and handled, not swallowed), ");
        sb.Append("`logging` (where the changed path can fail and a logger is called for, add the logging that would have made this bug obvious, with the project's own logger and no user data or secret. ");
        sb.Append("Report `done` only for logging that is really there: name the log statement (file and line) in the evidence document and show output of a run that contains it. A test command alone is not evidence of logging. ");
        sb.Append("Report `not_applicable` when nothing in the changed path can fail or there is no logger and none is called for: write the reason in the evidence document and run at least one inspection command to look (counted in `commands`). ");
        sb.Append("Put the log statement and run output (for `done`), or the reason (for `not_applicable`), in the evidence document, not only in the reply's notes), ");
        sb.Append("`tracing` (add a trace or metric if the path needed one; not_applicable otherwise), `regression_test` and `failure_path_tests` ");
        sb.Append("(tests for the failure path). ");
        if (s.Rework is not null)
            sb.Append(ApprovalChanges.NoteFor("commit")).Append(' ');
        if (s.CommitApproved)
            sb.Append(ApprovalChanges.CommitApprovedNote).Append(' ');
        if (s.InstrumentationAdded)
            sb.Append("The hunt added temporary instrumentation: remove it, or keep it as permanent observability, and report debug.instrumentation = removed | kept with the reason in the evidence document. ");
        sb.Append("Report debug.repro_passed, tests_passed, the patch as one document, and the commands with their summarized output as one evidence document. ");
        sb.Append("Include the evidence for all checks in this step's evidence document on every try, also when nothing changed, because the fix review reads only the evidence document of the latest fix try.");
        if (s.Rejection.Count > 0)
            sb.Append("\n\nThe last fix was sent back: ").Append(string.Join(", ", s.Rejection)).Append('.');
        if (s.Rejection.Contains(ReviewChanges))
            sb.Append(" Fix each review finding everywhere the same pattern occurs, not only the line named, and add a test for each place you fix.");
        if (s.Rejection.Contains(DifferentApproach) && s.ReviewLoop is { } loop)
            sb.Append(' ').Append(DesktopReviewProgress.DifferentApproachNote(loop));
        if (s.Rejection.Contains(ReviewChanges) && !string.IsNullOrWhiteSpace(s.LoopDirection))
            sb.Append(" Keep to this direction from the ").Append(DesktopAuthors.Name(s.LoopDirectionBy)).Append(": ").Append(s.LoopDirection);
        return sb.ToString();
    }

    // ── Where a receipt leads ───────────────────────────────────────────

    public static DesktopDebugState Advance(
        DesktopDebugState s, string outcome, string? receiptJson, string? lastingErrorReason = null, bool abortedByPerson = false, bool? retryAutoRoundUsed = null)
    {
        if (s.IsTerminal || !s.ApprovalChanges || s.Stage != Fix) return AdvanceResult(s, outcome, receiptJson, lastingErrorReason, abortedByPerson, retryAutoRoundUsed);
        var rework = s.Rework is { Answered: false } open ? open : null;
        var next = AdvanceResult(s with { Rework = s.Rework is { } r ? r with { Answered = true } : null, CommitApproved = false }, outcome, receiptJson, lastingErrorReason, abortedByPerson, retryAutoRoundUsed);
        if (rework is not null && !next.IsTerminal && ApprovalChanges.IsUnchanged(receiptJson)
            && outcome is WaitForDesktopStepActivity.OutcomeSucceeded or WaitForDesktopStepActivity.OutcomeNeedsApproval)
        {
            var asked = CommitWait(s with { Steps = next.Steps, Assumptions = next.Assumptions, Rework = null }, rework.Denied);
            return asked with { PendingWait = asked.PendingWait! with { Question = ApprovalChanges.UnchangedNote + asked.PendingWait.Question } };
        }
        return next.Stage == Fix ? next : next with { Rework = null };
    }

    private static DesktopDebugState CommitWait(DesktopDebugState s, bool denied)
        => s with
        {
            WaitSeq = s.WaitSeq + 1,
            PendingWait = denied ? DesktopCyclePolicy.DeniedCommit(Fix, s.WaitSeq + 1, s.WaitTimeoutSeconds, approvalChanges: true)
                : ApprovalChanges.CommitApproval(Fix, s.WaitSeq + 1, s.WaitTimeoutSeconds, s.CommitSentBack),
        };

    /// <summary>The answer to the approval of the fix's commit, or to the question about a denied one.</summary>
    private static DesktopDebugState AfterCommitAnswer(DesktopDebugState s, PendingHumanWait wait, string choice, string by)
    {
        var denied = wait.ReasonCode == DesktopCyclePolicy.CommitDenied;
        // What a denied commit means, and what to change, only the person says. For any other the question stays open.
        if (by != DesktopLoopSettle.ByPerson && (denied || ApprovalChanges.IsChoice(choice))) return s;
        var cleared = s with { PendingWait = null, IsRevision = true };
        if (ApprovalChanges.IsChoice(choice))
            return cleared with
            {
                CommitApproved = false,
                CommitSentBack = true,
                Rework = new ApprovalRework(wait.WaitId, Fix, "commit", denied),
                Attempts = new Dictionary<string, int>(), FixRounds = 0, Rehypothesized = false, ReviewLoop = null,
                SettleExtraRounds = new Dictionary<string, int>(),
                LastResultCode = null, AnsweredResultCode = null, Rejection = Array.Empty<string>(),
                Said = DesktopAuthors.Add(s.Said, ApprovalChanges.SaidFor("commit"), by),
            };
        if (choice == "approve") return cleared with { CommitApproved = true, CommitSentBack = s.CommitSentBack && by != DesktopLoopSettle.ByPerson };
        return denied ? Terminal(cleared, Escalate, DesktopCyclePolicy.CommitDenied, "The person stopped this work at the fix's commit.") with { EndedByPerson = true } : CommitWait(cleared, denied: true);
    }

    private static DesktopDebugState AdvanceResult(
        DesktopDebugState s, string outcome, string? receiptJson, string? lastingErrorReason = null, bool abortedByPerson = false, bool? retryAutoRoundUsed = null)
    {
        if (s.IsTerminal) return s;
        var next = s with
        {
            Steps = s.Steps + 1, PendingWait = null, IsRevision = false,
            AutoRetriedStages = outcome == WaitForDesktopStepActivity.OutcomeSucceeded ? Array.Empty<string>() : s.AutoRetriedStages,
        };
        if (abortedByPerson)
            return Terminal(next, Escalate, "needs_person", "A person needs to look at this bug.") with { EndedByPerson = true };
        if (DesktopAssumptions.Of(receiptJson) is { Count: > 0 } assumed)
            next = next with { Assumptions = DesktopAssumptions.Merge(s.Assumptions, assumed) };

        // The file_issue step decides only whether the deferral was filed: the fix is done either way.
        if (s.Stage == FileIssue && s.Filing is { } filing)
        {
            var (f, needsApproval) = DesktopFileIssue.Apply(filing, outcome, Read(receiptJson), next.RunMark);
            if (!needsApproval && f.Status == DesktopFileIssue.Pending) return next with { Filing = f };
            if (!needsApproval) return FinishFiling(next with { Filing = f });
            var seq = next.WaitSeq + 1;
            return next with { Filing = f, WaitSeq = seq, PendingWait = DesktopFileIssue.ApprovalWait(f, FileIssue, seq, next.WaitTimeoutSeconds) };
        }

        if (outcome == WaitForDesktopStepActivity.OutcomeExpired)
            return Terminal(next, Halt, "wait_expired", "The step was not finished in time.");
        if (outcome == WaitForDesktopStepActivity.OutcomeFailed && !string.IsNullOrWhiteSpace(lastingErrorReason))
        {
            var result = $"{s.Stage}|{AutomaticAnswers.TempRetryErrorKey}";
            var same = s.KeepCountsOnAutoRetry && s.AnsweredResultCode == result;
            var autoUsed = retryAutoRoundUsed ?? (s.SameResultAutoAnswered == result);
            var tracked = next with
            {
                LastResultCode = result,
                AnsweredResultCode = same ? result : null,
                SameResultAutoAnswered = autoUsed ? result : null,
            };
            return AskWait(tracked, s.Stage, same ? SameResultAfterAnswer : lastingErrorReason,
                AutomaticAnswers.FormatLastingErrorQuestion(s.Stage, lastingErrorReason),
                personOnly: autoUsed, automaticRound: !autoUsed, originalReason: lastingErrorReason);
        }
        if (outcome == WaitForDesktopStepActivity.OutcomeFailed && DesktopResultWords.Names(Read(receiptJson)?.Notes, DesktopResultWords.CommitLost))
            return AskWait(next with { LastResultCode = $"{s.Stage}|{DesktopCyclePolicy.CommitLost}", AnsweredResultCode = null }, s.Stage, "step_failed",
                DesktopCyclePolicy.CommitLostQuestion, personOnly: true, originalReason: DesktopCyclePolicy.CommitLost);
        if (outcome == WaitForDesktopStepActivity.OutcomeBlocked)
        {
            if (!s.KeepCountsOnAutoRetry)
                return AskPerson(next, s.Stage, "blocked", $"The {s.Stage} step is blocked. Fix what blocks it on this computer and continue, or stop?");
            var blockedResult = $"{s.Stage}|blocked";
            var sameBlocked = s.AnsweredResultCode == blockedResult;
            var tracked = next with
            {
                LastResultCode = blockedResult,
                AnsweredResultCode = sameBlocked ? blockedResult : null,
                SameResultAutoAnswered = s.SameResultAutoAnswered == blockedResult ? blockedResult : null,
            };
            var personOnly = sameBlocked && s.SameResultAutoAnswered == blockedResult;
            var autoRound = !personOnly;
            return sameBlocked
                ? AskWait(tracked, s.Stage, "blocked",
                    $"The {s.Stage} step is still blocked right after your answer. Fix what blocks it on this computer and continue, or stop?",
                    personOnly: personOnly, automaticRound: autoRound)
                : AskWait(tracked, s.Stage, "blocked",
                    $"The {s.Stage} step is blocked. Fix what blocks it on this computer and continue, or stop?",
                    personOnly: false, automaticRound: true);
        }

        if (s is { ApprovalChanges: true, Stage: Fix } && outcome is WaitForDesktopStepActivity.OutcomeNeedsApproval or WaitForDesktopStepActivity.OutcomeDenied)
            return CommitWait(next, outcome == WaitForDesktopStepActivity.OutcomeDenied);

        var receipt = Read(receiptJson);
        // The step activity routes a succeeded receipt with review_approved / tests_passed /
        // lint_passed = false as needs_revision. Here that is the step's answer (a rejected root
        // cause, a rejected fix), so the stage rules below handle it.
        var gateAnswer = outcome == WaitForDesktopStepActivity.OutcomeNeedsRevision && receipt?.Status == ReceiptStatus.Succeeded;
        if (outcome != WaitForDesktopStepActivity.OutcomeSucceeded && !gateAnswer)
            return Retry(next);

        var d = receipt?.Debug;
        var doc = receipt?.Documents.FirstOrDefault();
        // Instrumentation stays on the computer even when this receipt is sent back.
        if (d?.InstrumentationAdded == true) next = next with { InstrumentationAdded = true };
        var missing = MissingEvidence(s, receipt);
        if (missing.Count > 0) return Retry(next, missing);
        next = next with { Missing = Array.Empty<string>() };

        switch (s.Stage)
        {
            case Intake:
            {
                var withEnv = d?.Environment is { } env ? next with { Environment = env } : next;
                if (withEnv.Environment is null) return Retry(next);
                return d?.Verdict switch
                {
                    VerdictReady => Go(withEnv, Gather),
                    VerdictClarify => AfterClarify(withEnv, d.Questions),
                    _ => Retry(next),
                };
            }

            case Gather:
                return d?.Evidence switch
                {
                    EvidenceEnough => Go(next, Reproduce),
                    EvidenceThin => next.InstrumentRounds < next.MaxInstrumentRounds
                        ? Go(next with { InstrumentRounds = next.InstrumentRounds + 1 }, Instrument)
                        : Go(next, Reproduce), // still thin after instrumenting: reproduce with what there is
                    _ => Retry(next),
                };

            case Instrument:
                return d?.InstrumentationAdded is null ? Retry(next) : Go(next, Gather);

            case Reproduce:
                if (d?.Reproduced is null) return Retry(next);
                if (d.Reproduced == true)
                    return Go(next with { Reproduction = Ref(receipt!.Documents.First(x => x.Kind == DocumentKind.TestReport && x.ByteLen > 0)) }, Hypothesize);
                return NotReproduced(next);

            case Hypothesize:
                if (d?.Hypotheses is null) return Retry(next);
                var hypotheses = d.Hypotheses.OrderBy(h => h.Rank).Select(h => new DebugHypothesis(h.Id, h.Rank)).ToList();
                var started = next with { Rounds = next.Rounds + 1, Hypotheses = hypotheses, ConfirmedId = null, Evidence = null, RootCauseRejected = false };
                return hypotheses.Count == 0 ? EndRound(started) : Go(started, Experiment);

            case Experiment:
                return AfterExperiment(next, d?.Results, doc);

            case RootCauseStage:
                return doc is null ? Retry(next) : Go(next with { RootCause = Ref(doc) }, RootCauseReview);

            case RootCauseReview:
                return receipt?.ReviewApproved switch
                {
                    true => StartFix(next, DesktopReviewSettle.ReadIssues(receipt.ReviewIssues), byPerson: false),
                    false when next.Rounds >= next.MaxRounds => BeginSettle(next, RootCauseReview, receipt!.ReviewIssues, next.RootCause?.Sha256),
                    false => EndRound(next with { RootCauseRejected = true, RootCause = null, ConfirmedId = null }),
                    _ => Retry(next),
                };

            case Fix:
                if (receipt!.TestsPassed is null || (!next.NoRepro && d?.ReproPassed is null)) return Retry(next);
                var patch = receipt.Documents.First(x => x.Kind == DocumentKind.Patch && x.ByteLen > 0);
                return Go(next with { Fix = Ref(patch), InstrumentationDisposition = d?.Instrumentation }, Verify);

            case Verify:
                if (receipt?.TestsPassed is null || d?.MatchesRootCause is null || d.Masking is null
                    || (!next.NoRepro && d.ReproPassed is null))
                    return Retry(next);
                var rejection = VerifyRejection(next, receipt);
                return rejection.Count == 0
                    ? Go(next with { Rejection = Array.Empty<string>() }, Review)
                    : SendBackToFix(next, rejection);

            case Review:
                return receipt?.ReviewApproved switch
                {
                    true => Terminal(next with { Rejection = Array.Empty<string>() }, Complete, "fixed", "Root cause found and fixed."),
                    false => ReviewRejected(next, receipt!),
                    _ => Retry(next),
                };

            case Settle:
                if (receipt?.Settle?.Votes is null || s.Settle is null) return Retry(next);
                return AfterTally(next, DesktopReviewSettle.Tally(s.Settle, receipt.Settle.Votes));

            case SettleOrchestrator:
                if (s.Settle is null) return Retry(next);
                if (s.Settle.Trigger is not null)
                    return LoopSettleWait(next, DesktopReviewSettle.DecideLoop(s.Settle, receipt?.Settle), string.Empty);
                return AfterTally(next, DesktopReviewSettle.DecideByOrchestrator(s.Settle, receipt?.Settle));

            default:
                return Terminal(next, Escalate, "unknown_stage", $"Unknown debugging stage '{s.Stage}'.");
        }
    }

    /// <summary>
    /// Applies an experiment round. The best-ranked confirmed hypothesis, with its evidence,
    /// advances to the root-cause document. With none confirmed the round ends.
    /// </summary>
    public static DesktopDebugState AfterExperiment(DesktopDebugState s, IReadOnlyList<DebugExperimentResult>? results, DocumentSummary? evidence)
    {
        var byId = (results ?? Array.Empty<DebugExperimentResult>())
            .GroupBy(r => r.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last().Result, StringComparer.Ordinal);
        var tested = s.Hypotheses
            .Select(h => h.Result is null && byId.TryGetValue(h.Id, out var r) ? h with { Result = r } : h)
            .ToList();
        if (tested.Count(h => h.Result is not null) == s.Hypotheses.Count(h => h.Result is not null))
            return Retry(s); // no result for any hypothesis of this round

        var confirmed = tested.Where(h => h.Result == Confirmed).OrderBy(h => h.Rank).FirstOrDefault();
        if (confirmed is not null)
            return evidence is null
                ? Retry(s) // a confirmation needs its evidence
                : Go(s with { Hypotheses = tested, ConfirmedId = confirmed.Id, Evidence = Ref(evidence) }, RootCauseStage);

        var next = s with { Hypotheses = tested };
        // Untested hypotheses left (the step stopped early): run the experiments again for them.
        return tested.Any(h => h.Result is null) ? Go(next, Experiment) : EndRound(next);
    }

    /// <summary>A round ended without a confirmed cause: a new round, or the user decides at the cap.</summary>
    public static DesktopDebugState EndRound(DesktopDebugState s)
    {
        var ruledOut = s.RuledOut + s.Hypotheses.Count(h => h.Result == RuledOutResult);
        var next = s with { RuledOut = ruledOut, Hypotheses = Array.Empty<DebugHypothesis>() };
        return next.Rounds >= next.MaxRounds ? PauseNoRootCause(next) : Go(next, Hypothesize);
    }

    public const string ReviewChanges = "review_changes";
    public const string DifferentApproach = "different_approach";

    /// <summary>
    /// The fix review asked for changes: a round of the review→fix loop. Progress spends no fix round;
    /// no progress once sends the fix back for a different approach; stuck or past the runaway guard settles.
    /// The review's findings are the open (major or worse) ones, or all of them when none is open.
    /// </summary>
    public static DesktopDebugState ReviewRejected(DesktopDebugState s, StepReceipt receipt)
    {
        var issues = DesktopReviewSettle.ReadIssues(receipt.ReviewIssues);
        if (issues is not { Count: > 0 })
        {
            // No finding ids: progress cannot be tracked, so the review keeps the fix-round budget
            // (as the issue cycle does); out of it, the Orchestrator settles (never accepted without ids).
            var spent = s with { FixRounds = s.FixRounds + 1, Rejection = new[] { ReviewChanges } };
            return spent.FixRounds > s.MaxFixRounds
                ? BeginLoopSettle(spent, null, DesktopReviewProgress.StuckReason)
                : Go(spent, Fix);
        }
        var open = issues.Where(i => DesktopReviewSettle.IsOpen(i.Severity)).ToList();
        var ids = (open.Count > 0 ? open : issues).Select(i => i.Id).ToList();
        var (verdict, loop) = DesktopReviewProgress.Judge(
            s.ReviewLoop, ids, receipt.TestsPassed != false, testsTotal: null, s.Fix?.Sha256, s.MaxReviewRounds);
        var next = s with { ReviewLoop = loop };
        return verdict switch
        {
            ReviewRoundVerdict.Progress => Go(next with { Rejection = new[] { ReviewChanges } }, Fix),
            ReviewRoundVerdict.TryDifferent => Go(next with { Rejection = new[] { ReviewChanges, DifferentApproach } }, Fix),
            _ => BeginLoopSettle(next with { Rejection = new[] { ReviewChanges } },
                open.Count > 0 ? open : issues,
                verdict == ReviewRoundVerdict.Stuck ? DesktopReviewProgress.StuckReason : DesktopReviewProgress.RoundCapReason),
        };
    }

    // ── A stuck fix-review loop: the Orchestrator first, the person without its authority ──

    /// <summary>The loop cannot go on by itself: the Orchestrator rates the open findings and decides.</summary>
    private static DesktopDebugState BeginLoopSettle(DesktopDebugState s, IReadOnlyList<SettleIssue>? issues, string trigger)
    {
        var used = s.SettleExtraRounds.TryGetValue(Review, out var u) ? u : 0;
        var settle = DesktopReviewSettle.Begin(
            (s.Settle?.Seq ?? 0) + 1, Review, DesktopReviewSettle.Orchestrator, issues, reviewers: 1, used, s.Fix?.Sha256)
            with { Trigger = trigger, AfterPersonsDirection = s.LoopDirectionBy == DesktopLoopSettle.ByPerson };
        return Go(s with { Settle = settle }, SettleOrchestrator);
    }

    private static string LoopStopMessage(DesktopDebugState s, string trigger)
        => trigger == DesktopReviewProgress.RoundCapReason
            ? $"The fix review loop reached its runaway guard ({s.MaxReviewRounds.ToString(CultureInfo.InvariantCulture)} rounds) while still progressing."
            : "The fix review loop is stuck: " + (s.ReviewLoop is { } l ? DesktopReviewProgress.Explain(l) : "no progress") + ", also after a different approach.";

    /// <summary>The wait for a decided loop settle (<see cref="DesktopLoopSettle.WaitFor"/>).</summary>
    private static DesktopDebugState LoopSettleWait(DesktopDebugState s, ReviewSettle settle, string prefix)
    {
        var tried = s.ReviewLoop is { } l
            ? $" Tried: {l.Rounds.ToString(CultureInfo.InvariantCulture)} fix review round(s), then a different approach; last result: {DesktopReviewProgress.Explain(l)}."
            : null;
        var seq = s.WaitSeq + 1;
        var wait = DesktopLoopSettle.WaitFor(settle, s.Stage, seq, s.WaitTimeoutSeconds, LoopStopMessage(s, settle.Trigger!), tried, prefix, repeated: s.ReviewLoop?.Repeated);
        // The wait after a settle without an answer is the person's when settle_choices is declared without marked_answers.
        if (s.SettleChoices && !s.MarkedAnswers && settle.Decision == DesktopReviewSettle.Person)
            wait = AsPersonOnlyWait(wait);
        return s with
        {
            Settle = settle,
            WaitSeq = seq,
            PendingWait = wait,
        };
    }

    /// <summary>
    /// The answer to a stuck fix-review loop's wait: a direction (back to fix), a re-plan (the cause may
    /// be wrong: a new hypothesis round), a deferral (complete, the findings deferred), or cancel.
    /// </summary>
    private static DesktopDebugState AfterLoopSettleAnswer(
        DesktopDebugState s, ReviewSettle settle, PendingHumanWait wait, string choice, string? answer, string by)
    {
        switch (DesktopLoopSettle.Answer(settle, wait, choice, answer, by, requireDirectionDocument: true))
        {
            case LoopAnswer.Continue c:
            {
                var extra = c.By != DesktopLoopSettle.ByPerson
                    ? new Dictionary<string, int>(s.SettleExtraRounds) { [Review] = (s.SettleExtraRounds.TryGetValue(Review, out var u) ? u : 0) + 1 }
                    : s.SettleExtraRounds;
                var next = s with
                {
                    Settle = DesktopLoopSettle.Resolved(c),
                    SettleExtraRounds = extra,
                    ReviewLoop = DesktopReviewProgress.AfterDirection(s.ReviewLoop),
                    LoopDirection = c.Direction,
                    LoopDirectionBy = c.By,
                    Rejection = new[] { ReviewChanges },
                };
                if (!c.Replan) return Go(next, Fix);
                var ruledOut = next.RuledOut + next.Hypotheses.Count(h => h.Result == RuledOutResult);
                return Go(next with
                {
                    RootCauseRejected = true, RootCause = null, ConfirmedId = null, RuledOut = ruledOut, Fix = null, FixRounds = 0,
                    Hypotheses = Array.Empty<DebugHypothesis>(), MaxRounds = next.Rounds + 1,
                }, Hypothesize);
            }
            case LoopAnswer.Defer d:
            {
                var deferred = s with
                {
                    Settle = DesktopLoopSettle.Resolved(d),
                    Rejection = Array.Empty<string>(),
                    DeferredAs = d.Kind,
                    FixWhen = d.When,
                    DeferredBy = d.By,
                    DeferMessage = "Root cause found and fixed; the "
                        + DesktopAuthors.Name(d.By)
                        + (d.Kind == DesktopFindingRisk.TechDebt ? " deferred the review's open findings as tech debt" : " accepted the review's open findings as a known issue")
                        + (d.When == DesktopFindingRisk.WhenFixNext ? " (fix queued next)." : " (backlog)."),
                };
                var tried = s.ReviewLoop is { } l
                    ? DesktopFileIssue.TriedOf($"{l.Rounds.ToString(CultureInfo.InvariantCulture)} fix review round(s)", l, d.Shown)
                    : null;
                var filing = DesktopFileIssue.Plan(WorkflowId, ReviewLabel(d.Settle.ReviewStage), d.Settle, d.Shown, d.Kind, d.When, d.By,
                    d.SuggestedFix, subject: null, tried, s.RunMark);
                return deferred.FileIssueSupported
                    ? Go(deferred with { Filing = filing }, FileIssue)
                    : FinishFiling(deferred with { Filing = DesktopFileIssue.NotFiledAs(filing, DesktopFileIssue.Unsupported) });
            }
            case LoopAnswer.AskAgain a:
                return LoopSettleWait(s, a.Settle, a.Prefix);
            case LoopAnswer.Cancel x:
                return Terminal(s with { Settle = x.Settle }, Halt, "cancelled",
                    $"The {DesktopAuthors.Name(by)} cancelled the run when the fix review loop could not go on by itself.") with { EndedByPerson = by == DesktopLoopSettle.ByPerson };
            default:
                throw new InvalidOperationException("unknown loop answer");
        }
    }

    /// <summary>The fix was sent back by verify or review. After <see cref="DesktopDebugState.MaxFixRounds"/> a person decides.</summary>
    public static DesktopDebugState SendBackToFix(DesktopDebugState s, IReadOnlyList<string> reasons)
    {
        var rounds = s.FixRounds + 1;
        var next = s with { FixRounds = rounds, Rejection = reasons.ToList() };
        if (rounds <= s.MaxFixRounds) return Go(next, Fix);
        if (!s.Rehypothesized)
        {
            // The fix keeps being rejected: the cause may be wrong. One more hypothesis round.
            var ruledOut = next.RuledOut + next.Hypotheses.Count(h => h.Result == RuledOutResult);
            return Go(next with
            {
                Rehypothesized = true, FixRounds = 0, Fix = null,
                RootCauseRejected = true, RootCause = null, ConfirmedId = null, RuledOut = ruledOut,
                Hypotheses = Array.Empty<DebugHypothesis>(), MaxRounds = next.Rounds + 1,
            }, Hypothesize);
        }
        return AskPerson(next, Fix,
            reasons.Any(r => r.StartsWith("masking:", StringComparison.Ordinal)) ? "fix_masks_symptom" : "fix_rejected",
            $"The fix keeps being sent back ({string.Join(", ", reasons)}), also after looking for another cause. Add what you know on this computer and continue, or stop?");
    }

    private static DesktopDebugState NotReproduced(DesktopDebugState s)
    {
        var attempts = s.ReproAttempts + 1;
        var next = s with { ReproAttempts = attempts };
        return attempts >= s.MaxReproAttempts ? PauseNotReproduced(next) : Go(next, Reproduce);
    }

    private static DesktopDebugState AfterClarify(DesktopDebugState s, IReadOnlyList<WaitQuestion>? asked)
    {
        if (s.IntakeRounds >= s.IntakeRoundLimit) return Go(s, Gather);
        var fresh = NewQuestionsOf(s, asked);
        return fresh.Count == 0 ? Go(s, Gather) : PauseForAnswers(s, fresh);
    }

    /// <summary>The user's choice at a wait, or the wait's expiry.</summary>
    /// <param name="keepCounters">The answer is not the person's (<see cref="AutomaticAnswers.KeepsCounters"/>): the attempts go on where they were.</param>
    public static DesktopDebugState ApplyHumanResponse(
        DesktopDebugState s, bool timedOut, string? choice, string? answer = null, string by = DesktopLoopSettle.ByPerson, bool keepCounters = false)
    {
        var next = Answered(s, timedOut, choice, answer, by, keepCounters);
        var wait = AutomaticAnswers.StaysWith(s.PendingWait, next.PendingWait, sameStage: next.Stage == s.Stage, by);
        return ReferenceEquals(wait, next.PendingWait) ? next : next with { PendingWait = wait };
    }

    private static DesktopDebugState Answered(
        DesktopDebugState s, bool timedOut, string? choice, string? answer, string by, bool keepCounters)
    {
        if (s.IsTerminal) return s;
        // The wait after a settle without an answer is the person's.
        if (!timedOut && by != DesktopLoopSettle.ByPerson && IsPersonOnlySettleWait(s, s.PendingWait))
            return s with { PendingWait = AsPersonOnlyWait(s.PendingWait!, handedOver: true) };
        if (AutomaticAnswers.HandOver(s.PendingWait, timedOut, choice, by) is { } handed) return s with { PendingWait = handed };
        if (s.Stage == FileIssue && s.Filing is { } filing && DesktopFileIssue.IsApprovalWait(s.PendingWait))
        {
            var (after, wait, done) = DesktopFileIssue.Answer(filing, timedOut, choice, FileIssue, s.WaitSeq + 1, s.WaitTimeoutSeconds, s.RunMark);
            var answered = s with { PendingWait = wait, WaitSeq = wait is null ? s.WaitSeq : s.WaitSeq + 1, Filing = after };
            return done ? FinishFiling(answered) : answered;
        }
        var cleared = s with { PendingWait = null };
        if (timedOut)
            return Terminal(cleared, Halt, "wait_expired",
                DesktopReviewSettle.IsSettleStage(s.Stage) && s.Settle?.Trigger is { } trigger
                    ? $"Nobody decided in time how the fix review loop goes on ({trigger})."
                    : "Nobody answered in time.");
        if (s.PendingWait is null)
            return Terminal(cleared, Escalate, "unexpected_response", "The run was not waiting for an answer.");

        var c = (choice ?? string.Empty).Trim().ToLowerInvariant();
        if (s is { Stage: Fix, PendingWait: { Kind: "action_approval", ActionKey: "commit" } commit })
            return AfterCommitAnswer(s, commit, c, by);
        // A stuck loop's settle first: its "retry" is the person's direction, not a "not done" answer.
        if (DesktopReviewSettle.IsSettleStage(s.Stage) && s.Settle is { Trigger: not null } loopSettle
            && DesktopLoopSettle.IsLoopWait(loopSettle, s.PendingWait))
            return AfterLoopSettleAnswer(cleared, loopSettle, s.PendingWait, c, answer, by);
        cleared = cleared with
        {
            Said = c switch
            {
                ChoiceAnswer => DesktopAuthors.Add(s.Said, "answers to " + string.Join(", ", s.PendingWait.Questions?.Select(q => q.Id) ?? new[] { "the questions" }), by),
                ChoiceMoreInfo or ChoiceRetry => DesktopAuthors.Add(s.Said, $"added what the {s.Stage} step needed", by),
                _ => s.Said,
            },
        };
        var keep = keepCounters || (s.KeepCountsOnAutoRetry && by != DesktopLoopSettle.ByPerson);
        var remembered = s.PendingWait.ReasonCode is "step_failed" or "evidence_missing" or SameResultAfterAnswer
                         || (s.KeepCountsOnAutoRetry && s.PendingWait.ReasonCode is "blocked"
                             or StepErrorClassifier.TemporaryErrorExhausted or StepErrorClassifier.RetryAfterExceedsWindow)
            ? s.LastResultCode : null;
        if (keep && c == ChoiceRetry)
            return cleared with
            {
                IsRevision = true,
                AutoRetriedStages = s.AutoRetriedStages.Append(s.Stage).Distinct(StringComparer.Ordinal).ToList(),
                AnsweredResultCode = s.KeepCountsOnAutoRetry ? remembered : null,
                SameResultAutoAnswered = s.KeepCountsOnAutoRetry ? remembered : null,
            };
        if (c == ChoiceRetry)
            // The person answered a "not done" question: the counters start over and the flow carries on.
            // The answered result is kept, so the same result straight after it asks again at once.
            return cleared with
            {
                IsRevision = true, Rehypothesized = false, FixRounds = 0,
                Attempts = new Dictionary<string, int>(),
                AutoRetriedStages = s.KeepCountsOnAutoRetry ? Array.Empty<string>() : s.AutoRetriedStages,
                AnsweredResultCode = remembered,
                SameResultAutoAnswered = null,
            };
        // A settle wait never offers retry, so this comes after the "not done" answer above.
        if (DesktopReviewSettle.IsSettleStage(s.Stage) && s.Settle is { } settle)
            return AfterSettleAnswer(cleared, settle, s.PendingWait!, choice, by);

        return (s.Stage, c) switch
        {
            (Intake, ChoiceAnswer) => Go(cleared, Intake),
            (Intake, ChoiceProceed) => Go(cleared, Gather),
            (Reproduce, ChoiceMoreInfo) => Go(cleared with { ReproAttempts = 0 }, Reproduce),
            (Reproduce, ChoiceNoRepro) => Go(cleared with { NoRepro = true, NoReproBy = by }, Hypothesize),
            (Hypothesize, ChoiceMoreInfo) => Go(cleared with { MaxRounds = s.Rounds + 1 }, Hypothesize),
            _ => Terminal(cleared, Escalate, c == ChoiceStop ? s.PendingWait.OriginalReasonCode ?? "needs_person" : "needs_person",
                "A person needs to look at this bug.") with { EndedByPerson = by == DesktopLoopSettle.ByPerson && s.PendingWait.Options.Any(o => o.Id == c) },
        };
    }

    // ── Terminal directive ──────────────────────────────────────────────

    public static DesktopStepDirective TerminalDirective(DesktopDebugState s) => EndOf(s) with { CommitSentBack = s.CommitSentBack, EndedByPerson = s.EndedByPerson };

    private static DesktopStepDirective EndOf(DesktopDebugState s) => s.Stage switch
    {
        Complete => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Complete,
            StageId = "complete",
            Document = s.RootCause,
            Fix = s.Fix,
            RegressionTest = s.Reproduction,
            AssumptionsJson = DesktopAssumptions.Json(s.Assumptions),
        },
        Halt => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Halt, StageId = s.LastStage ?? "done",
            ReasonCode = s.ReasonCode ?? "halted", Message = s.Message ?? "halted",
        },
        _ => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Escalate, StageId = s.LastStage ?? "done",
            ReasonCode = s.ReasonCode ?? "escalated", Message = s.Message ?? "escalated",
        },
    };

    public static string RunOutcomeOf(DesktopDebugState s) => s.Stage switch
    {
        Complete => "completed",
        Halt => "halted",
        _ => "escalated",
    };

    /// <summary>A short label for the stage, for the client's thread view.</summary>
    public static string StageLabel(string stageId, bool waitingForHuman) => stageId switch
    {
        Intake => waitingForHuman ? "Waiting for your answers" : "Reading the bug report",
        FileIssue => waitingForHuman ? "Filing the deferred issue: waiting for you" : "Filing the deferred issue",
        Gather => "Checking logs, data and config",
        Instrument => "Adding temporary tracing",
        Reproduce => waitingForHuman ? "Could not reproduce: waiting for you" : "Reproducing the bug",
        Hypothesize => waitingForHuman ? "No cause found yet: waiting for you" : "Listing possible causes",
        Experiment => "Testing the causes",
        RootCauseStage => "Writing the root cause",
        RootCauseReview => "Reviewing the root cause",
        Fix => "Fixing",
        Verify => "Checking the fix",
        Review => "Reviewing the fix",
        Settle => waitingForHuman ? "Settling the review: waiting for you" : "Settling the review: team vote",
        SettleOrchestrator => waitingForHuman ? "Settling the review: waiting for you" : "Settling the review",
        _ => stageId,
    };

    // ── Helpers ─────────────────────────────────────────────────────────

    public static string Serialize(DesktopDebugState s) => JsonSerializer.Serialize(s, StateJson);

    public static DesktopDebugState Deserialize(string json)
        => JsonSerializer.Deserialize<DesktopDebugState>(json, StateJson)
           ?? throw new InvalidOperationException("Empty desktop debug state.");

    /// <summary>Accepted progress: move to <paramref name="stage"/> and reset the retry count of both stages.</summary>
    private static DesktopDebugState Go(DesktopDebugState s, string stage)
    {
        s = ClearAnswered(s);
        if (!s.Attempts.ContainsKey(s.Stage) && !s.Attempts.ContainsKey(stage)) return s with { Stage = stage };
        var attempts = new Dictionary<string, int>(s.Attempts);
        attempts.Remove(s.Stage);
        attempts.Remove(stage);
        return s with { Stage = stage, Attempts = attempts };
    }

    /// <summary>A result as closed codes: a code carrying the agent's own hypothesis id
    /// ("prediction:h1") keeps only its kind, and each kind counts once.</summary>
    internal static string ResultOf(string stage, IReadOnlyList<string>? missing)
        => missing is { Count: > 0 }
            ? $"{stage}|evidence_missing|{string.Join(",", missing.Select(ResultKindOf).Distinct(StringComparer.Ordinal).OrderBy(m => m, StringComparer.Ordinal))}"
            : $"{stage}|step_failed";

    private static string ResultKindOf(string missing)
        => missing.StartsWith("prediction:", StringComparison.Ordinal) ? "prediction"
            : missing.StartsWith("one_variable:", StringComparison.Ordinal) ? "one_variable"
            : missing;

    /// <summary>The answered stage succeeded: its answered result is no longer remembered.</summary>
    private static DesktopDebugState ClearAnswered(DesktopDebugState s)
        => s with
        {
            AnsweredResultCode = s.AnsweredResultCode is { } r && r.StartsWith(s.Stage + "|", StringComparison.Ordinal) ? null : s.AnsweredResultCode,
            SameResultAutoAnswered = s.SameResultAutoAnswered is { } sr && sr.StartsWith(s.Stage + "|", StringComparison.Ordinal) ? null : s.SameResultAutoAnswered,
        };

    private static DesktopDebugState Retry(DesktopDebugState s, IReadOnlyList<string>? missing = null)
    {
        var used = (s.Attempts.TryGetValue(s.Stage, out var a) ? a : 0) + 1;
        if (s.SettleChoices && DesktopReviewSettle.ExhaustedWithoutAnswer(s.Stage, s.Settle, used, s.RetryLimit + 1, s.AnsweredResultCode))
            return SettleWithoutAnAnswer(s, s.Settle!);
        var result = ResultOf(s.Stage, missing);
        var next = s with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [s.Stage] = used },
            IsRevision = true,
            Missing = missing ?? Array.Empty<string>(),
            LastResultCode = result,
            AnsweredResultCode = s.AnsweredResultCode == result ? result : null,
            SameResultAutoAnswered = s.SameResultAutoAnswered == result ? result : null,
        };
        if (s.AnsweredResultCode == result)
        {
            var personOnly = s.SameResultAutoAnswered == result;
            return AskWait(next, s.Stage, SameResultAfterAnswer,
                missing is { Count: > 0 }
                    ? $"The {s.Stage} step came back the same right after your answer: it still does not report {string.Join(", ", missing)}. Add what you know on this computer and continue, or stop?"
                    : $"The {s.Stage} step came back the same right after your answer: it still fails. Fix what stops it on this computer and continue, or stop?",
                personOnly: personOnly, automaticRound: s.KeepCountsOnAutoRetry ? !personOnly : null);
        }
        return used <= s.RetryLimit
            ? next
            : AskPerson(next, s.Stage, missing is { Count: > 0 } ? "evidence_missing" : "step_failed",
                missing is { Count: > 0 }
                    ? $"The {s.Stage} step keeps coming back without what it must report ({string.Join(", ", missing)}). Add what you know on this computer and continue, or stop?"
                    : $"The {s.Stage} step keeps failing. Fix what stops it on this computer and continue, or stop?");
    }

    /// <summary>
    /// Pause for the person: the work is not done and the flow cannot get further by itself.
    /// <c>retry</c> carries on at <paramref name="resumeAt"/> with the counters starting over; only the person stops it.
    /// </summary>
    private static DesktopDebugState AskPerson(DesktopDebugState s, string resumeAt, string reason, string question)
        => AskWait(s, resumeAt, reason, question);

    private static DesktopDebugState AskWait(
        DesktopDebugState s, string resumeAt, string reason, string question, bool personOnly = false, bool? automaticRound = null,
        string? originalReason = null)
    {
        var seq = s.WaitSeq + 1;
        var wait = new PendingHumanWait
        {
            WaitId = $"wait-{resumeAt}-{seq}",
            Kind = "escalation",
            Purpose = WaitPurposes.TechnicalStop,
            ReasonCode = reason,
            Question = question,
            Options = new[]
            {
                new DesktopWaitOption(ChoiceRetry, "Continue: I added what is needed on this computer"),
                new DesktopWaitOption(ChoiceStop, "Stop this work"),
            },
            TimeoutSeconds = s.WaitTimeoutSeconds,
            OriginalReasonCode = originalReason ?? reason,
            AutomaticRound = automaticRound ?? (reason == "blocked" ? !s.AutoRetriedStages.Contains(resumeAt) : null),
        };
        return s with { Stage = resumeAt, WaitSeq = seq, PendingWait = personOnly ? wait.ForThePerson() : wait };
    }


    private static List<DesktopWaitQuestion> NewQuestionsOf(DesktopDebugState s, IReadOnlyList<WaitQuestion>? asked)
    {
        var seen = new HashSet<string>(s.AskedKeys, StringComparer.Ordinal);
        var round = s.IntakeRounds + 1;
        var list = new List<DesktopWaitQuestion>();
        foreach (var q in asked ?? Array.Empty<WaitQuestion>())
        {
            if (string.IsNullOrWhiteSpace(q.Text)) continue;
            var key = DesktopRequirementsPolicy.QuestionKey(q.Text);
            if (key.Length == 0 || !seen.Add(key)) continue;
            var id = string.IsNullOrWhiteSpace(q.Id) ? $"r{round}q{list.Count + 1}" : q.Id!;
            list.Add(new DesktopWaitQuestion(id, q.Text.Trim(), (q.Options ?? new()).Take(DesktopRequirementsPolicy.MaxOptions).ToList()));
            if (list.Count == DesktopRequirementsPolicy.MaxQuestions) break;
        }
        return list;
    }

    private static DesktopDebugState PauseForAnswers(DesktopDebugState s, IReadOnlyList<DesktopWaitQuestion> questions)
    {
        var seq = s.WaitSeq + 1;
        return s with
        {
            Stage = Intake,
            IntakeRounds = s.IntakeRounds + 1,
            WaitSeq = seq,
            OpenQuestions = questions,
            AskedKeys = s.AskedKeys.Concat(questions.Select(q => DesktopRequirementsPolicy.QuestionKey(q.Text))).ToList(),
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Intake}-{seq}",
                Kind = "question",
                Purpose = WaitPurposes.Question,
                ReasonCode = "clarifying_questions",
                Question = questions.Count == 1
                    ? "Tamma has a question about this bug."
                    : $"Tamma has {questions.Count.ToString(CultureInfo.InvariantCulture)} questions about this bug.",
                Options = new[]
                {
                    new DesktopWaitOption(ChoiceAnswer, "Answer the questions"),
                    new DesktopWaitOption(ChoiceProceed, "Skip: investigate with what is there"),
                    new DesktopWaitOption(ChoiceEscalate, "Hand it to a person"),
                },
                Questions = questions,
                TimeoutSeconds = s.WaitTimeoutSeconds,
            },
        };
    }

    private static DesktopDebugState PauseNotReproduced(DesktopDebugState s)
    {
        var seq = s.WaitSeq + 1;
        return s with
        {
            Stage = Reproduce,
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Reproduce}-{seq}",
                Kind = "escalation",
                Purpose = WaitPurposes.TechnicalStop,
                ReasonCode = "not_reproduced",
                Question = $"Tamma could not reproduce the bug in {s.ReproAttempts.ToString(CultureInfo.InvariantCulture)} tries.",
                Options = new[]
                {
                    new DesktopWaitOption(ChoiceMoreInfo, "I added more information: try again"),
                    new DesktopWaitOption(ChoiceNoRepro, "Go on without a reproduction"),
                    new DesktopWaitOption(ChoiceEscalate, "Hand it to a person"),
                },
                TimeoutSeconds = s.WaitTimeoutSeconds,
            },
        };
    }

    private static DesktopDebugState PauseNoRootCause(DesktopDebugState s)
    {
        var seq = s.WaitSeq + 1;
        return s with
        {
            Stage = Hypothesize,
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Hypothesize}-{seq}",
                Kind = "escalation",
                Purpose = WaitPurposes.TechnicalStop,
                ReasonCode = "no_root_cause",
                Question = $"Tamma did not confirm a root cause in {s.Rounds.ToString(CultureInfo.InvariantCulture)} rounds.",
                Options = new[]
                {
                    new DesktopWaitOption(ChoiceMoreInfo, "I added more information: try one more round"),
                    new DesktopWaitOption(ChoiceEscalate, "Hand it to a person"),
                },
                TimeoutSeconds = s.WaitTimeoutSeconds,
            },
        };
    }

    // ── Settle ──────────────────────────────────────────────────────────

    private static string ReviewLabel(string stage) => stage == RootCauseReview ? "root-cause review" : "fix review";

    /// <summary>The review hit its cap and still asks for changes: the declared settler takes it.</summary>
    private static DesktopDebugState BeginSettle(DesktopDebugState s, string reviewStage, IReadOnlyList<ReviewIssueRef>? issues, string? docSha)
    {
        var used = s.SettleExtraRounds.TryGetValue(reviewStage, out var u) ? u : 0;
        var settle = DesktopReviewSettle.Begin(
            (s.Settle?.Seq ?? 0) + 1, reviewStage, SettleBy[reviewStage], DesktopReviewSettle.ReadIssues(issues), reviewers: 1, used, docSha);
        return Go(s with { Settle = settle }, DesktopReviewSettle.NextStage(settle));
    }

    private static DesktopDebugState SettleWithoutAnAnswer(DesktopDebugState s, ReviewSettle settle)
        => AfterTally(ClearAnswered(s) with
        {
            Attempts = s.Attempts.Where(a => a.Key != s.Stage).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal),
            IsRevision = false,
            Missing = Array.Empty<string>(),
        }, DesktopReviewSettle.DecideWithoutAnswer(s.Stage, settle));

    private static bool IsPersonOnlySettleWait(DesktopDebugState s, PendingHumanWait? wait)
        => s.SettleChoices && !s.MarkedAnswers && wait is not null
           && DesktopReviewSettle.IsSettleStage(s.Stage)
           && wait.ReasonCode is DesktopReviewSettle.ReasonPerson
               or DesktopReviewProgress.StuckReason
               or DesktopReviewProgress.RoundCapReason;

    private static PendingHumanWait AsPersonOnlyWait(PendingHumanWait wait, bool handedOver = false)
        => wait.ForThePerson() with { HandedOver = handedOver || wait.HandedOver };

    private static DesktopDebugState AfterTally(DesktopDebugState s, ReviewSettle settle)
    {
        var next = s with { Settle = settle };
        if (!settle.IsDecided) return Go(next, SettleOrchestrator);
        if (settle.Trigger is not null) return LoopSettleWait(next, settle, string.Empty);
        var seq = s.WaitSeq + 1;
        var wait = DesktopReviewSettle.WaitFor(settle, s.Stage, seq, s.WaitTimeoutSeconds, ReviewLabel(settle.ReviewStage));
        // The wait after a settle without an answer is the person's when settle_choices is declared without marked_answers.
        if ((s.SettleChoices && !s.MarkedAnswers && settle.Decision == DesktopReviewSettle.Person)
            || (s.RootCauseRefusedByPerson && settle.ReviewStage == RootCauseReview))
            wait = AsPersonOnlyWait(wait);
        return next with
        {
            WaitSeq = seq,
            PendingWait = wait,
        };
    }

    /// <summary>The root cause is accepted. After the person sent one back, only their own approval starts the fix.</summary>
    private static DesktopDebugState StartFix(DesktopDebugState s, IReadOnlyList<SettleIssue>? issues, bool byPerson)
    {
        if (byPerson || !s.RootCauseRefusedByPerson) return Go(s with { RootCauseRefusedByPerson = false }, Fix);
        var used = s.SettleExtraRounds.TryGetValue(RootCauseReview, out var u) ? u : 0;
        var settle = DesktopReviewSettle.Begin(
            (s.Settle?.Seq ?? 0) + 1, RootCauseReview, DesktopReviewSettle.Orchestrator, issues ?? Array.Empty<SettleIssue>(), reviewers: 1, used, s.RootCause?.Sha256)
            with { Decision = DesktopReviewSettle.Person, DecidedBy = DesktopReviewSettle.ByRule, ReviseAllowed = true };
        var seq = s.WaitSeq + 1;
        var wait = DesktopReviewSettle.WaitFor(settle, SettleOrchestrator, seq, s.WaitTimeoutSeconds, ReviewLabel(RootCauseReview));
        return Go(s, SettleOrchestrator) with
        {
            Settle = settle,
            WaitSeq = seq,
            PendingWait = AsPersonOnlyWait(wait with
            {
                Question = "A cause is ready to be fixed, and the decision is yours. Read it on this computer: fix this cause, look for another one, or stop?",
                Options = wait.Options.Select(o => o.Id switch
                {
                    DesktopReviewSettle.ChoiceAccept => o with { Label = "Fix this cause" },
                    DesktopReviewSettle.ChoiceRevise => o with { Label = "Look for another cause" },
                    _ => o,
                }).ToList(),
            }),
        };
    }

    private static DesktopDebugState AfterSettleAnswer(DesktopDebugState s, ReviewSettle settle, PendingHumanWait wait, string? choice, string by)
    {
        var (outcome, updated) = DesktopReviewSettle.Respond(settle, wait, choice);
        var next = s with { Settle = updated };
        var review = settle.ReviewStage;
        switch (outcome)
        {
            case SettleOutcome.AskAgain:
                var seq = s.WaitSeq + 1;
                var again = DesktopReviewSettle.WaitFor(updated, s.Stage, seq, s.WaitTimeoutSeconds, ReviewLabel(review));
                return next with { WaitSeq = seq, PendingWait = s.RootCauseRefusedByPerson && review == RootCauseReview ? AsPersonOnlyWait(again) : again };

            case SettleOutcome.Accept when review == RootCauseReview:
                return StartFix(next, updated.Issues, byPerson: by == DesktopLoopSettle.ByPerson);
            case SettleOutcome.Accept:
                return Terminal(next with { Rejection = Array.Empty<string>() }, Complete, "fixed_with_follow_ups",
                    "Root cause found and fixed; the review's open issues are follow-ups.");

            case SettleOutcome.Revise:
            {
                var extra = new Dictionary<string, int>(s.SettleExtraRounds) { [review] = (s.SettleExtraRounds.TryGetValue(review, out var u) ? u : 0) + 1 };
                var granted = next with { SettleExtraRounds = extra };
                if (review == RootCauseReview)
                {
                    var ruledOut = granted.RuledOut + granted.Hypotheses.Count(h => h.Result == RuledOutResult);
                    return Go(granted with
                    {
                        RootCauseRefusedByPerson = s.RootCauseRefusedByPerson || DesktopReviewSettle.SentBackByPerson(choice, by),
                        RootCauseRejected = true, RootCause = null, ConfirmedId = null, RuledOut = ruledOut,
                        Hypotheses = Array.Empty<DebugHypothesis>(), MaxRounds = granted.Rounds + 1,
                    }, Hypothesize);
                }
                return Go(granted with { MaxFixRounds = granted.FixRounds }, Fix);
            }

            default:
                return Terminal(next, Escalate, review == RootCauseReview ? "root_cause_rejected" : "fix_rejected",
                    "The review ran out of rounds and was not settled; a person needs to look.") with { EndedByPerson = by == DesktopLoopSettle.ByPerson };
        }
    }

    /// <summary>Done with the deferral recorded: filed (#N) or, loudly, not filed and why.</summary>
    private static DesktopDebugState FinishFiling(DesktopDebugState s)
        => Terminal(s, Complete, s.DeferredAs ?? "completed",
            ((s.DeferMessage ?? "Root cause found and fixed.") + " " + DesktopFileIssue.Summary(s.Filing!)).Trim());

    private static DesktopDebugState Terminal(DesktopDebugState s, string stage, string reason, string message)
        => s with { Stage = stage, ReasonCode = reason, Message = message, LastStage = s.Stage, PendingWait = null };

    private static StepReceipt? Read(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try { return BrainCellWire.Deserialize<StepReceipt>(receiptJson); }
        catch (JsonException) { return null; }
    }

    private static DesktopDocumentRef Ref(DocumentSummary doc)
        => new(JsonSerializer.Serialize(doc.Kind, BrainCellWire.Options).Trim('"'), doc.Sha256, doc.ByteLen);

    /// <summary>The step brief: the prompt to use, the goal and the run's counters. No bug-report text.</summary>
    private static string Brief(DesktopDebugState s, string goal)
    {
        var (role, action) = StagePrompts[s.Stage];
        var sb = new BriefText();
        sb.Append("# Debug: ").Append(s.Stage).Append("\n\n");
        sb.Append("Use the ").Append(role).Append(" `").Append(action).Append("` prompt on the bug report this run was started for. ");
        sb.Append(goal).Append('\n');
        if (s.MeasuredFailure is { } f)
            sb.Append("\nHanded over from a coding run: its last measured run, at ").Append(f.Stage).Append(", had ")
              .Append(f.TestsFailed.ToString(CultureInfo.InvariantCulture)).Append(" failing tests")
              .Append(f.FailedChecks.Count > 0 ? " and failed: " + string.Join(", ", f.FailedChecks) : string.Empty)
              .Append(". The names and the output are on this computer. Do not change the red tests.");
        if (s.Environment is { } env) sb.Append("\nWhere the bug shows: ").Append(env).Append('.');
        if (s.NoRepro) sb.Append("\nThere is no reproduction: ").Append(s.NoReproBy is null ? "it was decided" : $"the {DesktopAuthors.Name(s.NoReproBy)} chose").Append(" to go on without one.");
        if (s.Rounds > 0)
            sb.Append("\nHypothesis round ").Append(s.Rounds.ToString(CultureInfo.InvariantCulture))
              .Append(" of ").Append(s.MaxRounds.ToString(CultureInfo.InvariantCulture))
              .Append("; ruled out so far: ").Append(s.RuledOut.ToString(CultureInfo.InvariantCulture)).Append('.');
        if (s.RootCauseRejected && s.Stage == Hypothesize)
            sb.Append(s.Rehypothesized && s.Rejection.Count > 0
                ? $"\nThe fix for the last root cause kept being sent back ({string.Join(", ", s.Rejection)}). The cause may be wrong: look for another one."
                : "\nThe independent reviewer did not accept the last root cause. Use the review on this computer.");
        if (!string.IsNullOrWhiteSpace(s.OriginalRequest)) sb.Append("\n\n## Original request\n\n").Append(DesktopCyclePolicy.Truncate(s.OriginalRequest, 4_000)).Append('\n');
        sb.AppendSaid(s.Said).AppendAssumptions(s.Assumptions);
        if (s.IsRevision)
        {
            var attempt = s.Attempts.TryGetValue(s.Stage, out var a) ? a : 0;
            sb.Append("\n\n## Revision ").Append(attempt.ToString(CultureInfo.InvariantCulture))
              .Append("\n\nThe previous attempt did not report what this step needs. Report it.\n");
            if (s.Missing.Count > 0)
                sb.Append("Missing: ").Append(string.Join(", ", s.Missing)).Append('\n');
        }
        return sb.ToString();
    }
}
