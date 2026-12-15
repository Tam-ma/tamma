using FluentAssertions;
using NUnit.Framework;
using Tamma.Api.Services.Agents;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// llm-call offers the read-only repository tool (<c>Read</c>, run as <c>git_read</c>) only when its
/// top-level <c>repository</c> input names the repository. A copy inside <c>variables</c> is prompt
/// text and pins nothing. These dispatchers turn tools on for prompts that read the code, so each
/// must pass the repository at the top level.
/// </summary>
[TestFixture]
public sealed class LlmCallRepositoryInputTests
{
    [Test]
    public void A_context_scan_pins_the_repository_for_its_read_tool()
    {
        var input = ContextGatheringWorkflow.BuildRoleScanInput(
            AgentRole.Security, repository: "acme/shop", workItemJson: "{}", workItemType: "issue",
            previousFindings: "{}", tenantId: "t-1");

        input["repository"].Should().Be("acme/shop");
        input["enableTools"].Should().Be(true);
        input["role"].Should().Be(AgentRole.Security.ToWire());
        input["action"].Should().Be(AgentAction.ContextScan.ToWire());
        input["tenantId"].Should().Be("t-1");
        var vars = (IDictionary<string, object>)input["variables"];
        vars["repository"].Should().Be("acme/shop", "the prompt still names it");
        vars["previousFindings"].Should().Be("{}");
    }

    [TestCase(true)]
    [TestCase(false)]
    public void A_deploy_or_rollback_stage_pins_the_repository_for_its_read_tool(bool deploy)
    {
        var input = DeploymentPipelineWorkflow.BuildStageDeployInput(
            "production", deploy, repository: "acme/shop", mergeSha: "sha", issueNumber: 7,
            branchName: "main", tenantId: "t-1", completedStages: "[]", rollbackTargetRef: "good-sha");

        input["repository"].Should().Be("acme/shop");
        input["enableTools"].Should().Be(true);
        input["role"].Should().Be(AgentRole.Devops.ToWire());
        input["action"].Should().Be((deploy ? AgentAction.Deploy : AgentAction.Rollback).ToWire());
        input["tenantId"].Should().Be("t-1");
        ((IDictionary<string, object>)input["variables"])["repository"].Should().Be("acme/shop");
    }

    [Test]
    public void An_emergency_rollback_pins_the_repository_for_its_read_tool()
    {
        var input = EmergencyRollbackWorkflow.BuildRollbackDispatchInput(
            tenantId: "t-1", repository: "acme/shop", fromRef: "ccc", targetRef: "bbb", targetTag: "v1", reason: "r");

        input["repository"].Should().Be("acme/shop");
        input["enableTools"].Should().Be(true);
    }
}
