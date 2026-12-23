using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using static Tamma.FlowRunner.Tests.Runner;

namespace Tamma.FlowRunner.Tests;

/// <summary>
/// End-to-end <c>Tamma.FlowRunner</c> dry-run verification for declarative catalog flows across
/// <c>Both</c> and <c>Saas</c>-only pools, including AI role turns, skill attachment,
/// <c>review_vote</c> revise loops, and human approval gates.
/// </summary>
[TestFixture]
public class CatalogFlowRunnerTests
{
    private string _tmp = null!;

    [SetUp]
    public void SetUp()
    {
        _tmp = Path.Combine(TestContext.CurrentContext.WorkDirectory, "catalog-runner-tmp", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tmp);
    }

    [TearDown]
    public void TearDown()
    {
        if (Directory.Exists(_tmp)) Directory.Delete(_tmp, recursive: true);
    }

    [Test]
    public async Task Dry_run_completes_a_Both_pool_declarative_catalog_flow_with_skills_and_review_vote()
    {
        var spec = new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "draft",
                    Title = "Draft plan",
                    Role = "architect",
                    Skill = "plan-authoring",
                    Kind = CatalogStageKinds.Work,
                    AllowedTools = new() { "read", "grep", "glob" },
                    ProofKind = CatalogProofKinds.Document,
                },
                new()
                {
                    StageId = "review",
                    Title = "Review plan",
                    Role = "reviewer",
                    Skill = "plan-review",
                    Kind = CatalogStageKinds.ReviewVote,
                    OnReviseStage = "draft",
                },
            },
        };

        var file = WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec);
        var (code, output, err) = await RunAsync("dry-run", "--definition", file);
        code.Should().Be(0, err + output);
        err.Should().BeEmpty();

        var events = Lines(output);
        events.Last()["status"]!.GetValue<string>().Should().Be("finished");
        events.Last()["detail"]!.GetValue<string>().Should().Be("complete");

        var replies = events.Where(e => e["type"]!.GetValue<string>() == "client.reply").ToList();
        replies.Select(r => r["stage_id"]!.GetValue<string>()).Should().Equal("draft", "review");
        replies[0]["receipt"]!["executed_role"]!.GetValue<string>().Should().Be("architect");
        replies[1]["receipt"]!["executed_role"]!.GetValue<string>().Should().Be("reviewer");
        replies[1]["receipt"]!["review_approved"]!.GetValue<bool>().Should().BeTrue();
    }

    [Test]
    public async Task Dry_run_completes_a_Saas_only_declarative_catalog_flow_with_revise_loop_and_human_approval_gate()
    {
        var spec = new CatalogFlowSpec
        {
            Stages = new()
            {
                new()
                {
                    StageId = "prepare",
                    Title = "Prepare release",
                    Role = "orchestrator",
                    Kind = CatalogStageKinds.Bookkeeping,
                    ProofKind = CatalogProofKinds.ActionDone,
                },
                new()
                {
                    StageId = "build",
                    Title = "Build release",
                    Role = "devops",
                    Skill = "release-build",
                    Kind = CatalogStageKinds.Work,
                    ProofKind = CatalogProofKinds.TestsPassed,
                },
                new()
                {
                    StageId = "review",
                    Title = "Release review vote",
                    Role = "product_owner",
                    Kind = CatalogStageKinds.ReviewVote,
                    OnReviseStage = "build",
                },
                new()
                {
                    StageId = "publish",
                    Title = "Publish release",
                    Role = "devops",
                    Kind = CatalogStageKinds.Work,
                    ProofKind = CatalogProofKinds.Document,
                    HumanApprovalAction = "release.publish",
                },
            },
        };

        var file = WriteFlow("release", "Release", new[] { "saas" }, spec);

        // First: trigger a revise loop on review, then approve the human gate -> complete.
        var reviseStubs = Path.Combine(_tmp, "revise.json");
        await File.WriteAllTextAsync(reviseStubs, """{"steps":{"review":[{"receipt":{"review_approved":false}}]}}""");

        var (code, output, err) = await RunAsync("dry-run", "--definition", file, "--stubs", reviseStubs);
        code.Should().Be(0, err + output);
        err.Should().BeEmpty();

        var events = Lines(output);
        events.Last()["status"]!.GetValue<string>().Should().Be("finished");
        events.Last()["detail"]!.GetValue<string>().Should().Be("complete");

        var replies = events.Where(e => e["type"]!.GetValue<string>() == "client.reply").ToList();
        replies.Select(r => $"{r["kind"]!.GetValue<string>()}:{r["stage_id"]!.GetValue<string>()}")
            .Should().Equal(
                "receipt:prepare",
                "receipt:build",
                "receipt:review",
                "receipt:build",
                "receipt:review",
                "answer:publish",
                "receipt:publish");
        replies[0]["receipt"]!["executed_role"].Should().BeNull("bookkeeping stages omit executed_role");

        // Second: declining the human approval gate finishes cleanly as not_delivered.
        var declineStubs = Path.Combine(_tmp, "decline.json");
        await File.WriteAllTextAsync(declineStubs, """{"steps":{"publish":{"choice":"decline"}}}""");
        var (declineCode, declineOut, declineErr) = await RunAsync("dry-run", "--definition", file, "--stubs", declineStubs);
        declineCode.Should().Be(0, declineErr + declineOut);
        Lines(declineOut).Last()["detail"]!.GetValue<string>().Should().Be("not_delivered");
    }

    private static IEnumerable<string> Replies(string output) => Lines(output).Where(e => e["type"]!.GetValue<string>() == "client.reply")
        .Select(r => $"{r["kind"]!.GetValue<string>()}:{r["stage_id"]!.GetValue<string>()}");

    [Test]
    public async Task Dry_run_sends_inputs_reports_and_hashes()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "inputs": {"mode": ["short", "full"]}, "hashes": ["plan"],
              "stages": [
                { "stage_id": "draft", "title": "Draft", "role": "developer", "kind": "work", "max_retries": 0, "hash": {"lock": "plan"} },
                { "stage_id": "check", "title": "Check", "role": "developer", "kind": "work", "max_retries": 0,
                  "when": [{"input": "mode", "in": ["full"]}], "result": ["good", "poor"],
                  "output": { "report": {"verdict": {"enum": ["good", "poor"]}, "met": {"count": true}}, "result_from": "verdict",
                              "rules": [{"if": {"eq": ["met", 0]}, "result": "poor"}] },
                  "routes": {"good": "next", "poor": "escalate"} },
                { "stage_id": "work", "title": "Work", "role": "developer", "kind": "work", "max_retries": 0, "hash": {"match": "plan"} } ] }
            """)!;
        var file = WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec);

        var (code, output, err) = await RunAsync("dry-run", "--definition", file);
        code.Should().Be(0, err + output);
        Replies(output).Should().Equal("receipt:draft", "receipt:work");

        (code, output, err) = await RunAsync("dry-run", "--definition", file, "--input", "mode=full");
        code.Should().Be(0, err + output);
        Replies(output).Should().Equal("receipt:draft", "receipt:check", "receipt:work");
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("complete");

        (await RunAsync("dry-run", "--definition", file, "--input", "mode=other")).Item1.Should().NotBe(0);
        (await RunAsync("dry-run", "--definition", file, "--input", "mode")).Item1.Should().NotBe(0);
    }

    [Test]
    public async Task Dry_run_turns_labels_into_inputs()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "inputs": {"mode": {"values": ["short", "full", "deep"], "from_labels": {"*": "full", "size: s": "short", "size: xl": "deep"}}},
              "stages": [ { "stage_id": "work", "title": "Work", "role": "developer", "kind": "work" } ] }
            """)!;
        var file = WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec);

        async Task<string> ModeAsync(params string[] more)
        {
            var (code, output, err) = await RunAsync(new[] { "dry-run", "--definition", file }.Concat(more).ToArray());
            code.Should().Be(0, err + output);
            return Lines(output).First(e => e["type"]!.GetValue<string>() == "run.started")["start"]!["inputs"]!["mode"]!.GetValue<string>();
        }
        (await ModeAsync()).Should().Be("full", "no label matches");
        (await ModeAsync("--label", "other")).Should().Be("full");
        (await ModeAsync("--label", "size: xl", "--label", "size: s")).Should().Be("short", "the first entry in the file wins, not the first label");
        (await ModeAsync("--label", "size: s", "--input", "mode=deep")).Should().Be("deep");
    }

    [Test]
    public async Task Dry_run_follows_routes_and_can_be_told_the_result()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "loops": {"redo": {"max": 1}},
              "stages": [
                { "stage_id": "sort", "title": "Sort", "role": "developer", "kind": "work", "max_retries": 0, "result": ["unclear", "ready"],
                  "routes": {"unclear": {"goto": "sort", "loop": "redo", "else": "ask"}, "ready": "next"} },
                { "stage_id": "work", "title": "Work", "role": "developer", "kind": "work" },
                { "stage_id": "tidy", "title": "Tidy", "role": "developer", "kind": "work", "finally": true } ] }
            """)!;
        var file = WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec);

        var (code, output, err) = await RunAsync("dry-run", "--definition", file);
        code.Should().Be(0, err + output);
        Replies(output).Should().Equal("receipt:sort", "receipt:work", "receipt:tidy");
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("complete");

        var stubs = Path.Combine(_tmp, "unclear.json");
        await File.WriteAllTextAsync(stubs, """{"steps":{"sort":{"receipt":{"result":"unclear"}}}}""");
        (code, output, err) = await RunAsync("dry-run", "--definition", file, "--stubs", stubs);
        code.Should().Be(0, err + output);
        Replies(output).Should().Equal("receipt:sort", "receipt:sort", "answer:sort", "receipt:tidy");
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("escalate:aborted_by_person");
    }

    [Test]
    public async Task Dry_run_walks_into_the_flows_a_flow_starts()
    {
        const string contract = """
            {"inputs": [{"name": "target", "meaning": "What to look at", "required": false}],
             "outputs": [{"name": "status", "meaning": "How it went", "codes": ["found"]}]}
            """;
        var step = (string id, string more) => $$"""{ "stage_id": "{{id}}", "title": "{{id}}", "role": "developer", "kind": "work"{{more}} }""";
        string Flow(string id, string stages, string? subflow = contract)
        {
            var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>($$"""{ "stages": [{{stages}}] }""")!;
            var path = WriteFlow(id, id, new[] { "desktop", "saas" }, spec);
            if (subflow is null) return path;
            var json = JsonNode.Parse(File.ReadAllText(path))!;
            json["customProperties"]!["tamma:subflow"] = JsonNode.Parse(subflow);
            File.WriteAllText(path, json.ToJsonString());
            return path;
        }
        var call = (string id, string version) => $$""", "sub_flow": {"workflow_id": "{{id}}", "version": "{{version}}"}""";
        Flow("sample-leaf", step("look", ""));
        Flow("sample-mid", step("sort", "") + "," + step("deep", call("sample-leaf", "1.0.0")));
        var file = Flow("plan", step("first", "") + "," + step("run", call("sample-mid", "^1.0.0")) + "," + step("write", ""), subflow: null);
        Directory.CreateDirectory(Path.Combine(_tmp, "subflows"));
        File.WriteAllText(Path.Combine(_tmp, "subflows", "lock.json"), """{"calls": {"brain/plan/1.0.0.json": {"sample-mid": "1.0.0"}}}""");

        var (code, output, err) = await RunAsync("dry-run", "--definition", file);
        code.Should().Be(0, err + output);
        var events = Lines(output);
        events.Last()["detail"]!.GetValue<string>().Should().Be("complete");
        events.Where(e => e["type"]!.GetValue<string>() is "client.reply" or "bridge.fan_in")
            .Select(e => e["stage_id"]!.GetValue<string>()).Should().Equal("first", "sort", "look", "deep", "run", "write");
    }

    [Test]
    public async Task Dry_run_reports_targets_and_can_be_told_how_each_ended()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [
                { "stage_id": "list", "title": "List", "role": "developer", "kind": "work" },
                { "stage_id": "each", "title": "Each", "role": "developer", "kind": "work", "allowed_tools": ["bash"],
                  "for_each": {"from_stage": "list"}, "on_fail": {"goto": "undo"} },
                { "stage_id": "undo", "title": "Undo", "role": "developer", "kind": "work", "allowed_tools": ["bash"],
                  "for_each": {"from_stage": "each"}, "only_on_fail": true } ] }
            """)!;
        var file = WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec);

        var (code, output, err) = await RunAsync("dry-run", "--definition", file);
        code.Should().Be(0, err + output);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("complete");

        var stubs = Path.Combine(_tmp, "partial.json");
        await File.WriteAllTextAsync(stubs, """
            {"steps": {"each": {"receipt": {"items": [{"id": "target-0", "status": "succeeded"}, {"id": "target-1", "status": "unknown", "reason_code": "interrupted"}]}}}}
            """);
        (code, output, err) = await RunAsync("dry-run", "--definition", file, "--stubs", stubs);
        code.Should().Be(0, err + output);
        Lines(output).Where(e => e["type"]!.GetValue<string>() == "client.reply").Select(e => e["stage_id"]!.GetValue<string>())
            .Should().Equal("list", "each", "undo");
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("escalate:failed_and_undone");
        Lines(output).Last(e => e["type"]!.GetValue<string>() == "client.reply")["receipt"]!["items"]!.AsArray()
            .Should().HaveCount(2, "the undo reports the same list");
    }

    [TestCase("", "", "list,look,look,look,check", "complete")]
    [TestCase(""", "mode": "parallel" """, "", "list,look,look,look,check", "complete")]
    // A child that fails stops the others, and the undo reports the whole list.
    [TestCase("", """ "look": [{}, {"receipt": {"status": "failed"}}], """, "list,look,look,undo", "escalate:failed_and_undone")]
    [TestCase(""", "on_error": "continue" """, """ "look": [{}, {"receipt": {"status": "failed"}}], """, "list,look,look,look,undo", "escalate:failed_and_undone")]
    public async Task Dry_run_starts_a_flow_per_target(string each, string stub, string stages, string ending)
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>($$"""
            { "stages": [
                { "stage_id": "list", "title": "List", "role": "developer", "kind": "work" },
                { "stage_id": "parts", "title": "Parts", "role": "developer", "kind": "work", "sub_flow": {"workflow_id": "sample-part", "version": "1.0.0"},
                  "for_each": {"from_stage": "list", "max": 4 {{each}} }, "on_fail": {"goto": "undo"} },
                { "stage_id": "check", "title": "Check", "role": "developer", "kind": "work" },
                { "stage_id": "undo", "title": "Undo", "role": "developer", "kind": "work", "allowed_tools": ["bash"],
                  "for_each": {"from_stage": "parts"}, "only_on_fail": true } ] }
            """)!;
        var child = WriteFlow("sample-part", "Part", new[] { "desktop", "saas" }, System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>(
            """{ "stages": [ { "stage_id": "look", "title": "Look", "role": "developer", "kind": "work", "max_retries": 0 } ] }""")!);
        var json = JsonNode.Parse(File.ReadAllText(child))!;
        json["customProperties"]!["tamma:subflow"] = JsonNode.Parse("""{"inputs": [], "outputs": [{"name": "status", "meaning": "How it went", "codes": ["found"]}]}""");
        File.WriteAllText(child, json.ToJsonString());
        var file = WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec);
        var stubs = Path.Combine(_tmp, "targets.json");
        await File.WriteAllTextAsync(stubs, $$"""{"steps": { {{stub}} "list": {"receipt": {"targets": 3} } } }""");

        var (code, output, err) = await RunAsync("dry-run", "--definition", file, "--stubs", stubs);
        code.Should().Be(0, err + output);
        string.Join(",", Lines(output).Where(e => e["type"]!.GetValue<string>() == "client.reply").Select(e => e["stage_id"]!.GetValue<string>())).Should().Be(stages);
        if (stages.EndsWith("undo", StringComparison.Ordinal))
            Lines(output).Last(e => e["type"]!.GetValue<string>() == "client.reply")["receipt"]!["items"]!.AsArray().Should().HaveCount(3);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be(ending);
    }

    [TestCase(null, 1)]
    [TestCase(3, 3)]
    public async Task A_list_a_child_flow_makes_has_as_many_targets_as_the_stub_says(int? targets, int flows)
    {
        string Write(string id, string stages, string? outputs)
        {
            var path = WriteFlow(id, id, new[] { "desktop", "saas" }, System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>($$"""{ "stages": [{{stages}}] }""")!);
            if (outputs is null) return path;
            var json = JsonNode.Parse(File.ReadAllText(path))!;
            json["customProperties"]!["tamma:subflow"] = JsonNode.Parse($$"""{"inputs": [], "outputs": [{"name": "status", "meaning": "How it went", "codes": ["found"]}{{outputs}}]}""");
            File.WriteAllText(path, json.ToJsonString());
            return path;
        }
        const string work = """ "title": "x", "role": "developer", "kind": "work", "max_retries": 0 """;
        Write("sample-lister", $$"""{ "stage_id": "find", {{work}} }""", """, {"name": "parts", "meaning": "What it found"}""");
        Write("sample-part", $$"""{ "stage_id": "look", {{work}} }""", "");
        var file = Write("plan", $$"""
            { "stage_id": "first", {{work}} },
            { "stage_id": "list", {{work}}, "sub_flow": {"workflow_id": "sample-lister", "version": "1.0.0"} },
            { "stage_id": "parts", {{work}}, "sub_flow": {"workflow_id": "sample-part", "version": "1.0.0"}, "for_each": {"from_stage": "list", "max": 4} },
            { "stage_id": "break", {{work}}, "on_fail": {"goto": "undo"} },
            { "stage_id": "undo", {{work}}, "allowed_tools": ["bash"], "for_each": {"from_stage": "parts"}, "only_on_fail": true }
            """, null);
        var stubs = Path.Combine(_tmp, "listed.json");
        var listed = targets is null ? "" : $$""", "list": {"receipt": {"targets": {{targets}} } }""";
        await File.WriteAllTextAsync(stubs, $$"""{"steps": {"break": {"receipt": {"status": "failed"} } {{listed}} } }""");

        var (code, output, err) = await RunAsync("dry-run", "--definition", file, "--stubs", stubs);
        code.Should().Be(0, err + output);
        err.Should().NotContain("never used");
        string[] Steps(string text) => Lines(text).Where(e => e["type"]!.GetValue<string>() == "client.reply").Select(e => e["stage_id"]!.GetValue<string>()).ToArray();
        Steps(output).Should().Equal(new[] { "first", "find" }.Concat(Enumerable.Repeat("look", flows)).Concat(new[] { "break", "undo" }));
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("escalate:failed_and_undone");

        // The number is in the recording, so a replay starts as many.
        var recording = Path.Combine(_tmp, "listed.jsonl");
        await File.WriteAllTextAsync(recording, output);
        var (again, replayed, replayErr) = await RunAsync("replay", "--definition", file, "--recording", recording);
        again.Should().Be(0, replayErr + replayed);
        Steps(replayed).Should().Equal(Steps(output));
    }

    [Test]
    public async Task Dry_run_answers_calls_and_leaves_every_text_unfilled()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [
                { "stage_id": "draft", "title": "Draft", "role": "developer", "kind": "work",
                  "output": {"report": {"files": {"count": true}}, "local": {"questions": {"max_items": 5}}} },
                { "stage_id": "ask", "title": "Ask", "role": "developer", "kind": "gate", "reads_stages": ["draft"],
                  "human_approval_question": {"fill": "Tidy {draft.files} files?"}, "questions_from": {"stage": "draft", "field": "questions"} },
                { "stage_id": "write", "title": "Write", "role": "developer", "kind": "work", "reads_stages": ["draft"],
                  "brief": {"fill": "Tidy {draft.files} files"},
                  "after": [{"type": "verify_gate", "checks": ["tests", "lint"]}, {"type": "git_action", "key": "commit"}] },
                { "stage_id": "send", "title": "Send", "role": "developer", "kind": "bookkeeping", "call": {"type": "git_action", "key": "push"} } ] }
            """)!;
        var file = WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec);

        var (code, output, err) = await RunAsync("dry-run", "--definition", file);
        code.Should().Be(0, err + output);
        var events = Lines(output);
        events.Last()["detail"]!.GetValue<string>().Should().Be("complete");
        events.Where(e => e["type"]!.GetValue<string>() == "client.reply").Select(e => e["stage_id"]!.GetValue<string>())
            .Should().Equal("draft", "ask", "write", "send");

        var stubs = Path.Combine(_tmp, "partial-calls.json");
        await File.WriteAllTextAsync(stubs, """
            {"steps": {"write": {"receipt": {"calls": [{"id": "call-0", "status": "done"}, {"id": "call-1", "status": "unknown"}]}}}}
            """);
        (code, output, err) = await RunAsync("dry-run", "--definition", file, "--stubs", stubs);
        code.Should().Be(0, err + output);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("escalate:calls_incomplete");
    }

    [TestCase("tracker.issue.create")]
    [TestCase("git.release.publish")]
    public async Task Dry_run_answers_a_call_on_a_stages_list(string key)
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [
                { "stage_id": "draft", "title": "Draft", "role": "developer", "kind": "work" },
                { "stage_id": "create", "title": "Create", "role": "developer", "kind": "bookkeeping", "reads_stages": ["draft"],
                  "call": {"type": "tracker_action", "key": "KEY", "params": {"items": {"from": "draft.issues"}}} } ] }
            """.Replace("KEY", key, StringComparison.Ordinal))!;
        var (code, output, err) = await RunAsync("dry-run", "--definition", WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec));
        code.Should().Be(0, err + output);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("complete");
    }

    [Test]
    public async Task Dry_run_runs_a_flow_with_a_step_that_may_only_read()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [
                { "stage_id": "look", "title": "Look", "role": "devops", "kind": "work", "allowed_tools": ["read", "bash"], "read_only": true } ] }
            """)!;
        var (code, output, err) = await RunAsync("dry-run", "--definition", WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec));
        code.Should().Be(0, err + output);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("complete");
    }

    [Test]
    public async Task Dry_run_waits_for_checks_merges_and_takes_a_preview_down()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [
                { "stage_id": "wait", "title": "Wait", "role": "developer", "kind": "bookkeeping",
                  "call": {"type": "tracker_action", "key": "forge.pr.checks.wait"},
                  "result": ["passed", "checks_failed"], "routes": {"passed": "next", "checks_failed": "escalate"} },
                { "stage_id": "merge", "title": "Merge", "role": "developer", "kind": "bookkeeping", "call": {"type": "git_action", "key": "merge_pull_request"} },
                { "stage_id": "deploy", "title": "Deploy", "role": "developer", "kind": "work", "output": {"local": {"env": {"max_chars": 100}}} },
                { "stage_id": "down", "title": "Down", "role": "developer", "kind": "bookkeeping", "reads_stages": ["deploy"],
                  "call": {"type": "tracker_action", "key": "preview.teardown", "params": {"environment_id": {"fill": "{deploy.env}"}}} } ] }
            """)!;
        var (code, output, err) = await RunAsync("dry-run", "--definition", WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec));
        code.Should().Be(0, err + output);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("complete");
    }

    [Test]
    public async Task Dry_run_runs_a_shared_flow_of_the_client()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [
                { "stage_id": "pick", "title": "Pick", "role": "developer", "kind": "work", "output": {"local": {"repo": {"max_chars": 100}}} },
                { "stage_id": "prepare", "title": "Prepare", "role": "developer", "kind": "bookkeeping", "reads_stages": ["pick"],
                  "call": {"type": "tracker_action", "key": "local_flow.run", "params": {"flow": "run.worktrees.prepare", "repository": {"fill": "{pick.repo}"}}} } ] }
            """)!;
        var (code, output, err) = await RunAsync("dry-run", "--definition", WriteFlow("plan", "Plan", new[] { "desktop", "saas" }, spec));
        code.Should().Be(0, err + output);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("complete");
    }

    [Test]
    public async Task Dry_run_votes_for_every_seat_and_shows_the_offered_flow()
    {
        var spec = System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>("""
            { "stages": [
                { "stage_id": "vote", "title": "Vote", "role": "reviewer", "kind": "review_vote", "seats": ["architect", "tester", "sre"], "pass": "majority",
                  "routes": {"pass": {"end": "completed", "next_flow": "release"}, "revise": "escalate"} } ] }
            """)!;
        var file = WriteFlow("plan", "Plan", new[] { "saas" }, spec);
        var json = JsonNode.Parse(File.ReadAllText(file))!;
        json["requires"]!["flows"] = new JsonObject { ["release"] = "1.0.0" };
        File.WriteAllText(file, json.ToJsonString());
        JsonNode? Offer(string output) => Lines(output).Last(e => e["type"]!.GetValue<string>() == "bridge.directive")["decision"]!["body"]?["next_flow"];

        // The offered flow need not be there, not even a folder to look in.
        var alone = Path.Combine(_tmp, "alone.json");
        File.Copy(file, alone);
        var (code, output, err) = await RunAsync("dry-run", "--definition", alone);
        code.Should().Be(0, err + output);
        Offer(output).Should().BeNull();

        WriteFlow("release", "Release", new[] { "saas" }, System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>(
            """{ "stages": [ { "stage_id": "ship", "title": "Ship", "role": "developer", "kind": "work" } ] }""")!);
        (code, output, err) = await RunAsync("dry-run", "--definition", file);
        code.Should().Be(0, err + output);
        Offer(output)!.ToJsonString().Should().Be("""{"workflow_id":"release","version":"1.0.0"}""");
        var replies = Lines(output).Where(e => e["type"]!.GetValue<string>() == "client.reply").ToList();
        replies.Should().ContainSingle("the offered flow is not started")
            .Which["receipt"]!["votes"]!.ToJsonString().Should().Be("""{"approved":3,"rejected":0,"undecided":0}""");

        var stubs = Path.Combine(_tmp, "rejected.json");
        await File.WriteAllTextAsync(stubs, """{"steps": {"vote": {"receipt": {"result": "rejected", "votes": {"approved": 1, "rejected": 2, "undecided": 0}}}}}""");
        (code, output, err) = await RunAsync("dry-run", "--definition", file, "--stubs", stubs);
        code.Should().Be(0, err + output);
        Lines(output).Last()["detail"]!.GetValue<string>().Should().StartWith("escalate");
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task An_offered_flow_that_cannot_run_is_left_out_but_a_needed_one_is_not(bool needed)
    {
        CatalogFlowSpec Spec(string stages) => System.Text.Json.JsonSerializer.Deserialize<CatalogFlowSpec>($$"""{ "stages": [{{stages}}] }""")!;
        void Change(string path, Action<JsonNode> change)
        {
            var json = JsonNode.Parse(File.ReadAllText(path))!;
            change(json);
            File.WriteAllText(path, json.ToJsonString());
        }
        const string first = """{ "stage_id": "first", "title": "First", "role": "developer", "kind": "work" }""";
        const string starts = """{ "stage_id": "run", "title": "Run", "role": "developer", "kind": "work", "sub_flow": {"workflow_id": "TARGET", "version": "1.0.0"} }""";
        const string contract = """{ "inputs": [], "outputs": [ { "name": "status", "meaning": "How it ended.", "codes": ["done"] } ] }""";
        var file = WriteFlow("plan", "Plan", new[] { "saas" }, Spec(first + "," + (needed
            ? starts.Replace("TARGET", "release")
            : """{ "stage_id": "end", "title": "End", "role": "developer", "kind": "work", "routes": {"pass": {"end": "completed", "next_flow": "release"}} }""")));
        Change(file, j => j["requires"]!["flows"] = new JsonObject { ["release"] = "1.0.0" });

        async Task RunsOnlyWithoutNeedingIt(string why)
        {
            var (code, output, err) = await RunAsync("dry-run", "--definition", file);
            if (needed)
            {
                code.Should().NotBe(0, why);
                return;
            }
            code.Should().Be(0, why + err + output);
            Lines(output).Last()["detail"]!.GetValue<string>().Should().Be("complete");
            Lines(output).Last(e => e["type"]!.GetValue<string>() == "bridge.directive")["decision"]!.ToJsonString().Should().Be("""{"kind":"complete"}""", why);
        }

        // It starts a flow that is not here.
        var release = WriteFlow("release", "Release", new[] { "saas" }, Spec(first + "," + starts.Replace("TARGET", "sample-gone")));
        Change(release, j => j["customProperties"]!["tamma:subflow"] = JsonNode.Parse(contract));
        await RunsOnlyWithoutNeedingIt("its own child is missing");

        // Elsa cannot load it.
        WriteFlow("release", "Release", new[] { "saas" }, Spec(first));
        Change(release, j => j["customProperties"]!["tamma:subflow"] = JsonNode.Parse(contract));
        File.WriteAllText(release, File.ReadAllText(release).Replace(CatalogFlowActivities.FinishTypeName, "Tamma.BrainCell.NoSuchActivity"));
        await RunsOnlyWithoutNeedingIt("it does not load");
    }

    private string WriteFlow(string definitionId, string name, IReadOnlyList<string> pools, CatalogFlowSpec spec)
    {
        var dir = Directory.CreateDirectory(Path.Combine(_tmp, "definitions", definitionId));
        var path = Path.Combine(dir.FullName, "1.0.0.json");
        File.WriteAllText(path, CatalogFlowPolicy.BuildFlowDefinitionJson(definitionId, name, pools, spec));
        return path;
    }

    private static List<JsonObject> Lines(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries)
            .Select(l => JsonNode.Parse(l)!.AsObject()).ToList();
}
