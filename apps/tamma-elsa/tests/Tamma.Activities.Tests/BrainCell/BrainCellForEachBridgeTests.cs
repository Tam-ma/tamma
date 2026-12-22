using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellForEachTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>Receipts of a <c>for_each</c> stage, on the real Elsa runtime through the bridge.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellForEachBridgeTests
{
    private const CellPool Pool = CellPool.Saas;
    private TestCell _cell = null!;

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    private async Task<InternalCellDirectiveResponse> StartAsync()
    {
        _cell = await BuildCellAsync(Pool, new[]
        {
            SampleSubFlows.File("plan", Flow("", S("list"),
                Each("each", "list", """ "allowed_tools": ["bash"], "max_retries": 2, "on_fail": {"goto": "undo"} """, """, "max": 3"""),
                Each("undo", "each", """ "allowed_tools": ["bash"], "only_on_fail": true """))),
        });
        var started = await _cell.Bridge(b => b.StartAsync(StartRequest("plan", Pool), default));
        started.Ok.Should().BeTrue($"start failed: {started.StatusCode} {started.Error}");
        return started.Value!;
    }

    private static StepReceipt Receipt(List<StepReceiptItem>? items = null)
        => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Items = items };

    private Task<BrainCellResult<InternalCellDirectiveResponse>> SendAsync(InternalCellDirectiveResponse at, string stage, StepReceipt receipt)
        => _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            StepSeq = 1, StageId = stage, Receipt = receipt,
        }, default));

    private static InternalStep StepOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;

    [Test]
    public async Task A_refused_list_leaves_the_run_where_it_was()
    {
        var at = await StartAsync();
        foreach (var items in new[] { Items(), Items("ok") })
        {
            var refused = await SendAsync(at, "list", Receipt(items));
            (refused.StatusCode, refused.Error).Should().Be((400, "unexpected_items"));
        }

        at = await _cell.NextAsync(at, "list", Receipt());
        StepOf(at).ForEach.Should().BeEquivalentTo(new { FromStage = "list", Max = 3, Mode = "sequential", OnError = "stop" });
        var broken = Items("ok", "ok");
        broken.RemoveAt(0);
        foreach (var items in new[] { broken, Items("ok", "ok", "ok", "ok"), Items("failed:some_text") })
        {
            var refused = await SendAsync(at, "each", Receipt(items));
            (refused.StatusCode, refused.Error).Should().Be((400, "invalid_items"));
        }

        (await _cell.NextAsync(at, "each", Receipt(Items("ok", "ok", "ok")))).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task A_partial_failure_is_undone_and_not_repeated()
    {
        var at = await StartAsync();
        at = await _cell.NextAsync(at, "list", Receipt());
        at = await _cell.NextAsync(at, "each", Receipt(Items("ok", "unknown", "skipped")));
        (StepOf(at).StageId, StepOf(at).ForEach!.FromStage).Should().Be(("undo", "each"));

        var end = (await _cell.NextAsync(at, "undo", Receipt(Items("ok", "ok")))).Decision.Should().BeOfType<InternalCellDecision.Escalate>().Subject;
        BrainCellWire.Serialize<InternalCellDecision>(end).Should().Contain("failed_and_undone").And.NotContain("target-");

        var events = await _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId }, default));
        BrainCellWire.Serialize(events.Value!).Should().NotContain("target-");
    }
}
