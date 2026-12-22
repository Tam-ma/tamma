using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>Only a reply with the complete published shape is used. Every other one goes to a person.</summary>
[TestFixture]
public class OrchestratorAcceptanceReplyTests
{
    private static OrchestratorTurnOutcome Read(string reply) => OrchestratorOutcomeParser.ParseAcceptanceOutcome(reply);

    private static string Self(string decision) => $$"""{"routing":"decide-self","decision":{{decision}},"reasoningSummary":"made up"}""";

    [Test]
    public void EveryCompleteReply_IsRead()
    {
        Read(Self("""{"kind":"accept"}""")).Should().Be(new OrchestratorTurnOutcome.DecideSelf(new AcceptanceDecision.Accept(), "made up"));
        Read(Self("""{"kind":"request-revision","notes":"n"}""")).Should().Be(new OrchestratorTurnOutcome.DecideSelf(new AcceptanceDecision.RequestRevision("n"), "made up"));
        Read(Self("""{"kind":"escalate","reason":"human-required","detail":"d"}"""))
            .Should().Be(new OrchestratorTurnOutcome.DecideSelf(new AcceptanceDecision.Escalate(AcceptanceEscalationReason.HumanRequired, "d"), "made up"));
        foreach (var role in new[] { "owner", "admin", "member" })
            Read($$"""{"routing":"assign-to-role","roleWire":"{{role}}","basis":"repo-access","reasoningSummary":"made up"}""")
                .Should().Be(new OrchestratorTurnOutcome.AssignToRole(role, AssignmentBasis.RepoAccess, "made up"));
        Read("""{"routing":"assign-to-role","roleWire":"admin","basis":"initiator","reasoningSummary":"made up"}""")
            .Should().Be(new OrchestratorTurnOutcome.AssignToRole("admin", AssignmentBasis.Initiator, "made up"));
    }

    [Test]
    public void ACodeFence_AndEmptyFieldsOfOtherKinds_AreFine()
        => Read("```json\n" + Self("""{"kind":"accept","notes":null,"reason":"","detail":null}""") + "\n```")
            .Should().BeOfType<OrchestratorTurnOutcome.DecideSelf>().Which.Decision.Should().BeOfType<AcceptanceDecision.Accept>();

    // no reasoning
    [TestCase("""{"routing":"decide-self","decision":{"kind":"accept"}}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":" "}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":7}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"accept"},"reasoning":"x"}""")]
    [TestCase("""{"routing":"assign-to-role","roleWire":"admin","basis":"initiator"}""")]
    // another routing or kind
    [TestCase("""{"decision":{"kind":"accept"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"DECIDE-SELF","decision":{"kind":"accept"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":"accept","reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"Accept"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"reject","reason":"x"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{},"reasoningSummary":"x"}""")]
    // a decision that says two things, or half of one
    [TestCase("""{"routing":"decide-self","decision":{"kind":"accept","notes":"fix it"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"accept","notes":["fix it"]},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"accept","reason":"human-required","detail":"x"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"request-revision"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"request-revision","notes":"n","detail":"d"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"escalate","reason":"human-required"},"reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"decide-self","decision":{"kind":"escalate","reason":"no-such-reason","detail":"d"},"reasoningSummary":"x"}""")]
    // an incomplete or unknown handover
    [TestCase("""{"routing":"assign-to-role","basis":"initiator","reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"assign-to-role","roleWire":"architect","basis":"initiator","reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"assign-to-role","roleWire":"admin","reasoningSummary":"x"}""")]
    [TestCase("""{"routing":"assign-to-role","roleWire":"admin","basis":"other","reasoningSummary":"x"}""")]
    // not a reply
    [TestCase("""I accept. {"routing":"decide-self","decision":{"kind":"accept"},"reasoningSummary":"x"}""")]
    [TestCase("[]")]
    [TestCase("")]
    public void AnythingElse_GoesToAPerson(string reply)
        => Read(reply).Should().BeOfType<OrchestratorTurnOutcome.DecideSelf>()
            .Which.Decision.Should().BeOfType<AcceptanceDecision.Escalate>()
            .Which.Reason.Should().Be(AcceptanceEscalationReason.AcceptorJudgment);
}
