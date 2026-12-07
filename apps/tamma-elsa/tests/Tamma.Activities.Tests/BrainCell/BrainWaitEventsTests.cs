using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Models;
using Elsa.Workflows.Options;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Tamma.Activities.Tests.LlmCall;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Core;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// A brain cell's waits reach the tenant's event stream with their timing: the step wait
/// records when the cell starts waiting on the Desktop client and when the receipt arrives
/// (with how long it took), and a human wait's answer or expiry carries <c>waitedMs</c>.
/// </summary>
[TestFixture]
public class BrainWaitEventsTests
{
    private const string Tenant = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01";
    private FakeTimeProvider _time = null!;
    private CapturingHandler _capture = null!;

    [SetUp]
    public void SetUp()
    {
        _time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T10:00:00Z"));
        _capture = new CapturingHandler();
    }

    [TearDown]
    public void TearDown() => _capture.Dispose();

    [Test]
    public async Task AStepWait_RecordsItsStart_AndItsReceiptWithTheTimeItTook()
    {
        await using var sp = BuildProvider();
        var workflow = Wrap(new WaitForDesktopStepActivity { StageId = new("implement"), StepJson = new("{\"kind\":\"code\"}") });
        var suspended = await RunAsync(sp, workflow);

        var waiting = Event(BrainWaitEvents.StepWaiting);
        waiting.GetProperty("data").GetProperty("stageId").GetString().Should().Be("implement");
        waiting.GetProperty("data").GetProperty("mode").GetString().Should().Be("step");
        Events().Should().NotContain(BrainWaitEvents.StepReceived);

        _time.Advance(TimeSpan.FromMilliseconds(4250));
        var resumed = await ResumeAsync(sp, workflow, suspended.WorkflowState, WaitForDesktopStepActivity.StepBookmarkName,
            new Dictionary<string, object> { [DesktopStepMailbox.InputReceipt] = "{\"status\":\"succeeded\"}" });

        var received = Event(BrainWaitEvents.StepReceived);
        received.GetProperty("data").GetProperty("outcome").GetString().Should().Be(WaitForDesktopStepActivity.OutcomeSucceeded);
        received.GetProperty("data").GetProperty("waitedMs").GetInt64().Should().Be(4250);
        received.GetProperty("status").GetString().Should().Be("info");
        RequestFor(BrainWaitEvents.StepReceived).Tenant.Should().Be(Tenant, "the resumed run keeps the cell's tenant");
        LedgerJson(resumed.WorkflowState).Should().NotContain("waitedMs").And.NotContain("step.", "the run ledger Desktop reads is unchanged");
    }

    [Test]
    public async Task AnExpiredStepWait_RecordsTheExpiry_WithTheTimeItWaited()
    {
        await using var sp = BuildProvider();
        var workflow = Wrap(new WaitForDesktopStepActivity { StageId = new("implement"), StepJson = new("{\"kind\":\"code\"}") });
        var suspended = await RunAsync(sp, workflow);

        _time.Advance(TimeSpan.FromMinutes(10));
        await ResumeAsync(sp, workflow, suspended.WorkflowState, WaitForDesktopStepActivity.StepBookmarkName,
            new Dictionary<string, object> { [DesktopStepMailbox.InputStepExpired] = "true" });

        var received = Event(BrainWaitEvents.StepReceived);
        received.GetProperty("data").GetProperty("outcome").GetString().Should().Be(WaitForDesktopStepActivity.OutcomeExpired);
        received.GetProperty("data").GetProperty("waitedMs").GetInt64().Should().Be(600_000);
        received.GetProperty("status").GetString().Should().Be("warning");
        Event("BRAIN.RUN.HUMAN_WAIT_EXPIRED").GetProperty("data").GetProperty("waitedMs").GetInt64().Should().Be(600_000);
    }

    [Test]
    public async Task AHumanAnswer_RecordsHowLongThePersonTook_AfterTheStateWasSaved()
    {
        await using var sp = BuildProvider();
        var workflow = Wrap(new WaitForHumanResponseActivity { StageId = new("plan"), WaitId = new("w-1"), Question = new("Go?") });
        var suspended = await RunAsync(sp, workflow);
        Events().Should().Contain("BRAIN.RUN.AWAITING_HUMAN");

        _time.Advance(TimeSpan.FromSeconds(90));
        await ResumeAsync(sp, workflow, await RoundTripAsync(sp, suspended.WorkflowState), WaitForHumanResponseActivity.HumanWaitBookmarkName,
            new Dictionary<string, object> { [DesktopStepMailbox.InputHumanChoice] = "yes" });

        Event("BRAIN.RUN.RESUMED").GetProperty("data").GetProperty("waitedMs").GetInt64().Should().Be(90_000,
            "the start time is read back from a saved (JSON) state");
    }

