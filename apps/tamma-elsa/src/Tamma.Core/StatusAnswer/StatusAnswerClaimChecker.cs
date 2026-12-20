namespace Tamma.Core.StatusAnswer;

/// <summary>
/// Story D15-26 Part A — deterministic computed done check (NOT model-judged).
///
/// <para>Verifies that EVERY state claim in <see cref="StatusAnswerDraft"/> is backed by
/// a source actually read in <c>gather</c> during THIS run (<see cref="StatusSourceRecord.ReadInRunId"/>
/// == <see cref="StatusAnswerDraft.RunId"/>), with a matching full source link, and never relies on a
/// stale doc/PR body that was superseded by a live source. Any unsourced claim fails the check so the
/// workflow loops back to <c>gather</c>.</para>
/// </summary>
public static class StatusAnswerClaimChecker
{
    public static ClaimCheckResult Verify(
        StatusAnswerDraft draft,
        IReadOnlyList<StatusSourceRecord> gatheredInThisRun,
        ReconcileResult reconciliation)
    {
        ArgumentNullException.ThrowIfNull(draft);
        ArgumentNullException.ThrowIfNull(gatheredInThisRun);
        ArgumentNullException.ThrowIfNull(reconciliation);

        var violations = new List<StatusClaimViolation>();
        var missingSources = new HashSet<StatusSourceKind>();

        // Only sources actually read in THIS run qualify.
        var sourcesById = gatheredInThisRun
            .Where(s => s.ReadInRunId == draft.RunId && !string.IsNullOrWhiteSpace(s.SourceId))
            .GroupBy(s => s.SourceId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.First(), StringComparer.Ordinal);

        var staleArtifactIds = reconciliation.StaleArtifacts
            .Select(a => a.ArtifactSourceId)
            .ToHashSet(StringComparer.Ordinal);

        var checkedKinds = reconciliation.CheckedSourceKinds.ToHashSet();

        // A source that lost to a newer or live source for its subject is not a basis for a claim.
        var winnerIds = reconciliation.Facts.Select(f => f.WinningSource.SourceId).ToHashSet(StringComparer.Ordinal);
        var supersededIds = reconciliation.Facts
            .SelectMany(f => f.SupersededSources)
            .Select(s => s.SourceId)
            .Where(id => !winnerIds.Contains(id))
            .ToHashSet(StringComparer.Ordinal);

        if (draft.Claims.Count == 0)
        {
            violations.Add(new StatusClaimViolation(
                ClaimIndex: -1,
                Statement: draft.RenderedReply,
                Reason: "Answer contains no verified claims or explicit 'not found in X, Y' statement.",
                SuggestedSource: StatusSourceKind.EventStore));
            missingSources.Add(StatusSourceKind.EventStore);
        }

        for (var i = 0; i < draft.Claims.Count; i++)
        {
            var claim = draft.Claims[i];

            if (claim.IsUnknownNotFound)
            {
                // Unknown MUST explicitly name sources that were actually checked in gather ("not found in X, Y").
                var namedChecked = claim.CheckedWhenUnknown ?? Array.Empty<StatusSourceKind>();
                var hasCheckedSource = namedChecked.Count > 0 && namedChecked.All(checkedKinds.Contains);
                var containsNotFoundPhrase = claim.Statement.Contains(StatusAnswerFormatter.NotFoundIn, StringComparison.OrdinalIgnoreCase)
                    || claim.Statement.Contains(StatusAnswerFormatter.NotFoundInArabic, StringComparison.Ordinal);

                if (!hasCheckedSource || !containsNotFoundPhrase)
                {
                    violations.Add(new StatusClaimViolation(
                        ClaimIndex: i,
                        Statement: claim.Statement,
                        Reason: "Unknown claim must state 'not found in <checked sources>' naming sources actually checked in gather.",
                        SuggestedSource: StatusSourceKind.EventStore));
                    missingSources.Add(StatusSourceKind.EventStore);
                }
                continue;
            }

            if (string.IsNullOrWhiteSpace(claim.SourceId))
            {
                var suggested = InferSuggestedSource(claim.Statement);
                violations.Add(new StatusClaimViolation(
                    ClaimIndex: i,
                    Statement: claim.Statement,
                    Reason: "State claim has no sourceId; every state claim must cite a live source read in gather.",
                    SuggestedSource: suggested));
                missingSources.Add(suggested);
                continue;
            }

            if (!sourcesById.TryGetValue(claim.SourceId, out var matchedSource))
            {
                var suggested = InferSuggestedSource(claim.Statement);
                violations.Add(new StatusClaimViolation(
                    ClaimIndex: i,
                    Statement: claim.Statement,
                    Reason: $"Claim cites source '{claim.SourceId}', which was NOT read in gather during run '{draft.RunId}'.",
                    SuggestedSource: suggested));
                missingSources.Add(suggested);
                continue;
            }

            if (supersededIds.Contains(claim.SourceId) && !staleArtifactIds.Contains(claim.SourceId))
            {
                violations.Add(new StatusClaimViolation(
                    ClaimIndex: i,
                    Statement: claim.Statement,
                    Reason: $"Claim cites '{claim.SourceId}', which a newer or live source replaced for the same subject.",
                    SuggestedSource: matchedSource.Kind));
                missingSources.Add(matchedSource.Kind);
                continue;
            }

            if (staleArtifactIds.Contains(claim.SourceId))
            {
                violations.Add(new StatusClaimViolation(
                    ClaimIndex: i,
                    Statement: claim.Statement,
                    Reason: $"Claim relies on stale artifact '{claim.SourceId}' that was superseded by an authoritative live source.",
                    SuggestedSource: StatusSourceKind.DecisionBoard));
                missingSources.Add(StatusSourceKind.DecisionBoard);
                continue;
            }

            if (string.IsNullOrWhiteSpace(claim.SourceLink)
                || !string.Equals(claim.SourceLink.Trim(), matchedSource.Link.Trim(), StringComparison.Ordinal))
            {
                violations.Add(new StatusClaimViolation(
                    ClaimIndex: i,
                    Statement: claim.Statement,
                    Reason: $"Claim source link '{claim.SourceLink}' is missing or does not match the live source link '{matchedSource.Link}'.",
                    SuggestedSource: matchedSource.Kind));
                missingSources.Add(matchedSource.Kind);
            }
        }

        return new ClaimCheckResult(
            Passed: violations.Count == 0,
            Violations: violations,
            SuggestedMissingSources: missingSources.ToList());
    }

    private static StatusSourceKind InferSuggestedSource(string statement)
    {
        var lower = (statement ?? string.Empty).ToLowerInvariant();
        if (lower.Contains("decid") || lower.Contains("lawh") || lower.Contains("decision"))
            return StatusSourceKind.DecisionBoard;
        if (lower.Contains("pr ") || lower.Contains("pull request") || lower.Contains("ci") || lower.Contains("merge"))
            return StatusSourceKind.PullRequest;
        if (lower.Contains("approv") || lower.Contains("waiting on"))
            return StatusSourceKind.ApprovalHistory;
        if (lower.Contains("workflow") || lower.Contains("run") || lower.Contains("stop") || lower.Contains("bookmark"))
            return StatusSourceKind.WorkflowRun;
        if (lower.Contains("issue") || lower.Contains("ticket") || lower.Contains("story"))
            return StatusSourceKind.TrackerIssue;
        if (lower.Contains("thread") || lower.Contains("chat"))
            return StatusSourceKind.ThreadHistory;
        return StatusSourceKind.EventStore;
    }
}
