using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The state a <c>desktop-requirements</c> run carries in one persisted variable. Immutable.
/// Holds stage names, counters, the open questions, what Tamma assumed and the accepted document's hash.
/// Never the request text, the user's answers or the document text: those stay on the computer.
/// </summary>
public sealed record DesktopRequirementsState
{
    public required string Stage { get; init; }

    /// <summary>Retries per stage before the run asks the person, from the flow definition (default <see cref="DesktopRequirementsPolicy.MaxRetries"/>).</summary>
    public int RetryLimit { get; init; } = DesktopRequirementsPolicy.MaxRetries;
    public string ProtocolVersion { get; init; } = "v2";

    public int Steps { get; init; }
    public IReadOnlyDictionary<string, int> Attempts { get; init; } = new Dictionary<string, int>();

    /// <summary>Question rounds asked so far.</summary>
    public int Rounds { get; init; }
    public int MaxRounds { get; init; } = DesktopRequirementsPolicy.DefaultMaxRounds;
    public int WaitTimeoutSeconds { get; init; } = DesktopRequirementsPolicy.DefaultWaitTimeoutSeconds;

    /// <summary>The questions of the latest round (shown again after a restart).</summary>
    public IReadOnlyList<DesktopWaitQuestion> OpenQuestions { get; init; } = Array.Empty<DesktopWaitQuestion>();

    /// <summary>Normalised text of every question asked, so a question is never asked twice.</summary>
    public IReadOnlyList<string> AskedKeys { get; init; } = Array.Empty<string>();

    /// <summary>The last <c>incorporate</c> said the answers opened a new question.</summary>
    public bool NewQuestions { get; init; }

    /// <summary>The document goes ahead on stated assumptions.</summary>
    public bool Assumed { get; init; }

    /// <summary>What Tamma chose where nobody stated a preference. Never the person's answers.</summary>
    public IReadOnlyList<Assumption>? Assumptions { get; init; }

    /// <summary>Who gave each answer and asked for each change so far; never the text.</summary>
    public IReadOnlyList<SaidAtWait> Said { get; init; } = Array.Empty<SaidAtWait>();

    /// <summary>The latest <c>assess</c> said this is a bug report whose cause is not known (→ <c>desktop-debug</c>).</summary>
    public bool CauseUnknown { get; init; }

    /// <summary><c>round_cap</c> | <c>no_new_questions</c> | <c>user_skipped</c> | <c>left_to_tamma</c>.</summary>
    public string? AssumptionReason { get; init; }

    /// <summary>Changes asked for at <c>approve</c>.</summary>
    public int Changes { get; init; }

    /// <summary>The next <c>incorporate</c> applies a change asked for at <c>approve</c>.</summary>
    public bool IsChange { get; init; }

    public bool IsRevision { get; init; }

    /// <summary>The requirements document written at <c>write</c> (hash only).</summary>
    public DesktopDocumentRef? Document { get; init; }

    public PendingHumanWait? PendingWait { get; init; }
    public int WaitSeq { get; init; }

    /// <summary>The document the person asked to change last (its hash). Set once, every later version waits for them.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? RefusedSha256 { get; init; }

    /// <summary>Which decisions this state records. 0 before the person's refusals were kept.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int StateVersion { get; init; }

    /// <summary>An assessment said that a person is needed, and no person has answered since.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool NeedsPerson { get; init; }

    public string? LastStage { get; init; }
    public string? ReasonCode { get; init; }
    public string? Message { get; init; }

    // Engine 25. Left out of the stored state while unset, so an older version's state stays as it was.

    /// <summary>No limit on question rounds, and no document on assumptions before the person had their say (<c>untilAnswered</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool UntilAnswered { get; init; }

    /// <summary>Changes at <c>approve</c> that need no person; null for <see cref="MaxRounds"/> (<c>maxChangeRounds</c>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? MaxChangeRounds { get; init; }

    /// <summary>Questions the person is known to have answered (<see cref="UntilAnswered"/>), as in <see cref="AskedKeys"/>.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? AnsweredKeys { get; init; }

    /// <summary>Questions the person skipped (<see cref="UntilAnswered"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public IReadOnlyList<string>? SkippedKeys { get; init; }

    /// <summary>The fewest questions a round had since the person last answered (<see cref="UntilAnswered"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? FewestAsked { get; init; }

    /// <summary>Rounds in a row without fewer questions than that (<see cref="UntilAnswered"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int Stalls { get; init; }

    /// <summary><c>ask</c> runs once more: it brought no question, and did not say what settled the open point (<see cref="UntilAnswered"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AskAgain { get; init; }

    /// <summary>The person was asked the general question, and no question has come since (<see cref="UntilAnswered"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool GeneralAsked { get; init; }

    /// <summary>The last result that was not accepted, as closed codes (stage, why).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LastResultCode { get; init; }

    /// <summary>The result last answered with <c>retry</c>: the same result straight after asks the person (<see cref="DesktopRequirementsPolicy.SameResultAfterAnswer"/>).</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? AnsweredResultCode { get; init; }

    /// <summary>An automatic retry keeps the counts and same-result checks apply (#910). Off on runs started before this change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool KeepCountsOnAutoRetry { get; init; }

    /// <summary>The result the Orchestrator already answered once (#910): if the exact same result returns again, only the person answers.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SameResultAutoAnswered { get; init; }

    [JsonIgnore] public bool IsTerminal => DesktopRequirementsPolicy.IsTerminalStage(Stage);
    [JsonIgnore] public bool IsAtLeastV2 => BrainCellProtocolVersion.IsAtLeastV2(ProtocolVersion);
    [JsonIgnore] public bool IsV3 => BrainCellProtocolVersion.IsAtLeastV3(ProtocolVersion);
}

