using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Core.Deploy;
using Tamma.Core.Incidents;

namespace Tamma.Activities.Tests.ADL;

/// <summary>
/// Story 41-22 — the check that keeps a re-entered incident from asking for a second rollback
/// (which would go one release further back than the first).
/// </summary>
[TestFixture]
public class FindIncidentRollbackActivityTests
{
    private const string Repo = "acme/shop";
    private static readonly string Corr = IncidentResponse.RollbackCorrelationId("acme/shop#7");

    [Test]
    public async Task ARollbackForThisIncident_IsFound()
        => (await Find(new Reader(Success(Corr)))).Should().Be(FindIncidentRollbackActivity.OutcomeFound);

    [Test]
    public async Task ARollbackForAnotherIncident_IsNotFound()
        => (await Find(new Reader(Success("acme/shop#8#incident-rollback")))).Should().Be(FindIncidentRollbackActivity.OutcomeNotFound);

    [Test]
    public async Task AnUnreadableHistory_IsQueryFailed_SoTheRunAsksAgain()
    {
        (await Find(new Reader(throws: true))).Should().Be(FindIncidentRollbackActivity.OutcomeQueryFailed);
        (await FindIncidentRollbackActivity.FindAsync(null, null, Repo, Corr, CancellationToken.None))
            .Should().Be(FindIncidentRollbackActivity.OutcomeQueryFailed);
        (await FindIncidentRollbackActivity.FindAsync(new Reader(Success(Corr)), null, Repo, "", CancellationToken.None))
            .Should().Be(FindIncidentRollbackActivity.OutcomeQueryFailed, "no correlation id matches nothing");
    }

    private static Task<string> Find(IDeployHistoryReader reader)
        => FindIncidentRollbackActivity.FindAsync(reader, null, Repo, Corr, CancellationToken.None);

    private static DeployHistoryEvent Success(string correlationId) => new(
        1, "e1", RollbackTarget.RollbackSuccessType,
        new Dictionary<string, string> { ["repository"] = Repo },
        new Dictionary<string, string> { ["correlationId"] = correlationId });

    private sealed class Reader(DeployHistoryEvent? e = null, bool throws = false) : IDeployHistoryReader
    {
        public Task<IReadOnlyList<DeployHistoryEvent>> ReadAsync(Guid? tenantId, string repository, CancellationToken ct)
            => throws
                ? throw new HttpRequestException("HTTP 503")
                : Task.FromResult<IReadOnlyList<DeployHistoryEvent>>(e is null ? [] : [e]);
    }
}
