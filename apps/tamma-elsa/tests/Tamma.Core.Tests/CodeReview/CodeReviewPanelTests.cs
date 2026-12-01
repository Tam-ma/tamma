using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.CodeReview;

namespace Tamma.Core.Tests.CodeReview;

[TestFixture]
public class CodeReviewPanelTests
{
    private static PanelMemberResult Member(string role, string? decision, string comments = "[]", string? error = null)
        => new(role, "code-review", decision, $"{role} summary", comments, error);

    private static readonly string[] Roster = { "senior_developer", "security", "tester", "architect" };

    [Test]
    public void AllApprove_IsApprove()
    {
        var verdict = CodeReviewPanel.Aggregate(Roster, Roster.Select(r => Member(r, "approve")).ToList());
        verdict.Decision.Should().Be(CodeReviewPanel.Approve);
    }

    [Test]
    public void AnyRequestChanges_IsRequestChanges()
    {
        var members = new[]
        {
            Member("senior_developer", "approve"), Member("security", "request_changes"),
            Member("tester", "approve"), Member("architect", "approve"),
        };
        var verdict = CodeReviewPanel.Aggregate(Roster, members);
        verdict.Decision.Should().Be(CodeReviewPanel.RequestChanges);
        verdict.Detail.Should().Contain("security");
    }

    [Test]
    public void RequestChanges_WinsOverAnUnreadableMember()
    {
        var members = new[]
        {
            Member("senior_developer", "request_changes"), Member("security", null, error: "no verdict"),
            Member("tester", "approve"), Member("architect", "approve"),
        };
        CodeReviewPanel.Aggregate(Roster, members).Decision.Should().Be(CodeReviewPanel.RequestChanges);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("comment")]
    [TestCase("APPROVE")]
    public void AMemberWithoutAnExactVerdict_FailsClosed(string? decision)
    {
        var members = new[]
        {
            Member("senior_developer", "approve"), Member("security", decision),
            Member("tester", "approve"), Member("architect", "approve"),
        };
        var verdict = CodeReviewPanel.Aggregate(Roster, members);
        verdict.Decision.Should().Be(CodeReviewPanel.Unreadable);
        verdict.Detail.Should().Contain("security");
    }

    [Test]
    public void AMissingMember_FailsClosed_EvenWhenEveryoneElseApproves()
    {
        var members = Roster.Take(3).Select(r => Member(r, "approve")).ToList();
        var verdict = CodeReviewPanel.Aggregate(Roster, members);
        verdict.Decision.Should().Be(CodeReviewPanel.Unreadable);
        verdict.Detail.Should().Contain("architect");
    }

    [Test]
    public void AnEmptyRoster_FailsClosed()
    {
        CodeReviewPanel.Aggregate(Array.Empty<string>(), Array.Empty<PanelMemberResult>())
            .Decision.Should().Be(CodeReviewPanel.Unreadable);
    }

    [Test]
    public void AnApproveWithAnError_IsNotAnApproval()
    {
        var members = Roster.Select(r => Member(r, "approve")).ToList();
        members[1] = Member("security", "approve", error: "the run failed");
        CodeReviewPanel.Aggregate(Roster, members).Decision.Should().Be(CodeReviewPanel.Unreadable);
    }

    [Test]
    public void MembersJson_RoundTrips_AndBadJsonIsEmpty()
    {
        var members = new[] { Member("security", "request_changes", "[{\"File\":\"a.cs\",\"Line\":3,\"Comment\":\"x\",\"Severity\":\"major\"}]") };
        var json = CodeReviewPanel.SerializeMembers(members);
        CodeReviewPanel.ParseMembers(json).Should().BeEquivalentTo(members);
        CodeReviewPanel.ParseMembers("not json").Should().BeEmpty();
        CodeReviewPanel.ParseMembers(null).Should().BeEmpty();
        CodeReviewPanel.AppendMember(json, Member("tester", "approve")).Should().Contain("tester").And.Contain("security");
    }

    [Test]
    public void Findings_AreReadFromEitherCasing_AndCarryTheReviewer()
    {
        var members = new[]
        {
            Member("security", "request_changes", "[{\"File\":\"src/a.cs\",\"Line\":3,\"Comment\":\"injection\",\"Severity\":\"critical\"}]"),
            Member("tester", "request_changes", "[{\"file\":\"src/b.cs\",\"line\":null,\"comment\":\"no test\",\"severity\":\"major\"}]"),
            Member("architect", "approve", "garbage"),
        };
        var findings = CodeReviewPanel.Findings(members);
        findings.Should().HaveCount(2);
        findings[0].Should().Be(new PanelFinding("security", "src/a.cs", 3, "injection", "critical"));
        findings[1].Line.Should().BeNull();
    }

