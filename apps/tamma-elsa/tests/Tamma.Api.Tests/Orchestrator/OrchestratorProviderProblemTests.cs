using System.Text.Json;
using FluentAssertions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents.Channels;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>
/// Port of tamma-desktop #630: a provider problem reaches the tenant's Orchestrator, which says
/// it in the main chat of each admin and owner, by rule with no model call, and says what it
/// does about it.
/// </summary>
[TestFixture]
public class OrchestratorProviderProblemTests
{
    [Test]
    public async Task AProblem_IsToldToEachAdmin_InTheirProviderNewsConversation_WithNoModelCall()
    {
        var rig = new OrchestratorTestHarness.Rig();
        var (ann, bo) = (Guid.NewGuid(), Guid.NewGuid());
        rig.AudienceResolver.Setup(a => a.EligibleAudienceAsync(
                It.Is<TaskRef>(t => t.TenantId == rig.TenantId && t.RepoKey == null), "admin"))
            .ReturnsAsync(new[] { new AudienceMember(ann, "admin"), new AudienceMember(bo, "owner") });

        await rig.Instance.HandleProviderProblemAsync(
            new ProviderProblem("anthropic", ProviderProblems.OutOfUsage, "openai", null));

        rig.Runner.CallCount.Should().Be(0, "provider news is told by rule");
        rig.SentToUsers.Select(s => s.Message.UserId).Should().Equal(ann, bo);
        rig.SentToUsers.Should().OnlyContain(s => s.Message.Text == "anthropic is out of usage and gave no reset time; I'll use openai meanwhile.");
        rig.SentToUsers[0].Message.ConversationId.Should().Be(OrchestratorAgentInstance.ProviderNewsConversationId(rig.TenantId, ann));
        var decision = rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.DecisionMade).Subject;
        JsonDocument.Parse(decision.Data).RootElement.GetProperty("kind").GetString().Should().Be("provider_problem");
    }

    [Test]
    public async Task WithNobodyToTell_NothingIsSent_AndTheDecisionIsUnrouted()
    {
        var rig = new OrchestratorTestHarness.Rig();
        rig.AudienceResolver.Setup(a => a.EligibleAudienceAsync(It.IsAny<TaskRef>(), "admin"))
            .ReturnsAsync(Array.Empty<AudienceMember>());

        await rig.Instance.HandleProviderProblemAsync(new ProviderProblem("anthropic", ProviderProblems.NotResponding, null, null));

        rig.SentToUsers.Should().BeEmpty();
        var decision = rig.EmittedEvents.Should().ContainSingle(e => e.Type == OrchestratorEvents.DecisionMade).Subject;
        JsonDocument.Parse(decision.Data).RootElement.GetProperty("routing").GetString().Should().Be("unrouted");
    }

    private static readonly DateTimeOffset Friday = new(2026, 12, 18, 19, 0, 0, TimeSpan.Zero);

    [TestCase(ProviderProblems.OutOfUsage, "openai", "anthropic is out of usage and gave no reset time; I'll use openai meanwhile.")]
    [TestCase(ProviderProblems.NeedsKey, "openai", "anthropic refused its key; I'll use openai meanwhile.")]
    [TestCase(ProviderProblems.NotResponding, "openai", "anthropic isn't responding; I'll use openai meanwhile.")]
    [TestCase(ProviderProblems.OutOfUsage, null, "anthropic is out of usage and gave no reset time, and no other provider in the chain is ready, so work waits until it's back. You can add another provider in Settings → Providers.")]
    [TestCase(ProviderProblems.NeedsKey, null, "anthropic refused its key, and no other provider in the chain is ready, so work waits until its key is renewed in Settings → Providers.")]
    [TestCase(ProviderProblems.PaymentDue, "openai", "anthropic can't run: a payment is past due; I'll use openai meanwhile.")]
    [TestCase(ProviderProblems.SubscriptionUnusable, "openai", "anthropic can't use its subscription; I'll use openai meanwhile.")]
    [TestCase(ProviderProblems.PaymentDue, null, "anthropic can't run: a payment is past due, and no other provider in the chain is ready, so work waits until its billing is fixed. You can add another provider in Settings → Providers.")]
    [TestCase(ProviderProblems.Back, null, "anthropic is back and ready again.")]
    public void TheText_SaysWhatTammaDoesAboutIt(string problem, string? fallback, string expected)
    {
        OrchestratorAgentInstance.ProviderProblemChatText(new ProviderProblem("anthropic", problem, fallback, null))
            .Should().Be(expected);
    }

    [Test]
    public void AKnownReturnTime_IsSaid()
    {
        OrchestratorAgentInstance.ProviderProblemChatText(new ProviderProblem("anthropic", ProviderProblems.NotResponding, "openai", Friday))
            .Should().Be("anthropic isn't responding; I'll use openai meanwhile.");
        OrchestratorAgentInstance.ProviderProblemChatText(new ProviderProblem("anthropic", ProviderProblems.OutOfUsage, "openai", Friday))
            .Should().Be("anthropic is out of usage until Fri 18 Dec 19:00 UTC; I'll use openai meanwhile.");
    }

    [Test]
    public void WithNoProviderLeft_EveryProviderIsListedWithWhy()
    {
        var down = new[]
        {
            new ProviderDown("anthropic", ProviderProblems.PaymentDue, null),
            new ProviderDown("google", ProviderProblems.NeedsKey, null),
            new ProviderDown("openai", ProviderProblems.OutOfUsage, Friday),
        };
        OrchestratorAgentInstance.ProviderProblemChatText(new ProviderProblem("anthropic", ProviderProblems.PaymentDue, null, null, down))
            .Should().Be("No provider can take work right now:\n"
                + "- anthropic: payment past due\n"
                + "- google: key refused\n"
                + "- openai: out of usage until Fri 18 Dec 19:00 UTC\n"
                + "Work waits until one is back. You can fix or add a provider in Settings → Providers.");
    }

    [Test]
    public void TheList_SaysEveryKindOfProblem_AndAMissingResetTimePlainly()
    {
        var down = new[]
        {
            new ProviderDown("anthropic", ProviderProblems.SubscriptionUnusable, null),
            new ProviderDown("google", ProviderProblems.NotResponding, Friday),
            new ProviderDown("openai", ProviderProblems.OutOfUsage, null),
        };
        OrchestratorAgentInstance.ProviderProblemChatText(new ProviderProblem("anthropic", ProviderProblems.SubscriptionUnusable, null, null, down))
            .Should().Be("No provider can take work right now:\n"
                + "- anthropic: subscription can't be used\n"
                + "- google: not responding until Fri 18 Dec 19:00 UTC\n"
                + "- openai: out of usage, no reset time given\n"
                + "Work waits until one is back. You can fix or add a provider in Settings → Providers.");
    }
}
