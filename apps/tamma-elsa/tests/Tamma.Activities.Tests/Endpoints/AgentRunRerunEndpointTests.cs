using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Entities;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Documents;
using Tamma.ElsaServer.Endpoints;

namespace Tamma.Activities.Tests.Endpoints;

/// <summary>
/// The engine side of a person's re-run of an agent run held after a <c>model_unavailable</c>
/// stop: the name is recomputed from the caller's tenant, the held run is claimed once, and
/// the person who asked rides in the resume input.
/// </summary>
[TestFixture]
public class AgentRunRerunEndpointTests
{
    private const string Tenant = "6a5ee5c1-8f5a-4d3a-9b6e-000000000001";
    private const string OtherTenant = "6a5ee5c1-8f5a-4d3a-9b6e-000000000002";
    private const string Repo = "acme/widgets";
    private const string Branch = "tamma/issue-7";
    private const string Session = "adl-7-task-0";

    private Mock<IBookmarkStore> _bookmarks = null!;
    private Mock<IWorkflowRuntime> _runtime = null!;
    private Mock<IWorkflowClient> _client = null!;
    private RunWorkflowInstanceRequest? _ran;
    private readonly List<string> _stored = new();
    // The callback each stored hold resumes (the hold's kind).
    private readonly Dictionary<string, string> _callbacks = new();

    private static string Name(string? tenant = Tenant) =>
        LifecycleBookmarks.ForAgentRunRerun(tenant, Repo, Branch, Session);

    [SetUp]
    public void SetUp()
    {
        _stored.Clear();
        _callbacks.Clear();
        _bookmarks = new Mock<IBookmarkStore>();
        _runtime = new Mock<IWorkflowRuntime>();
        _client = new Mock<IWorkflowClient>();
        _ran = null;
        ResumeGuard.MaxWait = TimeSpan.Zero;
        _client.Setup(c => c.ExportStateAsync(It.IsAny<CancellationToken>())).ReturnsAsync(() =>
        {
            var state = new Elsa.Workflows.State.WorkflowState();
            foreach (var id in _stored)
            {
                state.Bookmarks.Add(new Elsa.Workflows.Models.Bookmark(id, "n", "h", null, "a", "node", "ai-" + id, DateTimeOffset.UtcNow,
                    true, _callbacks.TryGetValue(id, out var cb) ? cb : null, false, null));
                state.ActivityExecutionContexts.Add(new Elsa.Workflows.State.ActivityExecutionContextState { Id = "ai-" + id });
            }
            return state;
        });
        _runtime.Setup(r => r.CreateClientAsync(It.IsAny<string?>(), It.IsAny<CancellationToken>())).ReturnsAsync(_client.Object);
        _client.Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
            .Callback<RunWorkflowInstanceRequest, CancellationToken>((r, _) => _ran = r)
            .ReturnsAsync(new RunWorkflowInstanceResponse());
        _bookmarks.Setup(b => b.FindManyAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(Enumerable.Empty<StoredBookmark>());
        _bookmarks.Setup(b => b.DeleteAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>())).ReturnsAsync(1L);
    }

    [TearDown]
    public void RestoreGuard() => ResumeGuard.MaxWait = TimeSpan.FromSeconds(2);

    private void Held(string name, params string[] ids)
    {
        _stored.AddRange(ids);
        _bookmarks.Setup(b => b.FindManyAsync(It.Is<BookmarkFilter>(f => f.Name == name), It.IsAny<CancellationToken>()))
            .ReturnsAsync(ids.Select(id => new StoredBookmark
            {
                Id = id, Name = name, WorkflowInstanceId = "wf-" + id, CreatedAt = DateTimeOffset.UtcNow,
            }).ToList());
    }

    private Task<IResult> Call(string? tenant = Tenant, string? session = Session, string? requestedBy = "user-7",
        string? answer = null, string? note = null) =>
        AgentRunRerunEndpoint.Rerun(new AgentRunRerunEndpoint.RerunRequest(tenant, Repo, Branch, session, requestedBy, answer, note),
            _bookmarks.Object, _runtime.Object, NullLoggerFactory.Instance, CancellationToken.None);

    private static int? StatusOf(IResult r) => (r as IStatusCodeHttpResult)?.StatusCode;

    [Test]
    public async Task A_held_run_is_claimed_and_run_with_the_person_who_asked()
    {
        Held(Name(), "bm-1");

        var result = await Call();

        StatusOf(result).Should().Be(200);
        _ran!.BookmarkId.Should().Be("bm-1");
        _ran.Input!["requestedBy"].Should().Be("user-7");
        _bookmarks.Verify(b => b.DeleteAsync(It.Is<BookmarkFilter>(f => f.BookmarkId == "bm-1"), It.IsAny<CancellationToken>()),
            Times.Once, "the held run is claimed before it runs, so two requests dispatch once");
    }

