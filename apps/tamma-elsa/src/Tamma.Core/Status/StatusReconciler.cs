namespace Tamma.Core.Status;

/// <summary>
/// D15-26 step 3 (<c>reconcile</c>) and the computed done check of step 4 (port of Desktop's
/// <c>reconcile_sources</c> / <c>verify_claims_backed_by_gather</c>). Pure and deterministic:
/// no model judges whether a claim is backed.
/// </summary>
public static class StatusReconciler
{
    /// <summary>
    /// Precedence: (1) a live source ALWAYS wins over docs / PR bodies; (2) within a tier the
    /// newest record wins (time, then sequence within one source); (3) whenever a doc / PR body
    /// disagrees with the winning live source for the same entity it is emitted in
    /// <see cref="ReconciledStatus.StaleItems"/> for fix-stale.
    /// </summary>
    public static ReconciledStatus Reconcile(IEnumerable<GatheredSource> sources, IEnumerable<string> sourcesChecked)
    {
        ArgumentNullException.ThrowIfNull(sources);
        var byEntity = new SortedDictionary<string, List<GatheredSource>>(StringComparer.Ordinal);
        foreach (var s in sources)
        {
            if (!byEntity.TryGetValue(s.EntityKey, out var list))
                byEntity[s.EntityKey] = list = [];
            list.Add(s);
        }

        var claims = new List<StatusClaim>();
        var stale = new List<StaleSourceFinding>();

        foreach (var (entityKey, items) in byEntity)
        {
            // Live beats docs; then the newest record wins. Time decides across sources (a run row
            // and its events); the sequence breaks ties within one source. OrderBy is stable.
            var group = items.OrderBy(x => x, WinnerOrder.Instance).ToList();
            var winner = group[0];

            // A run's newer event moves its state on, but an event carries no title and does not
            // say who a wait is on: those stay the run row's.
            var row = winner.Kind == LiveSourceKind.EventStore
                ? group.FirstOrDefault(s => s.Kind == LiveSourceKind.WorkflowRuns && s.Tier == SourceTier.Live)
                : null;
            var title = row?.Title ?? winner.Title;
            var winnerWaitingOn = row is not null ? row.WaitingOn : winner.WaitingOn;

            // Flag any doc / PR body that disagrees with a live winner.
            if (winner.Tier == SourceTier.Live)
            {
                foreach (var candidate in group.Skip(1))
                {
                    if (candidate.Tier == SourceTier.DocOrPrBody && !StatesAgree(winner.State, candidate.State))
                    {
                        stale.Add(new StaleSourceFinding(
                            EntityKey: entityKey,
                            StaleSourceId: candidate.SourceId,
                            StaleLink: candidate.Link,
                            StaleClaim: $"{candidate.Title}: {candidate.Summary} ({candidate.State})",
                            LiveSourceId: winner.SourceId,
                            LiveLink: winner.Link,
                            LiveState: winner.State,
                            SuggestedAction:
                                $"Update or flag {candidate.Link} (currently says '{candidate.State}'; live source {winner.Link} reports '{winner.State}')"));
                    }
                }
            }

            // Cancelled or superseded work is not status: it is left out, not filed as next.
            if (StateToBucket(winner.State) is not { } bucket)
                continue;

            var statement = string.IsNullOrEmpty(winner.Summary)
                ? $"{title} — {winner.State}"
                : $"{title} — {winner.State} ({winner.Summary})";
            claims.Add(new StatusClaim
            {
                Bucket = bucket,
                EntityKey = entityKey,
                Statement = statement,
                WaitingOn = bucket == ClaimBucket.Waiting ? winnerWaitingOn ?? "not recorded" : null,
                SourceId = winner.SourceId,
                SourceLink = winner.Link,
                State = winner.State,
            });
        }

        return new ReconciledStatus
        {
            Claims = claims,
            StaleItems = stale,
            SourcesChecked = sourcesChecked.ToList(),
        };
    }

