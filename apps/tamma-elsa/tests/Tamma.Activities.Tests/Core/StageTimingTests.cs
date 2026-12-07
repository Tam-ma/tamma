using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Memory;
using Elsa.Workflows.Models;
using Elsa.Workflows.Options;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Requests;
using Elsa.Workflows.Runtime.Responses;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.Tests.LlmCall;

namespace Tamma.Activities.Tests.Core;

/// <summary>
/// Run timing (port of Desktop #552): each stage of a run records when it started and ended, a
/// stage run again records which stage ended just before it, and the code inside a stage (a model
/// turn, a sub-workflow dispatch) knows its stage and step.
/// </summary>
[TestFixture]
public class StageTimingTests
{
    private const string Tenant = "3b0f2a8e-51c6-4c3e-9d0b-6a1e2f3c4d5e";
    private FakeTimeProvider _time = null!;
    private CapturingHandler _capture = null!;

    [SetUp]
    public void SetUp()
    {
        _time = new FakeTimeProvider(DateTimeOffset.Parse("2026-12-06T10:00:00Z"));
        _capture = new CapturingHandler();
        lock (TestStage.Seen) TestStage.Seen.Clear();
        lock (TestStage.SeenCorrelation) TestStage.SeenCorrelation.Clear();
    }

    [TearDown]
    public void TearDown() => _capture.Dispose();

    [Test]
    public async Task AStage_RecordsItsStart_AndItsEndWithTheTimeItTook_AcrossASuspension()
    {
        await using var sp = BuildProvider();
        var workflow = Wrap(new TestStage { Id = "Implement", Name = "Implement" });
        var suspended = await RunAsync(sp, workflow, Running);

        var started = Single(StageTimingEvents.Started);
        started.GetProperty("data").GetProperty("stageId").GetString().Should().Be("Implement");
        started.GetProperty("data").GetProperty("attempt").GetInt64().Should().Be(1);
        started.GetProperty("data").GetProperty("kind").GetString().Should().Be("test");
        started.GetProperty("tags").GetProperty("tenantId").GetString().Should().Be(Tenant);
        Types().Should().NotContain(StageTimingEvents.Ended, "the stage is still waiting");

        _time.Advance(TimeSpan.FromSeconds(42));
        await ResumeAsync(sp, workflow, await RoundTripAsync(sp, suspended.WorkflowState), "Implement");

        var ended = Single(StageTimingEvents.Ended);
        ended.GetProperty("data").GetProperty("outcome").GetString().Should().Be("completed");
        ended.GetProperty("data").GetProperty("durationMs").GetInt64().Should().Be(42_000,
            "the start time is read back from the saved (JSON) state");
        ended.GetProperty("data").GetProperty("attempt").GetInt64().Should().Be(1);
        Types().Count(t => t == StageTimingEvents.Started).Should().Be(1, "a resume is not a new start");
    }

    [Test]
    public async Task TheNextStage_NamesTheStageThatEndedBeforeIt()
    {
        await using var sp = BuildProvider();
        var workflow = Wrap(new TestStage { Id = "Implement" }, new TestStage { Id = "Review" });
        var s1 = await RunAsync(sp, workflow, Running);
        await ResumeAsync(sp, workflow, s1.WorkflowState, "Implement");

        var review = All(StageTimingEvents.Started).Single(e => e.GetProperty("data").GetProperty("stageId").GetString() == "Review");
        review.GetProperty("data").GetProperty("attempt").GetInt64().Should().Be(1, "a different activity is its own stage");
        var after = review.GetProperty("data").GetProperty("after");
        after.GetProperty("stageId").GetString().Should().Be("Implement");
        after.GetProperty("outcome").GetString().Should().Be("completed");
    }

    [Test]
    public async Task TheSameStageActivityRunAgain_CountsEachAttempt_AfterTheOneBefore()
    {
        await using var sp = BuildProvider();
        var workflow = new Workflow
        {
            Root = new Sequence
            {
                Activities =
                {
                    new SetCellTenant(),
                    new While(new Input<bool>(true)) { Body = new TestStage { Id = "Implement" } },
                },
            },
        };
        var s1 = await RunAsync(sp, workflow, Running);
        var s2 = await ResumeAsync(sp, workflow, s1.WorkflowState, "Implement");
        await ResumeAsync(sp, workflow, s2.WorkflowState, "Implement");

        All(StageTimingEvents.Started).Select(e => e.GetProperty("data").GetProperty("attempt").GetInt64())
            .Should().Equal(1, 2, 3);
        var again = All(StageTimingEvents.Started)[1].GetProperty("data");
        again.TryGetProperty("after", out var after).Should().BeTrue();
        after.GetProperty("stageId").GetString().Should().Be("Implement", "the first attempt ended just before");
        All(StageTimingEvents.Ended).Select(e => e.GetProperty("data").GetProperty("attempt").GetInt64())
            .Should().Equal(1, 2);
    }

