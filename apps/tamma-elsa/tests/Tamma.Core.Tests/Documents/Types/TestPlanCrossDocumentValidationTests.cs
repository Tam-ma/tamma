using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Types;

/// <summary>
/// Story 41-13 AC2 — "strategy lines trace to criteria". The trace is a cross-document
/// validator rule on <see cref="TestPlanDocumentType.ValidateWithContext"/>, fed the accepted
/// <c>acceptance-criteria</c> body the <c>test-plan-authoring</c> binding fetched. With that
/// context:
/// <list type="bullet">
///   <item><description>a strategy line may not cite a criterion id the document does not have
///     (<see cref="TestPlanDocumentType.StrategyLineUnknownCriterion"/>);</description></item>
///   <item><description>every criterion must be cited by at least one strategy line
///     (<see cref="TestPlanDocumentType.AcceptanceCriterionNotCovered"/>).</description></item>
/// </list>
/// A line with no refs is allowed: a risk can need testing that no criterion names. With no
/// readable context (no accepted criteria) the plan is checked on its own, as before.
/// </summary>
[TestFixture]
public class TestPlanCrossDocumentValidationTests
{
    private static readonly TestPlanDocumentType Type = new();

    private const string Criteria =
        """
        {
          "issueId": "acme/shop#7",
          "criteria": [
            { "id": "AC-1", "form": "checklist", "statement": "exports CSV", "verifiable": true },
            { "id": "AC-2", "form": "checklist", "statement": "UTF-8 encoded", "verifiable": true }
          ]
        }
        """;

    private static JsonElement Plan(string linesJson)
    {
        using var doc = JsonDocument.Parse(
            $$"""
            {
              "scope": "CSV export",
              "riskAreas": [ { "name": "encoding", "rank": 1, "rationale": "non-ASCII names" } ],
              "strategyLines": {{linesJson}},
              "environments": ["ci"],
              "entryCriteria": ["export merged"],
              "exitCriteria": ["all lines green"]
            }
            """);
        return doc.RootElement.Clone();
    }

    private static IEnumerable<string> Codes(DocumentValidationResult r) => r.Violations.Select(v => v.Code);

    [Test]
    public void A_plan_whose_lines_cover_every_criterion_is_valid()
    {
        var plan = Plan("""
            [
              { "description": "export round-trip", "coverageTarget": "all columns", "riskAreaRef": "encoding", "acceptanceCriteriaRefs": ["AC-1"] },
              { "description": "non-ASCII names", "coverageTarget": "UTF-8 paths", "riskAreaRef": "encoding", "acceptanceCriteriaRefs": ["AC-2"] },
              { "description": "fuzz the writer", "coverageTarget": "writer branches", "riskAreaRef": "encoding" }
            ]
            """);

        var result = Type.ValidateWithContext(plan, Criteria);

        result.IsValid.Should().BeTrue(string.Join("; ", result.Violations.Select(v => v.Message)));
    }

    [Test]
    public void A_line_citing_a_criterion_the_document_does_not_have_is_rejected()
    {
        var plan = Plan("""
            [
              { "description": "export round-trip", "coverageTarget": "all columns", "riskAreaRef": "encoding", "acceptanceCriteriaRefs": ["AC-1", "AC-2", "AC-9"] }
            ]
            """);

        var result = Type.ValidateWithContext(plan, Criteria);

        result.IsValid.Should().BeFalse();
        Codes(result).Should().Equal(TestPlanDocumentType.StrategyLineUnknownCriterion);
        result.Violations.Single().Message.Should().Contain("AC-9");
    }

    [Test]
    public void A_criterion_no_line_cites_is_rejected()
    {
        var plan = Plan("""
            [
              { "description": "export round-trip", "coverageTarget": "all columns", "riskAreaRef": "encoding", "acceptanceCriteriaRefs": ["AC-1"] }
            ]
            """);

        var result = Type.ValidateWithContext(plan, Criteria);

        result.IsValid.Should().BeFalse();
        Codes(result).Should().Equal(TestPlanDocumentType.AcceptanceCriterionNotCovered);
        result.Violations.Single().Message.Should().Contain("AC-2");
    }

    [Test]
    public void Context_rules_add_to_the_payload_rules_never_replace_them()
    {
        // The line maps to no declared risk area AND leaves AC-2 uncovered: both are reported.
        var plan = Plan("""
            [
              { "description": "export round-trip", "coverageTarget": "all columns", "riskAreaRef": "ui", "acceptanceCriteriaRefs": ["AC-1"] }
            ]
            """);

        var codes = Codes(Type.ValidateWithContext(plan, Criteria)).ToList();

        codes.Should().Contain(TestPlanDocumentType.StrategyLineUnmappedRiskArea);
        codes.Should().Contain(TestPlanDocumentType.AcceptanceCriterionNotCovered);
    }

    [TestCase("")]
    [TestCase("{}")]
    [TestCase("not json")]
    [TestCase("""{"criteria":[]}""")]
    public void With_no_readable_criteria_the_plan_is_checked_on_its_own(string context)
    {
        // No accepted acceptance criteria (they are optional upstream): refs cannot be checked,
        // so the result equals the payload-only Validate, never a throw.
        var plan = Plan("""
            [
              { "description": "export round-trip", "coverageTarget": "all columns", "riskAreaRef": "encoding", "acceptanceCriteriaRefs": ["AC-77"] }
            ]
            """);

        Type.ValidateWithContext(plan, context).Should().BeEquivalentTo(Type.Validate(plan));
        Type.Validate(plan).IsValid.Should().BeTrue("a ref is only checked against a supplied criteria document");
    }

    [Test]
    public void Refs_are_compared_after_trimming_and_blank_refs_are_ignored()
    {
        var plan = Plan("""
            [
              { "description": "export round-trip", "coverageTarget": "all columns", "riskAreaRef": "encoding", "acceptanceCriteriaRefs": [" AC-1 ", "", "AC-2"] }
            ]
            """);

        Type.ValidateWithContext(plan, Criteria).IsValid.Should().BeTrue();
    }

    [Test]
    public void Criterion_ids_match_regardless_of_case()
    {
        // Review F4: "ac-1" and "AC-1" name the same criterion; a case slip must not fail a plan
        // that covers everything, nor let a line cite an id that only differs in case.
        var plan = Plan("""
            [
              { "description": "export round-trip", "coverageTarget": "all columns", "riskAreaRef": "encoding", "acceptanceCriteriaRefs": ["ac-1", "Ac-2"] }
            ]
            """);

        var result = Type.ValidateWithContext(plan, Criteria);

        result.IsValid.Should().BeTrue(string.Join("; ", result.Violations.Select(v => v.Message)));
    }

    [Test]
    public void A_null_ref_is_a_malformed_payload_never_a_throw()
    {
        var plan = Plan("""
            [
              { "description": "export round-trip", "coverageTarget": "all columns", "riskAreaRef": "encoding", "acceptanceCriteriaRefs": [null] }
            ]
            """);

        var act = () => Type.ValidateWithContext(plan, Criteria);

        act.Should().NotThrow();
        Codes(act()).Should().Contain(TestPlanDocumentType.MalformedPayload);
    }

    [Test]
    public void The_contract_asks_for_the_refs_field()
        => Type.RenderContract().Should().Contain("\"acceptanceCriteriaRefs\"",
            "the producer is told the field the trace rule reads, or every plan fails it");
}