    [Test]
    public void SummaryComment_ListsEveryMemberAndEveryFinding()
    {
        var members = new[]
        {
            Member("senior_developer", "approve"),
            Member("security", "request_changes", "[{\"File\":\"src/a.cs\",\"Line\":3,\"Comment\":\"injection\",\"Severity\":\"critical\"}]"),
            Member("tester", null, error: "the review run gave no verdict"),
        };
        var verdict = CodeReviewPanel.Aggregate(new[] { "senior_developer", "security", "tester" }, members);
        var body = CodeReviewPanel.BuildSummaryComment(verdict, members);
        body.Should().Contain("senior_developer").And.Contain("security").And.Contain("tester");
        body.Should().Contain("src/a.cs:3").And.Contain("injection").And.Contain("critical");
        body.Should().Contain("no verdict");
        body.Should().Contain("changes requested", "the heading states the panel result");
    }

    [Test]
    public void InlineComments_AreOnlyFindingsWithAFileAndALine_AndAreCapped()
    {
        var many = string.Join(",", Enumerable.Range(1, 60).Select(i => $"{{\"File\":\"f.cs\",\"Line\":{i},\"Comment\":\"c{i}\",\"Severity\":\"minor\"}}"));
        var members = new[]
        {
            Member("security", "request_changes", $"[{many},{{\"File\":\"\",\"Line\":4,\"Comment\":\"nofile\",\"Severity\":\"minor\"}},{{\"File\":\"g.cs\",\"Line\":null,\"Comment\":\"noline\",\"Severity\":\"minor\"}}]"),
        };
        var inline = CodeReviewPanel.InlineComments(members);
        inline.Should().HaveCount(CodeReviewPanel.MaxInlineComments);
        inline.Should().OnlyContain(c => c.Path == "f.cs" && c.Line > 0 && c.Body.Contains("security"));
    }

    // Reviewer text is model output steered by the diff. It must not notify people or
    // render markup of its own when Tamma posts it.
    [Test]
    public void PostedReviewerText_CannotMentionAnyone_OrInjectHtml()
    {
        var hostile = "ping @octocat and @acme/security <img src=x onerror=alert(1)> <!-- hide --> a & b";
        var members = new[]
        {
            new PanelMemberResult("security", "code-review-security", "request_changes", hostile,
                System.Text.Json.JsonSerializer.Serialize(new[] { new { File = "src/a.cs", Line = 3, Comment = hostile, Severity = "major" } }), null),
            new PanelMemberResult("tester", "code-review-coverage", null, null, null, hostile),
        };
        var verdict = CodeReviewPanel.Aggregate(new[] { "security", "tester" }, members);

        var posted = CodeReviewPanel.BuildSummaryComment(verdict, members)
                     + string.Join("\n", CodeReviewPanel.InlineComments(members).Select(c => c.Body));

        posted.Should().NotContain("@octocat").And.NotContain("@acme/security", "a mention would notify a person or a team");
        posted.Should().NotContain("<img").And.NotContain("<!--").And.NotContain("-->");
        posted.Should().Contain("&lt;img").And.Contain("a &amp; b");
        posted.Should().Contain("octocat", "the text is kept, only defused");
    }

    [Test]
    public void PostedText_EscapesHtmlAndBreaksMentions()
    {
        Tamma.Core.Text.PostedText.Escape("@me <b>&</b>").Should().Be("@\u200Bme &lt;b&gt;&amp;&lt;/b&gt;");
        Tamma.Core.Text.PostedText.OneLine("a\r\nb | c").Should().Be("a  b \\| c");
        Tamma.Core.Text.PostedText.Escape(null).Should().Be("");
        Tamma.Core.Text.PostedText.Escape("[click](https://evil.test) ![x](https://evil.test/p.png)")
            .Should().NotContain("](", "reviewer text must not render a link or load an image");
    }

    [Test]
    public void SessionIds_AreStablePerMember()
    {
        CodeReviewPanel.SessionId(42, "security").Should().Be("adl-42-review-security-0");
        CodeReviewPanel.SessionId(42, "senior_developer", 2).Should().Be("adl-42-review-senior_developer-2");
    }
}