/// <summary>
/// The rules of the Desktop requirements flow. Any work request (chat, issue or connector)
/// goes through it before planning. Every model call runs on the computer; the cell holds the
/// graph, the counters and the questions.
///
/// <code>
/// assess (product_owner score-ambiguity) → proceed | clarify | escalate
///   proceed  → write
///   escalate → handled like clarify (ask, or write on stated assumptions); never an end
///   clarify  → ask (clarify-requirements) → WAIT: answer | proceed | escalate
///                answer   → incorporate (incorporate-answers) → assess
///                proceed  → write, on stated assumptions
///              A follow-up round runs only when incorporate reported new_questions;
///              at MaxRounds (default 3) the flow writes on stated assumptions.
///              With untilAnswered there is no limit, and new questions are always asked. When
///              only questions asked before come back, the wait says so (questions_unsettled):
///              the Orchestrator or the person decides how to go on. When ask brings no question,
///              the client's settled_by says why: answers (write) or left_to_tamma (write, on
///              stated assumptions). Without it ask runs once more, and then the person gets a
///              general question: the flow never assumes that an open point is settled.
/// write (define-acceptance-criteria) → approve WAIT: approve | change
///   approve → @complete (carries the document hash and next_workflow_id: desktop-debug when
///             assess reported a bug whose cause is not known, else desktop-issue-cycle)
///   change  → incorporate → assess → …
/// The flow does not end unfinished on its own. An assessment that says a person is needed
/// (verdict escalate) is handled like clarify: ask the concrete questions, or write on stated
/// assumptions. A step that keeps failing (MaxRetries) or is blocked asks the person
/// (retry | abort) and the flow carries on from the answer. No step cap. A question waits until
/// answered (no timeout unless one was set). Ends: approved, the person handing it off or
/// stopping it at a question, cancel → halt (cancelled).
/// </code>
/// </summary>
public static partial class DesktopRequirementsPolicy
{
    public const string WorkflowId = "desktop-requirements";

    /// <summary>The workflow the client starts with the accepted document, unless it is a bug with an unknown cause.</summary>
    public const string NextWorkflowId = DesktopCyclePolicy.RootWorkflowId;

    public const string Assess = "assess";
    public const string Ask = "ask";
    public const string Incorporate = "incorporate";
    public const string Write = "write";
    public const string Approve = "approve";

    public const string Complete = DesktopCyclePolicy.Complete;
    public const string Escalate = DesktopCyclePolicy.Escalate;
    public const string Halt = DesktopCyclePolicy.Halt;

    public const int DefaultMaxRounds = 3;

    /// <summary>
    /// Automatic answers go on while they get somewhere: the rounds must ask fewer questions. After this many in a row
    /// that do not, the person decides. New wordings of one question look new to the cell, but do not get fewer, so
    /// automatic answers always come to an end.
    /// </summary>
    public const int MaxStalls = 2;

    private const string ReasonSkipped = "user_skipped";

    public const string ReasonQuestions = "clarifying_questions";

    /// <summary>The same failure came back right after a retry answer: only the person answers it (#910).</summary>
    public const string SameResultAfterAnswer = "same_result_after_answer";

    /// <summary>Questions are still open after the answers so far: someone decides how to go on.</summary>
    public const string ReasonUnsettled = "questions_unsettled";

    /// <summary>What the person is asked when something is open and no step can say what.</summary>
    public const string GeneralQuestion = "Something about this request is still open. What should Tamma know before it writes the requirements?";

    /// <summary><c>settled_by</c>: the person's recorded answers cover every open point. The client's claim: the cell cannot check it.</summary>
    public const string SettledByAnswers = "answers";

    /// <summary><c>settled_by</c>: the person left at least one open point to Tamma. Also why the document rests on assumptions.</summary>
    public const string SettledByTamma = "left_to_tamma";

    public const int DefaultWaitTimeoutSeconds = WaitForHumanResponseActivity.NoTimeout;
    public const string ChoiceRetry = "retry";
    public const string ChoiceStop = "abort";
    public const byte MaxRetries = 2;

    public const int MaxQuestions = 5;
    public const int MaxQuestionChars = 500;
    public const int MaxOptions = 5;
    public const int MaxOptionChars = 160;

    public const string VerdictProceed = "proceed";
    public const string VerdictClarify = "clarify";
    public const string VerdictEscalate = "escalate";

    public const string ChoiceAnswer = "answer";
    public const string ChoiceProceed = "proceed";
    public const string ChoiceEscalate = "escalate";
    public const string ChoiceApprove = "approve";
    public const string ChoiceChange = "change";

    public const string ApproveActionKey = "doc.accept.acceptance_criteria";

