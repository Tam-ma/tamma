using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Status;

namespace Tamma.Core.Tests.Status;

/// <summary>D15-26 step 1 (<c>classify</c>) — subject tokens, sources to read, focus.</summary>
[TestFixture]
public sealed class StatusClassifierTests
{
    [Test]
    public void Subject_tokens_skip_short_words_and_match_whole_words()
    {
        var c = StatusClassifier.Classify("Is the PR for D15 merged?");
        c.SubjectTokens.Should().Contain("d15");
        c.SubjectTokens.Should().NotContain("pr");
        c.SourcesToRead.Should().Contain(LiveSourceKind.PullRequests);

        // "project" does not contain the word "pr"; "ci" is not a word inside "decision".
        var d = StatusClassifier.Classify("Any open decisions on the project?");
        (!d.SourcesToRead.Contains(LiveSourceKind.PullRequests) || d.SubjectTokens.Count == 0).Should().BeTrue();

        StatusClassifier.MatchesSubject(new[] { "d15" }, "story D15 ready").Should().BeTrue();
        StatusClassifier.MatchesSubject(new[] { "d15" }, "story D150 ready").Should().BeFalse();
        StatusClassifier.MatchesSubject(Array.Empty<string>(), "anything").Should().BeTrue("no tokens means a broad question");

        StatusClassifier.Classify("What's waiting on me?").Focus.Should().Be(ClaimBucket.Waiting);
    }

    [Test]
    public void Arabic_status_words_make_a_broad_question()
    {
        StatusClassifier.Classify("ما حالة المشروع؟").SubjectTokens.Should().BeEmpty();
        StatusClassifier.Classify("ما حالة D15؟").SubjectTokens.Should().Equal("d15");
    }

    [Test]
    public void Focus_follows_broad_questions_only()
    {
        // A subject is shown whatever its state.
        StatusClassifier.Classify("Is D15 still waiting?").Focus.Should().BeNull();

        var c = StatusClassifier.Classify("Why did the run fail?");
        c.SubjectTokens.Should().BeEmpty();
        c.Focus.Should().Be(ClaimBucket.Waiting);
        c.FailedOnly.Should().BeTrue();

        StatusClassifier.Classify("Which tasks are blocked?").Focus.Should().Be(ClaimBucket.Waiting);
    }

    [Test]
    public void Done_and_next_focus_apply_with_or_without_subject_tokens()
    {
        StatusClassifier.Classify("What's done so far?").Focus.Should().Be(ClaimBucket.Done);
        StatusClassifier.Classify("What's next for D15?").Focus.Should().Be(ClaimBucket.Next);
        StatusClassifier.Classify("ما التالي في المشروع؟").Focus.Should().Be(ClaimBucket.Next);
    }

    [Test]
    public void Core_live_sources_are_always_read_and_broad_questions_read_everything()
    {
        var c = StatusClassifier.Classify("Is D15 done?");
        c.SourcesToRead.Should().Contain(new[]
        {
            LiveSourceKind.EventStore, LiveSourceKind.DecisionBoard,
            LiveSourceKind.WorkflowRuns, LiveSourceKind.Approvals,
        });
        c.SourcesToRead.Should().Contain(LiveSourceKind.TrackerIssues, "D15 is a work ref");

        StatusClassifier.Classify("Where are we?").SourcesToRead.Should().BeEquivalentTo(
            Enum.GetValues<LiveSourceKind>(), "a broad question checks every source");
    }
}
