using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Endpoints;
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
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("list"),
                Each("each", "list", """ "allowed_tools": ["bash"], "max_retries": 2, "on_fail": {"goto": "undo"} """, """, "max": 3"""),
                Each("undo", "each", """ "allowed_tools": ["bash"], "only_on_fail": true """))));
        var started = await TryStartAsync("for_each");
        started.Ok.Should().BeTrue($"start failed: {started.StatusCode} {started.Error}");
        return started.Value!;
    }

    private async Task CellAsync(params BrainFlowFile[] flows) => _cell = await BuildCellAsync(Pool, flows);

    private Task<BrainCellResult<InternalCellDirectiveResponse>> TryStartAsync(string? capability, string? runId = null)
    {
        var r = StartRequest("plan", Pool);
        if (capability is not null) r.Capabilities!.Add(capability);
        return _cell.Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId ?? r.RunId, Caller = r.Caller, WorkflowId = r.WorkflowId, Issue = r.Issue, ProtocolVersion = r.ProtocolVersion,
            Capabilities = r.Capabilities, RunContext = r.RunContext,
        }, default));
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
    public async Task A_receipt_with_a_field_written_twice_does_not_reach_the_run()
    {
        var at = await StartAsync();
        at = await _cell.NextAsync(at, "list", Receipt());
        var body = BrainCellWire.Serialize(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, StepSeq = 2,
            StageId = "each", Receipt = Receipt(Items("ok", "failed")),
        });
        const string failed = "\"status\":\"failed\"";
        body.Should().Contain(failed);
        var http = new DefaultHttpContext { RequestServices = new ServiceCollection().AddLogging().BuildServiceProvider() };
        http.Response.Body = new MemoryStream();
        http.Items[BrainCellAuthFilter.BodyItem] = System.Text.Encoding.UTF8.GetBytes(
            body.Replace(failed + ",\"reason_code\":\"failed\"", failed + ",\"status\":\"succeeded\""));
        http.Items[BrainCellAuthFilter.TenantItem] = Caller(Pool).TenantId;

        using var scope = _cell.Services.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var result = await BrainCellEndpoints.NextStep(http, bridge, new BrainCellOptions { Pool = Pool }, default);
        await result.ExecuteAsync(http);
        http.Response.StatusCode.Should().Be(400);
        System.Text.Encoding.UTF8.GetString(((MemoryStream)http.Response.Body).ToArray()).Should().Contain("invalid_body");

        // The step still waits for its answer.
        (await _cell.NextAsync(at, "each", Receipt(Items("ok", "ok")))).Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    private async Task RefusedAsync(string? runId = null)
    {
        var refused = await TryStartAsync(null, runId);
        (refused.StatusCode, refused.Error).Should().Be((422, "client_update_required"));
    }

    private async Task<int> RunsAsync()
    {
        using var scope = _cell.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindManyAsync(new WorkflowInstanceFilter())).Count();
    }

    [Test]
    public async Task A_client_that_does_not_know_the_field_starts_no_run()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("list"), Each("each", "list"))));
        await RefusedAsync();
        (await RunsAsync()).Should().Be(0);
        (await TryStartAsync("for_each", "run-1")).Ok.Should().BeTrue();
        // Asking for the same run again hands out its step, so it needs the capability too.
        await RefusedAsync("run-1");
        (await TryStartAsync("for_each", "run-1")).Ok.Should().BeTrue();
        (await RunsAsync()).Should().Be(1);
    }

    [Test]
    public async Task The_field_in_a_child_or_its_child_counts_too()
    {
        await CellAsync(
            SampleSubFlows.File("plan", Flow("", S("first"), SampleSubFlows.Sub("run", "sample-mid"))),
            SampleSubFlows.File("sample-mid", Flow("", S("look"), SampleSubFlows.Sub("run", "sample-child"))),
            SampleSubFlows.File("sample-child", Flow("", S("list"), Each("each", "list"))));
        await RefusedAsync();
        (await RunsAsync()).Should().Be(0);
        (await TryStartAsync("for_each")).Ok.Should().BeTrue();
    }

    [Test]
    public async Task A_flow_without_the_field_asks_nothing_new_of_a_client()
    {
        await CellAsync(SampleSubFlows.File("plan", Flow("", S("a"))));
        (await TryStartAsync(null)).Ok.Should().BeTrue();
    }

    [Test]
    public async Task A_partial_failure_is_undone_and_not_repeated()
    {
        var at = await StartAsync();
        at = await _cell.NextAsync(at, "list", Receipt());
        at = await _cell.NextAsync(at, "each", Receipt(Items("ok", "unknown", "skipped")));
        (StepOf(at).StageId, StepOf(at).ForEach!.FromStage).Should().Be(("undo", "each"));

        var end = (await _cell.NextAsync(at, "undo", Receipt(Items("ok", "ok", "skipped")))).Decision.Should().BeOfType<InternalCellDecision.Escalate>().Subject;
        BrainCellWire.Serialize<InternalCellDecision>(end).Should().Contain("failed_and_undone").And.NotContain("target-");

        var events = await _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(Pool), ElsaInstanceId = at.ElsaInstanceId }, default));
        BrainCellWire.Serialize(events.Value!).Should().NotContain("target-");
    }
}