    public static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);

    public static bool IsTerminalStage(string stage) => stage is Complete or Escalate or Halt;

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex QuestionIdPattern();

    [GeneratedRegex(@"[^\p{L}\p{N}]+")]
    private static partial Regex NonWord();

    // ── Start ───────────────────────────────────────────────────────────

    public static DesktopRequirementsState Initial(
        int maxRounds = DefaultMaxRounds,
        int waitTimeoutSeconds = DefaultWaitTimeoutSeconds,
        string? protocolVersion = null,
        int retryLimit = MaxRetries,
        IReadOnlyList<Assumption>? assumptions = null,
        bool untilAnswered = false,
        int maxChangeRounds = 0,
        bool keepCountsOnAutoRetry = true)
        => new()
        {
            StateVersion = CurrentStateVersion,
            Stage = Assess,
            Assumptions = assumptions,
            UntilAnswered = untilAnswered,
            MaxChangeRounds = maxChangeRounds <= 0 ? null : Math.Min(maxChangeRounds, 10),
            RetryLimit = Math.Clamp(retryLimit, 0, 10),
            KeepCountsOnAutoRetry = keepCountsOnAutoRetry,
            ProtocolVersion = BrainCellProtocolVersion.Normalize(protocolVersion ?? BrainCellProtocolVersion.V2),
            MaxRounds = Math.Clamp(maxRounds <= 0 ? DefaultMaxRounds : maxRounds, 1, 10),
            WaitTimeoutSeconds = waitTimeoutSeconds is WaitForHumanResponseActivity.NoTimeout
                ? WaitForHumanResponseActivity.NoTimeout
                : waitTimeoutSeconds <= 0
                    ? WaitForHumanResponseActivity.NoTimeout
                    : Math.Clamp(waitTimeoutSeconds, 60, WaitForHumanResponseActivity.MaxTimeoutSeconds),
        };

    /// <summary>What a passing receipt of <paramref name="stage"/> carries (<see cref="StageOutputs"/>); null for an unknown stage.</summary>
    public static IReadOnlyList<StageOutput>? OutputsOf(string stage) => stage switch
    {
        Assess => new[]
        {
            StageOutputs.Of("requirements.verdict", VerdictProceed),
            StageOutputs.Of("requirements.cause_unknown", false),
        },
        Ask => new[]
        {
            StageOutputs.Of("requirements.questions", new JsonArray(new JsonObject
            {
                ["text"] = "Which option should it use?", ["options"] = new JsonArray("The default"),
            })),
        },
        Incorporate => new[] { StageOutputs.Of("requirements.new_questions", false) },
        Write => new[] { StageOutputs.Documents("plan") },
        _ => null,
    };

    /// <summary>The cell keeps a fixed marker in place of the request, and what was assumed so far; the computer has the request.</summary>
    public static string SafeIssueJson(IssueContext issue)
        => BrainCellWire.Serialize(new IssueContext { Title = "Desktop request", Assumptions = issue.Assumptions });

    /// <summary>
    /// The receipt fields this flow reads, and nothing else (no notes, no document summaries).
    /// Null when the receipt breaks the limits: the bridge refuses it (400).
    /// </summary>
    public static string? ReceiptJsonFor(StepReceipt receipt)
    {
        var r = receipt.Requirements;
        if (r?.Verdict is { } v && v is not (VerdictProceed or VerdictClarify or VerdictEscalate)) return null;
        if (r?.Questions is { } qs)
        {
            if (qs.Count > MaxQuestions) return null;
            foreach (var q in qs)
            {
                if (q is null || string.IsNullOrWhiteSpace(q.Text) || q.Text.Length > MaxQuestionChars) return null;
                if (q.Id is not null && !QuestionIdPattern().IsMatch(q.Id)) return null;
                if ((q.Options?.Count ?? 0) > MaxOptions) return null;
                if ((q.Options ?? new()).Any(o => string.IsNullOrWhiteSpace(o) || o.Length > MaxOptionChars)) return null;
            }
        }
        if (receipt.Documents.Any(d => !IsSha256(d.Sha256))) return null;

        return BrainCellWire.Serialize(new StepReceipt
        {
            Status = receipt.Status,
            Documents = receipt.Documents
                .Select(d => new DocumentSummary { Kind = d.Kind, Sha256 = d.Sha256.ToLowerInvariant(), ByteLen = d.ByteLen })
                .ToList(),
            Assumptions = receipt.Assumptions,
            Requirements = r is null ? null : new RequirementsReceipt
            {
                Verdict = r.Verdict,
                Questions = r.Questions?.Select(q => new WaitQuestion
                {
                    Id = q.Id,
                    Text = q.Text.Trim(),
                    Options = (q.Options ?? new()).Select(o => o.Trim()).ToList(),
                }).ToList(),
                NewQuestions = r.NewQuestions,
                CauseUnknown = r.CauseUnknown,
                // Any other value counts as missing, never as settled.
                SettledBy = r.SettledBy is SettledByAnswers or SettledByTamma ? r.SettledBy : null,
            },
        });
    }

    private static bool IsSha256(string? s)
        => s is { Length: 64 } && s.All(Uri.IsHexDigit);

    // ── What the current stage hands out ────────────────────────────────

    public static string? StepJsonFor(DesktopRequirementsState s)
        => s.IsTerminal || s.PendingWait is not null ? null : BrainCellWire.Serialize(StepFor(s));

    public static InternalStep StepFor(DesktopRequirementsState s)
    {
        var read = new[] { "read", "grep", "glob" };
        var (tier, prompt, goal, check) = s.Stage switch
        {
            Assess => (ModelTier.Balanced, "score-ambiguity",
                "Decide whether the request is clear enough to write requirements for. Report requirements.verdict: "
                + "`proceed` (a reasonable engineer would not have to guess), `clarify` (they would have to guess what is wanted) "
                + "or `escalate` (a person must decide: the request conflicts with itself or with the project, or is not something Tamma should do). "
                + "Also report requirements.cause_unknown = true when the request is a bug report whose cause is not known "
                + "(something is broken and nobody knows why), false otherwise."
                + DesktopAssumptions.AskRule,
                "requirements.verdict reported"),
            Ask => (ModelTier.Balanced, "clarify-requirements",
                $"Write 1 to {MaxQuestions} plain questions that remove the guesswork. Each question asks one thing. "
                + $"Give each question up to {MaxOptions - 1} short suggested answers the user can pick. "
                + (s.UntilAnswered
                    ? "Do not ask a question that was answered. Ask one that was not answered and still matters again, in the same words."
                    : "Do not ask a question that was already asked.")
                + DesktopAssumptions.AskRule + " "
                + "Report them as requirements.questions ([{\"text\": \"...\", \"options\": [\"...\"]}]).",
                "1 or more questions reported"),
            Incorporate => (ModelTier.Balanced, "incorporate-answers",
                (s.IsChange
                    ? $"Apply the change the {DesktopAuthors.Name(s.Said.LastOrDefault()?.By)} asked for (kept on this computer) to the clarified requirement."
                    : $"Fold the {DesktopAuthors.Name(s.Said.LastOrDefault()?.By)}'s answers (kept on this computer) into the clarified requirement.")
                + (s.UntilAnswered
                    ? " Report requirements.new_questions = true only when the answers open a real new question, or a question that matters was left without an answer."
                    : " Report requirements.new_questions = true only when the answers open a real new question that was not asked before.")
                + DesktopAssumptions.RecordRule,
                "clarified requirement written; requirements.new_questions reported"),
            Write => (ModelTier.Frontier, "define-acceptance-criteria",
                "Write the requirements document from the clarified requirement: what is being built, the acceptance criteria "
                + "(testable, one per line), what is out of scope, and the assumptions"
                + (s.Assumed ? " (state every assumption you made where a question was not answered)" : string.Empty)
                + ", in a section of their own, apart from the answers. Keep it on this computer and report it as one document with its sha256."
                + DesktopAssumptions.CriteriaRule + DesktopAssumptions.RecordRule + DesktopAssumptions.FullListRule + DesktopAssumptions.RequestOnComputer,
                "requirements document reported"),
            _ => throw new InvalidOperationException($"Stage '{s.Stage}' has no step."),
        };

        return new InternalStep
        {
            StageId = s.Stage,
            Role = BrainRole.Planner,
            RecommendedTier = tier,
            Brief = Brief(s, prompt, goal),
            AcceptanceChecks = new List<string> { check },
            ExactCalls = new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Planner, tier, read) },
            MaxRetries = (byte)s.RetryLimit,
        };
    }

    // ── Where a receipt leads ───────────────────────────────────────────

    public static DesktopRequirementsState Advance(
        DesktopRequirementsState s, string outcome, string? receiptJson, string? lastingErrorReason = null, bool abortedByPerson = false, bool? retryAutoRoundUsed = null)
    {
        if (s.IsTerminal) return s;
        var next = s with { Steps = s.Steps + 1, PendingWait = null, IsRevision = false };

        if (abortedByPerson)
            return Terminal(next, Escalate, "needs_person", "A person needs to decide on this request.");

        if (outcome == WaitForDesktopStepActivity.OutcomeExpired)
            return Terminal(next, Halt, "wait_expired", "The step was not finished in time.");
        if (outcome == WaitForDesktopStepActivity.OutcomeFailed && !string.IsNullOrWhiteSpace(lastingErrorReason))
        {
            var result = $"{s.Stage}|{AutomaticAnswers.TempRetryErrorKey}";
            var same = s.KeepCountsOnAutoRetry && s.AnsweredResultCode == result;
            var autoUsed = retryAutoRoundUsed ?? (s.SameResultAutoAnswered == result);
            var tracked = next with
            {
                LastResultCode = s.KeepCountsOnAutoRetry ? result : s.LastResultCode,
                AnsweredResultCode = same ? result : null,
                SameResultAutoAnswered = autoUsed ? result : null,
            };
            return AskWait(tracked, s.Stage, same ? SameResultAfterAnswer : lastingErrorReason,
                AutomaticAnswers.FormatLastingErrorQuestion(s.Stage, lastingErrorReason),
                personOnly: autoUsed, automaticRound: !autoUsed, originalReason: lastingErrorReason);
        }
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
            return sameBlocked
                ? AskWait(tracked, s.Stage, "blocked",
                    $"The {s.Stage} step is still blocked right after your answer. Fix what blocks it on this computer and continue, or stop?",
                    personOnly: personOnly, automaticRound: !personOnly)
                : AskPerson(tracked, s.Stage, "blocked", $"The {s.Stage} step is blocked. Fix what blocks it on this computer and continue, or stop?");
        }
        if (outcome != WaitForDesktopStepActivity.OutcomeSucceeded)
            return Retry(next, "step_failed");

        var receipt = Read(receiptJson);
        // Only the document's step reports the full list, so only it can drop one (an empty list drops all).
        // The others add to it. A list nobody can read reads as none reported, and keeps what is there.
        if (receipt?.Assumptions is { } assumed)
            next = next with { Assumptions = s.Stage == Write ? assumed : DesktopAssumptions.Merge(s.Assumptions, assumed) };
        switch (s.Stage)
        {
            case Assess:
                if (receipt?.Requirements?.CauseUnknown is { } unknown) next = next with { CauseUnknown = unknown };
                return receipt?.Requirements?.Verdict switch
                {
                    VerdictProceed => Go(next, Write),
                    // "A person is needed" never ends the request: ask the concrete open questions,
                    // or (no round left, nothing new to ask) write the requirements on stated assumptions.
                    // Who answers is kept until the person did.
                    VerdictEscalate => AfterClarify(next with { NeedsPerson = true }),
                    VerdictClarify => AfterClarify(next),
                    _ => Retry(next, "verdict_missing"),
                };

            case Ask when s.UntilAnswered:
                return AskOrHandOver(next, receipt?.Requirements);

            case Ask:
                var fresh = NewQuestionsOf(next, receipt?.Requirements?.Questions);
                return fresh.Count == 0
                    ? ToWrite(next, "no_new_questions")
                    : PauseForAnswers(next, fresh);

            case Incorporate:
                next = next with { NewQuestions = receipt?.Requirements?.NewQuestions == true };
                return Go((s.UntilAnswered ? AfterAnswers(next) : next) with { IsChange = false }, Assess);

            case Write:
                var doc = receipt?.Documents.FirstOrDefault();
                if (doc is null) return Retry(next, "document_missing");
                return PauseForApproval(next with
                {
                    Document = new DesktopDocumentRef(KindWire(doc.Kind), doc.Sha256, doc.ByteLen),
                });

            default:
                return Terminal(next, Escalate, "unknown_stage", $"Unknown requirements stage '{s.Stage}'.");
        }
    }

    /// <summary>
    /// The assessment wants clarification. Ask only when a round is left and, after the first
    /// round, only when the last answers opened a new question; otherwise write on assumptions.
    /// </summary>
    public static DesktopRequirementsState AfterClarify(DesktopRequirementsState s)
    {
        if (s.UntilAnswered) return Go(s, Ask);
        if (s.Rounds >= s.MaxRounds) return ToWrite(s, "round_cap");
        if (s.Rounds > 0 && !s.NewQuestions) return ToWrite(s, "no_new_questions");
        return Go(s, Ask);
    }

    /// <summary>
    /// What <c>ask</c> brought, without a round limit. New questions are asked. Questions that only come back open a wait
    /// that says so, and someone decides how to go on. The client does not say which questions of a round were answered, so
    /// one that comes back beside new ones is left out: if it is still open, it comes back alone.
    /// </summary>
    private static DesktopRequirementsState AskOrHandOver(DesktopRequirementsState s, RequirementsReceipt? receipt)
    {
        var asked = receipt?.Questions;
        var fresh = NewQuestionsOf(s, asked);
        if (fresh.Count > 0)
        {
            s = s with { AskAgain = false, GeneralAsked = false };
            s = s.FewestAsked is { } fewest && fresh.Count >= fewest
                ? s with { Stalls = s.Stalls + 1 }
                : s with { FewestAsked = fresh.Count, Stalls = 0 };
            return PauseForAnswers(s, fresh, unsettled: s.Stalls >= MaxStalls);
        }
        var back = NewQuestionsOf(s with { AskedKeys = Array.Empty<string>() }, asked);
        var open = back.Where(q => !Has(s.SkippedKeys, q) && !Has(s.AnsweredKeys, q)).ToList();
        if (open.Count > 0)
            return PauseForAnswers(s with { AskAgain = false, GeneralAsked = false, Stalls = s.Stalls + 1 }, open, unsettled: true);
        return back.Any(q => Has(s.SkippedKeys, q)) ? ToWrite(s, ReasonSkipped) : WithoutAQuestion(s, receipt?.SettledBy);
    }

    /// <summary>
    /// The assessment said that something is open, and <c>ask</c> brings no question about it. The document is written only
    /// when the client says what settled it. Otherwise <c>ask</c> runs once more, told to name it, and then the person gets a
    /// general question, for them alone. When nothing comes after their answer to that either, it settles it, on assumptions:
    /// nobody can tell that it covers the open point.
    /// </summary>
    private static DesktopRequirementsState WithoutAQuestion(DesktopRequirementsState s, string? settledBy)
        => settledBy == SettledByAnswers ? Go(s, Write)
            : settledBy == SettledByTamma ? ToWrite(s, SettledByTamma)
            : s.GeneralAsked ? ToWrite(s, "no_new_questions")
            : !s.AskAgain ? s with { AskAgain = true }
            : PauseForAnswers(s with { AskAgain = false, GeneralAsked = true, Stalls = MaxStalls },
                NewQuestionsOf(s with { AskedKeys = Array.Empty<string>() }, new[] { new WaitQuestion { Text = GeneralQuestion } }), unsettled: true);

    private static bool Has(IReadOnlyList<string>? keys, DesktopWaitQuestion question)
        => keys?.Contains(QuestionKey(question.Text), StringComparer.Ordinal) == true;

    /// <summary>
    /// After <c>incorporate</c>, without a round limit. The client takes an <c>answer</c> only with something in it, so the
    /// person answered the only question of a round, unless the step says that something is still open.
    /// </summary>
    private static DesktopRequirementsState AfterAnswers(DesktopRequirementsState s)
        => s.IsChange || s.NewQuestions || s.OpenQuestions.Count != 1 || s.Said.LastOrDefault()?.By != DesktopLoopSettle.ByPerson ? s
            : s with { AnsweredKeys = Keys(s.AnsweredKeys, s.OpenQuestions) };

    private static IReadOnlyList<string> Keys(IReadOnlyList<string>? known, IEnumerable<DesktopWaitQuestion> questions)
        => (known ?? Array.Empty<string>()).Concat(questions.Select(q => QuestionKey(q.Text))).Distinct().ToList();

    /// <summary>
    /// An automatic choice at <c>ask</c>, without a round limit. Null for an answer that may go on. Anything else leaves the
    /// questions to the person: skipping them is a decision only the person makes, and handing them over does not end the run.
    /// Where only the person decides, the same wait stays open. It is not refused: an older client would send it again for ever.
    /// Handing it over is accepted once. After that no automatic answer is, or the same wait would come back unseen.
    /// </summary>
    private static DesktopRequirementsState? LeftToThePerson(DesktopRequirementsState s, string choice)
    {
        if (s.PendingWait is { ReasonCode: ReasonUnsettled, AutomaticRound: false } open)
            return choice == ChoiceEscalate ? s with { PendingWait = open with { PersonOnly = true } } : s;
        if (choice == ChoiceAnswer) return null;
        var left = PauseForAnswers(s with { Stalls = MaxStalls }, s.OpenQuestions, unsettled: true);
        return left with { PendingWait = left.PendingWait! with { PersonOnly = true } };
    }

    /// <summary>The answer at <c>ask</c> or <c>approve</c>, given by <paramref name="by"/>, or the wait's expiry.</summary>
    public static DesktopRequirementsState ApplyHumanResponse(
        DesktopRequirementsState s, bool timedOut, string? choice, string by = DesktopLoopSettle.ByPerson)
    {
        if (s.IsTerminal) return s;
        // Without a round limit the open questions have their own way to the person (LeftToThePerson).
        if ((!(s.UntilAnswered && s.PendingWait?.ReasonCode is ReasonQuestions or ReasonUnsettled) || s is { NeedsPerson: true, Stage: Ask })
            && AutomaticAnswers.HandOver(s.PendingWait, timedOut, choice, by) is { } handed)
            return s with { PendingWait = handed };
        var c = (choice ?? string.Empty).Trim().ToLowerInvariant();
        // No client decides this for the person: one that tries gets the same wait back, now theirs.
        if (!timedOut && by != DesktopLoopSettle.ByPerson && c is ChoiceApprove or ChoiceChange && s is { Stage: Approve, PendingWait: { } held } && ApprovalIsThePersons(s))
            return s with { PendingWait = held with { PersonOnly = true, HandedOver = true } };
        var cleared = s with { PendingWait = null };
        if (timedOut)
            return Terminal(cleared, Halt, "wait_expired", "Nobody answered in time.");
        if (s.PendingWait is null)
            return Terminal(cleared, Escalate, "unexpected_response", "The run was not waiting for an answer.");

        if (c == ChoiceRetry)
        {
            if (!s.KeepCountsOnAutoRetry)
                return cleared with { IsRevision = true, Attempts = new Dictionary<string, int>() };
            var answeredResult = s.PendingWait.ReasonCode is "step_failed" or "blocked" or SameResultAfterAnswer
                                 or StepErrorClassifier.TemporaryErrorExhausted or StepErrorClassifier.RetryAfterExceedsWindow
                ? s.LastResultCode : null;
            return by == DesktopLoopSettle.ByPerson
                ? cleared with { IsRevision = true, Attempts = new Dictionary<string, int>(), AnsweredResultCode = answeredResult, SameResultAutoAnswered = null }
                : cleared with { IsRevision = true, AnsweredResultCode = answeredResult, SameResultAutoAnswered = answeredResult };
        }
        if (s.Stage == Ask && by == DesktopLoopSettle.ByPerson)
            cleared = cleared with { NeedsPerson = false };
        if (s.UntilAnswered && by == DesktopLoopSettle.ByPerson)
            cleared = cleared with { FewestAsked = null, Stalls = 0 };
        else if (s.UntilAnswered && s.PendingWait.ReasonCode is ReasonQuestions or ReasonUnsettled && LeftToThePerson(s, c) is { } left)
            return left;
        if (s.UntilAnswered && s.Stage == Ask && c == ChoiceProceed)
            cleared = cleared with { SkippedKeys = Keys(s.SkippedKeys, s.OpenQuestions) };
        return (s.Stage, c) switch
        {
            (Ask, ChoiceAnswer) => Go(cleared with
            {
                IsChange = false,
                Said = DesktopAuthors.Add(s.Said, "answers to " + string.Join(", ", s.OpenQuestions.Select(q => q.Id)), by),
            }, Incorporate),
            (Ask, ChoiceProceed) => ToWrite(cleared, ReasonSkipped),
            (Approve, ChoiceApprove) => Terminal(cleared, Complete, "approved", "Requirements approved."),
            (Approve, ChoiceChange) => Go(cleared with
            {
                Changes = s.Changes + 1, IsChange = true, AskAgain = false, GeneralAsked = false,
                RefusedSha256 = by == DesktopLoopSettle.ByPerson ? s.Document?.Sha256 ?? s.RefusedSha256 ?? "" : s.RefusedSha256,
                Said = DesktopAuthors.Add(s.Said, RequestedChange + (s.Changes + 1).ToString(CultureInfo.InvariantCulture), by),
            }, Incorporate),
            _ => Terminal(cleared, Escalate, "needs_person", "A person needs to decide on this request."),
        };
    }

    // ── Terminal directive ──────────────────────────────────────────────

    public static DesktopStepDirective TerminalDirective(DesktopRequirementsState s) => s.Stage switch
    {
        Complete => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Complete,
            StageId = "complete",
            Document = s.Document,
            Assumed = s.Assumed,
            AssumptionsJson = DesktopAssumptions.Json(s.Assumptions),
            NextWorkflowId = DesktopDebugPolicy.RouteFor(s.CauseUnknown),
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

    public static string RunOutcomeOf(DesktopRequirementsState s) => s.Stage switch
    {
        Complete => "completed",
        Halt => "halted",
        _ => "escalated",
    };

    /// <summary>A short label for the stage, for the client's thread view.</summary>
    public static string StageLabel(string stageId, bool waitingForHuman) => stageId switch
    {
        Assess => "Checking the request",
        Ask => waitingForHuman ? "Waiting for your answers" : "Writing questions",
        Incorporate => "Adding your answers",
        Write => "Writing the requirements",
        Approve => "Waiting for your approval",
        _ => stageId,
    };

    // ── Helpers ─────────────────────────────────────────────────────────

    public static string Serialize(DesktopRequirementsState s) => JsonSerializer.Serialize(s, StateJson);

    public const int CurrentStateVersion = 1;

    public static DesktopRequirementsState Deserialize(string json)
        => WithEarlierRefusals(JsonSerializer.Deserialize<DesktopRequirementsState>(json, StateJson)
                               ?? throw new InvalidOperationException("Empty desktop requirements state."));

    /// <summary>
    /// A state saved before refusals were kept has only who asked for each change. A change nobody is known for counts as the
    /// person's: a question too many, never an approval without them.
    /// </summary>
    private static DesktopRequirementsState WithEarlierRefusals(DesktopRequirementsState s)
    {
        if (s.StateVersion >= CurrentStateVersion) return s;
        s = s with { StateVersion = CurrentStateVersion };
        var orchestrators = s.Said.Count(w => w.By == DesktopLoopSettle.ByOrchestrator && w.What.StartsWith(RequestedChange, StringComparison.Ordinal));
        if (s.Changes <= orchestrators) return s;
        return s with { RefusedSha256 = "", PendingWait = s is { Stage: Approve, PendingWait: { } open } ? open with { PersonOnly = true, AutomaticRound = false } : s.PendingWait };
    }

    private const string RequestedChange = "requested change ";

    /// <summary>Letters and digits (any script), lower-cased, single spaces: two wordings of one question match.</summary>
    public static string QuestionKey(string text)
        => NonWord().Replace(text.ToLowerInvariant(), " ").Trim();

    private static List<DesktopWaitQuestion> NewQuestionsOf(DesktopRequirementsState s, IReadOnlyList<WaitQuestion>? asked)
    {
        var seen = new HashSet<string>(s.AskedKeys, StringComparer.Ordinal);
        var round = s.Rounds + 1;
        var list = new List<DesktopWaitQuestion>();
        foreach (var q in asked ?? Array.Empty<WaitQuestion>())
        {
            if (string.IsNullOrWhiteSpace(q.Text)) continue;
            var key = QuestionKey(q.Text);
            if (key.Length == 0 || !seen.Add(key)) continue;
            var id = string.IsNullOrWhiteSpace(q.Id) ? $"r{round}q{list.Count + 1}" : q.Id!;
            list.Add(new DesktopWaitQuestion(id, q.Text.Trim(), (q.Options ?? new()).Take(MaxOptions).ToList()));
            if (list.Count == MaxQuestions) break;
        }
        return list;
    }

    private static DesktopRequirementsState ClearAnswered(DesktopRequirementsState s)
        => s with
        {
            AnsweredResultCode = s.AnsweredResultCode is { } r && r.StartsWith(s.Stage + "|", StringComparison.Ordinal) ? null : s.AnsweredResultCode,
            SameResultAutoAnswered = s.SameResultAutoAnswered is { } sr && sr.StartsWith(s.Stage + "|", StringComparison.Ordinal) ? null : s.SameResultAutoAnswered,
        };

    private static DesktopRequirementsState Go(DesktopRequirementsState s, string stage) => ClearAnswered(s) with { Stage = stage };

    private static DesktopRequirementsState ToWrite(DesktopRequirementsState s, string reason)
        => ClearAnswered(s) with { Stage = Write, Assumed = true, AssumptionReason = s.AssumptionReason ?? reason };

    private static DesktopRequirementsState Retry(DesktopRequirementsState s, string kind = "step_failed")
    {
        var used = (s.Attempts.TryGetValue(s.Stage, out var a) ? a : 0) + 1;
        var result = $"{s.Stage}|{kind}";
        var same = s.KeepCountsOnAutoRetry && s.AnsweredResultCode == result;
        var next = s with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [s.Stage] = used },
            IsRevision = true,
            LastResultCode = s.KeepCountsOnAutoRetry ? result : s.LastResultCode,
            AnsweredResultCode = same ? result : null,
            SameResultAutoAnswered = s.SameResultAutoAnswered == result ? result : null,
        };
        if (same)
        {
            var personOnly = s.SameResultAutoAnswered == result;
            return AskWait(next, s.Stage, SameResultAfterAnswer,
                $"The {s.Stage} step came back the same right after your answer. Fix what stops it on this computer and continue, or stop?",
                personOnly: personOnly, automaticRound: !personOnly);
        }
        return used <= s.RetryLimit
            ? next
            : AskPerson(next, s.Stage, "step_failed", $"The {s.Stage} step keeps failing. Fix what stops it on this computer and continue, or stop?");
    }

    /// <summary>
    /// Pause for the person: the work is not done and the flow cannot get further by itself.
    /// <c>retry</c> carries on at <paramref name="resumeAt"/> with the counters starting over; only the person stops it.
    /// </summary>
    private static DesktopRequirementsState AskPerson(DesktopRequirementsState s, string resumeAt, string reason, string question)
        => AskWait(s, resumeAt, reason, question);

    private static DesktopRequirementsState AskWait(
        DesktopRequirementsState s, string resumeAt, string reason, string question, bool personOnly = false, bool? automaticRound = null,
        string? originalReason = null)
    {
        var seq = s.WaitSeq + 1;
        return s with
        {
            Stage = resumeAt,
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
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
                PersonOnly = personOnly,
                AutomaticRound = automaticRound,
            },
        };
    }


    /// <param name="unsettled">Nothing new came of the answers so far: the wait also asks how to go on (<see cref="ReasonUnsettled"/>).</param>
    private static DesktopRequirementsState PauseForAnswers(
        DesktopRequirementsState s, IReadOnlyList<DesktopWaitQuestion> questions, bool unsettled = false)
    {
        s = ClearAnswered(s);
        var seq = s.WaitSeq + 1;
        var round = s.Rounds + 1;
        return s with
        {
            Stage = Ask,
            Rounds = round,
            WaitSeq = seq,
            NewQuestions = false,
            OpenQuestions = questions,
            AskedKeys = Keys(s.AskedKeys, questions),
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Ask}-{seq}",
                Kind = "question",
                Purpose = WaitPurposes.Question,
                ReasonCode = unsettled ? ReasonUnsettled : ReasonQuestions,
                AutomaticRound = unsettled ? !s.NeedsPerson && s.Stalls < MaxStalls : null,
                PersonOnly = s.NeedsPerson,
                Question = s.GeneralAsked ? "Tamma can't tell what is still open. Answer, or go ahead with stated assumptions."
                    : unsettled ? "This is still open after the answers so far. Answer it, or go ahead with stated assumptions."
                    : questions.Count == 1
                    ? "Tamma has a question about this request."
                    : $"Tamma has {questions.Count.ToString(CultureInfo.InvariantCulture)} questions about this request.",
                Options = new[]
                {
                    new DesktopWaitOption(ChoiceAnswer, "Answer the questions"),
                    new DesktopWaitOption(ChoiceProceed, "Skip: go ahead and state the assumptions"),
                    new DesktopWaitOption(ChoiceEscalate, "Hand it to a person"),
                },
                Questions = questions,
                TimeoutSeconds = s.WaitTimeoutSeconds,
            },
        };
    }

    /// <summary>The person asked for a change before, or a person was needed and none has answered: then only they approve, whatever changed since.</summary>
    private static bool ApprovalIsThePersons(DesktopRequirementsState s) => s.RefusedSha256 is not null || s.NeedsPerson;

    private static DesktopRequirementsState PauseForApproval(DesktopRequirementsState s)
    {
        s = ClearAnswered(s);
        var seq = s.WaitSeq + 1;
        // A client approves by itself only what names an action: its automation level is about that action.
        var actionKey = ApprovalIsThePersons(s) ? null : ApproveActionKey;
        return s with
        {
            Stage = Approve,
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Approve}-{seq}",
                Kind = "plan_decision",
                Purpose = WaitPurposes.Approval,
                ReasonCode = "requirements_review",
                ActionKey = actionKey,
                Assumed = s.Assumed ? true : null,
                AssumptionReason = s.Assumed ? s.AssumptionReason : null,
                // The list itself is in the wait's own field (DesktopAssumptions.WaitProperty).
                Question = (s.RefusedSha256 is { Length: > 0 } refused && refused == s.Document?.Sha256
                               ? "These are the same requirements as before your change: nothing in them is different. " : "")
                           + "Approve these requirements, or ask for a change." + DesktopAssumptions.ChangesNote(s.Assumptions),
                Options = new[]
                {
                    new DesktopWaitOption(ChoiceApprove, "Approve", ActionKey: actionKey),
                    new DesktopWaitOption(ChoiceChange, "Ask for a change"),
                },
                TimeoutSeconds = s.WaitTimeoutSeconds,
                // Changes have no limit for the person; the Orchestrator's do. Without a number of their own it is MaxRounds.
                AutomaticRound = !ApprovalIsThePersons(s) && s.Changes < (s.MaxChangeRounds ?? s.MaxRounds),
                PersonOnly = ApprovalIsThePersons(s),
            },
        };
    }

    private static DesktopRequirementsState Terminal(DesktopRequirementsState s, string stage, string reason, string message)
        => s with { Stage = stage, ReasonCode = reason, Message = message, LastStage = s.Stage, PendingWait = null };

    private static StepReceipt? Read(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try { return BrainCellWire.Deserialize<StepReceipt>(receiptJson); }
        catch (JsonException) { return null; }
    }

    private static string KindWire(DocumentKind kind)
        => JsonSerializer.Serialize(kind, BrainCellWire.Options).Trim('"');

    /// <summary>The step brief: the prompt to use, the goal and the run's counters. No request text.</summary>
    private static string Brief(DesktopRequirementsState s, string prompt, string goal)
    {
        var sb = new StringBuilder();
        sb.Append("# Requirements: ").Append(s.Stage).Append("\n\n");
        sb.Append("Use the product_owner `").Append(prompt).Append("` prompt on the request this run was started for. ");
        sb.Append(goal).Append('\n');
        if (s.Rounds > 0)
            sb.Append("\nQuestion rounds so far: ").Append(s.Rounds.ToString(CultureInfo.InvariantCulture))
              .Append(s.UntilAnswered ? string.Empty : " of " + s.MaxRounds.ToString(CultureInfo.InvariantCulture))
              .Append(". Use the clarified requirement, not the raw request.\n");
        if (s.Stage == Ask && s.AskedKeys.Count > 0)
            sb.Append(s.UntilAnswered
                ? "\nThe questions already asked, and their answers, are in this thread. Do not ask one again that was answered.\n"
                : "\nThe questions already asked are in this thread. Do not ask them again.\n");
        if (s.Stage == Ask && s.AskAgain)
            sb.Append("\nSomething is still open: the assessment of the request said so, and the last reply asked nothing. ")
              .Append("Turn the open point into a question.\n");
        sb.Append(DesktopAuthors.Section(s.Said)).Append(DesktopAssumptions.Section(s.Assumptions));
        if (s.IsRevision)
        {
            var attempt = s.Attempts.TryGetValue(s.Stage, out var a) ? a : 0;
            sb.Append("\n## Revision ").Append(attempt.ToString(CultureInfo.InvariantCulture))
              .Append("\n\nThe previous attempt did not report what this step needs. Report it.\n");
        }
        return sb.ToString();
    }
}
