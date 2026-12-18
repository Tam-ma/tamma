using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 39-25 (step 1) — unit pins for <see cref="LifecycleBindingHelper.TryReadAssessmentScore"/>,
/// the TOTAL, fail-closed reader every threading binding funnels its fetched
/// <c>ambiguity-assessment</c> body through before conditionally adding the
/// <c>ambiguityScore</c> dispatch key. The semantics mirror the lifecycle's own private
/// <c>TryReadAmbiguityScore</c> (root <c>score</c> number; anything else ⇒ no score).
///
/// <para><b>The load-bearing distinction (AC2)</b>: <c>null</c> means "not measured" (the
/// dispatch key is OMITTED); <c>0.0</c> means "measured unambiguous" (a real payload value
/// that THREADS). Fabricating a zero for an absent assessment would be the exact lie the
/// story forbids.</para>
/// </summary>
[TestFixture]
public class LifecycleBindingHelperTests
{
    // ── null legs — every "no assessment" shape yields null, never 0.0 ──

    [Test]
    public void TryReadAssessmentScore_NotFound_IsNull_EvenWithAParseableBody()
        => LifecycleBindingHelper.TryReadAssessmentScore(false, "{\"score\":0.95}")
            .Should().BeNull("Found=false is the fetch's fail-closed wire — the body is a stale default, not a measurement");

    [Test]
    public void TryReadAssessmentScore_NullOrBlankJson_IsNull()
    {
        LifecycleBindingHelper.TryReadAssessmentScore(true, null).Should().BeNull();
        LifecycleBindingHelper.TryReadAssessmentScore(true, "").Should().BeNull();
        LifecycleBindingHelper.TryReadAssessmentScore(true, "   ").Should().BeNull();
    }

    [Test]
    public void TryReadAssessmentScore_MalformedJson_IsNull()
        => LifecycleBindingHelper.TryReadAssessmentScore(true, "{\"score\":")
            .Should().BeNull("an unreadable payload is a no-score, never a throw out of a dispatch lambda");

    [Test]
    public void TryReadAssessmentScore_NonObjectRoot_IsNull()
    {
        LifecycleBindingHelper.TryReadAssessmentScore(true, "[0.9]").Should().BeNull();
        LifecycleBindingHelper.TryReadAssessmentScore(true, "0.9").Should().BeNull();
        LifecycleBindingHelper.TryReadAssessmentScore(true, "\"0.9\"").Should().BeNull();
    }

    [Test]
    public void TryReadAssessmentScore_MissingOrNonNumericScore_IsNull()
    {
        LifecycleBindingHelper.TryReadAssessmentScore(true, "{}").Should().BeNull();
        LifecycleBindingHelper.TryReadAssessmentScore(true, "{\"confidence\":0.9}").Should().BeNull();
        LifecycleBindingHelper.TryReadAssessmentScore(true, "{\"score\":\"0.9\"}")
            .Should().BeNull("a string score is not a measurement — mirror TryReadAmbiguityScore, no coercion");
        LifecycleBindingHelper.TryReadAssessmentScore(true, "{\"score\":null}").Should().BeNull();
    }

    // ── value legs — a real measurement threads, INCLUDING a measured zero ──

    [Test]
    public void TryReadAssessmentScore_MeasuredZero_ThreadsZero_DistinctFromAbsent()
        => LifecycleBindingHelper.TryReadAssessmentScore(true, "{\"score\":0.0}")
            .Should().Be(0.0, "a MEASURED zero is 'assessed unambiguous' and threads; only an ABSENT assessment omits the key");

    [Test]
    public void TryReadAssessmentScore_HighScore_ThreadsTheDouble()
        => LifecycleBindingHelper.TryReadAssessmentScore(true, "{\"score\":0.95,\"ambiguityCount\":3}")
            .Should().Be(0.95);

    // ── decision window (review round 2 leftover) ──────────────────────
    // The HTTP API, chat and a serialized dispatch hand numbers over as JsonElement. A window
    // that cannot be read falls back to "no limit" in the lifecycle and to 24 hours in a binding,
    // so every JSON number form must be read.

    private static System.Text.Json.JsonElement Json(string raw)
        => System.Text.Json.JsonDocument.Parse(raw).RootElement.Clone();

    [TestCase("45", 45)]
    [TestCase("45.0", 45)]
    [TestCase("45.7", 45)]
    [TestCase("\"45\"", 45)]
    [TestCase("1e2", 100)]
    [TestCase("0", 0)]
    [TestCase("-5", 0)]
    [TestCase("\"soon\"", 0)]
    [TestCase("true", 0)]
    [TestCase("1e30", int.MaxValue)]
    public void ReadDecisionExpiryMinutes_ReadsEveryJsonNumberForm(string json, int expected)
        => LifecycleBindingHelper.ReadDecisionExpiryMinutes(Json(json)).Should().Be(expected);

    [Test]
    public void ReadDecisionExpiryMinutes_ReadsClrNumbersAndText()
    {
        LifecycleBindingHelper.ReadDecisionExpiryMinutes(30).Should().Be(30);
        LifecycleBindingHelper.ReadDecisionExpiryMinutes(30L).Should().Be(30);
        LifecycleBindingHelper.ReadDecisionExpiryMinutes(30.9d).Should().Be(30);
        LifecycleBindingHelper.ReadDecisionExpiryMinutes(30m).Should().Be(30);
        LifecycleBindingHelper.ReadDecisionExpiryMinutes(" 30 ").Should().Be(30);
        LifecycleBindingHelper.ReadDecisionExpiryMinutes(null).Should().Be(0);
    }

    [Test]
    public void ResolveDecisionExpiryMinutes_KeepsAJsonWindow_AndDefaultsOnlyWhenThereIsNone()
    {
        LifecycleBindingHelper.ResolveDecisionExpiryMinutes(Json("30.0")).Should().Be(30,
            "a whole number written as 30.0 is still a 30-minute window, not the 24-hour default");
        LifecycleBindingHelper.ResolveDecisionExpiryMinutes(Json("0"))
            .Should().Be(LifecycleBindingHelper.DefaultDecisionExpiryMinutes);
    }
}
