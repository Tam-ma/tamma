using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.Activities.Tests.BrainCell.BrainCellCallTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.CatalogRun;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Calls that work on a list from an earlier stage's reply (<c>items</c>), and the worktree calls, engine 14.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellDataCallTests
{
    private static readonly string[] ItemKeys =
    {
        "tracker.issue.create", "tracker.issue.comment", "tracker.issue.label", "tracker.doc.publish",
        "forge.pr.comment", "forge.pr.review.comment", "git.branch.delete.local", "git.release.publish",
    };
    private static readonly string[] PlainKeys = { "worktree.create", "worktree.remove.clean" };

    private const string Reads = """ "reads_stages": ["draft"] """;
    private const string FromDraft = """{"from": "draft.issues"}""";

    private static string Entry(string key, string? items) => $"\"type\": \"tracker_action\", \"key\": \"{key}\"{(items is null ? "" : $", \"params\": {{\"items\": {items}}}")}";
    private static string Data(string id, string? items = FromDraft, string fields = Reads, string key = "tracker.issue.create") => Call(id, Entry(key, items), fields);
    private static string For(string key) => PlainKeys.Contains(key) ? Data("b", null, "", key) : Data("b", key: key);

    /// <summary>With retries to spend, so that only the rule for calls can keep it from being made again.</summary>
    private static string WithRetries(string key) => PlainKeys.Contains(key)
        ? Data("b", null, """ "max_retries": 3 """, key) : Data("b", fields: Reads + """, "max_retries": 3 """, key: key);

    private static CatalogFlowState AtCall(params string[] stages) => Send(Begin(null, "", stages));
    private static CatalogFlowState Report(CatalogFlowState s, ActionOutcome? outcome, ReceiptStatus status = ReceiptStatus.Succeeded)
        => Send(s, status, action: outcome, role: null);

    // ── the wire ────────────────────────────────────────────────────────

    [TestCaseSource(nameof(ItemKeys))]
    public void The_client_gets_where_the_list_is(string key)
    {
        Accepted("", S("draft"), For(key));
        var step = CatalogFlowPolicy.StepFor(AtCall(S("draft"), WithRetries(key)));
        BrainCellWire.Serialize(step.ExactCalls.Should().ContainSingle().Subject).Should().Be(
            $$$$"""{"type":"tracker_action","action":"{{{{key}}}}","params":{"items":{"from":"draft.issues"}}}""");
        step.ReadsStages.Should().Equal("draft");
        step.MaxRetries.Should().Be(0, "a second try could do it twice");
    }

    [TestCaseSource(nameof(PlainKeys))]
    public void A_worktree_call_has_no_params(string key)
    {
        Accepted("", S("draft"), For(key));
        BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(AtCall(S("draft"), For(key))).ExactCalls.Single())
            .Should().Be($$"""{"type":"tracker_action","action":"{{key}}"}""");
        Refused("has no param", "", S("draft"), Data("b", key: key));
    }

    [Test]
    public void It_can_come_after_a_models_turn()
        => Accepted("", S("draft"), After("b", $"{{{Entry("tracker.issue.create", FromDraft)}}}, {{{Entry("worktree.create", null)}}}", Reads));

    // ── the rules of a call ─────────────────────────────────────────────

    [Test]
    public void Only_a_done_call_counts_and_it_is_never_made_twice([ValueSource(nameof(ItemKeys))] string key) => OnlyDoneCounts(key);

    [Test]
    public void Only_a_done_worktree_call_counts([ValueSource(nameof(PlainKeys))] string key) => OnlyDoneCounts(key);

    private static void OnlyDoneCounts(string key)
    {
        var call = new CatalogCall { Type = "tracker_action", Key = key };
        (call.Changes, call.Delivers).Should().Be((true, false));

        var at = AtCall(S("draft"), WithRetries(key), S("next"));
        at.CurrentStage!.MaxRetries.Should().Be(3);
        CatalogFlowPolicy.StepFor(at).MaxRetries.Should().Be(0);
        Report(at, ActionOutcome.Done).CurrentStageId.Should().Be("next");
        Ended(Report(at, null), DesktopDirectiveKinds.Escalate, "missing_action_done");
        Ended(Report(at, null, ReceiptStatus.Failed), DesktopDirectiveKinds.Escalate, "stage_failed");
        Ended(Stored(CatalogFlowPolicy.Advance(at, WaitForDesktopStepActivity.OutcomeSucceeded, null)), DesktopDirectiveKinds.Escalate, "invalid_receipt");
        Ended(Report(at, ActionOutcome.Denied), DesktopDirectiveKinds.Escalate, "blocked");
        Answer(Report(at, ActionOutcome.NeedsApproval), "approve").CurrentStageId.Should().Be("b");
        // What a client that does not know the key answers: a person decides.
        Report(at, null, ReceiptStatus.Blocked).PendingAsk!.ReasonCode.Should().Be("blocked");
    }

    // ── the checker ─────────────────────────────────────────────────────

    [TestCase("""{"from": "draft"}""")]
    [TestCase("""{"from": ".issues"}""")]
    [TestCase("""{"from": "draft."}""")]
    [TestCase("""{"from": "draft.Issues list"}""")]
    [TestCase("""{"from": ""}""")]
    [TestCase("""{"from": 1}""")]
    [TestCase("""{"from": "draft.issues", "max": 3}""")]
    [TestCase("{}")]
    [TestCase("""{"fill": "{draft.issues}"}""")]
    [TestCase(""" "draft.issues" """)]
    [TestCase("""[{"title": "x", "body": "y"}]""")]
    [TestCase("true")]
    [TestCase("null")]
    public void Anything_but_a_stage_and_a_field_is_refused(string items)
        => Refused("param 'items' of tracker.issue.create is {\"from\": \"stage.field\"}", "", S("draft"), Data("b", items));

    [Test]
    public void The_items_are_needed_and_nothing_else_is_known()
    {
        Refused("needs param 'items'", "", S("draft"), Data("b", null));
        Refused("has no param", "", S("draft"), Call("b", $"\"type\": \"tracker_action\", \"key\": \"tracker.issue.create\", \"params\": {{\"items\": {FromDraft}, \"title\": \"x\"}}", Reads));
        Refused("is not in the activity catalog", "", S("draft"), Data("b", key: "tracker.issue.delete"));
        Refused("is not in the activity catalog", "", S("draft"), Call("b", """ "type": "git_action", "key": "worktree.create" """));
    }

    [Test]
    public void The_stage_must_be_one_it_reads_and_that_always_has_a_reply()
    {
        const string notRead = "names a stage that is not in reads_stages";
        Refused(notRead, "", S("draft"), Data("b", fields: ""));
        Refused(notRead, "", S("draft"), S("other"), Data("b", """{"from": "other.issues"}"""));
        Refused(notRead, "", S("draft"), Data("b", """{"from": "b.issues"}"""));
        Refused("must not name the stage itself", "", S("draft"), Data("b", """{"from": "b.issues"}""", """ "reads_stages": ["b"] """));
        Refused("names a gate, which has no list", "", S("draft", """ "output": {"local": {"questions": {"max_items": 5}}} """),
            Gate("ask", """ "questions_from": {"stage": "draft", "field": "questions"}, "reads_stages": ["draft"] """),
            Data("b", """{"from": "ask.issues"}""", """ "reads_stages": ["ask"] """));
        const string inputs = """ "inputs": {"size": {"values": ["small", "large"]}} """;
        Refused("can be skipped on the way here", inputs, S("a"), S("draft", """ "when": [{"input": "size", "in": ["large"]}] """), Data("b"));
    }

    [Test]
    public void An_empty_list_is_for_the_flow_to_route_around()
    {
        var draft = S("draft", """ "result": ["some", "none"], "routes": {"some": "next", "none": {"goto": "end"}} """);
        Accepted("", draft, Data("b"), S("end"));
        Send(Begin(null, "", draft, Data("b"), S("end")), result: "none").CurrentStageId.Should().Be("end");
    }

    // ── versions ────────────────────────────────────────────────────────

    private static IReadOnlyList<BrainFlowProblem> ProblemsAt(int engine, params string[] stages)
    {
        var file = SampleSubFlows.File("sample", Flow("", stages), change: d => d["requires"]!["engine"] = $">={engine}");
        return BrainFlowValidator.Read(file.Json, file.Path, BrainFlowLoader.PrivateServices()).Problems;
    }

    [Test]
    public void Only_a_flow_with_these_keys_needs_engine_14()
    {
        foreach (var key in ItemKeys.Concat(PlainKeys))
            CatalogFlowPolicy.RequiredEngine(Flow("", S("draft"), For(key))).Should().Be(key == "git.release.publish" ? 16 : 14, key);
        CatalogFlowPolicy.RequiredEngine(Flow("", S("a"), After("b", $"{{{Entry("worktree.create", null)}}}"))).Should().Be(14);
        ProblemsAt(14, S("draft"), Data("b")).Should().BeEmpty();
        ProblemsAt(13, S("draft"), Data("b")).Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);
    }

    [Test]
    public void From_engine_14_on_action_key_is_refused_and_older_versions_keep_it()
    {
        var old = S("close", """ "action_key": "close" """, "bookkeeping");
        ProblemsAt(13, S("draft"), old).Should().BeEmpty();
        ProblemsAt(14, S("draft"), old).Should().ContainSingle().Which.Detail.Should().Be("stage 'close': action_key is not allowed from engine 14 on; use call");
        ProblemsAt(14, S("draft"), Data("b"), old).Should().ContainSingle(p => p.Detail.Contains("action_key"));

        // It sends and passes as before.
        var s = AtCall(S("draft"), old, S("next"));
        BrainCellWire.Serialize(CatalogFlowPolicy.StepFor(s).ExactCalls.Single()).Should().Be("""{"type":"tracker_action","action":"close"}""");
        Report(s, null).CurrentStageId.Should().Be("next");
    }

    [Test]
    public void The_readme_example_is_a_valid_flow()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (!File.Exists(Path.Combine(dir!.FullName, "flows", "brain", "README.md"))) dir = dir.Parent;
        var spec = File.ReadAllText(Path.Combine(dir.FullName, "flows", "brain", "README.md")).Split("## Calls on an earlier stage's list")[1].Split("```json")[1].Split("```")[0];
        CatalogFlowPolicy.ValidateSpec(spec).Should().BeEmpty();
        CatalogFlowPolicy.RequiredEngine(spec).Should().Be(14);
    }

    // ── the keys that got their own type (engine 21) ────────────────────

    /// <summary>The key, its type from engine 21 on, and how the client gets it.</summary>
    private static readonly object[][] Moved =
    {
        new object[] { "git.branch.delete.local", "git_action", "action_key", "git_branch_delete_local" },
        new object[] { "forge.pr.comment", "forge_action", "action", "forge_pr_comment" },
        new object[] { "forge.pr.review.comment", "forge_action", "action", "forge_pr_review_comment" },
    };

    private static string As(string type, string key, string fields = Reads) => Call("b", Entry(key, FromDraft).Replace("tracker_action", type), fields);

    [TestCaseSource(nameof(Moved))]
    public void A_moved_key_has_the_same_rules_under_its_new_type(string key, string type, string field, string capability)
    {
        var stage = As(type, key, Reads + """, "max_retries": 3 """);
        Accepted("", S("draft"), stage);
        var at = AtCall(S("draft"), stage, S("next"));
        var sent = CatalogFlowPolicy.StepFor(at).ExactCalls.Single();
        var wire = $$$$"""{"type":"{{{{type}}}}","{{{{field}}}}":"{{{{key}}}}","params":{"items":{"from":"draft.issues"}}}""";
        BrainCellWire.Serialize(sent).Should().Be(wire);
        ExactCall.SameAs(BrainCellWire.Deserialize<ExactCall>(wire), sent).Should().BeTrue();
        ExactCall.SameAs(BrainCellWire.Deserialize<ExactCall>(wire.Replace("draft.issues", "draft.others")), sent).Should().BeFalse();
        CatalogFlowPolicy.StepFor(at).MaxRetries.Should().Be(0);
        Report(at, ActionOutcome.Done).CurrentStageId.Should().Be("next");
        Ended(Report(at, null), DesktopDirectiveKinds.Escalate, "missing_action_done");
        Refused("needs param 'items'", "", S("draft"), Call("b", $"\"type\": \"{type}\", \"key\": \"{key}\"", Reads));
        Refused("is not in the activity catalog", "", S("draft"), As(type == "git_action" ? "forge_action" : "git_action", key));
    }

    [TestCaseSource(nameof(Moved))]
    public void The_new_type_needs_engine_21_and_the_old_one_is_for_older_versions(string key, string type, string field, string capability)
    {
        CatalogFlowPolicy.RequiredEngine(Flow("", S("draft"), As(type, key))).Should().Be(21);
        ProblemsAt(21, S("draft"), As(type, key)).Should().BeEmpty();
        ProblemsAt(20, S("draft"), As(type, key)).Should().ContainSingle(p => p.Rule == BrainFlowValidator.EngineTooLow);

        ProblemsAt(20, S("draft"), Data("b", key: key)).Should().BeEmpty();
        var why = $"stage 'b': {key} is a {type} from engine 21 on, not a tracker_action";
        ProblemsAt(21, S("draft"), Data("b", key: key)).Should().ContainSingle().Which.Detail.Should().Be(why);
        ProblemsAt(21, S("draft"), After("b", $"{{{Entry(key, FromDraft)}}}", Reads)).Should().ContainSingle().Which.Detail.Should().Be(why);
    }

    [TestCaseSource(nameof(Moved))]
    public async Task Each_new_call_has_a_capability_of_its_own(string key, string type, string field, string capability)
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("draft"), As(type, key))),
        });
        static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));
        var others = Moved.Select(m => (string)m[3]).Where(c => c != capability).Concat(new[] { "calls_and_fill", "data_calls" }).ToArray();
        NeedsUpdate(await StartAsync("run-1", others));
        NeedsUpdate(await StartAsync("run-1", "calls_and_fill", capability));
        (await StartAsync("run-1", "calls_and_fill", "data_calls", capability)).Ok.Should().BeTrue();
        NeedsUpdate(await StartAsync("run-1", others));
    }

    [TestCaseSource(nameof(Moved))]
    public void The_catalog_says_where_a_key_went(string key, string type, string field, string capability)
    {
        var calls = BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices())["calls"]!.AsArray().ToDictionary(c => c!["type"]!.GetValue<string>(), c => c!["keys"]?.AsArray());
        JsonObject Of(string t) => calls[t]!.Single(k => k!["key"]!.GetValue<string>() == key)!.AsObject();
        Of("tracker_action")["moved_to"]!.ToJsonString().Should().Be($$"""{"type":"{{type}}","engine":21}""");
        (Of(type)["since_engine"]!.GetValue<int>(), Of(type)["capability"]!.GetValue<string>()).Should().Be((21, capability));
        JsonNode.DeepEquals(Of(type)["params"], Of("tracker_action")["params"]).Should().BeTrue();
        Of("tracker_action").ContainsKey("capability").Should().BeFalse();
    }

    // ── the activity catalog ────────────────────────────────────────────

    [Test]
    public void The_catalog_lists_the_fields_of_an_item()
    {
        var keys = BrainActivityCatalog.Build(BrainFlowLoader.PrivateServices())["calls"]!.AsArray()
            .Single(c => c!["type"]!.GetValue<string>() == "tracker_action")!["keys"]!.AsArray().ToDictionary(k => k!["key"]!.GetValue<string>(), k => k!.AsObject());
        foreach (var key in ItemKeys.Concat(PlainKeys))
        {
            (keys[key]["since_engine"]!.GetValue<int>(), keys[key]["changes_something"]!.GetValue<bool>(), keys[key]["delivers"]!.GetValue<bool>())
                .Should().Be((key == "git.release.publish" ? 16 : 14, true, false), key);
        }
        foreach (var key in PlainKeys) keys[key]["params"]!.AsObject().Should().BeEmpty();

        keys["tracker.issue.create"]["params"]!.ToJsonString().Should().Be(
            """{"items":{"type":"data","required":true,"fill":false,"min_items":1,"max_items":50,"item":{"assignees":{"type":"text_list","required":false},"blocked_by":{"type":"id_list","required":false},"body":{"type":"text","required":true,"max_chars":20000},"labels":{"type":"text_list","required":false},"parent":{"type":"id","required":false},"ref":{"type":"id","required":false},"title":{"type":"text","required":true,"max_chars":200}}}}""");

        // As in the README: a name with ? is optional.
        string Fields(string key) => Names(keys[key]["params"]!["items"]!["item"]!.AsObject());
        Fields("tracker.issue.comment").Should().Be("body, issue");
        Fields("tracker.issue.label").Should().Be("add?, issue, remove?");
        Fields("tracker.doc.publish").Should().Be("file, title");
        Fields("forge.pr.comment").Should().Be("body, pr?, reply_to?");
        Fields("forge.pr.review.comment").Should().Be("body, comments?, pr?, verdict");
        Fields("git.branch.delete.local").Should().Be("branch");
        Fields("git.release.publish").Should().Be("commit, notes?, tag, title?");
        keys["git.release.publish"]["params"]!["items"]!["item"]!["commit"]!["pattern"]!.GetValue<string>().Should().Be("^[0-9a-f]{40}$");
        var review = keys["forge.pr.review.comment"]["params"]!["items"]!["item"]!;
        review["verdict"]!["values"]!.AsArray().Select(v => v!.GetValue<string>()).Should().Equal("approve", "request_changes", "comment");
        Names(review["comments"]!["item"]!.AsObject()).Should().Be("body, line, path");

        static string Names(JsonObject fields) => string.Join(", ", fields.Select(f => f.Key + (f.Value!["required"]!.GetValue<bool>() ? "" : "?")));
    }

    // ── an older client ─────────────────────────────────────────────────

    private TestCell? _cell;

    [TearDown]
    public async Task TearDown()
    {
        if (_cell is not null) await _cell.DisposeAsync();
        _cell = null;
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> StartAsync(string runId, params string[] capabilities)
    {
        var r = StartRequest("plan", CellPool.Saas);
        r.Capabilities!.AddRange(capabilities);
        return _cell!.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = r.Caller, WorkflowId = r.WorkflowId, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities, RunContext = r.RunContext,
        }, default));
    }

    [TestCase("tracker.issue.create")]
    [TestCase("worktree.create")]
    public async Task A_client_without_data_calls_starts_no_run(string key)
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", S("draft"), For(key))) });
        await OnlyWithDataCallsAsync();
    }

    [Test]
    public async Task A_child_with_such_a_call_counts_too()
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-mid"))),
            SampleSubFlows.File("sample-mid", Flow("", S("look"), SampleSubFlows.Sub("run", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("draft"), Data("b"))),
        });
        await OnlyWithDataCallsAsync();
    }

    private async Task OnlyWithDataCallsAsync()
    {
        static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));
        NeedsUpdate(await StartAsync("run-1", "calls_and_fill"));
        (await StartAsync("run-1", "calls_and_fill", "data_calls")).Ok.Should().BeTrue();
        NeedsUpdate(await StartAsync("run-1", "calls_and_fill"));
    }

    [Test]
    public async Task A_client_that_cannot_publish_a_release_starts_no_run_that_does_also_in_a_child([Values] bool inChild)
    {
        var release = Flow("", S("draft"), Data("b", key: "git.release.publish"));
        CatalogFlowPolicy.RequiredEngine(release).Should().Be(16);
        _cell = await BuildCellAsync(CellPool.Saas, inChild
            ? new[] { SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-child"))), SampleSubFlows.File("sample-child", release) }
            : new[] { SampleSubFlows.File("plan", release) });

        static void NeedsUpdate(BrainCellResult<InternalCellDirectiveResponse> res) => (res.StatusCode, res.Error).Should().Be((422, "client_update_required"));
        NeedsUpdate(await StartAsync("run-1", "calls_and_fill", "data_calls"));
        NeedsUpdate(await StartAsync("run-1", "calls_and_fill", "release_publish"));
        (await StartAsync("run-1", "calls_and_fill", "data_calls", "release_publish")).Ok.Should().BeTrue();
        NeedsUpdate(await StartAsync("run-1", "calls_and_fill", "data_calls"));
    }

    [Test]
    public async Task A_flow_with_the_older_calls_asks_nothing_new_of_a_client()
    {
        _cell = await BuildCellAsync(CellPool.Saas, new[] { SampleSubFlows.File("plan", Flow("", S("draft"), Git("b", "commit"))) });
        (await StartAsync("run-1", "calls_and_fill")).Ok.Should().BeTrue();
    }
}
