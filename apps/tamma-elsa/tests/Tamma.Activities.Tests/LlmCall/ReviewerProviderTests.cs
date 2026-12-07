using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.LlmCall;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.LlmCall;

/// <summary>
/// Reviews on another provider than the author (port of Desktop #503): the chain order a reviewer
/// tries, and the record of which provider reviewed.
/// </summary>
[TestFixture]
public class ReviewerProviderTests
{
    [Test]
    public void TheAuthorsProvider_MovesToTheEnd_AndNothingIsDropped()
    {
        LlmProviderChainHelper.PreferOtherThan(new[] { "anthropic", "openai", "openrouter" }, "Anthropic")
            .Should().Equal("openai", "openrouter", "anthropic");
        LlmProviderChainHelper.PreferOtherThan(new[] { "anthropic", "openai" }, "")
            .Should().Equal("anthropic", "openai");
        LlmProviderChainHelper.PreferOtherThan(new[] { "anthropic" }, "anthropic")
            .Should().Equal("anthropic");
    }

    [Test]
    public void TheTenantsOtherProviders_AreAddedBeforeTheAuthors_AndOnlyAdd()
    {
        var allow = new Tamma.Activities.Security.ProviderAllowlist();
        LlmProviderChainHelper.PreferOtherThan(new[] { "anthropic" }, new[] { "anthropic", "gemini", "openai" }, "anthropic", allow)
            .Should().Equal("gemini", "openai", "anthropic");
        LlmProviderChainHelper.PreferOtherThan(new[] { "anthropic", "openrouter" }, new[] { "openai" }, "anthropic", allow)
            .Should().Equal("openrouter", "openai", "anthropic"); // a chain provider missing from the list is kept
        LlmProviderChainHelper.PreferOtherThan(new[] { "anthropic" }, null, "anthropic", allow)
            .Should().Equal("anthropic");
        LlmProviderChainHelper.AsNames(System.Text.Json.JsonDocument.Parse("[\"openai\"]").RootElement)
            .Should().Equal("openai");
        LlmProviderChainHelper.PreferOtherThan(new[] { "anthropic" }, new[] { "not-a-provider" }, "anthropic", allow)
            .Should().Equal("anthropic"); // a provider outside the allowlist is never added
        LlmProviderChainHelper.PreferOtherThan(new[] { "anthropic" }, new[] { "openai" }, "", allow)
            .Should().Equal("anthropic"); // only a reviewer's chain grows
    }

    [Test]
    public void AReviewOnAnotherProvider_IsRecordedAsIndependent()
    {
        var evt = RecordReviewerProviderActivity.Build("anthropic", "openai", new[] { "openai", "anthropic" },
            "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01", "issue-1", "architect");

        evt.EventType.Should().Be(ReviewerProviderEvents.Recorded);
        evt.Data["independent"].Should().Be(true);
        evt.Data["sameProviderFallback"].Should().Be(false);
        evt.Status.Should().Be("info");
        evt.Tags!["tenantId"].Should().Be("7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01");
    }

    [Test]
    public void AReviewOnALocalProviderThatReportsNoModel_IsWeakFallback()
    {
        // Review of #675: an unreported model on a local provider fails closed.
        var evt = RecordReviewerProviderActivity.Build("anthropic", "ollama", new[] { "ollama" }, null, null, "architect", modelUsed: "");

        evt.Data["independence"].Should().Be("weak_fallback");
        evt.Data["independent"].Should().Be(false);
    }

    [Test]
    public void AReviewOnAWeakModel_IsRecordedAsWeakFallback_EvenOnAnotherProvider()
    {
        // Port of Desktop #540: independence is never bought with a weak model.
        var evt = RecordReviewerProviderActivity.Build("anthropic", "ollama", new[] { "ollama", "anthropic" },
            null, null, "architect", modelUsed: "qwen2.5:7b");

        evt.Data["independence"].Should().Be("weak_fallback");
        evt.Data["weakModel"].Should().Be(true);
        evt.Data["independent"].Should().Be(false);
        evt.Data["reviewerModel"].Should().Be("qwen2.5:7b");
        evt.Status.Should().Be("warning");
    }

    [Test]
    public void EachReviewRecordsItsIndependenceClass()
    {
        RecordReviewerProviderActivity.Build("anthropic", "openai", new[] { "openai" }, null, null, "architect", "gpt-4o")
            .Data["independence"].Should().Be("cross_provider");
        RecordReviewerProviderActivity.Build("anthropic", "anthropic", new[] { "anthropic" }, null, null, "architect", "claude-sonnet-4")
            .Data["independence"].Should().Be("same_provider");
        RecordReviewerProviderActivity.Build("anthropic", "", new[] { "anthropic" }, null, null, "architect")
            .Data["independence"].Should().Be("review_failed");
    }

    [Test]
    public void AReviewOnTheAuthorsProvider_IsRecordedAsSameProviderFallback()
    {
        var onlyOne = RecordReviewerProviderActivity.Build("anthropic", "anthropic", new[] { "anthropic" }, null, null, "architect");
        onlyOne.Data["sameProviderFallback"].Should().Be(true);
        onlyOne.Data["independent"].Should().Be(false);
        onlyOne.Data["otherProviderInChain"].Should().Be(false, "the reviewer's chain has no other provider");
        onlyOne.Status.Should().Be("warning");

        var othersFailed = RecordReviewerProviderActivity.Build("anthropic", "anthropic", new[] { "openai", "anthropic" }, null, null, "architect");
        othersFailed.Data["otherProviderInChain"].Should().Be(true, "another provider was tried and failed");
    }

    [Test]
    public void AReviewWhereEveryProviderFailed_IsAnErrorRow_NotAnIndependentReview()
    {
        var evt = RecordReviewerProviderActivity.Build("anthropic", "", new[] { "openai", "anthropic" }, null, null, "architect");
        evt.Status.Should().Be("error");
        evt.Data["reviewFailed"].Should().Be(true);
        evt.Data["independent"].Should().Be(false);
        evt.Data["sameProviderFallback"].Should().Be(false);
    }

    [Test]
    public void TheProduceResult_GivesTheAuthorsProvider()
    {
        DocumentLifecycleHelper.ReadProviderUsed(new Dictionary<string, object> { ["providerUsed"] = "openai" }).Should().Be("openai");
        DocumentLifecycleHelper.ReadProviderUsed(new Dictionary<string, object>()).Should().Be("");
        DocumentLifecycleHelper.ReadProviderUsed(null).Should().Be("");
        // A result read back from the persisted workflow state holds JSON elements.
        var persisted = System.Text.Json.JsonSerializer.Deserialize<Dictionary<string, object>>("{\"providerUsed\":\"gemini\"}")!;
        DocumentLifecycleHelper.ReadProviderUsed(persisted).Should().Be("gemini");
    }
}
