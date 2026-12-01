using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;

namespace Tamma.Activities.Tests.AgentDispatch;

/// <summary>
/// The review run's verdict contract: result.json carries a structured review, the parser
/// accepts only approve / request_changes, and the collector carries it to the cycle. The
/// runner side (read-only, no commit, verdict extraction) is pinned in RunnerContractTests.
/// </summary>
[TestFixture]
public class ReviewVerdictContractTests
{
    private const string Base = """
        {"success":true,"task":"review","issue_number":7,"branch_name":"b","tamma_session_id":"adl-7-review-0",
         "files_changed":[],"pr_number":3,"commit_sha":"abc","error_message":null,"agent_log_summary":null,
         "tokens_used":1,"duration_seconds":2,"agent_provider":"claude-code","agent_version":"x",
        """;

    [Test]
    public void Parser_ReadsAVerdict()
    {
        var a = AgentResultArtifactParser.ParseResultJson(Base + """
            "review":{"decision":"request_changes","summary":"needs work","comments":[{"file":"a.cs","line":3,"comment":"null check","severity":"major"}]}}
            """)!;
        a.Review.Should().NotBeNull();
        a.Review!.Decision.Should().Be(ReviewVerdict.RequestChanges);
        a.Review.Comments.Should().ContainSingle().Which.File.Should().Be("a.cs");
    }

    [TestCase("""{"decision":"lgtm","summary":"","comments":[]}""")]
    [TestCase("""null""")]
    [TestCase("""{"summary":"no decision","comments":[]}""")]
    public void Parser_RejectsAnythingButApproveOrRequestChanges(string review)
    {
        AgentResultArtifactParser.ParseResultJson(Base + "\"review\":" + review + "}")!.Review.Should().BeNull();
    }

    [Test]
    public void Collector_CarriesTheVerdictToTheCycle()
    {
        var r = AgentResultCollectorService.MapResponse(new Tamma.Activities.LlmCall.Models.AgentRunResultsApiResponse
        {
            Success = true, AgentSuccess = true, ReviewDecision = "approve", ReviewSummary = "ok",
            ReviewComments = new[] { new ReviewVerdictComment("a.cs", 1, "nit", "style") },
        }, "claude-code");
        r.ReviewDecision.Should().Be("approve");
        r.ReviewCommentsJson.Should().Contain("a.cs");
    }

    [Test]
    public void ReviewFix_AnalysesTheVerdictComments_AsChangeRequests()
    {
        var analysis = AnalyzeReviewActivity.AnalyzeSuppliedComments(
            """[{"File":"a.cs","Line":3,"Comment":"Consider renaming this","Severity":"major"}]""")!;
        analysis.HasActionableComments.Should().BeTrue("a reviewer comment in a request_changes verdict is a change request");
        Tamma.Activities.ADL.Models.ReviewCommentCategory.IsActionable(analysis.FixItems.Single().Category).Should().BeTrue();
        AnalyzeReviewActivity.AnalyzeSuppliedComments("""[{"File":"a.cs","Comment":"why?","Severity":"major"}]""")!
            .FixItems.Single().Category.Should().Be("bug", "a question-shaped major comment is still a change request");
        AnalyzeReviewActivity.AnalyzeSuppliedComments("not json").Should().BeNull();
    }

    [Test]
    public void ReviewPlan_CarriesThePromptBaseBranchAndPr()
    {
        var json = ResolveReviewPromptActivity.BuildReviewPlanJson("Review it.", "You are a senior dev.", "develop", 3, "u", "{}");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        doc.RootElement.GetProperty("reviewPrompt").GetString().Should().Contain("Review it.").And.Contain("senior dev");
        doc.RootElement.GetProperty("baseBranch").GetString().Should().Be("develop");
        doc.RootElement.TryGetProperty("plan", out _).Should().BeFalse(
            "the runner does not read the plan, and a large one breaks the 65,535-character dispatch input");
    }
}
