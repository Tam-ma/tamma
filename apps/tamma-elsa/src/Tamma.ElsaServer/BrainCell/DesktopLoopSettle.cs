using System.Globalization;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>What the answer to a stuck loop's wait leads to, for every flow that uses the loop settle.</summary>
public abstract record LoopAnswer
{
    /// <summary>Carry on with <paramref name="Direction"/>; <paramref name="Replan"/>: re-design / re-plan first.</summary>
    public sealed record Continue(ReviewSettle Settle, string Direction, bool Replan, string By) : LoopAnswer;

    /// <summary>Done with the open findings, deferred as a known issue or tech debt. <paramref name="Shown"/>: the ones its question listed, and the only ones an issue names.</summary>
    public sealed record Defer(ReviewSettle Settle, IReadOnlyList<SettleIssue> Shown, string Kind, string When, string By, string? SuggestedFix) : LoopAnswer;

    /// <summary>Ask again (a stricter action to approve, or a direction without text).</summary>
    public sealed record AskAgain(ReviewSettle Settle, string Prefix) : LoopAnswer;

    /// <summary>The run was cancelled at the question; the settle says by whom.</summary>
    public sealed record Cancel(ReviewSettle Settle) : LoopAnswer;
}

/// <summary>
/// The person-facing side of a stuck (or capped) review loop's settle, shared by desktop-coding
/// (self_review) and desktop-issue-cycle (review): the wait, its options and the answer.
/// The decision itself is <see cref="DesktopReviewSettle.DecideLoop"/>. Pure.
/// </summary>
public static class DesktopLoopSettle
{
    public const string ChoiceRetry = "retry";
    public const string ChoiceAbort = "abort";
    /// <summary>The label of an <c>abort</c> option in a part of an issue cycle, where choosing it ends the parent too.</summary>
    public const string AbortWholeIssueLabel = "Stop the whole issue";
    public const string ChoiceKnownIssue = DesktopFindingRisk.KnownIssue;
    public const string ChoiceKnownIssueFixNext = DesktopFindingRisk.KnownIssue + "_" + DesktopFindingRisk.WhenFixNext;
    public const string ChoiceTechDebt = DesktopFindingRisk.TechDebt;
    public const string ChoiceTechDebtFixNext = DesktopFindingRisk.TechDebt + "_" + DesktopFindingRisk.WhenFixNext;

    public const string ByOrchestrator = "orchestrator";
    public const string ByPerson = "person";

    /// <summary>The client did not say who answered. Never treated as the person.</summary>
    public const string ByUnknown = "unknown";

    /// <summary>This many automatic answers in a row that bring nothing new make the question the person's.</summary>
    public const int MaxEmptyAnswers = 2;

    /// <summary>The most of a person's direction that every brief of the loop can carry.</summary>
    public const int MaxPersonsDirectionChars = 4_000;

    /// <summary>The most of a suggested fix that an issue has room for. A longer one is asked for again, never cut.</summary>
    public const int MaxPersonsFixChars = 1_000;

    /// <summary>The person's own words; a longer text says that it was cut.</summary>
    private static string? PersonsWords(string? answer)
        => DesktopReviewSettle.Text(answer, int.MaxValue) is { } words ? DesktopAuthors.Answer(words, ByPerson) : null;

    /// <summary>The direction the loop carries on with, for the reviewer.</summary>
    internal static string DirectionForReview(string? direction, string? by)
        => string.IsNullOrWhiteSpace(direction)
            ? string.Empty
            : IsTammasSentence(direction)
            ? $" The {DesktopAuthors.Name(by)} said to carry on. The work was told: {direction}."
            : $" The work carries on under this direction from the {DesktopAuthors.Name(by)}; judge it by it (a finding it drops as out of scope does not block): \""
              + direction + "\".";

    /// <summary>The same for the steps that do the work; empty when <paramref name="notes"/> have all of it.</summary>
    internal static string DirectionSection(string? direction, string? by, string? notes)
        => string.IsNullOrWhiteSpace(direction) || notes?.Contains(direction, StringComparison.Ordinal) == true
            ? string.Empty
            : $"\n## Direction for this work\n\nFrom the {DesktopAuthors.Name(by)}. Keep to it, except where the person wrote something newer.\n\n{DesktopAuthors.Quote(direction)}\n";

