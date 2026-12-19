using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Tests.LlmCall;

/// <summary>
/// Port of tamma-desktop #630: a failed call's report names the provider the work moves to
/// next, so the Orchestrator can say "I'll use X meanwhile".
/// </summary>
[TestFixture]
public class ProviderHealthReportTests
{
    private static readonly Dictionary<string, CircuitBreakerState> NoneOpen = new();

    [Test]
    public void TheNextProvider_IsTheOneAfterTheFailedOne()
    {
        RecordDiagnosticsInlineActivity.NextProvider(new List<string> { "anthropic", "openai", "google" }, "anthropic", NoneOpen)
            .Should().Be("openai");
        RecordDiagnosticsInlineActivity.NextProvider(new List<string> { "anthropic", "openai" }, "openai", NoneOpen)
            .Should().BeNull("nothing is left after the last one");
    }

    [Test]
    public void AProviderWhoseBreakerIsOpen_IsSkipped()
    {
        var open = new Dictionary<string, CircuitBreakerState>
        {
            ["openai"] = new() { ProviderName = "openai", Status = CircuitBreakerStatus.Open },
        };
        RecordDiagnosticsInlineActivity.NextProvider(new[] { "anthropic", "openai", "google" }, "anthropic", open)
            .Should().Be("google");
    }

    [Test]
    public void APersistedChain_ReadsAsJson()
    {
        var chain = JsonDocument.Parse("""["anthropic","openai"]""").RootElement;
        RecordDiagnosticsInlineActivity.NextProvider(chain, "anthropic", NoneOpen).Should().Be("openai");
        RecordDiagnosticsInlineActivity.NextProvider(null, "anthropic", NoneOpen).Should().BeNull();
        RecordDiagnosticsInlineActivity.NextProvider(new[] { "openai" }, "anthropic", NoneOpen).Should().BeNull("the failed provider is not in it");
    }

    [TestCase("TENANT_NOT_ENTITLED: no plan", null, false)]
    [TestCase("BUDGET_EXCEEDED: cap reached", "budget", false)]
    [TestCase("LOOP_EXHAUSTED: 40 turns", null, false)]
    [TestCase("CONTENT_VALIDATION_FAILED: bad doc", "content_validation", false)]
    [TestCase("QUOTA_EXHAUSTED: credits used up", "quota", true)]
    [TestCase("PROVIDER_ERROR: 503 upstream", "transport", true)]
    [TestCase(null, "transport", true)]
    public void OnlyTheProvidersOwnFailures_AreReported(string? error, string? code, bool reported)
    {
        RecordDiagnosticsInlineActivity.IsProvidersOwnFailure(new ProviderAttemptDiagnostic
        {
            ProviderName = "anthropic", Succeeded = false, ErrorMessage = error, FailureCode = code, HttpStatusCode = 403,
        }).Should().Be(reported);
    }

    [Test]
    public void ALostSuccessReport_IsSentAgainAtTheNextSuccess()
    {
        var key = $"{Guid.NewGuid():N}|anthropic";
        var now = DateTime.UtcNow;
        RecordDiagnosticsInlineActivity.ShouldReportSuccess(key, now).Should().BeTrue("nothing was reported yet");
        RecordDiagnosticsInlineActivity.SuccessReported(key, now, delivered: true);
        RecordDiagnosticsInlineActivity.ShouldReportSuccess(key, now.AddSeconds(10)).Should().BeFalse("quiet for a minute");

        RecordDiagnosticsInlineActivity.FailureReported(key);
        RecordDiagnosticsInlineActivity.ShouldReportSuccess(key, now.AddSeconds(20)).Should().BeTrue("a failure was reported since");
        RecordDiagnosticsInlineActivity.SuccessReported(key, now.AddSeconds(20), delivered: false);
        RecordDiagnosticsInlineActivity.ShouldReportSuccess(key, now.AddSeconds(21)).Should().BeTrue("the report that ends it was lost");
        RecordDiagnosticsInlineActivity.SuccessReported(key, now.AddSeconds(21), delivered: true);
        RecordDiagnosticsInlineActivity.ShouldReportSuccess(key, now.AddSeconds(22)).Should().BeFalse();
    }

    private const string PastDue = "PROVIDER_ERROR: Claude Code can't use your Claude subscription, usually because a payment is past due · Pay or renew at https://claude.ai/settings/billing";

    [TestCase(PastDue, true)]
    [TestCase("PROVIDER_ERROR: Not logged in · Please run /login", true)]
    [TestCase("TENANT_NOT_ENTITLED: payment is past due on the Tamma plan", false)]
    [TestCase("QUOTA_EXHAUSTED: You've hit your usage limit", false)]
    [TestCase("PROVIDER_ERROR: 503 upstream", false)]
    public void AnAccountRefusal_OpensTheBreakerAtOnce_ForABoundedTime(string error, bool refused)
    {
        var states = new Dictionary<string, CircuitBreakerState>();
        var diag = new ProviderAttemptDiagnostic
        {
            ProviderName = "anthropic", Succeeded = false, ErrorMessage = error, FailureCode = "transport", HttpStatusCode = 403,
        };

        states = RecordDiagnosticsInlineActivity.RecordAttempt(states, "anthropic", diag);

        if (refused)
        {
            states["anthropic"].Status.Should().Be(CircuitBreakerStatus.Open, "the same account only fails again");
            states["anthropic"].CooldownPeriod.Should().Be(Tamma.Core.Text.AccountRefusal.Hold, "it is tried again once the hold is over");
        }
        else
        {
            states["anthropic"].Status.Should().Be(CircuitBreakerStatus.Closed, "one ordinary failure does not open it");
        }
    }

    [Test]
    public void AProviderSetAsideForARefusal_IsNotTheNextProvider()
    {
        var states = RecordDiagnosticsInlineActivity.RecordAttempt(new Dictionary<string, CircuitBreakerState>(), "openai",
            new ProviderAttemptDiagnostic { ProviderName = "openai", Succeeded = false, ErrorMessage = PastDue, FailureCode = "transport" });

        RecordDiagnosticsInlineActivity.NextProvider(new[] { "anthropic", "openai", "google" }, "anthropic", states)
            .Should().Be("google");
    }
}