    [Test]
    public async Task CodeInsideAStage_KnowsItsStageAndStep_AndASubWorkflowKnowsTheStageThatStartedIt()
    {
        await using var sp = BuildProvider();

        // A sub-workflow started for stage "GeneratePlan": its activities run under that stage.
        var child = Wrap(new TestStage { Id = "CallPlanner" });
        await RunAsync(sp, child, Running, new Dictionary<string, object> { [RunStage.PropertyKey] = "GeneratePlan" });

        var seen = TestStage.Seen.Single();
        seen.StageId.Should().Be("CallPlanner", "a stage activity is its own stage while it runs");
        seen.StepId.Should().Be("CallPlanner");
        Single(StageTimingEvents.Started).GetProperty("data").GetProperty("parentStageId").GetString()
            .Should().Be("GeneratePlan");
    }

    [Test]
    public async Task AStageThatFails_RecordsItsEndAsFaulted()
    {
        await using var sp = BuildProvider();
        await RunAsync(sp, Wrap(new FailingStage { Id = "TddForTask" }), WorkflowStatus.Finished);

        var end = Single(StageTimingEvents.Ended);
        end.GetProperty("data").GetProperty("outcome").GetString().Should().Be("faulted");
        end.GetProperty("status").GetString().Should().Be("error");
        Single(StageTimingEvents.Started).GetProperty("tags").GetProperty("stageId").GetString().Should().Be("TddForTask");
    }

    [Test]
    public async Task TheWorkflowAmbients_AreSetWhileActivitiesRun()
    {
        await using var sp = BuildProvider();
        var child = Wrap(new TestStage { Id = "CallPlanner" });
        await RunAsync(sp, child, Running, new Dictionary<string, object> { [RunStage.PropertyKey] = "GeneratePlan" });

        TestStage.SeenCorrelation.Should().ContainSingle().Which.Should().NotBeNullOrEmpty(
            "RunCorrelation.Current must be set while an activity runs, or a dispatch inside it carries no correlation");
    }

    [Test]
    public async Task ADispatchInsideAStage_CarriesTheStageToTheSubWorkflow()
    {
        var inner = new RecordingDispatcher();
        var dispatcher = new CorrelationPropagatingWorkflowDispatcher(inner);
        var request = new DispatchWorkflowDefinitionRequest("plan-generation");

        await RunStage.WithAsync(new RunStep("GeneratePlan", "GeneratePlan", "single-issue-cycle"), async () =>
            await dispatcher.DispatchAsync(request, new DispatchWorkflowOptions()));

        inner.Last!.Properties![RunStage.PropertyKey].Should().Be("GeneratePlan");
    }

    [Test]
    public void AModelTurn_IsStampedWithTheAmbientStageAndStep_UnlessTheCallerSetThem()
    {
        var step = new RunStep("GeneratePlan", "CallPlanner", "plan-generation");

        var stamped = TammaApiClient.WithRunStep(new LlmCallApiRequest { Role = "developer" }, step);
        stamped.StageId.Should().Be("GeneratePlan");
        stamped.StepId.Should().Be("CallPlanner");
        stamped.Workflow.Should().Be("plan-generation");

        TammaApiClient.WithRunStep(new LlmCallApiRequest { Role = "developer", StageId = "Explicit" }, step)
            .StageId.Should().Be("Explicit");
        JsonSerializer.Serialize(stamped).Should().Contain("\"stageId\":\"GeneratePlan\"").And.Contain("\"stepId\":\"CallPlanner\"");
    }

    // ── harness ──────────────────────────────────────────────────────────

    private const WorkflowStatus Running = WorkflowStatus.Running;

    private static Workflow Wrap(params IActivity[] stages)
    {
        var seq = new Sequence { Activities = { new SetCellTenant() } };
        foreach (var s in stages) seq.Activities.Add(s);
        return new Workflow { Root = seq };
    }

    private List<JsonElement> All(string type) => _capture.Requests
        .SelectMany(r => JsonDocument.Parse(r).RootElement.GetProperty("events").EnumerateArray())
        .Where(e => e.GetProperty("eventType").GetString() == type)
        .ToList();

    private JsonElement Single(string type) => All(type).Should().ContainSingle().Subject;

