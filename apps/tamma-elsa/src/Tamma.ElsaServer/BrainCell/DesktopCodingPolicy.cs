using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tamma.Activities.BrainCell;
using Tamma.Core.Documents.Types;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>One checklist item a stage reported, kept without its evidence text.</summary>
public sealed record DesktopCodingCheck(string StageId, string Id, string Status);

/// <summary>
/// The state a <c>desktop-coding</c> run carries in one persisted variable. Immutable.
/// Holds stage names, counters, the red-test hash, check statuses and document hashes.
/// </summary>
public sealed record DesktopCodingState
{
    /// <summary>Schema version of persisted coding state; absent (0) on engine-25 and older records.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int StateVersion { get; init; }

    public required string Stage { get; init; }
    public required bool IsChild { get; init; }
    public required string IssueJson { get; init; }
    public string ProtocolVersion { get; init; } = BrainCellWire.ProtocolVersion;

    /// <summary>The person can ask for a change at a commit's approval, and a child run asks for its own (<see cref="BrainCell.ApprovalChanges"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ApprovalChanges { get; init; }

    /// <summary>The change the person asked for at an approval, until the stage that makes it is done.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public ApprovalRework? Rework { get; init; }

    /// <summary>The person approved the current step's commit; good for one receipt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CommitApproved { get; init; }

    /// <summary>One-receipt note from a commit decision (denied commit approved/retried, or rework requested); cleared on every receipt.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? CommitNote { get; init; }

    /// <summary>The task is a bug: green uses <c>developer/implement-fix</c>.</summary>
    public bool IsBug { get; init; }

    public int Steps { get; init; }
    public IReadOnlyDictionary<string, int> Attempts { get; init; } = new Dictionary<string, int>();
    public int MaxGreenAttempts { get; init; } = DesktopCodingPolicy.DefaultMaxGreenAttempts;

    public string? LastNotes { get; init; }

    /// <summary>Who wrote <see cref="LastNotes"/>, when they are an answer; null when they come from a step or from Tamma.</summary>
    public string? LastNotesBy { get; init; }

    /// <summary>The answers and directions given at this run's questions, each with its author.</summary>
    public IReadOnlyList<SaidAtWait> Said { get; init; } = Array.Empty<SaidAtWait>();
    public bool IsRevision { get; init; }

    /// <summary>The last result that was not accepted, as closed codes (stage, where it goes, why),
    /// never the reply's text: a reworded reply is still the same result.</summary>
    public string? LastResultCode { get; init; }

    /// <summary>The result the person answered "continue" to. If that result comes back before
    /// its stage succeeds or another result comes in between, Tamma asks again at once instead of
    /// spending a new round of attempts on it (port of tamma-desktop #538).</summary>
    public string? AnsweredResultCode { get; init; }

    /// <summary>Stages where an answer that was not the person's went past "blocked", since the last step that succeeded. There the next one is the person's.</summary>
    public IReadOnlyList<string> AutoRetriedStages { get; init; } = Array.Empty<string>();

    /// <summary>The hash of the red tests as accepted at <c>red</c> (or after a reviewer accepted a change).</summary>
    public string? RedTestsSha256 { get; init; }
    public int TestsWritten { get; init; }
    public int RedTestsFailed { get; init; }
    public int RedRewrites { get; init; }

    /// <summary>A green receipt changed the red tests and stated why; the reviewer decides at <c>red_review</c>.</summary>
    public string? ProposedRedTestsSha256 { get; init; }
    public string? ProposedRedChangeReason { get; init; }

    /// <summary>
    /// Why the green result behind an open question about an unexplained change does not count, whatever is decided about
    /// the change; null when it does. Approving the change accepts the change, not the result.
    /// </summary>
    public string? RedEditMissing { get; init; }

    /// <summary>
    /// The person had the red tests restored: from then on a change to them is theirs to decide, not a reviewer's, until they approve
    /// one. A round that was only a proposed one does not set it. Always written: a saved run without it counts as restored.
    /// </summary>
    public bool RedTestsKeptByPerson { get; init; } = true;

    /// <summary>The person wanted a change before the commit: the next approval of one is theirs, whether the work changed or not.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool CommitSentBack { get; init; }

    /// <summary>The run ended at a question that is the person's alone; as part of an issue its parent asks it for them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool EndNeedsPerson { get; init; }
    public bool IsRevisionRun { get; init; }
    public bool RedTestsChanged { get; init; }

    /// <summary>Whether the tests passed in the last green or verify result; null when it reported no run.</summary>
    public bool? LastTestsPassed { get; init; }

    /// <summary>What the last measured failure (<see cref="DesktopCodingPolicy.IsMeasuredFailure"/>) reported; debugging gets this and no refusal.</summary>
    public string? FailureNotes { get; init; }

    /// <summary>The client declared <see cref="BrainCellCapabilities.RedTestsEdited"/>: it can answer <c>red_tests_edited</c> about a change without a reason.</summary>
    public bool RedTestsEditedSupported { get; init; }

    public bool RefactorDone { get; init; }

    public int DebugRounds { get; init; }

    /// <summary>
    /// The run ran out of attempts and went back to design. Cleared when the person answers.
    /// While set, running out again asks the person instead of designing again.
    /// </summary>
    public bool Redesigned { get; init; }

    /// <summary>The <c>desktop-debug</c> child workflow is registered in this cell (root runs only use it).</summary>
    public bool DebugAvailable { get; init; }

    public IReadOnlyList<DesktopCodingCheck> Checks { get; init; } = Array.Empty<DesktopCodingCheck>();
    public IReadOnlyList<DesktopDocumentRef> Documents { get; init; } = Array.Empty<DesktopDocumentRef>();

    /// <summary>The current or last settle of a capped review; ids, counts and closed values only.</summary>
    public ReviewSettle? Settle { get; init; }

    /// <summary>Extra revision rounds granted by settle, per reviewed stage (at most <see cref="DesktopReviewSettle.ExtraRounds"/>).</summary>
    public IReadOnlyDictionary<string, int> SettleExtraRounds { get; init; } = new Dictionary<string, int>();

    /// <summary>The self-review→fix loop: rounds, strikes, the ids sent back and seen, and the last
    /// counts (ids, counts and hashes only). Progress keeps it going; see <see cref="DesktopReviewProgress"/>.</summary>
    public ReviewLoop? SelfReviewLoop { get; init; }

    /// <summary>The runaway guard: self-review rounds before the loop stops even while it progresses.
    /// Config (<c>MaxReviewRounds</c>); a last resort, not the normal stop.</summary>
    public int MaxReviewRounds { get; init; } = DesktopReviewProgress.DefaultMaxRounds;

    /// <summary>v1 step budget, from the flow definition (default <see cref="DesktopCodingPolicy.MaxSteps"/>).</summary>
    public int StepBudget { get; init; } = DesktopCodingPolicy.MaxSteps;

    /// <summary>Debug rounds after the green budget is spent, from the flow definition (default <see cref="DesktopCodingPolicy.MaxDebugRounds"/>).</summary>
    public int DebugRoundLimit { get; init; } = DesktopCodingPolicy.MaxDebugRounds;

    /// <summary>The next green is the different approach after a round without progress: it is told
    /// why the last fix was rejected and runs on the frontier tier.</summary>
    public bool AlternativeAttempt { get; init; }

    /// <summary>The latest passing-test count a receipt reported (<c>coding.tests_total</c>).</summary>
    public int? TestsTotal { get; init; }

    /// <summary>The latest change hash a receipt reported (<c>coding.change_sha256</c>).</summary>
    public string? ChangeSha256 { get; init; }

    /// <summary>A stuck self-review loop was accepted as done: <c>known_issue</c> or <c>tech_debt</c>, with
    /// when the fix happens (<c>backlog</c> | <c>fix_next</c>) and who chose it (<c>orchestrator</c> | <c>person</c>).</summary>
    public string? DeferredAs { get; init; }
    public string? FixWhen { get; init; }
    public string? DeferredBy { get; init; }

    /// <summary>The client declared the <c>file_issue</c> capability (v2 only): a deferral is filed as a tracker issue.</summary>
    public bool FileIssueSupported { get; init; }

    /// <summary>Tells this run's issue apart from another's (<see cref="DesktopFileIssue.RunMarkOf(Elsa.Workflows.ActivityExecutionContext)"/>). Set from the running flow each time, never saved.</summary>
    [JsonIgnore]
    public string? RunMark { get; init; }

    /// <summary>The deferral's tracker issue: planned, filed or not filed (<see cref="DesktopFileIssue"/>).</summary>
    public DesktopFiling? Filing { get; init; }

    /// <summary>The completion message while the <c>file_issue</c> step is out.</summary>
    public string? DeferMessage { get; init; }

    /// <summary>Deferrals carried up from finished child runs (the cell's record, read at fan-in).</summary>
    public IReadOnlyList<DeferralResult> ChildDeferrals { get; init; } = Array.Empty<DeferralResult>();

    /// <summary>The direction the self-review loop carries on with (the Orchestrator's or the person's),
    /// shown to the coder and to the reviewer.</summary>
    public string? LoopDirection { get; init; }

    /// <summary>Who gave <see cref="LoopDirection"/>.</summary>
    public string? LoopDirectionBy { get; init; }

    /// <summary>Self-review findings that did not block. They go to the parent and the PR as notes.</summary>
    public IReadOnlyList<SettleIssue> ReviewNotes { get; init; } = Array.Empty<SettleIssue>();

    /// <summary>The last self-review attempt settled on findings that kept coming back with the tests green.</summary>
    public bool ReviewSettled { get; init; }

    public PendingHumanWait? PendingWait { get; init; }
    public int WaitSeq { get; init; }
    public int WaitTimeoutSeconds { get; init; } = WaitForHumanResponseActivity.NoTimeout;

    public string? LastStage { get; init; }
    public string? ReasonCode { get; init; }
    public string? Message { get; init; }

    /// <summary>Where the flow sends each outcome of a disputed refusal; null when the flow has no <c>refusalRoutes</c>.</summary>
    public IReadOnlyDictionary<string, string>? RefusalRoutes { get; init; }

    /// <summary>The client declared <see cref="BrainCellCapabilities.RefusalDispute"/> and has not taken it back.</summary>
    public bool RefusalDisputeSupported { get; init; }

    /// <summary>The client declared <see cref="BrainCellCapabilities.RefusalFlows"/>, has not taken it back, and the run may start another level.</summary>
    public bool RefusalFlowsSupported { get; init; }

    /// <summary>The flow version needs engine 23, which brought <see cref="DesktopRefusals.InstallRequested"/> and <see cref="VouchedTools"/>.</summary>
    public bool MissingToolRulesSupported { get; init; }

    /// <summary>The tools a flow of this run said can be used, or replaced, without a person having answered in it.</summary>
    public IReadOnlyList<VouchedTool> VouchedTools { get; init; } = Array.Empty<VouchedTool>();

    /// <summary>The id of the client's run, for the flows a refusal starts.</summary>
    public string? RunId { get; init; }

    /// <summary>A hash of this instance's id, which its refusal ids are made from.</summary>
    public string? InstanceKey { get; init; }

    /// <summary>The refusal the current step answers, and the dispute about it.</summary>
    public CodingRefusal? Refusal { get; init; }

    /// <summary>What was disputed, or decided by the person, in this run.</summary>
    public IReadOnlyList<DisputedSubject> Disputed { get; init; } = Array.Empty<DisputedSubject>();

    /// <summary>The client's latest test run after the red tests, when it numbered it.</summary>
    public CodingMeasurement? LastMeasured { get; init; }

    /// <summary>The highest number of a test run or check the client reported. An older check is not used.</summary>
    public uint NewestSeq { get; init; }

    /// <summary>Set when debugging starts from a disputed refusal: what was measured, in place of the count of failures.</summary>
    public string? DebugFact { get; init; }

    /// <summary>
    /// A failed verification goes to who can fix it, a stage that passed starts its count over, and a denied commit is a
    /// question. A run that started before this rule has it off and goes on as it began. Also off on v1, which cannot be asked.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool ProgressRules { get; init; }

    /// <summary>An automatic retry keeps the counts for any client; only the person's retry resets them (#910). Off on runs started before this change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeepCountsOnAutoRetry { get; init; }

    /// <summary>The result the Orchestrator already answered once (#910): if the exact same result returns again, only the person answers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SameResultAutoAnswered { get; init; }

    /// <summary>Verify runs once more on the same code, because the machine or the network failed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool VerifyRerun { get; init; }

    /// <summary>Automatic answers to <c>needs_debug</c> that brought nothing new, in a row.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int EmptyDebugAnswers { get; init; }

    /// <summary>The last root cause that was not the person's: the same one again brings nothing new.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AutomaticRootCause { get; init; }

    /// <summary>What just happened to a refusal, for the activity to record. Not kept.</summary>
    [JsonIgnore] public IReadOnlyList<RefusalEvent> RefusalEvents { get; init; } = Array.Empty<RefusalEvent>();

    [JsonIgnore] public bool DisputesOn => IsAtLeastV2 && RefusalDisputeSupported && RefusalRoutes is not null;

    [JsonIgnore] public bool IsTerminal => DesktopCodingPolicy.IsTerminalStage(Stage);
    [JsonIgnore] public bool IsAtLeastV2 => BrainCellProtocolVersion.IsAtLeastV2(ProtocolVersion);
    [JsonIgnore] public bool IsV3 => BrainCellProtocolVersion.IsAtLeastV3(ProtocolVersion);
}

/// <summary>
/// The rules of <c>desktop-coding</c>: one task in, one tested change out, done the way a
/// senior engineer does it. Every stage runs on the computer with a role and action from the
/// prompt store; the cell holds the graph, the counters and the checks. Flows define the steps,
/// agents choose the tools: no stage names a test runner, logger or tracer — the agent uses the
/// project's own, and the stage says what must be true.
///
/// <code>
/// design      (developer/plan-implementation) conventions, error handling, logging, observability, data
/// red         (tester/write-tests)            acceptance + edge + invalid + failure-path tests; they must FAIL,
///                                             for the right reason, counted from the real run
/// green       (developer/implement-feature | implement-fix) make red pass without editing the red tests
///   red tests changed + reason → red_review (senior_developer/code-review) accept → go on | reject → green
/// refactor    (developer/refactor)            keep everything green, red tests untouched
/// verify      (project build/test/lint, then tester/verify-change) run the change: output, logs, traces, data
/// self_review (developer/self-review)         the checklist: error handling, logging, traces, data, tests, docs, config
/// → @complete with the tests, the checks and the documents
///
/// green or verify measures a failure (<see cref="IsMeasuredFailure"/>) MaxGreenAttempts (default 3) times
///   → root + desktop-debug registered: debug (child desktop-debug) → green with the root cause
///     (a debug child that did not complete spends a debug round and is run again)
///   → root v2 otherwise:  await_human escalation reason needs_debug; retry carries the root cause → green
///   → child / v1:         @escalate needs_debug
/// A v2 root run does not end unfinished on its own. Out of attempts (MaxDebugRounds (2) debug
///   rounds, or any other stage's 3) → back to design with the failure history, keeping the accepted
///   red tests; out of attempts again → ask the person, and carry on from the answer with the
///   counters starting over. blocked, or a commit that needs approval → ask the person.
///   No step cap; a question waits until answered. Ends: @complete, the person stopping it
///   (abort, cancel), a commit the person's rules deny.
/// A child or a v1 run is not asked about a step that is not done: it keeps the old ends (retries_exhausted,
///   needs_debug, blocked, action_needs_approval; v1 also step_budget_exhausted), and the parent issue cycle
///   carries on. A child does ask what only it knows: how its review of a test change is settled, and to approve
///   the Orchestrator's choice for a stuck self-review.
/// A settle step that keeps failing throws nothing away: no votes → the Orchestrator decides; no usable decision
///   from the Orchestrator → the person does (a stuck self-review in a child: its parent asks).
/// self_review blocks only on a finding (review_issues: id, severity, category) that is security,
///   or major and tied to an acceptance criterion, the plan or a regression; other findings are kept
///   as notes and the run completes. A blocking round goes back to green with no round limit while
///   each round makes progress (<see cref="DesktopReviewProgress"/>: the findings it was given are gone,
///   tests green and not shrinking, a real change). No progress once → green is told why and to take a
///   different approach, on the frontier tier. No progress again → stuck: settle_orchestrator rates each
///   open finding (impact, probability, severity) and decides by the risk (<see cref="DesktopFindingRisk"/>):
///   revise with settle.direction → green with it | tech_debt or known_issue, backlog or fix_next →
///   @complete with the deferral on the result | person. A critical finding is never accepted by the
///   Orchestrator (the risk guard). The decision is an action_approval at review.settle.*, so the
///   run's dial decides whether the Orchestrator has the authority; the person can approve it, give
///   their own direction, defer as a known issue or tech debt, or cancel. A person decision asks the
///   person (root) or escalates stuck (child).
///   More than MaxReviewRounds (10, config) rounds → the same route with round_cap_reached: a runaway
///   guard, not the normal stop. A receipt with no review_approved or a failed step: back to green
///   on the self_review budget (3) as before.
/// red_review rejects the red-test change on the last green attempt (v2) → settle (<see cref="SettleBy"/>,
///   <see cref="DesktopReviewSettle"/>): accept → keep the change and go on | revise → one more green
///   attempt | person → WAIT. A green that fails its own tests still goes to debugging: that is not a review.
/// red_review rejects a change the client says was refused before, with a reason that names a criterion
///   (coding.red_change_repeat, root v2) → ask the person at once (red_tests_edited): approve exactly that
///   change (its hash) → go on without a second review | put the tests back → green, attempts start over | stop.
/// green passes with the red tests changed and no reason, and is out of attempts or blocked → root v2: the same
///   question (a client without red_tests_edited gets retries_exhausted or blocked; retry puts the tests back).
///   Child or v1, out of attempts: @escalate red_tests_edited.
/// With <see cref="DesktopCodingState.ProgressRules"/> a failed verification always goes to green, with the output;
///   it runs again without a change only once, when the machine or the network failed. It is counted per problem
///   (review_issues ids, else the failed checks): the same one MaxGreenAttempts times, or MaxReviewRounds failed
///   verifications in a row, is no progress → the same hand-off as above. A stage that passed starts its count over; a
///   named problem keeps its own. A denied commit asks the person (v2 root): commit after all | change something | stop.
/// Every other result of green, verify or red_review that is not accepted is a refusal: it has its own count of
///   MaxGreenAttempts and never leads to debug. Out of it → ask the person, or @escalate, retries_exhausted.
/// With refusalRoutes on the flow and refusal_dispute from the client, a refusal can be disputed once, at no attempt: the client
///   measures again (verify_refusal when that is missing or old; without an answer the refusal stands, a normal retry), code says which outcomes that allows, and the flow says where
///   each goes: refusal_wrong → the result counts | the Orchestrator or the person decides (refusal_disputed): refusal_agreed → the
///   same stage | real_bug → debugging | tests_change → red_review | design_change → design | the rest → the person.
/// Every succeeded receipt needs evidence for each checklist item of its stage, or it is sent back.
/// </code>
/// </summary>
public static partial class DesktopCodingPolicy
{
    public const string WorkflowId = "desktop-coding";

