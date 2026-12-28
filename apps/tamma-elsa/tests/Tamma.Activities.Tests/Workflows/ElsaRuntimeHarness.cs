using Elsa.Scheduling;
using Elsa.Scheduling.Services;
using Elsa.Scheduling.Tasks;
using Elsa.Workflows;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.State;
using NUnit.Framework;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Hosting;
using Tamma.ElsaServer.Scheduling;
using ITask = Elsa.Scheduling.ITask;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// What the Elsa runtime host does at startup, for tests that build a bare
/// <see cref="ServiceProvider"/>: populate the registries (so
/// <c>WorkflowDefinitionHandle.ByDefinitionId</c> resolves coded workflows — without
/// it every run throws <c>WorkflowGraphNotFoundException</c>) and start the hosted
/// services (so the background dispatcher drains <c>DispatchWorkflow</c> children and
/// the background activity invoker runs <c>Kind=Task</c> activities).
/// </summary>
internal static class ElsaRuntimeHarness
{
    /// <summary>
    /// NUnit category of the full-runtime workflow suites. CI runs them in their own
    /// <c>workflow-exec</c> slice (.github/scripts/dotnet-test-run.sh) so the <c>other</c>
    /// slice stays under ~5 min; a plain local <c>dotnet test</c> runs them too.
    /// </summary>
    public const string Category = "WorkflowExecution";

    /// <summary>
    /// Wraps a test <see cref="ServiceProvider"/> so disposal cancels every scheduled task,
    /// waits for any in-flight scheduled callback to finish, and stops hosted services
    /// before the provider itself is disposed.
    /// </summary>
    internal sealed class Host(ServiceProvider provider) : IServiceProvider, IAsyncDisposable, IDisposable
    {
        private int _disposed;

        public object? GetService(Type serviceType) => provider.GetService(serviceType);

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            Exception? stopFailure = null;
            try
            {
                await StopAsync(provider).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                stopFailure = ex;
            }
            await provider.DisposeAsync().ConfigureAwait(false);
            if (stopFailure is not null)
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(stopFailure).Throw();
        }

