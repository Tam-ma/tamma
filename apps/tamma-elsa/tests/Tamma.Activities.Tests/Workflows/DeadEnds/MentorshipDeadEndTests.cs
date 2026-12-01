using System.Text.Json;
using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Mentorship;
using Tamma.Activities.Review.Models;
using Tamma.Core.Entities;
using Tamma.Core.Enums;
using Tamma.Core.Interfaces;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// Mentorship routing is decided from real step results, the merge node needs proof of a
/// merge, cancel / timeout terminals are reachable, and the legacy JSON definition no
/// longer falls through to "completed" after a failed quality gate, review or merge.
/// </summary>
[TestFixture]
public class MentorshipDeadEndTests
{
    private static Dictionary<string, object> D(params (string K, object V)[] kv) => kv.ToDictionary(x => x.K, x => x.V);

    // ── Routing decisions come from results, not dice ─────────────────

    [Test]
    public void PlanReview_RoutesOnTheAcceptanceDecision_NeverDecidesItself()
    {
        MentorshipRouting.PlanReview("accepted", 1, 2).Should().Be("Approved");
        MentorshipRouting.PlanReview("rejected", 1, 2).Should().Be("NeedsAdjustment");
        MentorshipRouting.PlanReview("rejected", 2, 2).Should().Be("MaxRetries");
        MentorshipRouting.PlanReview("escalated", 1, 2).Should().Be("MaxRetries");
        MentorshipRouting.PlanReview("", 1, 2).Should().Be("Error", "no decision is not an approval");
        MentorshipRouting.PlanReview("1. a plan that exists", 1, 2).Should().Be("Error",
            "a produced plan is not an approved plan");
    }

    [Test]
    public void MentorshipWorkflow_PlanGoesThroughTheAcceptanceDecision()
    {
        var g = new FlowGraph(new MentorshipWorkflow());
        var dispatch = g.Activity<Elsa.Workflows.Runtime.Activities.DispatchWorkflow>("DispatchPlanGeneration");
        dispatch.WorkflowDefinitionId.Expression!.Value.Should().Be("plan-generation");
        g.Sources("StartImplementation").Should().NotContain(new[] { "GuardPlanIterations" });
        g.HasEdge("ReviewPlan", "StartImplementation", "MaxRetries").Should().BeFalse("no \"start anyway\"");
        g.HasEdge("ReviewPlan", "StartImplementation", "Approved").Should().BeTrue();
        g.HasEdge("AdjustPlan", "DispatchPlanGeneration", "Adjusted").Should().BeTrue("a revision is decided again");
    }

    [Test]
    public void Progress_IsCompleteOnlyWhenTddSucceeded()
    {
        MentorshipRouting.Progress(D(("success", true))).Should().Be("Complete");
        MentorshipRouting.Progress(D(("success", false))).Should().Be("Stalled");
        MentorshipRouting.Progress(null).Should().Be("Stalled");
        MentorshipRouting.Progress(D(("success", JsonDocument.Parse("true").RootElement))).Should().Be("Complete");
    }

    [Test]
    public void QualityGate_PassesOnlyWhenTestingPassed()
    {
        MentorshipRouting.QualityGate(D(("passed", true))).Should().Be("Passed");
        MentorshipRouting.QualityGate(D(("passed", false), ("ciUnsupported", true))).Should().Be("Failed");
        MentorshipRouting.QualityGate(new Dictionary<string, object>()).Should().Be("Failed");
    }

    [Test]
    public void CodeReview_IsApprovedOnlyForAnApprovedAndMergedReview()
    {
        var merged = new CodeReviewWorkflowResult { Success = true, FinalStatus = PRReviewStatus.Approved, MergeSha = "abc" };
        MentorshipRouting.CodeReview(D(("result", merged))).Should().Be(("Approved", "abc"));

        var approvedNoMerge = new CodeReviewWorkflowResult { Success = true, FinalStatus = PRReviewStatus.Approved };
        MentorshipRouting.CodeReview(D(("result", approvedNoMerge))).Outcome.Should().Be("Error");

        var timedOut = new CodeReviewWorkflowResult { Success = false, FinalStatus = PRReviewStatus.TimedOut };
        MentorshipRouting.CodeReview(D(("result", timedOut))).Outcome.Should().Be("TimedOut");

        var rejected = new CodeReviewWorkflowResult { Success = false, FinalStatus = PRReviewStatus.ChangesRequested };
        MentorshipRouting.CodeReview(D(("result", rejected))).Outcome.Should().Be("Error");

        MentorshipRouting.CodeReview(null).Outcome.Should().Be("Error");

        // The child's output round-trips through JSON in a persisted run.
        var json = JsonSerializer.SerializeToElement(merged);
        MentorshipRouting.CodeReview(D(("result", json))).Should().Be(("Approved", "abc"));
    }

