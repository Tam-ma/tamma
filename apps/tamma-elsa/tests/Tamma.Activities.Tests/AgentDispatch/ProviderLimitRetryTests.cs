using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;

namespace Tamma.Activities.Tests.AgentDispatch;

/// <summary>The order after a provider limit: switch provider, else wait and run again, else a person.</summary>
[TestFixture]
public class ProviderLimitRetryTests
{
    private static readonly DateTimeOffset Now = new(2026, 12, 6, 12, 0, 0, TimeSpan.Zero);
    private static readonly string[] None = Array.Empty<string>();

    [TestCase(null)]
    [TestCase(AgentFailureKinds.AgentFailed)]
    [TestCase("something_else")]
    public void NotAProviderLimit_HasNoStep(string? kind)
        => ProviderLimitRetry.Decide(kind, "claude-code", None, 0, TimeSpan.Zero, null, Now).Should().BeNull();

    [TestCase(AgentFailureKinds.QuotaExhausted)]
    [TestCase(AgentFailureKinds.RateLimited)]
    [TestCase(AgentFailureKinds.ModelUnavailable)]
    public void AnotherProvider_TakesOverAtOnce(string kind)
    {
        var step = ProviderLimitRetry.Decide(kind, "claude-code", new[] { "codex" }, 0, TimeSpan.Zero, null, Now)!;
        step.Kind.Should().Be(ProviderLimitRetry.Switch);
        step.Provider.Should().Be("codex");
        step.Delay.Should().Be(TimeSpan.Zero);
    }

    [Test]
    public void NoOtherProvider_WaitsWithADoublingBackoff_CappedAtAnHour()
    {
        var delays = Enumerable.Range(0, 6)
            .Select(i => ProviderLimitRetry.Decide(AgentFailureKinds.QuotaExhausted, "claude-code", None, i, TimeSpan.Zero, null, Now)!)
            .ToList();
        delays.Should().OnlyContain(s => s.Kind == ProviderLimitRetry.Wait && s.Provider == "claude-code" && s.Basis == "backoff");
        delays.Select(s => s.Delay.TotalMinutes).Should().Equal(5, 10, 20, 40, 60, 60);
    }

    [Test]
    public void AKnownResetTime_IsWaitedFor()
    {
        var step = ProviderLimitRetry.Decide(AgentFailureKinds.QuotaExhausted, "claude-code", None, 0, TimeSpan.Zero,
            Now.AddHours(3), Now)!;
        step.Basis.Should().Be("reset_time");
        step.Delay.Should().Be(TimeSpan.FromHours(3) + TimeSpan.FromSeconds(30));
    }

    [Test]
    public void ModelUnavailable_WithNoOtherProvider_GoesToAPerson()
        => ProviderLimitRetry.Decide(AgentFailureKinds.ModelUnavailable, "claude-code", None, 0, TimeSpan.Zero, null, Now)!
            .Kind.Should().Be(ProviderLimitRetry.Person);

    [Test]
    public void ALimitStillThereAfterAWeek_GoesToAPerson()
    {
        ProviderLimitRetry.Decide(AgentFailureKinds.QuotaExhausted, "claude-code", None, 200, ProviderLimitRetry.MaxTotalWait, null, Now)!
            .Kind.Should().Be(ProviderLimitRetry.Person);
        var last = ProviderLimitRetry.Decide(AgentFailureKinds.QuotaExhausted, "claude-code", None, 200,
            ProviderLimitRetry.MaxTotalWait - TimeSpan.FromMinutes(10), null, Now)!;
        last.Kind.Should().Be(ProviderLimitRetry.Wait);
        last.Delay.Should().Be(TimeSpan.FromMinutes(10), "the last wait ends at the cap");
    }

    [Test]
    public void TheRunnerHasOneProviderToday()
        => RunnerAgentProviders.Untried(new[] { "claude-code" }).Should().BeEmpty();

    [Test]
    public void TwoLimitedProviders_DoNotHandTheTaskBackAndForth()
    {
        var supported = new[] { "claude-code", "codex" };
        var first = ProviderLimitRetry.Decide(AgentFailureKinds.QuotaExhausted, "claude-code",
            RunnerAgentProviders.Untried(supported, new[] { "claude-code" }), 0, TimeSpan.Zero, null, Now)!;
        first.Kind.Should().Be(ProviderLimitRetry.Switch);
        first.Provider.Should().Be("codex");

        var second = ProviderLimitRetry.Decide(AgentFailureKinds.QuotaExhausted, "codex",
            RunnerAgentProviders.Untried(supported, new[] { "claude-code", "codex" }), 0, TimeSpan.Zero, null, Now)!;
        second.Kind.Should().Be(ProviderLimitRetry.Wait, "every provider is limited, so the task waits");
    }

    [Test]
    public void EventNames_HaveTheCanonicalShape()
        => ProviderLimitEventTypes.All.Should().OnlyContain(t =>
            System.Text.RegularExpressions.Regex.IsMatch(t, @"^[A-Z][A-Z0-9_]*(\.[A-Z][A-Z0-9_]*){2,3}$"));

    [Test]
    public void AResetTimeInTheRunsError_IsWhatTheWaitIsBasedOn()
    {
        var resetAt = ProviderLimitRetry.ResetAt("Claude AI usage limit reached · resets in 3h 20m", Now);
        resetAt.Should().Be(Now.AddHours(3).AddMinutes(20));

        var step = ProviderLimitRetry.Decide(AgentFailureKinds.QuotaExhausted, "claude-code", None, 0, TimeSpan.Zero, resetAt, Now)!;
        step.Basis.Should().Be("reset_time");
        step.Delay.Should().Be(TimeSpan.FromHours(3) + TimeSpan.FromMinutes(20) + TimeSpan.FromSeconds(30));

        ProviderLimitRetry.ResetAt("Claude AI usage limit reached", Now).Should().BeNull("the error says no time");
    }
}