        public void Dispose() => DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    /// <summary>
    /// Installs the draining scheduler wrapper (replacing Elsa's <see cref="LocalScheduler"/>
    /// with <see cref="SingleFireScheduler"/> when no custom scheduler was registered), builds
    /// the provider, populates registries, starts hosted services, and returns a <see cref="Host"/>
    /// that stops and drains all timers before disposing the provider.
    /// </summary>
    public static async Task<Host> StartHostAsync(IServiceCollection services)
    {
        WrapSchedulerForTestHost(services);
        var provider = services.BuildServiceProvider();
        try
        {
            await StartAsync(provider).ConfigureAwait(false);
            return new Host(provider);
        }
        catch
        {
            await StopAsync(provider).ConfigureAwait(false);
            await provider.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    public static void WrapSchedulerForTestHost(IServiceCollection services)
    {
        var existing = services.LastOrDefault(d => d.ServiceType == typeof(IScheduler));
        if (existing is null) return;
        if (existing.ImplementationType == typeof(DrainingTestScheduler)) return;

        // Replace Elsa's default LocalScheduler (which uses async-void System.Timers.Timer callbacks
        // and does not implement IDisposable) with SingleFireScheduler, matching Program.cs.
        if (existing.ImplementationType == typeof(LocalScheduler))
        {
            services.TryAddSingleton(TimeProvider.System);
            services.AddSingleFireScheduler();
            existing = services.Last(d => d.ServiceType == typeof(IScheduler));
        }

        services.Remove(existing);
        services.Add(new ServiceDescriptor(
            typeof(IScheduler),
            sp =>
            {
                var inner = existing switch
                {
                    { ImplementationInstance: IScheduler i } => i,
                    { ImplementationFactory: { } f } => (IScheduler)f(sp),
                    { ImplementationType: { } t } => (IScheduler)ActivatorUtilities.CreateInstance(sp, t),
                    _ => throw new InvalidOperationException($"Unsupported IScheduler registration: {existing}"),
                };
                return new DrainingTestScheduler(inner);
            },
            existing.Lifetime));
    }

    public static async Task StopAsync(IServiceProvider provider)
    {
        var scheduler = provider.GetService<IScheduler>() as DrainingTestScheduler;
        Exception? firstFailure = null;

        if (scheduler is not null)
        {
            try { await scheduler.StopAndDrainAsync().ConfigureAwait(false); }
            catch (Exception ex) { firstFailure ??= ex; }
        }

        var stopTimeout = scheduler?.DrainTimeout ?? DrainingTestScheduler.DefaultDrainTimeout;
        foreach (var hosted in provider.GetServices<IHostedService>().Reverse())
        {
            using var stopCts = new CancellationTokenSource(stopTimeout);
            try { await hosted.StopAsync(stopCts.Token).ConfigureAwait(false); }
            catch (Exception ex) { firstFailure ??= ex; }
        }

        if (scheduler is not null && firstFailure is null)
        {
            try { await scheduler.StopAndDrainAsync().ConfigureAwait(false); }
            catch (Exception ex) { firstFailure ??= ex; }
        }

        if (firstFailure is not null)
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(firstFailure).Throw();
    }

    internal sealed class DrainingTestScheduler(IScheduler inner) : IScheduler
    {
        public static readonly TimeSpan DefaultDrainTimeout = TimeSpan.FromSeconds(30);

        private readonly object _gate = new();
        private readonly HashSet<string> _names = new(StringComparer.Ordinal);
        private readonly Dictionary<string, int> _inFlightTypes = new(StringComparer.Ordinal);
        private bool _stopping;
        private int _inFlight;
        private TaskCompletionSource? _drained;

        internal TimeSpan DrainTimeout { get; set; } = DefaultDrainTimeout;

        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, CancellationToken cancellationToken = default)
            => ScheduleAsync(name, task, schedule, null, cancellationToken);

        public ValueTask ScheduleAsync(string name, ITask task, ISchedule schedule, IEnumerable<string>? keys, CancellationToken cancellationToken = default)
        {
            lock (_gate)
            {
                if (_stopping) return ValueTask.CompletedTask;
                _names.Add(name);
            }
            ITask tracked = task is ResumeWorkflowTask resumeTask
                ? new TrackedResumeWorkflowTask(this, resumeTask)
                : new TrackedTask(this, task);
            return keys is null
                ? inner.ScheduleAsync(name, tracked, schedule, cancellationToken)
                : inner.ScheduleAsync(name, tracked, schedule, keys, cancellationToken);
        }

        public ValueTask ClearScheduleAsync(string name, CancellationToken cancellationToken = default)
        {
            lock (_gate) _names.Remove(name);
            return inner.ClearScheduleAsync(name, cancellationToken);
        }

        public ValueTask ClearScheduleAsync(IEnumerable<string> keys, CancellationToken cancellationToken = default)
            => inner.ClearScheduleAsync(keys, cancellationToken);

        public async Task StopAndDrainAsync()
        {
            List<string> toClear;
            Task? wait;
            lock (_gate)
            {
                _stopping = true;
                toClear = _names.ToList();
                _names.Clear();
                if (_inFlight > 0)
                    _drained ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                wait = _drained?.Task;
            }

            foreach (var name in toClear)
                await inner.ClearScheduleAsync(name, CancellationToken.None).ConfigureAwait(false);

            if (inner is IDisposable disposable)
                disposable.Dispose();

            if (wait is not null)
            {
                try
                {
                    await wait.WaitAsync(DrainTimeout).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    string active;
                    lock (_gate)
                    {
                        active = string.Join(", ", _inFlightTypes
                            .OrderBy(kv => kv.Key, StringComparer.Ordinal)
                            .Select(kv => $"{kv.Key} x{kv.Value}"));
                    }
                    throw new TimeoutException(
                        $"Timed out after {DrainTimeout.TotalSeconds:0.###}s waiting for scheduled test-host task(s) to drain: [{active}].", ex);
                }
            }
        }

        private bool TryEnterRun(string taskType)
        {
            lock (_gate)
            {
                if (_stopping) return false;
                _inFlight++;
                _inFlightTypes[taskType] = _inFlightTypes.GetValueOrDefault(taskType) + 1;
                return true;
            }
        }

        private void ExitRun(string taskType)
        {
            lock (_gate)
            {
                _inFlight--;
                if (_inFlightTypes.TryGetValue(taskType, out var count))
                {
                    if (count <= 1) _inFlightTypes.Remove(taskType);
                    else _inFlightTypes[taskType] = count - 1;
                }
                if (_stopping && _inFlight == 0)
                    _drained?.TrySetResult();
            }
        }

        private sealed class TrackedResumeWorkflowTask(DrainingTestScheduler owner, ResumeWorkflowTask innerTask)
            : ResumeWorkflowTask(null!), ITask
        {
            async ValueTask ITask.ExecuteAsync(TaskExecutionContext context)
            {
                var taskType = innerTask.GetType().Name;
                if (!owner.TryEnterRun(taskType)) return;
                try
                {
                    await innerTask.ExecuteAsync(context).ConfigureAwait(false);
                }
                finally
                {
                    owner.ExitRun(taskType);
                }
            }
        }

        private sealed class TrackedTask(DrainingTestScheduler owner, ITask innerTask) : ITask
        {
            public async ValueTask ExecuteAsync(TaskExecutionContext context)
            {
                var taskType = innerTask.GetType().Name;
                if (!owner.TryEnterRun(taskType)) return;
                try
                {
                    await innerTask.ExecuteAsync(context).ConfigureAwait(false);
                }
                finally
                {
                    owner.ExitRun(taskType);
                }
            }
        }
    }

    public static ServiceProvider Start(ServiceProvider provider)
    {
        StartAsync(provider).GetAwaiter().GetResult();
        return provider;
    }

    public static async Task StartAsync(IServiceProvider provider)
    {
        await provider.GetRequiredService<IRegistriesPopulator>().PopulateAsync(CancellationToken.None);
        foreach (var hosted in provider.GetServices<IHostedService>())
            await hosted.StartAsync(CancellationToken.None);
    }

    /// <summary>
    /// Creates and runs an instance, then waits (bounded) until it leaves the
    /// Running state. <c>DispatchWorkflow</c> children run on the background
    /// dispatcher, so the parent is usually still suspended on them when
    /// <c>CreateAndRunInstanceAsync</c> returns — reading its output at that point
    /// sees an empty dictionary, which reads as a failure in every assertion.
    /// </summary>
    public static async Task<WorkflowState> RunUntilDoneAsync(
        IServiceProvider provider, string definitionId, IDictionary<string, object> input,
        TimeSpan? timeout = null, Func<WorkflowState, bool>? done = null)
    {
        var runtime = provider.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync();
        await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId(definitionId),
            Input = input,
        });

