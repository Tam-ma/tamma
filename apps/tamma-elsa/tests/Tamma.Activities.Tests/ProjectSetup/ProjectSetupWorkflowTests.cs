using System.Text.Json;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.ProjectSetup;
using Tamma.Activities.Tests.Workflows.DeadEnds;
using Tamma.Core.ProjectSetup;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.ProjectSetup;

[TestFixture]
public class ProjectSetupWorkflowTests
{
    private static FlowGraph Graph() => new(new ProjectSetupWorkflow());

    private static string Source() => File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
        "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", "ProjectSetupWorkflow.cs"));

    [Test]
    public void DefinitionId_IsProjectSetup()
        => ProjectSetupWorkflow.DefinitionId.Should().Be("project-setup");

    [Test]
    public void BadInput_OrAFailedScan_WritesNothing()
    {
        var g = Graph();
        g.HasEdge("ProjectSetupInputsOk", "SetProjectSetupInvalid", "False").Should().BeTrue();
        g.HasEdge("ScanProject", "SetProjectScanFailed", "Error").Should().BeTrue();
        foreach (var (id, port) in new[] { ("ProjectSetupInputsOk", "False"), ("ScanProject", "Error") })
            g.Reachable(id, port).Should().NotContain(new[] { "WaitProjectConventions", "OpenBootstrapPr", "CheckCiAndHygiene" });
    }

    [Test]
    public void APerson_PicksTheConventions_BeforeAnythingIsWritten()
    {
        var g = Graph();
        g.HasEdge("ScanProject", "EmitProjectConventionsRequested", "Done").Should().BeTrue();
        g.HasEdge("EmitProjectConventionsRequested", "WaitProjectConventions").Should().BeTrue();
        g.HasEdge("WaitProjectConventions", "EmitProjectConventionsSelected", WaitForProjectConventionsActivity.OutcomeSelected).Should().BeTrue();
        g.HasEdge("EmitProjectConventionsSelected", "OpenBootstrapPr").Should().BeTrue();
        g.Sources("OpenBootstrapPr").Should().BeEquivalentTo("EmitProjectConventionsSelected");

        foreach (var port in new[] { WaitForProjectConventionsActivity.OutcomeCancelled, WaitForProjectConventionsActivity.OutcomeInvalid })
            g.Reachable("WaitProjectConventions", port).Should().NotContain("OpenBootstrapPr", port)
                .And.Contain("EmitProjectSetupFailed");
    }

    [Test]
    public void TheBootstrapPr_WaitsForAHumanMerge_BeforeTheCheck()
    {
        var g = Graph();
        g.HasEdge("OpenBootstrapPr", "EmitProjectBootstrapPrOpened", OpenBootstrapPrActivity.OutcomeOpened).Should().BeTrue();
        g.HasEdge("EmitProjectBootstrapPrOpened", "WaitBootstrapMerged").Should().BeTrue();
        g.HasEdge("WaitBootstrapMerged", "CheckCiAndHygiene", "Merged").Should().BeTrue();
        g.HasEdge("WaitBootstrapMerged", "SetProjectMergeTimedOut", "TimedOut").Should().BeTrue();
        g.Activity<WaitForPRMergedActivity>("WaitBootstrapMerged").Should().NotBeNull();

        // Nothing to change: no PR, straight to the check.
        g.HasEdge("OpenBootstrapPr", "EmitProjectBootstrapUnchanged", OpenBootstrapPrActivity.OutcomeUnchanged).Should().BeTrue();
        g.HasEdge("EmitProjectBootstrapUnchanged", "CheckCiAndHygiene").Should().BeTrue();

        g.Reachable("OpenBootstrapPr", OpenBootstrapPrActivity.OutcomeError).Should().NotContain("CheckCiAndHygiene")
            .And.Contain("EmitProjectSetupFailed");
        // Tamma never merges the bootstrap PR itself.
        Source().Should().NotContain("MergePullRequest").And.NotContain("merge-approval");
    }

    [Test]
    public void TheCheck_IsAReadOnlyDevopsRun_OnTheDefaultBranch()
    {
        var run = Graph().Activity<WaitForAgentRunActivity>("CheckCiAndHygiene");
        run.Role.Expression!.Value.Should().Be("devops");
        // Its own read-only cell: configure-cicd asks the agent to write CI, and context-scan replies
        // in another shape; this run only writes the report ProjectSetupWork.ParseCheck reads.
        run.Action.Expression!.Value.Should().Be("check-project-setup");
        // The conventions are on the default branch by now; dispatch input stays small.
        run.AgentConfigJson.Should().BeNull();
        run.Task.Expression!.Value.Should().Be(ProjectSetupWork.CheckTask).And.Be("investigate");
        Source().Should().NotContain("AgentProvider").And.NotContain("claude-code");
    }

    [Test]
    public void TheCheck_RoutesEveryOutcome_AndMissingPracticesFileIssues()
    {
        var g = Graph();
        g.Ports("CheckCiAndHygiene").Should().BeEquivalentTo(
            WaitForAgentRunActivity.OutcomeReceived, WaitForAgentRunActivity.OutcomeTimeout, WaitForAgentRunActivity.OutcomeFailed);
        g.HasEdge("ProjectCheckValid", "SetProjectCheckFailed", "False").Should().BeTrue();
        g.HasEdge("ProjectAnythingMissing", "ProjectFileSetupIssues", "True").Should().BeTrue();
        g.HasEdge("ProjectAnythingMissing", "EmitProjectCiConfigured", "False").Should().BeTrue();
        g.Activity<DispatchWorkflow>("ProjectFileSetupIssues").WorkflowDefinitionId.Expression!.Value.Should().Be("create-issues");
        g.HasEdge("ProjectFileSetupIssues", "ProjectIssuesFiled").Should().BeTrue();
        g.HasEdge("ProjectIssuesFiled", "EmitProjectCiConfigured", "True").Should().BeTrue();
        g.HasEdge("ProjectIssuesFiled", "SetProjectIssuesFailed", "False").Should().BeTrue();
        // Issues that could not be filed are never reported as ready.
        g.Reachable("ProjectIssuesFiled", "False").Should().NotContain("EmitProjectSetupReady").And.Contain("EmitProjectSetupFailed");
        g.Reachable("ProjectIssuesFiled", "True").Should().Contain("EmitProjectSetupReady");
    }

    [Test]
    public void EveryPath_EndsInAnEvent_ThenTheOutputs()
    {
        var g = Graph();
        foreach (var (source, port) in new[]
        {
            ("ProjectSetupInputsOk", "False"), ("ScanProject", "Error"),
            ("WaitProjectConventions", WaitForProjectConventionsActivity.OutcomeCancelled),
            ("OpenBootstrapPr", OpenBootstrapPrActivity.OutcomeError), ("WaitBootstrapMerged", "TimedOut"),
            ("CheckCiAndHygiene", WaitForAgentRunActivity.OutcomeFailed), ("ProjectIssuesFiled", "False"),
        })
            g.Reachable(source, port).Should().Contain("EmitProjectSetupFailed", $"{source}/{port}").And.Contain("SetProjectSetupOutputs");
        g.Reachable("EmitProjectCiConfigured").Should().Contain("EmitProjectSetupReady").And.Contain("SetProjectSetupOutputs")
            .And.NotContain("EmitProjectSetupFailed");
    }

    [Test]
    public void ConventionsBookmark_IsScopedByTenantRepoAndRequest()
    {
        var a = WaitForProjectConventionsActivity.BookmarkName("t1", "acme/widgets", "r1");
        a.Should().StartWith("project-conventions-");
        a.Should().NotBe(WaitForProjectConventionsActivity.BookmarkName("t2", "acme/widgets", "r1"));
        a.Should().NotBe(WaitForProjectConventionsActivity.BookmarkName("t1", "acme/widget-s", "r1"));
        a.Should().NotBe(WaitForProjectConventionsActivity.BookmarkName("t1", "acme/widgets", "r2"));
        a.Should().Be(WaitForProjectConventionsActivity.BookmarkName("t1", "ACME/Widgets", "r1"));
    }

    [Test]
    public void ConventionsAnswer_SelectNeedsEverything_CancelNeedsNothing()
    {
        var selected = WaitForProjectConventionsActivity.Normalize("select", " go ", "text", ["Local", "prod"]);
        selected.Outcome.Should().Be(WaitForProjectConventionsActivity.OutcomeSelected);
        selected.TemplateKey.Should().Be("go");
        selected.Conventions.Should().Be("text");
        selected.Environments.Should().Equal("local", "prod");
        WaitForProjectConventionsActivity.Normalize("cancel", null, null, null).Outcome.Should().Be(WaitForProjectConventionsActivity.OutcomeCancelled);
        WaitForProjectConventionsActivity.Normalize("select", "", "text", null).Outcome.Should().Be(WaitForProjectConventionsActivity.OutcomeInvalid);
        WaitForProjectConventionsActivity.Normalize("approve", "go", "text", null).Outcome.Should().Be(WaitForProjectConventionsActivity.OutcomeInvalid);
        WaitForProjectConventionsActivity.Normalize("select", "go", "text", null).Environments.Should().Equal("local", "prod");
    }

    [Test]
    public void ConventionsAnswer_ReadsEnvironmentsInEveryShape()
    {
        using var doc = JsonDocument.Parse("""["dev","prod"]""");
        WaitForProjectConventionsActivity.ReadList(doc.RootElement).Should().Equal("dev", "prod");
        WaitForProjectConventionsActivity.ReadList(new List<string> { "qa" }).Should().Equal("qa");
        WaitForProjectConventionsActivity.ReadList("""["staging"]""").Should().Equal("staging");
        WaitForProjectConventionsActivity.ReadList("prod").Should().BeNull();
        WaitForProjectConventionsActivity.ReadList(null).Should().BeNull();
    }

    [Test]
    public void Scan_FailsClosed_AndSuggestsFromTheRootFiles()
    {
        ScanProjectActivity.Read(null).Error.Should().NotBeNull();
        ScanProjectActivity.Read(new ProjectScanApiResponse { Success = false, FailureReason = "nope" }).Error.Should().Be("nope");
        var ok = ScanProjectActivity.Read(new ProjectScanApiResponse
        {
            Success = true, DefaultBranch = "main", RootFiles = ["go.mod"], CurrentEnvironments = ["local"], RunnerState = "absent",
        });
        ok.Error.Should().BeNull();
        ok.Suggested.Should().Be("go");
        ok.CurrentEnvironmentsJson.Should().Be("""["local"]""");
    }

    [Test]
    public void Bootstrap_OnlyAClearAnswerMovesOn()
    {
        OpenBootstrapPrActivity.Classify(null).Outcome.Should().Be(OpenBootstrapPrActivity.OutcomeError);
        OpenBootstrapPrActivity.Classify(new ProjectBootstrapApiResponse { Success = true, Outcome = "opened", PullRequestNumber = 7 })
            .Outcome.Should().Be(OpenBootstrapPrActivity.OutcomeOpened);
        OpenBootstrapPrActivity.Classify(new ProjectBootstrapApiResponse { Success = true, Outcome = "opened" })
            .Outcome.Should().Be(OpenBootstrapPrActivity.OutcomeError, "an opened PR without a number cannot be waited on");
        OpenBootstrapPrActivity.Classify(new ProjectBootstrapApiResponse { Success = true, Outcome = "unchanged" })
            .Outcome.Should().Be(OpenBootstrapPrActivity.OutcomeUnchanged);
        OpenBootstrapPrActivity.Classify(new ProjectBootstrapApiResponse { Success = true, Outcome = "opened", PullRequestNumber = 7 }, governanceDenied: true)
            .Outcome.Should().Be(OpenBootstrapPrActivity.OutcomeError);
    }

    [Test]
    public void Events_NeverCarryTheConventionsText()
    {
        var evt = EmitProjectSetupEventActivity.Build(ProjectSetupEvents.ConventionsSelected, "acme/widgets", Guid.NewGuid().ToString(), 0,
            """{ "template": "go", "conventions": "secret-ish team text", "conventionsChars": 20 }""");
        evt.Data.Should().NotContainKey("conventions");
        evt.Data["template"].Should().Be("go");
        evt.Tags["flow"].Should().Be("project-setup");
        EmitProjectSetupEventActivity.Build(ProjectSetupEvents.Failed, null, null, 0, null).Status.Should().Be("error");
        EmitProjectSetupEventActivity.Build(ProjectSetupEvents.Ready, null, null, 3, null).Tags["prId"].Should().Be("3");
    }
}
