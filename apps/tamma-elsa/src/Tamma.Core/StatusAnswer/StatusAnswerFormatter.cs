using System.Text;

namespace Tamma.Core.StatusAnswer;

/// <summary>
/// Step 4 (<c>answer</c>, <c>orchestrator</c>) deterministic formatter.
/// Builds a structured main-chat reply with:
/// <list type="bullet">
///   <item><b>Done</b> — completed / decided items with source name and full link.</item>
///   <item><b>Waiting (and on whom)</b> — pending / blocked / stopped items naming who they wait on, with source link.</item>
///   <item><b>What comes next</b> — live next steps grounded in read sources.</item>
///   <item><b>Stale artifacts flagged</b> — every stale PR body / doc label detected in <c>reconcile</c>.</item>
/// </list>
/// When no matching facts were found, outputs an explicit <c>"not found in X, Y"</c> claim — never a guess.
/// </summary>
public static class StatusAnswerFormatter
{
    /// <summary>Most facts one reply lists.</summary>
    public const int MaxFacts = 20;

    public static StatusAnswerDraft BuildDraft(
        Guid runId,
        StatusClassification classification,
        ReconcileResult reconciliation)
    {
        ArgumentNullException.ThrowIfNull(classification);
        ArgumentNullException.ThrowIfNull(reconciliation);

        var claims = new List<StatusClaim>();

        if (reconciliation.Facts.Count == 0)
        {
            // With no source read at all, say so: "not found" would claim reads that never happened
            // (the claim check fails this answer, and the reply still tells the person plainly).
            var checkedKinds = reconciliation.CheckedSourceKinds;
            var statement = checkedKinds.Count > 0
                ? $"Status for \"{classification.Question}\" was not found in {string.Join(", ", checkedKinds.Select(k => k.ToDisplayName()))}."
                : $"Status for \"{classification.Question}\" is unknown: no live source could be read.";

            claims.Add(new StatusClaim(
                Section: "next",
                Statement: statement,
                SourceId: null,
                SourceLink: null,
                IsUnknownNotFound: true,
                CheckedWhenUnknown: checkedKinds));

            return new StatusAnswerDraft(
                RunId: runId,
                Claims: claims,
                RenderedReply: RenderReply(claims, reconciliation.StaleArtifacts, staleFixes: null));
        }

        // Keep the reply readable: what is waiting first, then the newest, at most MaxFacts.
        var shown = reconciliation.Facts
            .OrderBy(f => f.Section == "waiting" ? 0 : f.Section == "done" ? 1 : 2)
            .ThenByDescending(f => f.WinningSource.ObservedAt)
            .Take(MaxFacts);

        foreach (var fact in shown)
        {
            var src = fact.WinningSource;
            var waitingSuffix = !string.IsNullOrWhiteSpace(fact.WaitingOn)
                ? $" (waiting on {fact.WaitingOn})"
                : string.Empty;

            var statement = $"{src.Title}: {src.State}{waitingSuffix}" +
                (!string.IsNullOrWhiteSpace(src.Summary) ? $" — {src.Summary}" : string.Empty);

            claims.Add(new StatusClaim(
                Section: fact.Section,
                Statement: statement,
                SourceId: src.SourceId,
                SourceLink: src.Link,
                WaitingOn: fact.WaitingOn));

            if (!string.IsNullOrWhiteSpace(fact.NextAction) && fact.Section != "next")
            {
                claims.Add(new StatusClaim(
                    Section: "next",
                    Statement: fact.NextAction!,
                    SourceId: src.SourceId,
                    SourceLink: src.Link));
            }
        }

        return new StatusAnswerDraft(
            RunId: runId,
            Claims: claims,
            RenderedReply: RenderReply(claims, reconciliation.StaleArtifacts, staleFixes: null));
    }

    public static string RenderReply(
        IReadOnlyList<StatusClaim> claims,
        IReadOnlyList<StaleArtifact> staleArtifacts,
        IReadOnlyList<StaleFixRecord>? staleFixes)
    {
        var sb = new StringBuilder();

        var doneClaims = claims.Where(c => string.Equals(c.Section, "done", StringComparison.OrdinalIgnoreCase)).ToList();
        var waitingClaims = claims.Where(c => string.Equals(c.Section, "waiting", StringComparison.OrdinalIgnoreCase)).ToList();
        var nextClaims = claims.Where(c => string.Equals(c.Section, "next", StringComparison.OrdinalIgnoreCase)).ToList();

        if (doneClaims.Count > 0)
        {
            sb.AppendLine("**Done**");
            foreach (var c in doneClaims)
                sb.AppendLine(FormatClaimLine(c));
            sb.AppendLine();
        }

        if (waitingClaims.Count > 0)
        {
            sb.AppendLine("**Waiting**");
            foreach (var c in waitingClaims)
                sb.AppendLine(FormatClaimLine(c));
            sb.AppendLine();
        }

        if (nextClaims.Count > 0)
        {
            sb.AppendLine("**What comes next**");
            foreach (var c in nextClaims)
                sb.AppendLine(FormatClaimLine(c));
            sb.AppendLine();
        }

        if (staleArtifacts.Count > 0)
        {
            sb.AppendLine("**Stale docs / PR bodies flagged**");
            foreach (var stale in staleArtifacts)
            {
                var fix = staleFixes?.FirstOrDefault(f =>
                    string.Equals(f.Artifact.ArtifactSourceId, stale.ArtifactSourceId, StringComparison.Ordinal));
                var fixNote = fix is not null ? $" (fix-stale: {fix.ActionTaken})" : string.Empty;
                sb.AppendLine(
                    $"- [{stale.ArtifactTitle}]({stale.ArtifactLink}) still says \"{stale.StaleClaim}\", " +
                    $"superseded by live state `{stale.AuthoritativeState}` ([source]({stale.AuthoritativeLink})){fixNote}.");
            }
        }

        return sb.ToString().Trim();
    }

    private static string FormatClaimLine(StatusClaim claim)
    {
        if (claim.IsUnknownNotFound || string.IsNullOrWhiteSpace(claim.SourceLink))
            return $"- {claim.Statement}";

        return $"- {claim.Statement} — [source: {claim.SourceId}]({claim.SourceLink})";
    }
}