        return await WaitAsync(client, done ?? IsFinished, definitionId, timeout);
    }

    public static bool IsFinished(WorkflowState s) => s.Status == WorkflowStatus.Finished;

    /// <summary>Waits until the instance behind <paramref name="instanceId"/> finishes.</summary>
    public static async Task<WorkflowState> WaitForFinishedAsync(
        IServiceProvider provider, string instanceId, TimeSpan? timeout = null)
    {
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        return await WaitAsync(client, IsFinished, instanceId, timeout);
    }

    /// <summary>
    /// Polls the instance until <paramref name="done"/> holds; fails with its status and
    /// incidents if it never does.
    /// </summary>
    public static async Task<WorkflowState> WaitAsync(
        IWorkflowClient client, Func<WorkflowState, bool> done, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        WorkflowState state;
        while (!done(state = await client.ExportStateAsync()) && DateTime.UtcNow < deadline)
            await Task.Delay(50);

        if (!done(state))
            Assert.Fail($"'{what}' did not reach the expected state in time: {state.Status}/{state.SubStatus}, " +
                        $"incidents: [{string.Join("; ", state.Incidents.Select(i => $"{i.ActivityId}: {i.Exception?.Message}"))}]");
        return state;
    }

    /// <summary>
    /// The DCB events in a list of captured engine→API HTTP bodies. Only event-batch
    /// bodies (<c>{"events":[...]}</c>) count; other mediated calls (document persist,
    /// git, …) share the same handler and are skipped.
    /// </summary>
    public static List<System.Text.Json.JsonElement> EventsIn(IEnumerable<string> bodies) =>
        bodies
            .Select(b => System.Text.Json.JsonDocument.Parse(b).RootElement)
            .Where(r => r.ValueKind == System.Text.Json.JsonValueKind.Object
                        && r.TryGetProperty("events", out var e) && e.ValueKind == System.Text.Json.JsonValueKind.Array)
            .SelectMany(r => r.GetProperty("events").EnumerateArray())
            .ToList();

    /// <summary>Polls <paramref name="condition"/> until it holds; fails naming <paramref name="what"/> if it never does.</summary>
    public static async Task UntilAsync(Func<Task<bool>> condition, string what, TimeSpan? timeout = null)
    {
        var deadline = DateTime.UtcNow + (timeout ?? TimeSpan.FromSeconds(20));
        while (!await condition())
        {
            if (DateTime.UtcNow >= deadline) Assert.Fail($"Timed out waiting for {what}.");
            await Task.Delay(50);
        }
    }

    public static Task UntilAsync(Func<bool> condition, string what, TimeSpan? timeout = null)
        => UntilAsync(() => Task.FromResult(condition()), what, timeout);

    /// <summary>
    /// Fires the instance's durable <c>DelayFor</c> timer (the bookmark carrying a
    /// <c>ResumeAt</c>) now, instead of waiting for it, and returns the timers that were
    /// armed. Waits until at least one timer exists for <paramref name="instanceId"/>.
    /// </summary>
    public static async Task<int> FireTimerAsync(IServiceProvider provider, string instanceId)
    {
        var store = provider.GetRequiredService<Elsa.Workflows.Runtime.IBookmarkStore>();
        List<Elsa.Workflows.Runtime.Entities.StoredBookmark> timers = new();
        await UntilAsync(async () =>
        {
            timers = (await store.FindManyAsync(
                    new Elsa.Workflows.Runtime.Filters.BookmarkFilter { WorkflowInstanceId = instanceId }, CancellationToken.None))
                .Where(b => ResumeAt(b) is not null).ToList();
            return timers.Count > 0;
        }, $"a durable timer on instance {instanceId}");

        await ResumeBookmarkAsync(provider, instanceId, timers[0].Id);
        return timers.Count;
    }

    /// <summary>
    /// Resumes <paramref name="bookmarkId"/> once the instance's stored state can continue it.
    /// Elsa stores the bookmark row a moment before the workflow state, and a resume in that
    /// gap loads stale state and resumes nothing (the race <c>ResumeGuard</c> guards in the
    /// endpoints).
    /// </summary>
    public static async Task ResumeBookmarkAsync(
        IServiceProvider provider, string instanceId, string bookmarkId, IDictionary<string, object>? input = null)
    {
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        await UntilResumableAsync(client, bookmarkId);
        await client.RunInstanceAsync(new RunWorkflowInstanceRequest { BookmarkId = bookmarkId, Input = input });
    }

    private static Task UntilResumableAsync(IWorkflowClient client, string bookmarkId) =>
        UntilAsync(async () =>
        {
            try
            {
                return Tamma.ElsaServer.Endpoints.ResumeGuard.IsResumable(await client.ExportStateAsync(), bookmarkId);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return false; // instance not stored yet
            }
        }, $"a resumable state for bookmark {bookmarkId}");

    /// <summary>Bookmarks of <paramref name="instanceId"/> (optionally only those named <paramref name="name"/>).</summary>
    public static async Task<List<Elsa.Workflows.Runtime.Entities.StoredBookmark>> BookmarksAsync(
        IServiceProvider provider, string instanceId, string? name = null)
    {
        var store = provider.GetRequiredService<Elsa.Workflows.Runtime.IBookmarkStore>();
        return (await store.FindManyAsync(
                new Elsa.Workflows.Runtime.Filters.BookmarkFilter { WorkflowInstanceId = instanceId }, CancellationToken.None))
            .Where(b => name is null || b.Name == name).ToList();
    }

    private static object? ResumeAt(Elsa.Workflows.Runtime.Entities.StoredBookmark b)
        => b.Payload?.GetType().GetProperty("ResumeAt")?.GetValue(b.Payload);

    /// <summary>
    /// Waits until a document-decision bookmark for <paramref name="session"/> exists (any
    /// tenant). The AcceptanceRequest is published one step BEFORE the gate activity
    /// creates its bookmark, so a resume sent the moment the request lands can find
    /// nothing to resume. Tenant-agnostic on purpose: a wrong-tenant resume must still
    /// reach the endpoint and get its 404.
    /// </summary>
    public static async Task WaitForDecisionBookmarkAsync(IServiceProvider provider, Guid session)
    {
        var store = provider.GetRequiredService<Elsa.Workflows.Runtime.IBookmarkStore>();
        var suffix = "-" + session;
        Elsa.Workflows.Runtime.Entities.StoredBookmark? gate = null;
        await UntilAsync(async () =>
        {
            gate = (await store.FindManyAsync(new Elsa.Workflows.Runtime.Filters.BookmarkFilter(), CancellationToken.None))
                .FirstOrDefault(b => b.Name is { } n && n.StartsWith("document-decision-", StringComparison.Ordinal)
                                                    && n.EndsWith(suffix, StringComparison.Ordinal));
            return gate is not null;
        }, $"the decision bookmark for session {session}");
        // The bookmark row is stored before the workflow state: also wait for the state, so a
        // caller that reads it (or resumes without the endpoint's guard) sees the gate waiting.
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(gate!.WorkflowInstanceId);
        await UntilResumableAsync(client, gate.Id);
    }
}
