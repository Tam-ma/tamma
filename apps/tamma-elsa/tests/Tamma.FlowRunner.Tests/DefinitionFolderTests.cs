using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using static Tamma.FlowRunner.Tests.Runner;

namespace Tamma.FlowRunner.Tests;

/// <summary>
/// Dry runs of every flow in a folder of definitions (<c>&lt;id&gt;/&lt;x.y.z&gt;.json</c>): the sample
/// flows always, and a second folder when there is one: <c>TAMMA_FLOW_DEFINITIONS</c>, else this
/// repo's <c>flows/brain/definitions</c> when a checkout has one (git ignores it). A flow the folder lacks is
/// skipped; a folder given by the variable that is missing or empty fails every test.
/// </summary>
[TestFixtureSource(nameof(Folders))]
public class DefinitionFolderTests(string folder)
{
    private const string Samples = "samples";
    private const string InRepo = "repo";
    private const string FolderVariable = "TAMMA_FLOW_DEFINITIONS";

    private string _definitions = null!;
    private string _tmp = null!;

    private static IEnumerable<string> Folders()
    {
        yield return Samples;
        if (Environment.GetEnvironmentVariable(FolderVariable) is { Length: > 0 } given) yield return given;
        else if (RepoFolder() is not null) yield return InRepo;
    }

