using System.Collections.Concurrent;
using Elsa.Common;
using Elsa.Common.Services;
using Elsa.Scheduling;
using Elsa.Scheduling.Schedules;
using Elsa.Scheduling.Services;
using Elsa.Scheduling.Tasks;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Exceptions;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.Activities.Tests.Scheduling;

[TestFixture]
public class SingleFireSchedulerTests
{
    private static readonly TimeSpan Settle = TimeSpan.FromMilliseconds(300);
    private ServiceProvider _services = null!;
    private SingleFireScheduler _scheduler = null!;
    private Mock<IWorkflowClient> _client = null!;
    private int _resumes;

    [SetUp]
    public void SetUp()
    {
        _resumes = 0;
        _client = new Mock<IWorkflowClient>();
        var runtime = new Mock<IWorkflowRuntime>();
        runtime.Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_client.Object);
        _services = new ServiceCollection().AddSingleton(runtime.Object).BuildServiceProvider();
        var clock = new SystemClock();
        _scheduler = new SingleFireScheduler(
            _services.GetRequiredService<IServiceScopeFactory>(), new CronosCronParser(clock), clock, NullLogger<SingleFireScheduler>.Instance)
        {
            RetryDelay = TimeSpan.FromMilliseconds(20),
        };
    }

    [TearDown]
    public async Task TearDown()
    {
        _scheduler.Dispose();
        await _services.DisposeAsync();
    }

    [Test]
    public async Task ManyOverdueTasks_EachRunOnce()
    {
        var ran = new ConcurrentDictionary<int, int>();
        for (var i = 0; i < 2000; i++)
        {
            var n = i;
            await _scheduler.ScheduleAsync($"t{n}", Run(() => ran.AddOrUpdate(n, 1, (_, c) => c + 1)), In(TimeSpan.FromHours(-1)));
        }

        await ElsaRuntimeHarness.UntilAsync(() => ran.Count == 2000, "every task to run");
        await Task.Delay(Settle);
        ran.Values.Should().OnlyContain(c => c == 1);
    }

    [TestCase(-1000)]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(250)]
    public async Task ATask_RunsOnce_AndNotEarly(int dueInMs)
    {
        var due = DateTimeOffset.UtcNow.AddMilliseconds(dueInMs);
        var ranAt = new ConcurrentQueue<DateTimeOffset>();
        await _scheduler.ScheduleAsync("t", Run(() => ranAt.Enqueue(DateTimeOffset.UtcNow)), new SpecificInstantSchedule(due));

        await ElsaRuntimeHarness.UntilAsync(() => !ranAt.IsEmpty, "the task to run");
        await Task.Delay(Settle);
        ranAt.Should().ContainSingle().Which.Should().BeOnOrAfter(due);
    }

    [Test]
    public async Task ATask_FurtherAwayThanATimerCanWait_IsAccepted()
    {
        var ran = 0;
        await _scheduler.ScheduleAsync("t", Run(() => ran++), In(TimeSpan.FromDays(90)));
        await Task.Delay(Settle);
        ran.Should().Be(0);
    }

    [Test]
    public async Task ATaskScheduledAgainUnderItsName_ReplacesTheFirst()
    {
        var ran = new ConcurrentQueue<string>();
        await _scheduler.ScheduleAsync("t", Run(() => ran.Enqueue("first")), In(TimeSpan.FromMilliseconds(100)));
        await _scheduler.ScheduleAsync("t", Run(() => ran.Enqueue("second")), In(TimeSpan.FromMilliseconds(150)));

        await Task.Delay(TimeSpan.FromMilliseconds(150) + Settle);
        ran.Should().Equal("second");
    }

    [Test]
    public async Task AClearedTask_DoesNotRun()
    {
        var ran = 0;
        await _scheduler.ScheduleAsync("by-name", Run(() => ran++), In(TimeSpan.FromMilliseconds(100)));
        await _scheduler.ScheduleAsync("by-key", Run(() => ran++), In(TimeSpan.FromMilliseconds(100)), ["key"]);
        await _scheduler.ClearScheduleAsync("by-name");
        await _scheduler.ClearScheduleAsync(["key"]);

        await Task.Delay(TimeSpan.FromMilliseconds(100) + Settle);
        ran.Should().Be(0);
    }

    /// <summary>A resume unschedules its own bookmark half way through.</summary>
    [Test]
    public async Task ATaskClearedWhileItRuns_IsNotCancelled()
    {
        var finished = new TaskCompletionSource<bool>();
        await _scheduler.ScheduleAsync("t", new DelegateTask(async context =>
        {
            await _scheduler.ClearScheduleAsync("t");
            await Task.Delay(50);
            finished.SetResult(context.CancellationToken.IsCancellationRequested);
        }), In(TimeSpan.Zero));

        (await finished.Task.WaitAsync(TimeSpan.FromSeconds(10))).Should().BeFalse();
    }

    [Test]
    public async Task AResumeThatIsCancelledOrFails_IsTriedAgainUntilItWorks()
    {
        Resumes(async attempt =>
        {
            await _scheduler.ClearScheduleAsync("bookmark"); // the bookmark goes before the run is saved
            if (attempt == 1) throw new TaskCanceledException();
            if (attempt == 2) throw new TimeoutException("The database is away.");
        });
        await _scheduler.ScheduleAsync("bookmark", Resume(), In(TimeSpan.FromSeconds(-1)));

        await ElsaRuntimeHarness.UntilAsync(() => _resumes == 3, "the third attempt");
        await Task.Delay(Settle);
        _resumes.Should().Be(3, "it worked the third time");
    }

    [Test]
    public async Task AResumeOfADeletedRun_IsNotTriedAgain()
    {
        Resumes(_ => throw new WorkflowInstanceNotFoundException("gone", "run"));
        await _scheduler.ScheduleAsync("bookmark", Resume(), In(TimeSpan.Zero));

        await ElsaRuntimeHarness.UntilAsync(() => _resumes == 1, "the attempt");
        await Task.Delay(Settle);
        _resumes.Should().Be(1);
    }

    [Test]
    public async Task ARecurringTask_KeepsGoingAfterAFailure_UntilItIsCleared()
    {
        var ran = 0;
        await _scheduler.ScheduleAsync("t", Run(() =>
        {
            if (Interlocked.Increment(ref ran) == 1) throw new InvalidOperationException("first");
        }), new RecurringSchedule(DateTimeOffset.UtcNow.AddMilliseconds(1), TimeSpan.FromMilliseconds(50)));

        await ElsaRuntimeHarness.UntilAsync(() => ran >= 3, "the third run");
        await _scheduler.ClearScheduleAsync("t");
        await Task.Delay(50);
        var before = ran;
        await Task.Delay(Settle);
        ran.Should().Be(before);
    }

    [Test]
    public async Task ACronTask_RunsOncePerOccurrence()
    {
        var seconds = new ConcurrentQueue<long>();
        await _scheduler.ScheduleAsync("t", Run(() => seconds.Enqueue(DateTimeOffset.UtcNow.ToUnixTimeSeconds())), new CronSchedule("* * * * * *"));

        await ElsaRuntimeHarness.UntilAsync(() => seconds.Count >= 3, "three occurrences");
        seconds.Should().OnlyHaveUniqueItems();
    }

    private static SpecificInstantSchedule In(TimeSpan delay) => new(DateTimeOffset.UtcNow + delay);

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
            await attempt(Interlocked.Increment(ref _resumes));
            return new RunWorkflowInstanceResponse();
        });
}
