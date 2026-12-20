using System.Text.Json;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>
/// Every definition in the folders <see cref="BrainFlowFiles"/> lists passes the validator the cell
/// runs, is versioned with the bump each change needs, and pins sub-flows that exist. The shipped
/// flows are also embedded in the cell and immutable once published.
/// </summary>
[TestFixture]
public class BrainFlowDefinitionFileTests
{
    private static IReadOnlyList<BrainFlowFile> Shipped => BrainFlowFiles.Shipped;

    private static IEnumerable<string> Folders => BrainFlowFiles.Folders;

    private static IEnumerable<TestCaseData> EachFile()
        => BrainFlowFiles.Folders.SelectMany(folder => BrainFlowFiles.In(folder)
            .Select(f => new TestCaseData(folder, f.Path).SetName($"{{m}}({folder} {f.Key})")));

    [Test]
    public void Every_flow_the_bridge_starts_has_a_definition_file()
    {
        BrainFlowFiles.RequireShipped();
        var ids = Shipped.Select(f => f.FlowId).ToHashSet();
        ids.Should().BeEquivalentTo(BrainFlowWorkflow.Handles.Keys);
        ElsaBrainCellBridgeService.RootWorkflows.Values.Should().OnlyContain(id => ids.Contains(id));
    }

    [Test]
    public void The_cell_embeds_exactly_the_files_in_the_source_tree()
        => BrainFlowCatalog.Embedded.Select(f => (f.Key, f.Sha256))
            .Should().BeEquivalentTo(Shipped.Select(f => (f.Key, f.Sha256)));

    [TestCaseSource(nameof(EachFile))]
    public void Passes_the_validator(string folder, string path)
    {
        var file = BrainFlowFiles.In(folder).Single(f => f.Path == path);
        BrainFlowValidator.Validate(file, BrainFlowLoader.PrivateServices())
            .Select(p => $"{p.Rule}: {p.Detail}").Should().BeEmpty();
    }

    [TestCaseSource(nameof(EachFile))]
    public void Every_sub_flow_range_resolves_to_a_version(string folder, string path)
    {
        var files = BrainFlowFiles.In(folder);
        var file = files.Single(f => f.Path == path);
        foreach (var (id, range) in file.Subflows)
            files.Where(f => f.FlowId == id).Should().Contain(f => range.Matches(f.Version), $"{file.Key} pins {id} {range}");
    }

    [TestCaseSource(nameof(Folders))]
    public void Each_flow_history_is_linear_and_every_change_has_the_bump_it_needs(string folder)
    {
        foreach (var group in BrainFlowFiles.In(folder).GroupBy(f => f.FlowId))
        {
            var versions = group.OrderBy(f => f.Version).ToList();
            for (var i = 0; i < versions.Count; i++)
            {
                versions[i].ElsaVersion.Should().Be(i + 1, $"{versions[i].Key} is version {i + 1} in the history of {group.Key}");
                if (i == 0) continue;
                var verdict = FlowBumpRules.Required(versions[i - 1], versions[i], versions.Take(i - 1));
                var actual = versions[i - 1].Version.BumpTo(versions[i].Version);
                ((int)actual).Should().BeGreaterThanOrEqualTo((int)verdict.Required,
                    $"{versions[i - 1].Key} → {versions[i].Key} needs a {verdict.Required} bump: {string.Join("; ", verdict.Reasons)}");
                verdict.Required.Should().NotBe(FlowBump.None, $"{versions[i].Key} changes nothing over {versions[i - 1].Key}");
            }
        }
    }

