using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Types;

/// <summary>
/// Story 41-7 — the two rules the standup digest adds to the shared <c>findings</c> type:
/// <list type="bullet">
///   <item><description><b>Anchored citations</b> (<see cref="FindingsDocumentType.CitationUnanchored"/>):
///     with an evidence context (the event ids of the window read), every finding must cite at least
///     one of those ids. Other citations (an issue, a pull request) are allowed beside it. Without a
///     context the rule is off, so research, triage context and the exploratory charter are
///     unchanged.</description></item>
///   <item><description><b>Blocker owner</b> (<see cref="FindingsDocumentType.BlockerUnknownRole"/>): the
///     optional <c>blocker</c> member names the role that owns the blocker; an unknown role is
///     rejected. A finding without <c>blocker</c> is unaffected.</description></item>
/// </list>
/// </summary>
[TestFixture]
public class FindingsStandupRulesTests
{
    private const string E1 = "0193c0de-0000-7000-8000-000000000001";
    private const string E2 = "0193c0de-0000-7000-8000-000000000002";
    private static readonly string Context = $$"""{"evidenceEventIds":["{{E1}}","{{E2}}"]}""";

    private static JsonElement Digest(params string[] findings) => JsonDocument.Parse(
        $$"""{"topic":"standup","summary":"what moved","findings":[{{string.Join(",", findings)}}],"overallConfidence":0.8}""")
        .RootElement.Clone();

    private static string Finding(string title, string citations, string blocker = "") =>
        $$"""{"title":"{{title}}","summary":"s","relevance":0.8,"confidence":0.8,"citations":[{{citations}}]{{(blocker.Length > 0 ? "," + blocker : "")}}}""";

    private static IEnumerable<string> Codes(DocumentValidationResult r) => r.Violations.Select(v => v.Code);

    // ── anchored citations ───────────────────────────────────────────

    [Test]
    public void EveryFindingCitingAWindowEvent_IsValid_EvenBesideAnIssueOrPullRequest()
    {
        var r = new FindingsDocumentType().ValidateWithContext(
            Digest(Finding("moved", $"\"{E1}\",\"acme/shop#7\""), Finding("merged", $"\"PR #12\",\"{E2}\"")), Context);

        r.IsValid.Should().BeTrue(string.Join("; ", r.Violations.Select(v => v.Message)));
    }

    [Test]
    public void AnExactCopyOfTheId_Anchors_AndCaseAndSpacesDoNotMatter()
    {
        var r = new FindingsDocumentType().ValidateWithContext(
            Digest(Finding("moved", $"\" {E1.ToUpperInvariant()} \"")), Context);

        r.IsValid.Should().BeTrue();
    }

    [TestCase("event {0}")]
    [TestCase("{0}-forged")]
    [TestCase("x{0}")]
    public void ACitationThatOnlyContainsTheId_IsUnanchored(string pattern)
    {
        // Review of #757 (amendment A2: an exact copy): a made-up id that merely contains a real one
        // used to pass.
        var r = new FindingsDocumentType().ValidateWithContext(
            Digest(Finding("moved", $"\"{string.Format(pattern, E1)}\"")), Context);

        Codes(r).Should().Equal(FindingsDocumentType.CitationUnanchored);
    }

    [Test]
    public void AnEmptyEvidenceList_KeepsTheRuleOn_SoNoFindingIsAnchored()
    {
        // Review of #757: a window whose event ids were all lost gave an empty list, and an empty list
        // switched the rule off.
        var r = new FindingsDocumentType().ValidateWithContext(
            Digest(Finding("moved", $"\"{E1}\"")), """{"evidenceEventIds":[]}""");

        Codes(r).Should().Equal(FindingsDocumentType.CitationUnanchored);
    }

