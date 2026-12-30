using System.Globalization;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>What a failed verification leads to, and the question about a denied commit (<see cref="DesktopCodingState.ProgressRules"/>).</summary>
public static partial class DesktopCodingPolicy
{
    // Counts in Attempts, so everything that starts the attempts over starts these over too.
    private const string VerifyRounds = "verify_rounds";
    private const string VerifyProblem = "verify:";
    // A problem without a name of its own: only the check that failed is known, so a pass ends it.
    private const string VerifyCheck = VerifyProblem + "check:";
    private const string DebugRoundsBefore = "debug_rounds_before";

    private static bool IsVerifyCount(string key) => key == VerifyRounds || key.StartsWith(VerifyProblem, StringComparison.Ordinal);

    private const string VerifyFailureRule =
        " When something fails, report each problem in review_issues as {\"id\", \"severity\", \"category\"}: id is short and stable "
        + "(letters, digits, _ or -) and names the problem, not the check; a problem you see again keeps its id. Put a short summary of "
        + "the failing command and its output in notes, without secrets: the developer fixes it from that. The full output goes to the run "
        + "folder. Report coding.fail_reason: environment only when the machine or the network failed and not the code (a registry that "
        + "timed out, a full disk, a port in use); it is then run once more as it is.";

    private static string SeenProblems(DesktopCodingState s)
    {
        var ids = s.Attempts.Keys.Where(k => k.StartsWith(VerifyProblem, StringComparison.Ordinal) && !k.StartsWith(VerifyCheck, StringComparison.Ordinal))
            .Select(k => k[VerifyProblem.Length..]).ToList();
        return ids.Count == 0 ? string.Empty : " Problems reported before in this run: " + DesktopReviewProgress.NewestIds(ids) + ".";
    }

    /// <summary>
    /// Where a verification that was not accepted leads; null when it passed, or when nothing failed and only evidence is missing
    /// (that is asked for again). The code goes to the developer with the output, unless the machine failed, for the first time.
    /// </summary>
    private static DesktopCodingState? AfterFailedVerify(DesktopCodingState s, DesktopCodingState next, StepReceipt? receipt, string outcome)
    {
        var checks = receipt?.Coding?.Checks?.Where(c => c.Status == StatusFailed).Select(c => c.Id).Distinct().ToList() ?? new();
        if (receipt?.TestsPassed == false && !checks.Contains("tests")) checks.Add("tests");
        if (receipt?.LintPassed == false && !checks.Contains("lint")) checks.Add("lint");
        if (outcome == WaitForDesktopStepActivity.OutcomeSucceeded && checks.Count == 0
            && (receipt?.TestsPassed == true || EvidenceGaps(Verify, receipt?.Coding).Count > 0))
            return null;

        var output = receipt?.Notes is { Length: > 0 } n ? " What it reported: " + n : string.Empty;
        if (receipt?.Coding?.FailReason == FailEnvironment && !s.VerifyRerun)
            return next with
            {
                VerifyRerun = true,
                IsRevision = true,
                LastNotes = WireText.Shorten("The last run failed on the machine or the network, not on the code. Run the same checks once more." + output, 2_000),
                LastNotesBy = null,
            };

        var named = DesktopReviewSettle.ReadIssues(receipt?.ReviewIssues)?.Select(i => i.Id).Distinct(StringComparer.Ordinal).ToList() ?? new();
        var problems = named.Count > 0 ? named.Select(i => VerifyProblem + i).ToList()
            : checks.Count > 0 ? checks.Select(c => VerifyCheck + c).ToList()
            : new List<string> { VerifyCheck + "unclear" };
        var attempts = new Dictionary<string, int>(s.Attempts);
        foreach (var key in problems.Append(VerifyRounds)) attempts[key] = attempts.GetValueOrDefault(key) + 1;
        // Not a measured failure: a refusal, which can be disputed on the attempt it spent.
        var measured = IsMeasuredFailure(Verify, receipt);
        if (!measured) attempts[Green] = attempts.GetValueOrDefault(Green) + 1;

        var result = $"{Verify}|{Green}|{string.Join(",", problems.OrderBy(p => p, StringComparer.Ordinal))}";
        var counted = next with
        {
            Attempts = attempts,
            VerifyRerun = false,
            LastNotes = WireText.Shorten(VerifyFailedNote
                + (checks.Count > 0 ? $" Failed: {string.Join(", ", checks)}." : string.Empty)
                + (named.Count > 0 ? $" Problems: {string.Join(", ", named)}." : string.Empty) + output, 2_000),
            LastNotesBy = null,
            FailureNotes = measured ? receipt!.Notes is { Length: > 0 } own ? WireText.Shorten(own, 2_000) : VerifyFailedNote : s.FailureNotes,
            LastResultCode = result,
            AnsweredResultCode = s.AnsweredResultCode == result ? result : null,
        };
        if (CanAsk(s) && s.AnsweredResultCode == result)
            return AskPerson(counted, Green, SameResultAfterAnswer,
                $"The {Verify} stage came back the same right after your answer.{LastResult(counted)} What should Tamma do differently?");

        var worst = problems.MaxBy(p => attempts[p])!;
        var fact = attempts[worst] >= s.MaxGreenAttempts
            ? $"Verification failed {attempts[worst].ToString(CultureInfo.InvariantCulture)} times on the same problem ({worst[(worst.StartsWith(VerifyCheck, StringComparison.Ordinal) ? VerifyCheck : VerifyProblem).Length..]})."
            : attempts[VerifyRounds] >= s.MaxReviewRounds
                ? $"Verification failed {attempts[VerifyRounds].ToString(CultureInfo.InvariantCulture)} times without one that passed."
                : null;
        if (!measured && (fact is not null || attempts.GetValueOrDefault(Green) >= s.MaxGreenAttempts))
            // Nothing says what failed, or only the linter did: there is no bug to find.
            return OutOfRefusals(counted, Green, fact is null ? attempts[Green] : attempts[VerifyRounds]);
        return fact is not null ? DebugHandoff(counted with { DebugFact = fact }) : counted with { Stage = Green, IsRevision = true };
    }

