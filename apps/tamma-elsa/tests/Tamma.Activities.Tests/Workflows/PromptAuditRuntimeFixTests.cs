using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Blocker.Models;
using Tamma.Activities.Debug.Models;
using Tamma.Api.Auth;
using Tamma.Api.Services.Agents;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Prompt audit 2026-12 — the callers send the inputs their templates declare, and the
/// replies they ask for are read.
/// </summary>
[TestFixture]
public class PromptAuditRuntimeFixTests
{
    // ---------------- Work item reaches document reviewers ----------------

    [TestCase("{\"workItemJson\":\"{\\\"title\\\":\\\"W\\\"}\"}", "{\"title\":\"W\"}")]
    [TestCase("{\"itemJson\":\"ITEM\"}", "ITEM")]
    [TestCase("{\"workItemJson\":{\"title\":\"W\"}}", "{\"title\":\"W\"}")]
    [TestCase("{\"planJson\":\"P\"}", "")]
    [TestCase("not json", "")]
    [TestCase(null, "")]
    public void ReadWorkItem_TakesTheProducersWorkItem(string? producerVariables, string expected)
    {
        DocumentLifecycleHelper.ReadWorkItem(producerVariables).Should().Be(expected);
    }

    [Test]
    public void DocumentReview_ReviewerVariables_CarryTheWorkItem()
    {
        var vars = JsonSerializer.Deserialize<Dictionary<string, string>>(
            DocumentReviewWorkflow.BuildReviewerVariables("{\"payload\":{\"a\":1}}", "{\"title\":\"W\"}"))!;

        vars["workItemJson"].Should().Be("{\"title\":\"W\"}");
        vars.Should().ContainKey("planJson");
    }

    // ---------------- Debugging applies the fix with implement-fix ----------------

    [Test]
    public void ApplyFix_Variables_CoverTheImplementFixTemplate()
    {
        var cell = SystemPrompts.GetRoleAction("developer", "implement-fix")!;
        var vars = DebuggingWorkflow.BuildApplyFixVariables(null, null, null, null, null, null, null, null, 0);

        cell.Variables.Except(new[] { "conventions" }).Should().BeSubsetOf(vars.Keys);
        vars["attemptNumber"].Should().Be(1);
    }

    [Test]
    public void ApplyFix_Variables_CarryTheHypothesisAndTheFailures()
    {
        var h = new Hypothesis
        {
            Description = "off-by-one in the page loop", SuggestedFix = "use < instead of <=",
            AffectedFiles = new() { "src/Pager.cs" },
        };
        var vars = DebuggingWorkflow.BuildApplyFixVariables(
            "Issue: pages repeat", h, null, "IndexOutOfRange", "1 failed", "standard", "o/r", "fix/x", 2);

        vars["workItemJson"].Should().Be("Issue: pages repeat");
        vars["currentTask"].ToString().Should().Contain("off-by-one in the page loop")
            .And.Contain("use < instead of <=").And.Contain("src/Pager.cs");
        vars["issuesJson"].ToString().Should().Contain("IndexOutOfRange").And.Contain("1 failed");
        vars["branch"].Should().Be("fix/x");
        vars["attemptNumber"].Should().Be(2);
    }

