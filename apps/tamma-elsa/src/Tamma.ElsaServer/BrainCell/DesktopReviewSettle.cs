using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

// ── Wire ───────────────────────────────────────────────────────────────

/// <summary>One issue a review left open: its id and closed values only (never its text).</summary>
public sealed class ReviewIssueRef
{
    [JsonPropertyName("id")] public string? Id { get; init; }
    [JsonPropertyName("severity")] public string? Severity { get; init; }
    [JsonPropertyName("category")] public string? Category { get; init; }
}

/// <summary>
/// A settle step's answer. The team step reports <c>votes</c>; the Orchestrator step reports
/// <c>decision</c> and <c>reason</c>. A <c>vote</c> key on the Orchestrator's answer makes it invalid.
/// </summary>
public sealed class SettleReceipt
{
    [JsonPropertyName("votes")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<SettleVoteReceipt>? Votes { get; init; }

    [JsonPropertyName("decision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Decision { get; init; }

    /// <summary>On the wire: the reason. After the bridge filter: <c>given</c> or null (the text stays on the computer).</summary>
    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    [JsonPropertyName("vote")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Vote { get; init; }

    /// <summary>
    /// A stuck review loop only (<see cref="ReviewSettle.Trigger"/> set): with <c>revise</c>, the
    /// concrete direction for the next round ("take approach X", "drop finding F as out of scope").
    /// Kept, trimmed to <see cref="DesktopReviewSettle.MaxReasonChars"/>, because the cell writes it
    /// into the next brief, as it does a person's answer. Never put in an event.
    /// </summary>
    [JsonPropertyName("direction")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Direction { get; init; }

    /// <summary>A stuck loop only: the rating of every open finding (<see cref="DesktopFindingRisk"/>).</summary>
    [JsonPropertyName("assessment")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public List<FindingAssessmentReceipt>? Assessment { get; init; }

    /// <summary>A stuck loop only, with <c>tech_debt</c>: how the deferred fix should be done (required).</summary>
    [JsonPropertyName("suggested_fix")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? SuggestedFix { get; init; }

    /// <summary>A stuck loop only, with <c>known_issue</c> or <c>tech_debt</c>: <c>backlog</c> or <c>fix_next</c>.</summary>
    [JsonPropertyName("when")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? When { get; init; }

    /// <summary>A stuck loop only: why this decision (required when it departs from the risk guidance).
    /// Kept as text: it goes on the person card and in the known-issue or tech-debt issue.</summary>
    [JsonPropertyName("rationale")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Rationale { get; init; }
}

/// <summary>
/// A stuck review loop's decision beyond the plain settle: the risk of each open finding, what the
/// guidance recommends, what was chosen and the text that goes to the next brief, the person card
/// and the known-issue or tech-debt issue.
/// </summary>
public sealed record LoopDecision
{
    public IReadOnlyList<FindingAssessment>? Assessment { get; init; }

    /// <summary><c>revise</c> | <c>tech_debt</c> | <c>known_issue</c> from the assessment; null when it is missing.</summary>
    public string? Recommended { get; init; }

    /// <summary><c>backlog</c> | <c>fix_next</c> from the assessment; null when it is missing.</summary>
    public string? RecommendedWhen { get; init; }

    /// <summary>With accept: <c>known_issue</c> or <c>tech_debt</c>.</summary>
    public string? DoneKind { get; init; }

    /// <summary>With accept: <c>backlog</c> or <c>fix_next</c>.</summary>
    public string? When { get; init; }

    public string? Direction { get; init; }

    /// <summary>With revise: the direction is to re-design (desktop-coding) or re-plan (the issue cycle) first.</summary>
    public bool Replan { get; init; }

    public string? SuggestedFix { get; init; }
    public string? Rationale { get; init; }

    /// <summary>A hint for the backlog item: <c>p0</c> … <c>p3</c>, and the worst severity.</summary>
    public string? Priority { get; init; }
    public string? Severity { get; init; }
}

/// <summary>
/// One team member's vote. <c>account</c> and <c>model</c> are what actually answered; the bridge
/// filter replaces them with an opaque <c>identity</c> hash, so names never reach the cell's state.
/// <c>red_flag</c>, <c>objections</c> and <c>decision</c> are kept raw so a bad shape makes only
/// this vote invalid, not the whole receipt.
/// </summary>
public sealed class SettleVoteReceipt
{
    [JsonPropertyName("slot")] public string? Slot { get; init; }

    [JsonPropertyName("account")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Account { get; init; }

    [JsonPropertyName("model")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Model { get; init; }

    [JsonPropertyName("identity")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Identity { get; init; }

    [JsonPropertyName("vote")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Vote { get; init; }

    [JsonPropertyName("reason")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Reason { get; init; }

    [JsonPropertyName("red_flag")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? RedFlag { get; init; }

    [JsonPropertyName("objections")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Objections { get; init; }

    [JsonPropertyName("decision")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public JsonElement? Decision { get; init; }
}

// ── State ──────────────────────────────────────────────────────────────

/// <summary>An open review issue as the cell keeps it: id, severity and category, lower-case tokens.</summary>
public sealed record SettleIssue(string Id, string Severity, string Category);

/// <summary>One seat's vote as recorded: no reason, no account, no model. <c>Voter</c> is shared by seats with one identity.</summary>
public sealed record SettleVote(string Slot, string? Vote, bool Valid, bool RedFlag, IReadOnlyList<string> Objections, int Voter);

/// <summary>
/// One settle of a capped review, carried in the flow's state. Ids, counts and closed values only.
/// </summary>
public sealed record ReviewSettle
{
    public required int Seq { get; init; }

    /// <summary>The stage whose review hit its cap (e.g. <c>root_cause_review</c>).</summary>
    public required string ReviewStage { get; init; }

    /// <summary><c>team</c> | <c>orchestrator</c>, as the flow declares for <see cref="ReviewStage"/>.</summary>
    public required string Mode { get; init; }

    /// <summary>The review's open issues; null when the review reported none or a malformed list (a red flag).</summary>
    public IReadOnlyList<SettleIssue>? Issues { get; init; }

    public IReadOnlyList<string> Slots { get; init; } = Array.Empty<string>();
    public bool ReviseAllowed { get; init; }
    public int ExtraRoundsUsed { get; init; }

    /// <summary>The reviewed document's hash, when the flow has one.</summary>
    public string? DocumentSha256 { get; init; }

    public IReadOnlyList<SettleVote> Votes { get; init; } = Array.Empty<SettleVote>();
    public int Members { get; init; }
    public int ValidVotes { get; init; }
    public int Identities { get; init; }
    public int ValidIdentities { get; init; }
    public bool ReviewRedFlag { get; init; }
    public IReadOnlyList<string> RedFlagSlots { get; init; } = Array.Empty<string>();
    public IReadOnlyList<string> RedFlagIssueIds { get; init; } = Array.Empty<string>();

    /// <summary>Why the Orchestrator decides: <c>orchestrator_red_flag</c> | <c>orchestrator_no_majority</c> | <c>orchestrator</c>.</summary>
    public string? Fallback { get; init; }

    /// <summary><c>majority</c> | <c>orchestrator_red_flag</c> | <c>orchestrator_no_majority</c> | <c>orchestrator</c> | <c>rule</c>.</summary>
    public string? DecidedBy { get; init; }

    /// <summary><c>accept</c> | <c>revise</c> | <c>person</c>.</summary>
    public string? Decision { get; init; }

    public string? ActionKey { get; init; }
    public int? Level { get; init; }

    /// <summary>Set when the settle's accept went ahead: the stricter of the asked and the re-checked action.</summary>
    public string? GoverningActionKey { get; init; }
    public int? GoverningLevel { get; init; }

    /// <summary>
    /// Why a review→fix loop came here instead of a review cap: <c>stuck</c> (the agents are stuck)
    /// or <c>round_cap_reached</c> (the runaway guard). Null for a capped review's settle.
    /// </summary>
    public string? Trigger { get; init; }

    /// <summary>Once the loop's settle is resolved: <c>orchestrator</c> or <c>person</c>.</summary>
    public string? ResolvedBy { get; init; }

    /// <summary>Once resolved: <c>direction</c> (carry on with it), <c>known_issue</c>, <c>tech_debt</c>, <c>cancel</c>
    /// or <c>handed_to_parent</c>.</summary>
    public string? Resolution { get; init; }

    /// <summary>A stuck loop's risk assessment and decision details (null for a capped review).</summary>
    public LoopDecision? Loop { get; init; }

    /// <summary>Automatic answers to a stuck loop's wait that brought no direction, in a row.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public int EmptyAnswers { get; init; }

    /// <summary>The loop was following a direction the person gave: what comes after it is theirs to decide.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool AfterPersonsDirection { get; init; }

    [JsonIgnore] public bool IsDecided => DecidedBy is not null;
}

/// <summary>What an answer to a settle wait leads to.</summary>
public enum SettleOutcome { Accept, Revise, Escalate, AskAgain }

/// <summary>
/// Team settle for a review that hit its round cap while the reviewer still asks for changes
/// (the same model as the Desktop's plan-review settle, tam-ma/tamma-desktop#350 and #352).
/// Pure: no I/O, no clock; the flows call it from their own policies.
///
/// <code>
/// review cap hit, reviewer still asks for changes
///   settle: team         → settle (one vote per member) → tally
///   settle: orchestrator → settle_orchestrator
/// tally: red flag                     → settle_orchestrator (orchestrator_red_flag)
///        fewer than 2 valid identities, a tie or a split → settle_orchestrator (orchestrator_no_majority)
///        strict majority of all identities → its choice (majority)
/// settle_orchestrator: invalid answer → the person (rule)
/// accept / revise → an action_approval wait on review.settle.* at its level; the run's dial
///   decides whether the person is asked. person → an escalation wait.
/// At most <see cref="ExtraRounds"/> extra revision round per review budget.
/// </code>
/// </summary>
public static partial class DesktopReviewSettle
{
    public const string Team = "team";
    public const string Orchestrator = "orchestrator";

    /// <summary>The team step: every member votes.</summary>
    public const string TeamStage = "settle";

    /// <summary>The Orchestrator decides alone (red flag, no majority, or <c>settle: orchestrator</c>).</summary>
    public const string OrchestratorStage = "settle_orchestrator";

    public const int ExtraRounds = 1;
    public const int MaxReviewers = 4;
    public const int MaxIssues = 32;
    public const int MaxObjections = 16;
    public const int MaxReasonChars = 600;
    public const int MaxIdentityChars = 200;

    public const string Accept = "accept";
    public const string Revise = "revise";
    public const string Person = "person";

    public const string ByMajority = "majority";
    public const string ByOrchestratorRedFlag = "orchestrator_red_flag";
    public const string ByOrchestratorNoMajority = "orchestrator_no_majority";
    public const string ByOrchestrator = "orchestrator";
    public const string ByRule = "rule";

    public const string ActionRevise = "review.settle.revise";
    public const string ActionAcceptMinor = "review.settle.accept_minor";
    public const string ActionAcceptMajor = "review.settle.accept_major";
    public const string ActionAcceptProtected = "review.settle.accept_protected";

    /// <summary>The same for a code change. Only an option names these (<see cref="AcceptKeyFor"/>), never the settle or its wait.</summary>
    public const string ActionDiffAcceptMinor = "review.settle.diff.accept_minor";
    public const string ActionDiffAcceptMajor = "review.settle.diff.accept_major";
    public const string ActionDiffAcceptProtected = "review.settle.diff.accept_protected";

    /// <summary>The action levels, matching the Desktop's action matrix.</summary>
    public static readonly IReadOnlyDictionary<string, int> Levels = new Dictionary<string, int>(StringComparer.Ordinal)
    {
        [ActionRevise] = 30,
        [ActionAcceptMinor] = 45,
        [ActionAcceptMajor] = 60,
        [ActionAcceptProtected] = 90,
        [ActionDiffAcceptMinor] = 50,
        [ActionDiffAcceptMajor] = 70,
        [ActionDiffAcceptProtected] = 95,
    };

    public const string EventType = "DOCUMENT.REVIEW.SETTLED";

    /// <summary>Wait reason codes.</summary>
    public const string ReasonApproval = "review_settle";
    public const string ReasonPerson = "review_settle_person";

    public const string ChoiceApprove = "approve";
    public const string ChoiceAccept = "accept";
    public const string ChoiceRevise = "revise";
    public const string ChoiceEscalate = "escalate";

    /// <summary>Only these categories can be waived. Everything else, including <c>other</c>, unknown or missing, is protected.</summary>
    public static readonly IReadOnlySet<string> WaivableCategories = new HashSet<string>(StringComparer.Ordinal)
    {
        "performance", "maintainability", "style", "test", "documentation",
    };

    /// <summary>Severities that do not count as open. Anything else, including unknown, is open.</summary>
    public static readonly IReadOnlySet<string> ClosedSeverities = new HashSet<string>(StringComparer.Ordinal)
    {
        "minor", "nit", "suggestion", "style", "info",
    };

    private static readonly string[] Choices = { Accept, Revise, Person };

    /// <summary>A stuck loop's settle decides between these (and <c>person</c>); <c>accept</c> is not one of them.</summary>
    private static readonly string[] LoopChoices = { Revise, Replan, DesktopFindingRisk.KnownIssue, DesktopFindingRisk.TechDebt, Person };

    /// <summary>A stuck loop's settle: continue with a direction, but re-design / re-plan first.</summary>
    public const string Replan = "replan";

    /// <summary>The settle was decided by the risk guard: a critical finding cannot be accepted by the Orchestrator.</summary>
    public const string ByRiskGuard = "risk_guard";

    [GeneratedRegex("^[A-Za-z0-9_-]{1,32}$")]
    private static partial Regex IssueIdPattern();

    [GeneratedRegex("^[a-z_-]{1,32}$")]
    private static partial Regex TokenPattern();

    [GeneratedRegex("^(orchestrator|author|reviewer-[1-9])$")]
    private static partial Regex SlotPattern();

    [GeneratedRegex("^[0-9a-f]{16}$")]
    private static partial Regex IdentityPattern();

    public static bool IsSettleStage(string stage) => stage is TeamStage or OrchestratorStage;

    /// <summary>
    /// True when a settle step that did not return a usable settle answer has used up its tries
    /// (or repeated after an answer) and should move on without waiting for another settle attempt.
    /// </summary>
    public static bool ExhaustedWithoutAnswer(
        string stage, ReviewSettle? settle, int attemptsAfterThis, int maxAttempts, string? answeredResultCode)
        => IsSettleStage(stage) && settle is not null
           && (answeredResultCode?.StartsWith(stage + "|", StringComparison.Ordinal) == true
               || attemptsAfterThis >= maxAttempts);

    /// <summary>
    /// Advances a settle when its step produced no usable answer: after the team vote the
    /// Orchestrator decides; after the Orchestrator the person decides.
    /// </summary>
    public static ReviewSettle DecideWithoutAnswer(string stage, ReviewSettle settle)
        => stage == TeamStage ? Tally(settle, null)
            : settle.Trigger is not null ? DecideLoop(settle, null)
            : DecideByOrchestrator(settle, null);

    public static int LevelOf(string? actionKey) => actionKey is not null && Levels.TryGetValue(actionKey, out var l) ? l : int.MaxValue;

    /// <summary>The stricter (higher-level) of two actions.</summary>
    public static string Stricter(string a, string b) => LevelOf(b) > LevelOf(a) ? b : a;

    public static bool IsProtectedCategory(string? category)
        => category is null || !WaivableCategories.Contains(category.Trim().ToLowerInvariant());

    public static bool IsOpen(string? severity)
        => severity is null || !ClosedSeverities.Contains(severity.Trim().ToLowerInvariant());

    public static bool IsProtectedOpen(SettleIssue i) => IsOpen(i.Severity) && IsProtectedCategory(i.Category);

    /// <summary>The team's slots: the Orchestrator, the author and each reviewer.</summary>
    public static IReadOnlyList<string> SlotsFor(int reviewers)
    {
        var n = Math.Clamp(reviewers, 1, MaxReviewers);
        var slots = new List<string> { Orchestrator, "author" };
        for (var i = 1; i <= n; i++) slots.Add("reviewer-" + i.ToString(CultureInfo.InvariantCulture));
        return slots;
    }

    // ── Receipts ────────────────────────────────────────────────────────

    /// <summary>
    /// The review's issue list as the cell keeps it, or null when it is missing or malformed
    /// (the caller treats null as a red flag). The bridge already refused out-of-limit values.
    /// </summary>
    public static IReadOnlyList<SettleIssue>? ReadIssues(IReadOnlyList<ReviewIssueRef>? issues)
    {
        if (issues is null || issues.Count > MaxIssues) return null;
        var list = new List<SettleIssue>();
        foreach (var i in issues)
        {
            if (i is null || i.Id is null || !IssueIdPattern().IsMatch(i.Id)) return null;
            var sev = Token(i.Severity);
            var cat = Token(i.Category);
            if (sev is null || cat is null) return null;
            list.Add(new SettleIssue(i.Id, sev, cat));
        }
        return list.Select(x => x.Id).Distinct(StringComparer.Ordinal).Count() == list.Count ? list : null;
    }

    /// <summary>Validates the settle fields of a receipt for the bridge. False: refuse the receipt (400).</summary>
    public static bool IsValidWire(StepReceipt receipt)
    {
        if (receipt.ReviewIssues is { } issues)
        {
            if (issues.Count > MaxIssues) return false;
            if (issues.Any(i => i is null || (i.Id?.Length ?? 0) > 32 || (i.Severity?.Length ?? 0) > 32 || (i.Category?.Length ?? 0) > 32)) return false;
        }
        if (receipt.Settle is not { } st) return true;
        if ((st.Decision?.Length ?? 0) > 32 || (st.Reason?.Length ?? 0) > MaxReasonChars * 4
            || (st.Direction?.Length ?? 0) > MaxReasonChars * 4 || (st.SuggestedFix?.Length ?? 0) > MaxReasonChars * 4
            || (st.Rationale?.Length ?? 0) > MaxReasonChars * 4 || (st.When?.Length ?? 0) > 32) return false;
        if (st.Assessment is { } assessed)
        {
            if (assessed.Count > MaxIssues) return false;
            if (assessed.Any(a => a is null || (a.Id?.Length ?? 0) > 32 || (a.Impact?.Length ?? 0) > 32
                    || (a.Probability?.Length ?? 0) > 32 || (a.Severity?.Length ?? 0) > 32
                    || (a.ImpactReason?.Length ?? 0) > MaxReasonChars * 4 || (a.ProbabilityReason?.Length ?? 0) > MaxReasonChars * 4
                    || (a.SeverityReason?.Length ?? 0) > MaxReasonChars * 4))
                return false;
        }
        if (st.Votes is { } votes)
        {
            if (votes.Count > MaxReviewers + 2) return false;
            foreach (var v in votes)
            {
                if (v is null || v.Slot is null || !SlotPattern().IsMatch(v.Slot)) return false;
                if ((v.Account?.Length ?? 0) > MaxIdentityChars || (v.Model?.Length ?? 0) > MaxIdentityChars) return false;
                if ((v.Vote?.Length ?? 0) > 32 || (v.Reason?.Length ?? 0) > MaxReasonChars * 4) return false;
                if (RawLength(v.RedFlag) > 64 || RawLength(v.Objections) > 2_048 || RawLength(v.Decision) > 256) return false;
            }
            if (votes.Select(v => v.Slot).Distinct(StringComparer.Ordinal).Count() != votes.Count) return false;
        }
        return true;
    }

    /// <summary>
    /// The settle fields as the cell stores them: account and model become an opaque identity
    /// hash, and every reason becomes <c>given</c> (or null). No names and no text.
    /// </summary>
    public static SettleReceipt? Filter(SettleReceipt? st)
    {
        if (st is null) return null;
        return new SettleReceipt
        {
            Decision = ChoiceOrInvalid(st.Decision),
            Reason = Given(st.Reason),
            Direction = Whole(st.Direction),
            SuggestedFix = Whole(st.SuggestedFix),
            Rationale = Text(st.Rationale),
            When = st.When is { } w ? (DesktopFindingRisk.Whens.Contains(w.Trim().ToLowerInvariant()) ? w.Trim().ToLowerInvariant() : Invalid) : null,
            Assessment = st.Assessment?.Select(a => new FindingAssessmentReceipt
            {
                Id = a.Id, Impact = a.Impact?.Trim().ToLowerInvariant(), Probability = a.Probability?.Trim().ToLowerInvariant(),
                Severity = a.Severity?.Trim().ToLowerInvariant(), Workaround = a.Workaround, Detectable = a.Detectable,
                Reversible = a.Reversible, ByDesign = a.ByDesign,
                ImpactReason = Text(a.ImpactReason), ProbabilityReason = Text(a.ProbabilityReason), SeverityReason = Text(a.SeverityReason),
            }).ToList(),
            Vote = st.Vote is { ValueKind: not JsonValueKind.Null } ? JsonSerializer.SerializeToElement(true) : null,
            Votes = st.Votes?.Select(v => new SettleVoteReceipt
            {
                Slot = v.Slot,
                Identity = IdentityOf(v.Account, v.Model),
                Vote = ChoiceOrInvalid(v.Vote),
                Reason = Given(v.Reason),
                RedFlag = v.RedFlag switch
                {
                    null or { ValueKind: JsonValueKind.Null } => null,
                    { ValueKind: JsonValueKind.True } => JsonSerializer.SerializeToElement(true),
                    { ValueKind: JsonValueKind.False } => JsonSerializer.SerializeToElement(false),
                    _ => JsonSerializer.SerializeToElement(Invalid),
                },
                Objections = v.Objections switch
                {
                    null or { ValueKind: JsonValueKind.Null } => null,
                    { ValueKind: JsonValueKind.Array } ob when ob.GetArrayLength() <= MaxObjections
                        && ob.EnumerateArray().All(e => e.ValueKind == JsonValueKind.String && IssueIdPattern().IsMatch(e.GetString() ?? string.Empty))
                        => ob.Clone(),
                    _ => JsonSerializer.SerializeToElement(Invalid),
                },
                Decision = v.Decision is { ValueKind: not JsonValueKind.Null } ? JsonSerializer.SerializeToElement(true) : null,
            }).ToList(),
        };
    }

    private const string Invalid = "invalid";

    /// <summary>A choice, or <c>invalid</c>: no other text is kept.</summary>
    private static string? ChoiceOrInvalid(string? raw)
    {
        if (raw is null) return null;
        var c = raw.Trim().ToLowerInvariant();
        return Choices.Contains(c) || LoopChoices.Contains(c) ? c : Invalid;
    }

    private static readonly Tamma.Activities.Security.ErrorRedactor Redactor = new();

    /// <summary>
    /// Loop-settle text (direction, fix, rationale, a person's answer): redacted the way the cell
    /// redacts error text (keys, tokens, connection strings, internal hosts), then trimmed to
    /// <see cref="MaxReasonChars"/>.
    /// </summary>
    public static string? Text(string? raw, int max = MaxReasonChars)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        var t = Redactor.Redact(raw.Trim()).Trim();
        return t.Length <= max ? t : t[..max];
    }

    /// <summary>What is carried out is kept whole or not at all: a proposal cut short would be approved without its end. White space at its ends is not counted.</summary>
    private static string? Whole(string? raw)
        => WireText.Length((raw ?? string.Empty).Trim()) <= MaxReasonChars && Text(raw, int.MaxValue) is { } text && WireText.Length(text) <= MaxReasonChars ? text : null;

    /// <summary>
    /// The review's issue list as the bridge stores it: the normalized list, or null when it is
    /// missing or malformed (both a red flag). No raw strings are kept.
    /// </summary>
    public static List<ReviewIssueRef>? FilterIssues(IReadOnlyList<ReviewIssueRef>? issues)
        => ReadIssues(issues)?.Select(i => new ReviewIssueRef { Id = i.Id, Severity = i.Severity, Category = i.Category }).ToList();

    /// <summary>An opaque identity for (account, model), compared without case; null when either is missing.</summary>
    public static string? IdentityOf(string? account, string? model)
    {
        if (string.IsNullOrWhiteSpace(account) || string.IsNullOrWhiteSpace(model)) return null;
        var bytes = SHA256.HashData(Encoding.UTF8.GetBytes(account.Trim().ToLowerInvariant() + "\n" + model.Trim().ToLowerInvariant()));
        return Convert.ToHexString(bytes, 0, 8).ToLowerInvariant();
    }

    // ── Begin, tally, decide ────────────────────────────────────────────

    /// <summary>A new settle for <paramref name="reviewStage"/>. Its next stage is <see cref="NextStage"/>.</summary>
    public static ReviewSettle Begin(
        int seq, string reviewStage, string mode, IReadOnlyList<SettleIssue>? issues,
        int reviewers, int extraRoundsUsed, string? documentSha256)
    {
        var slots = mode == Team ? SlotsFor(reviewers) : new[] { Orchestrator };
        var reviewRedFlag = issues is null || issues.Any(IsProtectedOpen);
        return new ReviewSettle
        {
            Seq = seq,
            ReviewStage = reviewStage,
            Mode = mode == Team ? Team : Orchestrator,
            Issues = issues,
            Slots = slots,
            ReviseAllowed = extraRoundsUsed < ExtraRounds,
            ExtraRoundsUsed = extraRoundsUsed,
            DocumentSha256 = documentSha256,
            Members = slots.Count,
            ReviewRedFlag = reviewRedFlag,
            RedFlagIssueIds = (issues ?? Array.Empty<SettleIssue>()).Where(IsProtectedOpen).Select(i => i.Id).ToList(),
            Fallback = mode == Team ? null : ByOrchestrator,
        };
    }

    /// <summary>The stage a settle is waiting on: the team vote, or the Orchestrator.</summary>
    public static string NextStage(ReviewSettle s) => s.Mode == Team && s.Fallback is null ? TeamStage : OrchestratorStage;

    /// <summary>
    /// Counts the team's votes. A red flag, a tie, a split or fewer than 2 valid identities leaves
    /// <see cref="ReviewSettle.Fallback"/> set for the Orchestrator; a strict majority of all
    /// identities decides.
    /// </summary>
    public static ReviewSettle Tally(ReviewSettle s, IReadOnlyList<SettleVoteReceipt>? votes)
    {
        var bySlot = (votes ?? Array.Empty<SettleVoteReceipt>())
            .Where(v => v?.Slot is not null)
            .GroupBy(v => v.Slot!, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);
        // Any issue the review left on the list can be named, including a minor one a member thinks is misgraded.
        var openIds = new HashSet<string>((s.Issues ?? Array.Empty<SettleIssue>()).Select(i => i.Id), StringComparer.Ordinal);

        // Seats with one identity are one voter; a seat with no identity is a voter of its own.
        var voterOf = new Dictionary<string, int>(StringComparer.Ordinal);
        var seats = new List<(string Slot, string? Identity, ReadVote Read)>();
        foreach (var slot in s.Slots)
        {
            bySlot.TryGetValue(slot, out var v);
            var identity = v?.Identity is { } id && IdentityPattern().IsMatch(id) ? id : null;
            var read = v is null || identity is null ? ReadVote.Invalid : Read(v, openIds, s.ReviseAllowed);
            seats.Add((slot, identity, read));
        }
        var next = 0;
        var recorded = new List<SettleVote>();
        foreach (var (slot, identity, read) in seats)
        {
            int voter;
            if (identity is null) voter = ++next;
            else if (!voterOf.TryGetValue(identity, out voter)) voterOf[identity] = voter = ++next;
            recorded.Add(new SettleVote(slot, read.Vote, read.Valid, read.RedFlag, read.Objections, voter));
        }

        var voterVotes = recorded.GroupBy(v => v.Voter)
            .Select(g => g.All(v => v.Valid) && g.Select(v => v.Vote).Distinct(StringComparer.Ordinal).Count() == 1 ? g.First().Vote : null)
            .ToList();
        var identities = voterVotes.Count;
        var validIdentities = voterVotes.Count(v => v is not null);
        var redFlagSlots = recorded.Where(v => v.Valid && v.RedFlag).Select(v => v.Slot).ToList();
        var redFlagIds = s.RedFlagIssueIds
            .Concat(recorded.Where(v => v.Valid && v.RedFlag).SelectMany(v => v.Objections))
            .Distinct(StringComparer.Ordinal).ToList();

        var tallied = s with
        {
            Votes = recorded,
            ValidVotes = recorded.Count(v => v.Valid),
            Identities = identities,
            ValidIdentities = validIdentities,
            RedFlagSlots = redFlagSlots,
            RedFlagIssueIds = redFlagIds,
        };

        if (s.ReviewRedFlag || redFlagSlots.Count > 0) return tallied with { Fallback = ByOrchestratorRedFlag };
        if (validIdentities < 2) return tallied with { Fallback = ByOrchestratorNoMajority };
        var winner = Choices.FirstOrDefault(c => voterVotes.Count(v => v == c) * 2 > identities);
        return winner is null
            ? tallied with { Fallback = ByOrchestratorNoMajority }
            : Decide(tallied, winner, ByMajority);
    }

    /// <summary>
    /// The Orchestrator's answer. Valid: <c>decision</c> accept | revise (when allowed) | person with a
    /// reason, and no <c>vote</c> key. Anything else goes to the person by rule.
    /// </summary>
    public static ReviewSettle DecideByOrchestrator(ReviewSettle s, SettleReceipt? answer)
    {
        var by = s.Fallback ?? ByOrchestrator;
        if (answer is null || answer.Vote is not null || answer.Votes is { Count: > 0 } || answer.Reason is null)
            return Decide(s, Person, ByRule);
        var d = answer.Decision;
        if (d is null || !Choices.Contains(d) || (d == Revise && !s.ReviseAllowed))
            return Decide(s, Person, ByRule);
        return Decide(s, d, by);
    }

    /// <summary>
    /// The Orchestrator's answer for a stuck review loop (<see cref="ReviewSettle.Trigger"/> set).
    /// Valid: a reason and no vote; <c>revise</c> (when allowed) with a direction; <c>known_issue</c>
    /// or <c>tech_debt</c> with every open finding rated, <c>when</c>, and for tech debt a suggested
    /// fix; or <c>person</c>. A decision that departs from the risk guidance needs a rationale.
    /// Anything else goes to the person by rule. Accepting a critical finding goes to the person by
    /// the risk guard, whatever the dial says.
    /// </summary>
    public static ReviewSettle DecideLoop(ReviewSettle s, SettleReceipt? answer)
    {
        var openIds = (s.Issues ?? Array.Empty<SettleIssue>()).Select(i => i.Id).ToList();
        var assessment = s.Issues is null ? null : DesktopFindingRisk.Read(answer?.Assessment, openIds);
        // Never below the reviewer: a reviewer-critical or security finding stays critical (the guard).
        if (assessment is not null) assessment = DesktopFindingRisk.FloorByReviewer(assessment, s.Issues!);
        var loop = new LoopDecision
        {
            Assessment = assessment,
            Recommended = assessment is null ? null : DesktopFindingRisk.Recommend(assessment),
            RecommendedWhen = assessment is null ? null : DesktopFindingRisk.RecommendWhen(assessment),
            Priority = DesktopFindingRisk.PriorityOf(assessment),
            Severity = DesktopFindingRisk.SeverityOf(assessment),
            Direction = answer?.Direction,
            SuggestedFix = answer?.SuggestedFix,
            Rationale = answer?.Rationale,
        };
        var with = s with { Loop = loop };
        var by = s.Fallback ?? ByOrchestrator;
        if (answer is null || answer.Vote is not null || answer.Votes is { Count: > 0 } || answer.Reason is null)
            return Decide(with, Person, ByRule);
        var d = answer.Decision;
        if (d is null || !LoopChoices.Contains(d)) return Decide(with, Person, ByRule);
        if (d == Person) return Decide(with, Person, by);
        var departs = loop.Recommended is { } rec && rec != (d == Replan ? Revise : d);
        if (departs && string.IsNullOrWhiteSpace(answer.Rationale)) return Decide(with, Person, ByRule);
        if (d is Revise or Replan)
            return !s.ReviseAllowed || string.IsNullOrWhiteSpace(answer.Direction)
                ? Decide(with, Person, ByRule)
                : Decide(with with { Loop = loop with { Replan = d == Replan } }, Revise, by);

        // known_issue | tech_debt: done with the open findings. With none open the loop was stuck on
        // failing or shrinking tests or an empty fix: that is not a finding to defer.
        if (assessment is null || s.Issues is not { Count: > 0 }) return Decide(with, Person, ByRule);
        if (assessment.Any(DesktopFindingRisk.IsCritical)) return Decide(with, Person, ByRiskGuard);
        if (answer.When is not (DesktopFindingRisk.WhenBacklog or DesktopFindingRisk.WhenFixNext)) return Decide(with, Person, ByRule);
        if (d == DesktopFindingRisk.TechDebt && string.IsNullOrWhiteSpace(answer.SuggestedFix)) return Decide(with, Person, ByRule);
        return Decide(with with { Loop = loop with { DoneKind = d, When = answer.When } }, Accept, by);
    }

    /// <summary>The action (and level) for a decision: revise 30, accept 45 / 60 / 90 by the open issues.</summary>
    public static string? ActionFor(string decision, IReadOnlyList<SettleIssue>? issues) => decision switch
    {
        Revise => ActionRevise,
        Accept when issues is null || issues.Any(IsProtectedOpen) => ActionAcceptProtected,
        Accept when issues.Any(i => IsOpen(i.Severity)) => ActionAcceptMajor,
        Accept => ActionAcceptMinor,
        _ => null,
    };

    /// <summary>The action of accepting a code change with these issues open.</summary>
    public static string DiffActionFor(IReadOnlyList<SettleIssue>? issues) => ActionFor(Accept, issues) switch
    {
        ActionAcceptMinor => ActionDiffAcceptMinor,
        ActionAcceptMajor => ActionDiffAcceptMajor,
        _ => ActionDiffAcceptProtected,
    };

    /// <summary>A critical or security finding is open, whatever the votes or the dial say.</summary>
    internal static bool OnlyThePersonAccepts(ReviewSettle s)
        => s.DecidedBy == ByRiskGuard || s.Issues?.Any(DesktopFindingRisk.IsCriticalByReviewer) == true;

    /// <summary>The action of accepting what this settle is about: a root cause is a document, tests and fixes are code.</summary>
    private static string? AcceptKeyFor(ReviewSettle s)
        => OnlyThePersonAccepts(s) ? null
            : s.ReviewStage != DesktopDebugPolicy.RootCauseReview ? DiffActionFor(s.Issues)
            : s.Issues is { Count: 0 } ? WaitActions.AcceptDiagnosis
            : ActionFor(Accept, s.Issues)!;

    private static ReviewSettle Decide(ReviewSettle s, string decision, string by)
    {
        // Never accept critical, in every settle (team, Orchestrator, loop): a finding the reviewer
        // rated critical, or a security finding, goes to the person whatever the votes or the dial say.
        if (decision == Accept && s.Issues is { } open && open.Any(DesktopFindingRisk.IsCriticalByReviewer))
            return Decide(s, Person, ByRiskGuard);
        var action = ActionFor(decision, s.Issues);
        return s with
        {
            Decision = decision,
            DecidedBy = by,
            ActionKey = action,
            Level = action is null ? null : Levels[action],
        };
    }

    // ── The wait, and its answer ────────────────────────────────────────

    /// <summary>
    /// The wait for a decided settle: an <c>action_approval</c> on the settle's action (the run's
    /// dial decides whether the person is asked), or an escalation when the person decides.
    /// </summary>
    public static PendingHumanWait WaitFor(ReviewSettle s, string stage, int seq, int timeoutSeconds, string reviewLabel, bool isPart = false)
    {
        var stop = new DesktopWaitOption(ChoiceEscalate, isPart ? DesktopLoopSettle.AbortWholeIssueLabel : "Stop: a person takes over");
        var options = new List<DesktopWaitOption>();
        if (s.Decision == Person)
        {
            options.Add(new DesktopWaitOption(ChoiceAccept, "Accept it with the open issues as follow-ups", ActionKey: AcceptKeyFor(s)));
            if (s.ReviseAllowed) options.Add(new DesktopWaitOption(ChoiceRevise, "One more revision round", ActionKey: ActionRevise));
            options.Add(stop);
            return new PendingHumanWait
            {
                WaitId = $"wait-{stage}-{seq.ToString(CultureInfo.InvariantCulture)}",
                Kind = "escalation",
                Purpose = WaitPurposes.TechnicalStop,
                ReasonCode = ReasonPerson,
                Question = s.DecidedBy == ByRule
                    ? $"The {reviewLabel} ran out of rounds and the reviewer still asks for changes. The settle answer could not be used, so you decide."
                    : $"The {reviewLabel} ran out of rounds and the reviewer still asks for changes. The team asks you to decide.",
                Options = options,
                TimeoutSeconds = timeoutSeconds,
                OriginalReasonCode = ReasonPerson,
            };
        }

        options.Add(new DesktopWaitOption(ChoiceApprove, s.Decision == Revise ? "Go ahead with one more revision round" : "Accept it with the open issues as follow-ups",
            ActionKey: s.Decision == Revise ? ActionRevise : AcceptKeyFor(s)));
        if (s.Decision == Accept && s.ReviseAllowed) options.Add(new DesktopWaitOption(ChoiceRevise, "One more revision round instead", ActionKey: ActionRevise));
        options.Add(stop);
        return new PendingHumanWait
        {
            WaitId = $"wait-{stage}-{seq.ToString(CultureInfo.InvariantCulture)}",
            Kind = "action_approval",
            Purpose = WaitPurposes.TechnicalStop,
            ReasonCode = ReasonApproval,
            ActionKey = s.ActionKey,
            Question = s.Decision == Revise
                ? $"The {reviewLabel} ran out of rounds. The settle ({s.DecidedBy}) chose one more revision round ({s.ActionKey}, level {s.Level?.ToString(CultureInfo.InvariantCulture)})."
                : $"The {reviewLabel} ran out of rounds. The settle ({s.DecidedBy}) chose to accept it with {OpenCount(s).ToString(CultureInfo.InvariantCulture)} open issue(s) as follow-ups ({s.ActionKey}, level {s.Level?.ToString(CultureInfo.InvariantCulture)}).",
            Options = options,
            TimeoutSeconds = timeoutSeconds,
            OriginalReasonCode = ReasonApproval,
        };
    }

    /// <summary>
    /// The answer to a settle wait. An approved accept is checked again: the action is re-derived
    /// from the open issues, and the stricter of the two governs. When the stricter one was not the
    /// one approved, the run asks again on it.
    /// </summary>
    public static (SettleOutcome Outcome, ReviewSettle Settle) Respond(ReviewSettle s, PendingHumanWait wait, string? choice)
    {
        var c = (choice ?? string.Empty).Trim().ToLowerInvariant();
        if (wait.Kind == "action_approval" && c == ChoiceApprove)
        {
            if (s.Decision == Revise && s.ReviseAllowed) return (SettleOutcome.Revise, s);
            if (s.Decision != Accept) return (SettleOutcome.Escalate, s);
            var derived = ActionFor(Accept, s.Issues)!;
            var asked = wait.ActionKey is { } k && Levels.ContainsKey(k) ? k : null;
            if (asked is null)
                return (SettleOutcome.AskAgain, s with { ActionKey = derived, Level = LevelOf(derived), GoverningActionKey = null, GoverningLevel = null });
            var governing = Stricter(asked, derived);
            var next = s with { GoverningActionKey = governing, GoverningLevel = LevelOf(governing) };
            return governing == asked
                ? (SettleOutcome.Accept, next)
                : (SettleOutcome.AskAgain, next with { ActionKey = governing, Level = LevelOf(governing), GoverningActionKey = null, GoverningLevel = null });
        }
        if (wait.Kind == "escalation" && c == ChoiceAccept) return (SettleOutcome.Accept, s);
        if (c == ChoiceRevise && s.ReviseAllowed) return (SettleOutcome.Revise, s);
        return (SettleOutcome.Escalate, s);
    }

    /// <summary>The person sent the work back themselves. Agreeing to a round that was proposed to them is not that.</summary>
    internal static bool SentBackByPerson(string? choice, string by)
        => by == DesktopLoopSettle.ByPerson && string.Equals(choice?.Trim(), ChoiceRevise, StringComparison.OrdinalIgnoreCase);

    // ── The step ────────────────────────────────────────────────────────

    /// <summary>The step for <see cref="TeamStage"/> or <see cref="OrchestratorStage"/>.</summary>
    public static InternalStep StepFor(string flow, string stage, ReviewSettle s, string reviewLabel, byte maxRetries)
    {
        var read = new[] { "read", "grep", "glob" };
        var sb = new StringBuilder();
        sb.Append("# ").Append(flow).Append(": settle the ").Append(reviewLabel).Append("\n\n");
        if (s.Trigger is null)
        {
            sb.Append("The ").Append(reviewLabel).Append(" ran out of review rounds and the reviewer still asks for changes. ");
            sb.Append("Decide whether the work is good enough to go on with the open issues as follow-ups (`accept`), needs one more revision round (`revise`)");
            sb.Append(s.ReviseAllowed ? string.Empty : " — not available: the extra round is used");
            sb.Append(", or needs the person (`person`). Read the review and the reviewed document on this computer.\n\n");
        }
        else
        {
            sb.Append(s.Trigger == DesktopReviewProgress.RoundCapReason
                ? "The " + reviewLabel + " loop reached its runaway guard: many rounds, still progressing, still not approved. "
                : "The agents are stuck on the " + reviewLabel + ": the same problem came back after a different approach. ");
            sb.Append("Read the review, the change and what was tried on this computer.\n\n");
            sb.Append("## First rate every open finding\n\nReport settle.assessment, one per open finding: {\"id\", \"impact\": data_loss | wrong_results | broken_feature | degraded | cosmetic | internal, ");
            sb.Append("\"probability\": common | specific_inputs | rare | theoretical, \"severity\": critical | major | minor | trivial, \"workaround\", \"detectable\", \"reversible\", ");
            sb.Append("\"by_design\" (an accepted limitation), \"impact_reason\", \"probability_reason\", \"severity_reason\" (a short reason each)}. ");
            sb.Append("Impact is who is hit and how badly; probability is how likely real users are to hit it; severity follows from both, a workaround, and whether it can be detected or reversed.\n\n");
            sb.Append("## Then decide by the risk\n\n");
            sb.Append("- High impact (data loss, wrong results, a broken feature) and likely (the common path or specific inputs), or severity critical: `revise` with settle.direction (the approach to take, or which finding to drop as out of scope and why)");
            sb.Append(s.ReviseAllowed ? string.Empty : " — a direction was already given for this stage, so choose `person`");
            sb.Append(". `replan` is the same with the design or plan redone first (settle.direction says how). You cannot accept a critical finding as done; only the person can.\n");
            sb.Append("- Real impact but unlikely, or likely but low impact: `tech_debt`, with settle.suggested_fix (required).\n");
            sb.Append("- Low impact and unlikely, or an accepted limitation by design: `known_issue`.\n");
            sb.Append("With `tech_debt` or `known_issue`, report settle.when: `fix_next` (file it and start its fix as soon as this run is delivered; for major and likely findings) or `backlog` (file it for the tech-debt triage).\n");
            sb.Append("You may depart from this guidance; then settle.rationale must say why. `person` hands the decision to the person.\n\n");
        }
        sb.Append("Open issues (id, severity, category): ");
        sb.Append(s.Issues is null
            ? "the review's issue list is missing or malformed (a red flag)."
            : s.Issues.Count == 0 ? "none." : string.Join(", ", s.Issues.Select(i => $"{i.Id} ({i.Severity}, {i.Category})")) + ".");
        sb.Append("\nProtected categories (an open blocking or major issue in one is a red flag): anything but ")
          .Append(string.Join(", ", WaivableCategories.OrderBy(x => x, StringComparer.Ordinal))).Append(".\n\n");

        List<ExactCall> calls;
        if (stage == TeamStage)
        {
            sb.Append("## Team vote\n\nRun one turn per seat: ").Append(string.Join(", ", s.Slots)).Append(". ");
            sb.Append("The author and each reviewer vote on the account and model of their accepted turn in this run (pinned strictly); ");
            sb.Append("the Orchestrator votes unpinned. Report settle.votes, one per seat: {\"slot\", \"account\", \"model\" (what actually answered), ");
            sb.Append("\"vote\": accept | revise | person, \"reason\", \"red_flag\" (true only for an open issue that must not ship), ");
            sb.Append("\"objections\" (the open issue ids the red flag names, at most ")
              .Append(MaxObjections.ToString(CultureInfo.InvariantCulture)).Append(")}. Change no files.");
            calls = s.Slots.Select(slot => (ExactCall)new ExactCall.ProviderTurn(RoleOf(slot), ModelTier.Frontier, read)).ToList();
        }
        else
        {
            sb.Append("## Orchestrator decision\n\nYou decide alone because ").Append(s.Fallback switch
            {
                ByOrchestratorRedFlag => "there is a red flag",
                ByOrchestratorNoMajority => "the team has no majority",
                _ => "this stage is settled by the Orchestrator",
            }).Append(". ");
            if (s.RedFlagIssueIds.Count > 0) sb.Append("Red-flag issue ids: ").Append(string.Join(", ", s.RedFlagIssueIds)).Append(". ");
            if (s.Votes.Count > 0)
                sb.Append("Team votes (slot: vote, valid, red flag, objections): ")
                  .Append(string.Join("; ", s.Votes.Select(v =>
                      $"{v.Slot}: {v.Vote ?? "none"}, {(v.Valid ? "valid" : "invalid")}, {(v.RedFlag ? "red flag" : "no red flag")}, [{string.Join(", ", v.Objections)}]")))
                  .Append(". The members' reasons are on this computer. ");
            sb.Append(s.Trigger is null
                ? "Report settle.decision (accept | revise | person) and settle.reason. Do not report a vote. Change no files."
                : "Report settle.decision (revise | replan | tech_debt | known_issue | person), settle.reason and settle.rationale. Do not report a vote. Change no files.");
            calls = new List<ExactCall> { new ExactCall.ProviderTurn(BrainRole.Orchestrator, ModelTier.Frontier, read) };
        }

        return new InternalStep
        {
            StageId = stage,
            Role = BrainRole.Orchestrator,
            RecommendedTier = ModelTier.Frontier,
            Brief = sb.ToString(),
            AcceptanceChecks = stage == TeamStage
                ? new List<string> { "settle.votes reported, one per seat, with account and model" }
                : new List<string> { "settle.decision and settle.reason reported" },
            ExactCalls = calls,
            MaxRetries = maxRetries,
        };
    }

    // ── The event ───────────────────────────────────────────────────────

    /// <summary>True when <paramref name="after"/> carries a decision <paramref name="before"/> did not.</summary>
    public static bool JustDecided(ReviewSettle? before, ReviewSettle? after)
        => after is { IsDecided: true } && (before is null || before.Seq != after.Seq || !before.IsDecided);

    /// <summary>True when <paramref name="after"/>'s accept just went ahead.</summary>
    public static bool JustAccepted(ReviewSettle? before, ReviewSettle? after)
        => after?.GoverningActionKey is not null && (before is null || before.Seq != after.Seq || before.GoverningActionKey is null);

    /// <summary><c>DOCUMENT.REVIEW.SETTLED</c>'s data: ids, counts, votes by slot and closed values. No free text.</summary>
    public static Dictionary<string, object?> EventData(string workflowId, ReviewSettle s) => new()
    {
        ["workflowId"] = workflowId,
        ["stage"] = s.ReviewStage,
        ["settleSeq"] = s.Seq,
        ["mode"] = s.Mode,
        ["documentSha256"] = s.DocumentSha256,
        ["decidedBy"] = s.DecidedBy,
        ["decision"] = s.Decision,
        ["actionKey"] = s.ActionKey,
        ["level"] = s.Level,
        ["reviseAllowed"] = s.ReviseAllowed,
        ["extraRoundsUsed"] = s.ExtraRoundsUsed,
        ["extraRoundsAllowed"] = ExtraRounds,
        ["members"] = s.Members,
        ["validVotes"] = s.ValidVotes,
        ["identities"] = s.Identities,
        ["validIdentities"] = s.ValidIdentities,
        ["votes"] = s.Votes.Select(v => new Dictionary<string, object?>
        {
            ["slot"] = v.Slot,
            ["vote"] = v.Vote,
            ["valid"] = v.Valid,
            ["redFlag"] = v.RedFlag,
            ["objections"] = v.Objections.ToList(),
            ["voter"] = v.Voter,
        }).ToList(),
        ["reviewRedFlag"] = s.ReviewRedFlag,
        ["redFlagSlots"] = s.RedFlagSlots.ToList(),
        ["redFlagIssueIds"] = s.RedFlagIssueIds.ToList(),
        ["trigger"] = s.Trigger,
        ["resolvedBy"] = s.ResolvedBy,
        ["resolution"] = s.Resolution,
        ["doneKind"] = s.Loop?.DoneKind,
        ["when"] = s.Loop?.When,
        ["recommended"] = s.Loop?.Recommended,
        ["recommendedWhen"] = s.Loop?.RecommendedWhen,
        ["priority"] = s.Loop?.Priority,
        ["severity"] = s.Loop?.Severity,
        ["assessment"] = s.Loop?.Assessment?.Select(a => new Dictionary<string, object?>
        {
            ["id"] = a.Id,
            ["impact"] = a.Impact,
            ["probability"] = a.Probability,
            ["severity"] = a.Severity,
            ["workaround"] = a.Workaround,
            ["detectable"] = a.Detectable,
            ["reversible"] = a.Reversible,
            ["byDesign"] = a.ByDesign,
            ["impactReason"] = a.ImpactReason,
            ["probabilityReason"] = a.ProbabilityReason,
            ["severityReason"] = a.SeverityReason,
        }).ToList(),
        ["openIssues"] = (s.Issues ?? Array.Empty<SettleIssue>())
            .Select(i => new Dictionary<string, object?> { ["id"] = i.Id, ["severity"] = i.Severity, ["category"] = i.Category })
            .ToList(),
    };

    // ── Helpers ─────────────────────────────────────────────────────────

    private sealed record ReadVote(string? Vote, bool Valid, bool RedFlag, IReadOnlyList<string> Objections)
    {
        public static readonly ReadVote Invalid = new(null, false, false, Array.Empty<string>());
    }

    /// <summary>One vote, read fail-closed. Any bad field makes the vote invalid (it never lowers the bar).</summary>
    private static ReadVote Read(SettleVoteReceipt v, IReadOnlySet<string> openIds, bool reviseAllowed)
    {
        var vote = v.Vote;
        if (v.Decision is not null) return ReadVote.Invalid with { Vote = vote is not null && Choices.Contains(vote) ? vote : null }; // the Orchestrator's form
        if (vote is null || !Choices.Contains(vote) || (vote == Revise && !reviseAllowed) || v.Reason is null)
            return ReadVote.Invalid with { Vote = vote is not null && Choices.Contains(vote) ? vote : null };

        var redFlag = false;
        if (v.RedFlag is { } rf)
        {
            if (rf.ValueKind is JsonValueKind.True) redFlag = true;
            else if (rf.ValueKind is not (JsonValueKind.False or JsonValueKind.Null)) return ReadVote.Invalid with { Vote = vote };
        }

        var objections = new List<string>();
        if (v.Objections is { ValueKind: not JsonValueKind.Null } ob)
        {
            if (ob.ValueKind != JsonValueKind.Array || ob.GetArrayLength() > MaxObjections) return ReadVote.Invalid with { Vote = vote };
            foreach (var e in ob.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.String) return ReadVote.Invalid with { Vote = vote };
                var id = e.GetString();
                if (string.IsNullOrEmpty(id) || !openIds.Contains(id)) return ReadVote.Invalid with { Vote = vote };
                if (!objections.Contains(id, StringComparer.Ordinal)) objections.Add(id);
            }
        }
        if (redFlag && objections.Count == 0) return ReadVote.Invalid with { Vote = vote };
        return new ReadVote(vote, true, redFlag, objections);
    }

    private static BrainRole RoleOf(string slot) => slot switch
    {
        Orchestrator => BrainRole.Orchestrator,
        "author" => BrainRole.Implementer,
        _ => BrainRole.Reviewer,
    };

    private static int OpenCount(ReviewSettle s) => s.Issues?.Count ?? 0;

    private static string? Token(string? raw)
    {
        var t = raw?.Trim().ToLowerInvariant();
        return t is not null && TokenPattern().IsMatch(t) ? t : null;
    }

    private static string? Given(string? reason) => string.IsNullOrWhiteSpace(reason) ? null : "given";

    private static int RawLength(JsonElement? e) => e is { } x ? x.GetRawText().Length : 0;
}
