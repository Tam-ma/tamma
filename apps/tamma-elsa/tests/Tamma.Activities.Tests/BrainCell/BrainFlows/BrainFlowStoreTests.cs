using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Persistence.EFCore.Extensions;
using Elsa.Persistence.EFCore.Modules.Runtime;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using NUnit.Framework;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;
using Org.BouncyCastle.Security;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.Activities.Tests.BrainCell.BrainFlows;

/// <summary>
/// A cell whose flows come from the store: a fake store, a signing key made here, the sample flows,
/// and the real seeder, bridge and Elsa runtime. Every way the store can be wrong leaves the last
/// good flows in place and is reported by its reason only.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainFlowStoreTests
{
    /// <summary>A flow id the bridge starts; its content here is the made-up <c>sample-loop</c>.</summary>
    private const string Flow = "repo-hygiene";

    private FakeFlowStore _store = null!;
    private Signer _key = null!;
    private Signer _nextKey = null!;
    private ServiceProvider _cell = null!;
    private CapturingLogs _logs = null!;
    /// <summary>Replaces publishing a definition; null, or a null result, publishes it as usual.</summary>
    private Func<Elsa.Workflows.Management.Entities.WorkflowDefinition, Task<Elsa.Workflows.Management.Models.PublishWorkflowDefinitionResult>?>? _onPublish;
    /// <summary>Runs after the definitions of a flow were read.</summary>
    private Func<string?, Task>? _onFind;

    [SetUp]
    public async Task SetUp()
    {
        _store = new FakeFlowStore();
        (_onPublish, _onFind) = (null, null);
        _key = new Signer("test-current");
        _nextKey = new Signer("test-next");
        _cell = await NewCellAsync();
    }

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    // ── the good path ───────────────────────────────────────────────────

    [Test]
    public async Task A_run_starts_on_the_active_version_and_starting_reads_no_network()
    {
        Publish(1, Loop("1.0.0"), Loop("1.1.0", elsaVersion: 2));
        await BootAsync();
        Failure().Should().BeNull();
        var reads = _store.Reads;

        var start = await StartAsync();

        start.Value!.FlowVersion.Should().Be("1.1.0");
        _store.Reads.Should().Be(reads);
        (await RunPropertyAsync(start.Value.ElsaInstanceId, ElsaBrainCellBridgeService.PropFlowSha256)).Should().Be(Loop("1.1.0", elsaVersion: 2).Sha256);
    }

    [Test]
    public async Task The_next_key_is_trusted_too()
    {
        Publish(1, _nextKey, Loop("1.0.0"));
        await BootAsync();
        (await StartAsync()).Ok.Should().BeTrue();
    }

    [Test]
    public async Task What_a_normal_build_kept_is_not_read_by_a_test_build()
    {
        Publish(1, Loop("1.0.0"));
        await BootAsync();
        BrainFlowStoreReader Reader(BrainFlowStoreOptions options) => new(options, new BrainFlowStoreState(options),
            _cell.GetRequiredService<IServiceScopeFactory>(), _cell.GetRequiredService<ILogger<BrainFlowStoreReader>>(), _store);

        (await Reader(StoreOptions()).LoadKeptAsync(default)).Should().NotBeNull();
        (await Reader(new() { PublicKeys = new Dictionary<string, string> { [BrainFlowStoreOptions.TestKeyId] = _key.PublicKey } })
            .LoadKeptAsync(default)).Should().BeNull("each kind of build keeps its own copy, also in one database");
    }

    [Test]
    public async Task A_new_version_is_used_by_new_runs_and_a_run_in_flight_keeps_its_own()
    {
        Publish(1, Loop("1.0.0"));
        await BootAsync();
        var before = (await StartAsync()).Value!;

        Health().Should().Be((200, null, 1L));

        Publish(2, Loop("1.0.0"), Loop("1.1.0", elsaVersion: 2));
        await CheckAsync();

        Health().Seq.Should().Be(2, "a switch to a new set shows in the cell's health");
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.1.0");
        var next = await NextAsync(before);
        next.Ok.Should().BeTrue(next.Error);
        next.Value!.FlowVersion.Should().Be("1.0.0");
    }

    [Test]
    public async Task An_unchanged_index_reads_no_definition_again()
    {
        Publish(1, Loop("1.0.0"));
        await BootAsync();
        var reads = _store.Reads;
        await CheckAsync();
        _store.Reads.Should().Be(reads + 1, "only the index is read");
        (await RowsAsync()).Should().HaveCount(1);
    }

    [Test]
    public async Task The_same_flow_already_seeded_from_the_image_is_the_same_row()
    {
        // Seeded by an older cell from its embedded file: the row has no file hash.
        var file = Loop("1.0.0");
        using (var scope = _cell.CreateScope())
        {
            await SeedLocallyAsync(file);
            var definitions = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var row = (await definitions.FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = Flow })).Single();
            row.CustomProperties.Remove(BrainFlowKeys.FileSha256).Should().BeTrue();
            await definitions.SaveAsync(row);
        }
        var seeded = (await RowsAsync()).Single().Id;

        Publish(1, file);
        await BootAsync();

        (await RowsAsync()).Should().ContainSingle().Which.Id.Should().Be(seeded);
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
    }

    [Test]
    public async Task The_same_version_with_other_content_is_a_new_row_and_new_runs_use_the_stores()
    {
        var old = Loop("1.0.0", name: "Old content");
        await SeedLocallyAsync(old);
        var file = Loop("1.0.0");
        Publish(1, file);
        await BootAsync();

        (await RowsAsync()).Should().HaveCount(2, "a run in flight still needs the old row");
        var start = (await StartAsync()).Value!;
        (await RunPropertyAsync(start.ElsaInstanceId, ElsaBrainCellBridgeService.PropFlowSha256)).Should().Be(file.Sha256);
    }

    // ── refusals: the last good set stays ───────────────────────────────

    public enum Fault { Unreachable, Empty, BadSignature, UnknownKey, NotJson, OtherChannel, OtherTarget, LowerNumber, SameNumberOtherContent, WrongHash, WrongSize, MissingFile }

    private static readonly Dictionary<Fault, string> s_reasons = new()
    {
        [Fault.Unreachable] = BrainFlowReasons.Unreachable,
        [Fault.Empty] = BrainFlowReasons.NoIndex,
        [Fault.BadSignature] = BrainFlowReasons.BadSignature,
        [Fault.UnknownKey] = BrainFlowReasons.BadSignature,
        [Fault.NotJson] = BrainFlowReasons.BadIndex,
        [Fault.OtherChannel] = BrainFlowReasons.WrongStore,
        [Fault.OtherTarget] = BrainFlowReasons.WrongStore,
        [Fault.LowerNumber] = BrainFlowReasons.IndexWentBack,
        [Fault.SameNumberOtherContent] = BrainFlowReasons.IndexChanged,
        [Fault.WrongHash] = BrainFlowReasons.WrongHash,
        [Fault.WrongSize] = BrainFlowReasons.WrongHash,
        [Fault.MissingFile] = BrainFlowReasons.MissingDefinition,
    };

    /// <summary>Puts the store in a state a reader must refuse.</summary>
    private void Break(Fault fault)
    {
        var files = new[] { Loop("1.0.0"), Loop("1.1.0", elsaVersion: 2) };
        const string newest = "production/flows/repo-hygiene/1.1.0.json";
        Publish(6, files);
        switch (fault)
        {
            case Fault.Unreachable: _store.Down = true; break;
            case Fault.Empty: _store.Objects.Clear(); break;
            case Fault.BadSignature:
                var envelope = JsonNode.Parse(_store.Objects["production/index.json"])!;
                var payload = JsonNode.Parse(BrainCellOptions.DecodeBase64Url(envelope["payload"]!.GetValue<string>())!)!;
                payload["seq"] = 7;
                envelope["payload"] = Base64Url(Encoding.UTF8.GetBytes(payload.ToJsonString()));
                _store.Objects["production/index.json"] = Encoding.UTF8.GetBytes(envelope.ToJsonString());
                break;
            case Fault.UnknownKey: Publish(6, new Signer("somebody-else"), files); break;
            case Fault.NotJson: _store.Objects["production/index.json"] = "<html>"u8.ToArray(); break;
            case Fault.OtherChannel: _store.Objects["production/index.json"] = Seal(6, _key, files, channel: "staging"); break;
            case Fault.OtherTarget: _store.Objects["production/index.json"] = Seal(6, _key, files, target: "lite"); break;
            case Fault.LowerNumber: Publish(4, files); break;
            case Fault.SameNumberOtherContent: Publish(5, files); break;
            case Fault.WrongHash: _store.Objects[newest][^2] ^= 1; break;
            case Fault.WrongSize: _store.Objects[newest] = _store.Objects[newest][..^1]; break;
            case Fault.MissingFile: _store.Objects.Remove(newest); break;
        }
    }

    [Test]
    public async Task A_refused_store_keeps_the_last_good_flows([Values] Fault fault)
    {
        Publish(5, Loop("1.0.0"));
        await BootAsync();

        Break(fault);
        await CheckAsync();

        Failure().Should().Be(s_reasons[fault]);
        Manifest().FlowStore!.Seq.Should().Be(5);
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
        _logs.Text.Should().Contain(s_reasons[fault]);
        AssertLogsHoldNoContent();

        // The next good index is taken.
        _store.Down = false;
        Publish(8, Loop("1.0.0"), Loop("1.1.0", elsaVersion: 2));
        await CheckAsync();
        Failure().Should().BeNull();
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.1.0");
    }

    [Test]
    public async Task A_cell_with_no_flows_yet_starts_is_not_ready_and_refuses_a_start_with_the_reason([Values] Fault fault)
    {
        if (fault is Fault.LowerNumber or Fault.SameNumberOtherContent) Assert.Ignore("needs an earlier index");
        Break(fault);
        await BootAsync();

        var start = await StartAsync();
        (start.StatusCode, start.Error, start.Reason).Should().Be((503, "flow_unavailable", s_reasons[fault]));
        var health = Health();
        (health.Status, health.Reason, health.Seq).Should().Be((503, s_reasons[fault], null));
    }

    [Test]
    public async Task Rows_already_in_the_database_do_not_stand_in_for_the_store()
    {
        await SeedLocallyAsync(Loop("1.0.0"));
        _store.Down = true;
        await BootAsync();
        (await StartAsync()).Error.Should().Be("flow_unavailable");
    }

    [Test]
    public async Task A_refused_number_is_remembered_even_when_its_files_were_bad()
    {
        Publish(5, Loop("1.0.0"));
        await BootAsync();
        Break(Fault.WrongHash); // number 6, signed
        await CheckAsync();
        Publish(5, Loop("1.0.0"));
        await CheckAsync();
        Failure().Should().Be(BrainFlowReasons.IndexWentBack);
    }

    [Test]
    public async Task A_restart_without_network_uses_the_kept_copy_and_still_refuses_a_lower_number()
    {
        Publish(5, Loop("1.0.0"));
        await BootAsync();
        var run = (await StartAsync()).Value!;

        // The same database, a new process.
        _store.Down = true;
        using var restarted = new Restarted(this);
        await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
        restarted.State.Active!.Index.Seq.Should().Be(5);
        restarted.State.Active.Complete.Should().BeTrue();
        restarted.State.Last.Should().BeNull("it was ready before it asked the store");
        run.FlowVersion.Should().Be("1.0.0");

        _store.Down = false;
        Publish(4, Loop("1.0.0"));
        await restarted.Seeder.CheckFlowStoreAsync(default);
        restarted.State.Last!.Failure.Should().Be(BrainFlowReasons.IndexWentBack);
    }

    [Test]
    public async Task Without_a_credential_the_cell_runs_on_its_last_good_flows_and_says_so([Values] bool hasKept)
    {
        if (hasKept)
        {
            Publish(5, Loop("1.0.0"));
            await BootAsync();
        }
        var reads = _store.Reads;

        using var restarted = new Restarted(this, missing: "TAMMA_BRAIN_FLOWS_RELAY_KEY");
        await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);

        _cell.GetRequiredService<WorkflowSeedReadiness>().IsReady.Should().BeTrue(_logs.Text);
        _store.Reads.Should().Be(reads);
        restarted.State.Last!.Failure.Should().Be(BrainFlowReasons.NotConfigured);
        restarted.State.Active?.Index.Seq.Should().Be(5);
        _logs.Text.Should().Contain("TAMMA_BRAIN_FLOWS_RELAY_KEY is not set")
            .And.Contain(hasKept ? "its last good flows, index 5" : "refuses every run");
        var health = Health(restarted.State);
        if (hasKept)
        {
            (health.Status, health.Reason, health.Seq).Should().Be((200, null, 5L));
            return;
        }
        (health.Status, health.Reason, health.Seq).Should().Be((503, BrainFlowReasons.NotConfigured, null));
        restarted.State.ReasonFor(Flow).Should().Be(BrainFlowReasons.NotConfigured);
        (await RowsAsync()).Should().BeEmpty();
    }

    [Test]
    public async Task A_damaged_kept_file_is_not_used_and_is_fetched_again()
    {
        var file = Loop("1.0.0");
        Publish(5, file);
        await BootAsync();
        using (var scope = _cell.CreateScope())
            await scope.ServiceProvider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>().SaveAsync(
                new Elsa.KeyValues.Entities.SerializedKeyValuePair { Key = $"tamma:brain-flows:production:file:{file.Sha256}", SerializedValue = "{}" }, default);

        _store.Down = true;
        using (var offline = new Restarted(this))
        {
            await offline.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
            (Health(offline.State).Status, Health(offline.State).Reason).Should().Be((503, BrainFlowReasons.Unreachable));
        }

        _store.Down = false;
        using var restarted = new Restarted(this);
        await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
        restarted.State.Active!.Files.Should().ContainSingle();
    }

    [Test]
    public async Task A_set_that_could_not_be_seeded_is_not_kept_as_the_last_good_one()
    {
        Publish(5, Loop("1.0.0"));
        await BootAsync();
        _onPublish = _ => throw new InvalidOperationException("Test sample");
        Publish(6, Loop("1.0.0"), Loop("1.1.0", elsaVersion: 2));
        await CheckAsync();
        Failure().Should().Be(BrainFlowReasons.CellError);
        AssertLogsHoldNoContent();

        // A restart starts from number 5, which needs no publishing, and is ready.
        _store.Down = true;
        using (var restarted = new Restarted(this))
        {
            await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
            restarted.State.Active!.Index.Seq.Should().Be(5);
        }

        (_onPublish, _store.Down) = (null, false);
        await CheckAsync();
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.1.0");
        _store.Down = true;
        using var after = new Restarted(this);
        await after.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
        after.State.Active!.Index.Seq.Should().Be(6);
    }

    [Test]
    public async Task A_kept_set_that_cannot_be_seeded_is_logged_without_content()
    {
        Publish(5, Loop("1.0.0"));
        await BootAsync();
        using (var scope = _cell.CreateScope())
            await scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>().DeleteAsync(new WorkflowDefinitionFilter { DefinitionId = Flow });
        _onPublish = _ => throw new InvalidOperationException("Test sample");
        using var restarted = new Restarted(this);
        await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
        restarted.State.Active.Should().BeNull();
        _logs.Text.Should().Contain("could not seed its Brain flows (InvalidOperationException)");
        AssertLogsHoldNoContent();
    }

    [Test]
    public async Task A_version_elsa_will_not_publish_is_skipped_for_the_one_before()
    {
        _onPublish = d => WorkflowSeeder.FlowVersionOf(d) == "1.1.0"
            ? Task.FromResult(new Elsa.Workflows.Management.Models.PublishWorkflowDefinitionResult(false,
                new[] { new Elsa.Workflows.Management.Models.WorkflowValidationError("Test sample") }, null!))
            : null;
        Publish(1, Loop("1.0.0"), Loop("1.1.0", elsaVersion: 2));
        await BootAsync();
        Failure().Should().BeNull();
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
        AssertLogsHoldNoContent();
    }

    [Test]
    public async Task Windows_line_endings_keep_the_signed_hash_and_the_kept_copy_works_offline()
    {
        var json = Loop("1.0.0").Json.Replace("{", "{\r\n", StringComparison.Ordinal);
        Publish(1, Entry(Flow, "1.0.0", json));
        await BootAsync();
        var start = (await StartAsync()).Value!;
        (await RunPropertyAsync(start.ElsaInstanceId, ElsaBrainCellBridgeService.PropFlowSha256))
            .Should().Be(BrainFlowCatalog.Sha256Of(Encoding.UTF8.GetBytes(json)));

        _store.Down = true;
        using var restarted = new Restarted(this);
        await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
        restarted.State.Active!.Complete.Should().BeTrue();
        restarted.State.Active.Files.Should().ContainSingle();
    }

    [Test]
    public async Task A_refresh_during_a_start_does_not_mix_two_indexes()
    {
        var parent = Entry(Loop("1.0.0", calls: "^1.0.0"));
        Publish(1, parent, Entry(Sample("sample-limits", "1.0.0")));
        await BootAsync();
        Publish(2, parent, Entry(Sample("sample-limits", "1.0.0")), Entry(Sample("sample-limits", "1.1.0")));
        _onFind = async id =>
        {
            if (id != Flow) return;
            _onFind = null;
            await CheckAsync();
        };

        var start = (await StartAsync()).Value!;

        Manifest().FlowStore!.Seq.Should().Be(2, "the refresh landed while the run was starting");
        (await RunPropertyAsync(start.ElsaInstanceId, ElsaBrainCellBridgeService.PropSubflows))
            .Should().Contain("\"1.0.0\"").And.Contain(Sample("sample-limits", "1.0.0").Sha256);
    }

    [Test]
    public async Task A_child_the_flow_does_not_list_is_not_started()
    {
        var cycle = SampleFlowCell.Flow(DesktopCyclePolicy.RootWorkflowId);
        var unlisted = JsonNode.Parse(cycle.Json)!;
        unlisted["requires"]!.AsObject().Remove("flows");
        var engine = $$"""{"engine":">={{cycle.RequiresEngine}}"}""";
        var sub = SampleFlowCell.Flow(DesktopCyclePolicy.ChildWorkflowId);
        Publish(1, new Published(cycle.FlowId, cycle.Version.ToString(), unlisted.ToJsonString(), engine),
            Entry(sub, $$"""{"engine":">={{sub.RequiresEngine}}"}"""));
        await BootAsync();

        var start = await StartAsync(DesktopCyclePolicy.RootWorkflowId, "fanout:2");
        start.Ok.Should().BeTrue(start.Error);
        var next = await NextAsync(start.Value!);
        (next.StatusCode, next.Error).Should().Be((500, "fan_out_failed"));
        _logs.Text.Should().Contain("does not list it in requires.flows");
    }

    // ── versions this cell cannot run: skipped, never the whole index ───

    private static IEnumerable<TestCaseData> UnusableVersions()
    {
        TestCaseData Case(string name, string rule, Action<JsonObject> change) => new TestCaseData(rule, change).SetName($"{{m}}({name})");
        yield return Case("schema", BrainFlowValidator.Schema, d => d["root"]!["activities"]![0]!["workflowId"] = "not an input");
        yield return Case("unknown activity", BrainFlowValidator.UnknownActivity, d => d["root"]!["activities"]![1]!["type"] = "Elsa.NoSuchActivity");
        yield return Case("loosened floor", BrainFlowValidator.LoosenedFloor, d => d["root"]!["activities"]!.AsArray().Add(TriageInit("Int32", "Literal", 10_000)));
        yield return Case("floor set by a variable", BrainFlowValidator.LoosenedFloor, d => d["root"]!["activities"]!.AsArray().Add(TriageInit("Int32", "Variable", 1)));
        yield return Case("unreadable", BrainFlowValidator.Unreadable, d => d["customProperties"]![BrainFlowKeys.Pools] = new JsonArray("moon"));
        yield return Case("null pool", BrainFlowValidator.Unreadable, d => d["customProperties"]![BrainFlowKeys.Pools] = new JsonArray((JsonNode?)null));
        yield return Case("another flow's file", BrainFlowValidator.Unreadable, d => d["definitionId"] = "desktop-triage");
    }

    private static JsonObject TriageInit(string type, string expression, int value) => new()
    {
        ["id"] = "Extra", ["type"] = "Tamma.BrainCell.DesktopTriageInitActivity", ["version"] = 1,
        ["maxSteps"] = new JsonObject { ["typeName"] = type, ["expression"] = new JsonObject { ["type"] = expression, ["value"] = value } },
    };

    [TestCaseSource(nameof(UnusableVersions))]
    public async Task An_invalid_newest_version_is_skipped_for_the_one_before(string rule, Action<JsonObject> change)
    {
        var good = Loop("1.0.0");
        Publish(1, Entry(good), Entry(Flow, "1.1.0", Changed("1.1.0", change)));
        await BootAsync();

        Failure().Should().BeNull("the index is good");
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
        _logs.Text.Should().Contain("repo-hygiene@1.1.0").And.Contain(rule);
        AssertLogsHoldNoContent();
    }

    [Test]
    public async Task A_flow_with_no_valid_version_is_refused_and_the_others_still_start()
    {
        Publish(1, Entry(Flow, "1.0.0", Changed("1.0.0", d => d["root"]!["activities"]![1]!["type"] = "Elsa.NoSuchActivity")),
            Entry(Loop("1.0.0", id: "git-commit-push")));
        await BootAsync();

        var refused = await StartAsync();
        (refused.StatusCode, refused.Error, refused.Reason).Should().Be((503, "flow_unavailable", BrainFlowReasons.NoValidVersion));
        (await StartAsync("git-commit-push")).Ok.Should().BeTrue();
        (await StartAsync("desktop-triage")).Reason.Should().Be(BrainFlowReasons.NotInStore);
    }

    // ── flows that start other flows ────────────────────────────────────

    private static BrainFlowFile PlanCaller(string version, string child = "^1.0.0")
        => SampleSubFlows.File("plan", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("first"), SampleSubFlows.Sub("run", "sample-child", version: child)), version: version);

    private static Published Six(BrainFlowFile file, string? calls = null)
        => Entry(file, """{"engine":">=6"}""") with { Calls = calls };

    [Test]
    public async Task A_child_runs_on_the_version_pinned_in_the_index_not_the_newest()
    {
        Publish(1, Six(PlanCaller("1.0.0"), """{"sample-child": "1.0.0"}"""), Entry(SampleSubFlows.Leaf(), """{"engine":">=2"}"""),
            Entry(SampleSubFlows.Leaf(version: "1.1.0"), """{"engine":">=2"}"""));
        await BootAsync();

        var body = (await NextAsync((await StartAsync("plan")).Value!, BrainRole.Developer)).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        (await RunPropertyAsync(body.Children.Single().ElsaInstanceId, DesktopStepMailbox.FlowVersionProperty)).Should().Be("1.0.0");
    }

    [TestCase(null)]
    [TestCase("""{"sample-child": "1.2.0"}""")]
    [TestCase("""{"sample-child": "newest"}""")]
    [TestCase("""{"other": "1.0.0"}""")]
    [TestCase("[]")]
    public async Task A_caller_without_a_usable_pin_is_skipped_for_the_version_before(string? calls)
    {
        Publish(1, Entry(SampleSubFlows.File("plan", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("a"))), """{"engine":">=2"}"""),
            Six(PlanCaller("1.1.0"), calls), Entry(SampleSubFlows.Leaf(), """{"engine":">=2"}"""));
        await BootAsync();

        Failure().Should().BeNull("the index is good");
        (await StartAsync("plan")).Value!.FlowVersion.Should().Be("1.0.0");
        _logs.Text.Should().Contain("plan@1.1.0").And.Contain(BrainFlowValidator.InvalidSubFlow);
    }

    [Test]
    public async Task A_caller_below_the_engine_of_its_child_is_skipped_for_the_version_before()
    {
        var child = SampleSubFlows.File("sample-child", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("look")), change: d => d["requires"]!["engine"] = ">=7");
        Publish(1, Entry(SampleSubFlows.File("plan", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("a"))), """{"engine":">=2"}"""),
            Six(PlanCaller("1.1.0", "1.0.0")), Entry(child, """{"engine":">=7"}"""));
        await BootAsync();

        Failure().Should().BeNull("the index is good");
        (await StartAsync("plan")).Value!.FlowVersion.Should().Be("1.0.0");
        _logs.Text.Should().Contain("plan@1.1.0").And.Contain(BrainFlowValidator.SubFlowNeedsHigherEngine);
    }

    private static Published Limits(string version, int engine, params string[] pools)
    {
        var json = JsonNode.Parse(Sample("sample-limits", "1.0.0").Json)!;
        json["customProperties"]![BrainFlowKeys.FlowVersion] = version;
        json["requires"]!["engine"] = $">={engine}";
        if (pools.Length > 0) json["customProperties"]![BrainFlowKeys.Pools] = new JsonArray(pools.Select(p => (JsonNode)p).ToArray());
        return Entry("sample-limits", version, json.ToJsonString()) with { Requires = $$"""{"engine":">={{engine}}"}""" };
    }

    private async Task<string> LimitsOfANewRunAsync()
    {
        var start = await StartAsync();
        start.Ok.Should().BeTrue(start.Error);
        return JsonNode.Parse((await RunPropertyAsync(start.Value!.ElsaInstanceId, ElsaBrainCellBridgeService.PropSubflows))!)!["sample-limits"]!["version"]!.GetValue<string>();
    }

    [Test]
    public async Task A_new_version_above_a_caller_that_takes_it_by_range_is_left_out_and_shown_with_the_reason()
    {
        var caller = Entry(Loop("1.0.0", calls: "^1.0.0"));
        Publish(1, caller, Limits("1.0.0", 1));
        await BootAsync();
        Manifest().FlowStore!.LeftOut.Should().BeEmpty();

        Publish(2, caller, Limits("1.0.0", 1), Limits("1.1.0", 2));
        await CheckAsync();
        (await LimitsOfANewRunAsync()).Should().Be("1.0.0", "the caller goes on with the version before");

        const string because = $"sample-limits@1.1.0 needs engine 2, but {Flow}@1.0.0, which takes it by its range, declares engine 1";
        var state = _cell.GetRequiredService<BrainFlowStoreState>();
        state.Active!.LeftOut.Should().ContainSingle().Which.File.Key.Should().Be("sample-limits@1.1.0");
        Manifest().FlowStore!.LeftOut.Should().Equal(new BrainReleaseManifest.ManifestLeftOut
        {
            FlowId = "sample-limits", Version = "1.1.0", Reason = BrainFlowValidator.NeedsEngineAboveCaller, Detail = because,
        });
        ManifestText().Should().Contain("\"left_out\":[{\"flow_id\":\"sample-limits\",\"version\":\"1.1.0\"");
        // The health endpoint has the same part.
        var health = (Microsoft.AspNetCore.Http.HttpResults.JsonHttpResult<Dictionary<string, object?>>)Tamma.ElsaServer.Endpoints.BrainCellEndpoints.Health(
            _cell.GetRequiredService<BrainCellOptions>(), state, _cell.GetRequiredService<WorkflowSeedReadiness>());
        ((BrainReleaseManifest.ManifestStore)health.Value!["flows"]!).LeftOut.Should().ContainSingle().Which.Detail.Should().Be(because);
        _logs.Text.Should().Contain(because);

        Publish(3, caller, Limits("1.0.0", 1), Limits("1.1.0", 2), Limits("1.1.1", 1));
        await CheckAsync();
        (await LimitsOfANewRunAsync()).Should().Be("1.1.1");
        Manifest().FlowStore!.LeftOut.Should().BeEmpty("no caller gets 1.1.0 now");
    }

    private static Published OnlyForFlows(Published flow)
    {
        var json = JsonNode.Parse(flow.Json)!;
        json["customProperties"]![BrainFlowKeys.Subflow] = JsonNode.Parse(SampleSubFlows.NoInputs);
        return flow with { Json = json.ToJsonString() };
    }

    [Test]
    public async Task A_version_that_is_left_out_still_closes_the_flow_to_clients()
    {
        var caller = Entry(Loop("1.0.0", calls: "^1.0.0"));
        Publish(1, caller, Limits("1.0.0", 1));
        await BootAsync();
        (await StartAsync("sample-limits")).Error.Should().NotBe("CELL.UNSUPPORTED_IN_POOL", "a client may start 1.0.0");

        Publish(2, caller, Limits("1.0.0", 1), OnlyForFlows(Limits("1.1.0", 2)));
        await CheckAsync();
        Manifest().FlowStore!.LeftOut.Should().ContainSingle().Which.Reason.Should().Be(BrainFlowValidator.NeedsEngineAboveCaller);
        (await StartAsync("sample-limits")).Error.Should().Be("CELL.UNSUPPORTED_IN_POOL", "1.1.0 is only for other flows");
        (await LimitsOfANewRunAsync()).Should().Be("1.0.0", "its caller still starts it");

        _store.Down = true;
        using var restarted = new Restarted(this);
        await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
        restarted.State.Active!.Complete.Should().BeTrue();
        restarted.State.Active.LeftOut.Should().ContainSingle().Which.File.Key.Should().Be("sample-limits@1.1.0");
        BrainCellFlowRegistry.MayStart(restarted.State.Active, "sample-limits", CellPool.Desktop).Should().BeFalse();
    }

    [Test]
    public async Task A_version_that_is_left_out_does_not_open_a_flow_that_is_only_for_flows()
    {
        Publish(1, Entry(Loop("1.0.0", calls: "^1.0.0")), OnlyForFlows(Limits("1.0.0", 1)), Limits("1.1.0", 2));
        await BootAsync();
        Manifest().FlowStore!.LeftOut.Should().ContainSingle();
        (await StartAsync("sample-limits")).Error.Should().Be("CELL.UNSUPPORTED_IN_POOL", "a client would get 1.0.0");
    }

    [Test]
    public async Task What_another_reason_quotes_of_a_definition_is_not_shown()
    {
        Publish(1, Entry(Loop("1.0.0")), Six(PlanCaller("1.1.0", "1.0.0")));
        await BootAsync();
        var left = Manifest().FlowStore!.LeftOut.Should().ContainSingle().Subject;
        (left.FlowId, left.Version, left.Reason, left.Detail).Should().Be(("plan", "1.1.0", BrainFlowValidator.InvalidSubFlow, null));
    }

    [Test]
    public async Task Only_what_a_run_in_the_pool_of_this_cell_takes_counts()
    {
        // In a SaaS cell a run would take 1.0.0, which is above the caller. This is a Desktop cell, where it takes 1.1.0.
        Publish(1, Entry(Loop("1.0.0", calls: "^1.0.0")), Limits("1.0.0", 2, "desktop", "saas"), Limits("1.1.0", 1, "desktop"));
        await BootAsync();
        Manifest().FlowStore!.LeftOut.Should().BeEmpty();
        (await LimitsOfANewRunAsync()).Should().Be("1.1.0");
    }

    // ── pools: this cell is a Desktop cell ──────────────────────────────

    private static Published InPools(string version, params string[]? pools)
    {
        var json = JsonNode.Parse(SampleSubFlows.File("sample-new", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("a")), contract: null, version: version).Json)!;
        if (pools is null) json["customProperties"]!.AsObject().Remove(BrainFlowKeys.Pools);
        else json["customProperties"]![BrainFlowKeys.Pools] = new JsonArray(pools.Select(p => (JsonNode)p).ToArray());
        return new Published("sample-new", version, json.ToJsonString(), """{"engine":">=2"}""");
    }

    [Test]
    public async Task A_new_index_opens_a_flow_to_this_pool_and_closes_it_again()
    {
        var other = Entry(Loop("1.0.0"));
        Publish(1, other);
        await BootAsync();
        (await StartAsync("sample-new")).Error.Should().Be("CELL.UNSUPPORTED_IN_POOL", "no index names it");

        Publish(2, other, InPools("1.0.0", "saas"));
        await CheckAsync();
        (await StartAsync("sample-new")).Error.Should().Be("CELL.UNSUPPORTED_IN_POOL");

        Publish(3, other, InPools("1.0.0", "saas"), InPools("1.1.0", "desktop", "saas"));
        await CheckAsync();
        var run = (await StartAsync("sample-new")).Value!;
        run.FlowVersion.Should().Be("1.1.0");

        Publish(4, other, InPools("1.0.0", "saas"), InPools("1.1.0", "desktop", "saas"), InPools("1.2.0", "saas"));
        await CheckAsync();
        (await StartAsync("sample-new")).Error.Should().Be("CELL.UNSUPPORTED_IN_POOL", "an older version does not keep the pool open");
        (await NextAsync(run, BrainRole.Developer)).Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task A_restart_without_network_keeps_a_closed_pool_closed()
    {
        Publish(1, Entry(Loop("1.0.0")), InPools("1.0.0", "desktop", "saas"), InPools("1.1.0", "saas"));
        await BootAsync();
        (await StartAsync("sample-new")).Error.Should().Be("CELL.UNSUPPORTED_IN_POOL");

        _store.Down = true;
        using var restarted = new Restarted(this);
        await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
        restarted.State.Active!.Complete.Should().BeTrue();
        restarted.State.Active.VersionsOf("sample-new").Should().ContainSingle("1.0.0 is kept too");
        BrainCellFlowRegistry.MayStart(restarted.State.Active, "sample-new", CellPool.Desktop).Should().BeFalse();
    }

    [Test]
    public async Task A_flow_without_a_known_pool_runs_nowhere([Values("none", "empty", "moon", "desktop+moon")] string pools)
    {
        Publish(1, Entry(Loop("1.0.0")), InPools("1.0.0", pools switch { "none" => null, "empty" => Array.Empty<string>(), _ => pools.Split('+') }));
        await BootAsync();
        var start = await StartAsync("sample-new");
        (start.StatusCode, start.Error, start.Reason).Should().Be((503, "flow_unavailable", BrainFlowReasons.NoValidVersion));
        _cell.GetRequiredService<BrainFlowStoreState>().Active!.Files.Should().NotContain(f => f.FlowId == "sample-new");
        _logs.Text.Should().Contain("sample-new@1.0.0").And.Contain(BrainFlowValidator.Unreadable);
    }

    [Test]
    public async Task A_caller_whose_child_is_not_for_this_pool_is_skipped()
    {
        Publish(1, Entry(Loop("1.0.0")), InPools("1.0.0", "saas"),
            new Published("plan", "1.0.0", SampleSubFlows.File("plan", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("first"), SampleSubFlows.Sub("run", "sample-new"))).Json, """{"engine":">=6"}"""));
        await BootAsync();
        (await StartAsync("plan")).Reason.Should().Be(BrainFlowReasons.NoValidVersion);
    }

    private Published Unloadable(string version)
        => Entry(Flow, version, Changed(version, d => d["root"]!["activities"]![1]!["type"] = "Elsa.NoSuchActivity"));

    [Test]
    public async Task A_set_with_nothing_to_run_does_not_replace_the_one_in_use([Values] bool needsNewerEngine)
    {
        Publish(1, Loop("1.0.0"));
        await BootAsync();
        Publish(2, needsNewerEngine ? Entry(Loop("1.1.0", elsaVersion: 2), """{"engine":">=99"}""") : Unloadable("1.1.0"));
        await CheckAsync();

        Failure().Should().Be(BrainFlowReasons.NoValidVersion);
        (Health().Status, Health().Seq).Should().Be((200, 1L));
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
        using var restarted = new Restarted(this);
        _store.Down = true;
        await restarted.Seeder.RunSeedLoopAsync(1, TimeSpan.Zero, default);
        restarted.State.Active!.Index.Seq.Should().Be(1, "the kept copy was not replaced");
    }

    [Test]
    public async Task A_cell_whose_first_set_has_nothing_to_run_is_not_ready([Values] bool needsNewerEngine)
    {
        Publish(1, needsNewerEngine ? Entry(Loop("1.0.0"), """{"engine":">=99"}""") : Unloadable("1.0.0"));
        await BootAsync();
        (Health().Status, Health().Reason).Should().Be((503, BrainFlowReasons.NoValidVersion));

        Publish(2, Loop("1.0.0"));
        await CheckAsync();
        Health().Status.Should().Be(200);
    }

    [Test]
    public async Task A_version_for_a_newer_engine_is_not_fetched_and_the_one_before_is_used()
    {
        Publish(1, Entry(Loop("1.0.0")), Entry(Loop("1.1.0", elsaVersion: 2), """{"engine":">=99"}"""));
        _store.Objects.Remove("production/flows/repo-hygiene/1.1.0.json");
        await BootAsync();
        Failure().Should().BeNull();
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
    }

    [Test]
    public async Task A_flow_only_for_a_newer_engine_answers_which_one()
    {
        Publish(1, Entry(Loop("1.0.0"), """{"engine":">=99"}"""));
        await BootAsync();
        var start = await StartAsync();
        (start.StatusCode, start.Error, start.RequiredEngine).Should().Be((409, "needs_newer_cell", 99));
    }

    [Test]
    public async Task An_engine_requirement_with_a_zero_minor_part_is_met()
    {
        Publish(1, Entry(Flow, "1.0.0", Changed("1.0.0", d => d["requires"]!["engine"] = ">=1.0")) with { Requires = """{"engine":">=1.0"}""" });
        await BootAsync();
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
    }

    [Test]
    public async Task An_unknown_requirement_is_not_met()
    {
        Publish(1, Entry(Loop("1.0.0")), Entry(Loop("1.1.0", elsaVersion: 2), """{"engine":">=1","gpu":">=1"}"""));
        await BootAsync();
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
    }

    [Test]
    public async Task A_version_newer_than_active_is_not_used()
    {
        _store.Put("production/flows/repo-hygiene/1.1.0.json", Loop("1.1.0", elsaVersion: 2).Json);
        Publish(1, Loop("1.0.0"), Loop("1.1.0", elsaVersion: 2));
        _store.Objects["production/index.json"] = Seal(1, _key, new[] { Entry(Loop("1.0.0")), Entry(Loop("1.1.0", elsaVersion: 2)) }, active: "1.0.0");
        await BootAsync();
        (await StartAsync()).Value!.FlowVersion.Should().Be("1.0.0");
    }

    [Test]
    public async Task A_sub_flow_is_resolved_from_the_store_too()
    {
        Publish(1, Entry(Loop("1.0.0", calls: "^1.0.0")));
        await BootAsync();
        var refused = await StartAsync();
        (refused.StatusCode, refused.Error, refused.Reason).Should().Be((503, "subflow_unavailable", BrainFlowReasons.NotInStore));

        Publish(2, Entry(Loop("1.0.0", calls: "^1.0.0")), Entry(Sample("sample-limits", "1.0.0")), Entry(Sample("sample-limits", "1.1.0")));
        await CheckAsync();
        var start = (await StartAsync()).Value!;
        (await RunPropertyAsync(start.ElsaInstanceId, ElsaBrainCellBridgeService.PropSubflows)).Should().Contain("\"1.1.0\"");
    }

    [Test]
    public async Task A_studio_edit_never_starts_a_run_and_the_stores_version_returns([Values] bool ofTheSteps)
    {
        Publish(1, Loop("1.0.0"));
        await BootAsync();
        using (var scope = _cell.CreateScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
            var draft = (await publisher.GetDraftAsync(Flow, Elsa.Common.Models.VersionOptions.Latest))!;
            if (ofTheSteps) draft.StringData = draft.StringData!.Replace("repo-hygiene", "git-commit-push");
            else draft.Variables = [..draft.Variables, new Elsa.Workflows.Memory.Variable<string>("Added", "in Studio")]; // Clone list so the in-memory store does not mutate v1's row.
            (await publisher.PublishAsync(draft)).Succeeded.Should().BeTrue();
        }
        var rows = await RowsAsync();
        rows.Should().HaveCount(2);

        var start = (await StartAsync()).Value!;
        using var check = _cell.CreateScope();
        var run = await check.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = start.ElsaInstanceId });
        run!.DefinitionVersionId.Should().Be(rows.OrderBy(r => r.Version).First().Id);
    }

    // ── the bounds themselves ───────────────────────────────────────────

    [TestCase(30, true)]
    [TestCase(0, false)]
    [TestCase(-1, false)]
    [TestCase(10_000, false)]
    public void A_step_budget_must_stay_within_its_bounds(int value, bool ok)
        => Rules(d => d["root"]!["activities"]!.AsArray().Add(TriageInit("Int32", "Literal", value))).Should().Equal(ok ? Array.Empty<string>() : new[] { BrainFlowValidator.LoosenedFloor });

    [TestCase("{\"verify\":0}", true)]
    [TestCase("", true)]
    [TestCase("{\"verify\":1000}", false)]
    [TestCase("{\"verify\":-1}", false)]
    [TestCase("{\"verify\":\"many\"}", false)]
    [TestCase("[1]", false)]
    [TestCase("{", false)]
    public void Stage_retries_must_stay_within_their_bounds(string value, bool ok)
        => Rules(d => d["root"]!["activities"]!.AsArray().Add(new JsonObject
        {
            ["id"] = "Extra", ["type"] = "Tamma.BrainCell.DesktopCycleInitActivity", ["version"] = 1,
            ["stageRetriesJson"] = new JsonObject { ["typeName"] = "String", ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = value } },
            // 0 or less means no timeout here, so it is not below the floor.
            ["defaultHumanWaitTimeoutSeconds"] = new JsonObject { ["typeName"] = "Int32", ["expression"] = new JsonObject { ["type"] = "Literal", ["value"] = -1 } },
        })).Should().Equal(ok ? Array.Empty<string>() : new[] { BrainFlowValidator.LoosenedFloor });

    private static IEnumerable<string> Rules(Action<JsonObject> change)
        => BrainFlowValidator.Read(Changed("1.0.0", change), $"{Flow}/1.0.0.json", BrainFlowLoader.PrivateServices()).Problems.Select(p => p.Rule);

    // ── the cell ────────────────────────────────────────────────────────

    /// <summary>A new process on the same database: every service is new, and what the old one had in memory is gone.</summary>
    private async Task RestartAsync()
    {
        var old = _cell;
        _cell = await NewCellAsync(old);
        await old.DisposeAsync();
        await BootAsync();
    }

    /// <param name="database">The cell whose database this one uses; null for an empty one.</param>
    private async Task<ServiceProvider> NewCellAsync(IServiceProvider? database = null)
    {
        _logs = new CapturingLogs();
        var services = new ServiceCollection();
        services.AddLogging(b => b.AddProvider(_logs));
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddSingleton(new Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>());
        services.AddSingleton<IBrainFlowObjectStore>(_store);
        services.AddBrainFlowStore(StoreOptions());
        Intercept<IWorkflowDefinitionPublisher>(services, (method, args, next) =>
            method == nameof(IWorkflowDefinitionPublisher.PublishAsync) && args[0] is Elsa.Workflows.Management.Entities.WorkflowDefinition d
                ? _onPublish?.Invoke(d) ?? next() : next());
        Intercept<IWorkflowDefinitionStore>(services, (method, args, next) =>
            method == nameof(IWorkflowDefinitionStore.FindManyAsync) && args.Length == 2 && _onFind is { } hook
                ? AfterAsync((Task<IEnumerable<Elsa.Workflows.Management.Entities.WorkflowDefinition>>)next()!, () => hook(((WorkflowDefinitionFilter)args[0]!).DefinitionId))
                : next());
        // Elsa's in-memory stores are the database here.
        if (database is not null)
            foreach (var table in services.Select(d => d.ServiceType)
                         .Where(t => t is { IsGenericType: true, ContainsGenericParameters: false } && t.GetGenericTypeDefinition() == typeof(Elsa.Common.Services.MemoryStore<>)).Distinct().ToList())
                services.AddSingleton(table, database.GetRequiredService(table));
        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    private static async Task<T> AfterAsync<T>(Task<T> task, Func<Task> then)
    {
        var result = await task;
        await then();
        return result;
    }

    internal static void Intercept<T>(IServiceCollection services, Func<string, object?[], Func<object?>, object?> handler) where T : class
    {
        var original = services.Last(s => s.ServiceType == typeof(T));
        services.Remove(original);
        services.Add(new ServiceDescriptor(typeof(T), sp =>
        {
            var proxy = System.Reflection.DispatchProxy.Create<T, Interceptor>();
            var inner = original.ImplementationInstance ?? original.ImplementationFactory?.Invoke(sp)
                        ?? ActivatorUtilities.CreateInstance(sp, original.ImplementationType!);
            ((Interceptor)(object)proxy).Set(inner, handler);
            return proxy;
        }, original.Lifetime));
    }

    public class Interceptor : System.Reflection.DispatchProxy
    {
        private object _inner = null!;
        private Func<string, object?[], Func<object?>, object?> _handler = null!;
        public void Set(object inner, Func<string, object?[], Func<object?>, object?> handler) => (_inner, _handler) = (inner, handler);

        protected override object? Invoke(System.Reflection.MethodInfo? method, object?[]? args)
            => _handler(method!.Name, args ?? Array.Empty<object?>(), () => method.Invoke(_inner, args));
    }

    private BrainFlowStoreOptions StoreOptions() => new()
    {
        PublicKeys = new Dictionary<string, string> { [_key.Id] = _key.PublicKey, [_nextKey.Id] = _nextKey.PublicKey },
    };

    private WorkflowSeeder Seeder(BrainFlowStoreReader? reader = null) => new(
        _cell.GetRequiredService<IServiceScopeFactory>(), _cell.GetRequiredService<IConfiguration>(),
        _cell.GetRequiredService<ILogger<WorkflowSeeder>>(), _cell.GetRequiredService<BrainCellOptions>(),
        _cell.GetRequiredService<WorkflowSeedReadiness>(), flowStore: reader ?? _cell.GetRequiredService<BrainFlowStoreReader>());

    /// <summary>A second process on the same database.</summary>
    private sealed class Restarted : IDisposable
    {
        public BrainFlowStoreState State { get; }
        public WorkflowSeeder Seeder { get; }

        public Restarted(BrainFlowStoreTests t, string? missing = null)
        {
            var options = missing is null ? t.StoreOptions() : new BrainFlowStoreOptions { Missing = new[] { missing } };
            State = new BrainFlowStoreState(options);
            Seeder = t.Seeder(new BrainFlowStoreReader(options, State, t._cell.GetRequiredService<IServiceScopeFactory>(),
                t._cell.GetRequiredService<ILogger<BrainFlowStoreReader>>(), missing is null ? t._store : null, t._cell.GetRequiredService<BrainCellOptions>()));
        }

        public void Dispose() => Seeder.Dispose();
    }

    private async Task BootAsync()
    {
        await Seeder().RunSeedLoopAsync(1, TimeSpan.Zero, default);
        _cell.GetRequiredService<WorkflowSeedReadiness>().IsReady.Should().BeTrue(_logs.Text);
    }

    /// <summary>Rows another cell, or an older image, left in the database: this cell's own set stays as it is.</summary>
    private Task SeedLocallyAsync(BrainFlowFile file) => Seeder().SeedLocalFlowsAsync(new[] { file }, new BrainFlowStoreState(new BrainFlowStoreOptions()));

    private (int? Status, string? Reason, long? Seq) Health(BrainFlowStoreState? state = null)
    {
        var result = BrainCellEndpoints.Health(_cell.GetRequiredService<BrainCellOptions>(),
            state ?? _cell.GetRequiredService<BrainFlowStoreState>(), _cell.GetRequiredService<WorkflowSeedReadiness>());
        var body = JsonSerializer.SerializeToNode(((Microsoft.AspNetCore.Http.IValueHttpResult)result).Value)!;
        body["ready"]!.GetValue<bool>().Should().Be(body["reason"] is null);
        return (((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result).StatusCode, body["reason"]?.GetValue<string>(), body["flows"]!["seq"]?.GetValue<long>());
    }

    /// <summary>tamma-brain's deploy reads these two fields from <c>GET /internal/brain/v1/manifest</c> after a rollout.</summary>
    [Test]
    public async Task The_manifest_names_the_index_number_and_the_last_failure()
    {
        _store.Down = true;
        await BootAsync();
        ManifestText().Should().Contain("\"flow_store\":{").And.Contain("\"seq\":null").And.Contain("\"last_failure\":\"store_unreachable\"");

        _store.Down = false;
        Publish(7, Loop("1.0.0"));
        await CheckAsync();
        ManifestText().Should().Contain("\"flow_store\":{").And.Contain("\"seq\":7,").And.Contain("\"last_failure\":null");
    }

    private string ManifestText() => JsonSerializer.Serialize(Manifest(), new JsonSerializerOptions(JsonSerializerDefaults.Web));

    private Task CheckAsync() => Seeder().CheckFlowStoreAsync(default);
    private string? Failure() => Manifest().FlowStore!.LastFailure;

    private BrainReleaseManifest Manifest()
        => BrainReleaseManifest.For(_cell.GetRequiredService<BrainCellOptions>(), _cell.GetRequiredService<BrainFlowStoreState>());

    private async Task<List<Elsa.Workflows.Management.Entities.WorkflowDefinition>> RowsAsync()
    {
        using var scope = _cell.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>()
            .FindManyAsync(new WorkflowDefinitionFilter { DefinitionId = Flow })).ToList();
    }

    private async Task<string?> RunPropertyAsync(string instanceId, string key)
    {
        using var scope = _cell.CreateScope();
        var run = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = instanceId });
        return run!.WorkflowState.Properties.TryGetValue(key, out var v) ? v.ToString() : null;
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(string flow = Flow, params string[] labels)
    {
        using var scope = _cell.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
        {
            RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
            Caller = Caller(),
            WorkflowId = flow,
            Issue = new IssueContext { Title = "Sample", Labels = labels.ToList() },
            ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", RequestId = "msg-1", Origin = RunOrigin.Chat },
        }, default);
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> NextAsync(InternalCellDirectiveResponse current, BrainRole? role = null)
    {
        using var scope = _cell.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = current.ElsaInstanceId, BookmarkToken = current.BookmarkToken, StepSeq = 1,
            StageId = ((InternalCellDecision.Execute)current.Decision).Step.StageId,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = role },
        }, default);
    }

    private static InternalCaller Caller()
        => new() { TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private void AssertLogsHoldNoContent()
        => _logs.Text.Should().NotContain("Test sample").And.NotContain("NoSuchActivity").And.NotContain("\"root\"").And.NotContain("<html>");

    [Test]
    public async Task A_flow_that_is_switched_off_cannot_start_and_a_run_already_going_carries_on()
    {
        Publish(1, Loop("1.0.0"));
        await CheckAsync();
        var going = (await StartAsync()).Value!;

        _store.Objects["production/index.json"] = Seal(2, _key, new[] { Entry(Loop("1.0.0")) }, enabled: false);
        await CheckAsync();
        var refused = await StartAsync();
        (refused.StatusCode, refused.Error).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));
        (await NextAsync(going)).Ok.Should().BeTrue();

        _store.Objects["production/index.json"] = Seal(3, _key, new[] { Entry(Loop("1.0.0")) }, enabled: true);
        await CheckAsync();
        (await StartAsync()).Ok.Should().BeTrue();
    }

    // ── stored prompts ──────────────────────────────────────────────────

    private const string RolePrompt = "sample/_system";
    private const string ActionPrompt = "sample/look";

    private static string PromptFile(string body) => $"---\nversion: 1\nvariables: [target]\n---\n{body}";

    /// <summary>"plan" names <see cref="ActionPrompt"/>, "research" starts a child that does, and "spec" names none.</summary>
    private void PublishPrompts(long seq, string? role, string? action, Action<JsonObject>? change = null, string brief = "Look.", string? revise = null)
    {
        var named = BrainCellRoutesTests.S("a", $$""" "brief": "{{brief}}", "prompt": {"role":"sample","action":"look"} """);
        var files = new[]
        {
            Entry(SampleSubFlows.File("plan", BrainCellRoutesTests.Flow("", named, BrainCellRoutesTests.S("b", """ "brief": "Again.", "prompt": {"role":"sample","action":"look"} """ + (revise is null ? "" : $", \"on_revise_stage\": \"{revise}\"")))), """{"engine":">=13"}"""),
            Entry(SampleSubFlows.File("research", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("first"), SampleSubFlows.Sub("run", "sample-child", version: "^1.0.0")),
                change: d => d["requires"]!["engine"] = ">=13"), """{"engine":">=13"}""") with { Calls = """{"sample-child": "1.0.0"}""" },
            Entry(SampleSubFlows.File("sample-child", BrainCellRoutesTests.Flow("", named)), """{"engine":">=13"}"""),
            Entry(SampleSubFlows.File("spec", BrainCellRoutesTests.Flow("", BrainCellRoutesTests.S("a"))), """{"engine":">=2"}"""),
        };
        foreach (var f in files) _store.Put($"production/flows/{f.FlowId}/{f.Version}.json", f.Json);
        var prompts = new JsonObject();
        foreach (var (name, text) in new[] { (RolePrompt, role), (ActionPrompt, action) })
        {
            if (text is null) continue;
            var bytes = Encoding.UTF8.GetBytes(text);
            var sha256 = BrainFlowCatalog.Sha256Of(bytes);
            _store.Put($"production/prompts/{name}/{sha256}.md", text);
            prompts[name] = new JsonObject { ["path"] = $"prompts/{name}/{sha256}.md", ["sha256"] = sha256, ["size"] = bytes.Length, ["version"] = 1 };
        }
        change?.Invoke(prompts);
        _store.Objects["production/index.json"] = Seal(seq, _key, files, prompts: prompts);
    }

    private async Task<BrainCellResult<InternalCellDirectiveResponse>> StartWithPromptsAsync(string flow, IServiceProvider? cell = null)
    {
        using var scope = (cell ?? _cell).CreateScope();
        return await scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>().StartAsync(new InternalCellStartRequest
        {
            RunId = "run-" + Guid.NewGuid().ToString("N")[..8], Caller = Caller(), WorkflowId = flow, Issue = new IssueContext { Title = "Sample" },
            ProtocolVersion = "v2", Capabilities = new() { BrainCellCapabilities.StagePrompts },
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", RequestId = "msg-1", Origin = RunOrigin.Chat },
        }, default);
    }

    private static string[] Texts(InternalStep step) => step.Prompt!.Parts.Select(p => p.Text!).ToArray();
    private static string[] Texts(InternalCellDirectiveResponse at) => Texts(((InternalCellDecision.Execute)at.Decision).Step);

    private async Task OnlyFlowsWithoutThePromptStartAsync()
    {
        Failure().Should().BeNull("the index is good");
        foreach (var flow in new[] { "plan", "research" }) (await StartWithPromptsAsync(flow)).Ok.Should().BeFalse(flow);
        (await StartWithPromptsAsync("spec")).Ok.Should().BeTrue();
        _logs.Text.Should().Contain("plan@1.0.0").And.NotContain("Secret text");
    }

    [Test]
    public async Task A_step_carries_the_texts_of_the_store_without_front_matter_and_unfilled()
    {
        PublishPrompts(1, PromptFile("Secret text one."), PromptFile("Secret text two for {{target}}."));
        await BootAsync();
        var start = await StartWithPromptsAsync("plan");
        start.Ok.Should().BeTrue(start.Error);
        Texts(start.Value!).Should().Equal("Secret text one.", "Secret text two for {{target}}.", "Look.");

        using var scope = _cell.CreateScope();
        var run = await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = start.Value!.ElsaInstanceId });
        JsonSerializer.Serialize(run!.WorkflowState.Properties).Should().NotContain("Secret text", "the run keeps the hashes only");
        _logs.Text.Should().NotContain("Secret text");
    }

    [Test]
    public async Task A_run_and_its_children_keep_the_texts_of_its_start()
    {
        PublishPrompts(1, PromptFile("Role 1"), PromptFile("Action 1"));
        await BootAsync();
        var plan = (await StartWithPromptsAsync("plan")).Value!;
        var research = (await StartWithPromptsAsync("research")).Value!;

        PublishPrompts(2, PromptFile("Role 1"), PromptFile("Action 2"));
        await CheckAsync();
        _store.Down = true;

        Texts((await StartWithPromptsAsync("plan")).Value!).Should().Equal("Role 1", "Action 2", "Look.");
        Texts((await NextAsync(plan, BrainRole.Developer)).Value!).Should().Equal("Role 1", "Action 1", "Again.");
        var child = (await NextAsync(research, BrainRole.Developer)).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        Texts(child.Step).Should().Equal("Role 1", "Action 1", "Look.");
    }

    [Test]
    public async Task A_run_goes_on_with_the_texts_of_its_start_in_a_new_process_without_the_store()
    {
        PublishPrompts(1, PromptFile("Role 1"), PromptFile("Action 1"));
        await BootAsync();
        var plan = (await StartWithPromptsAsync("plan")).Value!;
        var research = (await StartWithPromptsAsync("research")).Value!;
        PublishPrompts(2, PromptFile("Role 1"), PromptFile("Action 2"));
        await CheckAsync();

        _store.Down = true;
        await RestartAsync();
        Texts((await StartWithPromptsAsync("plan")).Value!).Should().Equal(new[] { "Role 1", "Action 2", "Look." }, "the kept index has the new text");
        Texts((await NextAsync(plan, BrainRole.Developer)).Value!).Should().Equal("Role 1", "Action 1", "Again.");
        var child = (await NextAsync(research, BrainRole.Developer)).Value!.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        Texts(child.Step).Should().Equal("Role 1", "Action 1", "Look.");
    }

    [Test]
    public async Task A_missing_or_bad_prompt_takes_out_only_the_flows_that_need_it()
    {
        var large = PromptFile(new string('x', BrainPrompts.MaxTextBytes));
        var text = PromptFile("Secret text");
        var cases = new Action<long>[]
        {
            seq => PublishPrompts(seq, text, null),
            seq => PublishPrompts(seq, null, text),
            seq => PublishPrompts(seq, text, large),
            seq => PublishPrompts(seq, text, "Secret text without front matter"),
            seq => PublishPrompts(seq, text, PromptFile("## Standalone input and reply\nSecret text")),
            seq => PublishPrompts(seq, text, PromptFile("Secret text a"), p => p[ActionPrompt]!["size"] = 5),
            seq => PublishPrompts(seq, text, PromptFile("Secret text b"), p => p[ActionPrompt]!["sha256"] = new string('0', 64)),
            seq => PublishPrompts(seq, text, PromptFile("Secret text c"), p => p[ActionPrompt]!["path"] = "prompts/none.md"),
            seq => PublishPrompts(seq, text, text, p => p[ActionPrompt] = "not an entry"),
            // Each is small enough, all together are not.
            seq => PublishPrompts(seq, PromptFile(new string('x', 65_000)), PromptFile(new string('y', 65_000)), brief: new string('z', 3_000)),
        };
        for (var i = 0; i < cases.Length; i++)
        {
            cases[i](i + 1);
            if (i == 0) await BootAsync();
            else await CheckAsync();
            _cell.GetRequiredService<BrainFlowStoreState>().Active?.Index.Seq.Should().Be(i + 1, _logs.Text);
            Failure().Should().BeNull($"case {i}: {_logs.Text}");
            await OnlyFlowsWithoutThePromptStartAsync();
        }
    }

    private string PromptKey(string name) => _store.Objects.Keys.Single(k => k.StartsWith($"production/prompts/{name}/"));

    /// <param name="cached">The cell has the text already, from an index that was right.</param>
    [Test]
    public async Task Only_the_path_of_the_prompt_itself_is_read([Values] bool cached)
    {
        var (role, action) = (PromptFile("Role"), PromptFile("Action"));
        PublishPrompts(1, role, cached ? action : null);
        await BootAsync();
        (await StartWithPromptsAsync("plan")).Ok.Should().Be(cached);

        var sha256 = BrainFlowCatalog.Sha256Of(Encoding.UTF8.GetBytes(action));
        var seq = 2;
        foreach (var path in new[]
                 {
                     "flows/other/1.0.0.json", $"prompts/sample/other/{sha256}.md", $"prompts/sample/look/{sha256}", $"prompts/sample/look/{sha256}.md?x=1",
                     $"prompts/sample/look/../look/{sha256}.md", $"/prompts/sample/look/{sha256}.md", $"prompts/sample/look/{new string('0', 64)}.md",
                 })
        {
            _store.Put($"production/{path}", action); // It would even be the right text.
            PublishPrompts(seq++, role, action, p => p[ActionPrompt]!["path"] = path);
            _store.Asked.Clear();
            await CheckAsync();
            _store.Asked.Should().NotContain(k => k.StartsWith("production/prompts/") || k == $"production/{path}", path);
            await OnlyFlowsWithoutThePromptStartAsync();
        }
        PublishPrompts(seq, role, action);
        await CheckAsync();
        (await StartWithPromptsAsync("plan")).Ok.Should().BeTrue();
    }

    [Test]
    public async Task A_text_the_cell_already_has_must_still_have_the_signed_size([Values] bool restarted)
    {
        PublishPrompts(1, PromptFile("Role"), PromptFile("Action"));
        await BootAsync();
        PublishPrompts(2, PromptFile("Role"), PromptFile("Action"), p => p[ActionPrompt]!["size"] = p[ActionPrompt]!["size"]!.GetValue<int>() + 1);
        if (restarted) await RestartAsync();
        await CheckAsync();
        await OnlyFlowsWithoutThePromptStartAsync();
    }

    [Test]
    public async Task A_prompt_listed_as_too_large_is_not_asked_for()
    {
        PublishPrompts(1, PromptFile("Role"), PromptFile(new string('x', BrainPrompts.MaxTextBytes)));
        await BootAsync();
        _store.Asked.Should().NotContain(PromptKey(ActionPrompt));
        await OnlyFlowsWithoutThePromptStartAsync();
    }

    [Test]
    public async Task A_new_cell_starts_without_a_prompt_that_is_too_large_and_not_when_the_store_is_down([Values] bool down)
    {
        PublishPrompts(1, PromptFile("Role"), PromptFile("Action"));
        _store.Refused[PromptKey(ActionPrompt)] = down ? BrainFlowReasons.Unreachable : BrainFlowReasons.WrongHash;
        await Seeder().RunSeedLoopAsync(1, TimeSpan.Zero, default);
        if (!down)
        {
            await OnlyFlowsWithoutThePromptStartAsync();
            return;
        }
        Failure().Should().Be(BrainFlowReasons.Unreachable);
        _cell.GetRequiredService<BrainFlowStoreState>().Active.Should().BeNull();
    }

    /// <summary>The texts of the role and the action take 130,000 of the 131,072 bytes. A revise round adds 21 to a brief: " (Revision round 3.)" and the like.</summary>
    [TestCase(1072, null, true)]
    [TestCase(1073, null, false)]
    [TestCase(1052, "a", true)]
    [TestCase(1053, "a", false)]
    [TestCase(1072, "b", true)] // Stage a comes before the one that is run again.
    [TestCase(1073, "b", false)]
    public async Task The_limit_counts_what_a_step_really_sends(int brief, string? revise, bool fits)
    {
        PublishPrompts(1, PromptFile(new string('x', 65_000)), PromptFile(new string('y', 65_000)), brief: new string('z', brief), revise: revise);
        await BootAsync();
        var start = await StartWithPromptsAsync("plan");
        start.Ok.Should().Be(fits);
        if (fits) Texts(start.Value!).Sum(t => t.Length).Should().Be(130_000 + brief);
    }

    [Test]
    public async Task A_prompt_with_windows_line_endings_is_checked_as_it_is_and_sent_without_them()
    {
        PublishPrompts(1, PromptFile("Role\nmore\n").Replace("\n", "\r\n"), PromptFile("Action\n## Standalone input and reply\nno").Replace("\n", "\r\n"));
        await BootAsync();
        var start = await StartWithPromptsAsync("plan");
        start.Ok.Should().BeTrue(_logs.Text);
        Texts(start.Value!).Should().Equal("Role\nmore", "Action", "Look.");
    }

    [Test]
    public async Task A_prompt_that_was_not_there_yet_is_tried_again()
    {
        PublishPrompts(1, PromptFile("Role"), PromptFile("Action"));
        var key = _store.Objects.Keys.Single(k => k.StartsWith("production/prompts/sample/look/"));
        _store.Objects.Remove(key, out var bytes);
        await BootAsync();
        (await StartWithPromptsAsync("plan")).Ok.Should().BeFalse();

        _store.Objects[key] = bytes!;
        await CheckAsync();
        (await StartWithPromptsAsync("plan")).Ok.Should().BeTrue();
    }

    [TestCase("Text.\n", "Text.")]
    [TestCase("\n \nText.\n\n  more\n \n", "Text.\n\n  more")]
    [TestCase("\n\nText.\n\n## Standalone input and reply\nb", "Text.")]
    [TestCase("Text.\n\n## Standalone input and reply\n\nInput: {{x}}\n## More\n", "Text.")]
    [TestCase("Text.\n### Standalone input and reply\nAll of it.", "Text.\n### Standalone input and reply\nAll of it.")]
    [TestCase("Text.\n## Standalone input and reply, or not\nAll of it.", "Text.\n## Standalone input and reply, or not\nAll of it.")]
    [TestCase("a\n## Standalone input and reply\nb\n## Standalone input and reply\nc", "a")]
    [TestCase("\n## Standalone input and reply\nb", null)]
    [TestCase(" \n", null)]
    public void The_text_is_trimmed_and_the_part_for_use_without_a_flow_is_cut_off(string body, string? sent)
    {
        BrainPrompts.BodyOf(PromptFile(body)).Should().Be(sent);
        BrainPrompts.BodyOf(PromptFile(body).Replace("\n", "\r\n")).Should().Be(sent);
    }

    // ── flows and the store ─────────────────────────────────────────────

    private sealed record Published(string FlowId, string Version, string Json, string Requires, string? Calls = null);

    private static BrainFlowFile Sample(string id, string version) => BrainFlowFiles.In("samples").Single(f => f.Key == $"{id}@{version}");

    private static string Changed(string version, Action<JsonObject> change, string id = Flow)
    {
        var json = JsonNode.Parse(Sample("sample-loop", "1.0.0").Json)!.AsObject();
        json["definitionId"] = id;
        json["customProperties"]![BrainFlowKeys.FlowVersion] = version;
        json["requires"]!.AsObject().Remove("flows");
        change(json);
        return json.ToJsonString();
    }

    /// <summary><c>sample-loop</c> under an id the bridge starts.</summary>
    private static BrainFlowFile Loop(string version, int elsaVersion = 1, string id = Flow, string name = "Loop", string? calls = null)
        => BrainFlowCatalog.Parse(Changed(version, d =>
        {
            d["version"] = elsaVersion;
            d["root"]!["name"] = name;
            if (calls is not null) d["requires"]!["flows"] = new JsonObject { ["sample-limits"] = calls };
        }, id));

    private static Published Entry(BrainFlowFile file, string requires = """{"engine":">=1"}""") => new(file.FlowId, file.Version.ToString(), file.Json, requires);
    private static Published Entry(string id, string version, string json) => new(id, version, json, """{"engine":">=1"}""");

    private void Publish(long seq, params BrainFlowFile[] files) => Publish(seq, _key, files);
    private void Publish(long seq, Signer signer, params BrainFlowFile[] files) => Publish(seq, signer, files.Select(f => Entry(f)).ToArray());
    private void Publish(long seq, params Published[] files) => Publish(seq, _key, files);

    private void Publish(long seq, Signer signer, Published[] files)
    {
        foreach (var f in files) _store.Put($"production/flows/{f.FlowId}/{f.Version}.json", f.Json);
        _store.Objects["production/index.json"] = Seal(seq, signer, files);
    }

    private static byte[] Seal(long seq, Signer signer, BrainFlowFile[] files, string target = "brain", string channel = "production")
        => Seal(seq, signer, files.Select(f => Entry(f)).ToArray(), target, channel);

    private static byte[] Seal(long seq, Signer signer, Published[] files, string target = "brain", string channel = "production", string? active = null, bool? enabled = null, JsonNode? prompts = null)
    {
        var flows = new JsonObject();
        foreach (var flow in files.GroupBy(f => f.FlowId))
        {
            var versions = new JsonObject();
            foreach (var f in flow)
            {
                var bytes = Encoding.UTF8.GetBytes(f.Json);
                versions[f.Version] = new JsonObject
                {
                    ["path"] = $"flows/{f.FlowId}/{f.Version}.json", ["sha256"] = BrainFlowCatalog.Sha256Of(bytes), ["size"] = bytes.Length,
                    ["requires"] = JsonNode.Parse(f.Requires),
                };
                if (f.Calls is not null) versions[f.Version]!["calls"] = JsonNode.Parse(f.Calls);
            }
            flows[flow.Key] = new JsonObject { ["source"] = "brain", ["active"] = active ?? flow.Last().Version, ["versions"] = versions };
            if (enabled is { } on) flows[flow.Key]!["enabled"] = on;
        }
        var index = new JsonObject
        {
            ["schema"] = "tamma.flow-index.v1", ["target"] = target, ["channel"] = channel, ["seq"] = seq, ["commit"] = new string('0', 40),
            ["flows"] = flows, ["unknown_field"] = true,
        };
        if (prompts is not null) index["prompts"] = prompts;
        var payload = Encoding.UTF8.GetBytes(index.ToJsonString());
        return Encoding.UTF8.GetBytes(new JsonObject
        {
            ["schema"] = "tamma.signed-flow-index.v1", ["payload"] = Base64Url(payload),
            ["signatures"] = new JsonArray(new JsonObject { ["key_id"] = signer.Id, ["sig"] = signer.Sign(payload) }),
        }.ToJsonString());
    }

    private static string Base64Url(byte[] bytes) => Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private sealed class Signer(string id)
    {
        private readonly Ed25519PrivateKeyParameters _private = new(new SecureRandom());
        public string Id { get; } = id;
        public string PublicKey => Base64Url(_private.GeneratePublicKey().GetEncoded());

        public string Sign(byte[] payload)
        {
            var message = "tamma-flow-index.v1\n"u8.ToArray().Concat(payload).ToArray();
            var signer = new Ed25519Signer();
            signer.Init(true, _private);
            signer.BlockUpdate(message, 0, message.Length);
            return Base64Url(signer.GenerateSignature());
        }
    }

    private sealed class FakeFlowStore : IBrainFlowObjectStore
    {
        public Dictionary<string, byte[]> Objects { get; } = new(StringComparer.Ordinal);
        public bool Down { get; set; }
        public int Reads => Asked.Count;
        public List<string> Asked { get; } = new();
        /// <summary>What reading a key is refused with.</summary>
        public Dictionary<string, string> Refused { get; } = new();

        public void Put(string key, string text) => Objects[key] = Encoding.UTF8.GetBytes(text);

        public Task<byte[]?> GetAsync(string key, int maxBytes, CancellationToken ct)
        {
            Asked.Add(key);
            if (Refused.TryGetValue(key, out var reason)) throw new BrainFlowRefusedException(reason);
            if (Down) throw new BrainFlowRefusedException(BrainFlowReasons.Unreachable);
            return Task.FromResult(Objects.GetValueOrDefault(key));
        }
    }

    private sealed class CapturingLogs : ILoggerProvider, ILogger
    {
        private readonly StringBuilder _text = new();
        public string Text { get { lock (_text) return _text.ToString(); } }
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
        {
            lock (_text) _text.AppendLine(formatter(state, exception)).AppendLine(exception?.ToString());
        }
        public void Dispose() { }
    }
}

