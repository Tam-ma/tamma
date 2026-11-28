using Elsa.Workflows;
using Elsa.Workflows.Activities.Flowchart.Activities;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.Core;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

[TestFixture]
public class AdlTenantScopeTests
{
    [Test]
    public void Orchestrator_dispatch_threads_tenant_and_has_no_legacy_mode_input()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new AdlOrchestratorWorkflow());
        var flowchart = WorkflowTestHelper.GetFlowchart(builder);
        var dispatch = flowchart.Activities.OfType<DispatchCycleActivity>()
            .Single(a => a.Id == "DispatchIssueCycle");

        dispatch.TenantId.Expression.Should().NotBeNull();
        typeof(DispatchCycleActivity).GetProperty("Mode").Should().BeNull();
        builder.Object.Variables.Select(v => v.Name).Should().NotContain("Mode");
    }

    [Test]
    public void Orchestrator_restart_and_config_init_carry_verified_tenant()
    {
        var builder = WorkflowTestHelper.BuildWorkflow(new AdlOrchestratorWorkflow());
        var flowchart = WorkflowTestHelper.GetFlowchart(builder);

        flowchart.Activities.OfType<InitAdlConfigActivity>().Single()
            .ResolvedTenantId.Should().NotBeNull();
        flowchart.Activities.OfType<DispatchAdlActivity>().Single()
            .TenantId.Expression.Should().NotBeNull();
    }

    [Test]
    public void Cycle_and_deployment_have_tenant_but_no_legacy_mode_variable()
    {
        var cycle = WorkflowTestHelper.BuildWorkflow(new SingleIssueCycleWorkflow());
        var deployment = WorkflowTestHelper.BuildWorkflow(new DeploymentPipelineWorkflow());

        cycle.Object.Variables.Select(v => v.Name).Should().Contain("TenantId").And.NotContain("Mode");
        deployment.Object.Variables.Select(v => v.Name).Should().Contain("TenantId").And.NotContain("Mode");
        typeof(WaitForAgentRunActivity).GetProperty("ModeOverride").Should().BeNull();
    }

    [Test]
    public void Tenant_scope_canonicalizes_a_valid_id()
    {
        var tenant = Guid.NewGuid();
        TenantRunScope.Require(tenant.ToString("D").ToUpperInvariant()).Should().Be(tenant);
    }

    [TestCase(null)]
    [TestCase("")]
    [TestCase("not-a-guid")]
    [TestCase("00000000-0000-0000-0000-000000000000")]
    public void Tenant_scope_rejects_missing_or_unverified_values(string? value)
    {
        var act = () => TenantRunScope.Require(value);
        act.Should().Throw<InvalidOperationException>().WithMessage("*verified*tenantId*");
    }
}
