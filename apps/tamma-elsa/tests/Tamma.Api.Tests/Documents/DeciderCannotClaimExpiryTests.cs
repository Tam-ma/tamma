using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Documents;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Tests.Documents;

/// <summary>
/// Story 41-22 (review F2) — only the decision wait's own timer may say a decision window
/// expired, because only it also emits <c>APPROVAL.DECISION.EXPIRED</c>. A person (the REST
/// decision route) or the orchestrator agent that sends the reason <c>decision-expired</c> is
/// read as escalating on its own judgment, so the audit trail never claims an expiry that did
/// not happen.
/// </summary>
[TestFixture]
public class DeciderCannotClaimExpiryTests
{
    [TestCase("decision-expired")]
    [TestCase(" Decision-Expired ")]
    public void APerson_SayingTheWindowExpired_EscalatesOnTheirOwnJudgment(string reason)
    {
        var decision = DocumentDecisionSubmissionService.BuildDecision(
            new DocumentDecisionEndpoints.DecisionRequest("escalate", null, reason, "too slow", null));

        decision.Should().BeOfType<AcceptanceDecision.Escalate>()
            .Which.Reason.Should().Be(AcceptanceEscalationReason.AcceptorJudgment);
    }

    [Test]
    public void APerson_GivingAnotherReason_KeepsIt()
    {
        var decision = DocumentDecisionSubmissionService.BuildDecision(
            new DocumentDecisionEndpoints.DecisionRequest("escalate", null, "reject-requires-human", null, null));

        decision.Should().BeOfType<AcceptanceDecision.Escalate>()
            .Which.Reason.Should().Be(AcceptanceEscalationReason.RejectRequiresHuman);
    }

    [Test]
    public void TheAgent_SayingTheWindowExpired_EscalatesOnItsOwnJudgment()
    {
        var outcome = OrchestratorOutcomeParser.ParseAcceptanceOutcome(
            """{"routing":"decide-self","reasoningSummary":"nobody answered","decision":{"kind":"escalate","reason":"decision-expired","detail":"waited"}}""");

        outcome.Should().BeOfType<OrchestratorTurnOutcome.DecideSelf>()
            .Which.Decision.Should().BeOfType<AcceptanceDecision.Escalate>()
            .Which.Reason.Should().Be(AcceptanceEscalationReason.AcceptorJudgment);
    }

    [Test]
    public void TheAgent_GivingAnotherReason_KeepsIt()
    {
        var outcome = OrchestratorOutcomeParser.ParseAcceptanceOutcome(
            """{"routing":"decide-self","reasoningSummary":"x","decision":{"kind":"escalate","reason":"rounds-exhausted","detail":"x"}}""");

        outcome.Should().BeOfType<OrchestratorTurnOutcome.DecideSelf>()
            .Which.Decision.Should().BeOfType<AcceptanceDecision.Escalate>()
            .Which.Reason.Should().Be(AcceptanceEscalationReason.RoundsExhausted);
    }
}
