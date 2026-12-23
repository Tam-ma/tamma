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

    /// <summary><c>round_cap</c> | <c>no_new_questions</c> | <c>user_skipped</c>.</summary>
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

    public string? LastStage { get; init; }
    public string? ReasonCode { get; init; }
    public string? Message { get; init; }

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
        IReadOnlyList<Assumption>? assumptions = null)
        => new()
        {
            Stage = Assess,
            Assumptions = assumptions,
            RetryLimit = Math.Clamp(retryLimit, 0, 10),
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
                + $"Give each question up to {MaxOptions - 1} short suggested answers the user can pick. Do not ask a question that was already asked."
                + DesktopAssumptions.AskRule + " "
                + "Report them as requirements.questions ([{\"text\": \"...\", \"options\": [\"...\"]}]).",
                "1 or more questions reported"),
            Incorporate => (ModelTier.Balanced, "incorporate-answers",
                (s.IsChange
                    ? $"Apply the change the {DesktopAuthors.Name(s.Said.LastOrDefault()?.By)} asked for (kept on this computer) to the clarified requirement."
                    : $"Fold the {DesktopAuthors.Name(s.Said.LastOrDefault()?.By)}'s answers (kept on this computer) into the clarified requirement.")
                + " Report requirements.new_questions = true only when the answers open a real new question that was not asked before."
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

    public static DesktopRequirementsState Advance(DesktopRequirementsState s, string outcome, string? receiptJson)
    {
        if (s.IsTerminal) return s;
        var next = s with { Steps = s.Steps + 1, PendingWait = null, IsRevision = false };

        if (outcome == WaitForDesktopStepActivity.OutcomeExpired)
            return Terminal(next, Halt, "wait_expired", "The step was not finished in time.");
        if (outcome == WaitForDesktopStepActivity.OutcomeBlocked)
            return AskPerson(next, s.Stage, "blocked", $"The {s.Stage} step is blocked. Fix what blocks it on this computer and continue, or stop?");
        if (outcome != WaitForDesktopStepActivity.OutcomeSucceeded)
            return Retry(next);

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
                    VerdictEscalate or VerdictClarify => AfterClarify(next),
                    _ => Retry(next),
                };

            case Ask:
                var fresh = NewQuestionsOf(next, receipt?.Requirements?.Questions);
                return fresh.Count == 0
                    ? ToWrite(next, "no_new_questions")
                    : PauseForAnswers(next, fresh);

            case Incorporate:
                return Go(next with { NewQuestions = receipt?.Requirements?.NewQuestions == true, IsChange = false }, Assess);

            case Write:
                var doc = receipt?.Documents.FirstOrDefault();
                if (doc is null) return Retry(next);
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
        if (s.Rounds >= s.MaxRounds) return ToWrite(s, "round_cap");
        if (s.Rounds > 0 && !s.NewQuestions) return ToWrite(s, "no_new_questions");
        return Go(s, Ask);
    }

    /// <summary>The answer at <c>ask</c> or <c>approve</c>, given by <paramref name="by"/>, or the wait's expiry.</summary>
    public static DesktopRequirementsState ApplyHumanResponse(
        DesktopRequirementsState s, bool timedOut, string? choice, string by = DesktopLoopSettle.ByPerson)
    {
        if (s.IsTerminal) return s;
        var cleared = s with { PendingWait = null };
        if (timedOut)
            return Terminal(cleared, Halt, "wait_expired", "Nobody answered in time.");
        if (s.PendingWait is null)
            return Terminal(cleared, Escalate, "unexpected_response", "The run was not waiting for an answer.");

        var c = (choice ?? string.Empty).Trim().ToLowerInvariant();
        if (c == ChoiceRetry)
            // The person answered a "not done" question: the counters start over and the flow carries on.
            return cleared with { IsRevision = true, Attempts = new Dictionary<string, int>() };
        return (s.Stage, c) switch
        {
            (Ask, ChoiceAnswer) => Go(cleared with
            {
                IsChange = false,
                Said = DesktopAuthors.Add(s.Said, "answers to " + string.Join(", ", s.OpenQuestions.Select(q => q.Id)), by),
            }, Incorporate),
            (Ask, ChoiceProceed) => ToWrite(cleared, "user_skipped"),
            (Approve, ChoiceApprove) => Terminal(cleared, Complete, "approved", "Requirements approved."),
            (Approve, ChoiceChange) => Go(cleared with
            {
                Changes = s.Changes + 1, IsChange = true,
                Said = DesktopAuthors.Add(s.Said, "requested change " + (s.Changes + 1).ToString(CultureInfo.InvariantCulture), by),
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

    public static DesktopRequirementsState Deserialize(string json)
        => JsonSerializer.Deserialize<DesktopRequirementsState>(json, StateJson)
           ?? throw new InvalidOperationException("Empty desktop requirements state.");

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

    private static DesktopRequirementsState Go(DesktopRequirementsState s, string stage) => s with { Stage = stage };

    private static DesktopRequirementsState ToWrite(DesktopRequirementsState s, string reason)
        => s with { Stage = Write, Assumed = true, AssumptionReason = s.AssumptionReason ?? reason };

    private static DesktopRequirementsState Retry(DesktopRequirementsState s)
    {
        var used = (s.Attempts.TryGetValue(s.Stage, out var a) ? a : 0) + 1;
        var next = s with { Attempts = new Dictionary<string, int>(s.Attempts) { [s.Stage] = used }, IsRevision = true };
        return used <= s.RetryLimit
            ? next
            : AskPerson(next, s.Stage, "step_failed", $"The {s.Stage} step keeps failing. Fix what stops it on this computer and continue, or stop?");
    }

    /// <summary>
    /// Pause for the person: the work is not done and the flow cannot get further by itself.
    /// <c>retry</c> carries on at <paramref name="resumeAt"/> with the counters starting over; only the person stops it.
    /// </summary>
    private static DesktopRequirementsState AskPerson(DesktopRequirementsState s, string resumeAt, string reason, string question)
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
                ReasonCode = reason,
                Question = question,
                Options = new[]
                {
                    new DesktopWaitOption(ChoiceRetry, "Continue: I added what is needed on this computer"),
                    new DesktopWaitOption(ChoiceStop, "Stop this work"),
                },
                TimeoutSeconds = s.WaitTimeoutSeconds,
                OriginalReasonCode = reason,
            },
        };
    }


    private static DesktopRequirementsState PauseForAnswers(DesktopRequirementsState s, IReadOnlyList<DesktopWaitQuestion> questions)
    {
        var seq = s.WaitSeq + 1;
        var round = s.Rounds + 1;
        return s with
        {
            Stage = Ask,
            Rounds = round,
            WaitSeq = seq,
            NewQuestions = false,
            OpenQuestions = questions,
            AskedKeys = s.AskedKeys.Concat(questions.Select(q => QuestionKey(q.Text))).ToList(),
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Ask}-{seq}",
                Kind = "question",
                ReasonCode = "clarifying_questions",
                Question = questions.Count == 1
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

    private static DesktopRequirementsState PauseForApproval(DesktopRequirementsState s)
    {
        var seq = s.WaitSeq + 1;
        return s with
        {
            Stage = Approve,
            WaitSeq = seq,
            PendingWait = new PendingHumanWait
            {
                WaitId = $"wait-{Approve}-{seq}",
                Kind = "plan_decision",
                ReasonCode = "requirements_review",
                ActionKey = ApproveActionKey,
                Assumed = s.Assumed ? true : null,
                AssumptionReason = s.Assumed ? s.AssumptionReason : null,
                // The list itself is in the wait's own field (DesktopAssumptions.WaitProperty).
                Question = "Approve these requirements, or ask for a change." + DesktopAssumptions.ChangesNote(s.Assumptions),
                Options = new[]
                {
                    new DesktopWaitOption(ChoiceApprove, "Approve"),
                    new DesktopWaitOption(ChoiceChange, "Ask for a change"),
                },
                TimeoutSeconds = s.WaitTimeoutSeconds,
                // Changes have no limit for the person; the Orchestrator's end where the question rounds do.
                AutomaticRound = s.Changes < s.MaxRounds,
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
              .Append(" of ").Append(s.MaxRounds.ToString(CultureInfo.InvariantCulture))
              .Append(". Use the clarified requirement, not the raw request.\n");
        if (s.Stage == Ask && s.AskedKeys.Count > 0)
            sb.Append("\nThe questions already asked are in this thread. Do not ask them again.\n");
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