    [Test]
    public void AFindingCitingNoWindowEvent_IsUnanchored_AndTheMessageNamesIt()
    {
        var r = new FindingsDocumentType().ValidateWithContext(
            Digest(Finding("moved", $"\"{E1}\""), Finding("made up", "\"acme/shop#9\",\"the empty window\"")), Context);

        r.IsValid.Should().BeFalse();
        Codes(r).Should().Equal(FindingsDocumentType.CitationUnanchored);
        r.Violations.Single().Message.Should().Contain("'made up'").And.Contain("event id");
    }

    [Test]
    public void AnInventedEventId_IsUnanchored()
    {
        var r = new FindingsDocumentType().ValidateWithContext(
            Digest(Finding("moved", "\"0193c0de-0000-7000-8000-000000000099\"")), Context);

        Codes(r).Should().Contain(FindingsDocumentType.CitationUnanchored);
    }

    [Test]
    public void TheContextFreeRulesStillApply_WithAContext()
    {
        var r = new FindingsDocumentType().ValidateWithContext(Digest(), Context);

        Codes(r).Should().Contain(FindingsDocumentType.EmptyFindings);
    }

    [TestCase("")]
    [TestCase("   ")]
    [TestCase("not json")]
    [TestCase("[]")]
    [TestCase("{}")]
    [TestCase("""{"evidenceEventIds":"x"}""")]
    public void WithNoUsableEvidenceContext_TheRuleIsOff(string context)
    {
        var payload = Digest(Finding("moved", "\"acme/shop#9\""));

        var r = new FindingsDocumentType().ValidateWithContext(payload, context);

        r.IsValid.Should().BeTrue();
        Codes(r).Should().Equal(Codes(new FindingsDocumentType().Validate(payload)));
    }

    [Test]
    public void ContextFreeValidate_NeverReportsUnanchored()
    {
        new FindingsDocumentType().Validate(Digest(Finding("moved", "\"acme/shop#9\""))).IsValid.Should().BeTrue();
    }

    // ── blocker owner ────────────────────────────────────────────────

    [Test]
    public void ABlockerWithAKnownRole_IsValid_AndRoundTrips()
    {
        var payload = Digest(Finding("blocked", $"\"{E1}\"", """ "blocker":{"owningRole":"developer","issueId":"acme/shop#7"} """));

        new FindingsDocumentType().ValidateWithContext(payload, Context).IsValid.Should().BeTrue();
        var doc = payload.Deserialize<Findings>(DocumentJson.Options)!;
        doc.Items.Single().Blocker.Should().NotBeNull();
        doc.Items.Single().Blocker!.OwningRole.Should().Be("developer");
        doc.Items.Single().Blocker!.IssueId.Should().Be("acme/shop#7");
    }

    [TestCase("""{"owningRole":"wizard"}""")]
    [TestCase("""{"owningRole":""}""")]
    [TestCase("""{"issueId":"acme/shop#7"}""")]
    public void ABlockerWithNoKnownRole_IsRejected_EvenWithoutAContext(string blocker)
    {
        var r = new FindingsDocumentType().Validate(Digest(Finding("blocked", "\"x\"", $"\"blocker\":{blocker}")));

        Codes(r).Should().Equal(FindingsDocumentType.BlockerUnknownRole);
        r.Violations.Single().Message.Should().Contain("'blocked'");
    }

    [Test]
    public void AFindingWithoutABlocker_HasNoBlocker()
    {
        var payload = Digest(Finding("moved", "\"x\""));

        new FindingsDocumentType().Validate(payload).IsValid.Should().BeTrue();
        payload.Deserialize<Findings>(DocumentJson.Options)!.Items.Single().Blocker.Should().BeNull();
    }

    [Test]
    public void TheSharedExamples_AreUnchanged()
    {
        // The two shipped examples still validate as they did: the additions are optional.
        foreach (var example in new FindingsDocumentType().Examples)
        {
            using var doc = JsonDocument.Parse(example.PayloadJson);
            new FindingsDocumentType().Validate(doc.RootElement).IsValid.Should().Be(example.IsValid, example.Name);
        }
    }
}
