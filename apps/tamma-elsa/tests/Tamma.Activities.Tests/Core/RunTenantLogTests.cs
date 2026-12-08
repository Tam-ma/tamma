using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Activities;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Serilog;
using Serilog.Core;
using Serilog.Events;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Activities.Tests.Workflows;

namespace Tamma.Activities.Tests.Core;

/// <summary>
/// #284 — on the real Elsa runtime, a log line written while a tenant's workflow runs carries that
/// tenant (so it shows in the tenant's /logs), a line from another tenant's run carries the other
/// tenant and never this one, a sub-workflow inherits its parent's tenant, and a run with no tenant
/// writes lines with no tenant.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
[NonParallelizable]
public class RunTenantLogTests
{
    private const string TenantA = "1b0c7f4e-3a2d-4c8b-9e1f-5d6a7b8c9d01";
    private const string TenantB = "2c1d8a5f-4b3e-4d9c-8f2a-6e7b8c9d0e12";

    [Test]
    public async Task ALineFromATenantRun_CarriesThatTenant_AndNoOther()
    {
        var sink = new CapturingSink();
        await using var sp = BuildProvider(sink);

        await Task.WhenAll(
            ElsaRuntimeHarness.RunUntilDoneAsync(sp, LogsAndDispatches.Id, new Dictionary<string, object> { ["tenantId"] = TenantA, ["label"] = "a" }),
            ElsaRuntimeHarness.RunUntilDoneAsync(sp, LogsAndDispatches.Id, new Dictionary<string, object> { ["tenantId"] = TenantB, ["label"] = "b" }),
            ElsaRuntimeHarness.RunUntilDoneAsync(sp, LogsAndDispatches.Id, new Dictionary<string, object> { ["label"] = "none" }));

        var lines = sink.Labelled();
        lines.Should().ContainKeys("a", "a-child", "b", "b-child", "none", "none-child");

        lines["a"].Should().Be(TenantA, "a line from tenant A's run carries tenant A");
        lines["a-child"].Should().Be(TenantA, "a sub-workflow without a tenantId input inherits its parent's tenant");
        lines["b"].Should().Be(TenantB, "tenant A's id does not leak onto tenant B's lines");
        lines["b-child"].Should().Be(TenantB);
        lines["none"].Should().BeNull("a run with no tenant writes lines with no tenant, hidden from every tenant");
        lines["none-child"].Should().BeNull();
    }

    [Test]
    public async Task ALineOutsideAnyRun_HasNoTenant()
    {
        var sink = new CapturingSink();
        await using var sp = BuildProvider(sink);
        await ElsaRuntimeHarness.RunUntilDoneAsync(sp, LogsAndDispatches.Id, new Dictionary<string, object> { ["tenantId"] = TenantA, ["label"] = "a" });

        sp.GetRequiredService<ILogger<RunTenantLogTests>>().LogInformation("startup {Label}", "outside");

        sink.Labelled()["outside"].Should().BeNull("only lines written while a tenant's run executes carry the tenant");
        RunTenant.Current.Should().BeNull();
    }

    // ── harness ──────────────────────────────────────────────────────────

    private static ServiceProvider BuildProvider(CapturingSink sink)
    {
        var logger = new LoggerConfiguration()
            .MinimumLevel.Information()
            .Enrich.FromLogContext()
            .WriteTo.Sink(sink)
            .CreateLogger();

        var services = new ServiceCollection();
        services.AddLogging(b => b.ClearProviders().AddSerilog(logger, dispose: true));
        services.AddElsa(elsa =>
        {
            elsa.AddActivity<LogLine>();
            elsa.AddWorkflow<LogsAndDispatches>();
            elsa.AddWorkflow<ChildLogs>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        DecorateDispatcher(services);

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new TammaApiClient(new HttpClient(new OkHandler()), NullLogger<TammaApiClient>.Instance, config));
        return ElsaRuntimeHarness.Start(services.BuildServiceProvider());
    }

    /// <summary>The same decoration Tamma.ElsaServer's Program.cs applies after AddElsa.</summary>
    private static void DecorateDispatcher(IServiceCollection services)
    {
        var inner = services.Last(d => d.ServiceType == typeof(IWorkflowDispatcher));
        services.Remove(inner);
        services.Add(new ServiceDescriptor(typeof(IWorkflowDispatcher), sp =>
        {
            IWorkflowDispatcher wrapped = inner switch
            {
                { ImplementationInstance: IWorkflowDispatcher i } => i,
                { ImplementationFactory: { } f } => (IWorkflowDispatcher)f(sp),
                { ImplementationType: { } t } => (IWorkflowDispatcher)ActivatorUtilities.CreateInstance(sp, t),
                _ => throw new InvalidOperationException("IWorkflowDispatcher has no implementation"),
            };
            return new CorrelationPropagatingWorkflowDispatcher(wrapped);
        }, inner.Lifetime));
    }

    /// <summary>Logs a line, then runs a sub-workflow (no tenantId input) that logs another and waits for it.</summary>
    public class LogsAndDispatches : WorkflowBase
    {
        public const string Id = "run-tenant-log-parent";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.WithDefinitionId(Id);
            builder.Root = new Sequence
            {
                Activities =
                {
                    new LogLine { Label = new(ctx => ctx.GetInput<string>("label") ?? "") },
                    new DispatchWorkflow
                    {
                        WorkflowDefinitionId = new(ChildLogs.Id),
                        WaitForCompletion = new(true),
                        Input = new(ctx => new Dictionary<string, object> { ["label"] = (ctx.GetInput<string>("label") ?? "") + "-child" }),
                    },
                },
            };
        }
    }

    public class ChildLogs : WorkflowBase
    {
        public const string Id = "run-tenant-log-child";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.WithDefinitionId(Id);
            builder.Root = new LogLine { Label = new(ctx => ctx.GetInput<string>("label") ?? "") };
        }
    }

    public class LogLine : CodeActivity
    {
        public Input<string> Label { get; set; } = default!;

        protected override void Execute(ActivityExecutionContext context)
            => context.GetRequiredService<ILogger<LogLine>>().LogInformation("workflow line {Label}", Label.Get(context));
    }

    private sealed class CapturingSink : ILogEventSink
    {
        private readonly List<LogEvent> _events = new();

        public void Emit(LogEvent logEvent)
        {
            lock (_events) _events.Add(logEvent);
        }

        /// <summary>Each labelled line's tenant (null when the line has none).</summary>
        public Dictionary<string, string?> Labelled()
        {
            lock (_events)
                return _events
                    .Where(e => e.Properties.ContainsKey("Label"))
                    .ToDictionary(
                        e => ((ScalarValue)e.Properties["Label"]).Value as string ?? "",
                        e => e.Properties.TryGetValue(RunTenant.LogProperty, out var t) ? ((ScalarValue)t).Value as string : null);
        }
    }

    private sealed class OkHandler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(System.Net.HttpStatusCode.Created)
            {
                Content = new StringContent("{\"ok\":true,\"persisted\":1}"),
            });
    }
}
