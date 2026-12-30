using Elsa.Common;
using Elsa.Common.Multitenancy;
using Elsa.Common.Multitenancy.EventHandlers;
using Elsa.Common.RecurringTasks;
using Elsa.Extensions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainFlows.Store;
using Tamma.ElsaServer.Scheduling;

namespace Tamma.Activities.Tests.Scheduling;

[TestFixture]
public class RecurringTaskErrorsTests
{
    /// <summary>Elsa's own services, timer and executor.</summary>
    [Test]
    public async Task A_recurring_task_that_fails_for_a_while_runs_again_and_recovers()
    {
        var task = new Recurring { Failures = 3 };
        await using var services = Services(s =>
        {
            s.AddSingleton<IRecurringTask>(task);
            s.Configure<RecurringTaskOptions>(o => o.Schedule.ConfigureTask<Recurring>(TimeSpan.FromMilliseconds(20)));
        });
        await using var scope = services.GetRequiredService<ITenantScopeFactory>().CreateScope(null);
        var timers = new StartRecurringTasks(services.GetRequiredService<RecurringTaskScheduleManager>(), NullLogger<StartRecurringTasks>.Instance);

        await timers.TenantActivatedAsync(new TenantActivatedEventArgs(Tenant.Default, scope, CancellationToken.None));
        try
        {
            await ElsaRuntimeHarness.UntilAsync(() => Volatile.Read(ref task.Completed) >= 2, "the task to recover");
        }
        finally
        {
            await timers.TenantDeactivatedAsync(new TenantDeactivatedEventArgs(Tenant.Default, scope, CancellationToken.None));
        }

        task.Failures.Should().Be(0);
    }

    [Test]
    public async Task An_error_of_a_recurring_task_does_not_reach_its_timer()
    {
        await using var services = Services();
        await using var scope = services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<ITaskExecutor>();

        await executor.Invoking(e => e.ExecuteTaskAsync(new Recurring { Failures = 1 }, default)).Should().NotThrowAsync();
    }

    /// <summary>It is retried for as long as it takes, so the log and the health answer say how long that is.</summary>
    [Test]
    public async Task A_task_that_keeps_failing_is_in_the_health_answer_until_it_works([Values] bool ready)
    {
        var log = new Lines();
        await using var services = Services(s => s.AddSingleton<ILoggerFactory>(log));
        await using var scope = services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<ITaskExecutor>();
        var failures = services.GetRequiredService<RecurringTaskFailures>();
        var seeding = new Tamma.ElsaServer.WorkflowSeedReadiness();
        var flows = new BrainFlowStoreState(new BrainFlowStoreOptions());
        if (ready)
        {
            seeding.MarkReady();
            flows.Activate(BrainFlowSet.Local(new[] { BrainCell.SampleSubFlows.File("plan", """{"stages":[{"stage_id":"first","title":"First","role":"developer","kind":"work"}]}""") }));
        }
        // The cell serves runs or not, as without the failures.
        System.Text.Json.Nodes.JsonNode Health()
        {
            var result = Tamma.ElsaServer.Endpoints.BrainCellEndpoints.Health(
                new Tamma.ElsaServer.BrainCell.BrainCellOptions { Enabled = true, Pool = Tamma.ElsaServer.BrainCell.CellPool.Desktop, CellId = "c", Key = new byte[32], PackVersion = "p" },
                flows, seeding, failures);
            ((Microsoft.AspNetCore.Http.IStatusCodeHttpResult)result).StatusCode.Should().Be(ready ? 200 : 503);
            var answer = System.Text.Json.JsonSerializer.SerializeToNode(((Microsoft.AspNetCore.Http.IValueHttpResult)result).Value)!;
            (answer["ready"]!.GetValue<bool>(), answer["reason"]?.GetValue<string>()).Should().Be((ready, ready ? null : "seeding"));
            return answer;
        }

        var before = Health();
        before.AsObject().ContainsKey("recurring_tasks_failing").Should().BeFalse();
        var task = new Recurring { Failures = 3 };
        for (var i = 1; i <= 3; i++)
        {
            await executor.ExecuteTaskAsync(task, default);
            var entry = Health()["recurring_tasks_failing"]!.AsArray().Should().ContainSingle().Subject!;
            (entry["task"]!.GetValue<string>(), entry["failures"]!.GetValue<long>()).Should().Be((nameof(Recurring), i));
            entry["since"]!.GetValue<DateTimeOffset>().Should().Be(failures.Now.Single().Since).And.BeCloseTo(DateTimeOffset.UtcNow, TimeSpan.FromMinutes(1));
            log.Text.Should().Contain($"{nameof(Recurring)} failed (TimeoutException), {i} times in a row since ").And.NotContain("does not answer");
        }

        await executor.ExecuteTaskAsync(task, default);
        Health().AsObject().ContainsKey("recurring_tasks_failing").Should().BeFalse();
        log.Text.Should().Contain($"{nameof(Recurring)} works again after 3 failures");
        await executor.ExecuteTaskAsync(task, default);
        log.Text.Split("works again").Should().HaveCount(2);
    }