    [Test]
    public void Published_versions_are_immutable()
    {
        BrainFlowFiles.RequireShipped();
        var locked = File.Exists(BrainFlowFiles.Lock)
            ? JsonSerializer.Deserialize<SortedDictionary<string, string>>(File.ReadAllText(BrainFlowFiles.Lock))!
            : new SortedDictionary<string, string>(StringComparer.Ordinal);
        var current = Shipped.ToDictionary(f => f.Key, f => f.Sha256);

        foreach (var (key, sha) in locked)
        {
            current.Should().ContainKey(key, $"{key} was published; publish a new version instead of deleting it");
            current[key].Should().Be(sha, $"{key} was published and must not change; publish a new version (a fix is a patch, a rollback names tamma:rollbackOf)");
        }

        var unlocked = current.Keys.Where(k => !locked.ContainsKey(k)).ToList();
        if (unlocked.Count == 0) return;
        if (!BrainFlowFiles.Updating)
            Assert.Fail($"New versions are not in published.lock.json: {string.Join(", ", unlocked)}. Run with {BrainFlowFiles.UpdateVariable}=1 to add them.");
        foreach (var key in unlocked) locked[key] = current[key];
        File.WriteAllText(BrainFlowFiles.Lock, JsonSerializer.Serialize(locked, new JsonSerializerOptions { WriteIndented = true }).Replace("\r\n", "\n") + "\n");
    }

    [Test]
    public void The_activity_catalog_is_current()
        => BrainFlowFiles.CheckGenerated(BrainFlowFiles.Catalog,
            BrainActivityCatalog.ToFileText(BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices())));

    [Test]
    public void The_catalog_lists_the_activities_with_typed_inputs_and_outcomes_and_no_flows()
    {
        var catalog = BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices());
        catalog["engine_version"]!.GetValue<int>().Should().Be(BrainEngine.ApiVersion, "the flows repo's CI reads it");
        catalog.ContainsKey("flows").Should().BeFalse();
        var types = catalog["activities"]!.AsArray().Select(a => a!["type"]!.GetValue<string>()).ToHashSet();
        foreach (var file in BrainFlowFiles.In("samples"))
            types.Should().Contain(BrainActivityCatalog.ActivityTypesIn(file.Json));

        var prepare = catalog["activities"]!.AsArray().Single(a => a!["type"]!.GetValue<string>() == "Tamma.BrainCell.RepoGitPrepareStepActivity")!;
        prepare["outcomes"]!.AsArray().Select(o => o!.GetValue<string>()).Should().Equal("ExecuteStep", "Approve", "Terminal");
        var init = catalog["activities"]!.AsArray().Single(a => a!["type"]!.GetValue<string>() == "Tamma.BrainCell.DesktopCycleInitActivity")!;
        var maxSteps = init["inputs"]!.AsArray().Single(i => i!["name"]!.GetValue<string>() == "maxSteps")!;
        maxSteps["type"]!.GetValue<string>().Should().Be("Int32");
        maxSteps["safety_bounds"]!["max"]!.GetValue<int>().Should().Be(DesktopCyclePolicy.MaxStepBudget);

        catalog["engines"]!.AsArray().Should().HaveCount(BrainEngine.ApiVersion);
    }

    [Test]
    public void Every_safety_bound_names_a_real_input()
    {
        var catalog = BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices());
        foreach (var (type, inputs) in BrainSafetyBounds.ByActivity)
        {
            var activity = catalog["activities"]!.AsArray().SingleOrDefault(a => a!["type"]!.GetValue<string>() == type);
            activity.Should().NotBeNull(type);
            var names = activity!["inputs"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).ToHashSet();
            names.Should().Contain(inputs.Keys, $"{type} bounds name its inputs");
        }
    }

    [Test]
    public void The_manifest_lists_where_each_flow_is_used()
    {
        var manifest = BrainReleaseManifest.For("cell@1", BrainFlowFiles.In("samples"));
        var loop = manifest.Flows.Single(f => f.FlowId == "sample-loop");
        loop.Calls.Should().ContainKey("sample-limits").WhoseValue.Should().Be("^1.0.0");
        manifest.Flows.Where(f => f.FlowId == "sample-limits").Should().HaveCount(3)
            .And.OnlyContain(f => f.CalledBy.SequenceEqual(new[] { "sample-loop@1.0.0" }));
        manifest.FlowStore.Should().BeNull();
    }
}
