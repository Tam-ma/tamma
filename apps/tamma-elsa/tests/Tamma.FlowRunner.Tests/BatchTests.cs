using System.Text.Json.Nodes;
using FluentAssertions;
using NUnit.Framework;
using Tamma.ElsaServer.BrainCell;
using static Tamma.FlowRunner.Tests.Runner;

namespace Tamma.FlowRunner.Tests;

/// <summary><c>batch</c>: many dry runs in one process, each as if it had been started on its own.</summary>
[TestFixture]
public class BatchTests
{
    private string _tmp = null!;
    private string Out => Path.Combine(_tmp, "out");

    [SetUp]
    public void SetUp()
    {
        _tmp = Path.Combine(TestContext.CurrentContext.WorkDirectory, "batch-tmp", Guid.NewGuid().ToString("N")[..8]);
        Directory.CreateDirectory(_tmp);
    }

    [TearDown]
    public void TearDown() => Directory.Delete(_tmp, recursive: true);

    private string Flow(string id, params string[] stages)
    {
        var spec = new CatalogFlowSpec
        {
            Stages = stages.Select(s => new CatalogStageSpec { StageId = s, Title = s, Role = "developer", Kind = CatalogStageKinds.Work }).ToList(),
        };
        var file = Path.Combine(_tmp, id + ".json");
        File.WriteAllText(file, CatalogFlowPolicy.BuildFlowDefinitionJson(id, id, new[] { "desktop", "saas" }, spec));
        return file;
    }

    private static string Line(string id, params string[] args)
        => new JsonObject { ["id"] = id, ["args"] = new JsonArray(args.Select(a => (JsonNode)a).ToArray()) }.ToJsonString();

    private Task<(int Code, string Out, string Err)> BatchAsync(params string[] lines)
        => RunAsync(new[] { "batch", "--out", Out, "--parallel", "3" }, string.Join('\n', lines));

    /// <summary>The events without the ids and times that differ between any two runs.</summary>
    private static string Trace(string output)
        => string.Join('\n', Lines(output).Select(e => $"{e["seq"]} {e["flow_id"]} {Type(e)} {e["stage_id"]} {e["status"]} {e["receipt"]?.ToJsonString()}"));

    [Test]
    public async Task Each_run_writes_what_it_writes_on_its_own()
    {
        var stubs = Path.Combine(_tmp, "stubs.json");
        await File.WriteAllTextAsync(stubs, """{ "steps": { "never": {} } }""");
        var runs = new Dictionary<string, string[]>
        {
            ["one"] = new[] { "dry-run", "--definition", Flow("plan", "a", "b") },
            ["two"] = new[] { "dry-run", "--definition", Flow("adr", "c"), "--title", "--step" },
            ["again@1"] = new[] { "dry-run", "--definition", Flow("plan", "a", "b"), "--protocol", "v2" },
            ["usage"] = new[] { "dry-run", "--nope" },
            ["stubs"] = new[] { "dry-run", "--definition", Flow("adr", "c"), "--stubs", stubs },
            ["missing"] = new[] { "dry-run", "--definition", Path.Combine(_tmp, "none.json") },
        };

        var (code, output, err) = await BatchAsync(runs.Select(r => Line(r.Key, r.Value)).Append("").ToArray());
        code.Should().Be(Program.ExitOk, err);
        var ended = Lines(output).ToDictionary(l => (string)l["id"]!);
        ended.Keys.Should().BeEquivalentTo(runs.Keys);

        foreach (var (id, args) in runs)
        {
            var alone = await RunAsync(args);
            ((int)ended[id]["exit"]!, (string)ended[id]["stderr"]!).Should().Be((alone.Code, alone.Err), id);
            Trace(await File.ReadAllTextAsync(Path.Combine(Out, id + ".jsonl"))).Should().Be(Trace(alone.Out), id);
        }
        ((int)ended["one"]["exit"]!, (int)ended["usage"]["exit"]!).Should().Be((Program.ExitOk, Program.ExitUsage), output);
        Trace(await File.ReadAllTextAsync(Path.Combine(Out, "one.jsonl"))).Should().Contain("run.finished");
    }

    [Test]
    public async Task A_run_that_throws_fails_alone()
    {
        Directory.CreateDirectory(Out);
        var kept = Path.Combine(_tmp, "kept.txt");
        await File.WriteAllTextAsync(kept, "mine");
        File.CreateSymbolicLink(Path.Combine(Out, "broken.jsonl"), kept);
        var flow = Flow("plan", "a");
        var (code, output, _) = await BatchAsync(Line("broken", "dry-run", "--definition", flow), Line("fine", "dry-run", "--definition", flow));
        code.Should().Be(Program.ExitOk);
        var ended = Lines(output).ToDictionary(l => (string)l["id"]!);
        ((int)ended["broken"]["exit"]!, (int)ended["fine"]["exit"]!).Should().Be((Program.ExitFailed, Program.ExitOk), output);
        ((string)ended["broken"]["stderr"]!).Should().Contain("exists");
        (await File.ReadAllTextAsync(kept)).Should().Be("mine");
    }

    [TestCase("""{"id": "../x", "args": ["dry-run"]}""", "id must be")]
    [TestCase("""{"id": "a/b", "args": ["dry-run"]}""", "id must be")]
    [TestCase("""{"id": "A", "args": ["dry-run"]}""", "used twice")]
    [TestCase("""{"id": "b", "args": ["batch"]}""", "only dry-run")]
    [TestCase("""{"id": "b", "args": ["replay"]}""", "only dry-run")]
    [TestCase("""{"id": "b", "args": ["dry-run", "--definition", "x", "--step"]}""", "without breakpoints")]
    [TestCase("""{"id": "b", "args": ["dry-run", "--definition", "x", "--break", "a"]}""", "without breakpoints")]
    [TestCase("""{"id": "b"}""", "only dry-run")]
    [TestCase("not json", "line 2 is not")]
    [TestCase("null", "line 2 is not")]
    public async Task A_line_that_cannot_be_used_starts_nothing(string line, string because)
    {
        var (code, output, err) = await BatchAsync(Line("a", "dry-run", "--definition", Flow("plan", "a")), line);
        code.Should().Be(Program.ExitUsage);
        err.Should().Contain(because);
        output.Should().BeEmpty();
        Directory.Exists(Out).Should().BeFalse();
    }

    [TestCase("batch")]
    [TestCase("batch", "--out", "")]
    [TestCase("batch", "--out", "x", "--parallel", "0")]
    [TestCase("batch", "--out", "x", "--definition", "y")]
    [TestCase("dry-run", "--definition", "y", "--out", "x")]
    public async Task Options_that_do_not_belong_are_refused(params string[] args)
        => (await RunAsync(args)).Code.Should().Be(Program.ExitUsage);
}
