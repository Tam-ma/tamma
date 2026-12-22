using System.Text.Json;
using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Providers;
using Tamma.Core.Documents.Channels;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Why = Tamma.Core.Text.ProviderFailureReasons;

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

    /// <summary>Thursday 17 Dec 2026, 10:00 UTC: the reporter's clock, for reset times.</summary>
    private static readonly DateTimeOffset Now = new(2026, 12, 17, 10, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Friday = new(2026, 12, 18, 19, 0, 0, TimeSpan.Zero);

    private sealed class FixedClock(DateTimeOffset now) : TimeProvider
    {
        public DateTimeOffset Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => Now;
    }

    private FixedClock _clock = null!;

    /// <summary>The provider whose audit row (PROVIDER.HOLD.LIFTED) fails to be written.</summary>
    private string? _failLiftedFor;

    /// <summary>The provider whose problem's end (PROVIDER.PROBLEM.CLEARED) fails to be written.</summary>
    private string? _failClearedFor;

    /// <summary>An out-of-usage error that says when the usage comes back (Friday 19:00 UTC).</summary>
    private static ProviderFailureReport OutUntilFriday(string? fallback) =>
        new(Why.UsedUp, fallback, Friday);

    private static CircuitBreakerStatus Closed(string key = "anthropic") =>
        new(key, CircuitBreakerState.Closed, 1, null, DateTimeOffset.UtcNow, null, false);

    private static CircuitBreakerStatus Open(string key = "anthropic") =>
        new(key, CircuitBreakerState.Open, 5, null, DateTimeOffset.UtcNow, DateTimeOffset.UtcNow.AddMinutes(5), false);

    [SetUp]
    public void SetUp()
    {
        _stream = new();
        _told = new();
        _failLiftedFor = null;
        _failClearedFor = null;
        var events = new Mock<IEventRepository>();
        long seq = 0;
        events.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>()))
            .ReturnsAsync((DomainEvent e) =>
            {
                if (_failLiftedFor is { } fail && e.Type == ProviderHoldEventTypes.Lifted && e.Data!.Contains(fail))
                    throw new InvalidOperationException("the audit write failed");
                if (_failClearedFor is { } gone && e.Type == ProviderProblemEventTypes.Cleared && e.Data!.Contains(gone))
                    throw new InvalidOperationException("the problem's end was not written");
                lock (_stream) { e.SequenceNumber = ++seq; e.CreatedAt = DateTime.UtcNow; _stream.Add(e); }
                return e;
            });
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
        _sut = new ProviderProblemReporter(events.Object, publisher.Object, NullLogger<ProviderProblemReporter>.Instance, _clock = new FixedClock(Now));
    }

    [Test]
    public async Task OutOfUsage_IsToldOnce_WithWhereTheWorkGoes()
    {
        var quota = new ProviderFailureReport(Why.UsedUp, "openai");
        await _sut.ReportFailureAsync(Tenant, "anthropic", quota, Closed());
        await _sut.ReportFailureAsync(Tenant, "anthropic", quota, Closed());
        await _sut.ReportFailureAsync(Tenant, "anthropic", quota, Open());

        _told.Should().ContainSingle().Which.Should().Be(new ProviderProblem("anthropic", ProviderProblems.OutOfUsage, "openai", null));
        _stream.Should().ContainSingle(e => e.Type == ProviderProblemEventTypes.Reported);
        JsonDocument.Parse(_stream[0].Tags).RootElement.GetProperty("provider").GetString().Should().Be("anthropic");
    }

    [TestCase(Why.KeyRefused)]
    [TestCase(Why.NoKey)]
    [TestCase(Why.SignedOut)]
    public async Task ARefusedOrMissingKey_IsToldAtOnce(string reason)
    {
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(reason, null), Closed("openai"));

        _told.Should().ContainSingle().Which.Should().Be(new ProviderProblem("openai", ProviderProblems.NeedsKey, null, null));
    }

    [TestCase(Why.Failed)]
    [TestCase(null)]
    [TestCase("something_new")]
    public async Task AnOrdinaryOrUnknownReason_IsNoNewsByItself(string? reason)
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(reason, "openai"), Closed());
        _told.Should().BeEmpty();

        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(reason, "openai"), Open());
        _told.Should().ContainSingle().Which.Problem.Should().Be(ProviderProblems.NotResponding);
    }

    [TestCase(Why.PaymentPastDue, ProviderProblems.PaymentDue)]
    [TestCase(Why.SubscriptionUnusable, ProviderProblems.SubscriptionUnusable)]
    public async Task ABillingRefusal_IsToldAtOnce_WithWhy(string reason, string problem)
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(reason, "openai"), Closed());

        _told.Should().ContainSingle().Which.Should().Be(new ProviderProblem("anthropic", problem, "openai", null));
    }

    [TestCase(-1)]
    [TestCase(32 * 24)]
    public async Task AResetTimeInThePast_OrPastTheHorizon_IsNotTold(int hours)
    {
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(Why.UsedUp, null, Now.AddHours(hours)), Closed("openai"));

        _told.Should().ContainSingle().Which.Until.Should().BeNull();
    }

    [Test]
    public async Task OutOfUsage_RecordsWhenItResets_FromTheProvidersOwnError()
    {
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday("anthropic"), Closed("openai"));

        _told.Should().ContainSingle().Which.Should().Be(new ProviderProblem("openai", ProviderProblems.OutOfUsage, "anthropic", Friday));
        (await _sut.OpenProblemsAsync(Tenant))["openai"].Until.Should().Be(Friday, "the provider list reads the same time");
    }

    [Test]
    public async Task OutOfUsage_WithNoResetTimeInTheError_RecordsNone()
    {
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(Why.UsedUp, null), Closed("openai"));

        _told.Should().ContainSingle().Which.Until.Should().BeNull();
    }

    [Test]
    public async Task WithNoProviderLeft_TheNoticeListsEveryProviderThatCantTakeWork()
    {
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday("anthropic"), Closed("openai"));
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, null), Closed());

        var last = _told.Last();
        last.Problem.Should().Be(ProviderProblems.PaymentDue);
        last.Fallback.Should().BeNull();
        last.Down.Should().BeEquivalentTo(new[]
        {
            new ProviderDown("anthropic", ProviderProblems.PaymentDue, null),
            new ProviderDown("openai", ProviderProblems.OutOfUsage, Friday),
        }, o => o.WithStrictOrdering());
    }

    [Test]
    public async Task AFallbackThatCantTakeWorkEither_IsNoFallback_AndEveryProviderIsListed()
    {
        // openai's chain is [openai, anthropic]: it ran out and its notice is open.
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday("anthropic"), Closed("openai"));
        // anthropic's chain is [anthropic, openai]: openai's breaker is closed in this run, so
        // the engine names it as the next provider.
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Closed());

        var last = _told.Last();
        last.Provider.Should().Be("anthropic");
        last.Fallback.Should().BeNull("openai is out of usage itself");
        last.Down.Should().BeEquivalentTo(new[]
        {
            new ProviderDown("anthropic", ProviderProblems.PaymentDue, null),
            new ProviderDown("openai", ProviderProblems.OutOfUsage, Friday),
        }, o => o.WithStrictOrdering());
    }

    [Test]
    public async Task AHeldFailure_HasNoList_ItWaitsForThisProvider()
    {
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday(null), Closed("openai"));
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, null, Held: true), Closed());

        _told.Last().Down.Should().BeNull();
    }

    [Test]
    public async Task TheList_HasOnlyProvidersInTheChain()
    {
        await _sut.ReportFailureAsync(Tenant, "google", new ProviderFailureReport(Why.KeyRefused, null), Closed("google"));
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday(null), Closed("openai"));
        await _sut.ReportFailureAsync(Tenant, "anthropic",
            new ProviderFailureReport(Why.PaymentPastDue, null, Chain: new[] { "anthropic", "openai" }), Closed());

        _told.Last().Down!.Select(d => d.Provider).Should().Equal("anthropic", "openai");
    }

    [Test]
    public async Task AProviderThatWorkedSinceItsNotice_IsBack_NotListed_AndStillTheFallback()
    {
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday(null), Closed("openai"));
        IReadOnlyList<CircuitBreakerStatus> health = new[]
        {
            new CircuitBreakerStatus("openai", CircuitBreakerState.Closed, 0, DateTimeOffset.UtcNow.AddMinutes(1), null, null, false),
        };
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Closed(),
            health: _ => Task.FromResult(health));

        _told.Should().Contain(new ProviderProblem("openai", ProviderProblems.Back, null, null));
        var last = _told.Last();
        last.Provider.Should().Be("anthropic");
        last.Fallback.Should().Be("openai");
        last.Down.Should().BeNull();
    }

    [Test]
    public async Task AProviderWhoseResetTimeHasPassed_IsTheFallback_AndNotListed()
    {
        _clock.Now = new DateTimeOffset(2026, 12, 17, 9, 0, 0, TimeSpan.Zero);
        await _sut.ReportFailureAsync(Tenant, "openai",
            new ProviderFailureReport(Why.UsedUp, null, new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero)), Closed("openai"));
        _told.Single().Until.Should().Be(new DateTimeOffset(2026, 12, 17, 10, 0, 0, TimeSpan.Zero));

        _clock.Now = new DateTimeOffset(2026, 12, 17, 14, 0, 0, TimeSpan.Zero);
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Closed());

        var last = _told.Last();
        last.Fallback.Should().Be("openai", "its usage came back at 10:00");
        last.Down.Should().BeNull();
    }

    [Test]
    public async Task AProviderNotRespondingPastItsTime_IsNotListed()
    {
        var past = new CircuitBreakerStatus("google", CircuitBreakerState.Open, 5, null, DateTimeOffset.UtcNow, Now.AddMinutes(-5), false);
        await _sut.ReportFailureAsync(Tenant, "google", new ProviderFailureReport(Why.Failed, null), past);
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday(null), Closed("openai"));
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, null), Closed());

        _told.Last().Down!.Select(d => d.Provider).Should().Equal("anthropic", "openai");
    }

    [Test]
    public async Task TheList_IsInTheChainsOrder()
    {
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday(null), Closed("openai"));
        await _sut.ReportFailureAsync(Tenant, "anthropic",
            new ProviderFailureReport(Why.PaymentPastDue, null, Chain: new[] { "openai", "anthropic" }), Closed());

        _told.Last().Down!.Select(d => d.Provider).Should().Equal("openai", "anthropic");
    }

    [Test]
    public async Task AFallbackIsMatchedWhateverItsCase()
    {
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday(null), Closed("openai"));
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "OpenAI"), Closed());

        _told.Last().Fallback.Should().BeNull("OpenAI is openai, which is out of usage");
        _told.Last().Down!.Select(d => d.Provider).Should().Equal("anthropic", "openai");
    }

    [Test]
    public async Task AFreshProblem_IsNotEndedByASuccessSeenBeforeIt()
    {
        await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday(null), Closed("openai"));
        async Task<IReadOnlyList<CircuitBreakerStatus>> Health(CancellationToken ct)
        {
            // openai worked (its notice ended) and then ran out again, after this snapshot.
            IReadOnlyList<CircuitBreakerStatus> snapshot = new[]
            {
                new CircuitBreakerStatus("openai", CircuitBreakerState.Closed, 0, DateTimeOffset.UtcNow, null, null, false),
            };
            await Task.Delay(20, ct);
            await _sut.ReportSuccessAsync(Tenant, "openai", failedSinceSuccess: true, ct);
            await Task.Delay(20, ct);
            await _sut.ReportFailureAsync(Tenant, "openai", OutUntilFriday(null), Closed("openai"), ct);
            return snapshot;
        }

        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, null), Closed(), health: Health);

        _told.Count(t => t.Provider == "openai" && t.Problem == ProviderProblems.Back).Should().Be(1, "only the real success ended it");
        (await _sut.OpenProblemsAsync(Tenant)).Should().ContainKey("openai", "its fresh problem is still open");
        _told.Last().Down!.Select(d => d.Provider).Should().Equal("anthropic", "openai");
    }

    [Test]
    public async Task WithNoProviderLeft_AndNoOtherProblem_TheNoticeHasNoList()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, null), Closed());

        _told.Should().ContainSingle().Which.Down.Should().BeNull();
    }

    [Test]
    public async Task AnOrdinaryFailure_IsNews_OnlyWhenTheBreakerOpens()
    {
        var transport = new ProviderFailureReport(Why.Failed, "openai");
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
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.UsedUp, null), Closed());
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.KeyRefused, null), Closed());

        _told.Select(t => t.Problem).Should().Equal(ProviderProblems.OutOfUsage, ProviderProblems.NeedsKey);
    }

    [Test]
    public async Task BackIsTold_OnceAfterATold_Problem_AndNeverOnAPlainSuccess()
    {
        await _sut.ReportSuccessAsync(Tenant, "anthropic", failedSinceSuccess: true);
        _told.Should().BeEmpty("no problem was told");

        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.UsedUp, "openai"), Closed());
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
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.UsedUp, "openai"), Closed());
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(Why.KeyRefused, null), Closed("openai"));
        await _sut.ReportSuccessAsync(Tenant, "anthropic", failedSinceSuccess: true);

        var open = await _sut.OpenProblemsAsync(Tenant);
        open.Keys.Should().BeEquivalentTo("openai");
        open["openai"].Problem.Should().Be(ProviderProblems.NeedsKey);
    }

    [Test]
    public async Task TammasOwnRefusal_IsNoProviderProblem_EvenWhenTheBreakerOpens()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.TammaDecided, "openai"), Open());

        _told.Should().BeEmpty("the provider was never called");
    }

    [Test]
    public async Task AReset_EndsTheProblem_WithoutANotice()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.UsedUp, "openai"), Closed());
        await _sut.ReportResetAsync(Tenant, "anthropic");

        _told.Should().HaveCount(1, "the person reset it themselves");
        (await _sut.OpenProblemsAsync(Tenant)).Should().BeEmpty();
    }

    [Test]
    public async Task AProblemWhoseProviderWorkedSince_IsEndedWhenTheListIsRead()
    {
        // The success that should have ended it was lost (its report failed after the breaker reset).
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.UsedUp, "openai"), Closed());
        var worked = new CircuitBreakerStatus("anthropic", CircuitBreakerState.Closed, 0, DateTimeOffset.UtcNow.AddMinutes(1), null, null, false);

        var open = await _sut.CurrentProblemsAsync(Tenant, new[] { worked });

        open.Should().BeEmpty();
        _told.Select(t => t.Problem).Should().Equal(ProviderProblems.OutOfUsage, ProviderProblems.Back);
    }

    [Test]
    public async Task ManyFailuresAtOnce_TellTheProblemOnce()
    {
        var quota = new ProviderFailureReport(Why.UsedUp, "openai");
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

        var act = () => sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.UsedUp, null), Closed());
        await act.Should().NotThrowAsync();
    }

    // ── tamma-desktop #897: the person's Continue (a re-run of a held run) lifts the hold ──

    private static Mock<ICircuitBreakerService> Breaker(params CircuitBreakerStatus[] health)
    {
        var breaker = new Mock<ICircuitBreakerService>();
        breaker.Setup(b => b.ListAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(health);
        breaker.Setup(b => b.LiftHoldAsync(It.IsAny<string>(), Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(true);
        return breaker;
    }

    [Test]
    public async Task Continue_LiftsARefusalHold_AtOnce_AndQuietly()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());
        _told.Clear();
        var breaker = Breaker(Open());

        var lifted = await _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object);

        lifted.Should().Equal("anthropic");
        breaker.Verify(b => b.LiftHoldAsync("anthropic", Tenant, It.IsAny<CancellationToken>()), Times.Once);
        (await _sut.OpenProblemsAsync(Tenant)).Should().BeEmpty();
        _told.Should().BeEmpty("the person lifted it, so the chat is not told it is back");
    }

    [Test]
    public async Task Continue_LeavesAProviderOutOfUsage_Held()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", OutUntilFriday("openai"), Open());
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(Why.SignedOut, null), Open("openai"));
        var breaker = Breaker(Open(), Open("openai"));

        var lifted = await _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object);

        lifted.Should().Equal("openai");
        breaker.Verify(b => b.LiftHoldAsync("anthropic", It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        (await _sut.OpenProblemsAsync(Tenant)).Keys.Should().Equal("anthropic");
    }

    [Test]
    public async Task Continue_LeavesABreakerOpenForOrdinaryFailures_AndItsProblem()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());
        var breaker = Breaker(Open());
        breaker.Setup(b => b.LiftHoldAsync("anthropic", Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var lifted = await _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object);

        lifted.Should().BeEmpty();
        (await _sut.OpenProblemsAsync(Tenant)).Keys.Should().Equal("anthropic");
    }

    [Test]
    public async Task Continue_LeavesARefusalWhoseBreakerIsClosed_Alone()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());
        var breaker = Breaker(Closed());

        var lifted = await _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object);

        lifted.Should().BeEmpty();
        breaker.Verify(b => b.LiftHoldAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task Continue_NeverThrows()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());
        var breaker = new Mock<ICircuitBreakerService>();
        breaker.Setup(b => b.ListAsync(Tenant, It.IsAny<CancellationToken>())).ThrowsAsync(new InvalidOperationException("db down"));

        var act = () => _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object);

        (await act.Should().NotThrowAsync()).Which.Should().BeEmpty();
    }

    [Test]
    public async Task Continue_ARefusalThatComesInDuringTheLift_IsToldAgain_NotLost()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());
        _told.Clear();
        var breaker = Breaker(Open());
        Task? refusedAgain = null;
        // The account is refused again just after its breaker was reset by the lift.
        breaker.Setup(b => b.LiftHoldAsync("anthropic", Tenant, It.IsAny<CancellationToken>()))
            .Callback(() => refusedAgain = _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open()))
            .ReturnsAsync(true);

        await _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object);
        await refusedAgain!;

        (await _sut.OpenProblemsAsync(Tenant)).Keys.Should().Equal(new[] { "anthropic" }, "the breaker is held again, so its problem is open");
        _told.Should().ContainSingle().Which.Problem.Should().Be(ProviderProblems.PaymentDue);
    }

    [Test]
    public async Task Continue_AProblemToldAfterTheListWasRead_IsNotEnded()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());
        var breaker = Breaker(Open());
        // While the lift reads the breakers, a fresh refusal of another kind is told.
        breaker.Setup(b => b.ListAsync(Tenant, It.IsAny<CancellationToken>()))
            .Callback(() => _sut.ReportFailureAsync(Tenant, "anthropic",
                new ProviderFailureReport(Why.SignedOut, "openai"), Open()).GetAwaiter().GetResult())
            .ReturnsAsync(new[] { Open() });

        var lifted = await _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object);

        lifted.Should().BeEmpty();
        breaker.Verify(b => b.LiftHoldAsync(It.IsAny<string>(), It.IsAny<Guid?>(), It.IsAny<CancellationToken>()), Times.Never);
        (await _sut.OpenProblemsAsync(Tenant))["anthropic"].Problem.Should().Be(ProviderProblems.NeedsKey);
    }

    [Test]
    public async Task ASelfHostedLift_IsAudited_Too()
    {
        var breaker = new Mock<ICircuitBreakerService>();
        breaker.Setup(b => b.ListAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Open() });
        breaker.Setup(b => b.LiftHoldAsync("anthropic", null, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var lifted = await _sut.LiftRefusalHoldsAsync(null, breaker.Object, "user-7");

        lifted.Should().Equal("anthropic");
        var e = _stream.Should().ContainSingle(x => x.Type == ProviderHoldEventTypes.Lifted).Subject;
        e.TenantId.Should().BeNull();
        var data = JsonDocument.Parse(e.Data!).RootElement;
        data.GetProperty("provider").GetString().Should().Be("anthropic");
        data.GetProperty("liftedBy").GetString().Should().Be("user-7");
    }

    [Test]
    public async Task OneFailedAuditWrite_StopsNoOtherLift()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(Why.SignedOut, null), Open("openai"));
        _failLiftedFor = "anthropic";
        var breaker = Breaker(Open(), Open("openai"));

        var lifted = await _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object, "user-7");

        lifted.Should().BeEquivalentTo(new[] { "anthropic", "openai" }, "anthropic was lifted even though its audit row was lost");
        breaker.Verify(b => b.LiftHoldAsync("openai", Tenant, It.IsAny<CancellationToken>()), Times.Once);
        _stream.Should().ContainSingle(e => e.Type == ProviderHoldEventTypes.Lifted)
            .Which.Data.Should().Contain("openai");
    }

    [Test]
    public async Task OneFailedSelfHostedAuditWrite_StopsNoOtherLift()
    {
        _failLiftedFor = "anthropic";
        var breaker = new Mock<ICircuitBreakerService>();
        breaker.Setup(b => b.ListAsync(null, It.IsAny<CancellationToken>())).ReturnsAsync(new[] { Open(), Open("openai") });
        breaker.Setup(b => b.LiftHoldAsync(It.IsAny<string>(), null, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var lifted = await _sut.LiftRefusalHoldsAsync(null, breaker.Object, "user-7");

        lifted.Should().Equal("anthropic", "openai");
    }

    [Test]
    public async Task ALiftWithNoUserId_IsRecordedAsUnknown()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());

        await _sut.LiftRefusalHoldsAsync(Tenant, Breaker(Open()).Object, liftedBy: null);

        var e = _stream.Single(x => x.Type == ProviderHoldEventTypes.Lifted);
        JsonDocument.Parse(e.Data!).RootElement.GetProperty("liftedBy").GetString().Should().Be("unknown");
    }

    [Test]
    public async Task AFailedEndOfTheProblem_StopsNoLift()
    {
        await _sut.ReportFailureAsync(Tenant, "anthropic", new ProviderFailureReport(Why.PaymentPastDue, "openai"), Open());
        await _sut.ReportFailureAsync(Tenant, "openai", new ProviderFailureReport(Why.SignedOut, null), Open("openai"));
        _failClearedFor = "anthropic";
        var breaker = Breaker(Open(), Open("openai"));

        var lifted = await _sut.LiftRefusalHoldsAsync(Tenant, breaker.Object, "user-7");

        lifted.Should().BeEquivalentTo(new[] { "anthropic", "openai" }, "every hold is lifted, whatever was lost in the record");
        breaker.Verify(b => b.LiftHoldAsync("anthropic", Tenant, It.IsAny<CancellationToken>()), Times.Once);
        breaker.Verify(b => b.LiftHoldAsync("openai", Tenant, It.IsAny<CancellationToken>()), Times.Once);
        _stream.Where(e => e.Type == ProviderHoldEventTypes.Lifted).Should().HaveCount(2, "the lift itself is still audited");
        (await _sut.OpenProblemsAsync(Tenant)).Keys.Should().Equal(new[] { "anthropic" },
            "its end was lost, so it stays listed until the provider works again");
    }
}