    /// <summary>The longest note that carries <paramref name="direction"/>: it comes on top of what a note may hold.</summary>
    public static int MaxNoteChars(string? direction) => 2_000 + (direction?.Length ?? 0);

    /// <summary>The direction for a person who gave none here: their words may be on their computer, where the next step runs. Tamma's words, not theirs.</summary>
    public const string PersonsWordsAreLocal =
        "Go on. If the person wrote something about it in the thread on this computer, follow that; otherwise try another way than before";

    /// <summary>A direction whose words stay on the computer.</summary>
    public const string DirectionIsLocal = "Follow the answer given for this in the thread on this computer";

    /// <summary>Leading prefix marking a direction-document reference (never allowed as automatic text outside a coding/debug stuck review loop).</summary>
    public const string DirectionDocumentLeadingPrefix = "direction document ";

    /// <summary>Closed wire prefix for a salted direction-document reference (<c>direction document sha256:&lt;64 lowercase hex&gt;</c>).</summary>
    public const string DirectionDocumentPrefix = "direction document sha256:";

    /// <summary>True when <paramref name="answer"/> begins with <see cref="DirectionDocumentLeadingPrefix"/>.</summary>
    public static bool StartsWithDirectionDocumentPrefix(string? answer)
        => answer is not null && answer.StartsWith(DirectionDocumentLeadingPrefix, StringComparison.Ordinal);

    /// <summary>
    /// True ONLY for the exact closed form <c>direction document sha256:&lt;64 lowercase hex&gt;</c>
    /// (no extra whitespace, no uppercase hex, no trailing text).
    /// </summary>
    public static bool IsDirectionDocument(string? answer)
    {
        if (answer is null || answer.Length != DirectionDocumentPrefix.Length + 64)
            return false;
        if (!answer.StartsWith(DirectionDocumentPrefix, StringComparison.Ordinal))
            return false;
        for (var i = DirectionDocumentPrefix.Length; i < answer.Length; i++)
        {
            var c = answer[i];
            if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f')))
                return false;
        }
        return true;
    }

    /// <summary>
    /// True when <paramref name="directive"/> is a stuck (or capped) review loop's settle wait
    /// in <c>desktop-coding</c> or <c>desktop-debug</c> (the cycle never accepts automatic answers here).
    /// </summary>
    public static bool IsLoopDirectionWait(string? workflowId, DesktopStepDirective directive)
        => workflowId is DesktopCodingPolicy.WorkflowId or DesktopDebugPolicy.WorkflowId
           && directive.StageId == DesktopReviewSettle.OrchestratorStage
           && directive.WaitReasonCode is DesktopReviewProgress.StuckReason
               or DesktopReviewProgress.RoundCapReason
               or DesktopReviewSettle.ReasonApproval;

    /// <summary>
    /// Shared direction resolver for <see cref="ChoiceRetry"/> in a coding or debug stuck review loop.
    /// Person answers are NEVER replaced or refused (even if they look like a direction document).
    /// Automatic answers must use exact <c>direction document sha256:&lt;64 lowercase hex&gt;</c>, which maps to
    /// <see cref="DirectionIsLocal"/> without keeping the hash; other non-empty automatic text returns <c>Invalid = true</c>.
    /// </summary>
    public static (string? Direction, bool Invalid) ResolveDirectionAnswer(string? answer, string by)
    {
        if (string.IsNullOrWhiteSpace(answer))
            return (null, false);
        if (by == ByPerson)
            return (PersonsWords(answer), false);
        if (IsDirectionDocument(answer) || string.Equals(answer, DirectionIsLocal, StringComparison.Ordinal))
            return (DirectionIsLocal, false);
        return (null, true);
    }

    /// <summary>What the author said, for the later briefs; null when the direction is Tamma's own sentence.</summary>
    public static string? SaidIn(LoopAnswer.Continue c) => IsTammasSentence(c.Direction) ? null : c.Direction;

    /// <summary>The direction is one of Tamma's sentences, not to be quoted as the author's.</summary>
    public static bool IsTammasSentence(string? direction) => direction is PersonsWordsAreLocal or DirectionIsLocal;

