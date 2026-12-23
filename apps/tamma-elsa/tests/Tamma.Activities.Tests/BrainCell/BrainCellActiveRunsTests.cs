using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using System.Text.Json;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A client that restarted gets from <c>active</c> what it had: the same wait, and its child runs. Only its own.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellActiveRunsTests
{
    private const CellPool Pool = CellPool.Saas;
    private static readonly string Sha = new('a', 64);
    private static readonly string Draft = S("draft", """
        "hash": {"lock": "plan"}, "output": {"report": {"files": {"count": true}}, "local": {"questions": {"max_items": 5}}}
        """);
    private TestCell _cell = null!;

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    private async Task<InternalCellDirectiveResponse> StartAsync(params BrainFlowFile[] flows)
    {
        _cell = await BuildCellAsync(Pool, flows);
        var r = StartRequest("plan", Pool);
        r.Capabilities!.Add("calls_and_fill");
        var res = await _cell.Bridge(b => b.StartAsync(r, default));
        res.Ok.Should().BeTrue($"start failed: {res.StatusCode} {res.Error}");
        return res.Value!;
    }

    private async Task<List<ActiveRunDto>> ActiveAsync(InternalCaller? caller = null)
    {
        var res = await _cell.Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = caller ?? Caller(Pool) }, default));
        res.Ok.Should().BeTrue(res.Error);
        return res.Value!.Runs;
    }

    private static StepReceipt Done(string? result = null) => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = result };

    private static StepReceipt Drafted() => new()
    {
        Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Hashes = new() { ["plan"] = Sha },
        Report = JsonSerializer.Deserialize<Dictionary<string, JsonElement>>("""{"files": 3}"""),
    };

    private static string Wire(InternalCellDecision? decision) => BrainCellWire.Serialize(decision!);

    private static InternalCellDirectiveResponse ChildOf(InternalCellDirectiveResponse parent)
    {
        var c = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        return new() { ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(c.Step) };
    }

    private static IEnumerable<TestCaseData> Gates()
    {
        yield return new TestCaseData(""" "routes": {"pass": "next"} """, new[] { "expires_at_ms", "options" }).SetArgDisplayNames("with a deadline");
        yield return new TestCaseData(""" "timeout": "none", "binds": "plan" """, new[] { "\"expires_at_ms\":0", "\"binds\"" }).SetArgDisplayNames("no deadline, for a locked plan");
        yield return new TestCaseData(""" "human_approval_question": {"fill": "Tidy {draft.files} files?"}, "reads_stages": ["draft"] """,
            new[] { "question_fill", "reads_stages" }).SetArgDisplayNames("a question to fill");
        yield return new TestCaseData(""" "questions_from": {"stage": "draft", "field": "questions", "dedupe": true}, "reads_stages": ["draft"] """,
            new[] { "questions_from", "reads_stages", "\"answer_stays_local\":true" }).SetArgDisplayNames("questions from local output");
    }

    [TestCaseSource(nameof(Gates))]
    public async Task The_listed_wait_is_the_one_next_step_answered(string gate, string[] has)
    {
        var start = await StartAsync(SampleSubFlows.File("plan", Flow(""" "hashes": ["plan"] """, Draft, Gate("g", gate), S("c"))));
        var next = await _cell.NextAsync(start, "draft", Drafted());

        next.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        foreach (var field in has) Wire(next.Decision).Should().Contain(field);
        var run = (await ActiveAsync()).Should().ContainSingle().Subject;
        Wire(run.Decision).Should().Be(Wire(next.Decision));
        (run.WaitingFor, run.BookmarkToken).Should().Be(("human", next.BookmarkToken));
    }

    [Test]
    public async Task A_waiting_grandchild_is_listed_with_its_wait_and_to_its_own_seat_only()
    {
        var root = await StartAsync(
            SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-mid"))),
            SampleSubFlows.File("sample-mid", Flow("", S("look"), SampleSubFlows.Sub("deep", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("look"), Gate("ok", """ "timeout": "none" """))));
        root = await _cell.NextAsync(root, "first", Done());
        var mid = await _cell.NextAsync(ChildOf(root), "look", Done());
        var wait = await _cell.NextAsync(ChildOf(mid), "look", Done());

        var run = (await ActiveAsync()).Should().ContainSingle("children are listed under their root").Subject;
        run.ElsaInstanceId.Should().Be(root.ElsaInstanceId);
        var listedMid = run.Children.Should().ContainSingle().Subject;
        listedMid.ElsaInstanceId.Should().Be(mid.ElsaInstanceId);
        var leaf = listedMid.Children.Should().ContainSingle().Subject;
        (leaf.ElsaInstanceId, leaf.BookmarkToken).Should().Be((wait.ElsaInstanceId, wait.BookmarkToken));
        Wire(leaf.Decision).Should().Be(Wire(wait.Decision));
        foreach (var states in new[] { run.ChildStates, listedMid.ChildStates })
            states.Should().ContainSingle().Which.State.Should().Be(ChildRunState.WaitingForPerson);

        foreach (var (tenant, seat) in new[] { ("tenant-d15", "seat-other"), ("tenant-other", "seat-d15") })
            (await ActiveAsync(new InternalCaller { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = Pool }))
                .Should().BeEmpty($"{tenant}/{seat} owns neither the run nor its children");
    }
}