/// <summary>The settings, and the relay client against a local HTTP listener.</summary>
[TestFixture]
public class BrainFlowStoreClientTests
{
    private static BrainFlowStoreOptions Options(params (string Key, string? Value)[] settings)
        => BrainFlowStoreOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(settings.ToDictionary(s => s.Key, s => s.Value)).Build());

    /// <summary>The key of the test vector agreed with the relay: bytes 0 to 31.</summary>
    private const string TestKey = "AAECAwQFBgcICQoLDA0ODxAREhMUFRYXGBkaGxwdHh8";

    private static readonly (string, string?)[] s_store =
    {
        ("TAMMA_BRAIN_FLOWS_RELAY_URL", "https://relay.example/v1/lite/flow-store"),
        ("TAMMA_BRAIN_FLOWS_RELAY_KEY_ID", "r-test"), ("TAMMA_BRAIN_FLOWS_RELAY_KEY", TestKey),
    };

    [Test]
    public void A_normal_build_trusts_only_the_stores_own_keys()
    {
        BrainFlowStoreOptions.TestStoreKey.Should().BeNull("only a build with the property BrainFlowsTestStoreKey has one");
        Options(s_store).PublicKeys.Should().BeSameAs(BrainFlowStoreOptions.BuiltInKeys);
        Options(s_store.Append(("BrainFlowsTestStoreKey", TestKey)).Append(("BrainFlows:TestStoreKey", TestKey)).ToArray())
            .PublicKeys.Should().BeSameAs(BrainFlowStoreOptions.BuiltInKeys, "no setting changes which keys are trusted");
    }

    [Test]
    public void A_test_build_trusts_only_its_own_key_and_may_read_over_http()
    {
        BrainFlowStoreOptions Build(string key) => BrainFlowStoreOptions.FromConfiguration(new ConfigurationBuilder()
            .AddInMemoryCollection(s_store.Skip(1).Append(("TAMMA_BRAIN_FLOWS_RELAY_URL", "http://relay:8080/v1/lite/flow-store")).ToDictionary(s => s.Item1, s => s.Item2)).Build(), key);

        var options = Build(TestKey);

        options.PublicKeys.Should().Equal(new Dictionary<string, string> { [BrainFlowStoreOptions.TestKeyId] = TestKey });
        options.RelayUrl!.Scheme.Should().Be("http");
        FluentActions.Invoking(() => Build("short")).Should().Throw<InvalidOperationException>().WithMessage("*store key*");
    }

    [Test]
    public void The_last_good_flows_are_kept_in_the_cells_postgres()
    {
        // The same Elsa persistence Program.cs configures.
        var services = new ServiceCollection();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowRuntime(runtime => runtime.UseEntityFrameworkCore(ef => ef.UsePostgreSql("Host=localhost;Database=none")));
        });
        using var provider = services.BuildServiceProvider();
        using var scope = provider.CreateScope();
        scope.ServiceProvider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>().GetType().Name.Should().Be("EFCoreKeyValueStore");
    }

    [Test]
    public void Without_any_setting_the_needed_ones_are_listed()
        => Options().Missing.Should().Equal(
            "TAMMA_BRAIN_FLOWS_RELAY_URL", "TAMMA_BRAIN_FLOWS_RELAY_KEY_ID", "TAMMA_BRAIN_FLOWS_RELAY_KEY");

    [Test]
    public async Task A_host_that_is_no_brain_cell_has_no_store_reader_and_ignores_the_settings([Values] bool cell)
    {
        var settings = new Dictionary<string, string?> { ["TAMMA_BRAIN_FLOWS_CHANNEL"] = cell ? "staging" : "nightly" };
        if (cell)
            foreach (var (key, value) in new[] { ("BrainCell:Pool", "desktop"), ("BrainCell:CellId", "cell-1"), ("BrainCell:Key", Convert.ToBase64String(new byte[32])) })
                settings[key] = value;
        var services = new ServiceCollection().AddLogging();
        services.AddBrainCell(new ConfigurationBuilder().AddInMemoryCollection(settings).Build()).Enabled.Should().Be(cell);
        await using var provider = services.BuildServiceProvider();
        (provider.GetService<BrainFlowStoreReader>() is not null).Should().Be(cell);
        provider.GetRequiredService<BrainFlowStoreState>().Active.Should().BeNull();
    }

    [Test]
    public void The_store_needs_only_the_relays_address_and_key()
    {
        var options = Options(s_store);
        (options.Channel, options.RelayKeyId, options.RelayKey.Length, options.Refresh).Should().Be(("production", "r-test", 32, TimeSpan.FromMinutes(5)));
        options.ToString().Should().NotContain(TestKey);
        options.PublicKeys.Should().HaveCount(2).And.OnlyContain(k => BrainCellOptions.DecodeBase64Url(k.Value)!.Length == 32);
    }

    [TestCase("TAMMA_BRAIN_FLOWS_RELAY_URL", "http://relay.example")]
    [TestCase("TAMMA_BRAIN_FLOWS_RELAY_URL", "https://relay.example/x?key=1")]
    [TestCase("TAMMA_BRAIN_FLOWS_RELAY_KEY_ID", "Not An Id")]
    [TestCase("TAMMA_BRAIN_FLOWS_RELAY_KEY", "secret-too-short")]
    [TestCase("TAMMA_BRAIN_FLOWS_CHANNEL", "nightly")]
    [TestCase("TAMMA_BRAIN_FLOWS_REFRESH_MINUTES", "0")]
    public void A_bad_setting_is_named_and_the_credential_is_not(string key, string? value)
        => FluentActions.Invoking(() => Options(s_store.Where(s => s.Item1 != key).Append((key, value)).ToArray()))
            .Should().Throw<InvalidOperationException>().Which.Message.Should().Contain(key).And.NotContain(TestKey).And.NotContain("secret-too-short");

    [TestCase("TAMMA_BRAIN_FLOWS_RELAY_URL", null)]
    [TestCase("TAMMA_BRAIN_FLOWS_RELAY_KEY_ID", null)]
    [TestCase("TAMMA_BRAIN_FLOWS_RELAY_KEY", " ")]
    public void A_missing_setting_is_listed_and_does_not_stop_the_cell(string key, string? value)
        => Options(s_store.Where(s => s.Item1 != key).Append((key, value)).ToArray()).Missing.Should().Equal(key);

    /// <summary>The vector both sides test, so a change on one side fails there.</summary>
    [Test]
    public void The_signature_is_the_one_agreed_with_the_relay()
        => RelayBrainFlowObjectStore.Sign(BrainCellOptions.DecodeBase64Url(TestKey)!, "/v1/lite/flow-store/production/index.json", "1800000000000", "r-test")
            .Should().Be("bc6de0133c46585a88b0ecdbb2075bf75669d864c09a787344005ed8afc7d9a8");

    [TestCase(200, null, 1)]
    [TestCase(404, null, 1)]
    [TestCase(400, BrainFlowReasons.Unreachable, 1)]
    [TestCase(401, BrainFlowReasons.AccessDenied, 1)]
    [TestCase(403, BrainFlowReasons.AccessDenied, 1)]
    [TestCase(302, BrainFlowReasons.Unreachable, 1)]
    [TestCase(502, BrainFlowReasons.Unreachable, 1)]
    [TestCase(503, BrainFlowReasons.Unreachable, 3)]
    public async Task Reads_one_object_with_a_signed_request(int status, string? reason, int requests)
    {
        await using var relay = new FakeRelay(_ => status);
        using var store = new RelayBrainFlowObjectStore(RelayAt(relay.Url), new FixedTime());

        if (reason is null)
            (await store.GetAsync("production/index.json", 100, default)).Should().BeEquivalentTo(status == 200 ? "hello"u8.ToArray() : null);
        else
            (await RefusedAsync(store)).Should().Be(reason);

        relay.Seen.Should().HaveCount(requests, "only a server error other than 502 (too large) is tried again, and a redirect is never followed");
        var (path, headers) = relay.Seen[0];
        path.Should().Be("/v1/lite/flow-store/production/index.json");
        headers["x-tamma-flow-relay-kid"].Should().Be("r-test");
        headers["x-tamma-flow-relay-ts"].Should().Be("1800000000000");
        headers["x-tamma-flow-relay-sig"].Should().Be("bc6de0133c46585a88b0ecdbb2075bf75669d864c09a787344005ed8afc7d9a8");
        string.Join(" ", headers.AllKeys.Select(k => headers[k])).Should().NotContain(TestKey);
    }

    [TestCase("""{"code":"TOO_LARGE"}""", BrainFlowReasons.WrongHash)]
    [TestCase("""{"code":"UNAVAILABLE"}""", BrainFlowReasons.Unreachable)]
    [TestCase("<html>502 Bad Gateway: TOO_LARGE</html>", BrainFlowReasons.Unreachable)]
    [TestCase("", BrainFlowReasons.Unreachable)]
    public async Task An_object_the_relay_finds_too_large_is_not_an_outage(string body, string reason)
    {
        await using var relay = new FakeRelay(_ => 502, body: body);
        using var store = new RelayBrainFlowObjectStore(RelayAt(relay.Url));
        (await RefusedAsync(store)).Should().Be(reason);
        relay.Seen.Should().ContainSingle("asking again can't help");
    }

    [Test]
    public async Task A_relay_that_recovers_is_read_on_the_next_try()
    {
        var calls = 0;
        await using var relay = new FakeRelay(_ => ++calls == 1 ? 503 : 200);
        using var store = new RelayBrainFlowObjectStore(RelayAt(relay.Url));
        (await store.GetAsync("production/index.json", 100, default)).Should().BeEquivalentTo("hello"u8.ToArray());
    }

    [Test]
    public async Task The_relays_retry_after_is_waited_for()
    {
        var calls = 0;
        await using var relay = new FakeRelay(_ => ++calls == 1 ? 503 : 200, retryAfter: "2");
        using var store = new RelayBrainFlowObjectStore(RelayAt(relay.Url));
        var watch = System.Diagnostics.Stopwatch.StartNew();
        (await store.GetAsync("production/index.json", 100, default)).Should().BeEquivalentTo("hello"u8.ToArray());
        watch.Elapsed.Should().BeGreaterThan(TimeSpan.FromSeconds(1.8), "without the header the wait is half a second");
    }

    [Test]
    public async Task A_retry_after_past_the_deadline_gives_up_at_once()
    {
        await using var relay = new FakeRelay(_ => 503, retryAfter: "3600");
        using var store = new RelayBrainFlowObjectStore(RelayAt(relay.Url));
        (await RefusedAsync(store)).Should().Be(BrainFlowReasons.Unreachable);
        relay.Seen.Should().ContainSingle();
    }

    [Test]
    public async Task An_object_larger_than_expected_is_refused()
    {
        await using var relay = new FakeRelay(_ => 200);
        using var store = new RelayBrainFlowObjectStore(RelayAt(relay.Url));
        (await RefusedAsync(store, maxBytes: 4)).Should().Be(BrainFlowReasons.WrongHash);
    }

    private static BrainFlowStoreOptions RelayAt(string origin) => new()
    {
        RelayUrl = new Uri($"{origin}/v1/lite/flow-store"), RelayKeyId = "r-test", RelayKey = BrainCellOptions.DecodeBase64Url(TestKey)!,
    };

    private static async Task<string> RefusedAsync(RelayBrainFlowObjectStore store, int maxBytes = 1000)
        => (await FluentActions.Awaiting(() => store.GetAsync("production/index.json", maxBytes, default).WaitAsync(TimeSpan.FromSeconds(8)))
            .Should().ThrowAsync<BrainFlowRefusedException>()).Which.Reason;

    private sealed class FixedTime : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => DateTimeOffset.FromUnixTimeMilliseconds(1800000000000);
    }

    private sealed class FakeRelay : IAsyncDisposable
    {
        private readonly HttpListener _listener = new();
        private readonly Task _serve;
        public string Url { get; }
        public List<(string Path, System.Collections.Specialized.NameValueCollection Headers)> Seen { get; } = new();

        public FakeRelay(Func<string, int> statusFor, string? retryAfter = null, string body = "hello")
        {
            Url = $"http://localhost:{FreePort()}";
            _listener.Prefixes.Add($"{Url}/");
            _listener.Start();
            _serve = Task.Run(async () =>
            {
                while (_listener.IsListening)
                {
                    HttpListenerContext http;
                    try { http = await _listener.GetContextAsync(); }
                    catch (Exception ex) when (ex is HttpListenerException or ObjectDisposedException) { return; }
                    Seen.Add((http.Request.RawUrl!, http.Request.Headers));
                    http.Response.StatusCode = statusFor(http.Request.RawUrl!);
                    if (http.Response.StatusCode == 302) http.Response.RedirectLocation = $"{Url}/elsewhere";
                    if (retryAfter is not null) http.Response.AddHeader("Retry-After", retryAfter);
                    http.Response.OutputStream.Write(Encoding.UTF8.GetBytes(body));
                    http.Response.Close();
                }
            });
        }

        public async ValueTask DisposeAsync()
        {
            _listener.Stop();
            await _serve;
        }
    }

    [Test]
    public async Task A_store_that_does_not_answer_is_unreachable()
    {
        using var store = new RelayBrainFlowObjectStore(RelayAt($"http://localhost:{FreePort()}"));
        (await RefusedAsync(store)).Should().Be(BrainFlowReasons.Unreachable);
    }

    [Test]
    public async Task A_body_that_stalls_is_given_up()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        using var done = new CancellationTokenSource();
        var serve = Task.Run(async () =>
        {
            using var client = await listener.AcceptTcpClientAsync();
            var stream = client.GetStream();
            _ = await stream.ReadAsync(new byte[8192]);
            await stream.WriteAsync("HTTP/1.1 200 OK\r\nContent-Length: 100\r\n\r\nhello"u8.ToArray());
            await Task.Delay(Timeout.Infinite, done.Token).ContinueWith(_ => { });
        });
        using var store = new RelayBrainFlowObjectStore(
            RelayAt($"http://localhost:{((IPEndPoint)listener.LocalEndpoint).Port}"), deadline: TimeSpan.FromSeconds(1));
        (await RefusedAsync(store)).Should().Be(BrainFlowReasons.Unreachable);
        done.Cancel();
        await serve;
    }

    [Test]
    public void CanonicalJsonSeedHash_MatchesPostgresJsonbReordering_Exponents_AndRejectsTampering()
    {
        var original = """{"z":1e2,"f":1.5e-2,"negZero":-0.0,"big":1e30,"a":{"d":true,"b":"hello"},"arr":[1.00,{"y":"2","x":"1"}]}""";
        var pgJsonbFormatted = """{ "a": { "b": "hello", "d": true }, "z": 100, "f": 0.015, "negZero": 0, "big": 1000000000000000000000000000000, "arr": [ 1, { "x": "1", "y": "2" } ] }""";
        var tampered = """{"z":101,"f":0.015,"negZero":0,"big":1e30,"a":{"d":true,"b":"hello"},"arr":[1,{"y":"2","x":"1"}]}""";

        WorkflowSeeder.ComputeCanonicalJsonSha256(pgJsonbFormatted)
            .Should().Be(WorkflowSeeder.ComputeCanonicalJsonSha256(original));
        WorkflowSeeder.ComputeCanonicalJsonSha256(tampered)
            .Should().NotBe(WorkflowSeeder.ComputeCanonicalJsonSha256(original));
    }

    [Test]
    public async Task SameRowWithLegacyHash_AndRowSeededFrom_RejectMissingOrWrongHash_ChangedVariable_AndChangedPropertyWithSameId()
    {
        var file = SampleFlowCell.Flow(DesktopTriagePolicy.WorkflowId);
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa(e =>
        {
            e.UseWorkflowManagement();
            e.UseWorkflowRuntime();
            e.AddActivitiesFrom<WaitForDesktopStepActivity>();
            e.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        await using var sp = services.BuildServiceProvider();
        using var scope = sp.CreateScope();
        var serializer = scope.ServiceProvider.GetRequiredService<IActivitySerializer>();
        var workflow = BrainFlowLoader.Load(file, scope.ServiceProvider);
        var rawStringData = serializer.Serialize(workflow.Root);
        var legacyRawHash = WorkflowSeeder.ComputeSha256(rawStringData);
        var canonicalStringDataHash = WorkflowSeeder.ComputeCanonicalJsonSha256(rawStringData);
        var expectedMetaHash = WorkflowSeeder.ComputeMetadataHash(workflow);

        Elsa.Workflows.Management.Entities.WorkflowDefinition MakeLegacyRow(string id = "row-1")
        {
            var props = new Dictionary<string, object>(BrainFlowCatalog.StampsFor(file))
            {
                [BrainFlowKeys.SeededRowId] = id,
                [WorkflowSeeder.SeedHashPropertyKey] = legacyRawHash,
            };
            return new Elsa.Workflows.Management.Entities.WorkflowDefinition
            {
                Id = id,
                DefinitionId = file.FlowId,
                Version = 1,
                IsPublished = true,
                IsLatest = true,
                Name = workflow.WorkflowMetadata.Name ?? file.FlowId,
                Description = workflow.WorkflowMetadata.Description,
                Variables = workflow.Variables.Select(v => new Elsa.Workflows.Memory.Variable
                {
                    Id = v.Id, Name = v.Name, Value = v.Value, StorageDriverType = v.StorageDriverType,
                }).ToList(),
                Inputs = workflow.Inputs.ToList(),
                Outputs = workflow.Outputs.ToList(),
                Outcomes = workflow.Outcomes.ToList(),
                Options = workflow.Options,
                // Simulate PostgreSQL jsonb whitespace + key reordering on StringData
                StringData = "  " + rawStringData + "\n",
                CustomProperties = props,
            };
        }

        // Valid legacy 3.5.3 row matches
        var validLegacy = MakeLegacyRow();
        WorkflowSeeder.SameRowWithLegacyHash([validLegacy], file, legacyRawHash, canonicalStringDataHash, expectedMetaHash)
            .Should().BeSameAs(validLegacy);

        // Missing old hash -> rejected
        var missingHash = MakeLegacyRow();
        missingHash.CustomProperties.Remove(WorkflowSeeder.SeedHashPropertyKey);
        WorkflowSeeder.SameRowWithLegacyHash([missingHash], file, legacyRawHash, canonicalStringDataHash, expectedMetaHash)
            .Should().BeNull("missing old hash must be rejected");

        // Wrong old hash -> rejected
        var wrongHash = MakeLegacyRow();
        wrongHash.CustomProperties[WorkflowSeeder.SeedHashPropertyKey] = new string('0', 64);
        WorkflowSeeder.SameRowWithLegacyHash([wrongHash], file, legacyRawHash, canonicalStringDataHash, expectedMetaHash)
            .Should().BeNull("wrong old hash must be rejected");

        // Missing/wrong file hash or row identity -> rejected
        var wrongFileSha = MakeLegacyRow();
        wrongFileSha.CustomProperties[BrainFlowKeys.FileSha256] = new string('f', 64);
        WorkflowSeeder.SameRowWithLegacyHash([wrongFileSha], file, legacyRawHash, canonicalStringDataHash, expectedMetaHash)
            .Should().BeNull();
        var wrongRowId = MakeLegacyRow();
        wrongRowId.CustomProperties[BrainFlowKeys.SeededRowId] = "other-id";
        WorkflowSeeder.SameRowWithLegacyHash([wrongRowId], file, legacyRawHash, canonicalStringDataHash, expectedMetaHash)
            .Should().BeNull();

        // Changed variable on a row with the SAME id -> rejected by BOTH SameRowWithLegacyHash and RowSeededFrom
        var changedVarLegacy = MakeLegacyRow();
        changedVarLegacy.Variables.Add(new Elsa.Workflows.Memory.Variable { Id = "tampered", Name = "tampered", Value = "evil" });
        WorkflowSeeder.SameRowWithLegacyHash([changedVarLegacy], file, legacyRawHash, canonicalStringDataHash, expectedMetaHash)
            .Should().BeNull("a changed variable on the same row id must fail legacy match");

        var seededRow = MakeLegacyRow();
        seededRow.CustomProperties[WorkflowSeeder.SeedHashPropertyKey] = WorkflowSeeder.ComputeRowSeedHash(seededRow);
        WorkflowSeeder.RowSeededFrom([seededRow], file).Should().BeSameAs(seededRow);
        seededRow.Variables.Add(new Elsa.Workflows.Memory.Variable { Id = "tampered", Name = "tampered", Value = "evil" });
        WorkflowSeeder.RowSeededFrom([seededRow], file)
            .Should().BeNull("a changed variable on the same row id must fail RowSeededFrom");

        // Changed custom property (e.g. injected Flowchart:ExecutionMode) on the SAME id -> rejected by BOTH
        var changedPropLegacy = MakeLegacyRow();
        changedPropLegacy.CustomProperties[BrainFlowKeys.FlowchartExecutionMode] = "TokenBased";
        WorkflowSeeder.SameRowWithLegacyHash([changedPropLegacy], file, legacyRawHash, canonicalStringDataHash, expectedMetaHash)
            .Should().BeNull("an unexpected Flowchart:ExecutionMode on the same row id must fail legacy match");

        var changedPropSeeded = MakeLegacyRow();
        changedPropSeeded.CustomProperties[WorkflowSeeder.SeedHashPropertyKey] = WorkflowSeeder.ComputeRowSeedHash(changedPropSeeded);
        changedPropSeeded.CustomProperties[BrainFlowKeys.FlowchartExecutionMode] = "TokenBased";
        WorkflowSeeder.RowSeededFrom([changedPropSeeded], file)
            .Should().BeNull("an unexpected Flowchart:ExecutionMode on the same row id must fail RowSeededFrom");
    }

    private static int FreePort()
    {
        using var probe = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        probe.Start();
        return ((IPEndPoint)probe.LocalEndpoint).Port;
    }
}
