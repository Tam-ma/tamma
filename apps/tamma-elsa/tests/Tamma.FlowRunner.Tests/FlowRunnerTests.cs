using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.FlowRunner.Tests;

/// <summary>
/// The runner end to end, in process: real definition files, the real bridge on an in-memory
/// Elsa, stdout captured as JSON lines and stdin scripted.
/// </summary>
[TestFixture]
public class FlowRunnerTests
{
    private string _tmp = null!;

    [SetUp]
    public void SetUp()
    {
        _tmp = Path.Combine(TestContext.CurrentContext.WorkDirectory, "runner-tmp", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tmp);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_tmp, recursive: true);

    // ── command line ────────────────────────────────────────────────────

    [TestCase(new[] { "dry-run" }, "needs --definition")]
    [TestCase(new[] { "sandbox", "--definition", "x.json" }, "needs --script")]
    [TestCase(new[] { "replay", "--definition", "x.json" }, "needs --recording")]
    [TestCase(new[] { "dry-run", "--definition", "x.json", "--engine", "0" }, "at least 1")]
    [TestCase(new[] { "dry-run", "--definition", "x.json", "--engine", "99" }, "this runner implements engine")]
    [TestCase(new[] { "sandbox", "--definition", "x.json", "--script", "s.json", "--store", "postgres" }, "only 'memory'")]
    [TestCase(new[] { "fly" }, "unknown command")]
    public async Task Refuses_bad_command_lines_with_exit_2(string[] args, string message)
    {
        var (code, _, err) = await RunAsync(args);
        code.Should().Be(Program.ExitUsage);
        err.Should().Contain(message);
    }

    [Test]
    public async Task Manifest_prints_the_release_manifest()
    {
        var (code, output, _) = await RunAsync("manifest");
        code.Should().Be(0);
        var manifest = JsonNode.Parse(output)!;
        manifest["engine_version"]!.GetValue<int>().Should().Be(BrainEngine.ApiVersion);
        manifest["flows"]!.AsArray().Should().HaveCount(BrainFlowCatalog.Embedded.Count);
    }

    // ── dry run ─────────────────────────────────────────────────────────

    [Test]
    public async Task Dry_run_streams_versioned_events_for_every_step_and_finishes()
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"));
        code.Should().Be(0);
        var events = Lines(output);

        events.Should().OnlyContain(e =>
            e["schema"]!.GetValue<string>() == EventSink.Schema
            && e["flow_id"]!.GetValue<string>() == "git-commit-push"
            && e["flow_version"]!.GetValue<string>() == "1.0.0"
            && e["engine"]!.GetValue<int>() == BrainEngine.ApiVersion);
        events.Select(e => e["seq"]!.GetValue<long>()).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        Types(events).First().Should().Be("run.started");
        Types(events).Last().Should().Be("run.finished");
        events.Last()["status"]!.GetValue<string>().Should().Be("finished");
        events.Last()["detail"]!.GetValue<string>().Should().Be("complete");

        var started = events.Where(e => Type(e) == "stage.started").ToList();
        started.Should().Contain(e => e["activity_id"]!.GetValue<string>() == "InitRepoGit");
        started.First(e => e["activity_id"]!.GetValue<string>() == "InitRepoGit")["inputs"]!["workflowId"]!
            .GetValue<string>().Should().Be("git-commit-push");

        var prepare = events.Where(e => Type(e) == "stage.finished" && e["activity_id"]!.GetValue<string>() == "PrepareStep").ToList();
        prepare.Should().NotBeEmpty();
        prepare.Select(e => e["outcome"]!.GetValue<string>()).Should().Contain(new[] { "ExecuteStep", "Approve", "Terminal" });
        prepare[0]["outputs"]!["stageId"]!.GetValue<string>().Should().Be("stage");

