using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;

namespace Tamma.Activities.Tests.LlmCall;

/// <summary>
/// Review of the #621 port: the mediated single-shot path can run tools (the API ignores
/// <c>enableToolLoop</c>), so a workspace-only attempt that ran out is handed over there too,
/// and each later provider gets the prompt with every record so far.
/// </summary>
[TestFixture]
public class MediatedLlmTextHandoverTests
{
    private static readonly LlmCallApiRequest Request = new() { Role = "developer", Prompt = "implement fix", Provider = "anthropic" };

    [Test]
    public void TheNextProvider_GetsThePromptWithEachRecordSoFar()
    {
        var handovers = new List<string>();
        var first = MediatedLlmText.Next(Request, new LlmCallApiResponse { Success = false, Handover = "## A" }, handovers, "openai");
        first.Provider.Should().Be("openai");
        first.Prompt.Should().StartWith("implement fix").And.Contain("## A");

        var second = MediatedLlmText.Next(Request, new LlmCallApiResponse { Success = false, Handover = "## B" }, handovers, null);
        second.Provider.Should().BeNull();
        second.Prompt.Should().Contain("## A").And.Contain("## B");
        second.Prompt.IndexOf("## A", StringComparison.Ordinal).Should().BeLessThan(second.Prompt.IndexOf("## B", StringComparison.Ordinal));
    }

    [Test]
    public void AFailureWithNoRecord_SendsThePromptUnchanged()
    {
        var next = MediatedLlmText.Next(Request, new LlmCallApiResponse { Success = false }, new List<string>(), "openai");
        next.Should().Be(Request with { Provider = "openai" });
    }
}