    /// <summary>
    /// The wait for a decided loop settle. continue / replan / known issue / tech debt: an
    /// <c>action_approval</c> at the settle's action, so the run's dial decides whether the
    /// Orchestrator has the authority (the client approves on its own within it). person, the risk
    /// guard, or an unusable answer: an escalation the person answers.
    /// </summary>
    public static PendingHumanWait WaitFor(ReviewSettle settle, string stage, int seq, int timeoutSeconds, string stopMessage, string? tried, string prefix, bool isPart = false, IReadOnlyList<string>? repeated = null)
    {
        var question = About(settle, stopMessage, tried, prefix, repeated);
        var id = $"wait-{stage}-{seq.ToString(CultureInfo.InvariantCulture)}";

        if (settle.Decision != DesktopReviewSettle.Person)
        {
            var (whole, fits) = question.Must(ChoiceOf(settle)).Context(1, " The Orchestrator's reason: \"", settle.Loop?.Rationale, "\".").Build();
            if (fits)
            {
                var options = new List<DesktopWaitOption> { new(DesktopReviewSettle.ChoiceApprove, "Go with the Orchestrator's choice",
                    ActionKey: settle.Decision != DesktopReviewSettle.Revise ? AcceptKeyOf(settle) : DesktopReviewSettle.ActionRevise) };
                options.AddRange(PersonOptions(settle, isPart));
                return Marked(new PendingHumanWait
                {
                    WaitId = id,
                    Kind = "action_approval",
                    Purpose = WaitPurposes.TechnicalStop,
                    ReasonCode = DesktopReviewSettle.ReasonApproval,
                    ActionKey = settle.ActionKey,
                    Question = whole,
                    Options = options,
                    TimeoutSeconds = timeoutSeconds,
                    OriginalReasonCode = settle.Trigger,
                    AutomaticRound = HasAutomaticRound(settle),
                }, IsPersonOnly(settle));
            }
            // Nobody can approve what they cannot read whole.
            question = About(settle, stopMessage, tried, prefix, repeated);
        }

        var unreadable = settle.Decision != DesktopReviewSettle.Person;
        return Marked(new PendingHumanWait
        {
            WaitId = id,
            Kind = "escalation",
            Purpose = WaitPurposes.TechnicalStop,
            ReasonCode = settle.Trigger,
            Question = question.Must(" " + (unreadable ? "The Orchestrator made a proposal that is too long to show here, so it is yours to say how to go on." : WhyPerson(settle)))
                .Context(1, " The Orchestrator's reason: \"", unreadable ? null : settle.Loop?.Rationale, "\".")
                .Must(" Give the agents a direction, record it as a known issue, or defer it as tech debt?").Build().Text,
            Options = PersonOptions(settle, isPart),
            TimeoutSeconds = timeoutSeconds,
            OriginalReasonCode = settle.Trigger,
            AutomaticRound = HasAutomaticRound(settle),
        }, unreadable || IsPersonOnly(settle));
    }

    private static PendingHumanWait Marked(PendingHumanWait wait, bool personOnly) => personOnly ? wait.ForThePerson() : wait;

    /// <summary>What the loop stands at. The findings are the last to be shortened.</summary>
    private static QuestionText About(ReviewSettle settle, string stopMessage, string? tried, string prefix, IReadOnlyList<string>? repeated)
    {
        var loop = settle.Loop;
        var text = new QuestionText();
        // The findings are listed below, so their names in the message make room first.
        var ids = repeated is { Count: > 0 } ? string.Join(", ", repeated) : null;
        var at = ids is null ? -1 : stopMessage.IndexOf(ids, StringComparison.Ordinal);
        text = at < 0 ? text.Must(prefix + stopMessage)
            : text.Must(prefix + stopMessage[..at]).List(2, string.Empty, repeated!, ", ", string.Empty).Must(stopMessage[(at + ids!.Length)..]);
        text = settle.Issues is not { Count: > 0 } issues
            ? text.Must(settle.Issues is null ? " The review gave no finding ids." : " Open findings: none.")
            : text.List(4, FindingsLead, FindingEntries(issues), ", ", ".");
        text = loop?.Assessment is { Count: > 0 } assessed
            ? text.List(3, " Risk: ", assessed.Select(DesktopFindingRisk.Describe).ToList(), "; ", ".")
                .Must($" Recommended: {OptionLabel(loop.Recommended)}, {loop.RecommendedWhen ?? DesktopFindingRisk.WhenBacklog}.")
            : text.Must(" The findings were not rated.");
        return text.Context(2, string.Empty, tried, string.Empty);
    }

