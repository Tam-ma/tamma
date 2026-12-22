using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Dependencies;
using Tamma.Activities.Tests.Workflows;
using Tamma.Core.Dependencies;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Dependencies;

[TestFixture]
public class DependencyUpdatesWorkflowTests
{
    private Flowchart _flowchart = null!;

    [SetUp]
    public void SetUp()
        => _flowchart = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new DependencyUpdatesWorkflow()));

    private List<string> Ports(string id)
        => _flowchart.Connections.Where(c => c.Source.Activity.Id == id).Select(c => c.Source.Port ?? "").ToList();

    private string? Target(string id, string port)
        => _flowchart.Connections
            .Where(c => c.Source.Activity.Id == id && c.Source.Port == port)
            .Select(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c))
            .FirstOrDefault();

    private WaitForAgentRunActivity Run(string id)
        => _flowchart.Activities.OfType<WaitForAgentRunActivity>().Single(a => a.Id == id);

    [Test]
    public void DefinitionId_IsDependencyUpdates()
        => WorkflowTestHelper.BuildWorkflow(new DependencyUpdatesWorkflow()).Object.DefinitionId.Should().Be("dependency-updates");

    [Test]
    public void AgentRuns_NameARoleAndAnAction_NotAProvider()
    {
        var scan = Run("DepsScan");
        scan.Role.Expression!.Value.Should().Be("security");
        scan.Action.Expression!.Value.Should().Be("audit-dependencies");
        scan.Task.Expression!.Value.Should().Be(DependencyUpdatesWorkflow.ScanTask);

        var apply = Run("DepsApply");
        apply.Role.Expression!.Value.Should().Be("developer");
        apply.Action.Expression!.Value.Should().Be("update-dependencies");
        apply.Task.Expression!.Value.Should().Be(DependencyUpdatesWorkflow.ApplyTask);

        var source = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", "DependencyUpdatesWorkflow.cs"));
        source.Should().NotContain("AgentProvider").And.NotContain("claude-code");
    }

    [Test]
    public void AgentRuns_RouteEveryOutcome_AndFailClosed()
    {
        Ports("DepsScan").Should().BeEquivalentTo(new[] { "Received", "Timeout", "Failed" });
        Ports("DepsApply").Should().BeEquivalentTo(new[] { "Received", "Timeout", "Failed" });
        Target("DepsScan", "Timeout").Should().Be("SetDepsScanFailed");
        Target("DepsScan", "Failed").Should().Be("SetDepsScanFailed");
        Target("DepsScanValid", "False").Should().Be("SetDepsScanFailed");
        Target("DepsApply", "Failed").Should().Be("SetDepsApplyFailed");
        Target("DepsApplyValid", "False").Should().Be("SetDepsApplyFailed");
    }

    [Test]
    public void ScanThenGroupThenApply_InOrder()
    {
        Target("DepsBranchOk", "True").Should().Be("DepsScan");
        Target("DepsScanValid", "True").Should().Be("EmitDepsMajorReviewed");
        Target("DepsNothingToDo", "True").Should().Be("EmitDepsNothingToDo");
        Target("DepsHasUpdates", "True").Should().Be("DepsApply");
        Target("DepsHasUpdates", "False").Should().Be("DepsHasIssues");
        Target("DepsAnyApplied", "True").Should().Be("DepsPullRequest");
        Target("DepsAnyApplied", "False").Should().Be("SetDepsIssuesOnly");
    }

    [Test]
    public void PullRequest_ThenCi_ThenTheHumanGate()
    {
        Target("DepsPrOk", "True").Should().Be("EmitDepsPrOpened");
        Target("DepsPrOk", "False").Should().Be("SetDepsPrFailed");
        Target("DepsCiOk", "True").Should().Be("DepsMergeApproval");
        Target("DepsCiOk", "False").Should().Be("SetDepsCiFailed");
        Target("DepsGateRejected", "True").Should().Be("DepsClosePr");

        var dispatched = _flowchart.Activities.OfType<DispatchWorkflow>()
            .Select(d => d.WorkflowDefinitionId.Expression!.Value?.ToString()).ToList();
        dispatched.Should().Contain(new[] { "create-issues", "branch-creation", "pull-request", "ci-with-debug-retry", "merge-approval" });
    }

    [Test]
    public void EmitsTheDesignEvents()
    {
        var types = _flowchart.Activities.OfType<EmitDependencyUpdateEventActivity>()
            .Select(e => e.EventType.Expression!.Value?.ToString()).ToList();
        types.Should().Contain(new[]
        {
            DependencyUpdateEvents.Started, DependencyUpdateEvents.NothingToDo, DependencyUpdateEvents.MajorReviewed,
            DependencyUpdateEvents.GroupFailed, DependencyUpdateEvents.PrOpened, DependencyUpdateEvents.IssueFiled,
            DependencyUpdateEvents.Failed, DependencyUpdateEvents.Completed, DependencyUpdateEvents.Escalated,
        });
    }

    [Test]
    public void ReviewFixes_FailClosedEdges()
    {
        // Unsupported CI is not a pass: the decision reads only `passed`.
        Target("DepsCiOk", "False").Should().Be("SetDepsCiFailed");
        // A failed create-issues run fails the flow instead of reporting issues filed.
        _flowchart.Connections.Where(c => c.Source.Activity.Id == "DepsFileIssues")
            .Select(c => WorkflowTestHelper.ResolvedTargetId(_flowchart, c)).Should().Equal("DepsIssuesOk");
        Target("DepsIssuesOk", "True").Should().Be("EmitDepsIssueFiled");
        Target("DepsIssuesOk", "False").Should().Be("SetDepsIssuesFailed");
        // A rejected PR that could not be closed goes to a person.
        Target("DepsClosePr", "Closed").Should().Be("SetDepsRejected");
        Target("DepsClosePr", "Error").Should().Be("SetDepsCloseFailed");
    }

    [Test]
    public void Branch_IsReused_SoThereIsOneOpenDependencyPr()
    {
        var branch = _flowchart.Activities.OfType<DispatchWorkflow>().Single(d => d.Id == "DepsBranch");
        var source = File.ReadAllText(Path.Combine(TestContext.CurrentContext.TestDirectory,
            "..", "..", "..", "..", "..", "src", "Tamma.ElsaServer", "Workflows", "DependencyUpdatesWorkflow.cs"));
        branch.Should().NotBeNull();
        source.Should().Contain("[\"conflictStrategy\"] = \"reuse\"");
    }

    [Test]
    public void FetchUntriaged_ReadsTheEngineRouteShape_AndRawGitHubAlerts()
    {
        var alerts = Tamma.Activities.ADL.FetchUntriagedItemsActivity.ParseDependabotAlerts("""
            {"dependabot":[{"number":1,"dependency":{"package":{"ecosystem":"npm","name":"lodash"}},
              "security_advisory":{"cve_id":"CVE-2021-23337","severity":"critical","summary":"Command injection"},
              "security_vulnerability":{"vulnerable_version_range":"< 4.17.21","first_patched_version":{"identifier":"4.17.21"}}},
              {"number":2}],
             "codeScanning":[]}
            """);

        alerts.Should().ContainSingle();
        alerts[0].Package.Should().Be("lodash");
        alerts[0].CveId.Should().Be("CVE-2021-23337");
        alerts[0].Severity.Should().Be("critical");
        alerts[0].FixVersion.Should().Be("4.17.21");
        Tamma.Activities.ADL.FetchUntriagedItemsActivity.ParseDependabotAlerts("""[{"package":"a","severity":"low"}]""")
            .Should().ContainSingle(a => a.Package == "a");
        Tamma.Activities.ADL.FetchUntriagedItemsActivity.ParseDependabotAlerts("nope").Should().BeEmpty();
    }

    [Test]
    public void SplitTriageItems_ReadsSerializedTriageItems()
    {
        var item = new Tamma.Activities.ADL.TriageItem
        {
            Type = "dependabot-alert", Severity = "critical",
            Metadata = new() { ["package"] = "lodash", ["cveId"] = "CVE-1" },
        };
        var json = System.Text.Json.JsonSerializer.Serialize(new[] { item });

        var (_, count, runs) = DependencyAlerts.SplitTriageItems(json);

        count.Should().Be(0);
        runs.Should().ContainSingle();
        DependencyAlerts.Parse(runs[0]).Single().IsCritical.Should().BeTrue();
    }

    [Test]
    public void ResultParser_CompactsAPrettyPrintedReport()
        => AgentResultArtifactParser.ParseResultJson("{\n  \"success\": true,\n  \"report\": {\n    \"a\": 1\n  }\n}")!
            .Report.Should().Be("{\"a\":1}");

    [Test]
    public void FirstIssueNumber_ReadsCreatedOrFoundIssue()
    {
        DependencyUpdatesWorkflow.FirstIssueNumber(new Dictionary<string, object>
        {
            ["itemsJson"] = """[{"key":null,"title":"Dependency updates","number":12,"created":false}]""",
        }).Should().Be(12);
        DependencyUpdatesWorkflow.FirstIssueNumber(new Dictionary<string, object> { ["itemsJson"] = "[]" }).Should().Be(0);
        DependencyUpdatesWorkflow.FirstIssueNumber(new Dictionary<string, object> { ["itemsJson"] = "nope" }).Should().Be(0);
        DependencyUpdatesWorkflow.FirstIssueNumber(null).Should().Be(0);
    }

    [Test]
    public void IssueDrafts_AllFailedFilesOneIssue_PartialDoesNot()
    {
        var plan = DependencyGrouping.Group(
            [new DependencyCandidate("a", "npm", "1.0.0", "1.0.1", "patch", null, null, null, null, [])], false);

        DependencyUpdatesWorkflow.IssueDrafts(plan, new DependencyApplyResult([], [("patch and minor updates", "x")]), "2026-12-02")
            .Should().ContainSingle();
        DependencyUpdatesWorkflow.IssueDrafts(plan, new DependencyApplyResult(["patch and minor updates"], []), "2026-12-02")
            .Should().BeEmpty();
    }

    [Test]
    public void SessionSuffix_IsShortAndStable()
    {
        DependencyUpdatesWorkflow.SessionSuffix("0123-4567-89ab-cdef-ffff").Should().Be("0123456789ab");
        DependencyUpdatesWorkflow.SessionSuffix(null).Should().BeEmpty();
    }

    [Test]
    public void Event_TagsRepositoryIssueAndPr_AndMarksFailures()
    {
        var evt = EmitDependencyUpdateEventActivity.Build(DependencyUpdateEvents.Failed, "o/r",
            "00000000-0000-0000-0000-000000000001", 12, 34, """{"detail":"scan failed","groups":2}""");

        evt.Status.Should().Be("error");
        evt.Tags["repository"].Should().Be("o/r");
        evt.Tags["issueNumber"].Should().Be("12");
        evt.Tags["prId"].Should().Be("34");
        evt.Tags["tenantId"].Should().Be("00000000-0000-0000-0000-000000000001");
        evt.Data["detail"].Should().Be("scan failed");
        evt.Data["groups"].Should().Be(2L);

        EmitDependencyUpdateEventActivity.Build(DependencyUpdateEvents.PrOpened, null, null, 0, 0, "not json")
            .Status.Should().Be("success");
    }

    [Test]
    public void IssueTriage_RoutesDependabotAlertsToDependencyUpdates()
    {
        var triage = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new IssueTriageWorkflow()));
        triage.Activities.OfType<DispatchWorkflow>()
            .Should().Contain(d => d.WorkflowDefinitionId.Expression!.Value!.ToString() == DependencyUpdatesWorkflow.DefinitionId);

        IssueTriageWorkflow.ReadRun("""["[1]","[2]"]""", 1).Should().Be("[2]");
        IssueTriageWorkflow.ReadRun("""["[1]"]""", 5).Should().Be("[]");
        IssueTriageWorkflow.ReadRun("bad", 0).Should().Be("[]");
    }

    [Test]
    public void ResultParser_PassesTheReportObjectThrough_AndDropsAnythingElse()
    {
        AgentResultArtifactParser.ParseResultJson("""{"success":true,"task":"deps-scan","report":{"candidates":[]}}""")!
            .Report.Should().Be("""{"candidates":[]}""");
        AgentResultArtifactParser.ParseResultJson("""{"success":true,"report":"text"}""")!.Report.Should().BeNull();
        AgentResultArtifactParser.ParseResultJson("""{"success":true,"report":null}""")!.Report.Should().BeNull();
        var huge = new string('x', AgentResultArtifactParser.MaxReportChars);
        var tooBig = "{\"success\":true,\"report\":{\"a\":\"" + huge + "\"}}";
        AgentResultArtifactParser.ParseResultJson(tooBig)!.Report.Should().BeNull();
    }
}
