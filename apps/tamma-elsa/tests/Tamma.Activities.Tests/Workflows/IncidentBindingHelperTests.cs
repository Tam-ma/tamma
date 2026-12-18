using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-22 (review H2) — which incident a run works on. Accepted documents and the rollback
/// are keyed on this id, so two incidents must never share one: an id with no anchor used to
/// fall back to <c>{repo}#0</c>, and a second incident then reused the first one's documents and
/// rollback and reported resolved.
/// </summary>
[TestFixture]
public class IncidentBindingHelperTests
{
    [Test]
    public void AGivenIncidentId_IsKept_SoARunCanBeResumed()
        => IncidentBindingHelper.ResolveIncidentId(" inc-42 ", "acme/shop#7", "acme/shop", 7, "a1", "run-1").Should().Be("inc-42");

    [Test]
    public void NoAnchor_IsTheRunsOwnIncident_NotRepoHashZero()
    {
        var first = IncidentBindingHelper.ResolveIncidentId(null, null, "acme/shop", 0, null, "run-1");
        var second = IncidentBindingHelper.ResolveIncidentId(null, null, "acme/shop", 0, null, "run-2");

        first.Should().Be("incident#run-1");
        second.Should().NotBe(first);
        first.Should().NotContain("#0");
    }

    [Test]
    public void ARecurrenceOnTheSameIssue_IsANewIncident_UnderThatIssue()
    {
        var first = IncidentBindingHelper.ResolveIncidentId(null, null, "acme/shop", 7, null, "run-1");
        var again = IncidentBindingHelper.ResolveIncidentId(null, null, "acme/shop", 7, null, "run-2");

        first.Should().Be("acme/shop#7#incident-run-1");
        again.Should().NotBe(first).And.StartWith("acme/shop#7#");
    }

    [Test]
    public void ARecurrenceOfTheSameAlert_IsANewIncident()
    {
        var first = IncidentBindingHelper.ResolveIncidentId(null, null, "acme/shop", 0, "alert-9", "run-1");
        var again = IncidentBindingHelper.ResolveIncidentId(null, null, "acme/shop", 0, "alert-9", "run-2");

        first.Should().Be("incident#alert-9#incident-run-1");
        again.Should().NotBe(first);
    }

    [Test]
    public void AGivenIssueId_IsTheAnchor()
        => IncidentBindingHelper.ResolveIncidentId(null, "acme/shop#12", "acme/shop", 0, null, "run-1")
            .Should().Be("acme/shop#12#incident-run-1");

    [Test]
    public void AnEmptyRunKey_StillGivesAFreshIncident()
    {
        var a = IncidentBindingHelper.ResolveIncidentId(null, null, "acme/shop", 0, null, "");
        var b = IncidentBindingHelper.ResolveIncidentId(null, null, "acme/shop", 0, null, "");
        a.Should().StartWith("incident#").And.NotBe(b);
    }
}
