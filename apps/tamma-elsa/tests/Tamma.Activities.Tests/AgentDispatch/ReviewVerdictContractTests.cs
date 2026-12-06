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
    public void ReviewPlan_CarriesThePromptBaseBranchAndPr()
    {
        var json = ResolveReviewPromptActivity.BuildReviewPlanJson("Review it.", "You are a senior dev.", "develop", 3, "u", "{}");
        using var doc = System.Text.Json.JsonDocument.Parse(json);
        doc.RootElement.GetProperty("reviewPrompt").GetString().Should().Contain("Review it.").And.Contain("senior dev");
        doc.RootElement.GetProperty("baseBranch").GetString().Should().Be("develop");
        doc.RootElement.TryGetProperty("plan", out _).Should().BeFalse(
            "the runner does not read the plan, and a large one breaks the 65,535-character dispatch input");
    }

    [Test]
    public void ReviewPlan_NamesTheReviewersModel_OnlyWhenItIsAModelId()
    {
        using (var doc = System.Text.Json.JsonDocument.Parse(
            ResolveReviewPromptActivity.BuildReviewPlanJson("Review it.", null, "main", 3, "u", "{}", "claude-sonnet-5-5")))
            doc.RootElement.GetProperty("model").GetString().Should().Be("claude-sonnet-5-5");
        foreach (var model in new[] { null, "", "--model=x" })
        {
            using var doc = System.Text.Json.JsonDocument.Parse(
                ResolveReviewPromptActivity.BuildReviewPlanJson("Review it.", null, "main", 3, "u", "{}", model));
            doc.RootElement.TryGetProperty("model", out _).Should().BeFalse($"'{model}' is not a model id");
        }
    }

    [Test]
    public void TheChoice_IsRecordedWithTheAuthorsModel()
    {
        var json = ResolveReviewPromptActivity.ChoiceJson("claude-opus-5-5",
            Tamma.Core.CodeReview.ReviewerModels.Choose("claude-opus-5-5", Tamma.Core.CodeReview.ReviewerModels.Defaults));
        json.Should().Be("""{"authorModel":"claude-opus-5-5","reviewerModel":"claude-sonnet-5-5","reviewerModelListed":true,"reviewerIndependent":true,"sameProviderFallback":true}""");
    }
}
