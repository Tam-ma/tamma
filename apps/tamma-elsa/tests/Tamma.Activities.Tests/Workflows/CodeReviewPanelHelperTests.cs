using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.Core;
using Tamma.Core.CodeReview;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Resume;
using Tamma.ElsaServer.Workflows;
using Tamma.ElsaServer.Workflows.Helpers;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The code review panel's roster and the pure pieces of the two pull-request gates. The
/// workflows themselves run in <see cref="ReviewGateExecutionTests"/>.
/// </summary>
[TestFixture]
public class CodeReviewPanelHelperTests
{
    [Test]
    public void DefaultPanel_IsTheFourDiffLenses_EachWithItsOwnAction()
    {
        CodeReviewPanelHelper.ResolveSeats(null).Should().Equal(
            new CodeReviewPanelHelper.Seat("senior_developer", "code-review"),
            new CodeReviewPanelHelper.Seat("security", "code-review-security"),
            new CodeReviewPanelHelper.Seat("tester", "code-review-coverage"),
            new CodeReviewPanelHelper.Seat("architect", "code-review-architecture"));
        CodeReviewPanelHelper.ResolveSeats("  ").Should().HaveCount(4);
    }

    [Test]
    public void DefaultRules_AreAUnanimousPanel_ThatRoundTrips()
    {
        var rules = AcceptanceRulesJson.Deserialize(CodeReviewPanelHelper.DefaultRulesJson());
        rules.ReviewerSelection.Mode.Should().Be(ReviewerMode.Panel);
        rules.ReviewerSelection.DecisionRule.Should().Be(ReviewDecisionRule.Unanimous);
        rules.ReviewerSelection.PanelRoles.Should().Equal("senior_developer", "security", "tester", "architect");
    }

    private static string Rules(params string[] roles) => AcceptanceRulesJson.Serialize((AcceptanceDefaults.Rules with
    {
        ReviewerSelection = new ReviewerSelection(ReviewerMode.Panel, null, roles, null, ReviewDecisionRule.Majority),
    }).Validate());

    [Test]
    public void TheRoster_ComesFromTheRules_InOrder_EachRoleOnce()
    {
        CodeReviewPanelHelper.ResolveSeats(Rules("architect", "developer", "architect")).Should().Equal(
            new CodeReviewPanelHelper.Seat("architect", "code-review-architecture"),
            new CodeReviewPanelHelper.Seat("developer", "code-review"));
    }

    [TestCase("devops")]
    [TestCase("product_owner")]
    [TestCase("tech_writer")]
    public void ARoleWithNoDiffReviewSeat_IsALoudError_NotASilentDrop(string role)
    {
        var act = () => CodeReviewPanelHelper.ResolveSeats(Rules("security", role));
        act.Should().Throw<TammaError>().Which.Code.Should().Be(ReviewerSelectionHelper.RoleNotOnDiffPanelCode);
    }

    [Test]
    public void Seats_RoundTrip_AndSeatAtIsNullPastTheEnd()
    {
        var json = CodeReviewPanelHelper.SerializeSeats(CodeReviewPanelHelper.ResolveSeats(null));
        CodeReviewPanelHelper.SeatAt(json, 1)!.Role.Should().Be("security");
        CodeReviewPanelHelper.SeatAt(json, 4).Should().BeNull();
        CodeReviewPanelHelper.SeatAt(json, -1).Should().BeNull();
        CodeReviewPanelHelper.SeatAt("not json", 0).Should().BeNull();
    }

    // ── A member's verdict ───────────────────────────────────────────────