    /// <summary>The files changed while the checks ran: nothing failed, so nothing goes to the developer. The checks run again, on a count of their own.</summary>
    private static DesktopCodingState VerifyAgain(DesktopCodingState s, DesktopCodingState next)
    {
        var used = s.Attempts.GetValueOrDefault(DesktopCyclePolicy.ChangedCheckout) + 1;
        next = next with
        {
            Attempts = new Dictionary<string, int>(s.Attempts) { [DesktopCyclePolicy.ChangedCheckout] = used },
            LastResultCode = $"{Verify}|{DesktopCyclePolicy.ChangedCheckout}",
            AnsweredResultCode = null,
            LastNotes = DesktopCyclePolicy.CheckAgainNote,
            LastNotesBy = null,
            IsRevision = true,
        };
        if (used <= MaxVerifyAgain) return next;
        var question = DesktopCyclePolicy.KeepsChangingQuestion(used);
        return CanAsk(s)
            ? AskWait(next, Verify, "step_failed", question, personOnly: true, originalReason: DesktopCyclePolicy.ChangedCheckout)
            : Terminal(next, Escalate, DesktopCyclePolicy.ChangedCheckout, question) with { EndNeedsPerson = true };
    }

    private const int MaxVerifyAgain = 3;

    /// <summary>The tests pass, but they are not the accepted ones: back for repair. A named problem, so a green in between does not start its count over.</summary>
    private static DesktopCodingState VerifiedWithOtherTests(DesktopCodingState s, DesktopCodingState next)
    {
        const string problem = VerifyProblem + "accepted_tests_changed";
        const string result = $"{Verify}|{Green}|{problem}";
        var attempts = new Dictionary<string, int>(s.Attempts);
        foreach (var key in new[] { problem, VerifyRounds, Green }) attempts[key] = attempts.GetValueOrDefault(key) + 1;
        var counted = next with
        {
            Attempts = attempts,
            VerifyRerun = false,
            LastNotes = TestsChangedNote,
            LastNotesBy = null,
            LastResultCode = result,
            AnsweredResultCode = s.AnsweredResultCode == result ? result : null,
        };
        if (CanAsk(s) && s.AnsweredResultCode == result)
            return AskWait(counted, Green, SameResultAfterAnswer,
                $"The {Verify} stage came back the same right after your answer.{LastResult(counted)} What should Tamma do differently?", personOnly: true);
        if (attempts[problem] < s.MaxGreenAttempts && attempts[VerifyRounds] < s.MaxReviewRounds)
            return counted with { Stage = Green, IsRevision = true };
        // How to go on when other tests than the accepted ones stay is the person's to say.
        return AskOrHandUp(counted, Green, "retries_exhausted",
            $"The change was verified with other tests than the accepted ones {attempts[problem].ToString(CultureInfo.InvariantCulture)} times, so it is out of attempts.", personOnly: true);
    }

    /// <summary>
    /// The verification passed: what it and green counted is fixed. A problem with a name keeps its count, since one that
    /// comes back after a pass was not.
    /// </summary>
    private static DesktopCodingState VerifyPassed(DesktopCodingState s)
    {
        var kept = s.Attempts.Where(a => a.Key is not (Green or GreenFailures or VerifyRounds) && !a.Key.StartsWith(VerifyCheck, StringComparison.Ordinal))
            .ToDictionary(a => a.Key, a => a.Value, StringComparer.Ordinal);
        if (s.DebugRounds > 0) kept[DebugRoundsBefore] = s.DebugRounds;
        return s with { VerifyRerun = false, Attempts = kept };
    }

    private static DesktopCodingState DeniedCommitWait(DesktopCodingState s)
        => s with { WaitSeq = s.WaitSeq + 1, PendingWait = DesktopCyclePolicy.DeniedCommit(s.Stage, s.WaitSeq + 1, s.WaitTimeoutSeconds, s.ApprovalChanges, isPart: s.IsChild) };

    private static DesktopCodingState ApproveCommitWait(DesktopCodingState s)
        => s with { WaitSeq = s.WaitSeq + 1, PendingWait = ApprovalChanges.CommitApproval(s.Stage, s.WaitSeq + 1, s.WaitTimeoutSeconds, s.CommitSentBack) };

    private static bool CommitsAt(string stage) => stage is Red or Green or Refactor;

    /// <summary>The person wants a change before the commit: the stage works again, and the counts start over. A disputed refusal is over with it.</summary>
    private static DesktopCodingState ChangeFirst(DesktopCodingState s, PendingHumanWait wait) => s with
    {
        PendingWait = null,
        CommitSentBack = true,
        Rework = new ApprovalRework(wait.WaitId, s.Stage, "commit", wait.ReasonCode == DesktopCyclePolicy.CommitDenied),
        IsRevision = true,
        Attempts = new Dictionary<string, int>(),
        Redesigned = false,
        DebugRounds = 0,
        SelfReviewLoop = null,
        SettleExtraRounds = new Dictionary<string, int>(),
        AlternativeAttempt = false,
        LastResultCode = null,
        AnsweredResultCode = null,
        CommitApproved = false,
        CommitNote = ApprovalChanges.NoteFor("commit"),
        LastNotes = null,
        LastNotesBy = null,
        Said = DesktopAuthors.Add(s.Said, ApprovalChanges.SaidFor("commit"), DesktopLoopSettle.ByPerson),
    };
}