    /// <summary>Winner first: live tier, newest time, run row over its event at the same time, newest sequence.</summary>
    private sealed class WinnerOrder : IComparer<GatheredSource>
    {
        public static readonly WinnerOrder Instance = new();

        public int Compare(GatheredSource? a, GatheredSource? b)
        {
            if (ReferenceEquals(a, b)) return 0;
            if (a is null) return 1;
            if (b is null) return -1;

            var c = b.Tier.CompareTo(a.Tier);
            if (c != 0) return c;
            c = b.RecordedAt.CompareTo(a.RecordedAt);
            if (c != 0) return c;
            // At the same time the run row wins over its event (the row has the detail); sequence
            // numbers only order records of one source.
            c = IsRow(b).CompareTo(IsRow(a));
            if (c != 0) return c;
            if (a.Kind == b.Kind)
            {
                c = b.Seq.CompareTo(a.Seq);
                if (c != 0) return c;
            }
            return string.CompareOrdinal(a.SourceId, b.SourceId);
        }

        private static bool IsRow(GatheredSource s) => s.Kind == LiveSourceKind.WorkflowRuns;
    }

    internal static bool StatesAgree(string live, string stale)
    {
        static string Norm(string s) => s.Trim().ToLowerInvariant().Replace('-', '_').Replace(' ', '_');
        var a = Norm(live);
        var b = Norm(stale);
        if (a == b) return true;

        static bool DoneLike(string x) => x is "done" or "completed" or "decided" or "approved" or "resolved" or "merged";
        static bool WaitLike(string x) =>
            x is "pending" or "waiting" or "awaiting_approval" or "awaiting_owner_approval" or "escalated" or "open";
        return (DoneLike(a) && DoneLike(b)) || (WaitLike(a) && WaitLike(b));
    }

    /// <summary>
    /// The answer bucket for a recorded state; <c>null</c> for work that no longer counts
    /// (cancelled, superseded, expired). An unknown state is shown under Other, never guessed
    /// into Next.
    /// </summary>
    public static ClaimBucket? StateToBucket(string state) => state.Trim().ToLowerInvariant() switch
    {
        "done" or "completed" or "decided" or "approved" or "resolved" or "merged" or "dry_run_completed" => ClaimBucket.Done,
        "waiting" or "pending" or "escalated" or "blocked" or "failed" or "rejected" or "needs_you"
            or "awaiting_approval" or "awaiting_owner_approval" => ClaimBucket.Waiting,
        "running" or "working" or "in_progress" or "queued" or "started" or "todo" or "planned" or "open" => ClaimBucket.Next,
        "cancelled" or "canceled" or "superseded" or "expired" or "dismissed" => null,
        _ => ClaimBucket.Other,
    };

    /// <summary>
    /// The computed done check (NOT model-judged): EVERY claim must reference a source id actually
    /// read in gather during <paramref name="currentRunId"/>, with a non-empty link. Any unsourced
    /// or cross-run claim fails the check.
    /// </summary>
    public static ComputedClaimCheck VerifyClaims(
        string currentRunId,
        IEnumerable<StatusClaim> claims,
        IEnumerable<GatheredSource> gathered)
    {
        var valid = gathered
            .Where(g => g.ReadInRunId == currentRunId && !string.IsNullOrWhiteSpace(g.SourceId))
            .Select(g => g.SourceId)
            .ToHashSet(StringComparer.Ordinal);

        var unsourced = new List<string>();
        foreach (var c in claims)
        {
            if (string.IsNullOrWhiteSpace(c.SourceId)
                || string.IsNullOrWhiteSpace(c.SourceLink)
                || !valid.Contains(c.SourceId))
                unsourced.Add($"{c.EntityKey}:{c.SourceId}");
        }
        return new ComputedClaimCheck(unsourced.Count == 0, unsourced);
    }
}
