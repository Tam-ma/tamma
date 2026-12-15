using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-14 — the pure helper behind <c>exploratory-charter</c>. Every function is total and
/// fails closed: a missing or unreadable upstream body gives the empty value, never a throw.
/// </summary>
[TestFixture]
public class ExploratoryCharterBindingHelperTests
{
    private const string TestPlan = """{"scope":"CSV export","strategyLines":[{"description":"round-trip"}]}""";
    private const string Criteria = """{"criteria":[{"id":"AC-1"}]}""";

    [Test]
    public void LifecycleIssueId_IsScopedToThisProducer()
    {
        // findings has other producers (research, triage-context-gathering) and the accepted read has
        // no producer filter, so a charter keyed on the bare issue would re-enter on their documents.
        ExploratoryCharterBindingHelper.LifecycleIssueId("acme/shop#7").Should().Be("acme/shop#7#exploratory-charter");
    }

    [Test]
    public void ContextFindings_LabelsBothConsumedDocuments()
    {
        var text = ExploratoryCharterBindingHelper.BuildContextFindings(TestPlan, Criteria);

        text.Should().StartWith("## Accepted Test Plan\n" + TestPlan);
        text.Should().Contain("\n\n## Accepted Acceptance Criteria\n" + Criteria);
    }

    [TestCase(null, null)]
    [TestCase("{}", "  ")]
    [TestCase("null", "[]")]
    public void ContextFindings_IsEmpty_WhenNeitherDocumentWasAccepted(string? plan, string? criteria)
        => ExploratoryCharterBindingHelper.BuildContextFindings(plan, criteria).Should().BeEmpty();

    [Test]
    public void ContextFindings_CarriesOnlyWhatExists()
        => ExploratoryCharterBindingHelper.BuildContextFindings("{}", Criteria)
            .Should().Be("## Accepted Acceptance Criteria\n" + Criteria);

    [Test]
    public void Parent_IsTheTestPlan_ElseTheCriteria_ElseNone()
    {
        ExploratoryCharterBindingHelper.ChooseParentDocumentId(" tp ", "ac").Should().Be("tp");
        ExploratoryCharterBindingHelper.ChooseParentDocumentId("", "ac").Should().Be("ac");
        ExploratoryCharterBindingHelper.ChooseParentDocumentId(null, null).Should().BeEmpty();
    }

    [Test]
    public void ConsumedIds_ListOnlyTheDocumentsThatWereRead()
    {
        using var both = JsonDocument.Parse(ExploratoryCharterBindingHelper.BuildConsumedIdsJson("tp", "ac"));
        var consumed = both.RootElement.GetProperty("consumedDocumentIds");
        consumed.GetProperty("test-plan").GetString().Should().Be("tp");
        consumed.GetProperty("acceptance-criteria").GetString().Should().Be("ac");

        using var none = JsonDocument.Parse(ExploratoryCharterBindingHelper.BuildConsumedIdsJson(null, ""));
        none.RootElement.GetProperty("consumedDocumentIds").EnumerateObject().Should().BeEmpty();
    }

    [Test]
    public void CharterJson_IsTheAcceptedObject_AndAreasAreCounted()
    {
        const string charter = """{"topic":"m","summary":"s","findings":[{"title":"a"},{"title":"b"},{"title":"c"}]}""";

        ExploratoryCharterBindingHelper.ProjectCharter(charter).Should().Be(charter);
        ExploratoryCharterBindingHelper.CountCharterAreas(charter).Should().Be(3);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[1]")]
    public void CharterJson_FailsClosed(string? body)
    {
        ExploratoryCharterBindingHelper.ProjectCharter(body).Should().Be("{}");
        ExploratoryCharterBindingHelper.CountCharterAreas(body).Should().Be(0);
    }

    // ── review: a failed read is named, never silent ────────────────────

    [Test]
    public void DescribeReadFailure_NoFailure_IsEmpty()
        => ExploratoryCharterBindingHelper.DescribeReadFailure(false, "", false, "").Should().BeEmpty();

    [Test]
    public void DescribeReadFailure_NamesEachFailedReadAndWhy()
    {
        var detail = ExploratoryCharterBindingHelper.DescribeReadFailure(true, "IOException: down", true, "");
        detail.Should().Contain("The accepted test plan could not be read (IOException: down)")
            .And.Contain("The accepted acceptance criteria could not be read (unknown read error)");
    }

    [Test]
    public void DescribeReadFailure_OnlyTheCriteria()
        => ExploratoryCharterBindingHelper.DescribeReadFailure(false, "", true, "timeout")
            .Should().StartWith("The accepted acceptance criteria could not be read (timeout)")
            .And.NotContain("test plan could not");
}
