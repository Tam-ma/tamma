using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A step can wait for a person in a card on the computer, which the cell does not see. While the client says so, no
/// clean-up ends the run, the part it is in or the runs above it. When the wait is over, the deadlines count again from then.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellStepWaitTests
{
    private ServiceProvider _provider = null!;
    private MovableClock _clock = null!;

    [SetUp]
    public async Task SetUp()
    {
        _clock = new MovableClock();
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32] });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        services.AddSingleton<DesktopCellRetentionMetrics>();
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);
        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [TestCase(false)]
    [TestCase(true)]
    public async Task A_step_that_waits_for_a_person_is_never_ended_and_the_time_counts_again_after_it(bool inAPart)
    {
        var (root, at) = inAPart ? await InAPartAsync() : await AtAStepAsync();
        (await ReportAsync(at, true)).Decision.Should().BeOfType<InternalCellDecision.Execute>("the step is as it was");
        foreach (var hours in new[] { 2, 25, 47, 167, 2000 })
        {
            _clock.To(hours);
            (await SweepAsync()).Should().Be((0, 0L), $"{hours} hours");
        }

        (await ReportAsync(at, false)).BookmarkToken.Should().Be(at.BookmarkToken);
        _clock.To(2023);
        (await SweepAsync()).Should().Be((0, 0L), "the 24 hours start at the end of the wait");
        _clock.To(2025);
        (await SweepAsync()).Should().Be((1, 0L), "after that it is a quiet run like any other");

        var ended = await AskAsync(root, null);
        ended.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason
            .Should().Match<HaltReason>(r => r.Code == HaltCode.RunExpired && r.ReasonCode == HaltReason.NoNews && r.Message.Contains("no news"));
        BrainCellWire.Serialize(ended).Should().Contain("\"reason_code\":\"no_news\"");
    }

    [Test]
    public async Task The_receipt_ends_the_wait_when_the_report_of_its_end_got_lost()
    {
        var (_, at) = await AtAStepAsync();
        await ReportAsync(at, true);
        _clock.To(400);

        var next = await StepAsync(at, "plan");

        (await PropertyAsync(at, DesktopStepMailbox.StepWaitProperty)).Should().BeNull();
        _clock.To(423);
        (await SweepAsync()).Should().Be((0, 0L), "its age counts from the receipt, not from the start");
        // A late "the wait is over" for the step before changes nothing.
        var late = await Bridge(b => b.RespondAsync(Resume(at, false), default));
        (late.StatusCode, late.Error).Should().Be((409, "stale_bookmark"));
        _clock.To(425);
        (await SweepAsync()).Closed.Should().Be(1);
        next.BookmarkToken.Should().NotBe(at.BookmarkToken);
    }

    [Test]
    public async Task Each_report_can_be_sent_twice_and_the_first_time_counts()
    {
        var (_, at) = await AtAStepAsync();
        await ReportAsync(at, true);
        var since = _clock.GetUtcNow().ToUnixTimeMilliseconds();
        _clock.To(30);
        await ReportAsync(at, true);
        // An ordinary resume, after a restart of the computer, says nothing about the card.
        await AskAsync(at, null);
        (await ActiveAsync()).StepWaitsSinceMs.Should().Be(since);
        var open = await OpenAsync();
        (open.WaitsForPerson, open.WaitingFor, open.WaitingSinceMs, open.WaitKind).Should().Be((true, "step", since, null));

        await ReportAsync(at, false);
        (await StoredAsync(at.ElsaInstanceId)).UpdatedAt.Should().BeCloseTo(_clock.GetUtcNow(), TimeSpan.FromSeconds(1));
        var over = await PropertyAsync(at, DesktopStepMailbox.AnsweredAtProperty);
        _clock.To(31);
        await ReportAsync(at, false);
        (await PropertyAsync(at, DesktopStepMailbox.AnsweredAtProperty)).Should().Be(over);
        (await ActiveAsync()).StepWaitsSinceMs.Should().BeNull();
        (await OpenAsync()).WaitsForPerson.Should().BeFalse();
    }

    [Test]
    public async Task A_part_that_waits_shows_on_the_whole_run_and_a_cancel_ends_both()
    {
        var (root, child) = await InAPartAsync();
        await ReportAsync(child, true);
        var since = _clock.GetUtcNow().ToUnixTimeMilliseconds();

        (await ActiveAsync()).Children!.Count(c => c.StepWaitsSinceMs == since).Should().Be(1);
        var open = await OpenAsync();
        (open.WaitsForPerson, open.WaitingFor, open.WaitingSinceMs).Should().Be((true, "children", since));

        var cancelled = await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = open.RunId, Caller = Caller() }, default));
        cancelled.Ok.Should().BeTrue(cancelled.Error);
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>().Which.Reason.ReasonCode.Should().BeNull();
        (await StatusAsync(child)).Should().Be(WorkflowStatus.Finished);
        _clock.To(48);
        (await SweepAsync()).Deleted.Should().BeGreaterThan(0, "a cancelled run is cleaned up as usual");
    }

    [Test]
    public async Task Only_a_step_can_wait_like_this_and_a_client_that_gives_up_does_not_end_it()
    {
        var (root, child) = await InAPartAsync();
        // The parent is at its parts, not at a step.
        var atParts = await Bridge(b => b.RespondAsync(Resume(root, true), default));
        (atParts.StatusCode, atParts.Error).Should().Be((409, "not_resumable"));
        var answer = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken,
            WaitId = "w", Choice = "approve", StepWaitsForPerson = true,
        }, default));
        (answer.StatusCode, answer.Error).Should().Be((400, "invalid_response"));

        await ReportAsync(child, true);
        foreach (var at in new[] { child, root })
        {
            var expired = await Bridge(b => b.RespondAsync(Resume(at, null, expired: true), default));
            (expired.StatusCode, expired.Error).Should().Be((409, "awaiting_human"));
        }
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<(InternalCellDirectiveResponse Root, InternalCellDirectiveResponse At)> AtAStepAsync()
    {
        var at = await StartAsync();
        return (at, at);
    }

    private async Task<(InternalCellDirectiveResponse Root, InternalCellDirectiveResponse At)> InAPartAsync()
    {
        var root = await StepAsync(await StartAsync("fanout:2"), "plan");
        var child = root.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children[0];
        return (root, new InternalCellDirectiveResponse
        {
            ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "x", PackVersion = "x",
            Decision = new InternalCellDecision.Execute(child.Step),
        });
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(params string[] labels)
        => await Saved(await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = "run-" + Guid.NewGuid().ToString("N")[..8], Caller = Caller(), WorkflowId = DesktopCyclePolicy.RootWorkflowId,
            Issue = new IssueContext { Title = "t", Summary = string.Empty, Labels = labels.Append("tamma:chore").ToList(), Language = "csharp" },
            ProtocolVersion = "v2",
        }, default)));

    private async Task<InternalCellDirectiveResponse> StepAsync(InternalCellDirectiveResponse at, string stage)
        => await Saved(await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken, StepSeq = 1, StageId = stage,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
            },
        }, default)));

    private Task<InternalCellDirectiveResponse> ReportAsync(InternalCellDirectiveResponse at, bool waits) => AskAsync(at, waits);

    private async Task<InternalCellDirectiveResponse> AskAsync(InternalCellDirectiveResponse at, bool? waits)
    {
        var result = await Bridge(b => b.RespondAsync(Resume(at, waits), default));
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private static InternalCellRespondRequest Resume(InternalCellDirectiveResponse at, bool? waits, bool expired = false) => new()
    {
        RunId = "run-1", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
        ResumeState = ResumeState.Suspended, StepWaitsForPerson = waits, Expired = expired,
    };

    /// <summary>A step that ran is stamped with the real time; the sweeps read the test's clock.</summary>
    private async Task<InternalCellDirectiveResponse> Saved(BrainCellResult<InternalCellDirectiveResponse> result)
    {
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        using var scope = _provider.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        await store.UpdateUpdatedTimestampAsync(result.Value!.ElsaInstanceId, _clock.GetUtcNow());
        return result.Value;
    }

    private async Task<(int Closed, long Deleted)> SweepAsync()
    {
        var scopes = _provider.GetRequiredService<IServiceScopeFactory>();
        var options = _provider.GetRequiredService<BrainCellOptions>();
        var closed = await new BrainCellParkedRunService(scopes, options, _clock, NullLogger<BrainCellParkedRunService>.Instance).SweepOnceAsync(default);
        var deleted = await new DesktopCellRetentionService(scopes, options, _clock, _provider.GetRequiredService<DesktopCellRetentionMetrics>(),
            NullLogger<DesktopCellRetentionService>.Instance).SweepOnceAsync(default);
        return (closed, deleted);
    }

    private async Task<ActiveRunDto> ActiveAsync()
        => (await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default))).Value!.Runs.Single();

    private async Task<OpenRunDto> OpenAsync()
        => (await Bridge(b => b.OpenRunsAsync(new InternalCellOpenRunsRequest { Caller = Caller() }, default))).Value!.Runs.Single();

    private async Task<string?> PropertyAsync(InternalCellDirectiveResponse at, string name)
        => (await StoredAsync(at.ElsaInstanceId)).WorkflowState.Properties.TryGetValue(name, out var value) ? value?.ToString() : null;

    private async Task<WorkflowStatus> StatusAsync(InternalCellDirectiveResponse at) => (await StoredAsync(at.ElsaInstanceId)).Status;

    private async Task<Elsa.Workflows.Management.Entities.WorkflowInstance> StoredAsync(string id)
    {
        using var scope = _provider.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>().FindAsync(new WorkflowInstanceFilter { Id = id }))!;
    }

    private static InternalCaller Caller() => new() { TenantId = "tenant-a", SeatId = "seat-1", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private sealed class MovableClock : TimeProvider
    {
        private readonly DateTimeOffset _start = DateTimeOffset.UtcNow;
        private double _hours;
        public void To(double hours) => _hours = hours;
        public override DateTimeOffset GetUtcNow() => _start.AddHours(_hours);
    }
}
