using System.Reflection;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Entities;
using Elsa.Workflows.Management.Filters;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.BrainCellCatalogFlowTests;
using static Tamma.Activities.Tests.BrainCell.BrainCellRoutesTests;
using static Tamma.Activities.Tests.BrainCell.SampleSubFlows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>404 <c>unknown_instance</c> tells a client that its run is gone, so it is only for that.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellRunLoadTests
{
    private const CellPool Pool = CellPool.Desktop;
    private TestCell _cell = null!;
    private InternalCellDirectiveResponse _at = null!;

    [SetUp]
    public async Task SetUp()
    {
        FailingStore.Failures = 0;
        _cell = await BuildCellAsync(Pool, new[] { SampleSubFlows.File("plan", Flow("", S("a"), Sub("run", "sample-child", Plain), S("b"))), Leaf() }, change: FailingStore.Add);
        var start = await _cell.Bridge(b => b.StartAsync(StartRequest("plan", Pool), default));
        start.Ok.Should().BeTrue(start.Error);
        _at = start.Value!;
    }

    [TearDown]
    public async Task TearDown() => await _cell.DisposeAsync();

    private static StepReceipt Done => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer };

    /// <summary>Every endpoint that loads a run; the ones that change nothing come first.</summary>
    private Dictionary<string, Func<Task<(bool Ok, int Status, string? Error)>>> Calls(InternalCaller caller, string id)
    {
        Func<Task<(bool, int, string?)>> Call<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
            => async () => await _cell.Bridge(call) is var r ? (r.Ok, r.StatusCode, r.Error) : default;
        return new()
        {
            ["events"] = Call(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = caller, ElsaInstanceId = id }, default)),
            ["resume"] = Call(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run", Caller = caller, ElsaInstanceId = id, BookmarkToken = _at.BookmarkToken, ResumeState = ResumeState.Interrupted,
            }, default)),
            ["next-step"] = Call(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run", Caller = caller, ElsaInstanceId = id, BookmarkToken = _at.BookmarkToken, StepSeq = 1, StageId = "a", Receipt = Done,
            }, default)),
            ["cancel"] = Call(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = caller, ElsaInstanceId = id }, default)),
        };
    }

    private async Task AllAnswerAsync(InternalCaller caller, string id, int status, string error)
    {
        foreach (var (name, call) in Calls(caller, id)) (await call()).Should().Be((false, status, error), name);
    }

    [Test]
    public Task A_run_that_is_not_there_is_unknown() => AllAnswerAsync(Caller(Pool), "no-such-run", 404, "unknown_instance");

    [Test]
    public Task A_run_of_another_seat_or_tenant_is_unknown()
        => Task.WhenAll(
            AllAnswerAsync(new() { TenantId = "tenant-d15", SeatId = "another-seat", SeatTier = SeatTier.Pro, Pool = Pool }, _at.ElsaInstanceId, 404, "unknown_instance"),
            AllAnswerAsync(new() { TenantId = "another-tenant", SeatId = "seat-d15", SeatTier = SeatTier.Pro, Pool = Pool }, _at.ElsaInstanceId, 404, "unknown_instance"));

    [Test]
    public async Task A_store_that_fails_once_does_not_end_the_run()
    {
        foreach (var (name, call) in Calls(Caller(Pool), _at.ElsaInstanceId))
        {
            FailingStore.Failures = 1;
            (await call()).Should().Be((false, 503, "instance_unavailable"), name);
            (await call()).Ok.Should().BeTrue($"{name} works again");
        }
    }

    [Test]
    public async Task A_child_that_cannot_be_loaded_is_not_a_wrong_child()
    {
        var parent = await _cell.NextAsync(_at, "a", Done);
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        (await _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, StepSeq = 1, StageId = "look", Receipt = Done,
        }, default))).Ok.Should().BeTrue();
        Task<BrainCellResult<InternalCellDirectiveResponse>> JoinAsync() => _cell.Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = parent.ElsaInstanceId, BookmarkToken = parent.BookmarkToken, StepSeq = 2, StageId = "run", Receipt = Done,
            Children = new() { new InternalChildResult { ElsaInstanceId = child.ElsaInstanceId, Outcome = ChildOutcome.Completed } },
        }, default));

        (FailingStore.Failures, FailingStore.Only) = (1, child.ElsaInstanceId);
        var failed = await JoinAsync();
        (failed.StatusCode, failed.Error).Should().Be((503, "instance_unavailable"));
        (await JoinAsync()).Ok.Should().BeTrue();
    }

    [Test]
    public async Task An_expired_run_whose_child_cannot_be_loaded_is_closed_on_the_next_try()
    {
        var parent = await _cell.NextAsync(_at, "a", Done);
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        Task<BrainCellResult<InternalCellDirectiveResponse>> ExpireAsync() => _cell.Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(Pool), ElsaInstanceId = parent.ElsaInstanceId, BookmarkToken = parent.BookmarkToken, ResumeState = ResumeState.Interrupted, Expired = true,
        }, default));

        (FailingStore.Failures, FailingStore.Only) = (1, child.ElsaInstanceId);
        var failed = await ExpireAsync();
        (failed.StatusCode, failed.Error).Should().Be((503, "instance_unavailable"));
        (await _cell.ExportStateAsync(child.ElsaInstanceId)).Status.Should().Be(Elsa.Workflows.WorkflowStatus.Running);
        (await ExpireAsync()).Ok.Should().BeTrue();
        (await _cell.ExportStateAsync(child.ElsaInstanceId)).Status.Should().Be(Elsa.Workflows.WorkflowStatus.Finished);
    }

    /// <summary>The unreadable list is kept as it was. The run goes on in a new one, and the answer says that the history is not whole.</summary>
    [TestCase("not json", 1u)]
    [TestCase("{}", 1u)]
    [TestCase("[null]", 1u)]
    [TestCase("""[{"seq":6,"at_ms":1,"kind":"a"},{"seq":7,"at_""", 8u)]
    public async Task Stored_events_that_cannot_be_read_are_kept_and_the_history_is_called_incomplete(string stored, uint goesOnAt)
    {
        (await EventsAsync()).HistoryIncomplete.Should().BeNull();
        await StoreAsync(stored);
        await NothingToShowAsync(stored);

        (await Calls(Caller(Pool), _at.ElsaInstanceId)["next-step"]()).Ok.Should().BeTrue("the run itself goes on");
        Kept("").Should().Be(stored);
        var answer = await EventsAsync();
        answer.HistoryIncomplete.Should().BeTrue();
        (answer.Events[0].Seq, answer.Events[0].Kind).Should().Be((goesOnAt, DesktopRunEventKinds.HistoryIncomplete));
        answer.Events.Should().HaveCountGreaterThan(1);
        answer.Events.Select(e => e.Seq).Should().BeInAscendingOrder().And.OnlyHaveUniqueItems();
        BrainCellWire.Serialize(answer).Should().Contain("\"history_incomplete\":true");

        // A second one gets its own place, and a run that ends keeps both.
        await StoreAsync("broken again");
        (await Calls(Caller(Pool), _at.ElsaInstanceId)["cancel"]()).Ok.Should().BeTrue();
        (Kept(""), Kept(":2")).Should().Be((stored, "broken again"));
        (await EventsAsync()).Events.Last().Kind.Should().Be(DesktopRunEventKinds.RunFinished);

        // A finished run has no next event: it gives the same answer each time.
        await StoreAsync(stored);
        await NothingToShowAsync(stored);
        await NothingToShowAsync(stored);

        async Task NothingToShowAsync(string text)
        {
            var nothing = await EventsAsync();
            nothing.Events.Should().BeEmpty();
            nothing.HistoryIncomplete.Should().BeTrue();
            DesktopStepMailbox.ExtractString((await _cell.ExportStateAsync(_at.ElsaInstanceId)).Properties[DesktopStepMailbox.EventsProperty]).Should().Be(text);
        }

        string? Kept(string suffix) => DesktopStepMailbox.ExtractString(
            _cell.ExportStateAsync(_at.ElsaInstanceId).GetAwaiter().GetResult().Properties[DesktopStepMailbox.UnreadableEventsProperty + suffix]);
    }

    [Test]
    public void The_log_names_the_run_and_not_what_was_stored()
    {
        var log = new Lines();
        var props = new Dictionary<string, object> { [DesktopStepMailbox.EventsProperty] = "private-text" };
        DesktopEventLedger.AppendTo(props, new DesktopRunEvent { AtMs = 5, Kind = DesktopRunEventKinds.RunFinished }, log, "run-1").Should().Be(2);
        log.Single().Should().StartWith("Error").And.Contain("run-1").And.NotContain("private-text");
        DesktopEventLedger.AppendTo(props, new DesktopRunEvent { AtMs = 6, Kind = DesktopRunEventKinds.RunFinished }, log, "run-1").Should().Be(3);
        log.Should().ContainSingle("the new list can be read");
    }

    private sealed class Lines : List<string>, Microsoft.Extensions.Logging.ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter) => Add($"{logLevel} {formatter(state, exception)}");
    }

    private async Task<RunEventsResponse> EventsAsync()
    {
        var result = await _cell.Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(Pool), ElsaInstanceId = _at.ElsaInstanceId }, default));
        result.Ok.Should().BeTrue(result.Error);
        return result.Value!;
    }

    /// <summary>Puts <paramref name="events"/> where the run keeps its events.</summary>
    private async Task StoreAsync(string events)
    {
        using var scope = _cell.Services.CreateScope();
        var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var instance = (await store.FindAsync(new WorkflowInstanceFilter { Id = _at.ElsaInstanceId }))!;
        instance.WorkflowState.Properties[DesktopStepMailbox.EventsProperty] = events;
        await store.SaveAsync(instance);
    }

    /// <summary>Fails the next reads of one run, or of any, as a database that is away for a moment.</summary>
    public class FailingStore : DispatchProxy
    {
        public static int Failures;
        public static string? Only;
        private IWorkflowInstanceStore _inner = null!;

        public static void Add(IServiceCollection services)
        {
            Only = null;
            var real = services.Last(d => d.ServiceType == typeof(IWorkflowInstanceStore));
            services.Remove(real);
            services.Add(new ServiceDescriptor(typeof(IWorkflowInstanceStore), sp =>
            {
                var proxy = Create<IWorkflowInstanceStore, FailingStore>();
                ((FailingStore)(object)proxy)._inner = (IWorkflowInstanceStore)(real.ImplementationFactory?.Invoke(sp) ?? ActivatorUtilities.CreateInstance(sp, real.ImplementationType!));
                return proxy;
            }, real.Lifetime));
        }

        protected override object? Invoke(MethodInfo? method, object?[]? args)
        {
            if (Failures > 0 && method!.ReturnType == typeof(ValueTask<WorkflowInstance?>) && (Only is null || args!.OfType<WorkflowInstanceFilter>().Any(f => f.Id == Only)))
            {
                Failures--;
                throw new TimeoutException("The database did not answer.");
            }
            return method!.Invoke(_inner, args);
        }
    }
}