        events.Should().Contain(e => Type(e) == "stage.finished" && e["outcome"]!.GetValue<string>() == "suspended",
            "a step that waits for the client is reported as suspended");
        events.Should().Contain(e => Type(e) == "client.reply" && e["kind"]!.GetValue<string>() == "answer");
    }

    [Test]
    public async Task Dry_run_drives_fan_out_children_to_the_end()
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"), "--label", "fanout:2", "--protocol", "v2");
        code.Should().Be(0, output);
        var events = Lines(output);
        events.Should().Contain(e => Type(e) == "client.reply" && e["child"]!.GetValue<bool>());
        events.Last()["status"]!.GetValue<string>().Should().Be("finished");
        events.Last(e => Type(e) == "bridge.directive")["root"]!.GetValue<bool>().Should().BeTrue("the parent ends the run, not its last child");
    }

    [Test]
    public async Task After_the_fan_in_the_parent_runs_its_remaining_stages()
    {
        // Docs work goes to desktop-subtask children, which the stub receipts complete.
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"),
            "--label", "fanout:2", "--label", "tamma:docs", "--protocol", "v2");
        code.Should().Be(0, output);
        var events = Lines(output);
        var fanIn = events.Single(e => Type(e) == "bridge.fan_in");
        fanIn["children"]!.AsArray().Select(c => c!["outcome"]!.GetValue<string>()).Should().Equal("completed", "completed");
        events.Skip(events.IndexOf(fanIn)).Where(e => Type(e) == "client.reply" && !e["child"]!.GetValue<bool>())
            .Select(e => e["stage_id"]!.GetValue<string>()).Should().Contain("verify").And.Contain("review");
        events.Last()["status"]!.GetValue<string>().Should().Be("finished");
    }

    /// <summary>Every flow a client may start; a new root flow is covered without a change here.</summary>
    private static IEnumerable<string> RootFlows() => ElsaBrainCellBridgeService.RootWorkflows.Values.Order(StringComparer.Ordinal);

    [TestCaseSource(nameof(RootFlows))]
    public async Task A_dry_run_of_every_root_flow_finishes_normally(string flowId)
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition(flowId));
        code.Should().Be(0, output);
        FinishedNormally(Lines(output));
    }

    [TestCase("tamma:docs", "desktop-subtask")]
    [TestCase("tamma:feature", "desktop-coding")]
    public async Task A_dry_run_of_fan_out_children_finishes_normally(string label, string childFlow)
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"),
            "--label", "fanout:2", "--label", label, "--protocol", "v2");
        code.Should().Be(0, output);
        var events = Lines(output);
        FinishedNormally(events);
        events.Where(e => Type(e) == "bridge.directive" && !e["root"]!.GetValue<bool>())
            .Select(e => e["run_flow_id"]?.GetValue<string>()).Should().Contain(childFlow);
        events.Single(e => Type(e) == "bridge.fan_in")["children"]!.AsArray()
            .Select(c => c!["outcome"]!.GetValue<string>()).Should().Equal("completed", "completed");
    }

    private static void FinishedNormally(List<JsonObject> events)
    {
        var end = events.Last();
        end["status"]!.GetValue<string>().Should().Be("finished");
        end["detail"]!.GetValue<string>().Should().Be("complete");
        events.Should().NotContain(e => Type(e) == "stub.undeclared");
        events.Select(e => e["decision"]?["body"]?["kind"]?.GetValue<string>()).Should().NotContain("escalation");
    }

    /// <summary>Overrides that take each flow off its straight path; the declared outputs carry it back to a normal finish.</summary>
    [TestCase("desktop-triage", "ambiguity.fold", """{"ambiguity.score":{"receipt":{"triage":{"clarity":"ambiguous"}}}}""")]
    [TestCase("desktop-triage", "split.create", """{"decision.draft":{"receipt":{"triage":{"split":true}}}}""")]
    [TestCase("desktop-requirements", "incorporate", """{"assess":[{"receipt":{"requirements":{"verdict":"clarify"}}}]}""")]
    [TestCase("desktop-debug", "instrument", """{"gather":[{"receipt":{"debug":{"evidence":"thin"}}}]}""")]
    [TestCase("desktop-debug", "settle", """{"root_cause_review":{"receipt":{"review_approved":false,"review_issues":[{"id":"r1","severity":"minor","category":"style"}]}}}""")]
    [TestCase("desktop-coding", "red_review", """{"green":[{"receipt":{"coding":{"red_tests_sha256":"1111111111111111111111111111111111111111111111111111111111111111","red_change_reason":"the test was wrong"}}}],"refactor":{"receipt":{"coding":{"red_tests_sha256":"1111111111111111111111111111111111111111111111111111111111111111"}}}}""")]
    [TestCase("desktop-issue-cycle", "repair", """{"desktop-issue-cycle/verify":[{"receipt":{"tests_passed":false}}]}""")]
    [TestCase("repo-hygiene", "apply", """{"hygiene-check":{"receipt":{"outcome":"gaps-found"}}}""")]
    public async Task The_other_stages_have_passing_stubs_too(string flowId, string reaches, string steps)
    {
        var (code, output, error) = await RunAsync("dry-run", "--definition", Definition(flowId), "--stubs", Write("stubs.json", $$"""{"steps":{{steps}}}"""));
        code.Should().Be(0, error + output);
        var events = Lines(output);
        events.Where(e => Type(e) == "client.reply").Select(e => e["stage_id"]!.GetValue<string>()).Should().Contain(reaches);
        FinishedNormally(events);
        error.Should().BeEmpty();
    }

    [Test]
    public void Every_flow_that_hands_out_steps_declares_its_outputs()
    {
        foreach (var flow in BrainFlowCatalog.Embedded)
            StageOutputs.For(flow, "no-such-stage").Should().BeNull("an unknown stage is not declared");
        BrainFlowCatalog.Embedded.SelectMany(f => BrainActivityCatalog.ActivityTypesIn(f.Json))
            .Where(t => t.EndsWith("PrepareStepActivity", StringComparison.Ordinal))
            .Should().OnlyContain(t => StageOutputs.ByPrepareActivity.ContainsKey(t));
        // Only a v3 run with capabilities reaches these, and a dry run sends none.
        foreach (var stage in new[] { DesktopTriagePolicy.PentesterReviewStage, DesktopTriagePolicy.SplitReviewStage(0), DesktopTriagePolicy.SplitDecide })
            DesktopTriagePolicy.OutputsOf(stage).Should().ContainSingle(o => o.Field == "review_approved");
    }

    // ── dry run overrides ───────────────────────────────────────────────

    [TestCase("desktop-requirements", """{"assess":{"receipt":{"status":"blocked"}}}""", "escalate:needs_person")]
    [TestCase("desktop-triage", """{"triage.unmark":{"receipt":{"status":"failed"}}}""", "escalate:marker_not_removed")]
    [TestCase("desktop-debug", """{"desktop-debug/fix":{"receipt":{"status":"blocked"}}}""", "escalate:blocked")]
    [TestCase("git-commit-push", """{"push":{"receipt":{"outcome":"blocked-secret"}}}""", "escalate:blocked-secret")]
    [TestCase("git-commit-push", """{"approve":{"choice":"decline"}}""", "not_delivered")]
    public async Task An_override_tries_a_failure_path(string flowId, string steps, string ends)
    {
        var (code, output, error) = await RunAsync("dry-run", "--definition", Definition(flowId), "--stubs", Write("stubs.json", $$"""{"steps":{{steps}}}"""));
        code.Should().Be(0, error + output);
        var end = Lines(output).Last();
        end["status"]!.GetValue<string>().Should().Be("finished");
        end["detail"]!.GetValue<string>().Should().Be(ends);
    }

    [Test]
    public async Task A_masking_fix_is_sent_back_once()
    {
        var stubs = Write("stubs.json", """{"steps":{"verify":[{"receipt":{"debug":{"masking":["catch_all"]}}}]}}""");
        var (_, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-debug"), "--stubs", stubs);
        var events = Lines(output);
        events.Where(e => Type(e) == "client.reply").Select(e => e["stage_id"]!.GetValue<string>())
            .Where(s => s is "fix" or "verify").Should().Equal("fix", "verify", "fix", "verify");
        FinishedNormally(events);
    }

    [Test]
    public async Task An_answer_override_waits_for_the_question_not_the_step_before_it()
    {
        var stubs = Write("stubs.json", """{"steps":{"assess":[{"receipt":{"requirements":{"verdict":"clarify"}}}],"ask":[{"choice":"proceed"}]}}""");
        var (_, output, error) = await RunAsync("dry-run", "--definition", Definition("desktop-requirements"), "--stubs", stubs);
        var events = Lines(output);
        events.Single(e => Type(e) == "client.reply" && e["kind"]!.GetValue<string>() == "answer" && e["stage_id"]!.GetValue<string>() == "ask")
            ["choice"]!.GetValue<string>().Should().Be("proceed");
        FinishedNormally(events);
        error.Should().BeEmpty();
    }

    [Test]
    public void A_partial_object_override_keeps_the_declared_rest()
    {
        var stubs = StubOverrides.Load("""{"steps":{"accept":{"receipt":{"acceptance":{"met":0,"unmet":1}}}}}""");
        var flow = BrainFlowCatalog.Latest("desktop-issue-cycle");
        var client = new StubClient(new[] { flow }, stubs, new EventSink(TextWriter.Null, flow.FlowId, flow.Version.ToString(), 1, null));
        var accept = new InternalStep
        {
            StageId = "accept", Role = BrainRole.Orchestrator, RecommendedTier = ModelTier.Fast, Brief = "", AcceptanceChecks = new(), ExactCalls = new(), MaxRetries = 0,
        };
        var reply = client.Reply(new Directive("i", "b", flow.FlowId, new InternalCellDecision.Execute(accept), false, flow.FlowId, flow.Version.ToString()));
        var counts = reply.Should().BeOfType<ClientReply.Receipt>().Subject.Body.Acceptance!;
        (counts.Criteria, counts.Met, counts.Unmet, counts.Untested).Should().Be((1, 0, 1, 0));
    }

    [Test]
    public async Task An_override_that_leaves_a_receipt_incomplete_is_a_usage_error()
    {
        var stubs = Write("stubs.json", """{"steps":{"design":{"receipt":{"status":null}}}}""");
        var (code, _, error) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", stubs);
        code.Should().Be(Program.ExitUsage);
        error.Should().Contain("cannot use the stubs").And.Contain("design");
    }

    [Test]
    public async Task An_override_list_applies_visit_by_visit_then_the_normal_stub_returns()
    {
        var stubs = Write("stubs.json", """{"steps":{"red":[{"receipt":{"coding":{"tests_failed":0}}}]}}""");
        var (_, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", stubs);
        var events = Lines(output);
        events.Where(e => Type(e) == "client.reply" && e["stage_id"]!.GetValue<string>() == "red")
            .Select(e => e["receipt"]!["coding"]!["tests_failed"]!.GetValue<int>()).Should().Equal(0, 1);
        FinishedNormally(events);
    }

    [Test]
    public async Task An_override_for_a_step_the_run_never_reached_is_named()
    {
        var stubs = Write("stubs.json", """{"steps":{"grene":{"receipt":{"tests_passed":false}}}}""");
        var (code, _, error) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", stubs);
        code.Should().Be(0);
        error.Should().Contain("grene").And.Contain("never used");
    }

    [TestCase("""[]""")]
    [TestCase("""{"steps":{"red":7}}""")]
    [TestCase("""{"steps":{"red":[]}}""")]
    [TestCase("""{"stepz":{}}""")]
    [TestCase("""{"steps":{"red":{"reciept":{}}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"test_passed":false}}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"coding":{"tests_failed":"none"}}}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"status":"meh"}}}}""")]
    [TestCase("""{"steps":{"approve":{"choice":3}}}""")]
    [TestCase("""{"steps":{"red":{},"red":{}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"documents":[null]}}}}""")]
    [TestCase("""{"steps":{"red":{"receipt":{"test_passed":null}}}}""")]
    public async Task A_malformed_override_file_is_a_usage_error(string stubs)
    {
        var (code, output, error) = await RunAsync("dry-run", "--definition", Definition("desktop-coding"), "--stubs", Write("stubs.json", stubs));
        code.Should().Be(Program.ExitUsage, output);
        error.Should().Contain("cannot read the stubs");
    }

    [Test]
    public async Task Only_a_dry_run_takes_stubs()
    {
        var (code, _, error) = await RunAsync("sandbox", "--definition", "x.json", "--script", "s.json", "--stubs", "o.json");
        code.Should().Be(Program.ExitUsage);
        error.Should().Contain("--stubs");
    }

    [Test]
    public async Task A_child_only_flow_is_not_started_alone()
    {
        var (code, output, _) = await RunAsync("dry-run", "--definition", Definition("desktop-subtask"));
        code.Should().Be(Program.ExitUsage);
        Lines(output).Last()["status"]!.GetValue<string>().Should().Be("not_a_root");
    }

    // ── breakpoints and stdin control ───────────────────────────────────

    [Test]
    public async Task A_breakpoint_pauses_before_the_step_until_resume()
    {
        var (code, output, _) = await RunAsync(new[] { "dry-run", "--definition", Definition("git-commit-push"), "--break", "Report" },
            stdin: "resume\n");
        code.Should().Be(0, output);
        var events = Lines(output);
        var paused = events.Single(e => Type(e) == "stage.paused");
        paused["activity_id"]!.GetValue<string>().Should().Be("Report");
        paused["reason"]!.GetValue<string>().Should().Be("breakpoint");
        var pausedAt = events.IndexOf(paused);
        events.Skip(pausedAt + 1).First(e => Type(e) == "stage.started")["activity_id"]!.GetValue<string>().Should().Be("Report");
        events.Last()["status"]!.GetValue<string>().Should().Be("finished");
    }

    [Test]
    public async Task Step_mode_pauses_before_each_step_and_abort_stops_the_run()
    {
        var (code, output, _) = await RunAsync(new[] { "dry-run", "--definition", Definition("git-commit-push"), "--step" },
            stdin: "step\nbreakpoints Nowhere\nresume\nabort\n");
        var events = Lines(output);
        events.Count(e => Type(e) == "stage.paused").Should().Be(2, "step pauses at the next step; resume runs on");
        events.Should().Contain(e => Type(e) == "control.accepted" && e["line"]!.GetValue<string>() == "breakpoints Nowhere");
        events.Last()["status"]!.GetValue<string>().Should().Be("aborted");
        code.Should().Be(0);
    }

    [Test]
    public async Task Unknown_control_lines_are_rejected_and_the_run_stays_paused()
    {
        var (_, output, _) = await RunAsync(new[] { "dry-run", "--definition", Definition("git-commit-push"), "--break", "InitRepoGit" },
            stdin: "go\nabort\n");
        var events = Lines(output);
        events.Should().Contain(e => Type(e) == "control.rejected" && e["line"]!.GetValue<string>() == "go");
        events.Last()["status"]!.GetValue<string>().Should().Be("aborted");
        events.Should().NotContain(e => Type(e) == "stage.started", "an abort stops before the paused step and every step after it");
    }

    // ── sandbox ─────────────────────────────────────────────────────────

    [Test]
    public async Task Sandbox_answers_from_the_script_and_stops_at_a_mismatch()
    {
        var script = Write("script.json", """
            {
              "start": { "title": "Commit", "protocol_version": "v2" },
              "replies": [
                { "kind": "receipt", "stage_id": "stage", "receipt": { "status": "succeeded", "outcome": "staged" } },
                { "kind": "receipt", "stage_id": "hygiene-check", "receipt": { "status": "succeeded", "outcome": "clean", "counts": { "secret": 0, "generated": 0, "local": 0 } } },
                { "kind": "answer", "stage_id": "approve", "choice": "decline" },
                { "kind": "receipt", "stage_id": "push", "receipt": { "status": "succeeded", "outcome": "pushed" } }
              ]
            }
            """);
        var (code, output, _) = await RunAsync("sandbox", "--definition", Definition("git-commit-push"), "--script", script);
        var events = Lines(output);
        events.Count(e => Type(e) == "client.reply").Should().Be(3);
        events.Last()["status"]!.GetValue<string>().Should().Be("finished", "decline ends the run as not delivered");
        events.Last()["detail"]!.GetValue<string>().Should().Be("not_delivered");
        code.Should().Be(0);

        var wrong = Write("wrong.json", """
            { "replies": [ { "kind": "receipt", "stage_id": "commit", "receipt": { "status": "succeeded" } } ] }
            """);
        (code, output, _) = await RunAsync("sandbox", "--definition", Definition("git-commit-push"), "--script", wrong);
        code.Should().Be(Program.ExitNotFinished);
        Lines(output).Should().Contain(e => Type(e) == "script.mismatch" && e["expected_stage"]!.GetValue<string>() == "stage");
    }

    [TestCase("""{"replies":[{"kind":"receipt","stage_id":"stage"}]}""")]
    [TestCase("""{"replies":[{"kind":7}]}""")]
    [TestCase("""{"start":{"labels":[null]},"replies":[]}""")]
    public async Task A_malformed_script_is_a_usage_error(string script)
    {
        var (code, _, error) = await RunAsync("sandbox", "--definition", Definition("git-commit-push"), "--script", Write("bad.json", script));
        code.Should().Be(Program.ExitUsage);
        error.Should().Contain("cannot read the script");
    }

    [Test]
    public async Task A_definition_elsa_cannot_load_is_a_usage_error()
    {
        var broken = Variant("git-commit-push", "1.0.1", json => json.Replace("\"type\": \"Elsa.Flowchart\"", "\"type\": 5"));
        var (code, _, error) = await RunAsync("dry-run", "--definition", broken);
        code.Should().Be(Program.ExitUsage, error);
    }

    // ── replay ──────────────────────────────────────────────────────────

    [Test]
    public async Task Replaying_a_recording_on_the_same_version_finds_no_differences()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"));
        var recording = Write("run.jsonl", recorded);

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("git-commit-push"), "--recording", recording);
        code.Should().Be(0, output);
        var summary = Lines(output).Last();
        Type(summary).Should().Be("replay.summary");
        summary["differences"]!.GetValue<int>().Should().Be(0);
    }

    [Test]
    public async Task Replaying_one_recording_against_two_versions_reports_where_outcomes_differ()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"));
        var recording = Write("run.jsonl", recorded);
        // 1.0.1 runs the hygiene stages instead of the commit stages: a different path from the first step.
        var changed = Variant("git-commit-push", "1.0.1", json => json.Replace("\"value\": \"git-commit-push\"", "\"value\": \"repo-hygiene\""));

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("git-commit-push"), "--against", changed, "--recording", recording);
        var events = Lines(output);
        events.Should().Contain(e => e["run"] != null && e["run"]!.GetValue<string>() == "b" && e["flow_version"]!.GetValue<string>() == "1.0.1");
        var diffs = events.Where(e => Type(e) == "replay.diff").ToList();
        diffs.Should().NotBeEmpty();
        diffs.Should().Contain(d => d["activity_id"]!.GetValue<string>() == "PrepareStep");
        Lines(output).Last()["differences"]!.GetValue<int>().Should().Be(diffs.Count);
        code.Should().Be(Program.ExitDifferences);
    }

    [Test]
    public async Task A_replay_reports_the_step_whose_outcome_changed()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"), "--label", "tamma:docs", "--protocol", "v1");
        var recording = Write("run.jsonl", recorded);
        // A step budget of 1 (a v1 rule): the run halts where it used to hand out the next step.
        var changed = Variant("desktop-issue-cycle", "1.1.0", json => System.Text.RegularExpressions.Regex.Replace(
            json, "(\"maxSteps\": \\{[^}]*\"value\": )\\d+", "${1}1"));

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("desktop-issue-cycle"), "--against", changed,
            "--flows", s_definitions.Value, "--recording", recording);
        code.Should().Be(Program.ExitDifferences, output);
        Lines(output).Should().Contain(e => Type(e) == "replay.diff" && e["kind"]!.GetValue<string>() == "outcome_differs"
            && e["activity_id"]!.GetValue<string>() == "PrepareStep");
    }

    [Test]
    public async Task A_replay_reports_a_run_that_ends_differently_after_the_same_steps()
    {
        var stubs = Write("stubs.json", """{"steps":{"desktop-coding/design":{"receipt":{"status":"blocked"}}}}""");
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"), "--protocol", "v1", "--stubs", stubs);
        var recording = Write("run.jsonl", recorded);
        // Same steps, but the run halts on its budget where it used to escalate the failed child.
        var changed = Variant("desktop-issue-cycle", "1.1.0", json => System.Text.RegularExpressions.Regex.Replace(
            json, "(\"maxSteps\": \\{[^}]*\"value\": )\\d+", "${1}1"));

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("desktop-issue-cycle"), "--against", changed,
            "--flows", s_definitions.Value, "--recording", recording);
        code.Should().Be(Program.ExitDifferences, output);
        var diff = Lines(output).Single(e => Type(e) == "replay.diff");
        diff["activity_id"]!.GetValue<string>().Should().Be("run.finished");
        diff["b:1.1.0"]!.GetValue<string>().Should().Be("finished halt:step_budget_exhausted");
    }

    [Test]
    public async Task Two_runs_that_stop_at_the_same_mismatch_are_not_a_clean_replay()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("git-commit-push"));
        var recording = Write("run.jsonl", recorded.Replace("\"kind\":\"receipt\",\"stage_id\":\"stage\"", "\"kind\":\"receipt\",\"stage_id\":\"nowhere\""));
        var same = Variant("git-commit-push", "1.0.1", json => json);

        var (code, output, _) = await RunAsync("replay", "--definition", Definition("git-commit-push"), "--against", same, "--recording", recording);
        code.Should().Be(Program.ExitNotFinished, output);
        Lines(output).Last()["run_status"]!.AsArray().Select(s => s!.GetValue<string>()).Should().Equal("client_stopped", "client_stopped");
    }

    [Test]
    public async Task Each_side_of_a_comparison_takes_its_sub_flows_from_its_own_folder()
    {
        var (_, recorded, _) = await RunAsync("dry-run", "--definition", Definition("desktop-issue-cycle"), "--label", "fanout:2", "--protocol", "v2");
        var recording = Write("run.jsonl", recorded);
        // B's folder holds the parent and newer sub-flows only.
        var other = Variant("desktop-issue-cycle", "1.0.1", json => json);
        Variant("desktop-coding", "1.1.0", json => json);
        Variant("desktop-subtask", "1.1.0", json => json);

        var (_, output, _) = await RunAsync("replay", "--definition", Definition("desktop-issue-cycle"), "--against", other, "--recording", recording);
        IEnumerable<string> ChildVersions(string run) => Lines(output)
            .Where(e => Type(e) == "bridge.directive" && e["run"]!.GetValue<string>() == run && !e["root"]!.GetValue<bool>())
            .Select(e => e["run_flow_version"]!.GetValue<string>()).Distinct();
        ChildVersions("a").Should().Equal(BrainFlowCatalog.Latest("desktop-coding").Version.ToString());
        ChildVersions("b").Should().Equal("1.1.0");
    }

    // ── engine targeting ────────────────────────────────────────────────

    [Test]
    public async Task A_version_that_needs_a_newer_engine_is_refused_with_exit_3()
    {
        var newer = Variant("git-commit-push", "1.1.0", json => json.Replace("\"engine\": \">=1\"", "\"engine\": \">=2\""));
        var (code, output, _) = await RunAsync("dry-run", "--definition", newer, "--engine", "1");
        code.Should().Be(Program.ExitNeedsNewerEngine);
        var finished = Lines(output).Single();
        finished["status"]!.GetValue<string>().Should().Be("needs_newer_cell");
        finished["required_engine"]!.GetValue<int>().Should().Be(2);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static readonly Lazy<string> s_definitions = new(() =>
    {
        var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (dir is not null && !Directory.Exists(Path.Combine(dir.FullName, "flows", "brain", "definitions"))) dir = dir.Parent;
        return Path.Combine(dir?.FullName ?? throw new DirectoryNotFoundException("flows/brain/definitions"), "flows", "brain", "definitions");
    });

    private static string Definition(string flowId)
        => Path.Combine(s_definitions.Value, flowId, BrainFlowCatalog.Latest(flowId).Version + ".json");

    /// <summary>A new version of a flow in a temp definitions folder (only variants live there; pass <c>--flows</c> for the rest).</summary>
    private string Variant(string flowId, string version, Func<string, string> edit)
    {
        var json = File.ReadAllText(Definition(flowId))
            .Replace($"\"tamma:flowVersion\": \"{BrainFlowCatalog.Latest(flowId).Version}\"", $"\"tamma:flowVersion\": \"{version}\"");
        var dir = Path.Combine(_tmp, "definitions", flowId);
        Directory.CreateDirectory(dir);
        var path = Path.Combine(dir, version + ".json");
        File.WriteAllText(path, edit(json));
        return path;
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_tmp, name);
        File.WriteAllText(path, text);
        return path;
    }

    private static Task<(int Code, string Out, string Err)> RunAsync(params string[] args) => RunAsync(args, stdin: "");

    private static async Task<(int Code, string Out, string Err)> RunAsync(string[] args, string stdin)
    {
        using var input = new StringReader(stdin);
        using var output = new StringWriter();
        using var error = new StringWriter();
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        var code = await Program.RunAsync(args, input, output, error, timeout.Token);
        return (code, output.ToString(), error.ToString());
    }

    private static List<JsonObject> Lines(string output)
        => output.Split('\n', StringSplitOptions.RemoveEmptyEntries).Select(l => JsonNode.Parse(l)!.AsObject()).ToList();

    private static string Type(JsonObject e) => e["type"]!.GetValue<string>();

    private static IEnumerable<string> Types(IEnumerable<JsonObject> events) => events.Select(Type);
}