    /// <summary>The reason code of a question asked because the result right after the person's
    /// answer was the same as the one they answered.</summary>
    public const string SameResultAfterAnswer = "same_result_after_answer";

    /// <summary>The one value of <c>coding.red_change_repeat</c>.</summary>
    public const string RedChangeCriterionBacked = "criterion_backed";

    /// <summary>The reason code of the question about a red-test change that was refused again, and its two answers besides <c>abort</c>.</summary>
    public const string RedTestsEdited = "red_tests_edited";
    public const string ChoiceRestoreRedTests = "restore_red_tests";
    public const string ChoiceApproveRedEdit = "approve_red_edit";

    /// <summary>The debug child. Used only when the cell registers it as a child workflow.</summary>
    public const string DebugWorkflowId = "desktop-debug";

    public const string Design = "design";
    public const string Red = "red";
    public const string Green = "green";
    public const string RedReview = "red_review";
    public const string Refactor = "refactor";
    public const string Verify = "verify";
    public const string SelfReview = "self_review";
    public const string Debug = "debug";
    public const string FileIssue = DesktopFileIssue.Stage;
    public const string Settle = DesktopReviewSettle.TeamStage;
    public const string SettleOrchestrator = DesktopReviewSettle.OrchestratorStage;

    /// <summary>The stages whose review can settle: red_review (it spends the green budget) and
    /// self_review (stuck, or at its runaway guard).</summary>
    public static readonly IReadOnlySet<string> CappedReviewStages = new HashSet<string>(StringComparer.Ordinal) { RedReview, SelfReview };