    private sealed class Lines : ILoggerFactory, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _lines = new();
        public string Text => string.Join("\n", _lines);
        public ILogger CreateLogger(string categoryName) => this;
        public void AddProvider(ILoggerProvider provider) { }
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) => _lines.Enqueue(formatter(state, exception));
        public void Dispose() { }
    }

    [Test]
    public async Task An_error_during_the_start_still_stops_the_start()
    {
        await using var services = Services();
        await using var scope = services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<ITaskExecutor>();

        await executor.Invoking(e => e.ExecuteTaskAsync(new Startup(), default)).Should().ThrowAsync<TimeoutException>();
    }

    [Test]
    public async Task A_cancelled_recurring_task_is_still_seen_as_cancelled()
    {
        await using var services = Services();
        await using var scope = services.CreateAsyncScope();
        var executor = scope.ServiceProvider.GetRequiredService<ITaskExecutor>();

        await executor.Invoking(e => e.ExecuteTaskAsync(new Recurring(), new CancellationToken(true)))
            .Should().ThrowAsync<OperationCanceledException>();
    }

    /// <summary>It wraps what Elsa registered, so it must come after Elsa.</summary>
    [Test]
    public void The_server_registers_it_after_Elsa()
    {
        var program = File.ReadAllText(Path.Combine(ServerDirectory(), "Program.cs"));

        program.IndexOf("AddRecurringTaskErrors(builder.Services)", StringComparison.Ordinal)
            .Should().BeGreaterThan(program.IndexOf("AddElsa(", StringComparison.Ordinal));
        program.Should().Contain("AddElsa(");
    }

    private static string ServerDirectory()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            var server = Path.Combine(dir.FullName, "src", "Tamma.ElsaServer");
            if (Directory.Exists(server)) return server;
        }
        throw new DirectoryNotFoundException("src/Tamma.ElsaServer");
    }

    private static ServiceProvider Services(Action<IServiceCollection>? more = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddElsa();
        services.AddRecurringTaskErrors();
        more?.Invoke(services);
        return services.BuildServiceProvider();
    }

    private sealed class Recurring : RecurringTask
    {
        public int Failures;
        public int Completed;

        public override async Task ExecuteAsync(CancellationToken cancellationToken)
        {
            await Task.Yield();
            cancellationToken.ThrowIfCancellationRequested();
            if (Failures > 0)
            {
                Failures--;
                throw new TimeoutException("the database does not answer");
            }
            Interlocked.Increment(ref Completed);
        }
    }

    private sealed class Startup : IStartupTask
    {
        public Task ExecuteAsync(CancellationToken cancellationToken) => throw new TimeoutException("the database does not answer");
    }
}
