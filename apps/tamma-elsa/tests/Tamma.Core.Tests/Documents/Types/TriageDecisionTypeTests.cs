using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Types;

/// <summary>
/// Story 39-4 AC6 — <see cref="TriageDecisionDocumentType"/>: the four closed 26-1
/// enums (with alias folds), out-of-vocab = violation (never a clamp), reasoning
/// required. Pure half; the round-trip against <c>TriagePoDecisionHelper.ParseDecision</c>
/// lives in Activities.Tests (D8).
/// </summary>
[TestFixture]
public class TriageDecisionTypeTests
{
    private static readonly TriageDecisionDocumentType Type = new();

    private static DocumentValidationResult Validate(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return Type.Validate(doc.RootElement);
    }

    private static IEnumerable<string> Codes(DocumentValidationResult r) => r.Violations.Select(v => v.Code);

    // ── enum pins ─────────────────────────────────────────────────────────────

    [Test]
    public void Enum_member_counts_and_wires_are_pinned()
    {
        Enum.GetValues<TriagePriority>().Should().HaveCount(4);
        Enum.GetValues<TriageIssueType>().Should().HaveCount(6);
        Enum.GetValues<TriageComplexity>().Should().HaveCount(5);
        Enum.GetValues<TriageAutomation>().Should().HaveCount(3);

        EnumWire<TriagePriority>.ToWire(TriagePriority.Urgent).Should().Be("urgent");
        EnumWire<TriageIssueType>.ToWire(TriageIssueType.Security).Should().Be("security");
        EnumWire<TriageComplexity>.ToWire(TriageComplexity.Epic).Should().Be("epic");
        EnumWire<TriageAutomation>.ToWire(TriageAutomation.TammaAuto).Should().Be("tamma-auto");
        EnumWire<TriageAutomation>.ToWire(TriageAutomation.NeedsHuman).Should().Be("needs-human");
    }

    [Test]
    public void Priority_alias_folds_match_the_helper_synonyms()
    {
        TriageVocabulary.TryParsePriority("critical", out var p1).Should().BeTrue();
        p1.Should().Be(TriagePriority.Urgent);
        TriageVocabulary.TryParsePriority("medium", out var p2).Should().BeTrue();
        p2.Should().Be(TriagePriority.Normal);
        TriageVocabulary.TryParsePriority("P0", out var p0).Should().BeTrue();
        p0.Should().Be(TriagePriority.Urgent);
        TriageVocabulary.TryParsePriority("tamma:p3", out var p3).Should().BeTrue();
        p3.Should().Be(TriagePriority.Low);
        TriageVocabulary.TryParsePriority("P9", out _).Should().BeFalse();
    }

    [Test]
    public void Kind_and_label_vocabulary_round_trip()
    {
        Enum.GetValues<TriageKind>().Should().HaveCount(10);
        foreach (var k in Enum.GetValues<TriageKind>())
        {
            TriageVocabulary.TryParseKind(TriageVocabulary.ToWire(k), out var back).Should().BeTrue();
            back.Should().Be(k);
            TriageVocabulary.TryParseKind("tamma:" + TriageVocabulary.ToWire(k), out _).Should().BeTrue();
        }
        TriageVocabulary.TryParseKind("enhancement", out _).Should().BeFalse();
        TriageVocabulary.TryParseAutomation("auto", out var a).Should().BeTrue();
        a.Should().Be(TriageAutomation.TammaAuto);
        TriageVocabulary.TryParseAutomation("tamma:assist", out var b).Should().BeTrue();
        b.Should().Be(TriageAutomation.TammaAssist);
        TriageVocabulary.TypeForKind(TriageKind.SecurityBug).Should().Be(TriageIssueType.Security);
        TriageVocabulary.TypeForKind(TriageKind.UiBug).Should().Be(TriageIssueType.Bug);
    }

    // ── validation ─────────────────────────────────────────────────────────────

    [Test]
    public void Valid_decision_passes()
    {
        var r = Validate(
            """{ "kind": "backend-bug", "priority": "p1", "complexity": "simple", "automation": "auto", "split": false, "reasoning": "clear repro" }""");
        r.IsValid.Should().BeTrue(string.Join(", ", Codes(r)));
    }

    [Test]
    public void Alias_valued_fields_are_valid()
    {
        var r = Validate(
            """{ "kind": "feature", "priority": "critical", "type": "feature", "complexity": "medium", "automation": "needs-human", "reasoning": "r" }""");
        r.IsValid.Should().BeTrue(string.Join(", ", Codes(r)));
    }

    [TestCase("priority", "P9")]
    [TestCase("automation", "maybe")]
    [TestCase("kind", "enhancement")]
    [TestCase("type", "enhancement")]
    [TestCase("complexity", "huge")]
    public void Out_of_vocab_value_is_a_violation_never_a_clamp(string field, string value)
    {
        var json = $$"""
        { "kind": "backend-bug", "priority": "high", "type": "bug", "complexity": "simple", "automation": "tamma-auto", "reasoning": "r", "{{field}}": "{{value}}" }
        """;
        var r = Validate(json);
        r.Violations.Should().Contain(v => v.Code == TriageDecisionDocumentType.OutOfVocabulary && v.Message.Contains(value));
    }

    [Test]
    public void Empty_reasoning_is_reported()
    {
        var r = Validate(
            """{ "kind": "backend-bug", "priority": "high", "complexity": "simple", "automation": "tamma-auto", "reasoning": "" }""");
        Codes(r).Should().Contain(TriageDecisionDocumentType.ReasoningRequired);
    }

    [Test]
    public void Split_without_reason_is_reported()
    {
        var r = Validate(
            """{ "kind": "feature", "priority": "p2", "complexity": "complex", "automation": "assist", "split": true, "reasoning": "r" }""");
        Codes(r).Should().Contain(TriageDecisionDocumentType.SplitReasonRequired);
    }

    [Test]
    public void Non_object_payload_is_malformed()
    {
        var r = Validate("""[ "prose" ]""");
        Codes(r).Should().Equal(new[] { TriageDecisionDocumentType.MalformedPayload });
    }
}