    [Test]
    public void AMemberVerdict_CountsOnlyFromACleanRun_WithAnExactDecision()
    {
        CodeReviewPanelWorkflow.ReadMember("security", "code-review-security", true, "approve", "ok", "[]", null, "abc")
            .Should().BeEquivalentTo(new { Decision = "approve", Error = (string?)null });
        CodeReviewPanelWorkflow.ReadMember("security", "a", true, "request_changes", "s", "[]", null, "abc").Decision.Should().Be("request_changes");

        // A verdict that names no commit is unreadable: the branch's live head never stands in for it.
        CodeReviewPanelWorkflow.ReadMember("security", "a", true, "approve", "ok", "[]", null).Should()
            .BeEquivalentTo(new { Decision = (string?)null, CommitSha = (string?)null });
        CodeReviewPanelWorkflow.ReadMember("security", "a", true, "approve", "ok", "[]", null, "  ").Error
            .Should().Contain("did not name the commit");

        CodeReviewPanelWorkflow.ReadMember("security", "a", true, null, null, null, null).Error.Should().Contain("no verdict");
        CodeReviewPanelWorkflow.ReadMember("security", "a", false, "approve", "s", "[]", "the run changed the tree").Should()
            .BeEquivalentTo(new { Decision = (string?)null, Error = "the review run gave no verdict: the run changed the tree" },
                "an approve from a failed run is not an approval");
        CodeReviewPanelWorkflow.ReadMember("security", "a", true, "comment", "s", "[]", null).Decision.Should().BeNull();
    }

    // ── Structure ────────────────────────────────────────────────────────

    [Test]
    public void Panel_EveryReviewOutcomeIsWired_AndEveryPathEndsInThePostedCheck()
    {
        var g = new FlowGraph(new CodeReviewPanelWorkflow());
        var run = g.Activity<WaitForAgentRunActivity>("ReviewRun");
        run.Task.Expression!.Value.Should().Be("review", "every member is the runner's read-only review mode");

        g.Ports("ReviewRun").Should().BeEquivalentTo(
            WaitForAgentRunActivity.OutcomeReceived, WaitForAgentRunActivity.OutcomeTimeout, WaitForAgentRunActivity.OutcomeFailed);
        g.Reachable("ReviewRun", WaitForAgentRunActivity.OutcomeTimeout).Should().Contain("AggregatePanel")
            .And.NotContain("ResolveMemberPrompt", "a run that never came back stops the panel");
        g.Reachable("ReviewRun", WaitForAgentRunActivity.OutcomeReceived).Should().Contain("HasMoreReviewers");
        g.Reachable("ResolveMemberPrompt", "Failed").Should().Contain("HasMoreReviewers",
            "a member with no prompt is recorded and the rest still review");

        g.HasEdge("CheckReviewRunSupported", "EmitPanelSkipped", "Unsupported").Should().BeTrue();
        g.Reachable("CheckReviewRunSupported", "Unsupported").Should().NotContain("ReviewRun").And.NotContain("AggregatePanel");

        // Every path — aggregated or skipped — goes through the post, and both post outcomes set outputs.
        g.Reachable("AggregatePanel").Should().Contain("PostPanelFindings");
        g.Reachable("EmitPanelSkipped").Should().Contain("PostPanelFindings");
        g.HasEdge("PostPanelFindings", "PanelPosted", "Posted").Should().BeTrue();
        g.HasEdge("PostPanelFindings", "PanelNotPosted", "Failed").Should().BeTrue();
    }

    [Test]
    public void Scan_EveryRunOutcomeIsEvaluated_AndTheResultIsAlwaysPosted()
    {
        var g = new FlowGraph(new SecurityScanWorkflow());
        var run = g.Activity<WaitForAgentRunActivity>("RunSecurityScan");
        run.Task.Expression!.Value.Should().Be(SecurityScanWorkflow.ScanTask);
        foreach (var outcome in new[] { WaitForAgentRunActivity.OutcomeReceived, WaitForAgentRunActivity.OutcomeTimeout, WaitForAgentRunActivity.OutcomeFailed })
            g.HasEdge("RunSecurityScan", "EvaluateSecurityScan", outcome).Should().BeTrue($"{outcome} must be decided, not dropped");
        g.Reachable("EvaluateSecurityScan").Should().Contain("EmitSecurityScanResult").And.Contain("PostSecurityScanResult");
        g.HasEdge("PostSecurityScanResult", "SecurityScanReported", "Posted").Should().BeTrue();
        g.HasEdge("PostSecurityScanResult", "SecurityScanNotReported", "Failed").Should().BeTrue();

        SecurityScanWorkflow.BuildScanPlanJson(null, 7).Should().Be("{\"baseBranch\":\"main\",\"prNumber\":7}");
        SecurityScanWorkflow.MissingReason(false, "RUNNER_OUTDATED").Should().Contain("RUNNER_OUTDATED");
        SecurityScanWorkflow.MissingReason(true, null).Should().Contain("no report");
    }

