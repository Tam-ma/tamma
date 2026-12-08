using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Providers;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Tests.Providers;

/// <summary>
/// Port of tamma-desktop #630: which provider failures and successes are news for the
/// Orchestrator to tell in the chat. Before this port no provider problem reached the
/// Orchestrator at all: a run that ran out on one provider moved on in silence.
/// </summary>
[TestFixture]
public class ProviderProblemReporterTests
{
    private static readonly Guid Tenant = Guid.NewGuid();
    private List<DomainEvent> _stream = null!;
    private List<ProviderProblem> _told = null!;
    private ProviderProblemReporter _sut = null!;

    private static CircuitBreakerStatus Closed(string key = "anthropic") =>
        new(key, CircuitBreakerState.Closed, 1, null, DateTimeOffset.UtcNow, null, false);

    private static CircuitBreakerStatus Open(string key = "anthropic") =>
        new(key, CircuitBreakerState.Open, 5, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5), false);

    [SetUp]
    public void SetUp()
    {
        _stream = new();
        _told = new();
        var events = new Mock<IEventRepository>();
        long seq = 0;
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .ReturnsAsync((DomainEvent e) => { e.SequenceNumber = ++seq; e.CreatedAt = DateTime.UtcNow; _stream.Add(e); return e; });
        events.Setup(e => e.ListByTenantAsync(Tenant, ProviderProblemEventTypes.Prefix, It.IsAny<int>(), 0))
            .ReturnsAsync((Guid _, string? prefix, int limit, int _) =>
            {
                var hits = _stream.Where(e => e.Type.StartsWith(prefix!, StringComparison.Ordinal))
                    .OrderByDescending(e => e.SequenceNumber).Take(limit).ToList();
                return ((IReadOnlyList<DomainEvent>)hits, hits.Count);
            });
        var publisher = new Mock<IProviderProblemPublisher>();
        publisher.Setup(p => p.PublishAsync(Tenant, It.IsAny<ProviderProblem>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, ProviderProblem p, CancellationToken _) => _told.Add(p))
            .Returns(Task.CompletedTask);
        _sut = new ProviderProblemReporter(events.Object, publisher.Object, NullLogger<ProviderProblemReporter>.Instance);
    }

    [Test]
    public async Task OutOfUsage_IsToldOnce_WithWhereTheWorkGoes()
    {
        var quota = new ProviderFailureReport("quota", 402, "QUOTA_EXHAUSTED: credits used up", "openai");
        await _sut.ReportFailureAsync(Tenant, "anthropic", quota, Closed());
        await _sut.ReportFailureAsync(Tenant, "anthropic", quota, Closed());
        await _sut.ReportFailureAsync(Tenant, "anthropic", quota, Open());

        _told.Should().ContainSingle().Which.Should().Be(new ProviderProblem("anthropic", ProviderProblems.OutOfUsage, "openai", null));
        _stream.Should().ContainSingle(e => e.Type == ProviderProblemEventTypes.Reported);
        JsonDocument.Parse(_stream[0].Tags).RootElement.GetProperty("provider").GetString().Should().Be("anthropic");
    }

    [TestCase(401)]
    [TestCase(403)]
    public async Task ARefusedKey_IsToldAtOnce(int status)
    {
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(null, status, "unauthorized", null), Closed("openai"));

        _told.Should().ContainSingle().Which.Should().Be(new ProviderProblem("openai", ProviderProblems.NeedsKey, null, null));
    }

    [Test]
    public async Task AnOrdinaryFailure_IsNews_OnlyWhenTheBreakerOpens()
    {
        var transport = new ProviderFailureReport("transport", 503, "upstream 503", "openai");
        await _sut.ReportFailureAsync(Tenant, "anthropic", transport, Closed());
        _told.Should().BeEmpty();

        var open = Open();
        await _sut.ReportFailureAsync(Tenant, "anthropic", transport, open);
        _told.Should().ContainSingle().Which.Should().Be(
            new ProviderProblem("anthropic", ProviderProblems.NotResponding, "openai", open.CircuitOpenUntil));
    }

    [Test]
    public async Task AChangedProblem_IsToldAgain()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport("quota", 402, null, null), Closed());
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(null, 401, null, null), Closed());

        _told.Select(t => t.Problem).Should().Equal(ProviderProblems.OutOfUsage, ProviderProblems.NeedsKey);
    }

    [Test]
    public async Task BackIsTold_OnceAfterATold_Problem_AndNeverOnAPlainSuccess()
    {
        await _sut.ReportSuccessAsync(Tenant, "anthropic", failedSinceSuccess: true);
        _told.Should().BeEmpty("no problem was told");

        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport("quota", 402, null, "openai"), Closed());
        await _sut.ReportSuccessAsync(Tenant, "anthropic", failedSinceSuccess: false);
        _told.Should().HaveCount(1, "a plain success reads nothing");

        await _sut.ReportSuccessAsync(Tenant, "anthropic", failedSinceSuccess: true);
        await _sut.ReportSuccessAsync(Tenant, "anthropic", failedSinceSuccess: true);
        _told.Select(t => t.Problem).Should().Equal(ProviderProblems.OutOfUsage, ProviderProblems.Back);
        (await _sut.OpenProblemsAsync(Tenant)).Should().BeEmpty();
    }

    [Test]
    public async Task OpenProblems_AreTheLatestReportPerProvider()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport("quota", 402, null, "openai"), Closed());
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(null, 401, null, null), Closed("openai"));
        await _sut.ReportSuccessAsync(Tenant, "anthropic", failedSinceSuccess: true);

        var open = await _sut.OpenProblemsAsync(Tenant);
        open.Keys.Should().BeEquivalentTo("openai");
        open["openai"].Problem.Should().Be(ProviderProblems.NeedsKey);
    }

    [Test]
    public async Task AStreamThatCannotBeRead_NeverFailsTheReport()
    {
        var events = new Mock<IEventRepository>();
        events.Setup(e => e.ListByTenantAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        var sut = new ProviderProblemReporter(events.Object, Mock.Of<IProviderProblemPublisher>(), NullLogger<ProviderProblemReporter>.Instance);

        var act = () => sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport("quota", 402, null, null), Closed());
        await act.Should().NotThrowAsync();
    }
}
