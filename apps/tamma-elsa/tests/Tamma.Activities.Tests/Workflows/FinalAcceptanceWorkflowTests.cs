using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Documents;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// <c>final-acceptance</c> and where <c>single-issue-cycle</c> runs it: after the review
/// approves, before the PR is un-drafted; gaps go back to implement on one revision budget.
/// </summary>
[TestFixture]
public class FinalAcceptanceWorkflowTests
{
    private static Flowchart Build(Elsa.Workflows.WorkflowBase wf)
        => WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(wf));

    private static bool Leads(Flowchart f, string from, string port, string to)
        => f.Connections.Any(c => c.Source.Activity?.Id == from
                                  && (port == "" || c.Source.Port == port)
                                  && WorkflowTestHelper.ResolvedTargetId(f, c) == to);

    [Test]
    public void NoCriteria_IsRecordedAsNeedsHuman_NeverVerified()
    {
        var f = Build(new FinalAcceptanceWorkflow());
        Leads(f, "HasAcceptanceCriteria", "False", "EmitCriteriaMissing").Should().BeTrue();
        Leads(f, "SetCriteriaMissing", "", "RecordAcceptance").Should().BeTrue();
        Leads(f, "HasAcceptanceCriteria", "False", "ResolveVerifyPrompt").Should().BeFalse();
    }

    [Test]
    public void TheVerifier_IsAReadOnlyReviewRun_AndANoResultRunFailsClosed()
    {
        var f = Build(new FinalAcceptanceWorkflow());
        f.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "VerifyAcceptanceRun")
            .Task.Expression!.Value.Should().Be("review");
        foreach (var port in new[] { "Timeout", "Failed" })
            Leads(f, "VerifyAcceptanceRun", port, "SetVerifyFailed").Should().BeTrue();
        Leads(f, "VerifyReadable", "False", "SetVerifyFailed").Should().BeTrue();
        Leads(f, "EmitVerifyFailed", "", "FinalAcceptanceOutputs").Should().BeTrue();
        Leads(f, "EmitVerifyFailed", "", "RecordAcceptance").Should().BeFalse("no usable verification is an error, not a decision");
    }

    [Test]
    public void TheVerifyRun_ReturnsTheRunnersExactStringCheck()
    {
        var f = Build(new FinalAcceptanceWorkflow());
        var run = f.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "VerifyAcceptanceRun");
        run.ExactCheckJson.Should().NotBeNull("a string the runner did not prove is a gap, so its check must be read");
    }

    [Test]
    public void ATrackerWriteFailure_IsAnError()
    {
        var f = Build(new FinalAcceptanceWorkflow());
        Leads(f, "RecordedOk", "False", "SetRecordFailed").Should().BeTrue();
        Leads(f, "RecordedAuthorOk", "False", "SetRecordFailed").Should().BeTrue();
    }

    [Test]
    public void Unsure_WaitsForAReplyOnTheIssue_AndOnlyTheAcceptCommandAccepts()
    {
        var f = Build(new FinalAcceptanceWorkflow());
        var wait = f.Activities.OfType<WaitForDocumentInputActivity>().Single(a => a.Id == "WaitForAuthorReply");
        wait.RequireAuthorAcceptance.Expression!.Value.Should().Be(true);
        Leads(f, "IsUnsure", "True", "WaitForAuthorReply").Should().BeTrue();
        Leads(f, "WaitForAuthorReply", "Received", "ReplyAccepts").Should().BeTrue();
        Leads(f, "ReplyAccepts", "True", "SetAuthorAccepted").Should().BeTrue();
        Leads(f, "ReplyAccepts", "False", "FinalAcceptanceOutputs").Should().BeTrue();
        Leads(f, "WaitForAuthorReply", "Timeout", "FinalAcceptanceOutputs").Should().BeTrue();
    }

    [Test]
    public void TheCycle_RunsAcceptance_AfterReview_BeforeTheUndraft()
    {
        var f = Build(new SingleIssueCycleWorkflow());
        Leads(f, "ReviewApproved", "True", "FinalAcceptance").Should().BeTrue();
        Leads(f, "ReviewApproved", "True", "CheckUndraftSupported").Should().BeFalse();
        Leads(f, "AcceptanceOk", "False", "EmitStepFailed").Should().BeTrue();
        Leads(f, "AcceptanceRoute", "Accept", "CheckUndraftSupported").Should().BeTrue();
        Leads(f, "AcceptanceRoute", "NeedsHuman", "ReportAcceptanceNeedsHuman").Should().BeTrue();
    }

    [Test]
    public void TheCycle_SendsGapsBackToImplement_ThenRunsCiScanReviewAndAcceptanceAgain()
    {
        var f = Build(new SingleIssueCycleWorkflow());
        Leads(f, "AcceptanceRoute", "Gaps", "IncrCodeRevision").Should().BeTrue();
        Leads(f, "IncrCodeRevision", "", "AcceptanceRework").Should().BeTrue();
        f.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == "AcceptanceRework")
            .Task.Expression!.Value.Should().Be("fix");
        Leads(f, "AcceptanceReworkOk", "True", "CheckCiSupported").Should().BeTrue();
        Leads(f, "AcceptanceReworkOk", "False", "EmitStepFailed").Should().BeTrue();
    }

    [Test]
    public void CycleHelpers_RouteOnlyRecordedResults_AndTheReworkPlanCarriesTheGaps()
    {
        SingleIssueCycleWorkflow.IsAcceptanceResult(new Dictionary<string, object> { ["decision"] = "accept", ["recorded"] = true })
            .Should().BeTrue();
        SingleIssueCycleWorkflow.IsAcceptanceResult(new Dictionary<string, object> { ["decision"] = "accept", ["recorded"] = false })
            .Should().BeFalse("a result that is not on the tracker is never delivered");
        SingleIssueCycleWorkflow.IsAcceptanceResult(new Dictionary<string, object> { ["decision"] = "error", ["recorded"] = false })
            .Should().BeFalse();

        var plan = SingleIssueCycleWorkflow.AcceptanceReworkPlanJson("[{\"criterionId\":\"AC-2\",\"missing\":\"a test\"}]", 1);
        plan.Should().Contain("\"acceptanceGaps\":[{\"criterionId\":\"AC-2\",\"missing\":\"a test\"}]")
            .And.Contain("acceptance-gaps-1");
        SingleIssueCycleWorkflow.AcceptanceReworkPlanJson("not json", 1).Should().Contain("\"acceptanceGaps\":[]");
    }

    [Test]
    public void ChangesRequestedAndAcceptanceGapsUseTheSameReworkEdge()
    {
        var f = Build(new SingleIssueCycleWorkflow());
        Leads(f, "ReviewApproved", "False", "ReviewCanRevise").Should().BeTrue();
        Leads(f, "ReviewCanRevise", "True", "IncrCodeRevision").Should().BeTrue();
        Leads(f, "AcceptanceRoute", "Gaps", "IncrCodeRevision").Should().BeTrue();
        Leads(f, "ReviewCanRevise", "False", "ReportReviewChangesRequested").Should().BeTrue();
    }

    [TestCase("a", "a", true)]
    [TestCase("a", "b", false)]
    [TestCase("", "a", false)]
    [TestCase("a", "", true)]
    public void VerifierMustUseTheReviewedCommit(string verified, string reviewed, bool expected)
        => FinalAcceptanceWorkflow.VerifiesReviewedHead(verified, reviewed).Should().Be(expected);

    [Test]
    public void ReadLlmResponse_NeedsSuccess()
    {
        FinalAcceptanceWorkflow.ReadLlmResponse(new Dictionary<string, object> { ["success"] = true, ["llmResponse"] = "x" })
            .Should().Be("x");
        FinalAcceptanceWorkflow.ReadLlmResponse(new Dictionary<string, object> { ["success"] = false, ["llmResponse"] = "x" })
            .Should().BeNull();
    }

    private static string Source(string file)
        => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", file));

    [Test]
    public void ThePersonsAnswers_ReachFinalAcceptance()
    {
        // clarifying-questions hands the answers out; the cycle keeps them and passes them on.
        Source("ClarifyingQuestionsWorkflow.cs").Should().Contain("OutputName = new(\"answers\")");
        var cycle = Source("SingleIssueCycleWorkflow.cs");
        cycle.Should().Contain("clarifyAnswers.Set(ctx, ReadString(result, \"answers\"))");
        cycle.Should().Contain("[\"requestAnswers\"] = clarifyAnswers.Get(ctx)");
        Source("FinalAcceptanceWorkflow.cs").Should().Contain("ctx.GetInput<string>(\"requestAnswers\")");
    }

    [Test]
    public void TheLastRoundsGaps_ReachTheGuard()
    {
        // Review of #676: an unreadable list fails open, so a renamed key would silently turn
        // the repair hold off. Pin the wiring end to end.
        Source("SingleIssueCycleWorkflow.cs").Should().Contain("[\"previousGapsJson\"] = acceptanceGapsJson.Get(ctx)");
        var acceptance = Source("FinalAcceptanceWorkflow.cs");
        acceptance.Should().Contain("previousGapsJson.Set(ctx, ctx.GetInput<string>(\"previousGapsJson\")");
        acceptance.Should().Contain("FinalAcceptance.ReadGapIds(previousGapsJson.Get(ctx))");
    }

    [Test]
    public void TheRequest_IsTheIssueThenTheAnswers()
    {
        FinalAcceptanceWorkflow.RequestText("{\"title\":\"t\"}", null).Should().Be("{\"title\":\"t\"}");
        FinalAcceptanceWorkflow.RequestText("{\"title\":\"t\"}", "  PATCH is in scope.  ")
            .Should().Be("{\"title\":\"t\"}\n\nThe person's answers to Tamma's clarifying questions:\n\nPATCH is in scope.");
    }

    [Test]
    public void EveryCriteriaReader_UsesTheCheckList_NotTheCriteriaAlone()
        => Source("FinalAcceptanceWorkflow.cs").Should().NotContain("FinalAcceptance.ReadCriteria(",
            "a reader that skips the asked items would let a dropped goal pass again");

    [Test]
    public void AClarificationAlreadyResolved_StillHandsOutTheAnswers()
    {
        var f = Build(new ClarifyingQuestionsWorkflow());
        Leads(f, "ResolutionDone", "True", "CollectAnswersOnReEntry").Should().BeTrue();
        f.Connections.Any(c => c.Source.Activity?.Id == "CollectAnswersOnReEntry").Should().BeTrue();
    }
}
