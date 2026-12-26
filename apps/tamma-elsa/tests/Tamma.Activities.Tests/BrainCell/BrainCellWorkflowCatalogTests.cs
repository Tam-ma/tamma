using System.Text.Json;
using Elsa.Workflows.Management;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Endpoints;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>What <c>/workflows/catalog</c> lists, always compared with what a start of the same flow answers.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellWorkflowCatalogTests
{
    private const string Push = """ "call": {"type": "git_action", "key": "push"} """;
    private static readonly string[] AllCapabilities = { "full_v3", "for_each", "calls_and_fill", "seats", "for_each_flows", "stage_prompts", "data_calls", "release_publish", "read_only_steps", "pr_delivery", "preview_teardown", "local_flows" };

    private CellPool _pool;
    private TestCell _cell = null!;

    [SetUp]
    public void SetUp() => _pool = CellPool.Saas;

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    private async Task CellAsync(params BrainFlowFile[] flows) => _cell = await BuildCellAsync(_pool, flows);

    private Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(string id, string? protocol, string[]? capabilities, string? runId = null)
    {
        var r = StartRequest(id, _pool);
        return _cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId ?? r.RunId, Caller = r.Caller, WorkflowId = id, Issue = r.Issue, RunContext = r.RunContext,
            ProtocolVersion = protocol, Capabilities = capabilities?.ToList(),
        }, default));
    }

    /// <summary>The catalog, after starting every root the cell knows and checking that both say the same.</summary>
    private async Task<Dictionary<string, WorkflowCatalogEntry>> CatalogAsync(string? protocol = "v3", string[]? capabilities = null)
    {
        capabilities ??= AllCapabilities;
        var answer = await _cell.Bridge(b => b.CatalogAsync(new InternalCellCatalogRequest
        {
            Caller = Caller(_pool), ProtocolVersion = protocol, Capabilities = capabilities.ToList(),
        }, default));
        answer.Ok.Should().BeTrue(answer.Error);
        answer.Value!.PackVersion.Should().Be("tamma-elsa@test");
        answer.Value.Workflows.Select(w => w.Id).Should().BeInAscendingOrder(StringComparer.Ordinal).And.OnlyHaveUniqueItems();

        var listed = answer.Value.Workflows.ToDictionary(w => w.Id);
        var seeded = _cell.Services.GetRequiredService<BrainFlowStoreState>().Active!.Index.FlowIds;
        foreach (var id in seeded)
        {
            var start = await StartAsync(id, protocol, capabilities);
            if (!listed.TryGetValue(id, out var entry))
            {
                start.Ok.Should().BeFalse($"{id} is not listed");
                continue;
            }
            if (!entry.Available)
            {
                (start.StatusCode, start.Error).Should().Be((409, "WORKFLOW.NOT_AVAILABLE"));
                continue;
            }
            start.Ok.Should().BeTrue($"{id} is listed: {start.StatusCode} {start.Error}");
            (start.Value!.WorkflowVersion, start.Value.PackVersion, start.Value.DeliversChanges)
                .Should().Be((entry.WorkflowVersion, answer.Value.PackVersion, entry.DeliversChanges));
        }
        return listed;
    }

    [Test]
    public async Task It_lists_what_a_client_may_start_and_nothing_of_the_stages()
    {
        await CellAsync(
            SampleSubFlows.File("plan", Flow("", S("secret-stage", """ "brief": "secret brief", "title": "secret title" """),
                S("check", """ "role": "reviewer" """, "review_vote"), S("again"))),
            Leaf());
        var listed = await CatalogAsync();
        var plan = listed.Should().ContainSingle("sample-child is only for other flows").Subject.Value;
        plan.Title.Should().Be("plan");
        plan.Available.Should().BeTrue();
        plan.DeliversChanges.Should().BeFalse();
        plan.Roles.Should().Equal(BrainRole.Developer, BrainRole.Reviewer);

        var wire = JsonDocument.Parse(BrainCellWire.Serialize(plan)).RootElement;
        wire.EnumerateObject().Select(p => p.Name).Should()
            .BeEquivalentTo("id", "title", "workflow_version", "delivers_changes", "roles", "available");
        wire.GetRawText().Should().NotContain("secret").And.Contain("\"roles\":[\"developer\",\"reviewer\"]");
    }

    [Test]
    public async Task The_newest_version_counts()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("a"), S("send", Push, "bookkeeping"))),
            SampleSubFlows.File("plan", Flow("", S("a")), version: "1.1.0", change: d => d["version"] = 2));
        (await CatalogAsync())["plan"].DeliversChanges.Should().BeFalse();
    }

    [Test]
    public async Task A_version_for_a_newer_engine_is_passed_over()
    {
        static BrainFlowFile Newer(string id, string version, int elsa) => SampleSubFlows.File(id, Flow("", S("a")), version: version, change: d =>
        {
            d["version"] = elsa;
            d["requires"]!["engine"] = $">={BrainEngine.ApiVersion + 1}";
        });
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("a"))), Newer("plan", "1.1.0", 2), Newer("research", "1.0.0", 1));
        (await CatalogAsync()).Keys.Should().Equal("plan");
    }

    [Test]
    public async Task A_child_that_delivers_makes_its_callers_deliver()
    {
        await CellAsync(
            SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-mid", Plain))),
            SampleSubFlows.File("sample-mid", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("a"), S("send", Push, "bookkeeping"))),
            SampleSubFlows.File("research", Flow("", S("first"), Sub("run", "sample-reader", Plain))),
            Leaf("sample-reader"));
        var listed = await CatalogAsync();
        listed["plan"].DeliversChanges.Should().BeTrue();
        listed["research"].DeliversChanges.Should().BeFalse();
    }

    [Test]
    public async Task A_flow_that_is_only_offered_at_the_end_does_not_count()
    {
        await CellAsync(
            BrainCellNextFlowTests.Offering("plan", Flow("", S("a", $"\"routes\": {{\"pass\": {BrainCellNextFlowTests.Offer.Replace("sample-next", "release")}}}")), next: "release"),
            SampleSubFlows.File("release", Flow("", S("a"), S("send", Push, "bookkeeping"))));
        var listed = await CatalogAsync();
        listed["plan"].DeliversChanges.Should().BeFalse();
        listed["release"].DeliversChanges.Should().BeTrue();
    }

    [Test]
    public async Task A_flow_that_is_switched_off_is_listed_as_not_available()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("a"))), SampleSubFlows.File("research", Flow("", S("a"), S("send", Push, "bookkeeping"))));
        var state = _cell.Services.GetRequiredService<BrainFlowStoreState>();
        state.Activate(state.Active! with { Index = state.Active!.Index with { Disabled = new HashSet<string> { "plan", "research" } } });
        var listed = await CatalogAsync();
        listed.Keys.Should().Equal("plan", "research");
        listed.Values.Should().OnlyContain(w => !w.Available);
        (await CatalogAsync(capabilities: Array.Empty<string>())).Keys.Should().Equal(new[] { "plan" }, "this client could not start research when it is on either");
    }

    private void SwitchOff(params string[] flows)
    {
        var state = _cell.Services.GetRequiredService<BrainFlowStoreState>();
        state.Activate(state.Active! with { Index = state.Active!.Index with { Disabled = flows.ToHashSet() } });
    }

    [Test]
    public async Task A_flow_that_runs_one_that_is_switched_off_is_not_available()
    {
        await CellAsync(
            SampleSubFlows.File("adr", Flow("", S("a"))),
            SampleSubFlows.File("plan", Flow("", S("a"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("research", Flow("", S("a"), Sub("run", "sample-mid", Plain))),
            SampleSubFlows.File("sample-mid", Flow("", S("a"), Sub("run", "sample-child", Plain))),
            Leaf());
        // CatalogAsync also starts each flow, and wants 409 WORKFLOW.NOT_AVAILABLE for one that is not available.
        (await CatalogAsync()).Values.Should().OnlyContain(w => w.Available);

        SwitchOff("sample-child");
        (await CatalogAsync()).Values.Where(w => w.Available).Select(w => w.Id).Should().Equal(new[] { "adr" }, "plan runs it, and research runs a flow that does");
        SwitchOff("sample-mid");
        (await CatalogAsync()).Values.Where(w => w.Available).Select(w => w.Id).Should().Equal("adr", "plan");
        SwitchOff();
        (await CatalogAsync()).Values.Should().OnlyContain(w => w.Available);
    }

    [Test]
    public async Task A_flow_that_only_offers_one_that_is_switched_off_starts()
    {
        await CellAsync(
            BrainCellNextFlowTests.Offering("plan", Flow("", S("a", $"\"routes\": {{\"pass\": {BrainCellNextFlowTests.Offer.Replace("sample-next", "release")}}}")), next: "release"),
            SampleSubFlows.File("release", Flow("", S("a"), Sub("run", "sample-child", Plain))), Leaf());
        async Task<string> EndAsync() => BrainCellWire.Serialize((await _cell.NextAsync((await StartAsync("plan", "v3", AllCapabilities)).Value!, "a",
            new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer })).Decision);
        (await EndAsync()).Should().Contain("release");

        SwitchOff("release");
        (await CatalogAsync())["plan"].Available.Should().BeTrue();
        SwitchOff("sample-child");
        (await CatalogAsync())["plan"].Available.Should().BeTrue();
        (await EndAsync()).Should().NotContain("release", "it could not start now");
    }

    [Test]
    public async Task A_run_already_going_still_starts_a_flow_that_is_switched_off_later()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("a"), Sub("run", "sample-child", Plain))), Leaf());
        var going = (await StartAsync("plan", "v3", AllCapabilities)).Value!;
        SwitchOff("sample-child");
        (await StartAsync("plan", "v3", AllCapabilities)).Error.Should().Be("WORKFLOW.NOT_AVAILABLE");
        (await _cell.NextAsync(going, "a", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer }))
            .Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>();
    }

    [Test]
    public async Task A_missing_capability_leaves_a_flow_out_also_for_its_child()
    {
        const string each = """ "for_each": {"from_stage": "a"} """;
        await CellAsync(
            SampleSubFlows.File("adr", Flow("", S("a"))),
            SampleSubFlows.File("plan", Flow("", S("a"), S("b", each))),
            SampleSubFlows.File("research", Flow("", S("a"), S("send", Push, "bookkeeping"))),
            SampleSubFlows.File("spec", Flow("", S("a"), S("vote", """ "seats": ["tester", "devops", "sre"], "pass": "majority" """, "review_vote"))),
            SampleSubFlows.File("spike", Flow("", S("list"), Sub("parts", "sample-child", """
                "for_each": {"from_stage": "list", "max": 2}, "routes": {"completed": "next", "escalated": "escalate", "halted": "halt"}
                """))),
            SampleSubFlows.File("split-work", Flow("", S("first"), Sub("run", "sample-seats", Plain))),
            SampleSubFlows.File("sample-seats", Flow("", S("a"), S("vote", """ "seats": ["tester", "devops", "sre"], "pass": "majority" """, "review_vote"))),
            Leaf());
        (await CatalogAsync()).Keys.Should().Equal("adr", "plan", "research", "spec", "spike", "split-work");
        (await CatalogAsync(capabilities: Array.Empty<string>())).Keys.Should().Equal("adr");
        foreach (var (missing, without) in new[]
                 {
                     ("for_each", new[] { "plan" }), ("calls_and_fill", new[] { "research" }),
                     ("seats", new[] { "spec", "split-work" }), ("for_each_flows", new[] { "spike" }),
                 })
        {
            (await CatalogAsync(capabilities: AllCapabilities.Where(c => c != missing).ToArray())).Keys
                .Should().Equal(new[] { "adr", "plan", "research", "spec", "spike", "split-work" }.Except(without), $"without {missing}");
        }
    }

    [Test]
    public async Task A_client_without_stage_prompts_sees_no_flow_that_names_one_also_in_a_child()
    {
        const string prompt = """ "brief": "Look.", "prompt": {"role": "security", "action": "threat-model"} """;
        await CellAsync(
            SampleSubFlows.File("adr", Flow("", S("a"))),
            SampleSubFlows.File("plan", Flow("", S("a", prompt))),
            SampleSubFlows.File("research", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("look", prompt))));
        (await CatalogAsync()).Keys.Should().Equal("adr", "plan", "research");
        (await CatalogAsync(capabilities: AllCapabilities.Where(c => c != "stage_prompts").ToArray())).Keys.Should().Equal("adr");
    }

    [Test]
    public async Task A_client_without_pr_delivery_sees_no_flow_that_needs_it_also_in_a_child()
    {
        const string wait = """
            "call": {"type": "tracker_action", "key": "forge.pr.checks.wait"}, "result": ["passed", "checks_failed"], "routes": {"passed": "next", "checks_failed": "escalate"}
            """;
        await CellAsync(
            SampleSubFlows.File("adr", Flow("", S("a"))),
            SampleSubFlows.File("plan", Flow("", S("a", wait, "bookkeeping"), S("b"))),
            SampleSubFlows.File("research", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("m", """ "call": {"type": "git_action", "key": "merge_pull_request"} """, "bookkeeping"))));
        var all = await CatalogAsync();
        all.Keys.Should().Equal("adr", "plan", "research");
        (all["plan"].DeliversChanges, all["research"].DeliversChanges).Should().Be((false, true), "waiting changes nothing and merging does");
        (await CatalogAsync(capabilities: AllCapabilities.Where(c => c != "pr_delivery").ToArray())).Keys.Should().Equal("adr");
    }

    [Test]
    public async Task A_client_without_read_only_steps_sees_no_flow_that_has_one_also_in_a_child()
    {
        const string looks = """ "read_only": true, "allowed_tools": ["read", "bash"] """;
        await CellAsync(
            SampleSubFlows.File("adr", Flow("", S("a"))),
            SampleSubFlows.File("plan", Flow("", S("a", looks))),
            SampleSubFlows.File("research", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("look", looks))));
        var all = await CatalogAsync();
        all.Keys.Should().Equal("adr", "plan", "research");
        all["plan"].DeliversChanges.Should().BeFalse("a shell that may only read changes nothing");
        (await CatalogAsync(capabilities: AllCapabilities.Where(c => c != "read_only_steps").ToArray())).Keys.Should().Equal("adr");
    }

    [Test]
    public async Task A_client_without_data_calls_sees_no_flow_that_has_one_also_in_a_child()
    {
        const string call = """ "call": {"type": "tracker_action", "key": "worktree.create"} """;
        await CellAsync(
            SampleSubFlows.File("adr", Flow("", S("a"))),
            SampleSubFlows.File("plan", Flow("", S("a"), S("b", call, "bookkeeping"))),
            SampleSubFlows.File("research", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            SampleSubFlows.File("sample-child", Flow("", S("a"), S("b", call, "bookkeeping"))));
        (await CatalogAsync()).Keys.Should().Equal("adr", "plan", "research");
        (await CatalogAsync(capabilities: AllCapabilities.Where(c => c != "data_calls").ToArray())).Keys.Should().Equal("adr");
    }

    [Test]
    public async Task A_client_without_local_flows_sees_no_flow_that_needs_it_also_in_a_child()
    {
        const string prepare = """ "call": {"type": "tracker_action", "key": "local_flow.run", "params": {"flow": "run.worktrees.prepare"}} """;
        const string named = """
            "reads_stages": ["a"], "call": {"type": "tracker_action", "key": "local_flow.run", "params": {"flow": "run.worktrees.prepare", "repository": {"fill": "{a.repo}"}}}
            """;
        await CellAsync(
            SampleSubFlows.File("adr", Flow("", S("a"))),
            SampleSubFlows.File("plan", Flow("", S("a", """ "output": {"local": {"repo": {"max_chars": 100}}} """), S("b", named, "bookkeeping"))),
            SampleSubFlows.File("research", Flow("", S("list"), Sub("run", "sample-child", Plain + """, "for_each": {"from_stage": "list", "max": 8} """))),
            SampleSubFlows.File("sample-child", Flow("", S("prepare", prepare, "bookkeeping"))));
        var all = await CatalogAsync();
        all.Keys.Should().Equal("adr", "plan", "research");
        all["plan"].DeliversChanges.Should().BeFalse("a checkout delivers nothing");
        (await CatalogAsync(capabilities: AllCapabilities.Where(c => c != "local_flows").ToArray())).Keys.Should().Equal("adr");
    }

    [Test]
    public async Task Each_pool_lists_its_own_flows()
    {
        var flows = new[] { SampleSubFlows.File("plan", Flow("", S("a"))), SampleSubFlows.File("release", Flow("", S("a")), change: SampleSubFlows.SaasOnly) }
            .Append(SampleFlowCell.Flow(DesktopRequirementsPolicy.WorkflowId)).ToArray();
        await CellAsync(flows);
        (await CatalogAsync()).Keys.Should().Equal("plan", "release");
        await _cell.DisposeAsync();

        _pool = CellPool.Desktop;
        await CellAsync(flows);
        (await CatalogAsync()).Keys.Should().Equal("desktop-requirements", "plan");
        (await CatalogAsync(protocol: "v1")).Keys.Should().Equal(new[] { "plan" }, "desktop-requirements needs v2");
        (await CatalogAsync(protocol: null)).Keys.Should().Equal("plan");
    }

    [Test]
    public async Task Every_coded_flow_says_whether_it_delivers()
    {
        _pool = CellPool.Desktop;
        await CellAsync(SampleFlowCell.Flows.ToArray());
        foreach (var protocol in new[] { "v2", "v3" })
        {
            var listed = await CatalogAsync(protocol);
            listed.ToDictionary(w => w.Key, w => w.Value.DeliversChanges).Should().BeEquivalentTo(new Dictionary<string, bool>
            {
                ["desktop-coding"] = true, ["desktop-debug"] = true, ["desktop-issue-cycle"] = true, ["desktop-requirements"] = false,
                ["desktop-triage"] = false, ["git-commit-push"] = true, ["repo-hygiene"] = true,
            });
            listed.Keys.Should().BeEquivalentTo(ElsaBrainCellBridgeService.RootWorkflows.Keys, "a new coded flow must say it too");
            listed.Values.Should().OnlyContain(w => w.Roles.Count > 0 && w.Roles.Distinct().Count() == w.Roles.Count);
            listed["desktop-triage"].Roles.Should().Equal(protocol == "v3"
                ? new[] { BrainRole.Orchestrator, BrainRole.Developer, BrainRole.ProductOwner, BrainRole.Tester, BrainRole.Pentester, BrainRole.Devops }
                : new[] { BrainRole.Orchestrator, BrainRole.Planner, BrainRole.Reviewer });
        }
    }

    [Test]
    public async Task Only_the_answer_to_a_start_says_it_also_when_it_is_sent_again()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("a"), S("send", Push, "bookkeeping"))));
        var first = (await StartAsync("plan", "v3", AllCapabilities, "run-1")).Value!;
        var again = (await StartAsync("plan", "v3", AllCapabilities, "run-1")).Value!;
        again.ElsaInstanceId.Should().Be(first.ElsaInstanceId);
        BrainCellWire.Serialize(first).Should().Contain("\"delivers_changes\":true");
        again.DeliversChanges.Should().BeTrue();
        BrainCellWire.Serialize(await _cell.NextAsync(first, "a", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer }))
            .Should().NotContain("delivers_changes");
    }

    [Test]
    public async Task Without_flows_it_answers_as_a_start_does()
    {
        await CellAsync(Leaf());
        var state = _cell.Services.GetRequiredService<BrainFlowStoreState>();
        state.Activate(state.Active! with { Files = Array.Empty<BrainFlowFile>() });
        var start = await StartAsync("plan", "v3", AllCapabilities);
        (start.StatusCode, start.Error).Should().Be((503, "flow_unavailable"));
        var catalog = await _cell.Bridge(b => b.CatalogAsync(new InternalCellCatalogRequest { Caller = Caller(_pool) }, default));
        (catalog.StatusCode, catalog.Error).Should().Be((503, "flow_unavailable"));
    }

    [Test]
    public async Task Without_flows_the_answer_does_not_say_why()
    {
        await CellAsync(Leaf());
        var state = _cell.Services.GetRequiredService<BrainFlowStoreState>();
        state.Activate(state.Active! with { Files = Array.Empty<BrainFlowFile>() });
        state.Record(DateTimeOffset.UtcNow, BrainFlowReasons.CellError);
        var http = new DefaultHttpContext { RequestServices = _cell.Services };
        http.Items[BrainCellAuthFilter.BodyItem] = System.Text.Encoding.UTF8.GetBytes(BrainCellWire.Serialize(new InternalCellCatalogRequest { Caller = Caller(_pool) }));
        http.Items[BrainCellAuthFilter.TenantItem] = Caller(_pool).TenantId;
        http.Response.Body = new MemoryStream();
        using var scope = _cell.Services.CreateScope();
        await (await BrainCellEndpoints.Catalog(http, scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>(),
            _cell.Services.GetRequiredService<BrainCellOptions>(), default)).ExecuteAsync(http);
        http.Response.Body.Position = 0;
        (http.Response.StatusCode, await new StreamReader(http.Response.Body).ReadToEndAsync())
            .Should().Be((503, "{\"error\":\"flow_unavailable\"}"));
    }

    [Test]
    public async Task A_second_call_reads_no_flow_again_and_the_queries_do_not_grow_with_the_flows()
    {
        var queries = 0;
        async Task<string> ListAsync()
        {
            queries = 0;
            var answer = await _cell.Bridge(b => b.CatalogAsync(new InternalCellCatalogRequest
            {
                Caller = Caller(_pool), ProtocolVersion = "v3", Capabilities = AllCapabilities.ToList(),
            }, default));
            queries.Should().Be(1);
            return BrainCellWire.Serialize(answer.Value);
        }

        _pool = CellPool.Desktop;
        var many = SampleFlowCell.Flows.Concat(new[]
        {
            SampleSubFlows.File("plan", Flow("", S("first"), Sub("run", "sample-mid", Plain))),
            SampleSubFlows.File("research", Flow("", S("list"), Sub("parts", "sample-child", """
                "for_each": {"from_stage": "list", "max": 2}, "routes": {"completed": "next", "escalated": "escalate", "halted": "halt"}
                """))),
            SampleSubFlows.File("sample-mid", Flow("", S("first"), Sub("run", "sample-child", Plain))),
            Leaf(),
        }).ToArray();
        foreach (var flows in new[] { new[] { SampleSubFlows.File("plan", Flow("", S("a"))) }, many })
        {
            if (_cell is not null) await _cell.DisposeAsync();
            _cell = await BuildCellAsync(_pool, flows, change: services => BrainFlowStoreTests.Intercept<IWorkflowDefinitionStore>(services, (_, _, next) =>
            {
                queries++;
                return next();
            }));
            var first = await ListAsync();
            first.Should().Contain("\"plan\"");
            // The same hashes on files nobody can read: reading one again would fail or change the answer.
            var state = _cell.Services.GetRequiredService<BrainFlowStoreState>();
            state.Activate(state.Active! with { Files = state.Active!.Files.Select(f => f with { Json = "not JSON", CatalogSpecJson = null }).ToList() });
            (await ListAsync()).Should().Be(first);
        }
    }

    // ── one stage ───────────────────────────────────────────────────────

    [TestCase("", "work", false)]
    [TestCase(""" "allowed_tools": ["read", "edit", "write"] """, "work", false, TestName = "Edits in the worktree do not count")]
    [TestCase(""" "allowed_tools": ["read", "git_read", "forge_read", "tracker_read", "web_fetch", "web_search"] """, "work", false, TestName = "Reading history, the code host, the tracker or the web does not count")]
    [TestCase(""" "allowed_tools": ["read", "bash"] """, "work", false, TestName = "A shell by itself does not count")]
    [TestCase(""" "allowed_tools": ["git_read", "git_commit"] """, "work", true, TestName = "A git commit tool counts")]
    [TestCase(""" "allowed_tools": ["git_merge_local"] """, "work", true, TestName = "A local merge tool counts")]
    [TestCase(""" "allowed_tools": ["git_history_rewrite"] """, "work", true, TestName = "A history rewrite tool counts")]
    [TestCase(""" "allowed_tools": ["something-new"] """, "work", true, TestName = "An unknown tool counts")]
    [TestCase(""" "after": [{"type": "verify_gate", "checks": ["tests"]}] """, "work", false, TestName = "A check does not count")]
    [TestCase(""" "after": [{"type": "git_action", "key": "commit"}] """, "work", true, TestName = "A commit counts")]
    [TestCase(""" "call": {"type": "project_probe", "key": "agent_instructions"} """, "bookkeeping", false, TestName = "A probe does not count")]
    [TestCase(""" "call": {"type": "git_action", "key": "merge"} """, "bookkeeping", true, TestName = "A merge counts")]
    [TestCase(""" "reads_stages": ["first"], "call": {"type": "tracker_action", "key": "git.release.publish", "params": {"items": {"from": "first.items"}}} """, "bookkeeping", true, TestName = "Publishing a release counts")]
    [TestCase(""" "call": {"type": "tracker_action", "key": "triage.mark"} """, "bookkeeping", false, TestName = "A tracker change does not count")]
    [TestCase(""" "action_key": "tracker.doc.publish" """, "bookkeeping", false, TestName = "A document action outside the repository does not count")]
    [TestCase(""" "action_key": "deploy.production" """, "bookkeeping", false, TestName = "A deploy action outside the repository does not count")]
    [TestCase(""" "action_key": "message.send.team" """, "bookkeeping", false, TestName = "A message action outside the repository does not count")]
    [TestCase(""" "action_key": "secret.rotate" """, "bookkeeping", false, TestName = "A secret action outside the repository does not count")]
    [TestCase(""" "action_key": "git.push" """, "bookkeeping", true, TestName = "A push action key counts")]
    [TestCase(""" "action_key": "forge.pr.create" """, "bookkeeping", true, TestName = "Opening a pull request counts")]
    [TestCase(""" "action_key": "sample.act" """, "bookkeeping", true, TestName = "An unknown action key counts")]
    [TestCase(""" "human_approval_action": "deploy.production" """, "work", false, TestName = "Approving a deploy does not count")]
    [TestCase(""" "human_approval_action": "infra.apply" """, "work", false, TestName = "Approving an infrastructure change does not count")]
    [TestCase(""" "human_approval_action": "db.migrate.production" """, "work", false, TestName = "Approving a database migration does not count")]
    [TestCase(""" "human_approval_action": "git.history.rewrite" """, "work", true, TestName = "Approving a history rewrite on a non-gate stage counts")]
    [TestCase(""" "human_approval_action": "sample.act" """, "work", true, TestName = "An unknown approval action on a non-gate stage counts")]
    [TestCase(""" "human_approval_action": "forge.pr.merge.default" """, "gate", false, TestName = "A gate only asks even for a landing action")]
    [TestCase(""" "human_approval_action": "sample.act" """, "gate", false, TestName = "A gate only asks")]
    public void What_a_stage_changes(string fields, string kind, bool delivers)
    {
        var file = SampleSubFlows.File("sample", Flow("", S("first"), S("a", fields, kind)));
        var facts = new BrainFlowFacts(file);
        facts.Spec.Should().NotBeNull("test fixture must be a valid spec");
        facts.DeliversChanges.Should().Be(delivers);
    }

    [Test]
    public void A_flow_nobody_can_read_counts_as_one_that_delivers()
    {
        new BrainFlowFacts(SampleSubFlows.File("sample", Flow("", S("a")), change: d =>
        {
            d["customProperties"]!.AsObject().Remove("tamma:catalogSpec");
            d["root"]!["activities"]!.AsArray().Clear();
        })).DeliversChanges.Should().BeTrue();
        new BrainFlowFacts(SampleFlowCell.Flow(DesktopCyclePolicy.ChildWorkflowId)).DeliversChanges.Should().BeTrue();
    }
}
