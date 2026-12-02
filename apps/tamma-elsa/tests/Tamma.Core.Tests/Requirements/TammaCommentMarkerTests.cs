using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Requirements;

namespace Tamma.Core.Tests.Requirements;

/// <summary>
/// Every issue comment Tamma posts carries a hidden marker, so the issue-comment webhook can
/// tell Tamma's own comments from a person's answer on every platform (not only where the
/// platform flags bot accounts).
/// </summary>
[TestFixture]
public class TammaCommentMarkerTests
{
    [Test]
    public void Append_adds_the_hidden_marker_once()
    {
        var once = TammaCommentMarker.Append("hello");
        once.Should().Contain(TammaCommentMarker.Value).And.StartWith("hello");
        TammaCommentMarker.Append(once).Should().Be(once);
        TammaCommentMarker.IsMarked(once).Should().BeTrue();
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("plain answer from a person")]
    public void Unmarked_text_is_not_marked(string? body)
        => TammaCommentMarker.IsMarked(body).Should().BeFalse();

    [Test]
    public void The_marker_is_an_html_comment_so_it_does_not_render()
        => TammaCommentMarker.Value.Should().StartWith("<!--").And.EndWith("-->");
}