    [Test]
    public void ApplyFix_DispatchesImplementFix_WithTools()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(DebuggingWorkflow), "applyFix");

        input.Should().NotBeNull();
        input!["action"].Should().Be(AgentAction.ImplementFix.ToWire());
        input["enableTools"].Should().Be(true);
        input["variables"].Should().BeAssignableTo<IDictionary<string, object>>()
            .Which.Should().ContainKeys("workItemJson", "currentTask", "issuesJson");
    }

    [Test]
    public void RegressionGate_OnlyARunThatRanAndFailed_IsAReproduction()
    {
        DebuggingWorkflow.RegressionRunReproduced(new Dictionary<string, object> { ["passed"] = false }).Should().BeTrue();
        DebuggingWorkflow.RegressionRunReproduced(new Dictionary<string, object> { ["passed"] = true }).Should().BeFalse();
        DebuggingWorkflow.RegressionRunReproduced(null).Should().BeFalse("no result is not a reproduction");
        DebuggingWorkflow.RegressionRunReproduced(new Dictionary<string, object>()).Should().BeFalse();
        DebuggingWorkflow.RegressionRunReproduced(
                new Dictionary<string, object> { ["passed"] = false, ["ciUnsupported"] = true })
            .Should().BeFalse("no test ran");
    }

    [Test]
    public void TaskReview_IsRecordedUnderTheTaskListsIssueId()
    {
        TaskReviewWorkflow.TaskReviewIssueId("o/r", 42).Should().Be("o/r#42#task-creation");
    }

    [Test]
    public void CreateTasks_PassesTheWorkItem_SoTheTaskListReviewersSeeIt()
    {
        var input = TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(SingleIssueCycleWorkflow), "CreateTasks");

        input.Should().NotBeNull();
        input!.Should().ContainKey("workItemJson");
    }

    // ---------------- Task review ----------------

    [Test]
    public void TaskReview_VariablesCoverEachReviewersTemplate()
    {
        var vars = JsonSerializer.Deserialize<Dictionary<string, string>>(
            TaskReviewWorkflow.BuildReviewVariablesJson("[]", "P", "W", "C", Array.Empty<(string, string?)>()))!;
        foreach (var role in new[] { AgentRole.Architect, AgentRole.SeniorDeveloper, AgentRole.Developer, AgentRole.Tester })
        {
            var action = RolePhaseMap.GetReviewActionForRole(role).ToWire();
            var cell = SystemPrompts.GetRoleAction(role.ToWire(), action)!;
            cell.Variables.Except(new[] { "subjectJson", ReviewProducerHelper.DefaultFeedbackVariable })
                .Should().BeSubsetOf(vars.Keys, $"{role.ToWire()}/{action}");
            cell.EnableTools.Should().BeFalse("the single reviewer runs reviews without tools");
        }
    }

    [Test]
    public void TaskReview_PreviousReviews_AreTheEarlierReviewersReplies()
    {
        var first = JsonSerializer.Deserialize<Dictionary<string, string>>(
            TaskReviewWorkflow.BuildReviewVariablesJson("[]", "", "", "", Array.Empty<(string, string?)>()))!;
        first["previousReviews"].Should().Be("[]");

        var vars = JsonSerializer.Deserialize<Dictionary<string, string>>(
            TaskReviewWorkflow.BuildReviewVariablesJson("[]", "", "", "", new (string, string?)[]
            {
                ("architect", "{\"decision\":\"approve\",\"summary\":\"ok\",\"issues\":[]}"),
                ("senior_developer", "plain text"),
            }))!;

        using var doc = JsonDocument.Parse(vars["previousReviews"]);
        var items = doc.RootElement.EnumerateArray().ToList();
        items.Should().HaveCount(2);
        items[0].GetProperty("role").GetString().Should().Be("architect");
        items[0].GetProperty("review").GetProperty("decision").GetString().Should().Be("approve");
        items[1].GetProperty("review").GetString().Should().Be("plain text");
    }

    [Test]
    public void TaskReview_ReadReviewerResult_UsesTheValidatedReview()
    {
        var review = "{\"decision\":\"approve\",\"summary\":\"ok\",\"issues\":[]}";
        TaskReviewWorkflow.ReadReviewerResult(new Dictionary<string, object> { ["success"] = true, ["reviewJson"] = review })
            .Should().Be(review);
    }

    [Test]
    public void TaskReview_AFailedReviewer_IsAConcern_NeverAnApproval()
    {
        var text = TaskReviewWorkflow.ReadReviewerResult(new Dictionary<string, object>
        {
            ["success"] = false, ["reviewJson"] = "{\"decision\":\"approve\"}", ["failureKind"] = "CONTRACT",
        });

        TaskReviewWorkflow.ReadReview(text).Verdict.Should().Be("concerns");
        text.Should().Contain("CONTRACT");
        TaskReviewWorkflow.ReadReview(TaskReviewWorkflow.ReadReviewerResult(null)).Verdict.Should().Be("concerns");
    }

    [Test]
    public void TaskReview_ReviewsGoThroughTheValidatedSingleReviewer()
    {
        var fc = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new TaskReviewWorkflow()));

        var dispatches = fc.Activities.OfType<Elsa.Workflows.Runtime.Activities.DispatchWorkflow>().ToList();
        dispatches.Should().HaveCount(4);
        dispatches.Should().OnlyContain(d =>
            (d.WorkflowDefinitionId.Expression!.Value as string) == SingleReviewerWorkflow.ReviewSingleReviewerDefinitionId);
        fc.Activities.Should().Contain(a => a.Id == "HasTaskDocument");
        fc.Activities.Should().Contain(a => a.Id == "SetNoDocument");
    }

    // ---------------- Blocker diagnosis help calls ----------------

    [Test]
    public void BlockerHelp_Variables_CoverTheMentorFeedbackTemplate()
    {
        var cell = SystemPrompts.GetRoleAction("senior_developer", "mentor-feedback")!;
        var diagnosis = new BlockerDiagnosisResult
        {
            BlockerType = default, RootCauseHypothesis = "cannot find the config loader",
            RecommendedApproach = "start from Program.cs", Evidence = new() { "no commits in 2h" },
        };

        var vars = BlockerDiagnosisWorkflow.BuildHelpVariables(diagnosis, 2, "hint");

        cell.Variables.Should().BeEquivalentTo(vars.Keys);
        vars["helpStyle"].Should().Be("hint");
        vars["skillLevel"].Should().Be(2);
        vars["analysis"].ToString().Should().Contain("cannot find the config loader")
            .And.Contain("start from Program.cs").And.Contain("no commits in 2h");
    }

    [Test]
    public void BlockerHelp_TheReplyIsRecorded()
    {
        BlockerDiagnosisWorkflow.FormatHelpFeedback("Hint",
                new Dictionary<string, object> { ["success"] = true, ["llmResponse"] = "  Look at Program.cs.  " })
            .Should().Be("[Hint] Look at Program.cs.");
        BlockerDiagnosisWorkflow.FormatHelpFeedback("Guidance",
                new Dictionary<string, object> { ["success"] = false, ["llmResponse"] = "x" })
            .Should().Be("[Guidance] no help text: the help call failed");
        BlockerDiagnosisWorkflow.FormatHelpFeedback("Assistance", null)
            .Should().Be("[Assistance] no help text: the help call failed");
    }

    [Test]
    public void BlockerDiagnosisPrompt_IsDataOnly()
    {
        var text = BlockerDiagnosisWorkflow.BuildDiagnosisPrompt(null, 3, "stuck on auth");

        text.Should().StartWith("Skill level: 3/5");
        text.Should().Contain("stuck on auth");
        text.Should().NotContain("Respond").And.NotContain("JSON").And.NotContain("Analyze");
    }
}