    // tamma-desktop #897: the API lifts the tenant's refusal holds only for a run held for its
    // provider, so the engine says which hold the re-run answered (one bookmark name serves all).
    [TestCase(Tamma.Activities.AgentDispatch.WaitForAgentRunActivity.ProviderHoldCallback, Tamma.Core.AgentDispatch.AgentRunHolds.ProviderLimit)]
    [TestCase(Tamma.Activities.AgentDispatch.WaitForAgentRunActivity.MissingToolCallback, Tamma.Core.AgentDispatch.AgentRunHolds.MissingTool)]
    [TestCase(Tamma.Activities.AgentDispatch.WaitForAgentRunActivity.QuestionCallback, Tamma.Core.AgentDispatch.AgentRunHolds.Question)]
    [TestCase("SomethingElseAsync", null)]
    public async Task The_answer_says_which_hold_the_rerun_answered(string callback, string? heldFor)
    {
        Held(Name(), "bm-1");
        _callbacks["bm-1"] = callback;

        var result = await Call();

        StatusOf(result).Should().Be(200);
        var body = System.Text.Json.JsonSerializer.SerializeToElement((result as IValueHttpResult)!.Value);
        var actual = body.GetProperty("heldFor");
        if (heldFor is null) actual.ValueKind.Should().Be(System.Text.Json.JsonValueKind.Null);
        else actual.GetString().Should().Be(heldFor);
    }

    [Test]
    public async Task The_persons_answer_about_a_missing_program_reaches_the_run()
    {
        Held(Name(), "bm-1");

        StatusOf(await Call(answer: "alternative", note: "Use miniflare.")).Should().Be(200);

        _ran!.Input!["answer"].Should().Be("alternative");
        _ran.Input["note"].Should().Be("Use miniflare.");
    }

    [Test]
    public async Task An_email_sent_as_the_person_who_asked_never_reaches_the_workflow_input()
    {
        Held(Name(), "bm-1");

        StatusOf(await Call(requestedBy: "alice@example.com")).Should().Be(200);

        // Elsa persists the input with the instance: it holds the person's user id, or "unknown".
        _ran!.Input!["requestedBy"].Should().Be("unknown");
        _ran.Input.Values.Select(v => v?.ToString() ?? "").Should().OnlyContain(v => !v.Contains('@'));
    }

    [Test]
    public async Task A_plain_rerun_sends_no_answer()
    {
        Held(Name(), "bm-1");

        StatusOf(await Call()).Should().Be(200);

        _ran!.Input!.Should().NotContainKeys("answer", "note");
    }

    [Test]
    public async Task Another_tenants_held_run_is_never_reached()
    {
        Held(Name(OtherTenant), "bm-other");

        var result = await Call(tenant: Tenant);

        StatusOf(result).Should().Be(404);
        _ran.Should().BeNull();
    }

    [Test]
    public async Task A_held_run_whose_state_is_not_stored_yet_is_409_not_ready_and_does_not_run()
    {
        Held(Name(), "bm-1");
        _stored.Clear(); // the bookmark row exists, its instance state is not stored yet

        var result = await Call();

        StatusOf(result).Should().Be(409);
        _ran.Should().BeNull();
        _bookmarks.Verify(b => b.DeleteAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Test]
    public async Task A_run_that_is_not_held_is_404()
        => StatusOf(await Call()).Should().Be(404);

    [Test]
    public async Task A_lost_claim_is_404_and_does_not_run()
    {
        Held(Name(), "bm-1");
        _bookmarks.Setup(b => b.DeleteAsync(It.IsAny<BookmarkFilter>(), It.IsAny<CancellationToken>())).ReturnsAsync(0L);

        StatusOf(await Call()).Should().Be(404);
        _ran.Should().BeNull();
    }

    [Test]
    public async Task Two_held_runs_under_one_name_are_refused()
    {
        Held(Name(), "bm-1", "bm-2");

        StatusOf(await Call()).Should().Be(409);
        _ran.Should().BeNull();
    }

    [Test]
    public async Task A_missing_session_is_400()
        => StatusOf(await Call(session: " ")).Should().Be(400);

    [Test]
    public async Task A_failed_run_restores_the_claim_so_the_person_can_ask_again()
    {
        Held(Name(), "bm-1");
        _client.Setup(c => c.RunInstanceAsync(It.IsAny<RunWorkflowInstanceRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("boom"));

        await FluentActions.Awaiting(() => Call()).Should().ThrowAsync<InvalidOperationException>();
        _bookmarks.Verify(b => b.SaveAsync(It.Is<StoredBookmark>(s => s.Id == "bm-1"), It.IsAny<CancellationToken>()), Times.Once);
    }
}
