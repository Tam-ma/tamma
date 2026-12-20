using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NJsonSchema;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>
/// The Brain flow definition files under <c>flows/brain</c>: schema-valid, loadable by Elsa,
/// embedded in the cell, versioned with the bump each change needs, immutable once published,
/// honest about the engine they need — and the generated catalog and release manifest current.
/// </summary>
[TestFixture]
public class BrainFlowDefinitionFileTests
{
    private static IReadOnlyList<BrainFlowFile> Files => BrainFlowFiles.All;

    private static IEnumerable<TestCaseData> EachFile()
        => BrainFlowFiles.All.Select(f => new TestCaseData(f.Path).SetName($"{{m}}({f.Key})"));

    private static BrainFlowFile FileAt(string path) => Files.Single(f => f.Path == path);

    [Test]
    public void Every_flow_the_bridge_starts_has_a_definition_file()
    {
        var ids = Files.Select(f => f.FlowId).ToHashSet();
        ids.Should().BeEquivalentTo(BrainFlowWorkflow.Handles.Keys);
        ElsaBrainCellBridgeService.RootWorkflows.Values.Should().OnlyContain(id => ids.Contains(id));
    }

    [Test]
    public void The_cell_embeds_exactly_the_files_in_the_source_tree()
        => BrainFlowCatalog.Embedded.Select(f => (f.Key, f.Sha256))
            .Should().BeEquivalentTo(Files.Select(f => (f.Key, f.Sha256)));

    [TestCaseSource(nameof(EachFile))]
    public async Task Matches_the_published_schema(string path)
    {
        var schema = await JsonSchema.FromFileAsync(BrainFlowFiles.Schema);
        var errors = schema.Validate(FileAt(path).Json);
        errors.Select(e => $"{e.Path}: {e.Kind}").Should().BeEmpty();
    }

    [TestCaseSource(nameof(EachFile))]
    public void Loads_in_Elsa_and_names_only_registered_activities(string path)
    {
        var file = FileAt(path);
        var services = BrainFlowLoader.PrivateServices();
        var workflow = BrainFlowLoader.Load(file, services);
        workflow.Identity.DefinitionId.Should().Be(file.FlowId);

        var registry = services.GetRequiredService<IActivityRegistry>();
        foreach (var type in BrainActivityCatalog.ActivityTypesIn(file.Json).Distinct())
            registry.Find(type).Should().NotBeNull($"{file.Key} names activity type {type}");
    }

    [TestCaseSource(nameof(EachFile))]
    public void Declares_at_least_the_engine_its_activities_and_inputs_need(string path)
    {
        var file = FileAt(path);
        var needed = 1;
        foreach (var (type, inputs) in ActivitiesWithInputs(file.Json))
        {
            needed = Math.Max(needed, BrainEngine.Since(type));
            foreach (var input in inputs) needed = Math.Max(needed, BrainEngine.Since(type, input));
        }
        file.RequiresEngine.Should().BeGreaterThanOrEqualTo(needed, $"{file.Key} uses activities or inputs from engine {needed}");
        file.RequiresEngine.Should().BeLessThanOrEqualTo(BrainEngine.ApiVersion, "a checked-in version must run on the cell it ships in");
    }

    [TestCaseSource(nameof(EachFile))]
    public void Every_sub_flow_range_resolves_to_a_shipped_version(string path)
    {
        var file = FileAt(path);
        foreach (var (id, range) in file.Subflows)
            Files.Where(f => f.FlowId == id).Should().Contain(f => range.Matches(f.Version), $"{file.Key} pins {id} {range}");
    }

    [Test]
    public void Each_flow_history_is_linear_and_every_change_has_the_bump_it_needs()
    {
        foreach (var group in Files.GroupBy(f => f.FlowId))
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
        var locked = File.Exists(BrainFlowFiles.Lock)
            ? JsonSerializer.Deserialize<SortedDictionary<string, string>>(File.ReadAllText(BrainFlowFiles.Lock))!
            : new SortedDictionary<string, string>(StringComparer.Ordinal);
        var current = Files.ToDictionary(f => f.Key, f => f.Sha256);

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
            BrainActivityCatalog.ToFileText(BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices(), Files)));

    [Test]
    public void The_release_manifest_is_current()
        => BrainFlowFiles.CheckGenerated(BrainFlowFiles.Manifest,
            BrainReleaseManifest.For(BrainCellOptions.DefaultPackVersion, Files).ToFileText());

    [Test]
    public void The_catalog_lists_every_activity_the_files_use_with_typed_inputs_and_outcomes()
    {
        var catalog = BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices(), Files);
        var types = catalog["activities"]!.AsArray().Select(a => a!["type"]!.GetValue<string>()).ToHashSet();
        foreach (var file in Files)
            types.Should().Contain(BrainActivityCatalog.ActivityTypesIn(file.Json));

        var prepare = catalog["activities"]!.AsArray().Single(a => a!["type"]!.GetValue<string>() == "Tamma.BrainCell.RepoGitPrepareStepActivity")!;
        prepare["outcomes"]!.AsArray().Select(o => o!.GetValue<string>()).Should().Equal("ExecuteStep", "Approve", "Terminal");
        var init = catalog["activities"]!.AsArray().Single(a => a!["type"]!.GetValue<string>() == "Tamma.BrainCell.DesktopCycleInitActivity")!;
        var maxSteps = init["inputs"]!.AsArray().Single(i => i!["name"]!.GetValue<string>() == "maxSteps")!;
        maxSteps["type"]!.GetValue<string>().Should().Be("Int32");
        maxSteps["safety_bounds"]!["max"]!.GetValue<int>().Should().Be(DesktopCyclePolicy.MaxStepBudget);

        catalog["engines"]!.AsArray().Should().HaveCount(BrainEngine.ApiVersion);
        var cycle = catalog["flows"]!.AsArray().Single(f => f!["flow_id"]!.GetValue<string>() == "desktop-subtask")!;
        cycle["called_by"]!.AsArray().Select(c => c!.GetValue<string>()).Should().Contain(k => k.StartsWith("desktop-issue-cycle@"));
    }

    [Test]
    public void Every_safety_bound_names_a_real_input()
    {
        var catalog = BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices(), Files);
        foreach (var (type, inputs) in BrainSafetyBounds.ByActivity)
        {
            var activity = catalog["activities"]!.AsArray().SingleOrDefault(a => a!["type"]!.GetValue<string>() == type);
            activity.Should().NotBeNull(type);
            var names = activity!["inputs"]!.AsArray().Select(i => i!["name"]!.GetValue<string>()).ToHashSet();
            names.Should().Contain(inputs.Keys, $"{type} bounds name its inputs");
        }
    }

    /// <summary>Every activity in a definition with the names of the inputs it sets.</summary>
    private static IEnumerable<(string Type, IReadOnlyList<string> Inputs)> ActivitiesWithInputs(string json)
    {
        var found = new List<(string, IReadOnlyList<string>)>();
        Walk(JsonNode.Parse(json)?["root"], found);
        return found;

        static void Walk(JsonNode? node, List<(string, IReadOnlyList<string>)> found)
        {
            switch (node)
            {
                case JsonObject o:
                    if (o["type"] is JsonValue t && t.TryGetValue<string>(out var type) && o.ContainsKey("id"))
                        found.Add((type, o.Where(kv => kv.Value is JsonObject v && v.ContainsKey("expression")).Select(kv => kv.Key).ToList()));
                    foreach (var (_, child) in o) Walk(child, found);
                    break;
                case JsonArray a:
                    foreach (var child in a) Walk(child, found);
                    break;
            }
        }
    }
}