    [Test]
    public void Assessment_FollowsTheAssessmentChildStatus()
    {
        MentorshipRouting.Assessment(D(("status", "Correct"))).Should().Be("Correct");
        MentorshipRouting.Assessment(D(("status", "Timeout"))).Should().Be("Timeout");
        MentorshipRouting.Assessment(D(("status", ""))).Should().Be("Error");
        MentorshipRouting.Assessment(null).Should().Be("Error");
    }

    [Test]
    public void BlockerLadder_AlwaysEndsWithASenior()
    {
        Enumerable.Range(0, 6).Select(MentorshipRouting.BlockerLadder)
            .Should().Equal("Hint", "Guidance", "Assistance", "Escalate", "Escalate", "Escalate");
    }

    [Test]
    public void Session_CancelledOrTimedOut_StopsTheFlow()
    {
        MentorshipRouting.Session(new MentorshipSession { Status = SessionStatus.Cancelled }).Should().Be("Cancelled");
        MentorshipRouting.Session(new MentorshipSession { CurrentState = MentorshipState.TIMEOUT }).Should().Be("TimedOut");
        MentorshipRouting.Session(new MentorshipSession()).Should().Be("Active");
    }

    [Test]
    public void Merge_RequiresAMergeCommit()
    {
        MentorshipRouting.Merge("sha").Should().Be("Merged");
        MentorshipRouting.Merge("").Should().Be("Error");
        MentorshipRouting.Merge(null).Should().Be("Error");
    }

    [Test]
    public void FlowNodeActivities_NoLongerRollDiceForRoutingDecisions()
    {
        // The named routing nodes decided Approved / Complete / Passed / Approved from
        // Random.Shared. None of the routing nodes may use it.
        var source = File.ReadAllText(Path.Combine(ElsaRoot(), "src", "Tamma.Activities", "Mentorship", "FlowNodeActivities.cs"));
        foreach (var cls in new[]
                 {
                     "ReviewPlanActivity", "MonitorProgressFlowActivity", "QualityGateFlowActivity",
                     "MonitorReviewFlowActivity", "DiagnoseBlockerFlowActivity", "AssessJuniorFlowActivity",
                     "AutoFixIssuesActivity", "ManualFixRequiredActivity",
                 })
            ClassBody(source, cls).Should().NotContain("Random.", $"{cls} must route on real results");
    }

    // ── The C# mentorship flowchart ───────────────────────────────────

    [Test]
    public void MentorshipWorkflow_RoutingNodesReadTheirChildResults()
    {
        var g = new FlowGraph(new MentorshipWorkflow());
        g.Activity<MonitorProgressFlowActivity>("MonitorProgress").TddResult.Expression!.Type.Should().Be("Delegate");
        g.Activity<QualityGateFlowActivity>("QualityGateCheck").TestingResult.Expression!.Type.Should().Be("Delegate");
        g.Activity<MonitorReviewFlowActivity>("MonitorReview").ReviewResult.Expression!.Type.Should().Be("Delegate");
        g.Activity<ReviewPlanActivity>("ReviewPlan").PlanStatus.Expression!.Type.Should().Be("Delegate");
        g.Activity<MergeAndCompleteFlowActivity>("MergeAndComplete").MergeSha.Expression!.Type.Should().Be("Delegate");

        // Testing runs before the quality gate that judges it.
        g.HasEdge("DispatchTesting", "QualityGateCheck").Should().BeTrue();
        g.HasEdge("QualityGateCheck", "DispatchTesting", "Passed").Should().BeFalse();
    }

    [Test]
    public void MentorshipWorkflow_MergeIsReachableOnlyFromAnApprovedReview()
    {
        var g = new FlowGraph(new MentorshipWorkflow());
        g.Sources("MergeAndComplete").Should().Equal("MonitorReview");
        g.HasEdge("MonitorReview", "MergeAndComplete", "Approved").Should().BeTrue();
        g.HasEdge("GuardReviewIterations", "MergeAndComplete").Should().BeFalse("no force-merge");
        g.HasEdge("ReRequestReview", "MergeAndComplete").Should().BeFalse("no force-merge");
        g.HasEdge("MonitorProgress", "MonitorProgress").Should().BeFalse("no Steady self-loop");
        g.HasEdge("MonitorReview", "MonitorReview").Should().BeFalse("no Pending self-loop");
    }

