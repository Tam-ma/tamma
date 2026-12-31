using System.Globalization;
namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// A review→fix loop's memory, kept in a flow's state between rounds: ids, counts and hashes only.
/// </summary>
public sealed record ReviewLoop
{
    /// <summary>Review rounds that sent the work back since the loop started (or since the last direction).</summary>
    public int Rounds { get; init; }

    /// <summary>Rounds in a row that made no progress. 1 = the next fix is the different approach; 2 = stuck.</summary>
    public int Strikes { get; init; }

    /// <summary>The blocking finding ids the last round sent back for fixing.</summary>
    public IReadOnlyList<string> OpenIds { get; init; } = Array.Empty<string>();

    /// <summary>Every blocking finding id any round has raised: the re-check list.</summary>
    public IReadOnlyList<string> SeenIds { get; init; } = Array.Empty<string>();

    /// <summary>The passing-test count at the last round, when the client reported one.</summary>
    public int? TestsTotal { get; init; }

    /// <summary>The change's hash at the last round, when the client reported one.</summary>
    public string? ChangeSha256 { get; init; }

    /// <summary>Why the last round made no progress (<see cref="DesktopReviewProgress"/> reasons), or null.</summary>
    public string? LastReason { get; init; }

    /// <summary>The last round compared the passing-test count (both rounds reported one). False: skipped.</summary>
    public bool TestsCountChecked { get; init; }

    /// <summary>The last round compared the change hash (both rounds reported one). False: skipped.</summary>
    public bool ChangeChecked { get; init; }

    /// <summary>The finding ids that came back unfixed in the last round.</summary>
    public IReadOnlyList<string> Repeated { get; init; } = Array.Empty<string>();
}

/// <summary>What one review round means for the loop.</summary>
public enum ReviewRoundVerdict
{
    /// <summary>The round made progress (or is the first): fix and review again. No round limit applies.</summary>
    Progress,

    /// <summary>The round made no progress for the first time: the next fix is told why and to take a different approach.</summary>
    TryDifferent,

    /// <summary>The different approach made no progress either: the agents are stuck. The Orchestrator decides.</summary>
    Stuck,

    /// <summary>The runaway guard: more rounds than the configured cap, though rounds still progress.</summary>
    CapReached,
}

/// <summary>
/// The progress rule for review→fix loops (desktop-coding self_review, desktop-debug review,
/// desktop-issue-cycle review). Pure.
///
/// <code>
/// a round makes progress when all hold:
///   the blocking findings it was given are gone from the next review (by finding id)
///   the tests are green, with a count at least the one before (when the client reports counts)
///   the change is not the same as before (when the client reports a change hash)
/// no progress: a finding from any earlier round comes back | the tests fail or shrink | the fix changed nothing
///   | the review gave no finding ids (nothing can be tracked)
/// first no-progress round      → TryDifferent: the next fix is told why, and to take another approach
/// no progress again right after → Stuck: the Orchestrator decides (direction or done), else the person
/// more than MaxRounds rounds    → CapReached: a runaway guard, not the normal stop; the same route
/// </code>
/// </summary>
public static class DesktopReviewProgress
{
    private const int MaxListedIdChars = 2_000;

    /// <summary>The ids of the re-check list, the newest first to stay when a brief has no room for all of them.</summary>
    public static string NewestIds(ReviewLoop loop) => NewestIds(loop.SeenIds.ToList());

    public static string NewestIds(IReadOnlyList<string> ids)
    {
        var room = MaxListedIdChars;
        var named = ids.Reverse().TakeWhile(id => (room -= id.Length + 2) >= 0).Reverse().ToList();
        var older = ids.Count - named.Count;
        return string.Join(", ", named) + (older == 0 ? string.Empty : $", and {older.ToString(CultureInfo.InvariantCulture)} older ones from this run's earlier reviews");
    }

    /// <summary>The runaway guard's default: review rounds per stage. Not the normal stop.</summary>
    public const int DefaultMaxRounds = 10;
    public const int MaxMaxRounds = 50;

    public const string FindingRepeated = "finding_repeated";
    public const string TestsRegressed = "tests_regressed";
    public const string NoChange = "no_change";
    public const string NoIds = "no_ids";

    /// <summary>Reason codes for a loop that cannot go on by itself.</summary>
    public const string StuckReason = "stuck";
    public const string RoundCapReason = "round_cap_reached";

    public static int ClampMaxRounds(int maxRounds)
        => maxRounds <= 0 ? DefaultMaxRounds : Math.Clamp(maxRounds, 1, MaxMaxRounds);