    private const string FindingsLead = " Open findings: ";

    private static List<string> FindingEntries(IReadOnlyList<SettleIssue> issues) => issues.Select(i => $"{i.Id} ({i.Severity}, {i.Category})").ToList();

    /// <summary>The findings that this question named. A long list may have been cut to its first ones, or to their number.</summary>
    private static IReadOnlyList<SettleIssue> ShownIssues(ReviewSettle settle, PendingHumanWait wait)
        => settle.Issues is { Count: > 0 } issues
            ? issues.Take(QuestionText.ShownIn(wait.Question, FindingsLead, FindingEntries(issues), ", ", ".")).ToList()
            : Array.Empty<SettleIssue>();

    /// <summary>What the person is asked to approve, always whole, and why.</summary>
    private static string ChoiceOf(ReviewSettle settle)
    {
        var loop = settle.Loop;
        return (settle.Decision == DesktopReviewSettle.Revise
                ? $" The Orchestrator chose to {(loop?.Replan == true ? "re-plan" : "carry on")} with a direction: \"{loop?.Direction}\""
                : $" The Orchestrator chose to {OptionLabel(loop?.DoneKind)} ({loop?.When})"
                  + (loop?.DoneKind == DesktopFindingRisk.TechDebt ? $", suggested fix: \"{loop.SuggestedFix}\"" : string.Empty))
            + $" ({settle.ActionKey}, level {settle.Level?.ToString(CultureInfo.InvariantCulture)}).";
    }

    /// <summary>The Orchestrator had nothing new to say, or the loop was following the person's direction: nothing here is for it any more.</summary>
    private static bool IsPersonOnly(ReviewSettle settle) => settle.AfterPersonsDirection || settle.EmptyAnswers >= MaxEmptyAnswers;

    /// <summary>The action of a round with a new direction; none when only the person may start it.</summary>
    private static string? DirectionKeyOf(ReviewSettle settle)
        => HasAutomaticRound(settle) ? DesktopReviewSettle.ActionRevise : null;

    /// <summary>The action of being done with the open findings; none when only the person may accept them.</summary>
    private static string? AcceptKeyOf(ReviewSettle settle)
        => IsPersonOnly(settle) || DesktopReviewSettle.OnlyThePersonAccepts(settle) ? null : DesktopReviewSettle.DiffActionFor(settle.Issues);

    /// <summary>One extra round for a stuck loop goes without the person. Past the round cap, after that round, and when the Orchestrator has no direction, it takes the person.</summary>
    private static bool HasAutomaticRound(ReviewSettle settle)
        => settle.Trigger == DesktopReviewProgress.StuckReason && settle.ReviseAllowed && !IsPersonOnly(settle);

    /// <summary>
    /// True when <paramref name="wait"/> is this loop settle's own wait (<see cref="WaitFor"/>), not
    /// another question asked at the settle stage (a blocked settle step asks the usual question,
    /// whose retry runs the settle step again).
    /// </summary>
    public static bool IsLoopWait(ReviewSettle settle, PendingHumanWait wait)
        => settle.Trigger is { } trigger
           && (wait.ReasonCode == trigger
               || (wait.ReasonCode == DesktopReviewSettle.ReasonApproval && wait.OriginalReasonCode == trigger));

