using Elsa.Common;
using Elsa.Common.Multitenancy;
using Elsa.Common.Multitenancy.EventHandlers;
using Elsa.Common.RecurringTasks;
using Elsa.Extensions;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Tests.Workflows;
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
