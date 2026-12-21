using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents.Types;

namespace Tamma.Core.Tests.Documents.Types;

[TestFixture]
public class TriageLabelsTests
{
    [Test]
    public void Decision_maps_to_tamma_labels()
        => TriageLabels.ForDecision("backend-bug", "p1", "auto")
            .Should().Equal("tamma:backend-bug", "tamma:p1", "tamma:auto");

    [Test]
    public void Unknown_automation_fails_closed_to_needs_human()
        => TriageLabels.ForDecision("feature", "nope", "whatever")
            .Should().Equal("tamma:feature", "tamma:needs-human");

    [Test]
    public void Triaged_needs_tamma_kind_and_automation()
    {
        TriageLabels.IsTriaged(new[] { "tamma:feature", "tamma:assist" }).Should().BeTrue();
        TriageLabels.IsTriaged(new[] { "feature", "tamma:assist" }).Should().BeFalse("human labels are hints only");
        TriageLabels.IsTriaged(new[] { "tamma:feature" }).Should().BeFalse();
    }

    [Test]
    public void Skip_triage_for_running_failed_or_handed_off()
    {
        TriageLabels.SkipTriage(new[] { "tamma:triaging" }).Should().BeTrue();
        TriageLabels.SkipTriage(new[] { "tamma:error" }).Should().BeTrue();
        TriageLabels.SkipTriage(new[] { "tamma:needs-human" }).Should().BeTrue();
        TriageLabels.SkipTriage(new[] { "bug", "p1" }).Should().BeFalse();
    }

    [Test]
    public void Blocked_by_line_is_read()
    {
        TriageLabels.BlockedByNumbers("text\n---\nPart of #10\nBlocked by #13, #14\n")
            .Should().Equal(13, 14);
        TriageLabels.BlockedByNumbers("nothing here").Should().BeEmpty();
    }

    [Test]
    public void Allowed_labels_match_closed_tamma_vocabulary()
    {
        TriageLabels.AllowedLabels.Should().HaveCount(21);
        TriageLabels.AllowedFinalLabels.Should().HaveCount(20);
        TriageLabels.IsAllowedLabel(TriageLabels.Triaging).Should().BeTrue();
        TriageLabels.IsAllowedFinalLabel(TriageLabels.Triaging).Should().BeFalse("tamma:triaging is a transient marker");
        TriageLabels.IsAllowedFinalLabel(TriageLabels.CauseUnknown).Should().BeTrue();
        TriageLabels.IsAllowedFinalLabel("tamma:backend-bug").Should().BeTrue();
        TriageLabels.IsAllowedFinalLabel("tamma:unknown").Should().BeFalse();
        TriageLabels.IsAllowedFinalLabel("bug").Should().BeFalse();
        TriageLabels.IsAllowedFinalLabel("TAMMA:AUTO").Should().BeFalse();
    }

    [Test]
    public void Validate_final_labels_preserves_valid_dedupes_and_fails_closed()
    {
        TriageLabels.ValidateFinalLabels(["tamma:backend-bug", "tamma:p1", "tamma:auto", "tamma:p1"])
            .Should().Equal("tamma:backend-bug", "tamma:p1", "tamma:auto");
        TriageLabels.ValidateFinalLabels(null).Should().Equal(TriageLabels.Error);
        TriageLabels.ValidateFinalLabels(Array.Empty<string>()).Should().Equal(TriageLabels.Error);
        TriageLabels.ValidateFinalLabels(["tamma:backend-bug", "human-label"]).Should().Equal(TriageLabels.Error);
        TriageLabels.ValidateFinalLabels(["tamma:triaging"]).Should().Equal(TriageLabels.Error);
        TriageLabels.ValidateFinalLabels(["tamma:bogus"]).Should().Equal(TriageLabels.Error);
    }
}
