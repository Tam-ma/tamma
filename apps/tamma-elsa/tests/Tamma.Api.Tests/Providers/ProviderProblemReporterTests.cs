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
            .ReturnsAsync((DomainEvent e) => { lock (_stream) { e.SequenceNumber = ++seq; e.CreatedAt = DateTime.UtcNow; _stream.Add(e); } return e; });
        events.Setup(e => e.ListByTenantAsync(Tenant, ProviderProblemEventTypes.Prefix, It.IsAny<int>(), 0))
            .ReturnsAsync((Guid _, string? prefix, int limit, int _) =>
            {
                List<DomainEvent> hits;
                lock (_stream)
                    hits = _stream.Where(e => e.Type.StartsWith(prefix!, StringComparison.Ordinal))
                        .OrderByDescending(e => e.SequenceNumber).Take(limit).ToList();
                return ((IReadOnlyList<DomainEvent>)hits, hits.Count);
            });
        var publisher = new Mock<IProviderProblemPublisher>();
        publisher.Setup(p => p.PublishAsync(Tenant, It.IsAny<ProviderProblem>(), It.IsAny<CancellationToken>()))
            .Callback((Guid _, ProviderProblem p, CancellationToken _) => { lock (_told) _told.Add(p); })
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

    private const string PastDue = "PROVIDER_ERROR: Claude Code can't use your Claude subscription, usually because a payment is past due · Pay or renew at https://claude.ai/settings/billing";

    [TestCase(402, PastDue, ProviderProblems.PaymentDue)]
    [TestCase(403, PastDue, ProviderProblems.PaymentDue)]
    [TestCase(403, "{\"error\":{\"code\":\"oauth_not_allowed_for_organization\"}}", ProviderProblems.SubscriptionUnusable)]
    [TestCase(402, "PROVIDER_ERROR: unexpected status 402 Payment Required: {\"detail\":{\"code\":\"deactivated_workspace\"}}", ProviderProblems.SubscriptionUnusable)]
    [TestCase(400, "PROVIDER_ERROR: OAuth token has expired. Please obtain a new token.", ProviderProblems.NeedsKey)]
    public async Task ABillingOrSignInRefusal_IsToldAtOnce_WithWhy(int status, string error, string problem)
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(null, status, error, "openai"), Closed());

        _told.Should().ContainSingle().Which.Should().Be(new ProviderProblem("anthropic", problem, "openai", null));
    }

    [Test]
    public async Task TammasOwnRefusal_ThatMentionsBilling_IsNoProviderProblem()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic",
            new ProviderFailureReport(null, 403, "TENANT_NOT_ENTITLED: payment is past due on the Tamma plan", null), Closed());

        _told.Should().BeEmpty();
    }

    [Test]
    public async Task WithNoProviderLeft_TheNoticeListsEveryProviderThatCantTakeWork()
    {
        var friday = new DateTimeOffset(2026, 12, 18, 19, 0, 0, TimeSpan.Zero);
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport("quota", 402, "QUOTA_EXHAUSTED: credits used up", "anthropic"), Closed("openai"));
        _stream[0].Data = _stream[0].Data.Replace("\"until\":null", $"\"until\":\"{friday:O}\"", StringComparison.Ordinal);
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(null, 402, PastDue, null), Closed());

        var last = _told.Last();
        last.Problem.Should().Be(ProviderProblems.PaymentDue);
        last.Fallback.Should().BeNull();
        last.Down.Should().BeEquivalentTo(new[]
        {
            new ProviderDown("anthropic", ProviderProblems.PaymentDue, null),
            new ProviderDown("openai", ProviderProblems.OutOfUsage, friday),
        }, o => o.WithStrictOrdering());
    }

    [Test]
    public async Task WithNoProviderLeft_AndNoOtherProblem_TheNoticeHasNoList()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(null, 402, PastDue, null), Closed());

        _told.Should().ContainSingle().Which.Down.Should().BeNull();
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

    [TestCase("TENANT_NOT_ENTITLED: the plan does not include anthropic", 403)]
    [TestCase("SAAS_PROVIDER_NOT_ALLOWED: cli-token provider", 400)]
    [TestCase("AGENT_UNRESOLVED: no default agent", 422)]
    public async Task TammasOwnRefusal_IsNoProviderProblem_EvenWhenTheBreakerOpens(string error, int status)
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(null, status, error, "openai"), Open());

        _told.Should().BeEmpty("the provider was never called");
    }

    [Test]
    public async Task TheProvidersOwn401_IsAKeyProblem()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(null, 401, "PROVIDER_ERROR: invalid x-api-key", null), Closed());

        _told.Should().ContainSingle().Which.Problem.Should().Be(ProviderProblems.NeedsKey);
    }

    [Test]
    public async Task AReset_EndsTheProblem_WithoutANotice()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport("quota", 402, null, "openai"), Closed());
        await _sut.ReportResetAsync(Tenant, "anthropic");

        _told.Should().HaveCount(1, "the person reset it themselves");
        (await _sut.OpenProblemsAsync(Tenant)).Should().BeEmpty();
    }

    [Test]
    public async Task AProblemWhoseProviderWorkedSince_IsEndedWhenTheListIsRead()
    {
        // The success that should have ended it was lost (its report failed after the breaker reset).
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport("quota", 402, null, "openai"), Closed());
        var worked = new CircuitBreakerStatus("anthropic", CircuitBreakerState.Closed, 0, DateTimeOffset.UtcNow.AddMinutes(1), null, null, false);

        var open = await _sut.CurrentProblemsAsync(Tenant, new[] { worked });

        open.Should().BeEmpty();
        _told.Select(t => t.Problem).Should().Equal(ProviderProblems.OutOfUsage, ProviderProblems.Back);
    }

    [Test]
    public async Task ManyFailuresAtOnce_TellTheProblemOnce()
    {
        var quota = new ProviderFailureReport("quota", 402, null, "openai");
        await Task.WhenAll(Enumerable.Range(0, 8).Select(_ => Task.Run(() => _sut.ReportFailureAsync(Tenant, "anthropic", quota, Closed()))));

        _told.Should().ContainSingle();
    }

    [Test]
    public async Task AnUnreadableStream_ListsNoProblems_AndNeverThrows()
    {
        var events = new Mock<IEventRepository>();
        events.Setup(e => e.ListByTenantAsync(It.IsAny<Guid>(), It.IsAny<string?>(), It.IsAny<int>(), It.IsAny<int>()))
            .ThrowsAsync(new InvalidOperationException("db down"));
        var sut = new ProviderProblemReporter(events.Object, Mock.Of<IProviderProblemPublisher>(), NullLogger<ProviderProblemReporter>.Instance);

        (await sut.CurrentProblemsAsync(Tenant, new[] { Closed() })).Should().BeEmpty();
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
