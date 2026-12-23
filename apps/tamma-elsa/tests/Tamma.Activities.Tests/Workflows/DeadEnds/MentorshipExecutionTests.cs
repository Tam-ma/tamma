using System.Collections.Concurrent;
using System.Net;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.Mentorship;
using Tamma.Activities.Review.Models;
using Tamma.Core.Entities;
using Tamma.Core.Enums;
using Tamma.Data.Repositories;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows.DeadEnds;

/// <summary>
/// Runs the C# mentorship flowchart through Elsa with stub children and a mocked session
/// store, and checks where each path really ends: an accepted plan and an approved, merged
/// review complete the session; a timed-out review ends at the timeout terminal; a session
/// cancelled through the API while the TDD child ran ends at the cancel terminal; a
/// rejected-then-escalated plan goes to a senior instead of starting implementation.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
[NonParallelizable]
public class MentorshipExecutionTests
{
    private static readonly Guid Session = Guid.Parse("0b0b0b0b-1111-2222-3333-0b0b0b0b0b0b");

    [SetUp]
    public void Reset() => Script.Reset();

    [Test]
    public async Task Accepted_plan_and_an_approved_merged_review_complete_the_session()
    {
        var states = await RunAsync();
        states.Should().Contain(MentorshipState.COMPLETED);
        states.Should().Contain(MentorshipState.MERGE_AND_COMPLETE);
        states.Should().NotContain(MentorshipState.FAILED);
    }

    [Test]
    public async Task A_timed_out_review_ends_at_the_timeout_terminal()
    {
        Script.Review = new CodeReviewWorkflowResult { Success = false, FinalStatus = PRReviewStatus.TimedOut };
        var states = await RunAsync();
        states.Should().Contain(MentorshipState.TIMEOUT).And.NotContain(MentorshipState.COMPLETED);
    }

    [Test]
    public async Task A_session_cancelled_while_TDD_ran_ends_at_the_cancel_terminal()
    {
        Script.SessionStatus = SessionStatus.Cancelled;
        var states = await RunAsync();
        states.Should().Contain(MentorshipState.CANCELLED).And.NotContain(MentorshipState.QUALITY_GATE_CHECK);
    }

    [Test]
    public async Task An_escalated_plan_goes_to_a_senior_and_never_starts_implementation()
    {
        Script.PlanStatus = "escalated";
        var states = await RunAsync();
        states.Should().Contain(MentorshipState.ESCALATE_TO_SENIOR).And.NotContain(MentorshipState.START_IMPLEMENTATION);
    }

    [Test]
    public async Task A_review_without_a_merge_never_records_a_merge()
    {
        Script.Review = new CodeReviewWorkflowResult { Success = true, FinalStatus = PRReviewStatus.Approved, MergeSha = null };
        var states = await RunAsync();
        states.Should().NotContain(MentorshipState.MERGE_AND_COMPLETE).And.NotContain(MentorshipState.COMPLETED);
        Script.LoggedEvents.Should().NotContain(EventTypes.MergeCompleted);
    }

    [Test]
    public async Task The_code_review_gets_the_storys_repository_and_branch()
    {
        await RunAsync();

        var review = Script.Inputs["code-review"];
        review["RepositoryUrl"].Should().Be("acme/shop");
        review["BranchName"].Should().Be("feature/S-1");
    }

    [Test]
    public async Task A_bug_is_debugged_on_the_storys_branch()
    {
        Script.StoryTitle = "Bug: login fails";
        await RunAsync();

        var debugging = Script.Inputs["debugging"];
        debugging["repositoryUrl"].Should().Be("acme/shop");
        debugging["branchName"].Should().Be("feature/S-1");
        debugging["issueDescription"].ToString().Should().Contain("login fails");
        Script.Inputs.Should().NotContainKey("tdd-cycle");
    }

    // ── harness ──────────────────────────────────────────────────────

