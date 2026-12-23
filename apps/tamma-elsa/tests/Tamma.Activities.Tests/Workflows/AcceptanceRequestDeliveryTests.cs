using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Api.Endpoints;
using Tamma.Api.Hubs;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Channels;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Resume;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Handlers;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// The accept gate's request must reach the Orchestrator for the run's tenant. The REAL
/// <see cref="DocumentLifecycleWorkflow"/> publishes through the REAL <see cref="EngineChannelPublisher"/>,
/// and the outbox post is answered by the REAL API handler (<see cref="ChannelEndpoints.EnqueueAcceptanceRequestFromEngine"/>)
/// and the REAL <see cref="ChannelOutboxService"/> over an in-memory outbox table. Only the model, the
/// review, the hub transport and the other API routes are stubbed.
///
/// <para>Before the first fix the publisher sent no tenant, the API answered 400, and the publisher
/// logged and swallowed it: no acceptance request reached the Orchestrator and the run waited for a
/// decision nobody had been asked for. Now an undelivered request ends the wait at once: the lifecycle
/// escalates as <c>request-undelivered</c> with an <c>APPROVAL.REQUEST.FAILED</c> event that says why
/// (refused, unreachable or no tenant).</para>
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class AcceptanceRequestDeliveryTests
{
    private const string Tenant = "7e7e7e7e-0000-4000-8000-000000000001";

    private const string Decomposition =
        "{\"summary\":\"Split rate limiting.\",\"subtasks\":[" +
        "{\"id\":\"ST-1\",\"title\":\"Middleware\",\"description\":\"limiter\",\"estimateHours\":6,\"complexity\":\"medium\",\"dependsOn\":[]}]}";

    private const string Approve =
        """{"subject":{"kind":"document","documentId":"0192a8b0-1111-7abc-8def-000000000001","documentType":"decomposition"},"decision":"approve","summary":"good","issues":[]}""";

    [Test]
    public async Task TheAcceptanceRequest_IsStoredForTheRunsTenant_AndTheRunResumesOnTheDecision()
    {
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api);

        var instanceId = await StartAsync(provider, Tenant);
        await ElsaRuntimeHarness.UntilAsync(() => api.Store.Rows.Any(), "the stored acceptance request", TimeSpan.FromSeconds(30));

        var row = api.Store.Rows.Single();
        row.TenantId.Should().Be(Guid.Parse(Tenant));
        row.Audience.Should().Be("orchestrator");
        row.Kind.Should().Be(ChannelMessageKinds.AcceptanceRequest);
        row.DecisionSessionId.Should().NotBeNull();
        api.TenantHeaders.Should().Equal(Tenant);
        // The row is stored first, then the Orchestrator is woken.
        await ElsaRuntimeHarness.UntilAsync(() => api.Notifier.Woken > 0, "the Orchestrator wake-up", TimeSpan.FromSeconds(30));

        // The run waits on the decision and resumes when it arrives.
        var session = row.DecisionSessionId!.Value;
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        await DocumentDecisionResumeEndpoint.Resume(
            new DocumentDecisionResumeEndpoint.ResumeRequest(
                SessionId: session, TenantId: Tenant, DecisionJson: "{\"kind\":\"accept\"}", Feedback: null,
                DeciderId: null, DeciderDisplay: null, Channel: "orchestrator", RulesReference: "system-default@1"),
            provider.GetRequiredService<IBookmarkStore>(), provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<ILoggerFactory>(), provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>(), CancellationToken.None);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be(DocumentLifecycleResult.StatusAccepted);
        api.EventTypes().Should().Contain(ApprovalEvents.Requested).And.NotContain(ApprovalEvents.RequestFailed);
        api.Notifier.Woken.Should().Be(1, "the Orchestrator is woken once for the stored request");
    }

    [Test]
    public async Task TheSameRequest_SentAgain_IsStoredAndWokenOnce()
    {
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api);

        await StartAsync(provider, Tenant);
        await ElsaRuntimeHarness.UntilAsync(() => api.Notifier.Woken > 0, "the stored request and its wake-up", TimeSpan.FromSeconds(30));
        var first = api.Store.Rows.Single();

        // A re-entry (or a lost response) sends the same request again.
        var request = ((AcceptanceRequested)JsonSerializer
            .Deserialize<ChannelEnvelope>(first.PayloadJson, DocumentJson.Options)!.Message).Request;
        var again = await provider.GetRequiredService<IAcceptanceRequestPublisher>()
            .DeliverAsync(request, Guid.Parse(Tenant), CancellationToken.None);

        again.Delivered.Should().BeTrue("the request is already stored");
        api.PostedMessageIds.Should().HaveCount(2).And.OnlyContain(id => id == first.Id,
            "the same request always carries the same message id");
        api.Store.Rows.Should().ContainSingle("the outbox keeps one row per request");
        api.Notifier.Woken.Should().Be(1, "the Orchestrator is not asked twice");
    }

    [Test]
    public async Task ARefusedOutboxWrite_EscalatesAsRequestUndelivered_WithAnEvent()
    {
        var api = new FakeApi { Outbox = OutboxMode.Refuse };
        await using var provider = await BuildHostAsync(api);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(
            provider, await StartAsync(provider, Tenant), TimeSpan.FromSeconds(30));

        state.Output["status"].Should().Be("escalated", "nobody can answer a request they never received");
        state.Output["outcome"].Should().Be("request-undelivered");
        state.Output["persistError"].Should().Be("", "the escalated document was saved");
        api.EventTypes().Should().Contain(ApprovalEvents.RequestFailed)
            .And.NotContain(ApprovalEvents.Requested, "the wait never started");
        var failed = api.Event(ApprovalEvents.RequestFailed);
        failed.GetProperty("status").GetString().Should().Be("error");
        failed.GetProperty("data").GetProperty("failure").GetString().Should().Be("refused");
        failed.GetProperty("data").GetProperty("detail").GetString().Should().Contain("refused");
        api.PostedMessageIds.Should().HaveCount(1, "a refusal is not retried");
    }

    /// <summary>
    /// Review of #758 round 3 (finding 5): a 200 that is not the API's enqueue answer (here an HTML
    /// page, with nothing stored) is not a delivery. The run must not start waiting on a request
    /// nobody received; it retries, then escalates as unreachable.
    /// </summary>
    [Test]
    public async Task ASuccessStatus_WithoutTheEnqueueAnswer_IsNotADelivery()
    {
        var api = new FakeApi { Outbox = OutboxMode.HtmlPage };
        await using var provider = await BuildHostAsync(api);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(
            provider, await StartAsync(provider, Tenant), TimeSpan.FromSeconds(30));

        api.Store.Rows.Should().BeEmpty();
        state.Output["outcome"].Should().Be("request-undelivered");
        api.EventTypes().Should().Contain(ApprovalEvents.RequestFailed)
            .And.NotContain(ApprovalEvents.Requested, "nothing was stored, so nobody was asked");
        api.Event(ApprovalEvents.RequestFailed).GetProperty("data").GetProperty("failure").GetString()
            .Should().Be("unreachable");
    }

    [Test]
    public async Task AnUnreachableOutbox_IsRetried_ThenEscalatesAsUnreachable()
    {
        var api = new FakeApi { Outbox = OutboxMode.Unreachable };
        await using var provider = await BuildHostAsync(api);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(
            provider, await StartAsync(provider, Tenant), TimeSpan.FromSeconds(30));

        state.Output["outcome"].Should().Be("request-undelivered");
        var data = api.Event(ApprovalEvents.RequestFailed).GetProperty("data");
        data.GetProperty("failure").GetString().Should().Be("unreachable", "a connection failure is not a refusal");
        data.GetProperty("detail").GetString().Should().Contain("could not be reached");
        api.OutboxAttempts.Should().Be(EngineChannelPublisher.MaxDeliveryAttempts);
    }

    [Test]
    public async Task ARunWithoutATenant_Escalates_AndKeepsItsEvidence_WhenTheDocumentCannotBeSaved()
    {
        // The real API refuses a tenantless document write (403), and could be down altogether.
        var api = new FakeApi { DocumentsStatus = HttpStatusCode.Forbidden };
        await using var provider = await BuildHostAsync(api);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(
            provider, await StartAsync(provider, ""), TimeSpan.FromSeconds(30));

        state.Status.Should().Be(WorkflowStatus.Finished);
        state.SubStatus.Should().Be(WorkflowSubStatus.Finished, "the run ends with outputs instead of faulting");
        state.Output["status"].Should().Be("escalated");
        state.Output["outcome"].Should().Be("request-undelivered");
        state.Output["persistError"].ToString().Should().NotBeNullOrWhiteSpace(
            "the run says the escalated document was not saved");
        state.Output["documentJson"].ToString().Should().Contain("Split rate limiting",
            "the escalated draft is kept in the outputs for later saving");
        state.Output["lifecycleResult"].ToString().Should().Contain("\"status\":\"escalated\"",
            "the lifecycle result with its lineage is kept too");
        api.Store.Rows.Should().BeEmpty("the API refuses a write it cannot scope to a tenant");
        api.PostedMessageIds.Should().BeEmpty();
        var data = api.Event(ApprovalEvents.RequestFailed).GetProperty("data");
        data.GetProperty("failure").GetString().Should().Be("no-tenant");
        data.GetProperty("detail").GetString().Should().Contain("no tenant");
    }

    [TestCase(null, null)]
    [TestCase("", "")]
    [TestCase("acme/shop", "acme/shop")]
    public async Task TheDocumentIsSavedWithTheRepositoryTheCallerPassed_AndWithNoneWhenTheKeyIsMissing(string? passed, string? saved)
    {
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api);

        await StartAsync(provider, Tenant, passed);
        await ElsaRuntimeHarness.UntilAsync(() => api.Store.Rows.Any(), "the stored acceptance request", TimeSpan.FromSeconds(30));

        api.SavedRepositories().Should().NotBeEmpty("the document is saved before anyone is asked").And.OnlyContain(r => r == saved);
    }

    [Test]
    public async Task ADocumentThatCannotBeSaved_IsNotSentForADecision()
    {
        var api = new FakeApi { DocumentsStatus = HttpStatusCode.ServiceUnavailable };
        await using var provider = await BuildHostAsync(api);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(
            provider, await StartAsync(provider, Tenant), TimeSpan.FromSeconds(60));

        state.Output["status"].Should().Be("escalated");
        state.Output["outcome"].Should().Be("delivery-failed");
        state.Output["documentJson"].ToString().Should().Contain("Split rate limiting", "the draft is kept in the outputs");
        api.PostedMessageIds.Should().BeEmpty("nobody is asked about a document that is not stored");
    }

    [Test]
    public async Task ACommittedWrite_WhoseResponseIsLost_IsStoredOnce_AndWakesTheOrchestratorOnce()
    {
        // Review of #758 round 2 (finding 6): the first write is stored but its answer never comes back,
        // so the publisher sends again. The retry must carry the same message id, so the outbox keeps one
        // row and the Orchestrator is woken once.
        var api = new FakeApi { Outbox = OutboxMode.CommitThenLoseResponse };
        await using var provider = await BuildHostAsync(api);

        var instanceId = await StartAsync(provider, Tenant);
        await ElsaRuntimeHarness.UntilAsync(() => api.OutboxAttempts >= 2, "the retried write", TimeSpan.FromSeconds(30));
        var session = api.Store.Rows.Single().DecisionSessionId!.Value;
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);

        api.OutboxAttempts.Should().Be(2, "the lost answer is retried once, and the retry succeeds");
        api.PostedMessageIds.Distinct().Should().ContainSingle("a retry is the same message, not a new one");
        api.Store.Rows.Should().ContainSingle("the outbox keeps one row per request");
        api.Notifier.Woken.Should().Be(1, "the Orchestrator is asked once");

        await ResumeAsync(provider, session);
        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be(DocumentLifecycleResult.StatusAccepted);
    }

    [Test]
    public async Task ADecisionThatArrivesBeforeTheGateIsStored_IsKept_AndResumesTheRun()
    {
        // Review of #758 round 2 (finding 1), the exact interleaving: the first write is stored, the
        // Orchestrator answers at once through the real resume endpoint while the run is still publishing
        // (no gate stored yet), then the write's lost answer is retried. Before the fix the resume
        // answered 404 and the decision was dropped; the retry matched the stored row without waking the
        // Orchestrator again, and the run waited for ever.
        var api = new FakeApi { Outbox = OutboxMode.CommitThenLoseResponse };
        await using var provider = await BuildHostAsync(api);
        IResult? answer = null;
        api.Notifier.OnWake = () =>
        {
            var session = api.Store.Rows.Single().DecisionSessionId!.Value;
            answer = ResumeNowAsync(provider, session).GetAwaiter().GetResult();
        };
        var gateWait = DocumentDecisionResumeEndpoint.GateWait;
        DocumentDecisionResumeEndpoint.GateWait = TimeSpan.Zero; // the gate is stored later than any wait for it
        try
        {
            var instanceId = await StartAsync(provider, Tenant);
            await ElsaRuntimeHarness.UntilAsync(() => answer is not null, "the early answer", TimeSpan.FromSeconds(30));

            ((IStatusCodeHttpResult)answer!).StatusCode.Should().NotBe(StatusCodes.Status404NotFound,
                "a decision for a gate that is about to wait is kept, not refused as already answered");
            var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId, TimeSpan.FromSeconds(30));
            state.Output["status"].Should().Be(DocumentLifecycleResult.StatusAccepted, "the kept decision resumed the run");
            api.Store.Rows.Should().ContainSingle();
            api.Notifier.Woken.Should().Be(1);
        }
        finally
        {
            DocumentDecisionResumeEndpoint.GateWait = gateWait;
        }
    }

    [Test]
    public async Task ASecondAnswer_AfterTheGateWasAnswered_IsRefused_NotKept()
    {
        // Review of #758 round 2 (finding 1): only a gate that is about to wait keeps an early answer.
        // Once the gate is answered nothing is expected, so a repeat answer still gets the 404 the
        // Orchestrator reads as "already answered", and no stray answer is left for a later round.
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api);
        var instanceId = await StartAsync(provider, Tenant);
        await ElsaRuntimeHarness.UntilAsync(() => api.Store.Rows.Any(), "the stored acceptance request", TimeSpan.FromSeconds(30));
        var session = api.Store.Rows.Single().DecisionSessionId!.Value;
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        await ResumeAsync(provider, session);
        await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId, TimeSpan.FromSeconds(30));

        var gateWait = DocumentDecisionResumeEndpoint.GateWait;
        DocumentDecisionResumeEndpoint.GateWait = TimeSpan.Zero;
        try
        {
            var repeat = await ResumeNowAsync(provider, session);
            ((IStatusCodeHttpResult)repeat).StatusCode.Should().Be(StatusCodes.Status404NotFound);
        }
        finally
        {
            DocumentDecisionResumeEndpoint.GateWait = gateWait;
        }
    }

    [Test]
    public async Task AnAnswerToAnEarlierRound_RepeatedDuringTheNextRound_IsRefused_AndDecidesNothing()
    {
        // Review of #758 round 3 (finding 1), the reviewer's case: round 0 is sent back for revision,
        // round 1 asks again on the same gate, then round 0's answer arrives a second time (the
        // Orchestrator redelivering it). Each answer says which round it is for, so the repeat is
        // refused with 404 ("already answered"), no third request is made, and round 1 still waits
        // for its own answer.
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api);
        var instanceId = await StartAsync(provider, Tenant);
        await ElsaRuntimeHarness.UntilAsync(() => api.Store.Rows.Any(), "round 0's request", TimeSpan.FromSeconds(30));
        var round0Row = api.Store.Rows.Single();
        var session = round0Row.DecisionSessionId!.Value;
        var round0 = RoundOf(round0Row);
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        ((IStatusCodeHttpResult)await ResumeNowAsync(provider, session, ReviseJson, round0)).StatusCode
            .Should().Be(StatusCodes.Status200OK);

        await ElsaRuntimeHarness.UntilAsync(() => api.Store.Rows.Count >= 2, "round 1's request", TimeSpan.FromSeconds(30));
        var round1Row = api.Store.Rows.Single(r => r.Id != round0Row.Id);
        var round1 = RoundOf(round1Row);
        round1.Should().NotBe(round0);
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);

        var gateWait = DocumentDecisionResumeEndpoint.GateWait;
        DocumentDecisionResumeEndpoint.GateWait = TimeSpan.Zero;
        try
        {
            var repeat = await ResumeNowAsync(provider, session, ReviseJson, round0);
            ((IStatusCodeHttpResult)repeat).StatusCode.Should().Be(StatusCodes.Status404NotFound,
                "round 0 was already answered");
        }
        finally
        {
            DocumentDecisionResumeEndpoint.GateWait = gateWait;
        }

        await Task.Delay(500);
        api.Store.Rows.Should().HaveCount(2, "the repeat did not start another round");
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        ((IStatusCodeHttpResult)await ResumeNowAsync(provider, session, AcceptJson, round1)).StatusCode
            .Should().Be(StatusCodes.Status200OK);
        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be(DocumentLifecycleResult.StatusAccepted, "round 1 was decided by its own answer");
    }

    private static int RoundOf(ChannelOutboxMessage row)
        => ((AcceptanceRequested)JsonSerializer.Deserialize<ChannelEnvelope>(row.PayloadJson, DocumentJson.Options)!.Message)
            .Request.RoundsUsed;

    [Test]
    public async Task ASavedAnswer_WhoseDeliveryWasCutOff_IsDeliveredByTheSweep()
    {
        // Review of #758 round 3 (finding 2): an answer was saved and its gate is stored, but the
        // process stopped before the resume was queued (here: no bookmarks-persisted handler at all).
        // The sweep finds the saved answer and its waiting gate and resumes the run with that answer.
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api, earlyAnswerHandler: false);
        var instanceId = await StartAsync(provider, Tenant);
        await ElsaRuntimeHarness.UntilAsync(() => api.Store.Rows.Any(), "the request", TimeSpan.FromSeconds(30));
        var session = api.Store.Rows.Single().DecisionSessionId!.Value;
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        var early = new EarlyDocumentDecisions(provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>());
        var name = WaitForDocumentDecisionActivity.DecisionBookmarkName(Tenant, session);
        await using (await early.LockAsync(name, CancellationToken.None))
            (await early.SaveFirstAnswerAsync(name, new Dictionary<string, string>
            {
                ["DecisionJson"] = AcceptJson, ["Feedback"] = "", ["DeciderId"] = "", ["DeciderDisplay"] = "",
                ["Channel"] = "orchestrator", ["RulesReference"] = "",
            }, CancellationToken.None)).Should().Be(EarlyDocumentDecisions.AnswerCheck.First);

        await using (var scope = provider.CreateAsyncScope())
            (await EarlyDocumentDecisionSweep.SweepOnceAsync(scope.ServiceProvider, CancellationToken.None)).Should().Be(1);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId, TimeSpan.FromSeconds(30));
        state.Output["status"].Should().Be(DocumentLifecycleResult.StatusAccepted, "the saved answer resumed the run");
        (await early.FindAnswerAsync(name, CancellationToken.None)).Should().BeNull("the answered gate cleared it");
        await using (var scope = provider.CreateAsyncScope())
            (await EarlyDocumentDecisionSweep.SweepOnceAsync(scope.ServiceProvider, CancellationToken.None)).Should().Be(0);
    }

    [Test]
    public async Task AnEarlyAnswer_SurvivesTheSameRequestBeingSentAgain()
    {
        // Review of #758 round 3 (finding 2): the answer is kept (202), then the same request is
        // published again (a re-entry, or a lost response). Sending the same request again must not
        // throw the kept answer away: the deduplicated outbox sends no second wake-up, so nobody would
        // answer again and the run would wait for ever.
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api);
        var early = new EarlyDocumentDecisions(provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>());
        var session = Guid.NewGuid();
        var name = WaitForDocumentDecisionActivity.DecisionBookmarkName(Tenant, session);
        await early.ExpectAsync(name, 0, CancellationToken.None);
        var gateWait = DocumentDecisionResumeEndpoint.GateWait;
        DocumentDecisionResumeEndpoint.GateWait = TimeSpan.Zero;
        try
        {
            ((IStatusCodeHttpResult)await ResumeNowAsync(provider, session)).StatusCode
                .Should().Be(StatusCodes.Status202Accepted);
        }
        finally
        {
            DocumentDecisionResumeEndpoint.GateWait = gateWait;
        }

        await early.ExpectAsync(name, 0, CancellationToken.None); // the same request, published again

        var kept = await early.FindAnswerAsync(name, CancellationToken.None);
        kept.Should().NotBeNull("an acknowledged answer is never dropped by a repeat of the same request");
        kept!["DecisionJson"].Should().Be(AcceptJson);
    }

    [Test]
    public async Task ASecondDifferentEarlyAnswer_IsRefused_AndTheFirstIsKept()
    {
        // Review of #758 round 3 (finding 3): two different answers for one gate before it is stored.
        // The first is kept (202); the second must not overwrite it after the first was acknowledged.
        // The same answer sent twice is still fine (202).
        var api = new FakeApi();
        await using var provider = await BuildHostAsync(api);
        var early = new EarlyDocumentDecisions(provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>());
        var session = Guid.NewGuid();
        var name = WaitForDocumentDecisionActivity.DecisionBookmarkName(Tenant, session);
        await early.ExpectAsync(name, 0, CancellationToken.None);
        var gateWait = DocumentDecisionResumeEndpoint.GateWait;
        DocumentDecisionResumeEndpoint.GateWait = TimeSpan.Zero;
        try
        {
            ((IStatusCodeHttpResult)await ResumeNowAsync(provider, session)).StatusCode
                .Should().Be(StatusCodes.Status202Accepted);
            ((IStatusCodeHttpResult)await ResumeNowAsync(provider, session)).StatusCode
                .Should().Be(StatusCodes.Status202Accepted, "the same answer again is harmless");
            ((IStatusCodeHttpResult)await ResumeNowAsync(provider, session, ReviseJson)).StatusCode
                .Should().Be(StatusCodes.Status409Conflict, "a different answer was already accepted for this gate");
        }
        finally
        {
            DocumentDecisionResumeEndpoint.GateWait = gateWait;
        }

        (await early.FindAnswerAsync(name, CancellationToken.None))!["DecisionJson"].Should().Be(AcceptJson);
    }

    [Test]
    public async Task ARunWithoutATenant_UnderTheHttpReEntry_EndsLikeItDoesWithoutReEntry()
    {
        // Review of #758 round 2 (finding 3): production uses the HTTP re-entry read. With no tenant the
        // API refuses that read; the run must still reach the same terminal escalation with its evidence,
        // not fault with empty outputs before it publishes.
        var api = new FakeApi { DocumentsStatus = HttpStatusCode.Forbidden };
        await using var provider = await BuildHostAsync(api, httpReEntry: true);

        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(
            provider, await StartAsync(provider, ""), TimeSpan.FromSeconds(30));

        api.LatestReads.Should().BeGreaterThan(0, "the HTTP re-entry read ran");
        state.SubStatus.Should().Be(WorkflowSubStatus.Finished, "the run ends with outputs instead of faulting");
        state.Output["status"].Should().Be("escalated");
        state.Output["outcome"].Should().Be("request-undelivered");
        state.Output["documentJson"].ToString().Should().Contain("Split rate limiting");
        api.Event(ApprovalEvents.RequestFailed).GetProperty("data").GetProperty("failure").GetString().Should().Be("no-tenant");
    }

    private static async Task ResumeAsync(IServiceProvider provider, Guid session)
        => await ResumeNowAsync(provider, session);

    private const string AcceptJson = "{\"kind\":\"accept\"}";
    private const string ReviseJson = "{\"kind\":\"request-revision\",\"notes\":\"split the middleware\"}";

    private static Task<IResult> ResumeNowAsync(
        IServiceProvider provider, Guid session, string decisionJson = AcceptJson, int? round = null)
        => DocumentDecisionResumeEndpoint.Resume(
            new DocumentDecisionResumeEndpoint.ResumeRequest(
                SessionId: session, TenantId: Tenant, DecisionJson: decisionJson, Feedback: null,
                DeciderId: null, DeciderDisplay: null, Channel: "orchestrator", RulesReference: "system-default@1",
                Round: round),
            provider.GetRequiredService<IBookmarkStore>(), provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<ILoggerFactory>(), provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>(), CancellationToken.None);

    [Test]
    public void TheMessageId_IsStablePerRequest_AndSortsByTheRunsStart()
    {
        var tenant = Guid.Parse(Tenant);
        var session = UuidV7.NewGuid(new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero));
        var later = UuidV7.NewGuid(new DateTimeOffset(2026, 12, 2, 0, 0, 0, TimeSpan.Zero));

        var id = EngineChannelPublisher.AcceptanceRequestMessageId(tenant, session, 1);

        EngineChannelPublisher.AcceptanceRequestMessageId(tenant, session, 1).Should().Be(id);
        EngineChannelPublisher.AcceptanceRequestMessageId(tenant, session, 2).Should().NotBe(id, "a revision is a new request");
        EngineChannelPublisher.AcceptanceRequestMessageId(Guid.NewGuid(), session, 1).Should().NotBe(id);
        var laterId = EngineChannelPublisher.AcceptanceRequestMessageId(tenant, later, 1);
        string.CompareOrdinal(id.ToString(), laterId.ToString()).Should().BeNegative(
            "the outbox replays in id order, and a later run's request sorts after an earlier run's");
    }

    private static async Task<string> StartAsync(IServiceProvider provider, string tenantId, string? documentRepository = null)
    {
        var input = new Dictionary<string, object>
        {
            ["producerRole"] = "senior_developer",
            ["producerAction"] = "decompose-issue",
            ["producerVariablesJson"] = "{\"workItemJson\":\"x\"}",
            ["documentType"] = "decomposition",
            ["issueId"] = "acme/shop#7",
            ["correlationId"] = "acme/shop#7",
            ["acceptanceRulesJson"] = "",
            ["tenantId"] = tenantId,
        };
        if (documentRepository is not null) input["documentRepository"] = documentRepository;
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        await client.CreateAndRunInstanceAsync(new Elsa.Workflows.Runtime.Messages.CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = Elsa.Workflows.Models.WorkflowDefinitionHandle.ByDefinitionId("document-lifecycle"),
            Input = input,
        });
        return client.WorkflowInstanceId;
    }

    private static async Task<ServiceProvider> BuildHostAsync(FakeApi api, bool httpReEntry = false, bool earlyAnswerHandler = true)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        // The production publisher, exactly as the engine host registers it, with no retry wait.
        services.AddSingleton(sp => new EngineChannelPublisher(
            sp.GetRequiredService<IServiceScopeFactory>(),
            sp.GetRequiredService<ILogger<EngineChannelPublisher>>(),
            retryDelay: TimeSpan.Zero));
        services.AddSingleton<IAcceptanceRequestPublisher>(sp => sp.GetRequiredService<EngineChannelPublisher>());
        if (httpReEntry)
        {
            // The production engine registration (Program.cs): the HTTP read of the API's documents.
            services.AddSingleton<IHttpClientFactory>(new SingleHandlerFactory(api));
            services.AddScoped<ILifecycleReEntryService, HttpLifecycleReEntryService>();
        }
        else
        {
            services.AddSingleton<ILifecycleReEntryService, NullLifecycleReEntryService>();
        }
        // The production engine registration: decisions that arrive before their gate is stored.
        if (earlyAnswerHandler)
            services.AddNotificationHandler<ReconcileEarlyDocumentDecisionHandler>();

        // Elsa's in-memory key-value store needs its backing store registered; production uses the
        // runtime database's KeyValuePairs table. The decision resume endpoint keeps early answers there.
        services.AddSingleton<Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>>();
        services.AddElsa(elsa =>
        {
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
            elsa.UseWorkflowRuntime();
            elsa.AddActivitiesFrom<EmitDocumentEventActivity>();
            elsa.AddWorkflow<DocumentLifecycleWorkflow>();
            elsa.AddWorkflow<StubLlmCallWorkflow>();
            elsa.AddWorkflow<StubDocumentReviewWorkflow>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });

        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["Tamma:ApiUrl"] = "http://tamma.test",
                ["Engine:CallbackUrl"] = "http://engine.test",
            })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddTransient(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(api) { BaseAddress = new Uri("http://tamma.test") },
            NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance,
            config));

        var provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(provider);
        return provider;
    }

    public class StubLlmCallWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "llm-call";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) },
                    new SetOutput { Id = "OutResponse", OutputName = new("llmResponse"), OutputValue = new(_ => (object)Decomposition) },
                },
            };
        }
    }

    public class StubDocumentReviewWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "document-review";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) },
                    new SetOutput { Id = "OutReview", OutputName = new("reviewJson"), OutputValue = new(_ => (object)Approve) },
                },
            };
        }
    }

    internal enum OutboxMode { Real, Refuse, Unreachable, CommitThenLoseResponse, HtmlPage }

    private sealed class SingleHandlerFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    /// <summary>
    /// The API as the engine sees it. The outbox route runs the real handler and outbox service;
    /// <see cref="Outbox"/> can make it refuse (400) or be unreachable (a connection failure).
    /// </summary>
    /// <summary>The Tamma API as the engine sees it; the outbox route runs the real engine endpoint. Also used by
    /// <see cref="StandupSynthesisExecutionTests"/> (Story 41-7, review finding 7).</summary>
    internal sealed class FakeApi : HttpMessageHandler
    {
        private readonly List<string> _bodies = new();
        private readonly ServiceProvider _apiServices = new ServiceCollection().AddLogging().AddOptions().BuildServiceProvider();
        private int _attempts;
        private int _lostOnce;

        public OutboxMode Outbox { get; init; } = OutboxMode.Real;
        public HttpStatusCode DocumentsStatus { get; init; } = HttpStatusCode.OK;
        public MemoryOutbox Store { get; } = new();
        public CountingNotifier Notifier { get; } = new();
        public ConcurrentQueue<string?> TenantHeaders { get; } = new();
        public ConcurrentQueue<Guid> PostedMessageIds { get; } = new();
        public int OutboxAttempts => _attempts;
        private int _latestReads;
        public int LatestReads => _latestReads;

        private List<JsonElement> Events()
        {
            lock (_bodies) return ElsaRuntimeHarness.EventsIn(_bodies).ToList();
        }

        private readonly ConcurrentQueue<string> _documents = new();

        /// <summary>The repository of each document sent to the store; null when it was not said.</summary>
        public List<string?> SavedRepositories() => _documents
            .Select(d => JsonDocument.Parse(d).RootElement.TryGetProperty("repository", out var r) ? r.GetString() : null).ToList();

        public List<string?> EventTypes() => Events().Select(e => e.GetProperty("eventType").GetString()).ToList();

        public JsonElement Event(string type) => Events().Single(e => e.GetProperty("eventType").GetString() == type);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            if (TenantRulesRoute.SystemDefault(request) is { } tenantRules) return tenantRules;
            var body = request.Content is not null ? await request.Content.ReadAsStringAsync(ct) : "";
            var path = request.RequestUri?.AbsolutePath ?? "";
            if (path == "/api/engine/channel/outbox/acceptance-request")
                return await OutboxAsync(request, body);
            if (path == "/api/engine/documents") _documents.Enqueue(body);
            if (path == "/api/engine/documents" && DocumentsStatus != HttpStatusCode.OK)
                return Json(DocumentsStatus, "{\"error\":\"forbidden\"}");
            if (path.StartsWith("/api/documents/issues/", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref _latestReads);
                return DocumentsStatus != HttpStatusCode.OK
                    ? Json(DocumentsStatus, "{\"error\":\"forbidden\"}")
                    : Json(HttpStatusCode.OK, "{\"issueId\":\"acme/shop#7\",\"documents\":[]}");
            }
            if (body.Length > 0)
                lock (_bodies) _bodies.Add(body);
            return Json(HttpStatusCode.OK, "{\"ok\":true,\"persisted\":1}");
        }

        private async Task<HttpResponseMessage> OutboxAsync(HttpRequestMessage request, string body)
        {
            Interlocked.Increment(ref _attempts);
            if (Outbox == OutboxMode.Unreachable)
                throw new HttpRequestException("Connection refused (tamma.test:443)");

            var header = request.Headers.TryGetValues("X-Tenant-Id", out var values) ? values.FirstOrDefault() : null;
            TenantHeaders.Enqueue(header);
            var enqueue = JsonSerializer.Deserialize<ChannelEndpoints.EnqueueRequest>(body)!;
            PostedMessageIds.Enqueue(JsonSerializer.Deserialize<ChannelEnvelope>(enqueue.EnvelopeJson, DocumentJson.Options)!.MessageId);
            if (Outbox == OutboxMode.Refuse)
                return Json(HttpStatusCode.BadRequest, "{\"error\":\"channel_message_invalid\"}");
            // Something other than the API answered (a proxy or a default page): 200, nothing stored.
            if (Outbox == OutboxMode.HtmlPage)
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("<html><body>Welcome</body></html>", Encoding.UTF8, "text/html"),
                };

            var tenantContext = new TenantContext();
            if (Guid.TryParse(header, out var tenant)) tenantContext.SetTenantId(tenant);
            var service = new ChannelOutboxService(
                Store, Mock.Of<ITaskAudienceResolver>(), new DocumentAccess(Mock.Of<ITaskAudienceResolver>(), Mock.Of<IEventRepository>()), Mock.Of<IDocumentInstanceRepository>(),
                new Mock<IHubContext<OrchestratorChannelHub, IOrchestratorChannelClient>> { DefaultValue = DefaultValue.Mock }.Object,
                new Mock<IHubContext<UserChannelHub, IUserChannelClient>> { DefaultValue = DefaultValue.Mock }.Object,
                NullLogger<ChannelOutboxService>.Instance, Notifier);

            var result = await ChannelEndpoints.EnqueueAcceptanceRequestFromEngine(
                enqueue, service, tenantContext, _apiServices.GetRequiredService<ILoggerFactory>());
            var http = new DefaultHttpContext { RequestServices = _apiServices };
            http.Response.Body = new MemoryStream();
            await result.ExecuteAsync(http);
            // The write is stored, but its answer is lost on the way back: the publisher must retry.
            if (Outbox == OutboxMode.CommitThenLoseResponse && Interlocked.CompareExchange(ref _lostOnce, 1, 0) == 0)
                throw new HttpRequestException("The response was lost after the write was stored.");
            http.Response.Body.Position = 0;
            return Json((HttpStatusCode)http.Response.StatusCode, await new StreamReader(http.Response.Body).ReadToEndAsync());
        }

        private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
        {
            Content = new StringContent(json, Encoding.UTF8, "application/json"),
        };
    }

    /// <summary>The outbox table: one row per message id, as the real repository keeps it.</summary>
    internal sealed class MemoryOutbox : IChannelOutboxRepository
    {
        public Task<string?> GetUnfinishedDecisionAsync(Guid tenantId, Guid messageId, CancellationToken ct = default) =>
            Task.FromResult<string?>(null);

        public Task<bool> SaveDecisionAsync(Guid tenantId, Guid messageId, string kind, string? reasoning, CancellationToken ct = default) =>
            Task.FromResult(true);

        public Task FinishDecisionAsync(Guid tenantId, Guid messageId, bool applied, CancellationToken ct = default) =>
            AckAsync(tenantId, messageId, null, ct);

        public Task<IReadOnlyDictionary<string, string>> GetDecisionReasonsAsync(
            Guid tenantId, IReadOnlyCollection<string> decisionIds, CancellationToken ct = default) =>
            Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>());

        private readonly ConcurrentDictionary<Guid, ChannelOutboxMessage> _rows = new();

        public IReadOnlyList<ChannelOutboxMessage> Rows => _rows.Values.OrderBy(r => r.Id).ToList();

        public async Task<ChannelOutboxMessage> EnqueueAsync(ChannelOutboxMessage msg, CancellationToken ct = default)
            => (await EnqueueOnceAsync(msg, ct)).Row;

        public Task<ChannelOutboxEnqueueResult> EnqueueOnceAsync(ChannelOutboxMessage msg, CancellationToken ct = default)
        {
            msg.Status = "pending";
            return Task.FromResult(_rows.TryAdd(msg.Id, msg)
                ? new ChannelOutboxEnqueueResult(msg, Created: true)
                : new ChannelOutboxEnqueueResult(_rows[msg.Id], Created: false));
        }

        public Task<List<ChannelOutboxMessage>> ListUnackedAsync(
            Guid tenantId, string audience, Guid? recipientUserId, int limit, CancellationToken ct = default)
            => Task.FromResult(_rows.Values.Where(r => r.TenantId == tenantId && r.Status != "acked").ToList());

        public Task MarkDeliveredAsync(Guid tenantId, Guid messageId, CancellationToken ct = default) => Task.CompletedTask;

        public Task<bool> AckAsync(Guid tenantId, Guid messageId, Guid? recipientUserId, CancellationToken ct = default)
            => Task.FromResult(false);

        public Task<List<ChannelOutboxMessage>> ListStaleAsync(Guid tenantId, DateTime staleBefore, int limit, CancellationToken ct = default)
            => Task.FromResult(new List<ChannelOutboxMessage>());

        public Task<IReadOnlyList<Guid>> ListTenantsWithPendingAsync(CancellationToken ct = default)
            => Task.FromResult((IReadOnlyList<Guid>)Array.Empty<Guid>());
    }

    internal sealed class CountingNotifier : IOrchestratorInboxNotifier
    {
        private int _woken;
        public int Woken => _woken;
        /// <summary>Runs on each wake-up, as the Orchestrator would on a new request.</summary>
        public Action? OnWake { get; set; }
        public void NotifyPersisted(OrchestratorInboxItem item)
        {
            Interlocked.Increment(ref _woken);
            OnWake?.Invoke();
        }
    }

    internal sealed class NoEvents : IEventRepository
    {
        public Task<DomainEvent> AppendAsync(DomainEvent evt) => Task.FromResult(evt);
        public Task<DomainEvent?> GetByIdAsync(Guid id) => Task.FromResult<DomainEvent?>(null);
        public Task<List<DomainEvent>> QueryAsync(Guid? tenantId, string? type, int? issueNumber, int limit)
            => Task.FromResult(new List<DomainEvent>());
        public Task<DomainEvent?> GetLastByTypeAsync(Guid tenantId, string type) => Task.FromResult<DomainEvent?>(null);
        public Task ClearAsync(Guid tenantId) => Task.CompletedTask;
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> QueryWithPaginationAsync(
            Guid? tenantId, string? type, int? issueNumber, int limit, int offset)
            => Task.FromResult<(IReadOnlyList<DomainEvent>, int)>((Array.Empty<DomainEvent>(), 0));
        public Task<(IReadOnlyList<DomainEvent> Events, int Total)> ListByTenantAsync(
            Guid tenantId, string? typePrefix, int limit, int offset)
            => Task.FromResult<(IReadOnlyList<DomainEvent>, int)>((Array.Empty<DomainEvent>(), 0));
    }
}
