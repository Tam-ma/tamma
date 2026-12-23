using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.CiHealth;
using Tamma.Activities.Tests.Workflows;
using Tamma.Core.CiHealth;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.CiHealth;

[TestFixture]
public sealed class CiHealthWorkflowTests
{
    [Test]
    public void Builds_both_paths_and_never_merges()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new CiHealthWorkflow());
        builder.Object.DefinitionId.Should().Be("ci-health");
        var flowchart = WorkflowTestHelper.GetFlowchart(builder);
        var ids = WorkflowTestHelper.GetAllActivities(flowchart).Select(a => a.Id).ToList();

        ids.Should().Contain(["DiagnoseIncident", "FileCiBrokenIssue", "RevertRun", "OpenRevertPr", "MakeCiBrokenIssueReady",
            "FileFlakyIssue", "QuarantineRun", "OpenQuarantinePr"]);
        WorkflowTestHelper.GetAllActivities(flowchart).Should().NotContain(a => a.GetType().Name.Contains("Merge"),
            "ci-health only opens pull requests; a person merges them");
        WorkflowTestHelper.GetAllActivities(flowchart).OfType<WaitForAgentRunActivity>().Should().HaveCount(2);
    }

    [Test]
    public void Every_agent_run_outcome_is_routed()
    {
        var flowchart = WorkflowTestHelper.GetFlowchart(WorkflowTestHelper.BuildWorkflow(new CiHealthWorkflow()));
        foreach (var run in flowchart.Activities.OfType<WaitForAgentRunActivity>())
        {
            var outcomes = flowchart.Connections.Where(c => c.Source.Activity == run).Select(c => c.Source.Port).ToList();
            outcomes.Should().BeEquivalentTo([
                WaitForAgentRunActivity.OutcomeReceived, WaitForAgentRunActivity.OutcomeTimeout, WaitForAgentRunActivity.OutcomeFailed]);
        }
    }

    [Test]
    public void Diagnosis_from_a_failed_llm_call_is_unknown()
    {
        CiHealthWorkflow.ReadDiagnosis(null).Should().Be(CiDiagnosis.NotDiagnosed);
        CiHealthWorkflow.ReadDiagnosis(new Dictionary<string, object> { ["success"] = false, ["llmResponse"] = """{"status":"succeeded","summary":"x","data":{"class":"code"}}""" })
            .Should().Be(CiDiagnosis.NotDiagnosed);
        CiHealthWorkflow.ReadDiagnosis(new Dictionary<string, object>
        {
            ["success"] = true,
            ["llmResponse"] = """{"status":"succeeded","summary":"runner disk full","data":{"class":"environment"}}""",
        }).Cause.Should().Be("infra");
    }

    private const string Before = "aaaaaaa1";
    private const string Pushed = "bbbbbbb2";
    private const string Culprit = "abcdef1234567";

    private static Task<ScriptedRun> Run(string mode, Func<string, Answer?> script) => ScriptedWorkflowRunner.RunAsync(new CiHealthWorkflow(),
        new Dictionary<string, object>
        {
            ["mode"] = mode, ["repository"] = "acme/shop", ["headSha"] = "fffffff9", ["job"] = "unit", ["runId"] = "100",
            ["tammaMergesJson"] = CiHealthPlan.SerializeTammaMerges([new TammaMerge(Culprit, 12)]),
        },
        (id, _) => script(id) ?? id switch
        {
            "DiagnoseIncident" => Diagnosis("succeeded"),
            "FileCiBrokenIssue" or "FileFlakyIssue" => new("Success", ("IssueNumbersJson", "[41]")),
            "CreateRevertBranch" or "CreateQuarantineBranch" => new("Created", ("BranchName", "tamma/41-fix")),
            "ReadRevertHeadBefore" or "ReadQuarantineHeadBefore" => new(null, ("Sha", Before)),
            "ReadRevertHeadAfter" or "ReadQuarantineHeadAfter" => new(null, ("Sha", Pushed)),
            "RevertRun" or "QuarantineRun" => Ran(Pushed, true),
            "OpenRevertPr" or "OpenQuarantinePr" => new("Created", ("PrNumber", 42)),
            "MakeCiBrokenIssueReady" => new("Updated"),
            _ => null,
        });

    private static Answer Diagnosis(string status) => Answer.Child(("success", true),
        ("llmResponse", """{"status":"STATUS","summary":"x","data":{"class":"code","suspect_change":{"ref":"CULPRIT"}}}"""
            .Replace("STATUS", status).Replace("CULPRIT", Culprit)));

    private static Answer Ran(string commit, bool own) => new(WaitForAgentRunActivity.OutcomeReceived,
        ("Success", true), ("CommitSha", commit), ("CommitShaFromResult", own));

    [TestCase("succeeded", 1)]
    [TestCase("failed", 0)]
    [TestCase("blocked", 0)]
    public async Task Only_a_finished_diagnosis_leads_to_a_revert(string status, int reverts)
    {
        var run = await Run(CiHealthPlan.ModeBroken, id => id == "DiagnoseIncident" ? Diagnosis(status) : null);

        run.Incidents.Should().BeEmpty(run.ToString());
        run.Count("RevertRun").Should().Be(reverts, run.ToString());
        run.Count("OpenRevertPr").Should().Be(reverts);
        run.Count("EmitCiBrokenIssueFiled").Should().Be(1);
    }

    [TestCase(Pushed, true, Pushed, 1, TestName = "The run's own new commit opens the pull request")]
    [TestCase(Before, false, Before, 0, TestName = "No result: the live head stood in for a commit")]
    [TestCase(Pushed, false, Pushed, 0, TestName = "No result, and someone else moved the branch")]
    [TestCase(Before, true, Before, 0, TestName = "The run reports the commit the branch already had")]
    [TestCase("ccccccc3", true, Pushed, 0, TestName = "The run reports a commit that is not the head")]
    [TestCase(Pushed, true, "", 0, TestName = "The head cannot be read after the run")]
    public async Task Only_a_commit_this_run_made_opens_a_pull_request(string commit, bool own, string headAfter, int opened)
    {
        foreach (var (mode, agentRun, after, pr, failed) in new[]
                 {
                     (CiHealthPlan.ModeBroken, "RevertRun", "ReadRevertHeadAfter", "OpenRevertPr", "EmitRevertFailed"),
                     (CiHealthPlan.ModeQuarantine, "QuarantineRun", "ReadQuarantineHeadAfter", "OpenQuarantinePr", "EmitQuarantineFailed"),
                 })
        {
            var run = await Run(mode, id => id == agentRun ? Ran(commit, own) : id == after ? new(null, ("Sha", headAfter)) : null);

            run.Incidents.Should().BeEmpty(run.ToString());
            run.Count(pr).Should().Be(opened, run.ToString());
            run.Count(failed).Should().Be(1 - opened);
        }
    }

    [Test]
    public async Task Without_a_starting_commit_no_agent_run_is_spent()
    {
        (await Run(CiHealthPlan.ModeBroken, id => id == "ReadRevertHeadBefore" ? new(null, ("Sha", "")) : null)).Count("RevertRun").Should().Be(0);
        (await Run(CiHealthPlan.ModeQuarantine, id => id == "ReadQuarantineHeadBefore" ? new(null, ("Sha", "")) : null)).Count("QuarantineRun").Should().Be(0);
    }

    [Test]
    public void Emitted_event_carries_the_repo_and_the_ledger_fields()
    {
        var evt = EmitCiHealthEventActivity.Build(CiHealthEvents.IssueFiled, "o/r", "11111111-1111-1111-1111-111111111111",
            "100", "abc", null, 42, CiHealthEvents.KindCiBroken, 0, null);

        evt.EventType.Should().Be(CiHealthEvents.IssueFiled);
        evt.Tags!["repository"].Should().Be("o/r");
        evt.Tags["correlationId"].Should().Be(CiHealthEvents.LedgerKey("O/R"), "the API reads one repo's ledger by this key");
        evt.Data["issueNumber"].Should().Be(42);
        evt.Data["kind"].Should().Be(CiHealthEvents.KindCiBroken);
        evt.Data["runId"].Should().Be("100");
        EmitCiHealthEventActivity.Build(CiHealthEvents.Failed, "o/r", null, null, null, null, 0, null, 0, "x").Status.Should().Be("error");
    }
}
