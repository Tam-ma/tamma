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

    [TestCase(PastDue, 403, true)]
    [TestCase("PROVIDER_ERROR: Not logged in · Please run /login", 400, true)]
    [TestCase("ERROR: Your account has been suspended.", 500, true)]
    [TestCase("TENANT_NOT_ENTITLED: payment is past due on the Tamma plan", 403, false)]
    [TestCase("QUOTA_EXHAUSTED: You've hit your usage limit", 402, false)]
    [TestCase("PROVIDER_ERROR: 503 upstream", 503, false)]
    public void AnAccountRefusal_OpensTheBreakerAtOnce_ForABoundedTime(string error, int status, bool refused)
    {
        var states = new Dictionary<string, CircuitBreakerState>();
        var diag = new ProviderAttemptDiagnostic
        {
            ProviderName = "anthropic", Succeeded = false, ErrorMessage = error, FailureCode = "transport", HttpStatusCode = status,
        };

        states = RecordDiagnosticsInlineActivity.RecordAttempt(states, "anthropic", diag);

        if (refused)
        {
            var st = states["anthropic"];
            st.Status.Should().Be(CircuitBreakerStatus.Open, "the same account only fails again");
            st.HoldUntilUtc.Should().BeCloseTo(DateTime.UtcNow + Tamma.Core.Text.AccountRefusal.Hold, TimeSpan.FromSeconds(5));
            // Through the workflow's own gate (LlmCallWorkflow's "Circuit Breaker Open?").
            var json = CheckCircuitBreakerActivity.SerializeStates(states);
            Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json, DateTime.UtcNow.AddMinutes(6))
                .Should().BeTrue("the hold is 30 minutes, not the 5-minute cooldown");
            Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json, DateTime.UtcNow.AddMinutes(29)).Should().BeTrue();
            Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json, DateTime.UtcNow.AddMinutes(31))
                .Should().BeFalse("it is tried again once the hold is over");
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

    [Test]
    public void APlainKeyRefusal_OpensTheBreakerAtOnce()
    {
        var states = RecordDiagnosticsInlineActivity.RecordAttempt(new Dictionary<string, CircuitBreakerState>(), "anthropic",
            new ProviderAttemptDiagnostic
            {
                ProviderName = "anthropic", Succeeded = false, HttpStatusCode = 401,
                ErrorMessage = "PROVIDER_ERROR: {\"error\":{\"type\":\"authentication_error\",\"message\":\"invalid x-api-key\"}}",
            });

        states["anthropic"].Status.Should().Be(CircuitBreakerStatus.Open);
    }

    [Test]
    public void TheHold_DoesNotStickAsTheCooldown()
    {
        var states = RecordDiagnosticsInlineActivity.RecordAttempt(new Dictionary<string, CircuitBreakerState>(), "anthropic",
            new ProviderAttemptDiagnostic { ProviderName = "anthropic", Succeeded = false, ErrorMessage = PastDue, FailureCode = "transport" });
        states["anthropic"].CooldownPeriod.Should().Be(TimeSpan.FromSeconds(300), "the normal cooldown is kept");

        states = CheckCircuitBreakerActivity.RecordSuccess(states, "anthropic");
        states["anthropic"].HoldUntilUtc.Should().BeNull("the account worked again");
        for (var i = 0; i < 5; i++)
            states = CheckCircuitBreakerActivity.RecordFailure(states, "anthropic");
        var json = CheckCircuitBreakerActivity.SerializeStates(states);
        Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json, DateTime.UtcNow.AddSeconds(240))
            .Should().BeTrue("an ordinary trip is open for its cooldown");
        Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json, DateTime.UtcNow.AddSeconds(301))
            .Should().BeFalse("an ordinary trip waits the normal cooldown, not the hold");
    }

    [Test]
    public void TheNextProvider_ReadsTheBreakerAsTheLiveGateDoes()
    {
        var chain = new[] { "google", "anthropic", "openai" };
        var cooledDown = new Dictionary<string, CircuitBreakerState>
        {
            ["anthropic"] = new() { ProviderName = "anthropic", Status = CircuitBreakerStatus.Open, OpenedAtUtc = DateTime.UtcNow.AddMinutes(-6) },
        };
        RecordDiagnosticsInlineActivity.NextProvider(chain, "google", cooledDown)
            .Should().Be("anthropic", "its cooldown has passed, so the gate lets it through");

        var held = CheckCircuitBreakerActivity.OpenFor(new Dictionary<string, CircuitBreakerState>(), "anthropic", Tamma.Core.Text.AccountRefusal.Hold);
        held["anthropic"].OpenedAtUtc = DateTime.UtcNow.AddMinutes(-6);
        RecordDiagnosticsInlineActivity.NextProvider(chain, "google", held)
            .Should().Be("openai", "a refusal's hold lasts 30 minutes");
    }
}
