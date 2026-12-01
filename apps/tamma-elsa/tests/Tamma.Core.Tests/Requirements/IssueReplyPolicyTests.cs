using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Requirements;

namespace Tamma.Core.Tests.Requirements;

/// <summary>
/// Which issue comments count as answers to clarifying questions: substantive text from a
/// person allowed to define the requirement (the issue author or a collaborator with write).
/// </summary>
[TestFixture]
public class IssueReplyPolicyTests
{
    [TestCase("+1")]
    [TestCase("👍👍👍")]
    [TestCase("ok thanks")]
    [TestCase("   ")]
    [TestCase(null)]
    [TestCase("+1 +1 +1 !!!")]
    public void Trivial_comments_are_not_answers(string? body)
        => IssueReplyPolicy.IsSubstantive(body).Should().BeFalse();

    [TestCase("It is a web app using OAuth2.")]
    [TestCase("Use SSO via Okta")]
    public void Real_text_is_an_answer(string body)
        => IssueReplyPolicy.IsSubstantive(body).Should().BeTrue();

    [Test]
    public void The_hidden_marker_does_not_count_toward_the_length()
        => IssueReplyPolicy.IsSubstantive("+1 " + TammaCommentMarker.Value).Should().BeFalse();

    [TestCase("OWNER", true)]
    [TestCase("MEMBER", true)]
    [TestCase("COLLABORATOR", true)]
    [TestCase("owner", true)]
    [TestCase("CONTRIBUTOR", false)]
    [TestCase("FIRST_TIME_CONTRIBUTOR", false)]
    [TestCase("NONE", false)]
    [TestCase(null, false)]
    public void Only_owners_members_and_collaborators_are_trusted_by_association(string? association, bool trusted)
        => IssueReplyPolicy.IsTrustedAssociation(association).Should().Be(trusted);

    [Test]
    public void The_issue_author_may_answer_case_insensitively()
    {
        IssueReplyPolicy.IsIssueAuthor("Alice", "alice").Should().BeTrue();
        IssueReplyPolicy.IsIssueAuthor("bob", "alice").Should().BeFalse();
        IssueReplyPolicy.IsIssueAuthor("bob", null).Should().BeFalse();
        IssueReplyPolicy.IsIssueAuthor(null, null).Should().BeFalse();
    }

    [Test]
    public void Clarification_comments_carry_the_anchor_and_the_tamma_marker()
    {
        var body = TammaCommentMarker.AppendClarifyAnchor("questions");
        TammaCommentMarker.IsClarifyAnchor(body).Should().BeTrue();
        TammaCommentMarker.IsClarifyAnchor(TammaCommentMarker.Append(body)).Should().BeTrue();
        TammaCommentMarker.IsClarifyAnchor("a person quoting " + TammaCommentMarker.ClarifyAnchor).Should().BeTrue(
            "the anchor alone is enough to find the round; screening of the author happens separately");
        TammaCommentMarker.IsClarifyAnchor(TammaCommentMarker.Append("progress")).Should().BeFalse();
    }
}
