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

/// <summary>
/// The general pin: every dispatch that turns tools on for a code-reading model passes the
/// repository at the top level, so a new dispatcher can't repeat the gap.
/// </summary>
[TestFixture]
public sealed class ToolDispatchRepositoryPinTests
{
    [Test]
    public void Every_tool_enabled_llm_call_dispatch_passes_a_top_level_repository()
    {
        var dispatches = TaxonomyDriftBuildTests.EnumerateDispatches("llm-call");
        dispatches.Should().NotBeEmpty();

        dispatches
            .Where(d => d.Input is not null
                && d.Input.TryGetValue("enableTools", out var v) && v is true
                && !d.Input.ContainsKey("repository"))
            .Select(d => $"{d.Workflow}.{d.DispatchId}")
            .Should().BeEmpty("llm-call offers its read tool only for a top-level repository");
    }

    [Test]
    public void Every_lifecycle_binding_that_opts_into_producer_tools_passes_a_repository()
    {
        var dispatches = TaxonomyDriftBuildTests.EnumerateLifecycleDispatches();
        dispatches.Should().NotBeEmpty();

        dispatches
            .Where(d => d.Input is not null
                && d.Input.TryGetValue("producerEnableTools", out var v) && v is true
                && !d.Input.ContainsKey("repository"))
            .Select(d => $"{d.Workflow}.{d.DispatchId}")
            .Should().BeEmpty("the lifecycle forwards repository to its producer's llm-call, which reads code only with it");
    }

    [Test]
    public void Every_lifecycle_dispatch_says_which_repository_the_document_is_about()
        => TaxonomyDriftBuildTests.EnumerateLifecycleDispatches()
            .Where(d => d.Input is not null && !d.Input.ContainsKey("documentRepository") && !d.Input.ContainsKey("repository"))
            .Select(d => $"{d.Workflow}.{d.DispatchId}")
            .Should().BeEmpty("without the key nobody can tell whose document it is, and only admins and owners read it; "
                + "a document with no repository passes an empty one");

    // The pins above can only check a dispatch whose input they can evaluate. A dispatch whose
    // input can't be evaluated would pass them unseen, so there must be none (or it is named here,
    // with why it is safe).
    private static readonly string[] InputNotEvaluable = Array.Empty<string>();

    [Test]
    public void Every_llm_call_dispatch_has_an_input_the_pin_can_check()
        => TaxonomyDriftBuildTests.EnumerateDispatches("llm-call")
            .Where(d => d.Input is null)
            .Select(d => $"{d.Workflow}.{d.DispatchId}")
            .Should().BeEquivalentTo(InputNotEvaluable, "a dispatch whose input can't be read is not checked for its repository");

    [Test]
    public void Every_lifecycle_dispatch_has_an_input_the_pin_can_check()
        => TaxonomyDriftBuildTests.EnumerateLifecycleDispatches()
            .Where(d => d.Input is null)
            .Select(d => $"{d.Workflow}.{d.DispatchId}")
            .Should().BeEquivalentTo(InputNotEvaluable, "a dispatch whose input can't be read is not checked for its repository");

    [Test]
    public void Every_workflow_that_starts_a_diagnosis_passes_the_repository_and_the_tenant()
    {
        var dispatches = TaxonomyDriftBuildTests.EnumerateDispatches("debug-diagnosis");
        dispatches.Select(d => d.DispatchId).Should().Contain("DispatchTddDiagnosis").And.HaveCountGreaterThanOrEqualTo(2);
        foreach (var dispatch in dispatches)
            dispatch.Input.Should().NotBeNull($"{dispatch.Workflow}.{dispatch.DispatchId} must be checkable")
                .And.ContainKeys("repository", "tenantId");
    }
}