    /// <summary>Who settles each capped review (<c>team</c> | <c>orchestrator</c>). A test fails when a capped stage has none.</summary>
    public static readonly IReadOnlyDictionary<string, string> SettleBy = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        [RedReview] = DesktopReviewSettle.Team,
        [SelfReview] = DesktopReviewSettle.Orchestrator,
    };

    public const string Complete = DesktopCyclePolicy.Complete;
    public const string Escalate = DesktopCyclePolicy.Escalate;
    public const string Halt = DesktopCyclePolicy.Halt;

    /// <summary>Ceiling on receipts for v1 clients only. v2 work has no step cap.</summary>
    public const int MaxSteps = 40;
    public const int DefaultMaxGreenAttempts = 3;
    public const int MaxDebugRounds = 2;

    /// <summary>Safety ceilings the flow definition cannot raise past.</summary>
    public const int MaxStepBudget = 500;
    public const int MaxDebugRoundLimit = 10;

    public const string StatusDone = "done";
    public const string StatusNotApplicable = "n/a";
    public const string StatusFailed = "failed";

    public const string FailAssertion = "assertion";
    public const string FailMissingCode = "missing_code";
    public const string FailTestError = "test_error";
    public const string FailEnvironment = "environment";

    public const int MaxChecks = 16;
    public const int MinEvidenceChars = 8;
    public const int MaxEvidenceChars = 1_000;
    public const int MaxReasonChars = 500;
    public const int MaxCount = 10_000;

    public static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);

    public static bool IsTerminalStage(string stage) => stage is Complete or Escalate or Halt;

    [GeneratedRegex("^[a-z][a-z_]{0,31}$")]
    private static partial Regex CheckIdPattern();

    // ── The checklist (enforced here, spelled out in each step brief) ────

    /// <summary>The checklist items each stage's receipt must cover, with evidence.</summary>
    public static IReadOnlyList<string> RequiredChecks(string stage) => stage switch
    {
        Design => new[] { "conventions", "error_handling", "logging", "observability", "data" },
        Red => new[] { "acceptance", "edge_cases", "invalid_input", "failure_paths", "logs_traces" },
        Green => new[] { "red_tests_pass", "design_followed" },
        Refactor => new[] { "behaviour_kept" },
        Verify => new[] { "build", "tests", "lint", "run", "logs", "traces", "data" },
        SelfReview => new[] { "error_handling", "logging", "traces", "data", "tests", "docs", "config" },
        _ => Array.Empty<string>(),
    };

    /// <summary>What a passing receipt of <paramref name="stage"/> carries (<see cref="StageOutputs"/>); null for an unknown stage.</summary>
    public static IReadOnlyList<StageOutput>? OutputsOf(string stage)
    {
        var redTests = StageOutputs.Of("coding.red_tests_sha256", StageOutputs.Sha256);
        IReadOnlyList<StageOutput>? outputs = stage switch
        {
            Design => new[] { StageOutputs.Documents("plan") },
            Red => new[]
            {
                StageOutputs.ActionDone, StageOutputs.Documents("test_report"), redTests,
                StageOutputs.Of("coding.tests_written", 1),
                StageOutputs.Of("coding.tests_failed", 1),
                StageOutputs.Of("coding.fail_reason", FailAssertion),
            },
            Green or Refactor => new[] { StageOutputs.ActionDone, StageOutputs.TestsPassed, redTests },
            RedReview => new[] { StageOutputs.ReviewApproved },
            Verify => new[] { StageOutputs.TestsPassed, StageOutputs.LintPassed },
            SelfReview => new[]
            {
                StageOutputs.ReviewApproved, StageOutputs.TestsPassed, StageOutputs.Documents("summary", "test_report"),
                StageOutputs.Of("coding.tests_total", 1),
                StageOutputs.Of("coding.change_sha256", StageOutputs.Sha256),
            },
            _ => StageOutputs.Shared(stage),
        };
        var checks = RequiredChecks(stage);
        return outputs is null || checks.Count == 0 ? outputs : outputs.Append(StageOutputs.Of("coding.checks",
            new JsonArray(checks.Select(id => (JsonNode)new JsonObject
            {
                ["id"] = id, ["status"] = StatusDone, ["evidence"] = "stub evidence",
            }).ToArray()))).ToList();
    }

    /// <summary>Items that must be <c>done</c>; every other item may be <c>n/a</c> with the reason as evidence.</summary>
    public static bool MustBeDone(string stage, string id) => (stage, id) switch
    {
        (Red, "acceptance") => true,
        (Green, "red_tests_pass") => true,
        (Refactor, "behaviour_kept") => true,
        (Verify, "tests") => true,
        _ => false,
    };

    private static string CheckText(string stage, string id) => (stage, id) switch
    {
        (Design, "conventions") => "read the code around the change and the project's conventions; name the patterns this change follows",
        (Design, "error_handling") => "error handling: which failures are expected, what is retried, what fails closed, what the user sees; no swallowed errors",
        (Design, "logging") => "logging: what is logged at which level, with structured fields, no secrets or personal data, through the project's existing logger",
        (Design, "observability") => "observability: the traces, spans or metrics the new path adds (or why none)",
        (Design, "data") => "data: inputs, edge cases, invalid data, migrations or data-shape changes, backward compatibility",
        (Red, "acceptance") => "a test for each acceptance criterion of the task",
        (Red, "edge_cases") => "tests for the edge cases named in the design notes",
        (Red, "invalid_input") => "tests for invalid input",
        (Red, "failure_paths") => "tests that the error handling works: each expected failure gives the designed result",
        (Red, "logs_traces") => "tests for the logs and traces emitted, where the project tests them (or why not)",
        (Green, "red_tests_pass") => "the red tests pass, with the run that shows it",
        (Green, "design_followed") => "the change follows the design notes: error handling, logging, observability, data",
        (Refactor, "behaviour_kept") => "behaviour unchanged: the full test run is green after the refactor",
        (Verify, "build") => "the project's build passes",
        (Verify, "tests") => "the full test suite passes",
        (Verify, "lint") => "the project's linter passes",
        (Verify, "run") => "the change was run and its real output checked, not only the tests",
        (Verify, "logs") => "the logs it produces were read: no noise, no secrets, errors logged once with context",
        (Verify, "traces") => "the traces or metrics it adds show up",
        (Verify, "data") => "the data it writes was read back; a migration was applied and reverted where there is one",
        (SelfReview, "error_handling") => "error handling matches the design notes; no swallowed errors",
        (SelfReview, "logging") => "logging matches the design notes; no secrets or personal data",
        (SelfReview, "traces") => "traces and metrics match the design notes",
        (SelfReview, "data") => "data handling, migrations and compatibility match the design notes",
        (SelfReview, "tests") => "tests cover the acceptance criteria, edge cases, invalid input and failure paths",
        (SelfReview, "docs") => "docs and comments are updated where behaviour or usage changed",
        (SelfReview, "config") => "config and environment changes are documented and have safe defaults",
        _ => id,
    };

    // ── Task kind ───────────────────────────────────────────────────────

    /// <summary>
    /// True when the task is code (the issue cycle delegates it to <c>desktop-coding</c>).
    /// Read from the triage kind label (<c>tamma:&lt;kind&gt;</c>, the same kinds as the SaaS
    /// cycle's <c>FlowSwitchByKind</c>): docs, chore, design, investigation, question and test are
    /// not code. A task without a kind label is code.
    /// </summary>
    public static bool IsCodeTask(IEnumerable<string> labels)
        => KindOf(labels) is not (TriageKind.Docs or TriageKind.Chore or TriageKind.Design
            or TriageKind.Investigation or TriageKind.Question or TriageKind.Test);

    /// <summary>A bug task (<c>*-bug</c> kind, or a plain <c>bug</c> label): green fixes instead of building.</summary>
    public static bool IsBugTask(IEnumerable<string> labels)
        => KindOf(labels) is TriageKind.UiBug or TriageKind.BackendBug or TriageKind.SecurityBug
           || labels.Any(l => string.Equals(l.Trim(), "bug", StringComparison.OrdinalIgnoreCase));

    /// <summary>The label the issue cycle puts on a revision child: the work answers review findings.</summary>
    public const string RevisionLabel = "tamma:revision";

    /// <summary>The task kind: a <c>tamma:&lt;kind&gt;</c> label wins over a bare kind label.</summary>
    private static TriageKind? KindOf(IEnumerable<string> labels)
    {
        var list = labels.ToList();
        foreach (var label in list.Where(l => l.Trim().StartsWith("tamma:", StringComparison.OrdinalIgnoreCase))
                     .Concat(list.Where(l => !l.Trim().StartsWith("tamma:", StringComparison.OrdinalIgnoreCase))))
            if (TriageVocabulary.TryParseKind(label, out var kind)) return kind;
        return null;
    }

    // ── Start ───────────────────────────────────────────────────────────

    public static DesktopCodingState Initial(
        string issueJson,
        bool isChild,
        string? protocolVersion = null,
        bool debugAvailable = false,
        int maxGreenAttempts = DefaultMaxGreenAttempts,
        int waitTimeoutSeconds = WaitForHumanResponseActivity.NoTimeout,
        int maxReviewRounds = DesktopReviewProgress.DefaultMaxRounds,
        bool fileIssueSupported = false,
        int stepBudget = MaxSteps,
        int debugRoundLimit = MaxDebugRounds,
        bool redTestsEditedSupported = false,
        string? refusalRoutes = null,
        bool refusalDisputeSupported = false,
        string? instanceId = null,
        bool refusalFlowsSupported = false,
        string? runId = null,
        bool missingToolRulesSupported = false,
        bool approvalChanges = false,
        bool keepCountsOnAutoRetry = true)
    {
        var issue = DesktopCyclePolicy.ParseIssue(issueJson);
        return new DesktopCodingState
        {
            StateVersion = CurrentStateVersion,
            Stage = Design,
            IsChild = isChild,
            IssueJson = BrainCellWire.Serialize(issue),
            ProtocolVersion = BrainCellProtocolVersion.Normalize(protocolVersion),
            ProgressRules = BrainCellProtocolVersion.IsAtLeastV2(BrainCellProtocolVersion.Normalize(protocolVersion)),
            KeepCountsOnAutoRetry = keepCountsOnAutoRetry,
            ApprovalChanges = approvalChanges && BrainCellProtocolVersion.IsAtLeastV2(BrainCellProtocolVersion.Normalize(protocolVersion)),
            IsBug = IsBugTask(issue.Labels),
            CommitSentBack = isChild && issue.CommitSentBack,
            RedTestsKeptByPerson = false,
            IsRevisionRun = issue.Labels.Any(l => string.Equals(l.Trim(), RevisionLabel, StringComparison.OrdinalIgnoreCase)),
            DebugAvailable = debugAvailable,
            FileIssueSupported = fileIssueSupported,
            RedTestsEditedSupported = redTestsEditedSupported,
            RefusalRoutes = refusalDisputeSupported ? DesktopRefusals.ReadRoutes(refusalRoutes) : null,
            RefusalDisputeSupported = refusalDisputeSupported,
            RefusalFlowsSupported = refusalDisputeSupported && refusalFlowsSupported,
            MissingToolRulesSupported = refusalFlowsSupported && missingToolRulesSupported,
            RunId = refusalFlowsSupported ? runId : null,
            InstanceKey = refusalDisputeSupported ? DesktopRefusals.HashOf(instanceId ?? string.Empty)[..16] : null,
            MaxGreenAttempts = Math.Clamp(maxGreenAttempts <= 0 ? DefaultMaxGreenAttempts : maxGreenAttempts, 1, 10),
            MaxReviewRounds = DesktopReviewProgress.ClampMaxRounds(maxReviewRounds),
            StepBudget = Math.Clamp(stepBudget, 1, MaxStepBudget),
            DebugRoundLimit = Math.Clamp(debugRoundLimit, 0, MaxDebugRoundLimit),
            WaitTimeoutSeconds = waitTimeoutSeconds > 0
                ? Math.Clamp(waitTimeoutSeconds, 1, WaitForHumanResponseActivity.MaxTimeoutSeconds)
                : WaitForHumanResponseActivity.NoTimeout,
        };
    }

    // ── Receipts ────────────────────────────────────────────────────────

    /// <summary>
    /// The receipt fields this flow reads. Null when the receipt breaks the limits: the bridge
    /// refuses it (400). At <c>red</c> the top-level <c>tests_passed</c> is dropped: red tests are
    /// meant to fail, and the red facts are in <c>coding</c>.
    /// </summary>
    public static string? ReceiptJsonFor(string stageId, StepReceipt receipt)
    {
        var c = receipt.Coding;
        if (c is not null)
        {
            if ((c.Checks?.Count ?? 0) > MaxChecks) return null;
            foreach (var check in c.Checks ?? new())
            {
                if (check is null || !CheckIdPattern().IsMatch(check.Id ?? string.Empty)) return null;
                if (check.Status is not (StatusDone or StatusNotApplicable or StatusFailed)) return null;
                if ((check.Evidence?.Length ?? 0) > MaxEvidenceChars) return null;
            }
            if (c.TestsWritten is < 0 or > MaxCount || c.TestsFailed is < 0 or > MaxCount) return null;
            if (c.FailReason is { } r && r is not (FailAssertion or FailMissingCode or FailTestError or FailEnvironment)) return null;
            if (c.RedTestsSha256 is { } h && !IsSha256(h)) return null;
            if ((c.RedChangeReason?.Length ?? 0) > MaxReasonChars) return null;
            if (c.RedChangeRepeat is not (null or RedChangeCriterionBacked)) return null;
            if (c.TestsTotal is < 0 or > MaxCount) return null;
            if (c.ChangeSha256 is { } ch && !IsSha256(ch)) return null;
        }
        // With a dispute any text could carry the claim, which stays on the computer.
        var disputed = receipt.Dispute is not null;
        string EvidenceOf(CodingCheck x) => (x.Evidence ?? string.Empty).Trim() is var text && !disputed ? text : text.Length < MinEvidenceChars ? string.Empty : EvidenceRecorded;
        var documents = receipt.Documents ?? new();
        if (documents.Any(d => d is null || !IsSha256(d.Sha256))) return null;
        if (!DesktopReviewSettle.IsValidWire(receipt) || !DesktopRefusals.IsValidWire(receipt)) return null;
        // Only the check comes back from this step, and nothing the agent said.
        if (stageId == VerifyRefusal)
            return BrainCellWire.Serialize(new StepReceipt { Status = receipt.Status, Verification = receipt.Verification });

        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = receipt.Status,
            ReviewIssues = DesktopReviewSettle.FilterIssues(receipt.ReviewIssues),
            Settle = disputed ? null : DesktopReviewSettle.Filter(receipt.Settle),
            ActionOutcome = receipt.ActionOutcome,
            Changed = receipt.Changed,
            Documents = documents
                .Select(d => new DocumentSummary { Kind = d.Kind, Sha256 = d.Sha256.ToLowerInvariant(), ByteLen = d.ByteLen })
                .ToList(),
            TestsPassed = stageId == Red ? null : receipt.TestsPassed,
            LintPassed = receipt.LintPassed,
            ReviewApproved = receipt.ReviewApproved,
            Notes = receipt.Notes is { } n && !disputed ? WireText.Shorten(n, 2_000) : null,
            Assumptions = disputed ? null : receipt.Assumptions,
            Refusal = receipt.Refusal,
            Dispute = receipt.Dispute,
            Verification = receipt.Verification,
            FiledIssue = stageId == FileIssue ? receipt.FiledIssue : null,
            Coding = c is null ? null : new CodingReceipt
            {
                Checks = c.Checks?.Select(x => new CodingCheck { Id = x.Id, Status = x.Status, Evidence = EvidenceOf(x) }).ToList(),
                TestsWritten = c.TestsWritten,
                TestsFailed = c.TestsFailed,
                FailReason = c.FailReason,
                RedTestsSha256 = c.RedTestsSha256?.ToLowerInvariant(),
                RedChangeReason = disputed ? null : c.RedChangeReason?.Trim(),
                RedChangeRepeat = stageId == RedReview ? c.RedChangeRepeat : null,
                TestsTotal = c.TestsTotal,
                ChangeSha256 = c.ChangeSha256?.ToLowerInvariant(),
                MeasuredSeq = c.MeasuredSeq,
            },
        });
    }

    /// <summary>
    /// The checklist items of <paramref name="stage"/> the receipt does not show as done with
    /// evidence: missing, without evidence, <c>failed</c>, or <c>n/a</c> where it must be done.
    /// </summary>
    public static IReadOnlyList<string> EvidenceGaps(string stage, CodingReceipt? coding)
        => EvidenceGaps(stage, coding, failedIsGap: true);

    /// <summary>As above; with <paramref name="failedIsGap"/> false a <c>failed</c> item with
    /// evidence is not a gap (a self-review whose finding list says what failed).</summary>
    public static IReadOnlyList<string> EvidenceGaps(string stage, CodingReceipt? coding, bool failedIsGap)
    {
        var gaps = new List<string>();
        var reported = (coding?.Checks ?? new())
            .GroupBy(x => x.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
        foreach (var id in RequiredChecks(stage))
        {
            if (!reported.TryGetValue(id, out var check)
                || (check.Evidence ?? string.Empty).Trim().Length < MinEvidenceChars
                || (check.Status == StatusFailed && failedIsGap)
                || (check.Status == StatusNotApplicable && MustBeDone(stage, id)))
                gaps.Add(id);
        }
        return gaps;
    }

    // ── Self-review findings ────────────────────────────────────────────

    /// <summary>A finding in one of these categories blocks when its severity is major (open).</summary>
    public static readonly IReadOnlySet<string> SelfReviewTiedCategories = new HashSet<string>(StringComparer.Ordinal)
    {
        "acceptance", "plan", "regression",
    };

    public const string SecurityCategory = "security";

    /// <summary>
    /// A self-review finding blocks when it is a security finding (any severity), or when it is
    /// major (any severity but minor, nit, suggestion, style or info, unknown included) and tied
    /// to an acceptance criterion, the plan or a regression. Anything else is a note.
    /// </summary>
    public static bool IsBlockingSelfReviewFinding(SettleIssue i)
        => DesktopFindingRisk.IsSecurity(i.Category)
           || (DesktopReviewSettle.IsOpen(i.Severity) && SelfReviewTiedCategories.Contains(i.Category));

    /// <summary>The verdict on a red receipt.</summary>
    public enum RedVerdict { Accepted, NoRunEvidence, AlreadyPassing, WrongReason }

    /// <summary>
    /// Red counts only when the tests were run and every new test failed for the right reason.
    /// The failing count comes from the run's output (a test report document is required) and
    /// must equal the count written — a generated-test count is never taken as failures. As in
    /// Desktop's <c>red_verdict</c>: a run that cannot be read, then a reason other than a
    /// failing assertion or missing code, then the counts.
    /// </summary>
    public static RedVerdict JudgeRed(StepReceipt? receipt)
    {
        var c = receipt?.Coding;
        if (c?.TestsWritten is null || c.TestsFailed is null) return RedVerdict.NoRunEvidence;
        if (c.FailReason is not (FailAssertion or FailMissingCode)) return RedVerdict.WrongReason;
        var (written, failed) = (c.TestsWritten.Value, c.TestsFailed.Value);
        if (written <= 0 || failed > written || c.RedTestsSha256 is null || !HasTestReport(receipt))
            return RedVerdict.NoRunEvidence;
        if (failed < written) return RedVerdict.AlreadyPassing;
        return c.FailReason is FailAssertion or FailMissingCode ? RedVerdict.Accepted : RedVerdict.WrongReason;
    }

    /// <summary>
    /// The red receipt a revision run moves on with although a first run is sent back for it: no
    /// new tests, or new tests that all already pass. Only on a real run (a test report, counts
    /// that fit, a hash of the tests to keep) that failed for no wrong reason; null otherwise.
    /// </summary>
    public static CodingReceipt? RevisionMovesOn(StepReceipt? receipt)
    {
        var c = receipt?.Coding;
        if (c?.TestsWritten is not { } written || c.TestsFailed is not { } failed
            || written < 0 || failed < 0 || failed > written || c.RedTestsSha256 is null
            || c.FailReason is not (FailAssertion or FailMissingCode)
            || !HasTestReport(receipt))
            return null;
        return written == 0 || failed < written ? c : null;
    }

    private static bool HasTestReport(StepReceipt? receipt)
        => receipt?.Documents?.Any(d => d.Kind == DocumentKind.TestReport && d.ByteLen > 0) == true;

    // ── What the current stage hands out ────────────────────────────────

    public static bool IsDebugFanOut(DesktopCodingState s) => s.Stage == Debug && s.PendingWait is null && !s.IsTerminal;

    public static string? StepJsonFor(DesktopCodingState s)
        => s.IsTerminal || s.PendingWait is not null || IsDebugFanOut(s) ? null
            : s.Stage == RefusalFlow ? RefusalFlowJson(s) : BrainCellWire.Serialize(StepFor(s));

    /// <summary>The debug child request (<c>debug</c> stage only).</summary>
    public static string? FanOutJsonFor(DesktopCodingState s)
    {
        if (!IsDebugFanOut(s)) return null;
        var issue = DesktopCyclePolicy.ParseIssue(s.IssueJson);
        // The person's words go as theirs, and whole: all of them, the present answer included.
        var persons = s is { LastNotesBy: DesktopLoopSettle.ByPerson, LastNotes.Length: > 0 };
        var said = DesktopAuthors.PersonsTexts(issue.PersonSaid, s.Said, s.LoopDirection, s.LoopDirectionBy);
        if (persons)
        {
            // Kept on one line there; here it is as they wrote it.
            var at = said.LastIndexOf(DesktopAuthors.Kept(s.LastNotes, s.LastNotesBy)!);
            if (at >= 0) said[at] = s.LastNotes!;
            else said.Add(s.LastNotes!);
        }
        var prefix =
            (s.DebugFact is { } fact ? fact + " "
                : $"The implementation of this task failed {s.MaxGreenAttempts.ToString(CultureInfo.InvariantCulture)} times against its red tests. ")
            + "Find the root cause from the failing runs, write it to the run folder, and do not change the red tests.\n\n"
            + (s.FailureNotes is { Length: > 0 } failure ? "Last failure notes:\n" + failure + "\n\n" : string.Empty)
            + ((s.FailureNotes is null || s.LastNotesBy is not null) && !persons && s.LastNotes is { Length: > 0 } notes ? (s.LastNotesBy is { } by ? $"Answer from the {DesktopAuthors.Name(by)}:\n" : "Last failure notes:\n") + notes + "\n\n" : string.Empty);
        var child = new IssueContext
        {
            Title = WireText.CutTitle(DesktopRequest.Titled("Debug", issue), 256),
            Summary = WireText.Shorten(prefix + DesktopRequest.TextOf(issue), 4_000),
            PersonSaid = said.Count > 0 ? said : null,
            Labels = issue.Labels,
            Language = issue.Language,
            Assumptions = issue.Assumptions,
            OriginalRequest = issue.OriginalRequest ?? (string.IsNullOrWhiteSpace(issue.Summary) ? null : issue.Summary),
            CommitSentBack = s.CommitSentBack,
        };
        return JsonSerializer.Serialize(
            new[] { new DesktopChildRequest(DebugWorkflowId, "repairer", BrainCellWire.Serialize(child)) },
            DesktopStepMailbox.Json);
    }

    public static InternalStep StepFor(DesktopCodingState s)
    {
        if (s.Stage == FileIssue && s.Filing is { } filing) return DesktopFileIssue.StepFor(filing);
        if (s.Stage == VerifyRefusal) return VerifyRefusalStep(s);
        if (DesktopReviewSettle.IsSettleStage(s.Stage) && s.Settle is { } settle)
            return DesktopReviewSettle.StepFor("Coding", s.Stage, settle, LabelFor(settle), (byte)MaxRetriesFor(s, s.Stage));
        var read = new[] { "read", "grep", "glob" };
        var readRun = new[] { "read", "grep", "glob", "bash" };
        var write = new[] { "read", "grep", "glob", "edit", "write", "bash" };
        var (role, tier, promptRole, prompt, goal, calls) = s.Stage switch
        {
            Design => (BrainRole.Planner, ModelTier.Frontier, "developer", "plan-implementation",
                "Write the design notes for this task before any code: read the surrounding code and the project's conventions, then decide "
                + "the error handling, the logging, the observability and the data handling. Keep the notes in the run folder (design.md) "
                + "and report them as a plan document with its sha256. Change no files." + DesktopAssumptions.RecordRule,
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, read) }),
            Red => (BrainRole.Tester, ModelTier.Balanced, "tester", "write-tests",
                "Write the failing tests for this task from the design notes: the acceptance tests, the edge cases, invalid input, "
                + "the failure paths (the error handling actually works) and the logs and traces emitted where the project tests them. "
                + "Run them with the project's own test command and read the output. Every new test must fail, and fail because the "
                + "behaviour is missing (an assertion, or code that does not exist yet), not because the test is broken. "
                + "Report coding.tests_written, coding.tests_failed (counted from the run output, never from what you wrote), "
                + "coding.fail_reason (assertion | missing_code | test_error | environment), coding.red_tests_sha256 "
                + "(sha256 over the red test files, sorted by path, path then content) and the run output as a test_report document. "
                + "Do not report tests_passed."
                + (s.IsRevisionRun
                    ? " This is a revision: when the findings change no behaviour (naming, comments, structure), add no tests; report "
                      + "coding.tests_written 0 and give the existing tests that cover the change as the acceptance evidence."
                    : string.Empty),
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Tester, ModelTier.Balanced, write),
                    new ExactCall.GitAction("commit"),
                }),
            Green => (BrainRole.Implementer, GreenTier(s), "developer", s.IsBug ? "implement-fix" : "implement-feature",
                "Make the red tests pass by implementing the task against the design notes. Do not edit the red tests: report "
                + "coding.red_tests_sha256 computed the same way as at red. If a red test is wrong and must change, change it, and "
                + "say why in coding.red_change_reason; a reviewer decides. Report tests_passed from the run." + DesktopAssumptions.RecordRule,
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Implementer, GreenTier(s), write),
                    new ExactCall.GitAction("commit"),
                }),
            RedReview => (BrainRole.Reviewer, ModelTier.Frontier, "senior_developer", "code-review",
                $"The implementation changed the red tests (sha256 {s.RedTestsSha256} → {s.ProposedRedTestsSha256}) and gave this reason: \"{s.ProposedRedChangeReason}\". Review only that change: "
                + "accept it (review_approved: true) when the test was wrong and the change keeps testing the acceptance criteria; "
                + "otherwise reject it (review_approved: false). Change no files." + DesktopAssumptions.CheckRule,
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, read) }),
            Refactor => (BrainRole.Implementer, ModelTier.Balanced, "developer", "refactor",
                "Refactor the new code for clarity without changing behaviour. Keep every test green and leave the red tests "
                + "unchanged (report coding.red_tests_sha256). Report tests_passed from the full run.",
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced, write),
                    new ExactCall.GitAction("commit"),
                }),
            Verify => (BrainRole.Tester, ModelTier.Balanced, "tester", "verify-change",
                "Run the project's own build, full test suite and linter, then run the change itself and check the real output: "
                + "read the logs it produces, confirm its traces or metrics show up, and read back the data it writes (apply and revert "
                + "a migration where there is one). Report tests_passed and lint_passed. Change no files."
                + (s.ProgressRules ? VerifyFailureRule + SeenProblems(s) : string.Empty) + DesktopAssumptions.CheckRule,
                new List<ExactCall>
                {
                    new ExactCall.VerifyGate("verify", new[] { "build", "test", "lint" }),
                    new ExactCall.ProviderTurn(BrainRole.Tester, ModelTier.Balanced, readRun),
                }),
            SelfReview => (BrainRole.Implementer, ModelTier.Frontier, "developer", "self-review",
                "Review the whole change (`git diff base...HEAD`) as its author against the design notes and the checklist. "
                + "Write the diff summary and the test list to the run folder and report them as summary and test_report documents. "
                + SelfReviewRules + RecheckOnly(s) + DirectionForReview(s) + DesktopAuthors.NewerThanDirection(s.Said, s.LoopDirection)
                + DesktopAssumptions.CheckRule + " Report it in category acceptance.",
                new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Frontier, readRun) }),
            _ => throw new InvalidOperationException($"Stage '{s.Stage}' has no step."),
        };

        return new InternalStep
        {
            StageId = s.Stage,
            Role = role,
            RecommendedTier = tier,
            Brief = Brief(s, promptRole, prompt, goal),
            AcceptanceChecks = RequiredChecks(s.Stage).Select(id => $"{id}: {CheckText(s.Stage, id)}").ToList(),
            ExactCalls = calls,
            MaxRetries = (byte)Math.Min(byte.MaxValue, MaxRetriesFor(s, s.Stage)),
            Refusal = RefusalOnStep(s),
            Rework = s.Rework?.OnStep,
        };
    }

    /// <summary>What blocks a self-review, and how to report its findings.</summary>
    public const string SelfReviewRules =
        "Report every finding in review_issues as {\"id\", \"severity\", \"category\"}: id is short and stable (letters, digits, _ or -); "
        + "a new finding gets an id not used before in this run, and an earlier finding keeps its id when you see it again; severity is blocking | major | minor | nit; category is acceptance "
        + "(an acceptance criterion is not met) | plan (the design notes are not followed) | regression (existing behaviour broke) | "
        + "security | edge_case | test | maintainability | style | documentation | performance | other. "
        + "Only these block: a security finding, or a major or blocking finding in acceptance, plan or regression. Report "
        + "review_approved: false only when one of those is open, with the findings in notes; otherwise report review_approved: true "
        + "and still list the other findings: they are passed on as notes, not fixed now. Do not look for edge cases the task, its "
        + "acceptance criteria and the design notes did not ask for. A failing test always blocks: report tests_passed: false. "
        + "Report everything at once: when you find a problem, look for every other place with the same pattern (the sibling "
        + "function, the other branch, the other direction) and report each instance now, not in a later round. "
        + "Report coding.tests_total (tests passing in the full run) and coding.change_sha256 (sha256 of `git diff base...HEAD`).";

    /// <summary>On a later self-review round: re-check the earlier findings and what the latest fix touched.</summary>
    private static string RecheckOnly(DesktopCodingState s)
        => s.SelfReviewLoop is not { SeenIds.Count: > 0 } loop
            ? string.Empty
            : " This is a re-check. Re-check every earlier finding ("
              + DesktopReviewProgress.NewestIds(loop) + ") and keep their ids, and review everything the latest fix touched for the "
              + "same kind of problem. Add a new finding only if it blocks.";

    /// <summary>The direction the loop carries on with, for the reviewer too.</summary>
    internal static string DirectionForReview(DesktopCodingState s) => DesktopLoopSettle.DirectionForReview(s.LoopDirection, s.LoopDirectionBy);

    /// <summary>A different approach after a round without progress runs on the frontier tier.</summary>
    private static ModelTier GreenTier(DesktopCodingState s) => s.AlternativeAttempt ? ModelTier.Frontier : ModelTier.Balanced;

    public static int MaxRetriesFor(DesktopCodingState s, string stage) => BudgetKey(stage) switch
    {
        Green => s.MaxGreenAttempts,
        Red => 3,
        _ => 3,
    };

    /// <summary>
    /// The count of a result that is not accepted. verify and red_review share green's; self_review has its own. A measured
    /// failure is counted under <see cref="GreenFailures"/> instead. A run from before engine 21 has both under green, so
    /// what it counted never starts a debug run.
    /// </summary>
    public static string BudgetKey(string stage) => stage switch
    {
        Verify or RedReview => Green,
        _ => stage,
    };

    /// <summary>The count of measured failures at green and verify: the only one that leads to debugging.</summary>
    public const string GreenFailures = "green_failures";

    /// <summary>
    /// The client's own run shows that something is broken: failing tests, or at verify also a failed checklist item. Lint is
    /// left out, since there is no bug to find. Anything else that is not accepted is a refusal.
    /// </summary>
    public static bool IsMeasuredFailure(string stage, StepReceipt? receipt)
        => stage is Green or Verify && receipt is not null
           && (receipt.TestsPassed == false
               || (stage == Verify && receipt.Coding?.Checks?.Any(c => c.Status == StatusFailed && c.Id != "lint") == true));

    // ── Where a receipt leads ───────────────────────────────────────────

    /// <summary>A receipt, or the debug child's outcome. What is about a disputed refusal is in <c>DesktopCodingPolicy.Refusals.cs</c>.</summary>
    public static DesktopCodingState Advance(
        DesktopCodingState s, string outcome, string? receiptJson, string? childResultsJson = null, string? lastingErrorReason = null, bool abortedByPerson = false, bool? retryAutoRoundUsed = null)
    {
        if (s.IsTerminal) return s;
        if (abortedByPerson)
            return Stopped(s, "user_aborted");
        s = s with { CommitApproved = false, CommitNote = null };
        if (!IsDebugFanOut(s) && s.Stage != FileIssue
            && outcome == WaitForDesktopStepActivity.OutcomeFailed && !string.IsNullOrWhiteSpace(lastingErrorReason))
        {
            var result = $"{s.Stage}|{AutomaticAnswers.TempRetryErrorKey}";
            var same = s.KeepCountsOnAutoRetry && s.AnsweredResultCode == result;
            var autoUsed = retryAutoRoundUsed ?? (s.SameResultAutoAnswered == result);
            var next = s with
            {
                Steps = s.Steps + 1,
                PendingWait = null,
                LastResultCode = result,
                AnsweredResultCode = same ? result : null,
                SameResultAutoAnswered = autoUsed ? result : null,
            };
            if (!CanAsk(s))
                return Terminal(next, Escalate, lastingErrorReason, AutomaticAnswers.FormatLastingErrorQuestion(s.Stage, lastingErrorReason));
            return AskWait(next, s.Stage, same ? SameResultAfterAnswer : lastingErrorReason,
                AutomaticAnswers.FormatLastingErrorQuestion(s.Stage, lastingErrorReason),
                personOnly: autoUsed, automaticRound: !autoUsed, originalReason: lastingErrorReason);
        }
        if (s.Rework is not { } rework) return AdvanceWithDisputes(s, outcome, receiptJson, childResultsJson);
        var advanced = AdvanceWithDisputes(s with { Rework = rework with { Answered = true } }, outcome, receiptJson, childResultsJson);
        if (!rework.Answered && !advanced.IsTerminal && ApprovalChanges.IsUnchanged(receiptJson)
            && outcome is WaitForDesktopStepActivity.OutcomeSucceeded or WaitForDesktopStepActivity.OutcomeNeedsApproval)
        {
            var back = s with { Steps = advanced.Steps, IssueJson = advanced.IssueJson, Rework = null };
            var asked = rework.Denied ? DeniedCommitWait(back) : ApproveCommitWait(back);
            return asked with { PendingWait = asked.PendingWait! with { Question = ApprovalChanges.UnchangedNote + asked.PendingWait.Question } };
        }
        return advanced.Stage == s.Stage ? advanced : advanced with { Rework = null };
    }

    private static DesktopCodingState AdvanceResult(DesktopCodingState s, string outcome, string? receiptJson, string? childResultsJson = null)
    {
        if (s.IsTerminal) return s;
        var wasDebug = IsDebugFanOut(s);
        var receipt = Read(receiptJson);
        var next = s with
        {
            Steps = s.Steps + 1,
            PendingWait = null,
            AutoRetriedStages = outcome == WaitForDesktopStepActivity.OutcomeSucceeded ? Array.Empty<string>() : s.AutoRetriedStages,
            LastNotes = receipt?.Notes is { Length: > 0 } n ? WireText.Shorten(n, 2_000) : s.LastNotes,
            LastNotesBy = receipt?.Notes is { Length: > 0 } ? null : s.LastNotesBy,
            IssueJson = DesktopAssumptions.Add(s.IssueJson, receiptJson, childResultsJson),
            TestsTotal = receipt?.Coding?.TestsTotal ?? s.TestsTotal,
            ChangeSha256 = receipt?.Coding?.ChangeSha256 ?? s.ChangeSha256,
            LastTestsPassed = s.Stage is Green or Verify ? receipt?.TestsPassed : s.LastTestsPassed,
        };
        var redEdit = UnexplainedRedChange(s, receipt);
        var failed = IsMeasuredFailure(s.Stage, receipt);

        // The file_issue step decides only whether the deferral was filed: the change is done either way.
        if (s.Stage == FileIssue && s.Filing is { } filing)
            return AfterFiling(next, filing, outcome, receipt);

        if (outcome == WaitForDesktopStepActivity.OutcomeExpired)
            return Terminal(next, Halt, s.IsAtLeastV2 ? "wait_expired" : "run_expired", "The step was not finished in time.");
        if (!s.IsAtLeastV2 && next.Steps > s.StepBudget)
            return Terminal(next, Halt, "step_budget_exhausted", $"More than {s.StepBudget} steps without finishing.");

        if (wasDebug)
        {
            next = next with { CommitSentBack = DesktopCyclePolicy.CommitSentBackAfter(s.CommitSentBack, childResultsJson) };
            if (outcome == WaitForDesktopStepActivity.OutcomeSucceeded)
                return RetryGreenWithRootCause(next, DebugNote);
            if (!s.IsAtLeastV2)
                return Terminal(next, Escalate, "debug_failed", "The debug run did not find the root cause.");
            // The person stopped the debugging: asking them the same here would be a second question.
            if (ChildOf(childResultsJson) is { EndedByPerson: true })
                return Stopped(next, "user_aborted");
            // It was stopped from outside: starting it again would go against that.
            if (ChildOf(childResultsJson) is { Outcome: "halted", ReasonCode: "cancelled" })
                return AskWait(next with { LastResultCode = Debug + "|cancelled", AnsweredResultCode = null }, Green, "retries_exhausted",
                    "The debugging was stopped, so the cause of the failing tests is not known. Tell Tamma what to change and continue, or stop?", personOnly: true);
            // The debug child did not complete: that spends a debug round, and debugging runs again.
            // Its result is its own, so a question it leads to never remembers an older green result.
            return DebugHandoff(next with { DebugRounds = s.DebugRounds + 1, LastResultCode = Debug + "|debug_failed" });
        }

        if (outcome == WaitForDesktopStepActivity.OutcomeFailed && DesktopResultWords.Names(receipt?.Notes, DesktopResultWords.CommitLost))
        {
            var lost = next with { LastNotes = null, LastNotesBy = null, LastResultCode = $"{s.Stage}|{DesktopCyclePolicy.CommitLost}", AnsweredResultCode = null };
            return CanAsk(s)
                ? AskWait(lost, s.Stage, "step_failed", DesktopCyclePolicy.CommitLostQuestion, personOnly: true, originalReason: DesktopCyclePolicy.CommitLost)
                : Terminal(lost, Escalate, DesktopCyclePolicy.CommitLost, DesktopCyclePolicy.CommitLostQuestion) with { EndNeedsPerson = true };
        }
        if (s.Stage == Verify && outcome == WaitForDesktopStepActivity.OutcomeFailed && DesktopResultWords.Names(receipt?.Notes, DesktopResultWords.ChangedCheckout))
            return VerifyAgain(s, next);
        // Only disturbed runs in a row are counted.
        if (s.Stage == Verify && s.Attempts.ContainsKey(DesktopCyclePolicy.ChangedCheckout))
        {
            s = s with { Attempts = DesktopCyclePolicy.Without(s.Attempts, DesktopCyclePolicy.ChangedCheckout) };
            next = next with { Attempts = s.Attempts };
        }
        if (outcome == WaitForDesktopStepActivity.OutcomeBlocked)
        {
            if (CanAsk(s) && redEdit is not null)
                return AskAboutRedEdit(next, redEdit, "blocked", NotCounted("The step reported that it is blocked.", receipt));
            if (!CanAsk(s))
                return Terminal(next, Escalate, "blocked", $"The {s.Stage} step reported it is blocked.");
            if (!s.KeepCountsOnAutoRetry)
                return AskPerson(next, s.Stage, "blocked", $"The {s.Stage} step is blocked.{LastResult(next)} What should Tamma do to get past it?");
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
                    $"The {s.Stage} step is still blocked right after your answer.{LastResult(tracked)} What should Tamma do differently?",
                    personOnly: personOnly, automaticRound: autoRound)
                : AskWait(tracked, s.Stage, "blocked",
                    $"The {s.Stage} step is blocked.{LastResult(tracked)} What should Tamma do to get past it?",
                    personOnly: false, automaticRound: true);
        }
        if (outcome == WaitForDesktopStepActivity.OutcomeNeedsApproval && s.ApprovalChanges && CommitsAt(s.Stage))
            return ApproveCommitWait(next);
        if (outcome == WaitForDesktopStepActivity.OutcomeNeedsApproval)
            return CanAsk(s)
                ? AskWait(next, s.Stage, ActionNeedsApproval, $"The {s.Stage} step's commit needs your approval. Approve it on this computer and continue, or stop?", personOnly: s.CommitSentBack)
                : Terminal(next, Escalate, ActionNeedsApproval, $"The {s.Stage} step's commit needs approval.") with { EndNeedsPerson = s.CommitSentBack };
        if (outcome == WaitForDesktopStepActivity.OutcomeDenied)
            return s.ProgressRules && (CanAsk(s) || (s.ApprovalChanges && CommitsAt(s.Stage))) ? DeniedCommitWait(next) : Terminal(next, Escalate, "action_denied", $"The {s.Stage} step's commit was denied.");

        if (s.ProgressRules && s.Stage == Verify && AfterFailedVerify(s, next, receipt, outcome) is { } sent)
            return sent;

        if (outcome != WaitForDesktopStepActivity.OutcomeSucceeded)
            return s.Stage switch
            {
                Green when redEdit is not null => ReviseRedEdit(next, redEdit, NotCounted(
                    outcome == WaitForDesktopStepActivity.OutcomeNeedsRevision ? "The step reported that it needs a revision." : "The step reported that it failed.", receipt)),
                Green or Verify => Revise(next, s.Stage, Green, s.Stage == Verify ? VerifyFailedNote : null, failure: failed ? receipt : null),
                RedReview => RejectRedChange(next, receipt),
                SelfReview => JudgeSelfReview(s, next, receipt, outcome),
                _ => Revise(next, s.Stage, s.Stage, null),
            };

        var gaps = EvidenceGaps(s.Stage, receipt?.Coding);
        if (gaps.Count > 0 && redEdit is not null)
            return ReviseRedEdit(next, redEdit, $"The evidence is missing for: {string.Join(", ", gaps)}.");
        if (gaps.Count > 0)
            return Revise(next, s.Stage, s.Stage,
                $"The receipt is missing evidence for: {string.Join(", ", gaps)}. Report each checklist item with the commands run and a summary of their output.",
                failure: failed ? receipt : null);

        next = next with
        {
            Checks = MergeChecks(s.Checks, s.Stage, receipt?.Coding),
            Documents = MergeDocuments(s.Documents, receipt),
        };

        switch (s.Stage)
        {
            case Design:
                // After a re-design the accepted red tests stay: go straight to making them pass.
                return s.RedTestsSha256 is null ? Go(next, Red) : Go(next, Green) with { IsRevision = true };

            case Red:
                // A revision may add no tests, or tests that already pass (a done check that asks
                // for a test of what the code already shows), but only on a real run that failed
                // for no wrong reason, with a hash of the tests it keeps (port of tamma-desktop #627).
                if (s.IsRevisionRun && RevisionMovesOn(receipt) is { } kept)
                    return Go(next with
                    {
                        RedTestsSha256 = kept.RedTestsSha256,
                        TestsWritten = kept.TestsWritten!.Value,
                        RedTestsFailed = kept.TestsFailed!.Value,
                    }, Green);
                switch (JudgeRed(receipt))
                {
                    case RedVerdict.Accepted:
                        return Go(next with
                        {
                            RedTestsSha256 = receipt!.Coding!.RedTestsSha256,
                            TestsWritten = receipt.Coding.TestsWritten!.Value,
                            RedTestsFailed = receipt.Coding.TestsFailed!.Value,
                        }, Green);
                    case RedVerdict.AlreadyPassing:
                        var c = receipt!.Coding!;
                        var passing = c.TestsWritten!.Value - c.TestsFailed!.Value;
                        return Revise(next with { RedRewrites = s.RedRewrites + 1 }, Red, Red, resultCode: "red_already_passing", note:
                            $"{passing.ToString(CultureInfo.InvariantCulture)} of the {c.TestsWritten.Value.ToString(CultureInfo.InvariantCulture)} new tests already pass, "
                            + "so they do not test the missing behaviour. Rewrite them so each one fails until the task is done.");
                    case RedVerdict.WrongReason:
                        return Revise(next with { RedRewrites = s.RedRewrites + 1 }, Red, Red, resultCode: "red_wrong_reason", note:
                            $"The new tests fail for the wrong reason ({receipt!.Coding!.FailReason ?? "none reported"}). "
                            + "Fix the tests so they fail on the missing behaviour (an assertion, or code that does not exist yet).");
                    default:
                        return Revise(next, Red, Red,
                            "The receipt does not show a real test run. Run the tests and report tests_written, tests_failed from the run output, "
                            + "fail_reason, red_tests_sha256 and the run output as a test_report document.");
                }

            case Green:
            {
                if (receipt?.TestsPassed != true)
                    return Revise(next, Green, Green, "The red tests do not pass yet.", failure: failed ? receipt : null);
                if (s.RedTestsSha256 is null)
                    return AfterGreen(next);
                var sha = receipt.Coding?.RedTestsSha256;
                if (sha is null)
                    return Revise(next, Green, Green, "Report coding.red_tests_sha256 so the cell can check the red tests were not edited.");
                if (string.Equals(sha, s.RedTestsSha256, StringComparison.Ordinal))
                    return AfterGreen(next);
                if (redEdit is not null)
                    return ReviseRedEdit(next, redEdit, missing: null);
                if (s.RedTestsKeptByPerson)
                    return PersonDecidesRedChange(next, sha, missing: null, Truncate(receipt.Coding!.RedChangeReason!.Trim(), MaxReasonChars));
                return Go(next with
                {
                    ProposedRedTestsSha256 = sha,
                    ProposedRedChangeReason = Truncate(receipt.Coding!.RedChangeReason!.Trim(), MaxReasonChars),
                    IsRevision = false,
                }, RedReview);
            }

            case RedReview:
                if (receipt?.ReviewApproved != true)
                    return RejectRedChange(next, receipt);
                // Only a run from an older version comes here with the tests kept by the person.
                if (s is { RedTestsKeptByPerson: true, ProposedRedTestsSha256: { } reviewed })
                    return PersonDecidesRedChange(next, reviewed, s.RedEditMissing, s.ProposedRedChangeReason);
                return AcceptRedChange(next);

            case Settle:
                if (receipt?.Settle?.Votes is null || s.Settle is null)
                    return Revise(next, Settle, Settle, "Report settle.votes, one per seat.");
                return AfterTally(next, DesktopReviewSettle.Tally(s.Settle, receipt.Settle.Votes));

            case SettleOrchestrator:
                if (s.Settle is null) return Terminal(next, Escalate, "unknown_stage", "No settle is open.");
                if (s.Settle.Trigger is not null)
                    return AfterTally(next, DesktopReviewSettle.DecideLoop(s.Settle, receipt?.Settle));
                return AfterTally(next, DesktopReviewSettle.DecideByOrchestrator(s.Settle, receipt?.Settle));

            case Refactor:
                if (receipt?.TestsPassed != true)
                    return Revise(next, Refactor, Refactor, "Tests are not green after the refactor. Keep the behaviour and the tests green.");
                if (s.RedTestsSha256 is not null
                    && !string.Equals(receipt.Coding?.RedTestsSha256, s.RedTestsSha256, StringComparison.Ordinal))
                    return Revise(next, Refactor, Refactor, "The refactor changed the red tests. Restore them; refactor the code only.");
                return Go(next with { RefactorDone = true }, Verify);

            case Verify:
                if (receipt?.TestsPassed != true)
                    return Revise(next, Verify, Green, VerifyFailedNote, failure: failed ? receipt : null);
                // The client reports the hash from before its own lint run, so a formatter's change is not one here. An older one reports none.
                if (s.RedTestsSha256 is not null && receipt.Coding?.RedTestsSha256 is { } verified
                    && !string.Equals(verified, s.RedTestsSha256, StringComparison.Ordinal))
                    return s.ProgressRules ? VerifiedWithOtherTests(s, next) : Revise(next, Verify, Green, TestsChangedNote);
                return Go(s.ProgressRules ? VerifyPassed(next) : next, SelfReview);

            case SelfReview:
                return JudgeSelfReview(s, next, receipt, outcome);

            default:
                return Terminal(next, Escalate, "unknown_stage", $"Unknown coding stage '{s.Stage}'.");
        }
    }

    /// <summary>The answer to a <c>needs_debug</c> wait: retry (with the root cause) or abort, given by <paramref name="by"/>; or its expiry.</summary>
    /// <param name="keepCounters">The answer is not the person's (<see cref="AutomaticAnswers.KeepsCounters"/>): the attempts go on where they were.</param>
    public static DesktopCodingState ApplyHumanResponse(
        DesktopCodingState s, bool timedOut, string? choice, string? answer, string by = DesktopLoopSettle.ByPerson, bool keepCounters = false)
    {
        var next = Answered(s, timedOut, choice, answer, by, keepCounters);
        // The person said that it is a bug: that answer was used, and the client starts debugging on this wait by itself. It is a normal
        // debug run, and the click is no yes to a commit, a push, a pull request or anything outside: each follows its own rule there.
        if (by == DesktopLoopSettle.ByPerson && s.PendingWait?.ReasonCode == RefusalDisputed && next.PendingWait?.ReasonCode == "needs_debug") return next;
        var wait = AutomaticAnswers.StaysWith(s.PendingWait, next.PendingWait, sameStage: next.Stage == s.Stage, by);
        return ReferenceEquals(wait, next.PendingWait) ? next : next with { PendingWait = wait };
    }

    private static DesktopCodingState Answered(
        DesktopCodingState s, bool timedOut, string? choice, string? answer, string by, bool keepCounters)
    {
        if (s.IsTerminal) return s;
        if (AutomaticAnswers.HandOver(s.PendingWait, timedOut, choice, by) is { } handed)
            return s with { PendingWait = UpgradeExhaustedNeedsDebug(handed) };
        if (s.Stage == FileIssue && s.Filing is { } filing && DesktopFileIssue.IsApprovalWait(s.PendingWait))
        {
            var (after, wait, done) = DesktopFileIssue.Answer(filing, timedOut, choice, FileIssue, s.WaitSeq + 1, s.WaitTimeoutSeconds, s.RunMark);
            var answered = s with { PendingWait = wait, WaitSeq = wait is null ? s.WaitSeq : s.WaitSeq + 1, Filing = after };
            return done ? FinishFiling(answered) : answered;
        }
        var cleared = s with { PendingWait = null };
        if (timedOut)
            return Terminal(cleared, Halt, "wait_expired", s.PendingWait?.ReasonCode switch
            {
                "needs_debug" => "Nobody answered the debug hand-off in time.",
                _ when DesktopReviewSettle.IsSettleStage(s.Stage) && s.Settle?.Trigger is { } trigger
                    => $"Nobody decided in time how the self-review loop goes on ({trigger}).",
                _ when DesktopReviewSettle.IsSettleStage(s.Stage) => "Nobody settled the review in time.",
                _ => "Nobody answered in time.",
            });
        if (s.PendingWait is null)
            return Terminal(cleared, Escalate, "unexpected_response", "The run was not waiting for an answer.");
        var c = (choice ?? string.Empty).Trim().ToLowerInvariant();
        if (s.PendingWait.ReasonCode == RefusalDisputed)
            return AfterRefusalAnswer(s, c, answer, by);
        var commitDenied = s.PendingWait is { ReasonCode: DesktopCyclePolicy.CommitDenied, Kind: "action_approval" };
        if (commitDenied && by != DesktopLoopSettle.ByPerson) return DeniedCommitWait(s);
        if (ApprovalChanges.IsChoice(c) && ApprovalChanges.IsOffered(s.PendingWait))
            return by == DesktopLoopSettle.ByPerson ? ChangeFirst(s, s.PendingWait) : s;
        if (s.PendingWait is { Kind: "action_approval", ActionKey: "commit" } && !commitDenied)
            return c == "approve"
                ? cleared with { CommitApproved = true, CommitSentBack = s.CommitSentBack && by != DesktopLoopSettle.ByPerson }
                : DeniedCommitWait(cleared);
        // A client that cannot answer red_tests_edited was asked the general question. Going on puts the red tests back.
        if (c == "retry" && s.PendingWait.ReasonCode != RedTestsEdited && s is { Stage: Green, ProposedRedTestsSha256: not null, ProposedRedChangeReason: null })
            return Answered(s with
                {
                    ProposedRedTestsSha256 = null, RedEditMissing = null,
                    RedTestsKeptByPerson = s.RedTestsKeptByPerson || by == DesktopLoopSettle.ByPerson,
                }, timedOut, choice, answer, by, keepCounters)
                with { LastNotes = RedTestsEditedNote, LastNotesBy = null };
        if (DesktopReviewSettle.IsSettleStage(s.Stage) && s.Settle is { Trigger: not null } loopSettle
            && DesktopLoopSettle.IsLoopWait(loopSettle, s.PendingWait))
            return AfterLoopSettleAnswer(cleared, loopSettle, s.PendingWait, c, answer, by);
        cleared = cleared with { Said = DesktopAuthors.Add(s.Said, $"answer at {s.Stage}", by, answer) };
        if (s.PendingWait.ReasonCode == RedTestsEdited)
            return AfterRedChangeAnswer(cleared, c, by);
        // After a no the next approval is the person's too; their yes gives it back.
        if (commitDenied) cleared = cleared with { CommitSentBack = c != "approve" };
        if (commitDenied && c == "approve")
            return cleared with { IsRevision = false, CommitNote = DesktopCyclePolicy.CommitAfterAll(answer), LastNotes = null, LastNotesBy = null };
        // What the next brief says when the person said nothing.
        var commitDeniedNote = commitDenied && string.IsNullOrWhiteSpace(answer)
            ? DesktopCyclePolicy.CommitDeniedNote + DesktopLoopSettle.PersonsWordsAreLocal
            : null;
        var (oldNotes, oldNotesBy) = commitDenied ? (null, null) : (s.LastNotes, s.LastNotesBy);
        var keep = keepCounters || (s.KeepCountsOnAutoRetry && by != DesktopLoopSettle.ByPerson);
        var remembered = s.PendingWait.ReasonCode is "retries_exhausted" or SameResultAfterAnswer
                         || (s.KeepCountsOnAutoRetry && s.PendingWait.ReasonCode is "blocked"
                             or StepErrorClassifier.TemporaryErrorExhausted or StepErrorClassifier.RetryAfterExceedsWindow)
            ? s.LastResultCode : null;
        var isNeedsDebugWait = s.PendingWait.ReasonCode == "needs_debug" || s.PendingWait.OriginalReasonCode == "needs_debug";
        if (keep && c == "retry" && !isNeedsDebugWait)
            return cleared with
            {
                IsRevision = true,
                AutoRetriedStages = s.AutoRetriedStages.Append(s.Stage).Distinct(StringComparer.Ordinal).ToList(),
                CommitNote = commitDeniedNote,
                LastNotes = string.IsNullOrWhiteSpace(answer) ? oldNotes : DesktopAuthors.Answer(answer, by),
                LastNotesBy = string.IsNullOrWhiteSpace(answer) ? oldNotesBy : by,
                AnsweredResultCode = s.KeepCountsOnAutoRetry ? remembered : null,
                SameResultAutoAnswered = s.KeepCountsOnAutoRetry ? remembered : null,
            };
        if (c == "retry" && !isNeedsDebugWait)
            // The person answered a "not done" question: the counters start over and the run carries on.
            return cleared with
            {
                IsRevision = true,
                Redesigned = false,
                DebugRounds = 0,
                EmptyDebugAnswers = 0,
                AutomaticRootCause = null,
                Attempts = new Dictionary<string, int>(),
                AutoRetriedStages = s.KeepCountsOnAutoRetry ? Array.Empty<string>() : s.AutoRetriedStages,
                // The decision about a stuck loop is still to come, and it needs what the loop tried.
                SelfReviewLoop = DesktopReviewSettle.IsSettleStage(s.Stage) ? s.SelfReviewLoop : null,
                AlternativeAttempt = false,
                CommitNote = commitDeniedNote,
                LastNotes = string.IsNullOrWhiteSpace(answer) ? oldNotes : DesktopAuthors.Answer(answer, by),
                LastNotesBy = string.IsNullOrWhiteSpace(answer) ? oldNotesBy : by,
                // The answered result is kept, so the same result straight after it asks again at once.
                AnsweredResultCode = remembered,
                SameResultAutoAnswered = null,
            };
        // A settle wait never offers retry, so this comes after the "not done" answer above.
        if (DesktopReviewSettle.IsSettleStage(s.Stage) && s.Settle is { } settle)
            return AfterSettleAnswer(cleared, settle, s.PendingWait, choice, by);
        return c switch
        {
            "retry" => AfterRootCause(cleared, string.IsNullOrWhiteSpace(answer) ? null : DesktopAuthors.Answer(answer, by), by),
            _ => Stopped(cleared, s.PendingWait.OriginalReasonCode ?? "needs_debug", by),
        };
    }

    /// <summary>Somebody chose to stop. After a person's stop a part ends the whole issue: the parent would ask the same question again.</summary>
    private static DesktopCodingState Stopped(DesktopCodingState s, string reason, string by = DesktopLoopSettle.ByPerson)
        => s.IsChild && by == DesktopLoopSettle.ByPerson
            ? Terminal(s, Halt, "cancelled", $"The person stopped this part at its {s.Stage} stage.")
            : Terminal(s, Escalate, reason, $"The {DesktopAuthors.Name(by)} stopped this work.");

    /// <summary>What stopping means, on the button.</summary>
    private static string StopLabel(DesktopCodingState s, string label) => s.IsChild ? DesktopLoopSettle.AbortWholeIssueLabel : label;

    // ── Terminal directive ──────────────────────────────────────────────

    public static DesktopStepDirective TerminalDirective(DesktopCodingState s) => EndOf(s) with { CommitSentBack = s.CommitSentBack };

    private static DesktopStepDirective EndOf(DesktopCodingState s) => s.Stage switch
    {
        Complete => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Complete,
            StageId = "complete",
            CodingResultJson = BrainCellWire.Serialize(ResultOf(s)),
            AssumptionsJson = DesktopAssumptions.Json(DesktopCyclePolicy.ParseIssue(s.IssueJson).Assumptions),
        },
        Halt => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Halt, StageId = s.LastStage ?? "done",
            ReasonCode = s.ReasonCode ?? "halted", Message = s.Message ?? "halted",
        },
        _ => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Escalate, StageId = s.LastStage ?? "done",
            ReasonCode = s.ReasonCode ?? "escalated", Message = s.Message ?? "escalated", NeedsPerson = s.EndNeedsPerson,
        },
    };

    public static CodingResult ResultOf(DesktopCodingState s) => new()
    {
        TestsWritten = s.TestsWritten,
        RedTestsFailed = s.RedTestsFailed,
        RedRewrites = s.RedRewrites,
        RedTestsChanged = s.RedTestsChanged,
        DebugRounds = s.DebugRounds,
        Checks = s.Checks.Select(c => new CodingCheckResult { StageId = c.StageId, Id = c.Id, Status = c.Status }).ToList(),
        Documents = s.Documents.Select(d => new DocumentSummary
        {
            Kind = JsonSerializer.Deserialize<DocumentKind>($"\"{d.Kind}\"", BrainCellWire.Options),
            Sha256 = d.Sha256,
            ByteLen = d.ByteLen,
        }).ToList(),
        ReviewNotes = s.ReviewNotes.Count == 0
            ? null
            : s.ReviewNotes.Select(i => new ReviewIssueRef { Id = i.Id, Severity = i.Severity, Category = i.Category }).ToList(),
        ReviewSettled = s.ReviewSettled,
        DeferredAs = s.DeferredAs,
        FixWhen = s.FixWhen,
        DeferredBy = s.DeferredBy,
        Priority = s.DeferredAs is null ? null : s.Settle?.Loop?.Priority,
    };

    /// <summary>Wire <c>ChildOutcome</c>: a fan-in parent sees completed, escalated or halted.</summary>
    public static string ChildOutcomeOf(DesktopCodingState s) => s.Stage switch
    {
        Complete => "completed",
        Halt => "halted",
        _ => "escalated",
    };

    public static string RunOutcomeOf(DesktopCodingState s) => ChildOutcomeOf(s);

    /// <summary>A short label for the stage, for the client's thread view.</summary>
    public static string StageLabel(string stageId, bool waitingForHuman, string? waitReason = null) => stageId switch
    {
        _ when waitingForHuman && waitReason == RedTestsEdited => "A test change was refused: waiting for you",
        _ when waitingForHuman && waitReason == RefusalDisputed => "A refusal is disputed: waiting for a decision",
        VerifyRefusal => "Checking a disputed refusal",
        RefusalFlow => "Settling a disputed refusal",
        FileIssue when waitingForHuman => "Filing the deferred issue: waiting for you",
        FileIssue => "Filing the deferred issue",
        Settle or SettleOrchestrator when waitingForHuman => "Settling the review: waiting for you",
        _ when waitingForHuman && waitReason == "retries_exhausted" => "Out of attempts: waiting for you",
        _ when waitingForHuman && waitReason == DesktopCyclePolicy.CommitDenied => "The commit was denied: waiting for you",
        _ when waitingForHuman => "Waiting for a root cause",
        Settle => "Settling the review: team vote",
        SettleOrchestrator => "Settling the review",
        Design => "Writing the design notes",
        Red => "Writing failing tests",
        Green => "Making the tests pass",
        RedReview => "Reviewing a test change",
        Refactor => "Refactoring",
        Verify => "Running and checking the change",
        SelfReview => "Self-review",
        Debug => "Debugging",
        _ => stageId,
    };

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>Current persisted schema version for <see cref="DesktopCodingState"/>.</summary>
    public const int CurrentStateVersion = 1;

    public static string Serialize(DesktopCodingState s) => JsonSerializer.Serialize(s, StateJson);

    private static readonly string CommitAfterAllBase = DesktopCyclePolicy.CommitAfterAll(null);
    private static readonly string CommitAfterAllWithSaid = CommitAfterAllBase + " They said: ";
    private static readonly string CommitDeniedGeneratedNote = DesktopCyclePolicy.CommitDeniedNote + DesktopLoopSettle.PersonsWordsAreLocal;

    public static DesktopCodingState Deserialize(string json)
        => MigrateSavedState(JsonSerializer.Deserialize<DesktopCodingState>(json, StateJson)
                             ?? throw new InvalidOperationException("Empty desktop coding state."));

    /// <summary>
    /// Engine-25 and older runs have no <c>StateVersion</c> (0) and stored engine-generated
    /// commit-decision instructions in <c>LastNotes</c> (with <c>LastNotesBy == null</c>).
    /// Migrate unversioned records once on load into <c>CommitNote</c> without ever deriving
    /// <c>CommitApproved</c> from text, while leaving versioned records and person-authored notes untouched.
    /// </summary>
    private static DesktopCodingState MigrateSavedState(DesktopCodingState s)
    {
        if (s.StateVersion >= CurrentStateVersion)
            return s;
        var versioned = s with { StateVersion = CurrentStateVersion };
        if (versioned.CommitNote is not null
            || versioned.LastNotesBy is not null
            || string.IsNullOrWhiteSpace(versioned.LastNotes))
            return versioned;
        // Only an active revision with no open wait still needs the one-shot commit instruction;
        // a run that already advanced (!IsRevision) or paused on another wait (PendingWait != null)
        // simply drops the stale generated sentence so it cannot leak into later briefs.
        var needsOneShot = versioned.IsRevision && versioned.PendingWait is null;
        if (versioned.LastNotes == CommitAfterAllBase
            || versioned.LastNotes == CommitDeniedGeneratedNote)
            return versioned with { CommitNote = needsOneShot ? versioned.LastNotes : null, LastNotes = null };
        if (versioned.LastNotes.StartsWith(CommitAfterAllWithSaid, StringComparison.Ordinal))
        {
            var personNote = versioned.LastNotes[CommitAfterAllWithSaid.Length..];
            return versioned with
            {
                CommitNote = needsOneShot ? CommitAfterAllBase : null,
                LastNotes = string.IsNullOrWhiteSpace(personNote) ? null : personNote,
                LastNotesBy = string.IsNullOrWhiteSpace(personNote) ? null : DesktopLoopSettle.ByPerson,
            };
        }
        return versioned;
    }

    public const string DebugNote =
        "Debugging found the root cause of the failing runs (see the debug report in the run folder). Fix that cause; do not edit the red tests.";

    private const string VerifyFailedNote =
        "Verification failed (build, full suite, lint, or the run checks). Fix the cause without editing the red tests.";

    private const string TestsChangedNote =
        "The change was verified with other tests than the accepted ones. Restore them and make them pass by changing the code, or give the reason for the change.";

    private const string RedTestsEditedNote =
        "The red tests were edited without a stated reason. Restore them and make them pass by changing the code.";

    private const string RedChangeRejectedNote =
        "The reviewer did not accept the change to the red tests. Restore them and make them pass by changing the code.";

    private const string RedTestsKeptNote =
        "The person kept the red tests. Restore them as they were and make them pass by changing the code.";

    // ── Settle ──────────────────────────────────────────────────────────

    private const string RedReviewLabel = "review of the red-test change";

    private static DesktopCodingState AcceptRedChange(DesktopCodingState s)
    {
        var accepted = AfterGreen(s with
        {
            RedTestsSha256 = s.ProposedRedTestsSha256 ?? s.RedTestsSha256,
            ProposedRedTestsSha256 = null,
            ProposedRedChangeReason = null,
            RedEditMissing = null,
            RedTestsChanged = s.ProposedRedTestsSha256 is not null || s.RedTestsChanged,
        });
        return s.RedEditMissing is null ? accepted : accepted with
        {
            Stage = Green,
            IsRevision = true,
            // Green has not passed yet.
            Attempts = s.Attempts,
            LastNotes = "The change to the red tests was accepted. Keep them as they are now. Still open: " + s.RedEditMissing,
            LastNotesBy = null,
        };
    }

    /// <summary>
    /// The reviewer rejected the red-test change. On the last green attempt of a v2 run the review
    /// is settled; otherwise green runs again with the red tests restored (or debugging takes over).
    /// </summary>
    private static DesktopCodingState RejectRedChange(DesktopCodingState s, StepReceipt? receipt)
    {
        if (receipt is { Status: not ReceiptStatus.Failed, ReviewApproved: false, Coding.RedChangeRepeat: RedChangeCriterionBacked }
            && CanAsk(s) && s.ProposedRedTestsSha256 is not null)
            return RedChangeWait(s with { RedEditMissing = null });
        var reviewerAsked = receipt is { Status: ReceiptStatus.Succeeded, ReviewApproved: false };
        var used = (s.Attempts.TryGetValue(Green, out var a) ? a : 0) + 1;
        if (!reviewerAsked || !s.IsAtLeastV2 || used < MaxRetriesFor(s, RedReview))
            return Revise(s, RedReview, Green, RedChangeRejectedNote, keepProposal: false);

        var extra = s.SettleExtraRounds.TryGetValue(RedReview, out var u) ? u : 0;
        var settle = DesktopReviewSettle.Begin(
            (s.Settle?.Seq ?? 0) + 1, RedReview, SettleBy[RedReview], DesktopReviewSettle.ReadIssues(receipt!.ReviewIssues),
            reviewers: 1, extra, s.ProposedRedTestsSha256);
        var next = s with { Attempts = new Dictionary<string, int>(s.Attempts) { [Green] = used }, Settle = settle };
        return Go(next, DesktopReviewSettle.NextStage(settle));
    }

    /// <summary>
    /// The hash of the red tests in a green result whose tests pass only with a change to them that nobody explained; null
    /// otherwise. The change is then what to decide, whatever else the step reported.
    /// </summary>
    private static string? UnexplainedRedChange(DesktopCodingState s, StepReceipt? receipt)
        => s is { Stage: Green, RedTestsSha256: { } red } && receipt is { TestsPassed: true, Coding.RedTestsSha256: { } sha }
           && !string.Equals(sha, red, StringComparison.Ordinal) && string.IsNullOrWhiteSpace(receipt.Coding.RedChangeReason)
            ? sha : null;

    /// <summary>What is still open in a green result that did not succeed: its status and its own notes.</summary>
    private static string NotCounted(string status, StepReceipt? receipt)
        => receipt?.Notes is { Length: > 0 } notes ? $"{status} Its notes: \"{WireText.Shorten(notes.Trim(), 1_000)}\"" : status;

    /// <summary>Spends a green attempt on an unexplained change. Out of attempts, it is asked about and not debugged.</summary>
    /// <param name="missing">See <see cref="DesktopCodingState.RedEditMissing"/>.</param>
    private static DesktopCodingState ReviseRedEdit(DesktopCodingState s, string sha, string? missing)
    {
        var used = (s.Attempts.TryGetValue(Green, out var a) ? a : 0) + 1;
        var result = $"{Green}|{Green}|{RedTestsEditedNote}";
        var spent = used >= MaxRetriesFor(s, Green);
        if (!spent && !(CanAsk(s) && s.AnsweredResultCode == result))
            return Revise(s, Green, Green, RedTestsEditedNote);
        var next = s with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [Green] = used },
            LastResultCode = result,
            AnsweredResultCode = null,
        };
        return CanAsk(s)
            ? AskAboutRedEdit(next, sha, "retries_exhausted", missing)
            : Terminal(next, Escalate, RedTestsEdited, RedEditFact) with { EndNeedsPerson = true };
    }

    private const string RedEditFact = "The tests pass, but the tests written first were changed and no reason was given.";
    private const string RedEditAfterRestore = "The tests written first were changed, and that is yours to decide.";

    /// <summary>Asks about the change in <paramref name="sha"/>. A client that cannot answer that question gets the one for <paramref name="olderReason"/>.</summary>
    /// <param name="changeReason">Why the step changed them, when it said so after the person had them restored.</param>
    private static DesktopCodingState AskAboutRedEdit(DesktopCodingState s, string sha, string olderReason, string? missing, string? changeReason = null)
    {
        // A client without the question goes on with the tests put back, so there the reason stays out of the state.
        var open = s with { ProposedRedTestsSha256 = sha, ProposedRedChangeReason = s.RedTestsEditedSupported ? changeReason : null, RedEditMissing = missing };
        return s.RedTestsEditedSupported
            ? RedChangeWait(open)
            // The person had these tests restored: another change to them is theirs, whichever question the client knows.
            : AskWait(open, Green, olderReason,
                (changeReason is null ? RedEditFact : RedEditAfterRestore) + " If you continue, they are put back and the step runs again. What should Tamma do differently?",
                personOnly: s.RedTestsKeptByPerson);
    }

    /// <summary>The person had the tests restored: another change to them, in <paramref name="sha"/>, is theirs. A part that cannot ask ends for them.</summary>
    private static DesktopCodingState PersonDecidesRedChange(DesktopCodingState s, string sha, string? missing, string? changeReason)
        => CanAsk(s) ? AskAboutRedEdit(s, sha, "retries_exhausted", missing, changeReason)
            : Terminal(s, Escalate, RedTestsEdited, RedEditAfterRestore) with { EndNeedsPerson = true };

    /// <summary>
    /// Pause for the person: they decide about exactly <see cref="DesktopCodingState.ProposedRedTestsSha256"/>, a change that
    /// was reviewed, or one that came without a reason.
    /// </summary>
    private static DesktopCodingState RedChangeWait(DesktopCodingState s)
    {
        var seq = s.WaitSeq + 1;
        s = ClosedToDisputes(s);
        return s with
        {
            Stage = Green,
            WaitSeq = seq,
            LastResultCode = $"{RedReview}|{Green}|{RedTestsEdited}",
            AnsweredResultCode = null,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Green}-{seq}",
                Kind = "escalation",
                Purpose = WaitPurposes.Approval,
                ReasonCode = RedTestsEdited,
                Question = (s.ProposedRedChangeReason is null
                               ? RedEditFact
                               : s.RedTestsKeptByPerson ? RedEditAfterRestore
                               : "The same change to the tests was refused again, although its reason names an acceptance criterion.")
                           + " Restore the tests and try again, approve the change, or stop?",
                Options = new[]
                {
                    new DesktopWaitOption(ChoiceRestoreRedTests, "Restore the tests and try again"),
                    new DesktopWaitOption(ChoiceApproveRedEdit, "Approve the change to the tests"),
                    new DesktopWaitOption("abort", StopLabel(s, "Stop the run")),
                },
                TimeoutSeconds = s.WaitTimeoutSeconds,
                OriginalReasonCode = RedTestsEdited,
            },
        };
    }

    /// <summary>
    /// The person's answer to <see cref="RedChangeWait"/>. Anyone else's asks again. An approved change becomes the red
    /// tests with no second review, and every later step is held to its hash. The refusals before it no longer count. When the
    /// result it came with did not count, green runs again for the rest. Restored tests start the attempts over.
    /// </summary>
    private static DesktopCodingState AfterRedChangeAnswer(DesktopCodingState s, string choice, string by)
    {
        if (by != DesktopLoopSettle.ByPerson) return RedChangeWait(s);
        return choice switch
        {
            // The last notes are the refusal: not for the steps that go on with the approved change.
            ChoiceApproveRedEdit => AfterApprovedRedChange(s),
            ChoiceRestoreRedTests => s with
            {
                IsRevision = true,
                Redesigned = false,
                DebugRounds = 0,
                EmptyDebugAnswers = 0,
                AutomaticRootCause = null,
                Attempts = new Dictionary<string, int>(),
                ProposedRedTestsSha256 = null,
                ProposedRedChangeReason = null,
                RedEditMissing = null,
                RedTestsKeptByPerson = true,
                LastNotes = RedTestsKeptNote,
                LastNotesBy = null,
            },
            _ => Stopped(s, RedTestsEdited),
        };
    }

    private static DesktopCodingState AfterApprovedRedChange(DesktopCodingState s)
    {
        var accepted = AcceptRedChange(s with
        {
            RedEditMissing = null,
            RedTestsKeptByPerson = false,
            LastNotes = null,
            LastNotesBy = null,
            // Measured failures keep their count: the approval says nothing about them.
            Attempts = s.Attempts.Where(a => a.Key != Green).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal),
        });
        return s.RedEditMissing is null ? accepted : accepted with
        {
            Stage = Green,
            IsRevision = true,
            LastNotes = "The person approved the change to the red tests. Keep them as they are now. Still open: " + s.RedEditMissing,
        };
    }

    private static DesktopCodingState AfterTally(DesktopCodingState s, ReviewSettle settle)
    {
        var next = Passed(s, s.Stage) with { Settle = settle };
        if (!settle.IsDecided) return Go(next, SettleOrchestrator);
        if (settle.Trigger is not null) return LoopSettleWait(next, settle, prefix: string.Empty);
        var seq = s.WaitSeq + 1;
        return next with { WaitSeq = seq, PendingWait = RedSettleWait(s, settle, seq) };
    }

    private static PendingHumanWait RedSettleWait(DesktopCodingState s, ReviewSettle settle, int seq)
    {
        var wait = DesktopReviewSettle.WaitFor(settle, s.Stage, seq, s.WaitTimeoutSeconds, RedReviewLabel, isPart: s.IsChild);
        return s.RedTestsKeptByPerson ? wait.ForThePerson() : wait;
    }

    private static string LabelFor(ReviewSettle settle) => settle.ReviewStage == SelfReview ? SelfReviewLabel : RedReviewLabel;

    private static DesktopCodingState AfterSettleAnswer(DesktopCodingState s, ReviewSettle settle, PendingHumanWait wait, string? choice, string by)
    {
        var (outcome, updated) = DesktopReviewSettle.Respond(settle, wait, choice);
        var next = s with { Settle = updated };
        switch (outcome)
        {
            case SettleOutcome.AskAgain:
                var seq = s.WaitSeq + 1;
                return next with { WaitSeq = seq, PendingWait = RedSettleWait(s, updated, seq) };
            case SettleOutcome.Accept when by != DesktopLoopSettle.ByPerson && next is { RedTestsKeptByPerson: true, ProposedRedTestsSha256: { } sha }:
                return PersonDecidesRedChange(next, sha, next.RedEditMissing, next.ProposedRedChangeReason);
            case SettleOutcome.Accept:
                return AcceptRedChange(next with { RedTestsKeptByPerson = by != DesktopLoopSettle.ByPerson && next.RedTestsKeptByPerson });
            case SettleOutcome.Revise:
            {
                var review = settle.ReviewStage;
                var used = next.Attempts.TryGetValue(Green, out var a) ? a : 0;
                return next with
                {
                    SettleExtraRounds = new Dictionary<string, int>(s.SettleExtraRounds) { [review] = (s.SettleExtraRounds.TryGetValue(review, out var u) ? u : 0) + 1 },
                    Attempts = new Dictionary<string, int>(next.Attempts) { [Green] = Math.Max(0, used - 1) },
                    ProposedRedTestsSha256 = null,
                    ProposedRedChangeReason = null,
                    RedTestsKeptByPerson = s.RedTestsKeptByPerson || DesktopReviewSettle.SentBackByPerson(choice, by),
                    LastNotes = RedChangeRejectedNote,
                    LastNotesBy = null,
                    Stage = Green,
                    IsRevision = true,
                };
            }
            default:
                if (s.IsChild && by == DesktopLoopSettle.ByPerson && AutomaticAnswers.IsEscalate(choice)) return Stopped(next, "red_change_rejected");
                return Terminal(next, Escalate, "red_change_rejected",
                    "The review of the red-test change ran out of rounds and was not settled; a person needs to look.");
        }
    }

    // ── Self-review ─────────────────────────────────────────────────────

    private const string SelfReviewLabel = "self-review";

    private const string SelfReviewTestsFailedNote =
        "Self-review found failing tests. Make the full suite pass without editing the red tests.";

    private const string FixWholeClassNote =
        " Fix each finding everywhere the same pattern occurs (for example the same bug in a sibling function), "
        + "not only the line named, and add a test for each place you fix.";

    /// <summary>
    /// Where a self-review receipt leads. A succeeded receipt has had its evidence checked and its
    /// checks merged already; a <c>needs_revision</c> one has not.
    /// <list type="bullet">
    ///   <item>No <c>review_approved</c>, or a failed step: back to green on the self_review budget (fail closed).</item>
    ///   <item>Nothing blocks (<see cref="IsBlockingSelfReviewFinding"/>), tests green: complete, the findings noted.
    ///   Approved with no finding list: complete as before.</item>
    ///   <item>Otherwise a round of the loop (<see cref="DesktopReviewProgress.Judge"/>): progress → green with the
    ///   findings; no progress once → green with a different approach; stuck or at the runaway guard → settle.</item>
    /// </list>
    /// </summary>
    private static DesktopCodingState JudgeSelfReview(
        DesktopCodingState s, DesktopCodingState next, StepReceipt? receipt, string outcome)
    {
        var succeeded = outcome == WaitForDesktopStepActivity.OutcomeSucceeded;
        var answered = receipt is { Status: ReceiptStatus.Succeeded or ReceiptStatus.NeedsRevision, ReviewApproved: not null }
                       && (succeeded || outcome == WaitForDesktopStepActivity.OutcomeNeedsRevision);
        if (!answered)
            return Revise(next, SelfReview, Green, null);

        var testsGreen = receipt!.TestsPassed != false;
        var issues = DesktopReviewSettle.ReadIssues(receipt.ReviewIssues);
        // Not approved, and no finding says why: an empty list is a missing one.
        if (issues is { Count: 0 } && receipt.ReviewApproved == false) issues = null;
        var blocking = issues?.Where(IsBlockingSelfReviewFinding).ToList();
        if (testsGreen)
        {
            if (issues is null && succeeded && receipt.ReviewApproved == true)
                return Terminal(next, Complete, "completed", "The change is tested and reviewed.");
            if (blocking is { Count: 0 })
                return CompleteSelfReview(next, receipt, succeeded, issues!, settled: false);
        }

        var notes = issues is null ? next.ReviewNotes : issues.Where(i => !IsBlockingSelfReviewFinding(i)).ToList();
        var (verdict, loop) = DesktopReviewProgress.Judge(
            s.SelfReviewLoop, blocking?.Select(i => i.Id).ToList(), testsGreen, next.TestsTotal, next.ChangeSha256, s.MaxReviewRounds);
        var looped = Passed(next, SelfReview) with
        {
            SelfReviewLoop = loop,
            ReviewNotes = notes,
            AlternativeAttempt = verdict == ReviewRoundVerdict.TryDifferent,
            // The round is judged: the next one reports its own count and change hash (none carried over).
            TestsTotal = null,
            ChangeSha256 = null,
        };

        if (verdict is ReviewRoundVerdict.Stuck or ReviewRoundVerdict.CapReached)
        {
            var trigger = verdict == ReviewRoundVerdict.Stuck ? DesktopReviewProgress.StuckReason : DesktopReviewProgress.RoundCapReason;
            if (!s.IsAtLeastV2)
                return Terminal(looped, Escalate, trigger, LoopStopMessage(looped, trigger));
            return BeginLoopSettle(looped with { AlternativeAttempt = false }, blocking, trigger);
        }

        var findings = blocking is { Count: > 0 }
            ? "Self-review found blocking findings: " + Describe(blocking) + ". Fix these first." + FixWholeClassNote
            : !testsGreen ? SelfReviewTestsFailedNote
            : "Self-review rejected the change without a finding list. Read its notes on this computer and fix what it found." + FixWholeClassNote;
        var note = (verdict == ReviewRoundVerdict.TryDifferent ? DesktopReviewProgress.DifferentApproachNote(loop) + " " : string.Empty)
                   + findings
                   + (notes.Count > 0 ? " Noted, not required now: " + Describe(notes) + "." : string.Empty)
                   + (string.IsNullOrWhiteSpace(s.LoopDirection) ? string.Empty : $" Keep to this direction from the {DesktopAuthors.Name(s.LoopDirectionBy)}: " + s.LoopDirection);
        return looped with
        {
            Stage = Green,
            IsRevision = true,
            LastNotes = WireText.Shorten(note, DesktopLoopSettle.MaxNoteChars(s.LoopDirection)),
            LastNotesBy = null,
            LastResultCode = $"{SelfReview}|{Green}|self_review_" + (loop.LastReason ?? "blocking"),
            AnsweredResultCode = null,
        };
    }

    private static string LoopStopMessage(DesktopCodingState s, string trigger)
        => trigger == DesktopReviewProgress.RoundCapReason
            ? $"The self-review loop reached its runaway guard ({s.MaxReviewRounds.ToString(CultureInfo.InvariantCulture)} rounds) while still progressing."
            : "The self-review loop is stuck: " + (s.SelfReviewLoop is { } l ? DesktopReviewProgress.Explain(l) : "no progress") + ", also after a different approach.";

    /// <summary>The loop cannot go on by itself: the Orchestrator decides first.</summary>
    private static DesktopCodingState BeginLoopSettle(DesktopCodingState s, IReadOnlyList<SettleIssue>? blocking, string trigger)
    {
        var extra = s.SettleExtraRounds.TryGetValue(SelfReview, out var u) ? u : 0;
        var settle = DesktopReviewSettle.Begin(
            (s.Settle?.Seq ?? 0) + 1, SelfReview, SettleBy[SelfReview], blocking, reviewers: 1, extra, s.SelfReviewLoop?.ChangeSha256)
            with { Trigger = trigger, AfterPersonsDirection = s.LoopDirectionBy == DesktopLoopSettle.ByPerson };
        return Go(s with { Settle = settle }, DesktopReviewSettle.NextStage(settle));
    }

    public const string ChoiceKnownIssue = DesktopLoopSettle.ChoiceKnownIssue;
    public const string ChoiceKnownIssueFixNext = DesktopLoopSettle.ChoiceKnownIssueFixNext;
    public const string ChoiceTechDebt = DesktopLoopSettle.ChoiceTechDebt;
    public const string ChoiceTechDebtFixNext = DesktopLoopSettle.ChoiceTechDebtFixNext;

    /// <summary>The wait for a decided loop settle (<see cref="DesktopLoopSettle.WaitFor"/>). A person decision
    /// in a child run hands back to the parent.</summary>
    private static DesktopCodingState LoopSettleWait(DesktopCodingState s, ReviewSettle settle, string prefix)
    {
        var trigger = settle.Trigger!;
        if (settle.Decision == DesktopReviewSettle.Person && s.IsChild)
            return Terminal(s with { Settle = settle with { ResolvedBy = DesktopLoopSettle.ByPerson, Resolution = "handed_to_parent" } },
                Escalate, trigger, LoopStopMessage(s, trigger) + " " + DesktopLoopSettle.WhyPerson(settle)) with { EndNeedsPerson = true };
        var tried = s.SelfReviewLoop is { } l
            ? $" Tried: {l.Rounds.ToString(CultureInfo.InvariantCulture)} fix round(s), then a different approach on the frontier tier; last result: {DesktopReviewProgress.Explain(l)}."
            : null;
        var seq = s.WaitSeq + 1;
        return s with
        {
            Settle = settle,
            WaitSeq = seq,
            PendingWait = DesktopLoopSettle.WaitFor(settle, s.Stage, seq, s.WaitTimeoutSeconds, LoopStopMessage(s, trigger), tried, prefix, isPart: s.IsChild, repeated: s.SelfReviewLoop?.Repeated),
        };
    }

    /// <summary>The answer to a loop settle's wait: the Orchestrator's choice approved, the person's own
    /// direction, a known issue or tech debt (backlog or fix next), or cancel.</summary>
    private static DesktopCodingState AfterLoopSettleAnswer(
        DesktopCodingState s, ReviewSettle settle, PendingHumanWait wait, string choice, string? answer, string by)
        => DesktopLoopSettle.Answer(settle, wait, choice, answer, by, requireDirectionDocument: true) switch
        {
            LoopAnswer.Continue c => ContinueWithDirection(s, c),
            LoopAnswer.Defer d => Defer(s, d),
            LoopAnswer.AskAgain a => LoopSettleWait(s, a.Settle, a.Prefix),
            LoopAnswer.Cancel x => Terminal(s with { Settle = x.Settle },
                Halt, "cancelled", $"The {DesktopAuthors.Name(by)} cancelled the run when the self-review loop could not go on by itself."),
            _ => throw new InvalidOperationException("unknown loop answer"),
        };

    /// <summary>The loop carries on with a direction: fresh strikes and rounds, the direction in the next
    /// briefs. A replan goes back to design first (the accepted red tests stay).</summary>
    private static DesktopCodingState ContinueWithDirection(DesktopCodingState s, LoopAnswer.Continue c)
    {
        var settle = c.Settle;
        var open = settle.Issues is { Count: > 0 } issues ? " Open findings: " + Describe(issues) + "." : string.Empty;
        var who = DesktopAuthors.Name(c.By);
        return s with
        {
            Settle = DesktopLoopSettle.Resolved(c),
            SettleExtraRounds = c.By != DesktopLoopSettle.ByPerson
                ? new Dictionary<string, int>(s.SettleExtraRounds) { [SelfReview] = (s.SettleExtraRounds.TryGetValue(SelfReview, out var u) ? u : 0) + 1 }
                : s.SettleExtraRounds,
            SelfReviewLoop = DesktopReviewProgress.AfterDirection(s.SelfReviewLoop),
            AlternativeAttempt = false,
            LoopDirection = c.Direction,
            LoopDirectionBy = c.By,
            LastNotesBy = null,
            Said = DesktopAuthors.Add(s.Said, "direction for the self-review loop", c.By, DesktopLoopSettle.SaidIn(c)),
            Stage = c.Replan ? Design : Green,
            IsRevision = true,
            LastNotes = WireText.Shorten(
                $"The self-review loop was stuck. Direction from the {who}: {c.Direction}.{open}"
                + (c.Replan ? " Write new design notes that follow it; keep the red tests." : FixWholeClassNote), DesktopLoopSettle.MaxNoteChars(c.Direction)),
        };
    }

    /// <summary>
    /// Done with open findings, deferred as a known issue or tech debt: the run completes with the
    /// findings noted, the review marked settled, and the deferral (kind, when, who) on its result.
    /// </summary>
    private static DesktopCodingState Defer(DesktopCodingState s, LoopAnswer.Defer d)
    {
        var settle = d.Settle;
        var open = (settle.Issues ?? Array.Empty<SettleIssue>())
            .Concat(s.ReviewNotes.Where(n => settle.Issues?.All(i => i.Id != n.Id) ?? true))
            .ToList();
        var deferred = s with
        {
            Settle = DesktopLoopSettle.Resolved(d),
            ReviewNotes = open,
            ReviewSettled = true,
            DeferredAs = d.Kind,
            FixWhen = d.When,
            DeferredBy = d.By,
        };
        var message = $"The change is tested. The self-review loop could not go on by itself ({settle.Trigger}); the "
            + DesktopAuthors.Name(d.By)
            + (d.Kind == DesktopFindingRisk.TechDebt ? " deferred the open findings as tech debt" : " accepted the open findings as a known issue")
            + (d.When == DesktopFindingRisk.WhenFixNext ? " (fix queued next)." : " (backlog).");
        var tried = s.SelfReviewLoop is { } l
            ? DesktopFileIssue.TriedOf($"{l.Rounds.ToString(CultureInfo.InvariantCulture)} self-review fix round(s), then a different approach on the frontier tier", l, d.Shown)
            : null;
        var filing = DesktopFileIssue.Plan(WorkflowId, "self-review", settle, d.Shown, d.Kind, d.When, d.By, d.SuggestedFix,
            DesktopRequest.TitleOf(DesktopCyclePolicy.ParseIssue(s.IssueJson)), tried, s.RunMark);
        return s.IsAtLeastV2 && s.FileIssueSupported
            ? Go(deferred with { Filing = filing, DeferMessage = message }, FileIssue)
            : FinishFiling(deferred with { Filing = DesktopFileIssue.NotFiledAs(filing, DesktopFileIssue.Unsupported), DeferMessage = message });
    }

    /// <summary>The <c>file_issue</c> receipt: filed or not, the run completes; a client that asks first
    /// asks the person (a child cannot ask: not filed).</summary>
    private static DesktopCodingState AfterFiling(DesktopCodingState next, DesktopFiling filing, string outcome, StepReceipt? receipt)
    {
        var (f, needsApproval) = DesktopFileIssue.Apply(filing, outcome, receipt, next.RunMark);
        if (!needsApproval && f.Status == DesktopFileIssue.Pending) return next with { Filing = f };
        if (!needsApproval) return FinishFiling(next with { Filing = f });
        if (!CanAsk(next)) return FinishFiling(next with { Filing = DesktopFileIssue.NotFiledAs(f, DesktopFileIssue.CannotAsk) });
        var seq = next.WaitSeq + 1;
        return next with { Filing = f, WaitSeq = seq, PendingWait = DesktopFileIssue.ApprovalWait(f, FileIssue, seq, next.WaitTimeoutSeconds) };
    }

    /// <summary>Done with the deferral recorded: filed (#N) or, loudly, not filed and why.</summary>
    private static DesktopCodingState FinishFiling(DesktopCodingState s)
        => Terminal(s, Complete, "completed",
            ((s.DeferMessage ?? "The change is tested.") + " " + DesktopFileIssue.Summary(s.Filing!)).Trim());

    /// <summary>The self-review passes with <paramref name="notes"/> kept for the parent and the PR.
    /// A <c>needs_revision</c> receipt must still show evidence for its checklist (a failed item is
    /// allowed: the finding list says what failed).</summary>
    private static DesktopCodingState CompleteSelfReview(
        DesktopCodingState next, StepReceipt receipt, bool succeeded, IReadOnlyList<SettleIssue> notes, bool settled)
    {
        if (!succeeded)
        {
            var gaps = EvidenceGaps(SelfReview, receipt.Coding, failedIsGap: false);
            if (gaps.Count > 0)
                return Revise(next, SelfReview, SelfReview,
                    $"The receipt is missing evidence for: {string.Join(", ", gaps)}. Report each checklist item with the commands run and a summary of their output.");
            next = next with
            {
                Checks = MergeChecks(next.Checks, SelfReview, receipt.Coding),
                Documents = MergeDocuments(next.Documents, receipt),
            };
        }
        return Terminal(next with { ReviewNotes = notes, ReviewSettled = settled }, Complete, "completed",
            settled
                ? "The change is tested. Self-review settled on its last attempt: the remaining findings repeated with the tests green and are noted."
                : notes.Count > 0
                    ? "The change is tested and reviewed; the self-review findings that do not block are noted."
                    : "The change is tested and reviewed.");
    }

    private static string Describe(IEnumerable<SettleIssue> issues)
        => string.Join(", ", issues.Select(i => $"{i.Id} ({i.Severity}, {i.Category})"));

    private static DesktopCodingState AfterGreen(DesktopCodingState s)
        => Go(Passed(s, Green, GreenFailures), s.RefactorDone ? Verify : Refactor);

    /// <summary>
    /// What passed starts its count over: failures that were each fixed do not add up. Only the stage itself does this:
    /// a green that leads to <see cref="RedReview"/> or back to a failing verify says nothing about those.
    /// </summary>
    private static DesktopCodingState Passed(DesktopCodingState s, params string[] keys)
        => !s.ProgressRules || !keys.Any(s.Attempts.ContainsKey) ? s
            : s with { Attempts = s.Attempts.Where(a => !keys.Contains(a.Key)).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal) };

    private static DesktopCodingState Go(DesktopCodingState s, string stage)
        => (s.Stage is Design or Red or Refactor ? Passed(s, s.Stage) : s) with
        {
            Stage = stage,
            IsRevision = false,
            // The answered stage succeeded: its answered result is no longer remembered.
            AnsweredResultCode = s.AnsweredResultCode is { } r && r.StartsWith(s.Stage + "|", StringComparison.Ordinal)
                ? null : s.AnsweredResultCode,
            SameResultAutoAnswered = s.SameResultAutoAnswered is { } sr && sr.StartsWith(s.Stage + "|", StringComparison.Ordinal)
                ? null : s.SameResultAutoAnswered,
        };

    /// <summary>
    /// Spends one attempt of <paramref name="from"/>'s budget and goes to <paramref name="to"/> as a
    /// revision. A measured failure spends the budget that ends in debugging, a refusal the one that ends in a question.
    /// </summary>
    /// <param name="failure">The result when it is a measured failure; null for a refusal.</param>
    private static DesktopCodingState Revise(
        DesktopCodingState s, string from, string to, string? note, bool keepProposal = true, string? resultCode = null, StepReceipt? failure = null)
    {
        var key = failure is null ? BudgetKey(from) : GreenFailures;
        if (DesktopReviewSettle.ExhaustedWithoutAnswer(from, s.Settle, s.Attempts.GetValueOrDefault(key) + 1, MaxRetriesFor(s, from), s.AnsweredResultCode))
            return SettleWithoutAnAnswer(s, s.Settle!);
        var used = (s.Attempts.TryGetValue(key, out var a) ? a : 0) + 1;
        // Tamma's own notes are fixed text (or closed codes); a note holding the agent's words
        // passes resultCode instead, so the result is the same however the reply is worded.
        var result = $"{from}|{to}|{resultCode ?? note ?? string.Empty}";
        var next = s with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [key] = used },
            LastNotes = note ?? s.LastNotes,
            LastNotesBy = note is null ? s.LastNotesBy : null,
            FailureNotes = failure is null ? s.FailureNotes
                : failure.Notes is { Length: > 0 } own ? WireText.Shorten(own, 2_000) : from == Verify ? VerifyFailedNote : "The red tests do not pass.",
            ProposedRedTestsSha256 = keepProposal ? s.ProposedRedTestsSha256 : null,
            ProposedRedChangeReason = keepProposal ? s.ProposedRedChangeReason : null,
            RedEditMissing = keepProposal ? s.RedEditMissing : null,
            LastResultCode = result,
            AnsweredResultCode = s.AnsweredResultCode == result ? result : null,
            SameResultAutoAnswered = s.SameResultAutoAnswered == result ? result : null,
        };
        if (CanAsk(s) && s.AnsweredResultCode == result)
        {
            var personOnly = s.SameResultAutoAnswered == result;
            return AskWait(next, to, SameResultAfterAnswer,
                $"The {from} stage came back the same right after your answer.{LastResult(next)} What should Tamma do differently?",
                personOnly: personOnly, automaticRound: s.KeepCountsOnAutoRetry ? !personOnly : null);
        }
        if (used >= MaxRetriesFor(s, from))
            return key == GreenFailures ? DebugHandoff(next)
                : key == Green ? OutOfRefusals(next, to, used)
                : OutOfAttempts(next, from, to, $"The {from} stage did not succeed after {used} attempts.");
        return next with { Stage = to, IsRevision = true };
    }

    /// <summary>
    /// The step that settles a review keeps failing. The work and what the loop tried stay; who may decide next does:
    /// after the team the Orchestrator, after the Orchestrator the person.
    /// </summary>
    private static DesktopCodingState SettleWithoutAnAnswer(DesktopCodingState s, ReviewSettle settle)
        => AfterTally(s with
        {
            Attempts = s.Attempts.Where(a => a.Key != s.Stage).ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal),
            AnsweredResultCode = null,
        }, DesktopReviewSettle.DecideWithoutAnswer(s.Stage, settle));

    /// <summary>A v2 root run asks its person about a step that is not done. A child hands that back to its parent; v1 cannot be asked.</summary>
    private static bool CanAsk(DesktopCodingState s) => s.IsAtLeastV2 && !s.IsChild;

    /// <summary>
    /// A stage kept failing (no progress). v2 root: back to design with the failure history; if a
    /// re-design already happened since the person last answered, ask the person. Never an end.
    /// A child or a v1 run keeps the old end (the parent issue cycle carries on).
    /// </summary>
    private static DesktopCodingState OutOfAttempts(DesktopCodingState s, string from, string resumeAt, string message)
    {
        if (!CanAsk(s))
            return Terminal(s, Escalate, "retries_exhausted", message);
        if (!s.Redesigned && from != Design)
            return s with
            {
                Stage = Design,
                IsRevision = true,
                Redesigned = true,
                DebugRounds = 0,
                Attempts = new Dictionary<string, int>(),
                SelfReviewLoop = null,
                AlternativeAttempt = false,
                ProposedRedTestsSha256 = null,
                ProposedRedChangeReason = null,
                LastNotes = WireText.Shorten(
                    message + " The design has to change. Write new design notes that avoid this failure; keep the red tests."
                    + LastResult(s), 2_000),
                LastNotesBy = null,
            };
        return AskPerson(s, resumeAt, "retries_exhausted",
            message + (from == Design ? string.Empty : " A new design did not fix it.") + LastResult(s) + " What should Tamma do differently?");
    }

    /// <summary>The step's commit needs approval; the person gives it on their computer.</summary>
    private const string ActionNeedsApproval = "action_needs_approval";

    /// <summary>Pause for the person's answer; the run carries on at <paramref name="resumeAt"/> with it.</summary>
    private static DesktopCodingState AskPerson(DesktopCodingState s, string resumeAt, string reason, string question)
        => AskWait(s, resumeAt, reason, question);

    private static DesktopCodingState AskWait(
        DesktopCodingState s, string resumeAt, string reason, string question, bool personOnly = false, bool? automaticRound = null,
        string? originalReason = null)
    {
        var seq = s.WaitSeq + 1;
        var wait = new PendingHumanWait
            {
                WaitId = $"wait-{resumeAt}-{seq}",
                Kind = "escalation",
                Purpose = reason == ActionNeedsApproval ? WaitPurposes.Approval : WaitPurposes.TechnicalStop,
                ReasonCode = reason,
                Question = question,
                Options = new[]
                {
                    new DesktopWaitOption("retry", "Continue with my answer", ActionKey: reason == ActionNeedsApproval ? WaitActions.Commit : null),
                    new DesktopWaitOption("abort", StopLabel(s, "Stop this work")),
                },
                TimeoutSeconds = s.WaitTimeoutSeconds,
                OriginalReasonCode = originalReason ?? reason,
                AutomaticRound = automaticRound ?? (reason == "blocked" ? !s.AutoRetriedStages.Contains(resumeAt) : null),
            };
        return s with { Stage = resumeAt, WaitSeq = seq, PendingWait = personOnly ? wait.ForThePerson() : wait };
    }

    /// <summary>
    /// Out of attempts: the question, or the end of a run that cannot ask one. Whether it is the person's alone goes up with the end,
    /// so a parent that asks in its place asks them.
    /// </summary>
    private static DesktopCodingState AskOrHandUp(DesktopCodingState s, string resumeAt, string reason, string message, bool personOnly = false)
        => CanAsk(s)
            ? AskWait(s, resumeAt, reason, message + LastResult(s) + " What should Tamma do differently?", personOnly)
            : Terminal(s, Escalate, reason, message) with { EndNeedsPerson = personOnly };

    /// <summary>The run's latest notes, named for what they are: a step's result, or somebody's answer.</summary>
    private static string LastResult(DesktopCodingState s)
        => string.IsNullOrWhiteSpace(s.LastNotes) ? string.Empty
            : $" {(s.LastNotesBy is null ? "Last result" : $"Last answer from the {DesktopAuthors.Name(s.LastNotesBy)}")}: \"{WireText.Shorten(s.LastNotes.Trim(), 500)}\".";

    /// <summary>Too many results were refused for something other than a measured failure. There is nothing to debug: the person decides.</summary>
    private static DesktopCodingState OutOfRefusals(DesktopCodingState s, string resumeAt, int used)
    {
        // A run from before engine 21 may have failing tests in this count, so the text does not say why.
        var message = $"The implementation was not accepted {used.ToString(CultureInfo.InvariantCulture)} times, so it is out of attempts."
                      + (s.LastTestsPassed == true ? " Its last test run passed." : string.Empty);
        return AskOrHandUp(s, resumeAt, "retries_exhausted", message);
    }

    /// <summary>The budget of measured failures is spent: hand off to debugging, or report needs_debug.</summary>
    private static DesktopCodingState DebugHandoff(DesktopCodingState s)
    {
        // Rounds before a verification that passed were about something that is fixed.
        var rounds = s.DebugRounds - s.Attempts.GetValueOrDefault(DebugRoundsBefore);
        if (rounds >= s.DebugRoundLimit)
            return OutOfAttempts(s.ProgressRules ? s with { DebugFact = null } : s, Green, Green,
                $"The implementation still fails after {rounds.ToString(CultureInfo.InvariantCulture)} debug rounds.");
        if (s.DebugAvailable && !s.IsChild)
            return s with { Stage = Debug, IsRevision = false };
        if (!s.IsAtLeastV2 || s.IsChild)
            return Terminal(s, Escalate, "needs_debug", s.DebugFact is { } fact ? fact + " It needs debugging."
                : $"The implementation failed {s.MaxGreenAttempts.ToString(CultureInfo.InvariantCulture)} times; it needs debugging.");
        return NeedsDebugWait(s, string.Empty);
    }

    public const string NeedsDebugPromptSuffix = "Debug it and retry with the root cause, or stop?";
    public const string ExhaustedNeedsDebugPromptSuffix = "Tell Tamma what to change and continue, or stop?";

    /// <summary>
    /// Single shared builder for the person-only form of an exhausted <c>needs_debug</c> wait: switches
    /// <c>ReasonCode</c> to <see cref="SameResultAfterAnswer"/> and uses the person-question prompt and options
    /// so released Desktops (v0.1.70–v0.1.76 <c>driver.rs:8695/8743</c>) show it as <c>waiting_for = "human"</c>
    /// instead of re-entering <c>devrun_handoff</c>. Used by new waits, handovers of already-open pre-upgrade waits,
    /// and read-only wire projection.
    /// </summary>
    internal static (string ReasonCode, string Question, IReadOnlyList<DesktopWaitOption> Options) ExhaustedNeedsDebugForm(string? existingQuestion)
    {
        var question = string.IsNullOrEmpty(existingQuestion)
            ? ExhaustedNeedsDebugPromptSuffix
            : existingQuestion.EndsWith(NeedsDebugPromptSuffix, StringComparison.Ordinal)
                ? existingQuestion[..^NeedsDebugPromptSuffix.Length] + ExhaustedNeedsDebugPromptSuffix
                : existingQuestion.EndsWith(ExhaustedNeedsDebugPromptSuffix, StringComparison.Ordinal)
                    ? existingQuestion
                    : existingQuestion.TrimEnd() + " " + ExhaustedNeedsDebugPromptSuffix;
        return (
            SameResultAfterAnswer,
            question,
            new[]
            {
                new DesktopWaitOption("retry", "Continue with my answer"),
                new DesktopWaitOption("abort", "Stop the run"),
            });
    }

    /// <summary>
    /// Upgrades an already-open pre-upgrade exhausted <c>needs_debug</c> wait (<c>PersonOnly == true</c>,
    /// <c>ReasonCode == "needs_debug"</c>) into the person-question form while keeping <see cref="PendingHumanWait.WaitId"/>.
    /// Leaves non-exhausted <c>needs_debug</c> waits, <c>blocked</c>, and every other reason unchanged.
    /// </summary>
    public static PendingHumanWait UpgradeExhaustedNeedsDebug(PendingHumanWait wait)
    {
        if (wait is not { ReasonCode: "needs_debug", PersonOnly: true }) return wait;
        var (reason, question, options) = ExhaustedNeedsDebugForm(wait.Question);
        return wait with
        {
            ReasonCode = reason,
            OriginalReasonCode = "needs_debug",
            Question = question,
            Options = options,
            AutomaticRound = false,
        };
    }

    /// <summary>
    /// Read-only wire projection for an already-open pre-upgrade exhausted <c>needs_debug</c> directive
    /// (<c>desktop-coding</c>, <c>PersonOnly == true</c>, <c>WaitReasonCode == "needs_debug"</c>).
    /// Never mutates stored state; leaves non-exhausted <c>needs_debug</c>, <c>blocked</c>, and other reasons unchanged.
    /// </summary>
    public static DesktopStepDirective ProjectExhaustedNeedsDebug(string? workflowId, bool personOnly, DesktopStepDirective directive)
    {
        if (workflowId != WorkflowId || !personOnly || directive is not { Kind: DesktopDirectiveKinds.AwaitHuman, WaitReasonCode: "needs_debug" })
            return directive;
        var (reason, question, options) = ExhaustedNeedsDebugForm(directive.Question);
        return directive with
        {
            WaitReasonCode = reason,
            Question = question,
            Options = options,
        };
    }

    /// <summary>Pause for a person: retry green with the root cause they found, or stop.</summary>
    private static DesktopCodingState NeedsDebugWait(DesktopCodingState s, string prefix)
    {
        var seq = s.WaitSeq + 1;
        var personOnly = s.EmptyDebugAnswers >= DesktopLoopSettle.MaxEmptyAnswers;
        var baseQuestion = prefix + (s.DebugFact is { } fact ? fact + " "
            : $"The implementation failed {s.MaxGreenAttempts.ToString(CultureInfo.InvariantCulture)} times against its tests. ");
        var (reason, question, options) = personOnly
            ? ExhaustedNeedsDebugForm(baseQuestion)
            : ("needs_debug", baseQuestion + NeedsDebugPromptSuffix, (IReadOnlyList<DesktopWaitOption>)new[]
            {
                new DesktopWaitOption("retry", "Retry with the root cause"),
                new DesktopWaitOption("abort", "Stop the run"),
            });
        return s with
        {
            Stage = Green,
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Green}-{seq}",
                Kind = "escalation",
                Purpose = WaitPurposes.TechnicalStop,
                ReasonCode = reason,
                Question = question,
                Options = options,
                TimeoutSeconds = s.WaitTimeoutSeconds,
                OriginalReasonCode = "needs_debug",
                PersonOnly = personOnly,
                AutomaticRound = personOnly ? false : null,
            },
        };
    }

    /// <summary>
    /// The answer to <c>needs_debug</c>. The person's is acted on, with or without a text. Anyone else's that brings nothing
    /// new (no text, or the root cause that did not help) is asked again once, and then it is the person's question.
    /// </summary>
    private static DesktopCodingState AfterRootCause(DesktopCodingState s, string? cause, string by)
    {
        var person = by == DesktopLoopSettle.ByPerson;
        if (!person && (cause is null || cause == s.AutomaticRootCause || DesktopLoopSettle.StartsWithDirectionDocumentPrefix(cause)))
            return NeedsDebugWait(s with { EmptyDebugAnswers = s.EmptyDebugAnswers + 1 },
                cause is null ? "A retry needs the root cause as its answer. "
                : DesktopLoopSettle.IsDirectionDocument(cause) ? "A direction document is not a root cause. "
                : "That root cause was tried already. ");
        return RetryGreenWithRootCause(
            s with { EmptyDebugAnswers = 0, AutomaticRootCause = person ? null : cause },
            cause is null ? DesktopLoopSettle.PersonsWordsAreLocal : "Root cause: " + cause, cause is null ? null : by);
    }

    private static DesktopCodingState RetryGreenWithRootCause(DesktopCodingState s, string note, string? by = null)
        => s with
        {
            Stage = Green,
            IsRevision = true,
            LastNotes = note,
            LastNotesBy = by,
            DebugFact = null,
            DebugRounds = s.DebugRounds + 1,
            VerifyRerun = false,
            Attempts = new Dictionary<string, int>(s.Attempts.Where(a => !IsVerifyCount(a.Key))) { [Green] = 0, [GreenFailures] = 0 },
        };

    private static IReadOnlyList<DesktopCodingCheck> MergeChecks(
        IReadOnlyList<DesktopCodingCheck> current, string stage, CodingReceipt? coding)
    {
        var reported = (coding?.Checks ?? new())
            .Where(c => RequiredChecks(stage).Contains(c.Id))
            .GroupBy(c => c.Id, StringComparer.Ordinal)
            .Select(g => new DesktopCodingCheck(stage, g.Key, g.Last().Status))
            .ToList();
        return current.Where(c => c.StageId != stage).Concat(reported).ToList();
    }

    private static IReadOnlyList<DesktopDocumentRef> MergeDocuments(IReadOnlyList<DesktopDocumentRef> current, StepReceipt? receipt)
    {
        var docs = current.ToList();
        foreach (var d in receipt?.Documents ?? new())
        {
            var kind = JsonSerializer.Serialize(d.Kind, BrainCellWire.Options).Trim('"');
            docs.RemoveAll(x => x.Kind == kind);
            docs.Add(new DesktopDocumentRef(kind, d.Sha256, d.ByteLen));
        }
        return docs;
    }

    private static DesktopCodingState Terminal(DesktopCodingState s, string stage, string reason, string message)
        => s with { Stage = stage, ReasonCode = reason, Message = message, LastStage = s.Stage, PendingWait = null };

    private static StepReceipt? Read(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try { return BrainCellWire.Deserialize<StepReceipt>(receiptJson); }
        catch (JsonException) { return null; }
    }

    private static bool IsSha256(string? s) => s is { Length: 64 } && s.All(Uri.IsHexDigit);

    private static string Truncate(string s, int max) => WireText.Cut(s, max);

    private static bool HoldsPersonsWords(DesktopCodingState s)
        => s.LastNotesBy == DesktopLoopSettle.ByPerson
           || (s.LoopDirectionBy == DesktopLoopSettle.ByPerson && s.LoopDirection is { } words && s.LastNotes!.Contains(words, StringComparison.Ordinal));

    /// <summary>The step brief: the prompt to use, the goal, the checklist, the receipt, the task and any revision notes.</summary>
    private static string Brief(DesktopCodingState s, string promptRole, string prompt, string goal)
    {
        var issue = DesktopCyclePolicy.ParseIssue(s.IssueJson);
        var sb = new BriefText();
        sb.Append("# Coding: ").Append(s.Stage).Append("\n\n");
        sb.Append("Use the ").Append(promptRole).Append(" `").Append(prompt).Append("` prompt. ");
        sb.Append(goal).Append("\n\n");
        sb.Append("Use the project's own tools and commands (its test runner, logger, tracer, build and linter); this step says what must be true, not which tool to use.\n\n");

        var checks = RequiredChecks(s.Stage);
        if (checks.Count > 0)
        {
            sb.Append("## Checklist\n\nReport each item in coding.checks as {\"id\", \"status\": \"done\" | \"n/a\" | \"failed\", \"evidence\"}. ");
            sb.Append("Evidence is the commands you ran and a short summary of their output; for n/a it is the reason. A receipt without evidence is sent back.\n\n");
            foreach (var id in checks)
            {
                sb.Append("- `").Append(id).Append("`: ").Append(CheckText(s.Stage, id));
                if (MustBeDone(s.Stage, id)) sb.Append(" (must be done)");
                sb.Append('\n');
            }
            sb.Append('\n');
        }

        sb.Append("## Task\n\n").Append(DesktopRequest.Section(issue));
        if (issue.Labels.Count > 0) sb.Append("Labels: ").Append(string.Join(", ", issue.Labels.Take(16))).Append('\n');
        if (!string.IsNullOrWhiteSpace(issue.Language)) sb.Append("Language: ").Append(issue.Language).Append('\n');

        if (issue.OriginalRequest is { } request) sb.Append("\n## Original request\n\n").Append(Truncate(request, 4_000)).Append('\n');
        sb.AppendPersons(issue.PersonSaid).AppendSaid(s.Said, s.IsRevision ? s.LastNotes : null, s.Stage is Design or Red or Green or Refactor or SelfReview ? s.LoopDirection : null);
        sb.AppendAssumptions(issue.Assumptions);
        if (s.Stage is Design or Red or Green or Refactor)
            sb.Append(DesktopLoopSettle.DirectionSection(s.LoopDirection, s.LoopDirectionBy, s.IsRevision ? s.LastNotes : null));

        if (s.CommitApproved)
            sb.Append('\n').Append(ApprovalChanges.CommitApprovedNote).Append('\n');
        if (!string.IsNullOrWhiteSpace(s.CommitNote))
            sb.Append('\n').Append(s.CommitNote).Append('\n');
        if (s.IsRevision)
        {
            var budget = BudgetKey(s.Stage);
            var attempt = (s.Attempts.TryGetValue(budget, out var a) ? a : 0)
                          + (budget == Green && s.Attempts.TryGetValue(GreenFailures, out var f) ? f : 0)
                          + (budget == Green ? s.Attempts.GetValueOrDefault(VerifyRounds) : 0);
            sb.Append("\n## Revision ").Append(Math.Max(1, attempt).ToString(CultureInfo.InvariantCulture)).Append("\n\n");
            sb.Append("The previous attempt was not accepted. Address this before anything else.\n");
            if (!string.IsNullOrWhiteSpace(s.LastNotes))
            {
                sb.Append(s.LastNotesBy is { } by ? $"\nAnswer from the {DesktopAuthors.Name(by)}:\n" : string.Empty).Append('\n');
                (HoldsPersonsWords(s) ? sb.Append(DesktopAuthors.Quote(s.LastNotes)) : sb.AppendNotes(s.LastNotes)).Append('\n');
            }
        }
        return sb.ToString();
    }
}
