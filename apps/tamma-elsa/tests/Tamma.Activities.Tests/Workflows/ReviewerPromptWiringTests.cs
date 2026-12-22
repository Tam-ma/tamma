using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Core.Documents;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Prompt audit 2026-12 — what the document-review workflows send their prompts (the
/// subject, the repair notes) and how they read the replies.
/// </summary>
[TestFixture]
public class ReviewerPromptWiringTests
{
    [Test]
    public void BuildCallVariables_AddsTheSubject_AndKeepsTheCallersVariables()
    {
        var subject = "{\"kind\":\"document\",\"documentId\":\"0192a8b0-1111-7abc-8def-000000000001\",\"documentType\":\"plan\"}";

        var vars = SingleReviewerWorkflow.BuildCallVariables("{\"planJson\":\"P\"}", subject);

        vars["subjectJson"].Should().Be(subject);
        vars["planJson"].ToString().Should().Be("P");
    }

    [Test]
    public void BuildRepairVariables_WritesIntoRepairNotes_WhenTheCallerSentNone()
    {
        var violations = new[] { new DocumentViolation("X", "the summary is required") };

        var outJson = ReviewProducerHelper.BuildRepairVariables(
            "{\"planJson\":\"P\"}", violations, ReviewProducerHelper.DefaultFeedbackVariable, "CONTRACT");

        var parsed = JsonSerializer.Deserialize<Dictionary<string, string>>(outJson)!;
        parsed["planJson"].Should().Be("P");
        parsed["repairNotes"].Should().Contain(ValidationFeedbackHelper.FeedbackHeader);
        parsed["repairNotes"].Should().Contain("the summary is required");
    }

    [Test]
    public void TaskReview_ReadsAnApprovingReview()
    {
        var reply = "{\"subject\":{\"kind\":\"document\",\"documentType\":\"plan\"},\"decision\":\"approve\"," +
                    "\"summary\":\"Checked ordering and file targets.\",\"issues\":[]}";

        var (verdict, comments, suggestedChanges) = TaskReviewWorkflow.ReadReview(reply);

        verdict.Should().Be("approve");
        comments.Should().Be("Checked ordering and file targets.");
        suggestedChanges.Should().BeEmpty();
    }

    [Test]
    public void TaskReview_ReadsIssuesAndFixes_FromARequestChangesReview()
    {
        var reply = "{\"decision\":\"request-changes\",\"summary\":\"T2 is out of order.\",\"issues\":[" +
                    "{\"severity\":\"major\",\"category\":\"sequencing\",\"description\":\"T2 needs T3's table\",\"suggestedFix\":\"Move T3 before T2\"}]}";

        var (verdict, comments, suggestedChanges) = TaskReviewWorkflow.ReadReview(reply);

        verdict.Should().Be("request-changes");
        comments.Should().Contain("T2 is out of order.").And.Contain("[major] T2 needs T3's table");
        suggestedChanges.Should().Be("Move T3 before T2");
    }

    [Test]
    public void TaskReview_AnApproveWithACriticalIssue_IsNotAnApproval()
    {
        var reply = "{\"decision\":\"approve\",\"summary\":\"ok\",\"issues\":[" +
                    "{\"severity\":\"critical\",\"category\":\"feasibility\",\"description\":\"cannot build\",\"suggestedFix\":\"split it\"}]}";

        TaskReviewWorkflow.ReadReview(reply).Verdict.Should().NotBe("approve");
    }

    [TestCase("{\"decision\":\"approve\",\"issues\":null}")]
    [TestCase("{\"decision\":\"approve\",\"summary\":\"ok\"}")]
    [TestCase("{\"decision\":\"approve\",\"summary\":\"  \",\"issues\":[]}")]
    public void TaskReview_AnApproveWithoutASummaryAndAnIssueList_IsNotAnApproval(string reply)
    {
        TaskReviewWorkflow.ReadReview(reply).Verdict.Should().Be("concerns");
    }

    [Test]
    public void TaskReview_StillReadsTheOlderReplyShape()
    {
        var (verdict, comments, suggestedChanges) = TaskReviewWorkflow.ReadReview(
            "{\"verdict\":\"approve\",\"comments\":\"fine\",\"suggestedChanges\":\"\"}");

        verdict.Should().Be("approve");
        comments.Should().Be("fine");
        suggestedChanges.Should().BeEmpty();
    }

    [TestCase("")]
    [TestCase("{}")]
    [TestCase("not json")]
    [TestCase("[1,2]")]
    [TestCase("{\"verdict\":{\"decision\":\"APPROVE\"}}")]
    public void TaskReview_AnUnreadableReply_IsNeverAnApproval(string reply)
    {
        TaskReviewWorkflow.ReadReview(reply).Verdict.Should().Be("concerns");
    }

    [Test]
    public void TaskReviewSubject_NamesTheStoredTaskDocument()
    {
        var id = "0192a8b0-1111-7abc-8def-000000000002";
        using var doc = JsonDocument.Parse(TaskReviewWorkflow.BuildTaskReviewSubjectJson(id));
        doc.RootElement.GetProperty("kind").GetString().Should().Be("document");
        doc.RootElement.GetProperty("documentId").GetString().Should().Be(id);
        doc.RootElement.GetProperty("documentType").GetString().Should().Be(DocumentTypeKey.Plan.ToWire());
    }

    [Test]
    public void TechWriterDocumentReview_UsesReviewProse_NotThePrDocsReview()
    {
        Tamma.Api.Services.Agents.RolePhaseMap.GetReviewActionForRole(Tamma.Api.Services.Agents.AgentRole.TechWriter)
            .Should().Be(Tamma.Api.Services.Agents.AgentAction.ReviewProse);
    }
}
