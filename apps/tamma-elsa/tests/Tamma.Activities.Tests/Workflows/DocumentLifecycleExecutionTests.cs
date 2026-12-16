using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Activities.Flowchart.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Messages;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 39-6 — full-runtime execution/integration coverage for
/// <see cref="DocumentLifecycleWorkflow"/> (Test Plan step 10). Drives the REAL
/// lifecycle through the Elsa workflow runtime with the mediated <c>llm-call</c> and
/// <c>document-review</c> dispatches served by SCRIPTED stub sub-workflows, a
/// capturing <see cref="IAcceptanceRequestPublisher"/>, and the durable event drain;
/// decisions are injected by invoking 39-8's <see cref="DocumentDecisionResumeEndpoint"/>
/// resume seam directly.
///
/// <para>This is the heaviest artifact in the epic (dispatcher + registered
/// sub-workflows + bookmarks). It is built as a REUSABLE fixture (39-8 / 39-12 reuse
/// the harness).</para>
/// <para><b>Runs in CI</b> in the <c>workflow-exec</c> slice (category
/// <see cref="ElsaRuntimeHarness.Category"/>) and in a plain local <c>dotnet test</c>; it is
/// in-process and takes seconds. Until 2026-11-07 it was <c>[Explicit]</c> and selected by no CI
/// job, so it never ran and had drifted — see <c>.dev/findings/explicit-execution-suites.md</c>.
/// The property-level correctness burden lives in
/// <see cref="DocumentLifecycleHelperTests"/> — this proves the WIRING.</para>
///
/// <para>Scenarios: (a) full cycle on <c>decomposition</c> (invalid → repair → valid
/// → concerns → revise → approve → publish+suspend → Accept resume → Accepted);
/// (b) assigned-user resume variant (same bookmark, decider identity varies);
/// (c) ValidationExhausted + RoundsExhausted (always-invalid / always-concerns
/// stubs); (d) DOCUMENT.* replay reconstructs the transition history; (e)
/// forged-approval guardrail (Accept against a blocking review → clamped to
/// Escalate).</para>
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DocumentLifecycleExecutionTests
{
    private const string TenantId = "";

    [SetUp]
    public void ResetScript() => ScriptedResponder.Reset();

    // ── (a) full cycle → Accepted ──────────────────────────────────────

    [Test]
    public async Task FullCycle_InvalidThenRepairThenReviseThenApprove_ResumesToAccepted()
    {
        ScriptedResponder.Llm.AddRange(new[] { InvalidDecomposition(), ValidDecomposition(), ValidDecomposition() });
        ScriptedResponder.Reviews.AddRange(new[] { ConcernsReview(), ApproveReview() });

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var request = await RunToSuspendAsync(provider);
        request.Should().NotBeNull("the lifecycle must publish an AcceptanceRequest and suspend on the gate");
        request!.Rules.Rules.AutonomyLevel.Should().Be(AcceptanceDefaults.DefaultAutonomyLevel,
            "the request carries the resolved rules including the autonomy level");
        request.Lineage.Should().NotBeEmpty("the request carries full lineage");

        var result = await ResumeAsync(provider, request.DecisionSessionId, Accept(), channel: "orchestrator");
        Status(result).Should().Be(DocumentLifecycleResult.StatusAccepted);
        CapturedTypes(capture).Should().Contain(DocumentEvents.Accepted);
    }

    // ── producer tools: off unless the binding opts in ─────────────────

    [Test]
    public async Task EveryProducerCall_HasToolsOff_WhenTheBindingDoesNotOptIn()
    {
        ScriptedResponder.Llm.AddRange(new[] { InvalidDecomposition(), ValidDecomposition(), ValidDecomposition() });
        ScriptedResponder.Reviews.AddRange(new[] { ConcernsReview(), ApproveReview() });
        await using var provider = BuildProvider(new CapturingHandler(), new CapturingPublisher());

        (await RunToSuspendAsync(provider)).Should().NotBeNull();

        lock (ScriptedResponder.ToolsSeen)
            ScriptedResponder.ToolsSeen.Should().Equal(new[] { "False", "False", "False" },
                "produce, repair and revise all ask llm-call for no tools by default");
    }

    [Test]
    public async Task EveryProducerCall_AllowsTools_WhenTheBindingOptsIn()
    {
        ScriptedResponder.Llm.AddRange(new[] { InvalidDecomposition(), ValidDecomposition(), ValidDecomposition() });
        ScriptedResponder.Reviews.AddRange(new[] { ConcernsReview(), ApproveReview() });
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(new CapturingHandler(), publisher);

        var run = await RunToSuspendRunAsync(provider, publisher,
            new Dictionary<string, object> { ["producerEnableTools"] = true });
        run.Request.Should().NotBeNull();

        lock (ScriptedResponder.ToolsSeen)
            ScriptedResponder.ToolsSeen.Should().Equal(new[] { "True", "True", "True" },
                "an opted-in binding lets the template decide on produce, repair and revise alike");
    }

    [Test]
    public async Task EachReview_AvoidsTheProviderOfTheDraftItReviews_NotTheFirstDraftsProvider()
    {
        // Desktop #503: the draft under review was written by the last produce, repair or revise
        // call — after a repair or a revise that fell back to another provider, that one is the author.
        ScriptedResponder.Llm.AddRange(new[] { InvalidDecomposition(), ValidDecomposition(), ValidDecomposition() });
        ScriptedResponder.Providers.AddRange(new[] { "anthropic", "openai", "gemini" });
        ScriptedResponder.Reviews.AddRange(new[] { ConcernsReview(), ApproveReview() });

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        (await RunToSuspendAsync(provider)).Should().NotBeNull();
        lock (ScriptedResponder.AvoidSeen)
            ScriptedResponder.AvoidSeen.Should().Equal("openai", "gemini");
    }

    // ── pending decision: explicit, reminded, still decidable ──────────

    [Test]
    public async Task PendingDecision_IsExplicit_RemindsDurably_AndStillTakesTheDecision()
    {
        ScriptedResponder.Llm.Add(ValidDecomposition());
        ScriptedResponder.Reviews.Add(ApproveReview());

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher);
        var session = run.Request!.DecisionSessionId;
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);

        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(run.InstanceId);
        var state = await client.ExportStateAsync();
        state.Output["status"]?.ToString().Should().Be(WaitForDocumentDecisionActivity.StatusPending,
            "a suspended decision must read as pending, not as nothing");

        // The reminder is a durable timer; fire it now.
        await ElsaRuntimeHarness.FireTimerAsync(provider, run.InstanceId);
        await ElsaRuntimeHarness.UntilAsync(() => CapturedTypes(capture).Contains(ApprovalEvents.ReminderSent),
            "the pending-decision reminder event");

        var decisionName = WaitForDocumentDecisionActivity.DecisionBookmarkName(TenantId, session);
        (await ElsaRuntimeHarness.BookmarksAsync(provider, run.InstanceId, decisionName)).Should().ContainSingle(
            "the reminder keeps exactly one decision bookmark");
        (await ElsaRuntimeHarness.BookmarksAsync(provider, run.InstanceId))
            .Should().Contain(b => b.Name != decisionName, "the next reminder is re-armed");

        var result = await ResumeAsync(provider, session, Accept(), channel: "orchestrator");
        Status(result).Should().Be(DocumentLifecycleResult.StatusAccepted);
    }

    [Test]
    public async Task ADecisionWindow_WhenItEnds_EscalatesAsDecisionExpired()
    {
        // Story 41-22 (review M6) — a caller may bound the wait. The window (60 min) is shorter
        // than the first reminder (24 h), so the first timer is the end of the window.
        ScriptedResponder.Llm.Add(ValidDecomposition());
        ScriptedResponder.Reviews.Add(ApproveReview());

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher,
            new Dictionary<string, object> { ["decisionExpiryMinutes"] = 60 });
        run.Request.Should().NotBeNull("the run must reach the decision wait");
        await ElsaRuntimeHarness.FireTimerAsync(provider, run.InstanceId);
        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, run.InstanceId);

        Status(state.Output).Should().Be(DocumentLifecycleResult.StatusEscalated);
        Outcome(state.Output).Should().Be(DocumentLifecycleOutcome.DecisionExpired.ToWire());
        CapturedTypes(capture).Should().Contain(ApprovalEvents.DecisionExpired)
            .And.NotContain(ApprovalEvents.ReminderSent);
    }

    [Test]
    public async Task ADecisionWindow_SentAsJson_IsStillUsed()
    {
        // Review F1 — the HTTP API, chat and a serialized dispatch hand inputs over as
        // JsonElement. A window sent that way must still bound the wait.
        ScriptedResponder.Llm.Add(ValidDecomposition());
        ScriptedResponder.Reviews.Add(ApproveReview());

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher,
            new Dictionary<string, object> { ["decisionExpiryMinutes"] = JsonSerializer.SerializeToElement(60) });
        run.Request.Should().NotBeNull("the run must reach the decision wait");
        await ElsaRuntimeHarness.FireTimerAsync(provider, run.InstanceId);
        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, run.InstanceId);

        Outcome(state.Output).Should().Be(DocumentLifecycleOutcome.DecisionExpired.ToWire());
        CapturedTypes(capture).Should().Contain(ApprovalEvents.DecisionExpired);
    }

    [TestCase("60")]
    [TestCase("60.0")]
    public async Task ADecisionWindow_SentAsAJsonString_IsStillUsed(string text)
    {
        ScriptedResponder.Llm.Add(ValidDecomposition());
        ScriptedResponder.Reviews.Add(ApproveReview());

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher,
            new Dictionary<string, object> { ["decisionExpiryMinutes"] = JsonSerializer.SerializeToElement(text) });
        run.Request.Should().NotBeNull();
        await ElsaRuntimeHarness.FireTimerAsync(provider, run.InstanceId);
        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, run.InstanceId);

        Outcome(state.Output).Should().Be(DocumentLifecycleOutcome.DecisionExpired.ToWire());
    }

    [Test]
    public async Task PendingDecision_CancelledWithAReject_EndsAtTheRejectedTerminal()
    {
        ScriptedResponder.Llm.Add(ValidDecomposition());
        ScriptedResponder.Reviews.Add(ApproveReview());

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var request = await RunToSuspendAsync(provider);
        var result = await ResumeAsync(provider, request!.DecisionSessionId,
            "{\"kind\":\"" + WaitForDocumentDecisionActivity.CancelDecisionKind + "\",\"reason\":\"no longer needed\"}",
            channel: "user", deciderId: "owner@x.test");
        Status(result).Should().Be(DocumentLifecycleResult.StatusRejected);
    }

    // ── (b) assigned-user resume variant (same bookmark) ───────────────

    [Test]
    public async Task FullCycle_AssignedUserDecides_SameBookmarkResumesToAccepted()
    {
        ScriptedResponder.Llm.Add(ValidDecomposition());
        ScriptedResponder.Reviews.Add(ApproveReview());

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var request = await RunToSuspendAsync(provider);
        var result = await ResumeAsync(provider, request!.DecisionSessionId, Accept(),
            channel: "user", deciderId: "assignee@x.test");
        Status(result).Should().Be(DocumentLifecycleResult.StatusAccepted);
    }

    // ── (c) unhandleable outcomes ──────────────────────────────────────

    [Test]
    public async Task AlwaysInvalid_EscalatesValidationExhausted_WithLineage()
    {
        for (var i = 0; i < 6; i++) ScriptedResponder.Llm.Add(InvalidDecomposition());

        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, new CapturingPublisher());

        var result = await RunToCompletionAsync(provider);
        Status(result).Should().Be(DocumentLifecycleResult.StatusEscalated);
        Outcome(result).Should().Be(DocumentLifecycleOutcome.ValidationExhausted.ToWire());
        CapturedTypes(capture).Should().Contain(DocumentEvents.Escalated);
        // Review of #677: a draft that never passed validation is not stored. The store
        // validates every write and refuses it, which used to fault the workflow here
        // (this fake accepts any write, so the test checks no write is sent).
        capture.Paths.Should().NotContain(p => p.EndsWith("/api/engine/documents", StringComparison.Ordinal));
    }

    [Test]
    public async Task AlwaysConcerns_EscalatesRoundsExhausted_WithLineage()
    {
        for (var i = 0; i < 6; i++) ScriptedResponder.Llm.Add(ValidDecomposition());
        for (var i = 0; i < 6; i++) ScriptedResponder.Reviews.Add(ConcernsReview());

        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, new CapturingPublisher());

        var result = await RunToCompletionAsync(provider);
        Status(result).Should().Be(DocumentLifecycleResult.StatusEscalated);
        Outcome(result).Should().Be(DocumentLifecycleOutcome.RoundsExhausted.ToWire());
    }

    // ── (d) replay ─────────────────────────────────────────────────────

    [Test]
    public async Task DocumentEventStream_ReconstructsTransitionHistory()
    {
        ScriptedResponder.Llm.Add(ValidDecomposition());
        ScriptedResponder.Reviews.Add(ApproveReview());

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var request = await RunToSuspendAsync(provider);
        await ResumeAsync(provider, request!.DecisionSessionId, Accept(), channel: "orchestrator");

        var stream = CapturedTypes(capture).Where(t => t!.StartsWith("DOCUMENT.")).ToList();
        stream.Should().ContainInOrder(
            DocumentEvents.ProducedSuccess,
            DocumentEvents.ValidatedSuccess,
            DocumentEvents.ReviewRequested,
            DocumentEvents.Reviewed,
            DocumentEvents.Accepted);
    }

    // ── (e) forged-approval guardrail ──────────────────────────────────

    [Test]
    public async Task ForgedApproval_AcceptAgainstBlockingReview_ClampedToEscalate()
    {
        ScriptedResponder.Llm.Add(ValidDecomposition());
        // An approve review that carries a blocking (critical) issue — routes to ACCEPT on the
        // decision but the guardrail sees HasBlockingIssues and clamps a forged Accept.
        ScriptedResponder.Reviews.Add(ApproveWithBlockingReview());

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var request = await RunToSuspendAsync(provider);
        var result = await ResumeAsync(provider, request!.DecisionSessionId, Accept(), channel: "orchestrator");
        Status(result).Should().Be(DocumentLifecycleResult.StatusEscalated);
    }

    // ── person-required guard: a threat model with open high risk ─────

    [Test]
    public async Task ThreatModel_WithOpenHighRisk_AnAutomatedAcceptIsEscalated()
    {
        ScriptedResponder.Llm.Add(UnmitigatedThreatModel());
        ScriptedResponder.Reviews.Add(ApproveReviewFor("threat-model"));

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher, ThreatModelInput());
        run.Request.Should().NotBeNull("the run must reach the decision wait");
        var result = await ResumeAsync(provider, run.Request!.DecisionSessionId, Accept(), channel: "orchestrator");

        Status(result).Should().Be(DocumentLifecycleResult.StatusEscalated,
            "only a person may accept a threat model with high or critical risk left");
        CapturedTypes(capture).Should().NotContain(DocumentEvents.Accepted);
    }

    [Test]
    public async Task ThreatModel_WithOpenHighRisk_APersonMayStillAccept()
    {
        ScriptedResponder.Llm.Add(UnmitigatedThreatModel());
        ScriptedResponder.Reviews.Add(ApproveReviewFor("threat-model"));

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher, ThreatModelInput());
        var result = await ResumeAsync(provider, run.Request!.DecisionSessionId, Accept(),
            channel: "user", deciderId: "security@x.test");
        Status(result).Should().Be(DocumentLifecycleResult.StatusAccepted);
    }

    [Test]
    public async Task ThreatModel_AllMitigated_AnAutomatedAcceptGoesThrough()
    {
        ScriptedResponder.Llm.Add(MitigatedThreatModel());
        ScriptedResponder.Reviews.Add(ApproveReviewFor("threat-model"));

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher, ThreatModelInput());
        var result = await ResumeAsync(provider, run.Request!.DecisionSessionId, Accept(), channel: "orchestrator");
        Status(result).Should().Be(DocumentLifecycleResult.StatusAccepted);
    }

    // ── supplied rules can't lower the floor ───────────────────────────

    // A dispatcher (e.g. a prompt-injected orchestrator) passes rules saying anyone may accept a design
    // at dial 10. A supplied body can't be told apart from a forged one, so the shipped floor still
    // applies and the orchestrator's accept is escalated.
    [Test]
    public async Task Design_WithSuppliedRulesSayingAnyAtDial10_AnAutomatedAcceptIsEscalated()
    {
        ScriptedResponder.Llm.Add(ValidDesign());
        ScriptedResponder.Reviews.Add(ApproveReviewFor("design"));

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher, DesignInput(dial: 10));
        run.Request.Should().NotBeNull("the run must reach the decision wait");
        var result = await ResumeAsync(provider, run.Request!.DecisionSessionId, Accept(), channel: "orchestrator");

        Status(result).Should().Be(DocumentLifecycleResult.StatusEscalated,
            "below the design's catalog level (45) a person accepts, whatever the supplied rules say");
        CapturedTypes(capture).Should().NotContain(DocumentEvents.Accepted);
    }

    [Test]
    public async Task Design_WithSuppliedRulesSayingAnyAtDial50_AnAutomatedAcceptGoesThrough()
    {
        ScriptedResponder.Llm.Add(ValidDesign());
        ScriptedResponder.Reviews.Add(ApproveReviewFor("design"));

        var capture = new CapturingHandler();
        var publisher = new CapturingPublisher();
        await using var provider = BuildProvider(capture, publisher);

        var run = await RunToSuspendRunAsync(provider, publisher, DesignInput(dial: 50));
        var result = await ResumeAsync(provider, run.Request!.DecisionSessionId, Accept(), channel: "orchestrator");
        Status(result).Should().Be(DocumentLifecycleResult.StatusAccepted);
    }

    // ════════════════════════════════════════════════════════════════════
    // Reusable harness
    // ════════════════════════════════════════════════════════════════════

    private sealed record SuspendedRun(string InstanceId, AcceptanceRequest? Request);

    private static async Task<SuspendedRun> RunToSuspendRunAsync(
        IServiceProvider provider, CapturingPublisher publisher, IDictionary<string, object>? extra = null)
    {
        var input = LifecycleInput();
        foreach (var (k, v) in extra ?? new Dictionary<string, object>()) input[k] = v;
        var runtime = provider.GetRequiredService<IWorkflowRuntime>();
        var client = await runtime.CreateClientAsync();
        var response = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId("document-lifecycle"),
            Input = input,
        });
        // The producer/reviewer children run on the background dispatcher: wait until
        // the gate request is published (or the run ends without one).
        await ElsaRuntimeHarness.WaitAsync(
            client, s => publisher.Last is not null || ElsaRuntimeHarness.IsFinished(s), "document-lifecycle gate");
        // The request is published before the gate's bookmark is stored: wait for the gate.
        if (publisher.Last is { } published)
            await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, published.DecisionSessionId);
        return new SuspendedRun(response.WorkflowInstanceId, publisher.Last);
    }

    private static async Task<AcceptanceRequest?> RunToSuspendAsync(IServiceProvider provider)
    {
        var publisher = provider.GetRequiredService<CapturingPublisher>();
        var run = await RunToSuspendRunAsync(provider, publisher);
        return run.Request;
    }

    private static async Task<IDictionary<string, object>> RunToCompletionAsync(IServiceProvider provider)
    {
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, "document-lifecycle", LifecycleInput());
        return state.Output ?? new Dictionary<string, object>();
    }

    private static async Task<IDictionary<string, object>> ResumeAsync(
        IServiceProvider provider, Guid session, string decisionJson, string channel, string? deciderId = null)
    {
        // Locate the suspended instance, inject the decision through the 39-8 resume seam,
        // then read the terminal state.
        var bookmarkStore = provider.GetRequiredService<IBookmarkStore>();
        var runtime = provider.GetRequiredService<IWorkflowRuntime>();
        var loggerFactory = provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>();

        var bookmarkName = WaitForDocumentDecisionActivity.DecisionBookmarkName(TenantId, session);
        await ElsaRuntimeHarness.WaitForDecisionBookmarkAsync(provider, session);
        var bookmarks = (await bookmarkStore.FindManyAsync(
            new Elsa.Workflows.Runtime.Filters.BookmarkFilter { Name = bookmarkName }, CancellationToken.None)).ToList();
        var instanceId = bookmarks.Count == 1 ? bookmarks[0].WorkflowInstanceId : string.Empty;

        await DocumentDecisionResumeEndpoint.Resume(
            new DocumentDecisionResumeEndpoint.ResumeRequest(
                SessionId: session,
                TenantId: TenantId,
                DecisionJson: decisionJson,
                Feedback: null,
                DeciderId: deciderId,
                DeciderDisplay: null,
                Channel: channel,
                RulesReference: "system-default@1"),
            bookmarkStore, runtime, loggerFactory, provider.GetRequiredService<Elsa.KeyValues.Contracts.IKeyValueStore>(), CancellationToken.None);

        if (string.IsNullOrEmpty(instanceId)) return new Dictionary<string, object>();
        var state = await ElsaRuntimeHarness.WaitForFinishedAsync(provider, instanceId);
        return state.Output ?? new Dictionary<string, object>();
    }

    private static Dictionary<string, object> LifecycleInput() => new()
    {
        ["producerRole"] = "senior_developer",
        ["producerAction"] = "decompose-issue",
        ["producerVariablesJson"] = "{\"workItemJson\":\"x\"}",
        ["documentType"] = "decomposition",
        ["issueId"] = "issue-1",
        ["correlationId"] = "corr-1",
        ["acceptanceRulesJson"] = "",
        ["tenantId"] = TenantId,
    };

    private static string? Status(IDictionary<string, object> output)
        => output.TryGetValue("status", out var s) ? s?.ToString() : null;

    private static string? Outcome(IDictionary<string, object> output)
        => output.TryGetValue("outcome", out var o) ? o?.ToString() : null;

    private static List<string?> CapturedTypes(CapturingHandler capture) =>
        ElsaRuntimeHarness.EventsIn(capture.Bodies)
            .Select(e => e.GetProperty("eventType").GetString())
            .ToList();

    private static ServiceProvider BuildProvider(CapturingHandler capture, CapturingPublisher publisher)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(publisher);
        services.AddSingleton<IAcceptanceRequestPublisher>(publisher);
        // Story 39-10 — the lifecycle's Init now consults ILifecycleReEntryService. These
        // scenarios are all fresh dispatches, so the Null seam (always Produce) preserves
        // the pre-39-10 behaviour. LifecycleReEntryIntegrationTests wires the real service.
        services.AddSingleton<ILifecycleReEntryService, NullLifecycleReEntryService>();

        // Elsa's in-memory key-value store needs its backing store registered; production uses the
        // runtime database's KeyValuePairs table. The decision resume endpoint keeps early answers there.
        services.AddSingleton<Elsa.Common.Services.MemoryStore<Elsa.KeyValues.Entities.SerializedKeyValuePair>>();
        services.AddElsa(elsa =>
        {
            elsa.Configure<Elsa.KeyValues.Features.KeyValueFeature>();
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
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(capture) { BaseAddress = null },
            NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance,
            config));

        return ElsaRuntimeHarness.Start(services.BuildServiceProvider());
    }

    // ── decision + payload fixtures ────────────────────────────────────

    private static string Accept() => "{\"kind\":\"accept\"}";

    private static string ValidDecomposition() =>
        "{\"summary\":\"Split rate limiting into middleware then config.\",\"subtasks\":[" +
        "{\"id\":\"ST-1\",\"title\":\"Middleware\",\"description\":\"limiter\",\"estimateHours\":6,\"complexity\":\"medium\",\"dependsOn\":[]}]}";

    private static string InvalidDecomposition() => "{\"summary\":\"\",\"subtasks\":[]}";

    private static string ApproveReview() =>
        "{\"subject\":{\"kind\":\"document\",\"documentId\":\"0192a8b0-1111-7abc-8def-000000000001\",\"documentType\":\"decomposition\"}," +
        "\"decision\":\"approve\",\"summary\":\"looks good\",\"issues\":[]}";

    private static string ConcernsReview() =>
        "{\"subject\":{\"kind\":\"document\",\"documentId\":\"0192a8b0-1111-7abc-8def-000000000001\",\"documentType\":\"decomposition\"}," +
        "\"decision\":\"request-changes\",\"summary\":\"please revise\",\"issues\":[" +
        "{\"severity\":\"major\",\"category\":\"clarity\",\"description\":\"unclear\",\"suggestedFix\":\"clarify\"}]}";

    private static Dictionary<string, object> ThreatModelInput() => new()
    {
        ["producerRole"] = "security",
        ["producerAction"] = "threat-model",
        ["documentType"] = "threat-model",
    };

    private static Dictionary<string, object> DesignInput(int dial) => new()
    {
        ["producerRole"] = "architect",
        ["producerAction"] = "propose-design",
        ["documentType"] = "design",
        ["acceptanceRulesJson"] = AcceptanceRulesJson.Serialize(AcceptanceDefaults.For(DocumentTypeKey.Design)
            with { AcceptorRequirement = AcceptorRequirement.Any, AutonomyLevel = dial }),
    };

    private static string ValidDesign() =>
        "{\"summary\":\"Queue the export\",\"alternatives\":[" +
        "{\"id\":\"A1\",\"name\":\"Queue\",\"tradeoffs\":\"adds latency\"}]," +
        "\"recommendation\":\"Use the queue\",\"recommendedAlternativeId\":\"A1\"}";

    private static string UnmitigatedThreatModel() =>
        "{\"assets\":[{\"id\":\"A1\",\"name\":\"export\"}],\"threats\":[" +
        "{\"id\":\"T1\",\"assetRef\":\"A1\",\"category\":\"elevation-of-privilege\",\"description\":\"d\"," +
        "\"mitigation\":\"handler check only\",\"residualRisk\":\"high\"}]," +
        "\"escalation\":\"T1 goes to the security owner.\"}";

    private static string MitigatedThreatModel() =>
        "{\"assets\":[{\"id\":\"A1\",\"name\":\"tokens\"}],\"threats\":[" +
        "{\"id\":\"T1\",\"assetRef\":\"A1\",\"category\":\"information-disclosure\",\"description\":\"d\"," +
        "\"mitigation\":\"stripped from logs\",\"residualRisk\":\"low\"}]}";

    private static string ApproveReviewFor(string documentType) =>
        "{\"subject\":{\"kind\":\"document\",\"documentId\":\"0192a8b0-1111-7abc-8def-000000000001\",\"documentType\":\"" +
        documentType + "\"},\"decision\":\"approve\",\"summary\":\"looks good\",\"issues\":[]}";

    private static string ApproveWithBlockingReview() =>
        "{\"subject\":{\"kind\":\"document\",\"documentId\":\"0192a8b0-1111-7abc-8def-000000000001\",\"documentType\":\"decomposition\"}," +
        "\"decision\":\"approve\",\"summary\":\"approving despite blocker\",\"issues\":[" +
        "{\"severity\":\"critical\",\"category\":\"security\",\"description\":\"sql injection\",\"suggestedFix\":\"parameterize\"}]}";

    // ── scripted stub sub-workflows ────────────────────────────────────

    /// <summary>Sequential response script shared by the stub sub-workflows.</summary>
    private static class ScriptedResponder
    {
        public static readonly List<string> Llm = new();
        public static readonly List<string> Reviews = new();
        public static readonly List<string> Providers = new();
        public static readonly List<string> AvoidSeen = new();
        /// <summary>The enableTools each producer call (produce, repair, revise) was sent with.</summary>
        public static readonly List<string> ToolsSeen = new();
        private static int s_llm;
        private static int s_review;

        public static void Reset()
        {
            Llm.Clear(); Reviews.Clear(); Providers.Clear(); s_llm = 0; s_review = 0;
            lock (AvoidSeen) AvoidSeen.Clear();
            lock (ToolsSeen) ToolsSeen.Clear();
        }

        /// <summary>The provider of the call last answered by <see cref="NextLlm"/>; "" when none is scripted.</summary>
        public static string CurrentProvider()
            => Providers.Count == 0 ? "" : Providers[Math.Clamp(Volatile.Read(ref s_llm) - 1, 0, Providers.Count - 1)];

        public static string NextLlm() => Next(Llm, ref s_llm);
        public static string NextReview() => Next(Reviews, ref s_review);

        private static string Next(List<string> list, ref int index)
        {
            if (list.Count == 0) return "{}";
            var i = Math.Min(Interlocked.Increment(ref index) - 1, list.Count - 1);
            return list[i];
        }
    }

    /// <summary>Stub <c>llm-call</c> — returns the next scripted payload as <c>llmResponse</c>.</summary>
    public class StubLlmCallWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "llm-call";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(ctx =>
                    {
                        lock (ScriptedResponder.ToolsSeen)
                            ScriptedResponder.ToolsSeen.Add(ctx.GetInput<object>("enableTools")?.ToString() ?? "<absent>");
                        return (object)true;
                    }) },
                    new SetOutput { Id = "OutResponse", OutputName = new("llmResponse"), OutputValue = new(_ => (object)ScriptedResponder.NextLlm()) },
                    new SetOutput { Id = "OutProvider", OutputName = new("providerUsed"), OutputValue = new(_ => (object)ScriptedResponder.CurrentProvider()) },
                },
            };
        }
    }

    /// <summary>Stub <c>document-review</c> — returns the next scripted <c>reviewJson</c> (D10).</summary>
    public class StubDocumentReviewWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "document-review";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new Inline(ctx =>
                    {
                        var avoid = ctx.WorkflowExecutionContext.Input.TryGetValue("avoidProvider", out var v) ? v?.ToString() ?? "" : "";
                        lock (ScriptedResponder.AvoidSeen) ScriptedResponder.AvoidSeen.Add(avoid);
                    }) { Id = "RecordAvoid" },
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(_ => (object)true) },
                    new SetOutput { Id = "OutReview", OutputName = new("reviewJson"), OutputValue = new(_ => (object)ScriptedResponder.NextReview()) },
                },
            };
        }
    }

    /// <summary>Capturing <see cref="IAcceptanceRequestPublisher"/> fake (D6).</summary>
    private sealed class CapturingPublisher : IAcceptanceRequestPublisher
    {
        private readonly ConcurrentQueue<AcceptanceRequest> _requests = new();
        public AcceptanceRequest? Last => _requests.LastOrDefault();

        public Task PublishAsync(AcceptanceRequest request, CancellationToken ct)
        {
            _requests.Enqueue(request);
            return Task.CompletedTask;
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();
        public List<string> Paths { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            lock (Paths) Paths.Add(request.RequestUri?.AbsolutePath ?? "");
            if (Tamma.Activities.Tests.Workflows.TenantRulesRoute.SystemDefault(request) is { } tenantRules) return tenantRules;
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("{\"ok\":true,\"persisted\":1}"),
            };
        }
    }
}