    [Test]
    public void ScanDecision_AFailedRunIsUnavailable_ButABlockingFindingIsNeverDowngraded()
    {
        const string clean = "{\"scanners\":[{\"name\":\"gitleaks\",\"kind\":\"secrets\",\"status\":\"ran\"},{\"name\":\"npm-audit\",\"kind\":\"dependencies\",\"status\":\"ran\"}],\"findings\":[]}";
        const string blocking = "{\"scanners\":[{\"name\":\"gitleaks\",\"kind\":\"secrets\",\"status\":\"ran\"}],\"findings\":[{\"scanner\":\"gitleaks\",\"kind\":\"secrets\",\"severity\":\"critical\",\"title\":\"AWS access token\"}]}";

        SecurityScanWorkflow.Decide(true, clean, null).Decision.Status.Should().Be("passed");
        SecurityScanWorkflow.Decide(false, clean, "the branch moved").Decision.Status.Should().Be("unavailable",
            "a clean report from a failed run proves nothing");
        SecurityScanWorkflow.Decide(false, clean, "the branch moved").Report.Should().BeNull();
        SecurityScanWorkflow.Decide(false, blocking, "the branch moved").Decision.Status.Should().Be("blocked",
            "unavailable reaches the human merge gate; a known blocking finding must not");
        SecurityScanWorkflow.Decide(true, null, null).Decision.Status.Should().Be("unavailable");
    }

    [Test]
    public void TheMergeGate_OpensOnlyForTheJudgedCommit_AndAStaleMergeIsAHandOver()
    {
        var g = new FlowGraph(new SingleIssueCycleWorkflow());
        // Every way into the merge gate goes through the head check.
        g.Sources("MergeApprovalGate").Should().Equal("CheckJudgedHead");
        g.HasEdge("CheckJudgedHead", "MergeApprovalGate", "Current").Should().BeTrue();
        foreach (var outcome in new[] { "Moved", "Unknown" })
        {
            g.Reachable("CheckJudgedHead", outcome).Should().Contain("ReportJudgedHeadStaleAtGate")
                .And.NotContain("MergeApprovalGate").And.NotContain("WaitForPRMerged");
        }
        g.Ports("CheckJudgedHead").Distinct().Should().BeEquivalentTo("Current", "Moved", "Unknown");
        g.Activity<ReportCycleResultActivity>("ReportJudgedHeadStaleAtGate").Reason.Expression!.Value.Should().Be("needsHuman");

        // The gate's "stale" outcome (the API refused the merge) is a hand-over too, never the merge wait.
        g.Reachable("GateOutcomeSwitch", "Stale").Should().Contain("ReportJudgedHeadStaleAtMerge")
            .And.NotContain("WaitForPRMerged").And.NotContain("EmitStepFailed");

        // The gate passes the judged commit down to the merge.
        var gate = new FlowGraph(new MergeApprovalWorkflow());
        gate.HasEdge("EmitMergeFailed", "MergeRefusedStale").Should().BeTrue();
        gate.HasEdge("MergeRefusedStale", "StaleOutputs", "True").Should().BeTrue();
        gate.HasEdge("MergeRefusedStale", "EmitEscalated", "False").Should().BeTrue("any other merge failure still escalates");
        MergeApprovalWorkflow.IsHeadMoved("HEAD_MOVED").Should().BeTrue();
        MergeApprovalWorkflow.IsHeadMoved("GIT_CONFLICT").Should().BeFalse();
        MergeApprovalWorkflow.IsHeadMoved(null).Should().BeFalse();
        TaxonomyDriftBuildTests.MaterializeDispatchInput(nameof(MergeApprovalWorkflow), "DispatchMerge")!
            .Should().ContainKey("expectedHeadSha");
    }

