using FluentAssertions;
using Microsoft.Extensions.Configuration;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// The tenant cleanup and delete pollers read the control plane. On a SaaS cell they used to poll the
/// cell's own database, which has no <c>platform_events</c>, and failed every two seconds.
/// </summary>
[TestFixture]
public class BrainCellControlPlaneTests
{
    private const string Own = "Host=own;Database=elsa";
    private const string Named = "Host=control;Database=tamma";

    [TestCase(false, CellPool.Saas, null, Own, TestName = "Any other host falls back to its own database")]
    [TestCase(false, CellPool.Saas, Named, Named, TestName = "Any other host uses the named control plane")]
    [TestCase(false, CellPool.Saas, "", null, TestName = "An empty name on any other host is no control plane")]
    [TestCase(false, CellPool.Saas, " ", null, TestName = "A blank name on any other host is no control plane")]
    [TestCase(true, CellPool.Saas, null, null, TestName = "A SaaS cell without a named control plane has none")]
    [TestCase(true, CellPool.Saas, " ", null, TestName = "A blank name on a SaaS cell is no control plane")]
    [TestCase(true, CellPool.Saas, Named, Named, TestName = "A SaaS cell uses the named control plane")]
    [TestCase(true, CellPool.Desktop, Named, null, TestName = "A Desktop cell never has one")]
    public void Control_plane_connection(bool cell, CellPool pool, string? named, string? expected)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["ConnectionStrings:ControlPlane"] = named }).Build();

        new BrainCellOptions { Enabled = cell, Pool = pool }.ControlPlaneConnection(configuration, Own).Should().Be(expected);
    }

    [Test]
    public void Startup_takes_the_control_plane_from_that_rule_only()
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !File.Exists(Path.Combine(dir.FullName, "src", "Tamma.ElsaServer", "Program.cs"))) dir = dir.Parent;
        var program = File.ReadAllText(Path.Combine(dir!.FullName, "src", "Tamma.ElsaServer", "Program.cs"));

        program.Should().Contain("brainCell.ControlPlaneConnection(").And.NotContain("GetConnectionString(\"ControlPlane\")");
    }
}