    /// <summary>The answer to a loop settle's wait, given by <paramref name="by"/>. An approved choice stays the Orchestrator's.</summary>
    /// <param name="requireDirectionDocument">When true (coding and debug), non-empty automatic <c>retry</c> answers must use the closed direction-document hash form.</param>
    public static LoopAnswer Answer(
        ReviewSettle settle, PendingHumanWait wait, string? choice, string? answer, string by = ByPerson, bool requireDirectionDocument = false)
    {
        var c = (choice ?? string.Empty).Trim().ToLowerInvariant();
        switch (c)
        {
            case DesktopReviewSettle.ChoiceApprove when wait.Kind == "action_approval":
            {
                var (outcome, updated) = DesktopReviewSettle.Respond(settle, wait, c);
                return outcome switch
                {
                    SettleOutcome.Accept when updated.Loop?.DoneKind is { } kind
                        => new LoopAnswer.Defer(Shown(updated, wait), ShownIssues(updated, wait), kind, updated.Loop.When ?? DesktopFindingRisk.WhenBacklog, ByOrchestrator, ShownFix(updated, wait)),
                    SettleOutcome.Revise when !string.IsNullOrWhiteSpace(updated.Loop?.Direction)
                        => new LoopAnswer.Continue(updated, updated.Loop!.Direction!, updated.Loop.Replan, ByOrchestrator),
                    SettleOutcome.AskAgain => new LoopAnswer.AskAgain(updated, string.Empty),
                    _ => new LoopAnswer.AskAgain(updated with { Decision = DesktopReviewSettle.Person }, string.Empty),
                };
            }
            case ChoiceRetry when requireDirectionDocument:
            {
                var (direction, invalid) = ResolveDirectionAnswer(answer, by);
                if (direction is not null)
                    return new LoopAnswer.Continue(settle, direction, Replan: false, by);
                if (by == ByPerson)
                    return new LoopAnswer.Continue(settle, PersonsWordsAreLocal, Replan: false, by);
                if (invalid)
                    return new LoopAnswer.AskAgain(settle, "An automatic direction must use the direction document hash form. ");
                return new LoopAnswer.AskAgain(settle with { EmptyAnswers = settle.EmptyAnswers + 1 }, "A direction needs text: write it as the answer. ");
            }
            case ChoiceRetry when (by == ByPerson ? PersonsWords(answer) : DesktopReviewSettle.Text(answer)) is { } direction:
                return new LoopAnswer.Continue(settle, direction, Replan: false, by);
            case ChoiceRetry when by == ByPerson:
                return new LoopAnswer.Continue(settle, PersonsWordsAreLocal, Replan: false, by);
            case ChoiceRetry:
                return new LoopAnswer.AskAgain(settle with { EmptyAnswers = settle.EmptyAnswers + 1 }, "A direction needs text: write it as the answer. ");
            case ChoiceKnownIssue or ChoiceKnownIssueFixNext or ChoiceTechDebt or ChoiceTechDebtFixNext
                when by == ByPerson && FixLength(answer) is var length && length > MaxPersonsFixChars:
                return new LoopAnswer.AskAgain(settle, string.Create(CultureInfo.InvariantCulture,
                    $"The suggested fix has {length:N0} characters and an issue takes {MaxPersonsFixChars:N0}: shorten it. Nothing was filed. "));
            case ChoiceKnownIssue or ChoiceKnownIssueFixNext or ChoiceTechDebt or ChoiceTechDebtFixNext:
                return new LoopAnswer.Defer(Shown(settle, wait), ShownIssues(settle, wait),
                    c.StartsWith(DesktopFindingRisk.TechDebt, StringComparison.Ordinal) ? DesktopFindingRisk.TechDebt : DesktopFindingRisk.KnownIssue,
                    c.EndsWith(DesktopFindingRisk.WhenFixNext, StringComparison.Ordinal) ? DesktopFindingRisk.WhenFixNext : DesktopFindingRisk.WhenBacklog,
                    by, (by == ByPerson ? PersonsWords(answer) : null) ?? ShownFix(settle, wait));
            case ChoiceAbort:
                return new LoopAnswer.Cancel(settle with { ResolvedBy = by, Resolution = "cancel" });
            default:
                // Only an explicit abort cancels. A typo, an empty answer or an option this card does
                // not offer (approve on a person card) asks again; nothing is decided for the person.
                return new LoopAnswer.AskAgain(settle,
                    c.Length == 0
                        ? "No option was chosen. "
                        : $"\"{DesktopReviewSettle.Text(c, 40)}\" is not one of the options. ");
        }
    }

    /// <summary>The settle as the issue tells of it: the Orchestrator's reason and its notes on the risks only where this question showed them whole. The ratings are closed values and stay.</summary>
    private static ReviewSettle Shown(ReviewSettle settle, PendingHumanWait wait)
        => settle.Loop is not { } loop ? settle : settle with
        {
            Loop = loop with
            {
                Rationale = loop.Rationale is { Length: > 0 } why && wait.Question.Contains($"\"{why}\"", StringComparison.Ordinal) ? why : null,
                Assessment = loop.Assessment?.Select(a => wait.Question.Contains(DesktopFindingRisk.Describe(a), StringComparison.Ordinal) ? a
                    : a with { ImpactReason = string.Empty, ProbabilityReason = string.Empty, SeverityReason = string.Empty }).ToList(),
            },
        };