    [Test]
    public void AnOldRunner_IsAHandOver_NotAnError()
    {
        var g = new FlowGraph(new SingleIssueCycleWorkflow());
        g.HasEdge("SecurityScanOk", "ScanRunnerOutdated", "True").Should().BeTrue();
        g.Reachable("ScanRunnerOutdated", "True").Should().Contain("ReportRunnerOutdatedAtScan")
            .And.NotContain("EmitStepFailed").And.NotContain("ReviewPanel").And.NotContain("MergeApprovalGate");
        g.Reachable("PanelRunnerOutdated", "True").Should().Contain("ReportRunnerOutdatedAtReview")
            .And.NotContain("EmitStepFailed").And.NotContain("MergeApprovalGate");
        g.Activity<ReportCycleResultActivity>("ReportRunnerOutdatedAtScan").Reason.Expression!.Value.Should().Be("needsHuman");

        SecurityScanWorkflow.IsRunnerOutdated(false, "RUNNER_OUTDATED").Should().BeTrue();
        SecurityScanWorkflow.IsRunnerOutdated(false, "capability_unsupported").Should().BeFalse(
            "a platform with no scan mode has no runner to upgrade");
        SecurityScanWorkflow.IsRunnerOutdated(true, "RUNNER_OUTDATED").Should().BeFalse();

        // The note names the version the shipped runner carries, so it cannot go stale silently.
        var shipped = System.Text.RegularExpressions.Regex.Match(
            File.ReadAllText(Path.Combine(ElsaRoot(), "runner", "github-actions", "tamma-agent.yml")),
            "(?m)^# tamma-runner-version: (.+)$").Groups[1].Value.Trim();
        CodeReviewPanel.RunnerUpgradeNote.Should().StartWith($"Upgrade the Tamma runner to {shipped} to enable code review and security scan");
        CodeReviewPanel.RunnerUpgradeNote.Should().Contain("/runner/install").And.Contain("install-runner.sh --upgrade");
    }

