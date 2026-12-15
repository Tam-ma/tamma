namespace Tamma.Activities.TechDebt;

/// <summary>
/// Story 41-11 — whether the tech-debt sweep runs on a schedule for a repository. When it does,
/// <c>issue-triage</c> leaves that repository's <c>tech-debt</c> and <c>known-issue</c> issues to
/// the sweep; when it does not (or this cannot be read), issue-triage triages them, so no issue is
/// left untriaged and a hand-added label never hides one.
/// </summary>
public interface IDebtSweepScheduleLookup
{
    Task<bool> HasActiveSweepAsync(string tenantId, string repository, CancellationToken ct);
}
