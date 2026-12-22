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
        CiHealthWorkflow.ReadDiagnosis(null).Should().Be(CiDiagnosis.Unknown);
        CiHealthWorkflow.ReadDiagnosis(new Dictionary<string, object> { ["success"] = false, ["llmResponse"] = """{"summary":"x","data":{"class":"code"}}""" })
            .Should().Be(CiDiagnosis.Unknown);
        CiHealthWorkflow.ReadDiagnosis(new Dictionary<string, object>
        {
            ["success"] = true,
            ["llmResponse"] = """{"summary":"runner disk full","data":{"class":"environment"}}""",
        }).Cause.Should().Be("infra");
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