    private static async Task<List<MentorshipState>> RunAsync()
    {
        var states = new ConcurrentQueue<MentorshipState>();
        var repo = new Mock<IMentorshipSessionRepository>();
        repo.Setup(r => r.UpdateStateAsync(It.IsAny<Guid>(), It.IsAny<MentorshipState>(), It.IsAny<MentorshipState?>()))
            .Callback((Guid _, MentorshipState s, MentorshipState? _) => states.Enqueue(s)).Returns(Task.CompletedTask);
        repo.Setup(r => r.LogEventAsync(It.IsAny<MentorshipEvent>()))
            .ReturnsAsync((MentorshipEvent e) => { Script.LoggedEvents.Enqueue(e.EventType); return e; });
        repo.Setup(r => r.GetStoryByIdAsync(It.IsAny<string>()))
            .ReturnsAsync(() => new Story { Id = "S-1", Title = Script.StoryTitle, RepositoryUrl = "https://github.com/acme/shop", Description = "Users can sign in", Complexity = 2 });
        repo.Setup(r => r.GetJuniorByIdAsync(It.IsAny<string>()))
            .ReturnsAsync(new JuniorDeveloper { Id = "J-1", Name = "Junior", SkillLevel = 3 });
        repo.Setup(r => r.GetByIdAsync(It.IsAny<Guid>()))
            .ReturnsAsync(() => new MentorshipSession { Id = Session, StoryId = "S-1", JuniorId = "J-1", Status = Script.SessionStatus });

        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(repo.Object);
        services.AddElsa(elsa =>
        {
            elsa.AddActivitiesFrom<InitStoryProcessingActivity>();
            elsa.AddWorkflow<MentorshipWorkflow>();
            elsa.AddWorkflow<Script.ContextGathering>();
            elsa.AddWorkflow<Script.Assessment>();
            elsa.AddWorkflow<Script.PlanGeneration>();
            elsa.AddWorkflow<Script.Tdd>();
            elsa.AddWorkflow<Script.Testing>();
            elsa.AddWorkflow<Script.CodeReview>();
            elsa.AddWorkflow<Script.BlockerDiagnosis>();
            elsa.AddWorkflow<Script.Debugging>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" }).Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(new Ok()), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));

        await using var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        Elsa.Workflows.State.WorkflowState state;
        try
        {
            state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, "mentorship", new Dictionary<string, object>
            {
                ["sessionId"] = Session.ToString(), ["storyId"] = "S-1", ["juniorId"] = "J-1", ["tenantId"] = "",
            }, timeout: TimeSpan.FromSeconds(20));
        }
        catch (Exception ex) when (ex is not OutOfMemoryException)
        {
            var store = provider.GetRequiredService<Elsa.Workflows.Runtime.IBookmarkStore>();
            var marks = await store.FindManyAsync(new Elsa.Workflows.Runtime.Filters.BookmarkFilter(), CancellationToken.None);
            throw new AssertionException($"the run never reached a terminal; it stopped after: {string.Join(" > ", states)}; "
                + $"open bookmarks: {string.Join(", ", marks.Select(m => m.ActivityTypeName + "/" + m.Name))} ({ex.Message})");
        }
        state.SubStatus.Should().Be(WorkflowSubStatus.Finished,
            $"the mentorship run must end at a terminal, not fault (incidents: {string.Join("; ", state.Incidents.Select(i => $"{i.ActivityId}: {i.Exception?.Message}"))})");
        return states.ToList();
    }

    /// <summary>What the stub children answer.</summary>
    private static class Script
    {
        public static string PlanStatus = "accepted";
        public static CodeReviewWorkflowResult Review = Approved();
        public static SessionStatus SessionStatus = SessionStatus.Active;
        public static string StoryTitle = "Add login";
        public static readonly ConcurrentQueue<string> LoggedEvents = new();
        public static readonly ConcurrentDictionary<string, IDictionary<string, object>> Inputs = new();

        public static void Reset()
        {
            PlanStatus = "accepted";
            Review = Approved();
            SessionStatus = SessionStatus.Active;
            StoryTitle = "Add login";
            LoggedEvents.Clear();
            Inputs.Clear();
        }

        private static CodeReviewWorkflowResult Approved()
            => new() { Success = true, FinalStatus = PRReviewStatus.Approved, MergeSha = "merge-sha" };

        public abstract class Stub : WorkflowBase
        {
            protected abstract string Id { get; }
            protected virtual Dictionary<string, Func<object>> Outputs => new() { ["success"] = () => true };

            protected override void Build(IWorkflowBuilder builder)
            {
                builder.DefinitionId = Id;
                var seq = new Sequence();
                seq.Activities.Add(new Inline(ctx => { Inputs[Id] = new Dictionary<string, object>(ctx.WorkflowInput); }));
                foreach (var (key, value) in Outputs)
                {
                    var v = value;
                    seq.Activities.Add(new SetOutput { OutputName = new(key), OutputValue = new(_ => v()) });
                }
                builder.Root = seq;
            }
        }

        public sealed class ContextGathering : Stub { protected override string Id => "context-gathering"; }
        public sealed class Assessment : Stub
        {
            protected override string Id => "assessment";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["status"] = () => "Correct", ["assessmentResult"] = () => "{}" };
        }
        public sealed class PlanGeneration : Stub
        {
            protected override string Id => "plan-generation";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["status"] = () => PlanStatus };
        }
        public sealed class Tdd : Stub { protected override string Id => "tdd-cycle"; }
        public sealed class Testing : Stub
        {
            protected override string Id => "testing-pipeline";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["passed"] = () => true };
        }
        public sealed class CodeReview : Stub
        {
            protected override string Id => "code-review";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["result"] = () => Review };
        }
        public sealed class BlockerDiagnosis : Stub { protected override string Id => "blocker-diagnosis"; }
        public sealed class Debugging : Stub { protected override string Id => "debugging"; }
    }

    private sealed class Ok : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
            => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"ok\":true,\"success\":true}") });
    }
}
