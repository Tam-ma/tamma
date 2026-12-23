using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Tests.Orchestrator;

/// <summary>The escalation reply is used only in its exact shape; any other closes nothing and goes to the admins with the reason.</summary>
[TestFixture]
public class OrchestratorEscalationReplyTests
{
    [TestCase("resolved", EscalationDisposition.Resolved)]
    [TestCase("overridden", EscalationDisposition.Overridden)]
    [TestCase("abandoned", EscalationDisposition.Abandoned)]
    public void AFlatDisposition_IsRead(string wire, EscalationDisposition expected)
        => OrchestratorOutcomeParser.ParseEscalationOutcome($$"""{"routing":"disposition","disposition":"{{wire}}","note":"n","reasoningSummary":"why"}""")
            .Should().Be(new OrchestratorTurnOutcome.DispositionEscalation(expected, "n", "why"));

    [Test]
    public void ADispositionWithoutANote_RecordsTheReasoning()
        => OrchestratorOutcomeParser.ParseEscalationOutcome("""{"routing":"disposition","disposition":"resolved","reasoningSummary":"why"}""")
            .Should().Be(new OrchestratorTurnOutcome.DispositionEscalation(EscalationDisposition.Resolved, "why", "why"));

    [Test]
    public void AFlatHandover_IsRead()
        => OrchestratorOutcomeParser.ParseEscalationOutcome("""{"routing":"assign-to-role","roleWire":"member","basis":"initiator","reasoningSummary":"why"}""")
            .Should().Be(new OrchestratorTurnOutcome.AssignToRole("member", AssignmentBasis.Initiator, "why"));

    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("""{"disposition":"resolved","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"other","disposition":"resolved","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":"closed","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":{"kind":"resolved"},"reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":"resolved"}""")]
    [TestCase("""{"routing":"disposition","disposition":"resolved","roleWire":"admin","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"assign-to-role","roleWire":"architect","basis":"repo-access","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"assign-to-role","roleWire":"member","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"assign-to-role","roleWire":"member","basis":"initiator","disposition":"resolved","reasoningSummary":"why"}""")]
    // A field of the other shape counts also when it is null or empty.
    [TestCase("""{"routing":"disposition","disposition":"resolved","roleWire":null,"reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":"resolved","basis":"","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"assign-to-role","roleWire":"member","basis":"initiator","note":null,"reasoningSummary":"why"}""")]
    // The same field twice, with the same value or another, also when one name is written with an escape.
    [TestCase("""{"routing":"assign-to-role","routing":"disposition","disposition":"resolved","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":"abandoned","disposition":"resolved","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":"abandoned","d\u0069sposition":"resolved","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","routing":"disposition","disposition":"resolved","reasoningSummary":"why"}""")]
    // A field nobody published, and a field of the wrong type.
    [TestCase("""{"routing":"disposition","disposition":"resolved","confidence":"low","reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":"resolved","note":null,"reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":"resolved","note":7,"reasoningSummary":"why"}""")]
    [TestCase("""{"routing":"disposition","disposition":"resolved","reasoningSummary":["why"]}""")]
    public void AnyOtherReply_IsRefused_AndClosesNothing(string reply)
    {
        var outcome = OrchestratorOutcomeParser.ParseEscalationOutcome(reply).Should().BeOfType<OrchestratorTurnOutcome.AssignToRole>().Subject;

        outcome.RoleWire.Should().Be("admin");
        outcome.RefusedReply.Should().NotBeNullOrWhiteSpace();
        outcome.ReasoningSummary.Should().Contain(outcome.RefusedReply);
    }
}