    private List<string> Types() => _capture.Requests
        .SelectMany(r => JsonDocument.Parse(r).RootElement.GetProperty("events").EnumerateArray())
        .Select(e => e.GetProperty("eventType").GetString()!)
        .ToList();

    private static async Task<WorkflowState> RoundTripAsync(IServiceProvider sp, WorkflowState state)
    {
        var serializer = sp.GetRequiredService<IWorkflowStateSerializer>();
        return await Task.FromResult(serializer.Deserialize(serializer.Serialize(state)));
    }

    private static async Task<RunWorkflowResult> RunAsync(
        IServiceProvider sp, Workflow workflow, WorkflowStatus expected, IDictionary<string, object>? properties = null)
    {
        using var scope = sp.CreateScope();
        var result = await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>()
            .RunAsync(workflow, new RunWorkflowOptions { Properties = properties }, CancellationToken.None);
        result.WorkflowState.Status.Should().Be(expected);
        return result;
    }

    private static async Task<RunWorkflowResult> ResumeAsync(IServiceProvider sp, Workflow workflow, WorkflowState state, string activityId)
    {
        using var scope = sp.CreateScope();
        var bookmark = state.Bookmarks.Single(b => b.Name == TestStage.BookmarkName && b.ActivityId == activityId);
        return await scope.ServiceProvider.GetRequiredService<IWorkflowRunner>().RunAsync(workflow, state,
            new RunWorkflowOptions { BookmarkId = bookmark.Id }, CancellationToken.None);
    }

    private ServiceProvider BuildProvider()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time);
        services.AddElsa(elsa =>
        {
            elsa.AddActivity<SetCellTenant>();
            elsa.AddActivity<TestStage>();
            elsa.AddActivity<FailingStage>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton(_ => new TammaApiClient(new HttpClient(_capture), NullLogger<TammaApiClient>.Instance, config));
        return services.BuildServiceProvider();
    }

    /// <summary>A stage that waits on a bookmark until the test resumes it, and records the ambient step it ran under.</summary>
    public class TestStage : Activity, IRunStageActivity
    {
        public const string BookmarkName = "test-stage";
        public static readonly List<RunStep> Seen = new();
        public static readonly List<string?> SeenCorrelation = new();

        public string StageKind => "test";

        protected override ValueTask ExecuteAsync(ActivityExecutionContext context)
        {
            if (RunStage.Current is { } step) lock (Seen) Seen.Add(step);
            lock (SeenCorrelation) SeenCorrelation.Add(RunCorrelation.Current);
            context.CreateBookmark(new CreateBookmarkArgs { BookmarkName = BookmarkName, Callback = OnResumeAsync });
            return default;
        }

        private static async ValueTask OnResumeAsync(ActivityExecutionContext context) => await context.CompleteActivityAsync();
    }

    /// <summary>A stage that throws.</summary>
    public class FailingStage : CodeActivity, IRunStageActivity
    {
        public string StageKind => "test";

        protected override void Execute(ActivityExecutionContext context) => throw new InvalidOperationException("boom");
    }

    /// <summary>The cell tenant property, so the drain scopes the rows.</summary>
    public class SetCellTenant : CodeActivity
    {
        protected override void Execute(ActivityExecutionContext context)
            => context.WorkflowExecutionContext.Properties[EventPersistenceMiddleware.BrainCellTenantProperty] = Tenant;
    }

    private sealed class RecordingDispatcher : IWorkflowDispatcher
    {
        public DispatchWorkflowDefinitionRequest? Last { get; private set; }

        public Task<DispatchWorkflowResponse> DispatchAsync(DispatchWorkflowDefinitionRequest request, DispatchWorkflowOptions options, CancellationToken cancellationToken = default)
        {
            Last = request;
            return Task.FromResult(DispatchWorkflowResponse.Success());
        }

        public Task<DispatchWorkflowResponse> DispatchAsync(DispatchWorkflowInstanceRequest request, DispatchWorkflowOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(DispatchWorkflowResponse.Success());

        public Task<DispatchWorkflowResponse> DispatchAsync(DispatchTriggerWorkflowsRequest request, DispatchWorkflowOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(DispatchWorkflowResponse.Success());

        public Task<DispatchWorkflowResponse> DispatchAsync(DispatchResumeWorkflowsRequest request, DispatchWorkflowOptions options, CancellationToken cancellationToken = default)
            => Task.FromResult(DispatchWorkflowResponse.Success());
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Requests { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var body = request.Content is null ? "" : await request.Content.ReadAsStringAsync(ct);
            lock (Requests) Requests.Add(body);
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true,\"persisted\":1}") };
        }
    }
}
