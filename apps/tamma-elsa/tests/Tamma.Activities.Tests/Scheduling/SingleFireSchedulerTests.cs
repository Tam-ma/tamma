using System.Collections.Concurrent;
using Elsa.Common;
using Elsa.Scheduling;
using Elsa.Scheduling.Schedules;
using Elsa.Scheduling.Services;
using Elsa.Scheduling.Tasks;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Exceptions;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.Activities.Tests.Scheduling;

[TestFixture]
public class SingleFireSchedulerTests
{
    private ManualTime _time = null!;
    private RecordingLogger _log = null!;
    private ServiceProvider _services = null!;
    private SingleFireScheduler _scheduler = null!;
    private Mock<IWorkflowClient> _client = null!;
    private int _resumes;

    [SetUp]
    public void SetUp()
    {
        _resumes = 0;
        _time = new ManualTime();
        _log = new RecordingLogger();
        _client = new Mock<IWorkflowClient>();
        var runtime = new Mock<IWorkflowRuntime>();
        runtime.Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_client.Object);
        _services = new ServiceCollection().AddSingleton(runtime.Object).BuildServiceProvider();
        _scheduler = SchedulerOn(_time);
    }

    [TearDown]
    public async Task TearDown()
    {
        _scheduler.Dispose();
        await _services.DisposeAsync();
    }

    /// <summary>On real timers: this is the case in which Elsa's scheduler ends the process.</summary>
    [Test]
    public async Task ManyOverdueTasks_EachRunOnce()
    {
        using var scheduler = SchedulerOn(TimeProvider.System);
        var ran = new ConcurrentDictionary<int, int>();
        for (var i = 0; i < 2000; i++)
        {
            var n = i;
            await scheduler.ScheduleAsync($"t{n}", Run(() => ran.AddOrUpdate(n, 1, (_, c) => c + 1)),
                new SpecificInstantSchedule(DateTimeOffset.UtcNow.AddHours(-1)));
        }

        await ElsaRuntimeHarness.UntilAsync(() => ran.Count == 2000, "every task to run");
        await Task.Delay(200); // room for a second tick
        ran.Values.Should().OnlyContain(c => c == 1);
    }

    [TestCase(-1000)]
    [TestCase(0)]
    public async Task ATaskDueNowOrOverdue_RunsOnceAtOnce(int dueInMs)
    {
        var ran = 0;
        await _scheduler.ScheduleAsync("t", Run(() => ran++), In(TimeSpan.FromMilliseconds(dueInMs)));

        _time.Advance(TimeSpan.Zero);
        ran.Should().Be(1);
        _time.Advance(TimeSpan.FromHours(1));
        ran.Should().Be(1);
    }

    /// <summary>90 days is longer than one .NET timer can wait.</summary>
    [TestCase(1)]
    [TestCase(250)]
    [TestCase(90 * 24 * 3600 * 1000L)]
    public async Task AFutureTask_RunsOnce_AndNotEarly(long dueInMs)
    {
        var ran = 0;
        await _scheduler.ScheduleAsync("t", Run(() => ran++), In(TimeSpan.FromMilliseconds(dueInMs)));

        _time.Advance(TimeSpan.FromMilliseconds(dueInMs - 1));
        ran.Should().Be(0);
        _time.Advance(TimeSpan.FromMilliseconds(1));
        ran.Should().Be(1);
        _time.Advance(TimeSpan.FromHours(1));
        ran.Should().Be(1);
    }

    [Test]
    public async Task ATaskScheduledAgainUnderItsName_ReplacesTheFirst()
    {
        var ran = new List<string>();
        await _scheduler.ScheduleAsync("t", Run(() => ran.Add("first")), In(TimeSpan.FromSeconds(1)));
        await _scheduler.ScheduleAsync("t", Run(() => ran.Add("second")), In(TimeSpan.FromSeconds(2)));

        _time.Advance(TimeSpan.FromSeconds(3));
        ran.Should().Equal("second");
    }

    [Test]
    public async Task AClearedTask_DoesNotRun()
    {
        var ran = new List<string>();
        await _scheduler.ScheduleAsync("by-name", Run(() => ran.Add("by-name")), In(TimeSpan.FromSeconds(1)));
        await _scheduler.ScheduleAsync("by-key", Run(() => ran.Add("by-key")), In(TimeSpan.FromSeconds(1)), ["key"]);
        await _scheduler.ScheduleAsync("kept", Run(() => ran.Add("kept")), In(TimeSpan.FromSeconds(1)), ["other"]);
        await _scheduler.ClearScheduleAsync("by-name");
        await _scheduler.ClearScheduleAsync(["key"]);

        _time.Advance(TimeSpan.FromSeconds(2));
        ran.Should().Equal("kept");
    }

    /// <summary>A resume unschedules its own bookmark half way through.</summary>
    [Test]
    public async Task ATaskClearedWhileItRuns_IsNotCancelled()
    {
        var cleared = new TaskCompletionSource();
        var cancelled = new TaskCompletionSource<bool>();
        await _scheduler.ScheduleAsync("t", new DelegateTask(async context =>
        {
            await cleared.Task;
            cancelled.SetResult(context.CancellationToken.IsCancellationRequested);
        }), In(TimeSpan.Zero));
        _time.Advance(TimeSpan.Zero);

        await _scheduler.ClearScheduleAsync("t");
        cleared.SetResult();
        (await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeFalse();
    }

    [Test]
    public async Task AResumeThatIsCancelledOrFails_IsTriedAgainUntilItWorks()
    {
        Resumes(async attempt =>
        {
            await _scheduler.ClearScheduleAsync("bookmark"); // the bookmark goes before the run is saved
            if (attempt == 1) throw new TaskCanceledException("private input");
            if (attempt == 2) throw new IOException("private input");
        });
        await _scheduler.ScheduleAsync("bookmark", Resume(), In(TimeSpan.FromSeconds(-1)));

        _time.Advance(TimeSpan.Zero);
        _resumes.Should().Be(1);
        _time.Advance(TimeSpan.FromSeconds(5));
        _resumes.Should().Be(2);
        _time.Advance(TimeSpan.FromSeconds(9));
        _resumes.Should().Be(2, "the delay doubles");
        _time.Advance(TimeSpan.FromHours(1));
        _resumes.Should().Be(3, "it worked the third time");

        _log.Lines.Should().HaveCount(2).And.OnlyContain(l => l.Contains("bookmark") && !l.Contains("private input"));
        _log.Lines[1].Should().Contain(nameof(IOException)).And.Contain(nameof(ResumeWorkflowTask), "the stack is logged");
    }

    [Test]
    public async Task AResumeOfADeletedRun_StopsItsSchedule([Values] bool recurring)
    {
        Resumes(_ => throw new WorkflowInstanceNotFoundException("gone", "run"));
        await _scheduler.ScheduleAsync("bookmark", Resume(), recurring ? new CronSchedule("* * * * * *") : In(TimeSpan.Zero));

        _time.Advance(TimeSpan.FromMinutes(1));
        _resumes.Should().Be(1);
    }

    [Test]
    public async Task ARecurringTask_KeepsGoingAfterAFailure_UntilItIsCleared()
    {
        var ran = 0;
        await _scheduler.ScheduleAsync("t", Run(() =>
        {
            if (++ran == 1) throw new InvalidOperationException("first");
        }), new RecurringSchedule(_time.GetUtcNow(), TimeSpan.FromSeconds(10)));

        _time.Advance(TimeSpan.FromSeconds(25));
        ran.Should().Be(3);
        await _scheduler.ClearScheduleAsync("t");
        _time.Advance(TimeSpan.FromMinutes(1));
        ran.Should().Be(3);
    }

    /// <summary>No interval, a negative one, or one shorter than the task takes: a second between runs.</summary>
    [TestCase(0, 0)]
    [TestCase(-5000, 0)]
    [TestCase(10, 500)]
    public async Task ARecurringTaskThatIsAlwaysLate_PausesASecond(int intervalMs, int takesMs)
    {
        var ranAt = new List<DateTimeOffset>();
        await _scheduler.ScheduleAsync("t", Run(() =>
        {
            _time.Skip(TimeSpan.FromMilliseconds(takesMs));
            ranAt.Add(_time.GetUtcNow());
        }), new RecurringSchedule(_time.GetUtcNow(), TimeSpan.FromMilliseconds(intervalMs)));

        _time.Advance(TimeSpan.FromSeconds(10));
        ranAt.Should().HaveCountGreaterThan(3);
        ranAt.Zip(ranAt.Skip(1), (a, b) => b - a).Should().OnlyContain(gap => gap == TimeSpan.FromMilliseconds(1000 + takesMs));
    }

    /// <summary>A timer can tick a moment early, when the occurrence it is for is still ahead.</summary>
    [Test]
    public async Task ACronTask_RunsOncePerOccurrence_EvenWhenTimersAreEarly()
    {
        _time.EarlyBy = TimeSpan.FromMilliseconds(1);
        var ranAt = new List<DateTimeOffset>();
        await _scheduler.ScheduleAsync("t", Run(() => ranAt.Add(_time.GetUtcNow())), new CronSchedule("* * * * * *"));

        _time.Advance(TimeSpan.FromSeconds(3));
        ranAt.Should().Equal(Enumerable.Range(1, 3).Select(n => ManualTime.Start.AddSeconds(n)));
    }

    [Test]
    public async Task Synchronously_blocking_callback_does_not_deadlock_scheduler_and_stop_honors_timeout()
    {
        using var scheduler = SchedulerOn(TimeProvider.System);
        using var started = new ManualResetEventSlim(false);
        using var releaseTask = new ManualResetEventSlim(false);
        using var releaseCancelCallback = new ManualResetEventSlim(false);

        try
        {
            await scheduler.ScheduleAsync("blocker", new DelegateTask(ctx =>
            {
                using var reg = ctx.CancellationToken.Register(() => releaseCancelCallback.Wait(TimeSpan.FromSeconds(10)));
                started.Set();
                releaseTask.Wait(TimeSpan.FromSeconds(10));
                return ValueTask.CompletedTask;
            }), new SpecificInstantSchedule(DateTimeOffset.UtcNow.AddMilliseconds(-50)));

            started.Wait(TimeSpan.FromSeconds(5)).Should().BeTrue("scheduled callback must begin executing");

            // While the callback is blocking synchronously, ScheduleAsync and ClearScheduleAsync must not deadlock on _gate.
            // Start the stopwatch and offload each call via Task.Run so even a synchronous block hits the short timeout.
            var schedSw = System.Diagnostics.Stopwatch.StartNew();
            await Task.Run(() => scheduler.ScheduleAsync("other", Run(() => { }), new SpecificInstantSchedule(DateTimeOffset.UtcNow.AddHours(1))).AsTask())
                .WaitAsync(TimeSpan.FromSeconds(2));
            await Task.Run(() => scheduler.ClearScheduleAsync("other").AsTask())
                .WaitAsync(TimeSpan.FromSeconds(2));
            schedSw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2));

            // StopAsync must honor its cancellation token even when both the task and its cancellation callback block synchronously.
            using var stopCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
            var sw = System.Diagnostics.Stopwatch.StartNew();
            var stopTask = Task.Run(() => scheduler.StopAsync(stopCts.Token));
            await FluentActions.Awaiting(() => stopTask.WaitAsync(TimeSpan.FromSeconds(2)))
                .Should().ThrowAsync<OperationCanceledException>();
            sw.Elapsed.Should().BeLessThan(TimeSpan.FromSeconds(2),
                "StopAsync must bound both cancellation dispatch and task drain by the caller's token");
        }
        finally
        {
            releaseCancelCallback.Set();
            releaseTask.Set();
        }
    }

    private SingleFireScheduler SchedulerOn(TimeProvider time) => new(
        _services.GetRequiredService<IServiceScopeFactory>(),
        new CronosCronParser(new ClockOn(time)), time, _log);

    private SpecificInstantSchedule In(TimeSpan delay) => new(_time.GetUtcNow() + delay);

    private static DelegateTask Run(Action action) => new(_ =>
    {
        action();
        return ValueTask.CompletedTask;
    });

    private static ResumeWorkflowTask Resume() => new(new ScheduleExistingWorkflowInstanceRequest { WorkflowInstanceId = "run", BookmarkId = "bookmark" });

    private void Resumes(Func<int, Task> attempt) => _client
        .Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
        .Returns(async () =>
        {
            await attempt(++_resumes);
            return new RunWorkflowInstanceResponse();
        });

    private sealed class ClockOn(TimeProvider time) : ISystemClock
    {
        public DateTimeOffset UtcNow => time.GetUtcNow();
    }

    private sealed class RecordingLogger : ILogger<SingleFireScheduler>
    {
        public List<string> Lines { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel level) => true;
        public void Log<TState>(LogLevel level, EventId id, TState state, Exception? ex, Func<TState, Exception?, string> format)
            => Lines.Add($"{format(state, ex)} {ex}");
    }

    /// <summary>Time that moves only when told to. A due timer's callback runs inside <see cref="Advance"/>.</summary>
    private sealed class ManualTime : TimeProvider
    {
        public static readonly DateTimeOffset Start = new(2026, 1, 1, 0, 0, 0, TimeSpan.Zero);
        private readonly List<ManualTimer> _timers = new();
        private DateTimeOffset _now = Start;

        /// <summary>How long before their time timers tick, for waits longer than this.</summary>
        public TimeSpan EarlyBy { get; set; }

        public override DateTimeOffset GetUtcNow() => _now;

        /// <summary>Moves the clock without ticking, as while a task runs.</summary>
        public void Skip(TimeSpan by) => _now += by;

        public void Advance(TimeSpan by)
        {
            var end = _now + by;
            while (_timers.Where(t => t.Due <= end).MinBy(t => t.Due) is { } next)
            {
                _timers.Remove(next);
                if (next.Due > _now) _now = next.Due;
                next.Tick();
            }
            if (end > _now) _now = end;
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            period.Should().Be(Timeout.InfiniteTimeSpan, "a repeating timer is what broke Elsa's scheduler");
            var timer = new ManualTimer(this, _now + (dueTime > EarlyBy ? dueTime - EarlyBy : dueTime), () => callback(state));
            _timers.Add(timer);
            return timer;
        }

        private sealed class ManualTimer(ManualTime time, DateTimeOffset due, Action tick) : ITimer
        {
            public DateTimeOffset Due => due;
            public void Tick() => tick();
            public void Dispose() => time._timers.Remove(this);
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
            public bool Change(TimeSpan dueTime, TimeSpan period) => throw new NotSupportedException();
        }
    }
}