    /// <summary>
    /// Judges one review round that sent the work back. <paramref name="blockingIds"/> null means
    /// the review gave no usable finding ids. <paramref name="testsTotal"/> and
    /// <paramref name="changeSha256"/> are this round's own receipt values (null: not reported); each is
    /// checked only when both this round and the last one reported it, otherwise skipped.
    /// </summary>
    public static (ReviewRoundVerdict Verdict, ReviewLoop Loop) Judge(
        ReviewLoop? loop, IReadOnlyList<string>? blockingIds, bool testsGreen, int? testsTotal, string? changeSha256, int maxRounds)
    {
        var prev = loop ?? new ReviewLoop();
        var ids = blockingIds?.Distinct(StringComparer.Ordinal).ToList();
        // A repeat is any id seen in an earlier round, not only the last one: A → B → A → B is stuck.
        var repeated = ids is null ? new List<string>() : ids.Where(id => prev.SeenIds.Contains(id, StringComparer.Ordinal)).ToList();

        var compare = ids is not null && testsGreen && (prev.Rounds > 0 || prev.OpenIds.Count > 0);
        var countChecked = compare && testsTotal is not null && prev.TestsTotal is not null;
        var changeChecked = compare && changeSha256 is not null && prev.ChangeSha256 is not null;
        string? reason = null;
        if (ids is null) reason = NoIds;
        else if (!testsGreen) reason = TestsRegressed;
        else if (prev.Rounds > 0 || prev.OpenIds.Count > 0)
        {
            if (repeated.Count > 0) reason = FindingRepeated;
            else if (testsTotal is { } now && prev.TestsTotal is { } before && now < before) reason = TestsRegressed;
            else if (changeSha256 is not null && prev.ChangeSha256 is not null
                     && string.Equals(changeSha256, prev.ChangeSha256, StringComparison.OrdinalIgnoreCase)) reason = NoChange;
        }

        var strikes = reason is null ? 0 : prev.Strikes + 1;
        var next = prev with
        {
            Rounds = prev.Rounds + 1,
            Strikes = strikes,
            OpenIds = ids ?? prev.OpenIds,
            SeenIds = prev.SeenIds.Concat(ids ?? Enumerable.Empty<string>()).Distinct(StringComparer.Ordinal).ToList(),
            // This round's own values: a round that reports none is not compared with an older one.
            TestsTotal = testsTotal,
            ChangeSha256 = changeSha256,
            LastReason = reason,
            Repeated = repeated,
            TestsCountChecked = countChecked,
            ChangeChecked = changeChecked,
        };

        var verdict = strikes switch
        {
            >= 2 => ReviewRoundVerdict.Stuck,
            1 => ReviewRoundVerdict.TryDifferent,
            _ => ReviewRoundVerdict.Progress,
        };
        if (verdict != ReviewRoundVerdict.Stuck && next.Rounds > ClampMaxRounds(maxRounds))
            verdict = ReviewRoundVerdict.CapReached;
        return (verdict, next);
    }

    /// <summary>After a direction (the Orchestrator's or the person's): the loop goes on with fresh
    /// strikes and a fresh round count. The open ids stay, so the same finding coming back still counts.</summary>
    public static ReviewLoop? AfterDirection(ReviewLoop? loop)
        => loop is null ? null : loop with { Rounds = 0, Strikes = 0, LastReason = null, Repeated = Array.Empty<string>() };

    /// <summary>Plain words for a no-progress reason, for the next brief.</summary>
    public static string Explain(ReviewLoop loop) => loop.LastReason switch
    {
        FindingRepeated => "these findings came back unfixed: " + string.Join(", ", loop.Repeated),
        TestsRegressed => "the tests failed or fewer tests passed than before",
        NoChange => "the fix changed nothing",
        NoIds => "the review gave no finding ids, so progress could not be tracked",
        _ => "the review still rejected it",
    };

    /// <summary>The same for a text that may name only the findings in <paramref name="shown"/>, and at most <paramref name="most"/> of them: the others are counted.</summary>
    public static string ExplainNamed(ReviewLoop loop, IReadOnlyList<SettleIssue> shown, int most = int.MaxValue)
    {
        if (loop.LastReason != FindingRepeated) return Explain(loop);
        var named = loop.Repeated.Where(id => shown.Any(i => i.Id == id)).Take(most).ToList();
        var others = loop.Repeated.Count - named.Count;
        var count = others.ToString(CultureInfo.InvariantCulture);
        if (named.Count == 0) return $"{count} {(others == 1 ? "finding" : "findings")} came back unfixed";
        return Explain(loop with { Repeated = named }) + (others > 0 ? $" and {count} more" : string.Empty);
    }

    /// <summary>The fix brief's instruction for a different approach after a round without progress.</summary>
    public static string DifferentApproachNote(ReviewLoop loop)
        => "The previous fix was rejected: " + Explain(loop) + ". Do not repeat that approach. "
           + "Step back, find why it did not work, and take a different approach.";
}