    private static string ElsaRoot()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "Tamma.sln"))) dir = dir.Parent;
        return dir!.FullName;
    }

    [Test]
    public void TheReviewedCommit_IsTheOneCommitTheMembersWithAVerdictReviewed()
    {
        static PanelMemberResult M(string role, string? decision, string? sha, string? error = null)
            => new(role, "a", decision, "s", "[]", error, sha);

        CodeReviewPanel.JudgedCommit(new[] { M("a", "approve", "abc"), M("b", "approve", "ABC") }).Should().Be("abc");
        CodeReviewPanel.JudgedCommit(new[] { M("a", "approve", "abc"), M("b", "approve", "def") }).Should().Be(JudgedHead.Mixed);
        CodeReviewPanel.JudgedCommit(new[] { M("a", "approve", "abc"), M("b", null, "def", "no verdict") }).Should().Be("abc",
            "a member without a verdict judged nothing");
        CodeReviewPanel.JudgedCommit(Array.Empty<PanelMemberResult>()).Should().BeNull();

        CodeReviewPanelWorkflow.ReadMember("a", "x", true, "approve", "s", "[]", null, " abc ").CommitSha.Should().Be("abc");
        CodeReviewPanelWorkflow.ReadMember("a", "x", false, "approve", "s", "[]", "failed", "abc").CommitSha.Should().BeNull();
    }

    [Test]
    public void BothGates_DeclareTheirSuspendActivity()
    {
        foreach (var type in new[] { typeof(CodeReviewPanelWorkflow), typeof(SecurityScanWorkflow) })
        {
            var attr = (ResumeBehaviorAttribute)Attribute.GetCustomAttribute(type, typeof(ResumeBehaviorAttribute))!;
            attr.Should().NotBeNull();
            attr.SuspendActivities.Should().Contain(typeof(WaitForAgentRunActivity));
        }
    }

    // ── The platform check and the events ────────────────────────────────

    [Test]
    public void ReadOnlyRunSupport_IsUnsupportedOnlyOnAPositiveAnswerNamingGitLab()
    {
        static GitCapabilitiesResponse Probe(bool success, string? kind) => new() { Success = success, PlatformKind = kind };

        CheckReadOnlyRunSupportedActivity.Evaluate(Probe(true, "gitlab"), out var kind).Should().BeFalse();
        kind.Should().Be("gitlab");
        CheckReadOnlyRunSupportedActivity.Evaluate(Probe(true, "GitLab"), out _).Should().BeFalse();
        CheckReadOnlyRunSupportedActivity.Evaluate(Probe(true, "github"), out _).Should().BeTrue();
        CheckReadOnlyRunSupportedActivity.Evaluate(Probe(true, "gitea"), out _).Should().BeTrue();
        CheckReadOnlyRunSupportedActivity.Evaluate(Probe(false, "gitlab"), out _).Should().BeTrue("a failed probe is unknown, not unsupported");
        CheckReadOnlyRunSupportedActivity.Evaluate(Probe(true, null), out _).Should().BeTrue();
        CheckReadOnlyRunSupportedActivity.Evaluate(null, out _).Should().BeTrue("an unreachable probe must never skip the review");
    }

    [Test]
    public void GateEvents_AreLoudWhenTheGateDidNotPass()
    {
        ReviewGateEvents.ForScanStatus("passed").Should().Be(ReviewGateEvents.ScanPassed);
        ReviewGateEvents.ForScanStatus("blocked").Should().Be(ReviewGateEvents.ScanBlocked);
        ReviewGateEvents.ForScanStatus("unavailable").Should().Be(ReviewGateEvents.ScanUnavailable);
        ReviewGateEvents.ForScanStatus(null).Should().Be(ReviewGateEvents.ScanUnavailable, "an unknown status is never recorded as passed");

        ReviewGateEvents.StatusFor(ReviewGateEvents.ScanPassed, "passed").Should().Be("success");
        ReviewGateEvents.StatusFor(ReviewGateEvents.ScanBlocked, "blocked").Should().Be("error");
        ReviewGateEvents.StatusFor(ReviewGateEvents.ScanUnavailable, "unavailable").Should().Be("error");
        ReviewGateEvents.StatusFor(ReviewGateEvents.PanelCompleted, CodeReviewPanel.Approve).Should().Be("success");
        ReviewGateEvents.StatusFor(ReviewGateEvents.PanelCompleted, CodeReviewPanel.RequestChanges).Should().Be("success");
        ReviewGateEvents.StatusFor(ReviewGateEvents.PanelCompleted, CodeReviewPanel.Unreadable).Should().Be("error");
        ReviewGateEvents.StatusFor(ReviewGateEvents.MemberReviewed, "no_verdict").Should().Be("error");
        ReviewGateEvents.StatusFor(ReviewGateEvents.PanelSkipped, CodeReviewPanel.Skipped).Should().Be("success");
        ReviewGateEvents.StatusFor(ReviewGateEvents.RunnerOutdated, CodeReviewPanel.RunnerOutdated).Should().Be("error");
        ReviewGateEvents.StatusFor(ReviewGateEvents.HeadMoved, JudgedHead.Moved).Should().Be("error");
    }

    [Test]
    public void GateEvent_CarriesTheTagsAndData_AndCapsTheDetail()
    {
        var tenant = Guid.NewGuid();
        var evt = EmitReviewGateEventActivity.Build(ReviewGateEvents.MemberReviewed, 42, 7, "acme/widgets", tenant,
            "request_changes", new string('x', EmitReviewGateEventActivity.MaxDetailChars + 10), "security", "{\"findingsCount\":2}");

        evt.EventType.Should().Be(ReviewGateEvents.MemberReviewed);
        evt.Tags!["issueNumber"].Should().Be("42");
        evt.Tags["prId"].Should().Be("7");
        evt.Tags["repository"].Should().Be("acme/widgets");
        evt.Tags["tenantId"].Should().Be(tenant.ToString("D"));
        evt.Tags["role"].Should().Be("security");
        evt.Data["outcome"].Should().Be("request_changes");
        evt.Data["findingsCount"]!.ToString().Should().Be("2");
        ((string)evt.Data["detail"]!).Length.Should().Be(EmitReviewGateEventActivity.MaxDetailChars);

        EmitReviewGateEventActivity.Build(ReviewGateEvents.ScanPassed, 0, 0, null, null, "passed", null, null, "not json")
            .Data.Should().ContainKey("outcome").And.NotContainKey("detail");
    }

    [Test]
    public void FindingsComment_IsCappedBelowThePlatformLimit()
    {
        PostPullRequestFindingsActivity.Cap(new string('a', PostPullRequestFindingsActivity.MaxBodyChars + 500))
            .Length.Should().BeLessThan(65_536);
        PostPullRequestFindingsActivity.Cap("short").Should().Be("short");
        PostPullRequestFindingsActivity.Cap(null).Should().Be("");
    }

    [Test]
    public void ResultJson_SecurityScan_IsParsed_AndAnImplementResultHasNone()
    {
        var artifact = AgentResultArtifactParser.ParseResultJson("""
            {"success":true,"task":"security-scan","security_scan":{"status":"passed","truncated":false,
             "scanners":[{"name":"gitleaks","kind":"secrets","status":"ran","reason":null}],"findings":[]}}
            """)!;
        artifact.SecurityScan!.Scanners.Should().ContainSingle().Which.Name.Should().Be("gitleaks");

        AgentResultArtifactParser.ParseResultJson("{\"success\":true,\"task\":\"implement\",\"security_scan\":null}")!
            .SecurityScan.Should().BeNull();
        AgentResultArtifactParser.ParseResultJson("{\"success\":true,\"security_scan\":\"passed\"}")!
            .SecurityScan.Should().BeNull("a bare status string is not a report");
    }

    // ── Desktop #503: the member event records which model reviewed ──

    [Test]
    public void TheMemberEvent_RecordsTheChoice_AndWhatTheRunUsed()
    {
        var choice = """{"authorModel":"claude-opus-5-5","reviewerModel":"claude-sonnet-5-5","reviewerModelListed":true,"reviewerIndependent":true}""";
        using var used = System.Text.Json.JsonDocument.Parse(CodeReviewPanelHelper.MemberModelJson(choice, "claude-sonnet-5-5")!);
        used.RootElement.GetProperty("reviewerModelUsed").GetString().Should().Be("claude-sonnet-5-5");
        used.RootElement.GetProperty("reviewerIndependent").GetBoolean().Should().BeTrue();

        // The runner fell back to the author's model (an older runner ignores the plan's model).
        using var same = System.Text.Json.JsonDocument.Parse(CodeReviewPanelHelper.MemberModelJson(choice, "claude-opus-5-5[1m]")!);
        same.RootElement.GetProperty("reviewerIndependent").GetBoolean().Should().BeFalse("what actually ran decides");
    }

    [Test]
    public void TheMemberEvent_HasNoModelData_WhenNothingIsKnown()
    {
        CodeReviewPanelHelper.MemberModelJson(null, null).Should().BeNull();
        CodeReviewPanelHelper.MemberModelJson("not json", "not a model").Should().BeNull();
    }
}