    private static string? RepoFolder()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var path = Path.Combine(dir.FullName, "flows", "brain", "definitions");
            if (Directory.Exists(path)) return path;
        }
        return null;
    }

    [SetUp]
    public void SetUp()
    {
        _definitions = folder switch { Samples => SampleFlows.Folder, InRepo => RepoFolder()!, _ => Path.GetFullPath(folder) };
        if (!Directory.Exists(_definitions) || BrainFlowCatalog.LoadDirectory(_definitions).Count == 0)
            Assert.Fail($"{FolderVariable}: no flow definitions (<id>/<x.y.z>.json) in {_definitions}");
        _tmp = Path.Combine(TestContext.CurrentContext.WorkDirectory, "runner-tmp", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tmp);
    }

    [TearDown]
    public void TearDown()
    {
        if (_tmp is not null && Directory.Exists(_tmp)) Directory.Delete(_tmp, recursive: true);
    }

    private string Definition(string flowId)
    {
        var latest = BrainFlowCatalog.LoadDirectory(_definitions).LastOrDefault(f => f.FlowId == flowId);
        if (latest is null) Assert.Ignore($"{_definitions} has no {flowId}");
        return Path.Combine(_definitions, latest!.Path);
    }

    private string Write(string name, string text)
    {
        var path = Path.Combine(_tmp, name);
        File.WriteAllText(path, text);
        return path;
    }

    [Test]
    public async Task Dry_run_drives_fan_out_children_to_the_end()
    {
        var (code, output, _) = await RunAsync("dry-run", "--flows", _definitions, "--definition", Definition("desktop-issue-cycle"), "--label", "fanout:2", "--protocol", "v2");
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
        var (code, output, _) = await RunAsync("dry-run", "--flows", _definitions, "--definition", Definition("desktop-issue-cycle"),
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
        var (code, output, _) = await RunAsync("dry-run", "--flows", _definitions, "--definition", Definition(flowId));
        code.Should().Be(0, output);
        FinishedNormally(Lines(output));
    }

    [TestCase("tamma:docs", "desktop-subtask")]
    [TestCase("tamma:feature", "desktop-coding")]
    public async Task A_dry_run_of_fan_out_children_finishes_normally(string label, string childFlow)
    {
        var (code, output, _) = await RunAsync("dry-run", "--flows", _definitions, "--definition", Definition("desktop-issue-cycle"),
            "--label", "fanout:2", "--label", label, "--protocol", "v2");
        code.Should().Be(0, output);
        var events = Lines(output);
        FinishedNormally(events);
        events.Where(e => Type(e) == "bridge.directive" && !e["root"]!.GetValue<bool>())
            .Select(e => e["run_flow_id"]?.GetValue<string>()).Should().Contain(childFlow);
        events.Single(e => Type(e) == "bridge.fan_in")["children"]!.AsArray()
            .Select(c => c!["outcome"]!.GetValue<string>()).Should().Equal("completed", "completed");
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
        var (code, output, error) = await RunAsync("dry-run", "--flows", _definitions, "--definition", Definition(flowId), "--stubs", Write("stubs.json", $$"""{"steps":{{steps}}}"""));
        code.Should().Be(0, error + output);
        var events = Lines(output);
        events.Where(e => Type(e) == "client.reply").Select(e => e["stage_id"]!.GetValue<string>()).Should().Contain(reaches);
        FinishedNormally(events);
        error.Should().BeEmpty();
    }

    [Test]
    public void Every_flow_that_hands_out_steps_declares_its_outputs()
    {
        var flows = BrainFlowCatalog.LoadDirectory(_definitions);
        foreach (var flow in flows)
            StageOutputs.For(flow, "no-such-stage").Should().BeNull("an unknown stage is not declared");
        flows.SelectMany(f => BrainActivityCatalog.ActivityTypesIn(f.Json))
            .Where(t => t.EndsWith("PrepareStepActivity", StringComparison.Ordinal))
            .Should().OnlyContain(t => StageOutputs.ByPrepareActivity.ContainsKey(t));
        // Only a v3 run with capabilities reaches these, and a dry run sends none.
        foreach (var stage in new[] { DesktopTriagePolicy.PentesterReviewStage, DesktopTriagePolicy.SplitReviewStage(0), DesktopTriagePolicy.SplitDecide })
            DesktopTriagePolicy.OutputsOf(stage).Should().ContainSingle(o => o.Field == "review_approved");
    }

    [TestCase("desktop-requirements", """{"assess":{"receipt":{"status":"blocked"}}}""", "escalate:needs_person")]
    [TestCase("desktop-triage", """{"triage.unmark":{"receipt":{"status":"failed"}}}""", "escalate:marker_not_removed")]
    [TestCase("desktop-debug", """{"desktop-debug/fix":{"receipt":{"status":"blocked"}}}""", "escalate:blocked")]
    [TestCase("git-commit-push", """{"push":{"receipt":{"outcome":"blocked-secret"}}}""", "escalate:blocked-secret")]
    [TestCase("git-commit-push", """{"approve":{"choice":"decline"}}""", "not_delivered")]
    public async Task An_override_tries_a_failure_path(string flowId, string steps, string ends)
    {
        var (code, output, error) = await RunAsync("dry-run", "--flows", _definitions, "--definition", Definition(flowId), "--stubs", Write("stubs.json", $$"""{"steps":{{steps}}}"""));
        code.Should().Be(0, error + output);
        var end = Lines(output).Last();
        end["status"]!.GetValue<string>().Should().Be("finished");
        end["detail"]!.GetValue<string>().Should().Be(ends);
    }

    [Test]
    public async Task A_masking_fix_is_sent_back_once()
    {
        var stubs = Write("stubs.json", """{"steps":{"verify":[{"receipt":{"debug":{"masking":["catch_all"]}}}]}}""");
        var (_, output, _) = await RunAsync("dry-run", "--flows", _definitions, "--definition", Definition("desktop-debug"), "--stubs", stubs);
        var events = Lines(output);
        events.Where(e => Type(e) == "client.reply").Select(e => e["stage_id"]!.GetValue<string>())
            .Where(s => s is "fix" or "verify").Should().Equal("fix", "verify", "fix", "verify");
        FinishedNormally(events);
    }

    [Test]
    public async Task An_answer_override_waits_for_the_question_not_the_step_before_it()
    {
        var stubs = Write("stubs.json", """{"steps":{"assess":[{"receipt":{"requirements":{"verdict":"clarify"}}}],"ask":[{"choice":"proceed"}]}}""");
        var (_, output, error) = await RunAsync("dry-run", "--flows", _definitions, "--definition", Definition("desktop-requirements"), "--stubs", stubs);
        var events = Lines(output);
        events.Single(e => Type(e) == "client.reply" && e["kind"]!.GetValue<string>() == "answer" && e["stage_id"]!.GetValue<string>() == "ask")
            ["choice"]!.GetValue<string>().Should().Be("proceed");
        FinishedNormally(events);
        error.Should().BeEmpty();
    }
}
