using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Fast, database-free validation that every flow in <see cref="PostgresKillHarness.BuildAllTestFlows"/>
/// passes the exact <see cref="BrainFlowValidator"/> and <see cref="BrainFlowSubflows.Check"/> checks
/// run by a real <c>Tamma.ElsaServer</c> process when loading its kept flow set.
/// </summary>
[TestFixture]
public class RealKillFlowValidationTests
{
    [Test]
    public void Every_real_kill_flow_passes_BrainFlowValidator_and_BrainFlowSubflows_Check()
    {
        var files = PostgresKillHarness.BuildAllTestFlows();
        var services = BrainFlowLoader.PrivateServices();
        var failures = new List<string>();

        foreach (var file in files)
        {
            var (parsed, problems) = BrainFlowValidator.Read(file.Json, $"{file.FlowId}/{file.Version}.json", services);
            if (parsed is null || problems.Count > 0)
                failures.Add($"{file.Key}: {string.Join("; ", problems.Select(p => $"{p.Rule}: {p.Detail}"))}");
        }

        failures.Should().BeEmpty("every kept test flow must pass the real server's BrainFlowValidator");

        var (usable, refused) = BrainFlowSubflows.Check(files, CellPool.Desktop);
        refused.SelectMany(r => r.Problems.Select(p => $"{r.File.Key}: {p.Rule}: {p.Detail}"))
            .Should().BeEmpty("no kept test flow may be refused by BrainFlowSubflows.Check");
        usable.Select(f => f.FlowId).Should().Contain(new[]
        {
            DesktopCyclePolicy.RootWorkflowId,
            DesktopCyclePolicy.ChildWorkflowId,
            DesktopCodingPolicy.WorkflowId,
            DesktopDebugPolicy.WorkflowId,
            DesktopRequirementsPolicy.WorkflowId,
            DesktopTriagePolicy.WorkflowId,
            PostgresKillHarness.CatalogBasicFlowId,
            PostgresKillHarness.CatalogFanOutFlowId,
            PostgresKillHarness.CatalogChildFlowId,
            PostgresKillHarness.CatalogNestedRootFlowId,
            PostgresKillHarness.CatalogNestedMidFlowId,
            PostgresKillHarness.CatalogNestedLeafFlowId,
        });
    }
}
