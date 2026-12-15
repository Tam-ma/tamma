using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Core.Deploy;
using Tamma.Core.Incidents;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// Story 41-22 — the check that keeps a re-entered incident from asking for a second rollback
/// (which would go one release further back than the first), whatever state the first is in.
/// </summary>
[TestFixture]
public class FindIncidentRollbackActivityTests
{
    private const string Repo = "acme/shop";
    private static readonly string Corr = IncidentResponse.RollbackCorrelationId("acme/shop#7");

    [Test]
    public async Task ASuccessfulRollbackForThisIncident_IsFound()
        => (await Find(new Reader(Event(RollbackTarget.RollbackSuccessType, Corr))))
            .Should().Be((FindIncidentRollbackActivity.OutcomeFound, IncidentResponse.EarlierRollbackState.RolledBack));

    [Test]
    public async Task ARollbackStillWaitingForApproval_IsFound_AsPending()
        => (await Find(new Reader(Event("DEPLOY.ROLLBACK.APPROVAL_REQUESTED", Corr))))
            .Should().Be((FindIncidentRollbackActivity.OutcomeFound, IncidentResponse.EarlierRollbackState.Pending));

    [Test]
    public async Task ARollbackForAnotherIncident_IsNotFound()
        => (await Find(new Reader(Event(RollbackTarget.RollbackSuccessType, "acme/shop#8#incident-rollback"))))
            .Outcome.Should().Be(FindIncidentRollbackActivity.OutcomeNotFound);

    [Test]
    public async Task AnUnreadableHistory_IsQueryFailed()
    {
        (await Find(new Reader(throws: true))).Outcome.Should().Be(FindIncidentRollbackActivity.OutcomeQueryFailed);
        (await FindIncidentRollbackActivity.FindAsync(null, null, Repo, Corr, CancellationToken.None))
            .Outcome.Should().Be(FindIncidentRollbackActivity.OutcomeQueryFailed);
        (await FindIncidentRollbackActivity.FindAsync(new Reader(Event(RollbackTarget.RollbackSuccessType, Corr)), null, Repo, "", CancellationToken.None))
            .Outcome.Should().Be(FindIncidentRollbackActivity.OutcomeQueryFailed, "no correlation id matches nothing");
    }

    [Test]
    public async Task ACutShortHistory_WithNothingInTheWindow_IsQueryFailed_NotNotFound()
        => (await Find(new Reader(horizon: 100))).Outcome.Should().Be(FindIncidentRollbackActivity.OutcomeQueryFailed);

    private static Task<(string Outcome, string State)> Find(IDeployHistoryReader reader)
        => FindIncidentRollbackActivity.FindAsync(reader, null, Repo, Corr, CancellationToken.None);

    private static DeployHistoryEvent Event(string type, string correlationId) => new(
        1, "e1", type,
        new Dictionary<string, string> { ["repository"] = Repo },
        new Dictionary<string, string> { ["correlationId"] = correlationId });

    private sealed class Reader(DeployHistoryEvent? e = null, bool throws = false, long? horizon = null) : IDeployHistoryReader
    {
        public Task<DeployHistory> ReadAsync(Guid? tenantId, string repository, CancellationToken ct)
            => throw new NotSupportedException("the incident lookup reads rollback events only");

        public Task<DeployHistory> ReadRollbackEventsAsync(Guid? tenantId, string repository, CancellationToken ct)
            => throws
                ? throw new HttpRequestException("HTTP 503")
                : Task.FromResult(new DeployHistory(e is null ? [] : [e], horizon));
    }
}