    /// <summary>The Orchestrator's fix, when this question showed it. One that nobody was shown goes nowhere, not into an issue either. Every deferral takes it from here.</summary>
    private static string? ShownFix(ReviewSettle settle, PendingHumanWait wait)
        => wait.Kind == "action_approval" && settle.Loop is { DoneKind: DesktopFindingRisk.TechDebt } loop ? loop.SuggestedFix : null;

    /// <summary>The length of a fix as the person wrote it, without white space at its ends, or as it goes out when that is longer.</summary>
    private static int FixLength(string? answer)
        => string.IsNullOrWhiteSpace(answer) ? 0
            : Math.Max(WireText.Length(answer.Trim()), WireText.Length(DesktopReviewSettle.Text(answer, int.MaxValue) ?? string.Empty));

    /// <summary>The settle as resolved by a direction.</summary>
    public static ReviewSettle Resolved(LoopAnswer.Continue c) => c.Settle with { ResolvedBy = c.By, Resolution = c.Replan ? "replan" : "direction" };

    /// <summary>The settle as resolved by a deferral.</summary>
    public static ReviewSettle Resolved(LoopAnswer.Defer d)
        => d.Settle with
        {
            ResolvedBy = d.By,
            Resolution = d.Kind,
            Loop = (d.Settle.Loop ?? new LoopDecision()) with { DoneKind = d.Kind, When = d.When, SuggestedFix = d.SuggestedFix },
        };

    public static string WhyPerson(ReviewSettle settle) => settle.DecidedBy switch
    {
        DesktopReviewSettle.ByRiskGuard => "A finding is critical, so only a person can accept the work as done.",
        DesktopReviewSettle.ByRule => "The Orchestrator's answer could not be used, so a person decides.",
        _ => "The Orchestrator asks a person to decide.",
    };

    public static string OptionLabel(string? option) => option switch
    {
        DesktopReviewSettle.Revise => "continue with a direction",
        DesktopFindingRisk.TechDebt => "defer as tech debt",
        DesktopFindingRisk.KnownIssue => "record as a known issue",
        _ => "no recommendation",
    };

    /// <summary>The person's four choices (continue, known issue, tech debt, cancel), the recommended one first;
    /// known issue and tech debt each with "backlog" and "fix next".</summary>
    private static List<DesktopWaitOption> PersonOptions(ReviewSettle settle, bool isPart = false)
    {
        var recommended = settle.Loop?.Recommended;
        var accept = AcceptKeyOf(settle);
        var next = settle.Loop?.RecommendedWhen == DesktopFindingRisk.WhenFixNext;
        var groups = new Dictionary<string, List<DesktopWaitOption>>(StringComparer.Ordinal)
        {
            [DesktopReviewSettle.Revise] = new() { new(ChoiceRetry, "Continue with my direction (write it as the answer)", ActionKey: DirectionKeyOf(settle)) },
            [DesktopFindingRisk.TechDebt] = Pair(
                new(ChoiceTechDebt, "Done, defer as tech debt (backlog)", ActionKey: accept),
                new(ChoiceTechDebtFixNext, "Done, defer as tech debt and fix it next", ActionKey: accept), next),
            [DesktopFindingRisk.KnownIssue] = Pair(
                new(ChoiceKnownIssue, "Done with a known issue (backlog)", ActionKey: accept),
                new(ChoiceKnownIssueFixNext, "Done with a known issue and fix it next", ActionKey: accept), next),
        };
        var order = new[] { recommended ?? DesktopReviewSettle.Revise, DesktopReviewSettle.Revise, DesktopFindingRisk.TechDebt, DesktopFindingRisk.KnownIssue }
            .Distinct(StringComparer.Ordinal);
        var options = order.Where(groups.ContainsKey).SelectMany(k => groups[k]).ToList();
        options.Add(new DesktopWaitOption(ChoiceAbort, isPart ? AbortWholeIssueLabel : "Cancel the run"));
        return options;

        static List<DesktopWaitOption> Pair(DesktopWaitOption backlog, DesktopWaitOption fixNext, bool fixNextFirst)
            => fixNextFirst ? new() { fixNext, backlog } : new() { backlog, fixNext };
    }
}
