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
}
