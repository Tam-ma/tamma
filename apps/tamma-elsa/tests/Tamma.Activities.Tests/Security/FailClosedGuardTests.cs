using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Tests.Security;

/// <summary>
/// Tests that circuit breaker and budget check helpers fail closed (deny)
/// when exceptions occur, rather than failing open (allow).
/// They call LlmCallWorkflow's own gates (internal, visible to this assembly), so a change to
/// the live gate is what these tests check, not a copy of it.
/// </summary>
[TestFixture]
public class FailClosedGuardTests
{
    // =====================================================================
    // IsCircuitBreakerOpen fail-closed tests
    // =====================================================================

    [Test]
    public void IsCircuitBreakerOpen_MalformedJson_ReturnsTrue()
    {
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", "THIS IS NOT JSON");
        result.Should().BeTrue("fail-closed: when check throws, circuit should be treated as open");
    }

    [Test]
    public void IsCircuitBreakerOpen_NullProvider_ReturnsFalse()
    {
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen(null, "{}");
        result.Should().BeFalse("null provider means no check needed");
    }

    [Test]
    public void IsCircuitBreakerOpen_NullStatesJson_ReturnsFalse()
    {
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", null);
        result.Should().BeFalse("null states means no check needed");
    }

    [Test]
    public void IsCircuitBreakerOpen_EmptyProvider_ReturnsFalse()
    {
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("", "{}");
        result.Should().BeFalse("empty provider means no check needed");
    }

    [Test]
    public void IsCircuitBreakerOpen_CircuitActuallyClosed_ReturnsFalse()
    {
        var states = new Dictionary<string, CircuitBreakerState>
        {
            ["anthropic"] = new() { ProviderName = "anthropic", Status = CircuitBreakerStatus.Closed }
        };
        var json = JsonSerializer.Serialize(states);
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json);
        result.Should().BeFalse("circuit is genuinely closed");
    }

    [Test]
    public void IsCircuitBreakerOpen_CircuitActuallyOpen_ReturnsTrue()
    {
        var states = new Dictionary<string, CircuitBreakerState>
        {
            ["anthropic"] = new()
            {
                ProviderName = "anthropic",
                Status = CircuitBreakerStatus.Open,
                OpenedAtUtc = DateTime.UtcNow
            }
        };
        var json = JsonSerializer.Serialize(states);
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json);
        result.Should().BeTrue("circuit is genuinely open");
    }

    [Test]
    public void IsCircuitBreakerOpen_ProviderNotInStates_ReturnsFalse()
    {
        var states = new Dictionary<string, CircuitBreakerState>
        {
            ["openai"] = new() { ProviderName = "openai", Status = CircuitBreakerStatus.Open, OpenedAtUtc = DateTime.UtcNow }
        };
        var json = JsonSerializer.Serialize(states);
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json);
        result.Should().BeFalse("provider not tracked yet, treat as closed");
    }

    [Test]
    public void IsCircuitBreakerOpen_CooldownElapsed_ReturnsFalse()
    {
        var states = new Dictionary<string, CircuitBreakerState>
        {
            ["anthropic"] = new()
            {
                ProviderName = "anthropic",
                Status = CircuitBreakerStatus.Open,
                OpenedAtUtc = DateTime.UtcNow.AddSeconds(-600), // 10 minutes ago
                CooldownPeriod = TimeSpan.FromSeconds(300) // 5 minute cooldown
            }
        };
        var json = JsonSerializer.Serialize(states);
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsCircuitBreakerOpen("anthropic", json);
        result.Should().BeFalse("cooldown elapsed, allow half-open probe");
    }

    // =====================================================================
    // IsBudgetExhausted fail-closed tests
    // =====================================================================

    [Test]
    public void IsBudgetExhausted_MalformedJson_ReturnsTrue()
    {
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsBudgetExhausted("NOT JSON AT ALL");
        result.Should().BeTrue("fail-closed: when check throws, budget should be treated as exhausted");
    }

    [Test]
    public void IsBudgetExhausted_NullJson_ReturnsFalse()
    {
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsBudgetExhausted(null);
        result.Should().BeFalse("null budget means no cap configured");
    }

    [Test]
    public void IsBudgetExhausted_EmptyJson_ReturnsFalse()
    {
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsBudgetExhausted("");
        result.Should().BeFalse("empty budget means no cap configured");
    }

    [Test]
    public void IsBudgetExhausted_WithinBudget_ReturnsFalse()
    {
        var budget = new BudgetState { CapUsd = 10m, SpentUsd = 5m };
        var json = JsonSerializer.Serialize(budget);
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsBudgetExhausted(json);
        result.Should().BeFalse("within budget");
    }

    [Test]
    public void IsBudgetExhausted_OverBudget_ReturnsTrue()
    {
        var budget = new BudgetState { CapUsd = 10m, SpentUsd = 15m };
        var json = JsonSerializer.Serialize(budget);
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsBudgetExhausted(json);
        result.Should().BeTrue("over budget");
    }

    [Test]
    public void IsBudgetExhausted_ExactlyAtCap_ReturnsTrue()
    {
        var budget = new BudgetState { CapUsd = 10m, SpentUsd = 10m };
        var json = JsonSerializer.Serialize(budget);
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsBudgetExhausted(json);
        result.Should().BeTrue("exactly at cap means exhausted");
    }

    [Test]
    public void IsBudgetExhausted_NoCap_ReturnsFalse()
    {
        var budget = new BudgetState { CapUsd = 0m, SpentUsd = 100m };
        var json = JsonSerializer.Serialize(budget);
        var result = Tamma.ElsaServer.Workflows.LlmCallWorkflow.IsBudgetExhausted(json);
        result.Should().BeFalse("zero cap means unlimited");
    }
}