    [Test]
    public async Task AnAnswerAfterTheDeadline_IsRecordedAsExpired_WithTheTimeItWaited()
    {
        await using var sp = BuildProvider();
        var workflow = Wrap(new WaitForHumanResponseActivity
        {
            StageId = new("plan"), WaitId = new("w-2"), Question = new("Go?"), TimeoutSeconds = new(60),
        });
        var suspended = await RunAsync(sp, workflow);

        _time.Advance(TimeSpan.FromSeconds(120));
        await ResumeAsync(sp, workflow, suspended.WorkflowState, WaitForHumanResponseActivity.HumanWaitBookmarkName,
            new Dictionary<string, object> { [DesktopStepMailbox.InputHumanChoice] = "yes" });

        Event("BRAIN.RUN.HUMAN_WAIT_EXPIRED").GetProperty("data").GetProperty("waitedMs").GetInt64().Should().Be(120_000);
        Events().Should().NotContain("BRAIN.RUN.RESUMED");
    }

    [Test]
    public async Task TheWaitEvents_CarryTheCellsTenant()
    {
        await using var sp = BuildProvider();
        await RunAsync(sp, Wrap(new WaitForDesktopStepActivity { StageId = new("implement"), StepJson = new("{\"kind\":\"code\"}") }));
        RequestFor(BrainWaitEvents.StepWaiting).Tenant.Should().Be(Tenant);
    }

    // ── harness ──────────────────────────────────────────────────────────

    private static Workflow Wrap(IActivity wait) => new() { Root = new Sequence { Activities = { new SetCellTenant(), wait } } };

    private List<string> Events() => _capture.Requests
        .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("events").EnumerateArray())
        .Select(e => e.GetProperty("eventType").GetString()!)
        .ToList();

    private JsonElement Event(string type) => _capture.Requests
        .SelectMany(r => JsonDocument.Parse(r.Body).RootElement.GetProperty("events").EnumerateArray())
        .Single(e => e.GetProperty("eventType").GetString() == type);

    private (string? Tenant, string Body) RequestFor(string type)
        => _capture.Requests.Single(r => r.Body.Contains(type, StringComparison.Ordinal));

    private static string LedgerJson(WorkflowState state)
        => state.Properties.TryGetValue(DesktopStepMailbox.EventsProperty, out var v) ? JsonSerializer.Serialize(v) : "";

    private static async Task<WorkflowState> RoundTripAsync(IServiceProvider sp, WorkflowState state)
    {
        var serializer = sp.GetRequiredService<IWorkflowStateSerializer>();
        return await serializer.DeserializeAsync(await serializer.SerializeAsync(state, CancellationToken.None), CancellationToken.None);
    }

    private static async Task<RunWorkflowResult> RunAsync(IServiceProvider sp, Workflow workflow)
    {
        using var scope = sp.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>()
            .RunAsync(workflow, new RunWorkflowOptions(), CancellationToken.None);
        result.WorkflowState.Status.Should().Be(WorkflowStatus.Running, "the activity waits");
        return result;
    }

    private static async Task<RunWorkflowResult> ResumeAsync(IServiceProvider sp, Workflow workflow, WorkflowState state, string bookmarkName,
        IDictionary<string, object> input)
    {
        using var scope = sp.CreateScope();
        var bookmark = state.Bookmarks.Single(b => b.Name == bookmarkName);
        return await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(workflow, state,
            new RunWorkflowOptions { BookmarkId = bookmark.Id, Input = input }, CancellationToken.None);
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddElsa(elsa =>
        {
            elsa.AddActivity<SetCellTenant>();
            elsa.AddActivity<WaitForDesktopStepActivity>();
            elsa.AddActivity<WaitForHumanResponseActivity>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(_capture), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));
        return services.BuildServiceProvider();
    }

    /// <summary>The bridge's tenant property, as a cell run carries it.</summary>
    public class SetCellTenant : CodeActivity
    {
        protected override void Execute(ActivityExecutionContext context)
            => context.WorkflowExecutionContext.Properties[EventPersistenceMiddleware.BrainCellTenantProperty] = Tenant;
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<(string? Tenant, string Body)> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var tenant = request.Headers.TryGetValues("X-Tenant-Id", out var v) ? v.FirstOrDefault() : null;
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Requests) Requests.Add((tenant, body));
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true,\"persisted\":1}") };
        }
    }
}
