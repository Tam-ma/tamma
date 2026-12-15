using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 41-13 — the pure helper behind <c>test-plan-authoring</c>. Every function is total and
/// fails closed: a missing or unreadable upstream body gives the empty value, never a throw and
/// never a made-up document.
/// </summary>
[TestFixture]
public class TestPlanBindingHelperTests
{
    private const string Criteria = """{"issueId":"acme/shop#7","criteria":[{"id":"AC-1","form":"checklist","statement":"s","verifiable":true}]}""";
    private const string Findings = """{"summary":"export is slow"}""";

    // ── the producer's context carrier ───────────────────────────────

    [Test]
    public void ContextFindings_LabelsBothConsumedDocuments()
    {
        var text = TestPlanBindingHelper.BuildContextFindings(Criteria, Findings);

        text.Should().StartWith("## Accepted Acceptance Criteria\n" + Criteria);
        text.Should().Contain("\n\n## Accepted Findings\n" + Findings);
    }

    [TestCase(null, null)]
    [TestCase("", "  ")]
    [TestCase("{}", "{}")]
    [TestCase("null", "[]")]
    public void ContextFindings_IsEmpty_WhenNeitherDocumentWasAccepted(string? criteria, string? findings)
        => TestPlanBindingHelper.BuildContextFindings(criteria, findings).Should().BeEmpty(
            "a test plan can be written from the issue alone; an empty carrier says so");

    [Test]
    public void ContextFindings_CarriesOnlyWhatExists()
    {
        TestPlanBindingHelper.BuildContextFindings("{}", Findings).Should().Be("## Accepted Findings\n" + Findings);
        TestPlanBindingHelper.BuildContextFindings(Criteria, null).Should().Be("## Accepted Acceptance Criteria\n" + Criteria);
    }

    // ── the validator's context (AC2) ────────────────────────────────

    [Test]
    public void ValidationContext_IsTheAcceptedCriteriaBody()
        => TestPlanBindingHelper.BuildValidationContext(true, $"  {Criteria}  ").Should().Be(Criteria,
            "TestPlanDocumentType.ValidateWithContext reads the criteria ids from the accepted body as is");

    [TestCase(false, Criteria)]
    [TestCase(true, "")]
    [TestCase(true, "{}")]
    [TestCase(true, null)]
    public void ValidationContext_IsEmpty_WithoutAnAcceptedCriteriaDocument(bool found, string? json)
        => TestPlanBindingHelper.BuildValidationContext(found, json).Should().BeEmpty(
            "no accepted criteria ⇒ the trace rule cannot fire and the plan is checked on its own");

    // ── lineage ──────────────────────────────────────────────────────

    [Test]
    public void Parent_IsTheAcceptanceCriteria_ElseTheFindings_ElseNone()
    {
        TestPlanBindingHelper.ChooseParentDocumentId(" ac-id ", "f-id").Should().Be("ac-id");
        TestPlanBindingHelper.ChooseParentDocumentId("", "f-id").Should().Be("f-id");
        TestPlanBindingHelper.ChooseParentDocumentId(null, null).Should().BeEmpty();
    }

    [Test]
    public void ConsumedIds_ListOnlyTheDocumentsThatWereRead()
    {
        using var both = JsonDocument.Parse(TestPlanBindingHelper.BuildConsumedIdsJson("ac-id", "f-id"));
        var consumed = both.RootElement.GetProperty("consumedDocumentIds");
        consumed.GetProperty("acceptance-criteria").GetString().Should().Be("ac-id");
        consumed.GetProperty("findings").GetString().Should().Be("f-id");

        using var none = JsonDocument.Parse(TestPlanBindingHelper.BuildConsumedIdsJson(null, " "));
        none.RootElement.GetProperty("consumedDocumentIds").EnumerateObject().Should().BeEmpty();
    }

    // ── reading the accepted plan ────────────────────────────────────

    [Test]
    public void TestPlanJson_IsTheAcceptedObject_AndLinesAreCounted()
    {
        const string plan = """{"scope":"s","strategyLines":[{"description":"a"},{"description":"b"}]}""";

        TestPlanBindingHelper.ProjectTestPlan(plan).Should().Be(plan);
        TestPlanBindingHelper.CountStrategyLines(plan).Should().Be(2);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not json")]
    [TestCase("[1,2]")]
    [TestCase("""{"strategyLines":"x"}""")]
    public void TestPlanJson_FailsClosed(string? body)
    {
        TestPlanBindingHelper.ProjectTestPlan(body).Should().Be(body is """{"strategyLines":"x"}""" ? body : "{}");
        TestPlanBindingHelper.CountStrategyLines(body).Should().Be(0);
    }

    // ── Review F2/F3: absent vs. unreadable criteria ───────────────────

    private const string GoodCriteria =
        """{"issueId":"acme/shop#7","criteria":[{"id":"AC-1","given":"g","when":"w","then":"t"}]}""";

    [Test]
    public void ClassifyCoverageContext_UsableCriteria_RunTheCoverageCheck()
        => TestPlanBindingHelper.ClassifyCoverageContext(true, false, "", GoodCriteria).State
            .Should().Be(TestPlanBindingHelper.CoverageContextState.Usable);

    [Test]
    public void ClassifyCoverageContext_NoAcceptedCriteria_SkipsTheCheckAndSaysWhy()
    {
        var result = TestPlanBindingHelper.ClassifyCoverageContext(false, false, "", "{}");
        result.State.Should().Be(TestPlanBindingHelper.CoverageContextState.Absent);
        result.Reason.Should().Contain("no accepted acceptance criteria");
    }

    [Test]
    public void ClassifyCoverageContext_AReadFailure_IsNotTheSameAsNoCriteria()
    {
        var result = TestPlanBindingHelper.ClassifyCoverageContext(false, true, "IOException: store down", "{}");
        result.State.Should().Be(TestPlanBindingHelper.CoverageContextState.ReadFailed);
        result.Reason.Should().Contain("acceptance criteria could not be read").And.Contain("store down");
    }

    [TestCase("""{"criteria":"not a list"}""")]
    [TestCase("""{"criteria":[]}""")]
    [TestCase("""{"criteria":[{"id":"  "}]}""")]
    [TestCase("""[1,2]""")]
    [TestCase("""not json""")]
    [TestCase("")]
    public void ClassifyCoverageContext_FoundButUnreadable_FailsClosed(string body)
    {
        var result = TestPlanBindingHelper.ClassifyCoverageContext(true, false, "", body);
        result.State.Should().Be(TestPlanBindingHelper.CoverageContextState.Unusable);
        result.Reason.Should().Contain("no readable criteria");
    }
}