    [Test]
    public void MentorshipWorkflow_CancelAndTimeout_AreReachable()
    {
        var g = new FlowGraph(new MentorshipWorkflow());
        var all = g.Reachable("InitRetryLimits");
        all.Should().Contain("Cancelled").And.Contain("Timeout");

        g.HasEdge("DispatchTdd", "CheckSessionAfterTdd").Should().BeTrue();
        g.HasEdge("CheckSessionAfterTdd", "Cancelled", "Cancelled").Should().BeTrue();
        g.HasEdge("CheckSessionAfterReview", "Cancelled", "Cancelled").Should().BeTrue();
        g.HasEdge("CheckSessionAfterReview", "Timeout", "TimedOut").Should().BeTrue();
        g.HasEdge("MonitorReview", "Timeout", "TimedOut").Should().BeTrue();
        g.HasEdge("AssessJuniorCapability", "Timeout", "Timeout").Should().BeTrue();
    }

    // ── Legacy JSON merge step ────────────────────────────────────────

    [Test]
    public void MergeComplete_DoesNotCompleteTheSessionOnAFailedMerge()
    {
        MergeCompleteActivity.CompletionGate(true, true, new GitHubMergeResult { Success = true, MergeSha = "x" }).Complete.Should().BeTrue();
        MergeCompleteActivity.CompletionGate(true, true, new GitHubMergeResult { Success = false, Error = "conflict" }).Complete.Should().BeFalse();
        MergeCompleteActivity.CompletionGate(true, false, null).Complete.Should().BeFalse();
        MergeCompleteActivity.CompletionGate(true, true, null).Complete.Should().BeFalse();
    }

    [Test]
    public void LegacyJson_ChecksQualityReviewAndMergeBeforeCompleting()
    {
        var root = JsonNode.Parse(File.ReadAllText(Path.Combine(ElsaRoot(), "workflows", "autonomous-mentorship.json")))!;

        var top = root["root"]!["activities"]!.AsArray().Select(a => a!["id"]!.GetValue<string>()).ToList();
        top.Should().NotContain(new[] { "prepare-review", "merge-and-complete", "set-complete-state", "complete-log" },
            "nothing after the quality gate may run unconditionally");

        PathTo(root["root"]!, "merge-and-complete").Should().ContainInOrder("quality-check:then", "review-approved-check:then");
        PathTo(root["root"]!, "set-complete-state").Should().ContainInOrder("quality-check:then", "review-approved-check:then", "merge-check:then");
        PathTo(root["root"]!, "prepare-review").Should().Contain("quality-check:then");
    }

    // ── helpers ──────────────────────────────────────────────────────

    /// <summary>The chain of "id:branch" containers leading to the activity with <paramref name="id"/>.</summary>
    private static List<string> PathTo(JsonNode node, string id)
    {
        var path = new List<string>();
        return Find(node, id, path) ? path : throw new AssertionException($"'{id}' not found");

        static bool Find(JsonNode? n, string id, List<string> path)
        {
            if (n is not JsonObject o) return false;
            if (o["id"]?.GetValue<string>() == id) return true;
            var self = o["id"]?.GetValue<string>() ?? "?";
            foreach (var (key, child) in o)
            {
                var children = child switch
                {
                    JsonArray arr => arr.ToList(),
                    JsonObject obj => new List<JsonNode?> { obj },
                    _ => new List<JsonNode?>(),
                };
                foreach (var c in children)
                {
                    path.Add($"{self}:{key}");
                    if (Find(c, id, path)) return true;
                    path.RemoveAt(path.Count - 1);
                }
            }
            return false;
        }
    }

    private static string ClassBody(string source, string className)
    {
        var start = source.IndexOf($"public class {className} ", StringComparison.Ordinal);
        start.Should().BeGreaterThan(0, $"{className} must exist");
        var next = source.IndexOf("\npublic class ", start + 1, StringComparison.Ordinal);
        return next < 0 ? source[start..] : source[start..next];
    }

    private static string ElsaRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln")))
            dir = dir.Parent;
        return dir?.FullName ?? throw new InvalidOperationException("apps/tamma-elsa not found");
    }
}
