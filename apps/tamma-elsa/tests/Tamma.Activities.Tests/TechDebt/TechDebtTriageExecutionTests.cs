using System.Collections.Concurrent;
using System.Net;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Runtime.Activities;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Activities.TechDebt;
using Tamma.Activities.Tests.Workflows;
using Tamma.Core.Documents.Types;
using Tamma.Core.TechDebt;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.TechDebt;

/// <summary>
/// Story 41-11 — the tech-debt sweep and its item run on the Elsa runtime, with the document
/// lifecycle and the label writer stubbed. The sweep marks each open item <c>tamma:triaging</c>
/// and starts its run without waiting; each item run writes its own labels.
/// </summary>
[TestFixture]
[NonParallelizable]
[Category(ElsaRuntimeHarness.Category)]
public class TechDebtTriageExecutionTests
{
    private const string Repo = "acme/app";
    private const string Tenant = "0192a8b0-0000-7000-8000-000000000042";

    [SetUp]
    public void Reset() => Script.Reset();

    private static DebtIssue Issue(int number, params string[] labels)
        => new(number, $"Debt {number}", "details", labels, $"https://example.test/{number}");

    private static string Decision(string kind, string priority, string automation)
        => $"{{\"kind\":\"{kind}\",\"priority\":\"{priority}\",\"complexity\":\"medium\",\"automation\":\"{automation}\",\"reasoning\":\"r\"}}";

    // ── the sweep ────────────────────────────────────────────────────────

    [Test]
    public async Task The_sweep_marks_and_starts_every_open_item_without_waiting_for_any()
    {
        var source = new FakeSource(
            techDebt: new[] { Issue(1, "tech-debt"), Issue(4, "tech-debt") },
            knownIssues: new[]
            {
                Issue(2, "known-issue", "tamma:chore", "tamma:assist"), // already triaged
                Issue(3, "known-issue", "tamma:p2"),
            });

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);

        // Every item run waits for a person forever; the sweep still finishes.
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "outcome").Should().Be("completed");
        Output(state, "started").Should().Be("3");
        Output(state, "failed").Should().Be("0");
        Script.MarkOrder.Should().Equal(new[] { 3, 1, 4 }, "the filed p2 first, then oldest first; #2 is skipped");
        foreach (var n in new[] { 1, 3, 4 })
            Script.WritesFor(n).First().Add.Should().Equal(TriageLabels.Triaging);
        await ElsaRuntimeHarness.UntilAsync(() => Script.StartedNumbers.Count == 3, "three item runs started");
        Script.StartedNumbers.Should().BeEquivalentTo(new[] { 1, 3, 4 });

        var events = Events(capture);
        events.Should().ContainInOrder(TechDebtTriage.Events.Started, TechDebtTriage.Events.Completed);
        events.Should().NotContain(TechDebtTriage.Events.SweepFailed);
        EventsOf(capture, TechDebtTriage.Events.ItemStarted).Select(e => e.GetProperty("tags").GetProperty("issueNumber").GetString())
            .Should().Equal("3", "1", "4");
        EventsOf(capture, TechDebtTriage.Events.ItemStarted)
            .Should().OnlyContain(e => !string.IsNullOrEmpty(Data(e).GetProperty("instanceId").GetString()));
        var completed = EventData(capture, TechDebtTriage.Events.Completed);
        completed.GetProperty("started").GetInt32().Should().Be(3);
        completed.GetProperty("staleMarks").GetInt32().Should().Be(0);
        completed.GetProperty("alreadyHandled").GetInt32().Should().Be(1);
        completed.GetProperty("leftForNextRun").GetInt32().Should().Be(0);
        completed.GetProperty("truncated").GetBoolean().Should().BeFalse();
    }

    [Test]
    public async Task An_item_that_cannot_be_marked_is_not_started_and_the_sweep_moves_on()
    {
        var source = new FakeSource(techDebt: new[] { Issue(1, "tech-debt"), Issue(4, "tech-debt") }, knownIssues: Array.Empty<DebtIssue>());
        Script.LabelWriteFails.Add(1);

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "started").Should().Be("1");
        Output(state, "failed").Should().Be("1");
        await ElsaRuntimeHarness.UntilAsync(() => Script.StartedNumbers.Count == 1, "one item run started");
        Script.StartedNumbers.Should().Equal(4);
        Events(capture).Count(e => e == TechDebtTriage.Events.ItemFailed).Should().Be(1);
    }

    [Test]
    public async Task A_failed_start_removes_the_mark_records_the_item_and_the_sweep_moves_on()
    {
        var source = new FakeSource(techDebt: new[] { Issue(1, "tech-debt"), Issue(4, "tech-debt") }, knownIssues: Array.Empty<DebtIssue>());
        var starter = new ScriptedStarter(failFor: 1);

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source, starter);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "started").Should().Be("1");
        Output(state, "failed").Should().Be("1");
        starter.Started.Should().Equal(4);
        var writes = Script.WritesFor(1);
        writes.Should().HaveCount(2);
        writes[0].Add.Should().Equal(TriageLabels.Triaging);
        writes[1].Remove.Should().Equal(new[] { TriageLabels.Triaging }, "a run that never started must not leave the mark");
        writes[1].Add.Should().BeEmpty("the next sweep may try it again");
        var failed = EventData(capture, TechDebtTriage.Events.ItemFailed);
        failed.GetProperty("outcome").GetString().Should().Be("start-failed");
        failed.GetProperty("reason").GetString().Should().Contain("dispatcher down");
    }

    [Test]
    public async Task A_stale_mark_is_triaged_again_but_a_live_run_s_mark_is_left_alone()
    {
        var source = new FakeSource(
            techDebt: new[]
            {
                Issue(1, "tech-debt", TriageLabels.Triaging), // its run died
                Issue(2, "tech-debt", TriageLabels.Triaging), // tech-debt-item-triage is running on it
            },
            knownIssues: new[] { Issue(3, "known-issue", TriageLabels.Triaging) }); // triage-item-cycle is running on it

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        await StartAndWaitAsync(provider, TechDebtItemTriageWorkflow.WorkflowDefinitionId, new Dictionary<string, object>
        {
            ["repository"] = Repo, ["tenantId"] = Tenant, ["debtItemJson"] = TechDebtTriage.ItemJson(Issue(2, "tech-debt")),
        }, () => Script.StartedNumbers.Contains(2));
        await StartAndWaitAsync(provider, "triage-item-cycle", new Dictionary<string, object>
        {
            ["repository"] = Repo, ["tenantId"] = Tenant, ["itemJson"] = "{\"Type\":\"issue\",\"Number\":3}",
        }, () => Script.CycleNumbers.Contains(3));

        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "started").Should().Be("1");
        Script.MarkOrder.Should().Equal(1);
        var completed = EventData(capture, TechDebtTriage.Events.Completed);
        completed.GetProperty("staleMarks").GetInt32().Should().Be(1);
        completed.GetProperty("alreadyHandled").GetInt32().Should().Be(2);
    }

    [Test]
    public async Task A_sweep_that_faults_records_that_it_failed()
    {
        var source = new FakeSource(techDebt: Array.Empty<DebtIssue>(), knownIssues: Array.Empty<DebtIssue>())
        { Crash = true };

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        await ElsaRuntimeHarness.UntilAsync(() => Events(capture).Contains(TechDebtTriage.Events.SweepFailed), "SWEEP.FAILED written");
        EventData(capture, TechDebtTriage.Events.SweepFailed).GetProperty("outcome").GetString().Should().Be("faulted");
    }

    [Test]
    public async Task A_limit_given_to_the_sweep_leaves_the_rest_and_reports_them()
    {
        var source = new FakeSource(
            techDebt: new[] { Issue(1, "tech-debt"), Issue(2, "tech-debt"), Issue(3, "tech-debt") },
            knownIssues: Array.Empty<DebtIssue>());

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant, ["maxItems"] = 2 });

        Script.MarkOrder.Should().Equal(1, 2);
        Output(state, "leftForNextRun").Should().Be("1");
        EventData(capture, TechDebtTriage.Events.Completed).GetProperty("leftForNextRun").GetInt32().Should().Be(1);
    }

    [Test]
    public async Task A_read_that_stopped_at_the_page_limit_is_reported()
    {
        var source = new FakeSource(techDebt: new[] { Issue(1, "tech-debt") }, knownIssues: Array.Empty<DebtIssue>())
        { Truncated = true };

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "truncated").Should().Be("True");
        EventData(capture, TechDebtTriage.Events.Completed).GetProperty("truncated").GetBoolean().Should().BeTrue();
    }

    [Test]
    public async Task A_failed_read_fails_the_sweep_and_starts_nothing()
    {
        var source = new FakeSource(techDebt: Array.Empty<DebtIssue>(), knownIssues: Array.Empty<DebtIssue>())
        { FailWith = "Listing 'tech-debt' issues failed with status 502." };

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "outcome").Should().Be("failed");
        Output(state, "failureReason").Should().Contain("502");
        Script.MarkOrder.Should().BeEmpty();
        Events(capture).Should().Contain(TechDebtTriage.Events.SweepFailed).And.NotContain(TechDebtTriage.Events.Completed);
    }

    [Test]
    public async Task No_repository_fails_without_reading_anything()
    {
        var source = new FakeSource(techDebt: new[] { Issue(1, "tech-debt") }, knownIssues: Array.Empty<DebtIssue>());

        await using var provider = BuildSweepProvider(new CapturingHandler(), source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["tenantId"] = Tenant });

        Output(state, "outcome").Should().Be("failed");
        source.Calls.Should().Be(0);
        Script.MarkOrder.Should().BeEmpty();
    }

    [TestCase("")]
    [TestCase("   ")]
    public async Task No_tenant_fails_without_reading_anything(string tenant)
    {
        var source = new FakeSource(techDebt: new[] { Issue(1, "tech-debt") }, knownIssues: Array.Empty<DebtIssue>());

        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = tenant });

        Output(state, "outcome").Should().Be("failed");
        Output(state, "failureReason").Should().Contain("tenant");
        source.Calls.Should().Be(0);
        Script.MarkOrder.Should().BeEmpty();
    }

    // ── one item run ─────────────────────────────────────────────────────

    [Test]
    public async Task An_accepted_decision_writes_its_labels_replaces_the_filed_priority_and_clears_the_marker()
    {
        Script.Lifecycle[7] = ("accepted", null, Decision("backend-bug", "p0", "needs-human"));

        var capture = new CapturingHandler();
        var state = await RunItemAsync(capture, Issue(7, "tech-debt", "tamma:p3", TriageLabels.Triaging));

        Output(state, "accepted").Should().Be("True");
        var write = Script.WritesFor(7).Single();
        write.Add.Should().BeEquivalentTo("tamma:backend-bug", "tamma:p0", "tamma:needs-human");
        write.Remove.Should().BeEquivalentTo("tamma:p3", TriageLabels.Triaging);
        Events(capture).Should().Contain(TechDebtTriage.Events.Item).And.NotContain(TechDebtTriage.Events.ItemFailed);
        EventData(capture, TechDebtTriage.Events.Item).GetProperty("outcome").GetString().Should().Be("accepted");
    }

    [TestCase("rejected", null)]
    [TestCase("escalated", "decision-expired")]
    [TestCase("escalated", "review-undecidable")]
    public async Task A_decision_that_was_not_accepted_goes_to_a_person(string status, string? outcome)
    {
        // An escalated run can still return its draft; a draft never becomes labels.
        Script.Lifecycle[3] = (status, outcome, Decision("chore", "p1", "auto"));

        var capture = new CapturingHandler();
        var state = await RunItemAsync(capture, Issue(3, "known-issue", "tamma:p2", TriageLabels.Triaging));

        Output(state, "accepted").Should().Be("False");
        var write = Script.WritesFor(3).Single();
        write.Add.Should().Equal(TriageLabels.NeedsHuman);
        write.Remove.Should().Equal(TriageLabels.Triaging);
        Events(capture).Should().Contain(TechDebtTriage.Events.ItemNeedsHuman)
            .And.NotContain(TechDebtTriage.Events.ItemFailed, "a person's decision is not a failure");
        EventData(capture, TechDebtTriage.Events.ItemNeedsHuman).GetProperty("outcome").GetString().Should().Be("not-accepted");
    }

    [Test]
    public async Task A_run_that_returned_nothing_is_marked_as_an_error_not_handed_to_a_person()
    {
        // No scripted lifecycle result: the lifecycle run ended without a status.
        var capture = new CapturingHandler();
        var state = await RunItemAsync(capture, Issue(5, "tech-debt", TriageLabels.Triaging));

        Output(state, "accepted").Should().Be("False");
        var write = Script.WritesFor(5).Single();
        write.Add.Should().Equal(TriageLabels.Error);
        write.Remove.Should().Equal(TriageLabels.Triaging);
        EventData(capture, TechDebtTriage.Events.ItemFailed).GetProperty("reason").GetString().Should().Contain("failed");
        EventData(capture, TechDebtTriage.Events.ItemFailed).GetProperty("outcome").GetString().Should().Be("run-failed");
    }

    [Test]
    public async Task A_run_whose_drafts_never_validated_is_marked_as_an_error()
    {
        Script.Lifecycle[6] = ("escalated", "validation-exhausted", "");

        var state = await RunItemAsync(new CapturingHandler(), Issue(6, "tech-debt", TriageLabels.Triaging));

        Output(state, "accepted").Should().Be("False");
        Script.WritesFor(6).Single().Add.Should().Equal(TriageLabels.Error);
    }

    [Test]
    public async Task Labels_that_cannot_be_written_are_recorded_and_never_counted_as_triaged()
    {
        Script.Lifecycle[8] = ("accepted", null, Decision("chore", "p2", "auto"));
        Script.LabelWriteFails.Add(8);

        var capture = new CapturingHandler();
        var state = await RunItemAsync(capture, Issue(8, "tech-debt", TriageLabels.Triaging));

        Output(state, "labelsWritten").Should().Be("False");
        var events = Events(capture);
        events.Should().Contain(TechDebtTriage.Events.ItemFailed).And.NotContain(TechDebtTriage.Events.Item);
        EventData(capture, TechDebtTriage.Events.ItemFailed).GetProperty("reason").GetString().Should().Contain("labels");
        EventData(capture, TechDebtTriage.Events.ItemFailed).GetProperty("outcome").GetString().Should().Be("labels-failed");
    }

    [Test]
    public async Task An_item_run_without_an_issue_records_that_it_skipped()
    {
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, null, elsa =>
        {
            elsa.AddWorkflow<TechDebtItemTriageWorkflow>();
            elsa.AddWorkflow<StubDocumentLifecycleWorkflow>();
        });
        await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtItemTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant, ["debtItemJson"] = "{}" });

        EventData(capture, TechDebtTriage.Events.ItemFailed).GetProperty("outcome").GetString().Should().Be("skipped");
        Script.WritesFor(0).Should().BeEmpty();
    }

    [Test]
    public async Task An_item_run_that_faults_clears_its_mark_marks_an_error_and_is_recorded()
    {
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, null, elsa =>
        {
            elsa.AddWorkflow<TechDebtItemTriageWorkflow>();
            elsa.AddWorkflow<StubDocumentLifecycleWorkflow>();
        }, reEntryFails: true);
        await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtItemTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object>
            {
                ["repository"] = Repo, ["tenantId"] = Tenant,
                ["debtItemJson"] = TechDebtTriage.ItemJson(Issue(9, "tech-debt", TriageLabels.Triaging)),
            });

        await ElsaRuntimeHarness.UntilAsync(() => Script.WritesFor(9).Count == 1, "the mark is cleared after the fault");
        var write = Script.WritesFor(9).Single();
        write.Add.Should().Equal(TriageLabels.Error);
        write.Remove.Should().Equal(TriageLabels.Triaging);
        await ElsaRuntimeHarness.UntilAsync(() => Events(capture).Contains(TechDebtTriage.Events.ItemFailed), "ITEM_FAILED written");
        var failed = EventData(capture, TechDebtTriage.Events.ItemFailed);
        failed.GetProperty("outcome").GetString().Should().Be("faulted");
    }

    // ── harness ──────────────────────────────────────────────────────────

    private static string? Output(WorkflowState state, string key)
        => state.Output.TryGetValue(key, out var v) ? v?.ToString() : null;

    private static List<string?> Events(CapturingHandler capture)
    {
        lock (capture.Bodies)
            return ElsaRuntimeHarness.EventsIn(capture.Bodies.ToList()).Select(e => e.GetProperty("eventType").GetString()).ToList();
    }

    private static List<JsonElement> EventsOf(CapturingHandler capture, string type)
    {
        lock (capture.Bodies)
            return ElsaRuntimeHarness.EventsIn(capture.Bodies.ToList()).Where(e => e.GetProperty("eventType").GetString() == type).ToList();
    }

    private static JsonElement EventData(CapturingHandler capture, string type) => Data(EventsOf(capture, type).Single());

    private static JsonElement Data(JsonElement evt)
    {
        var data = evt.GetProperty("data");
        return data.ValueKind == JsonValueKind.String ? JsonDocument.Parse(data.GetString()!).RootElement : data;
    }

    private static async Task StartAndWaitAsync(ServiceProvider provider, string definitionId, Dictionary<string, object> input, Func<bool> running)
    {
        var dispatcher = provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowDispatcher>();
        var versionId = await Tamma.Activities.Core.PublishedWorkflowDispatch.ResolvePublishedVersionIdAsync(
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(), definitionId);
        await dispatcher.DispatchAsync(new Elsa.Workflows.Runtime.Requests.DispatchWorkflowDefinitionRequest(versionId) { Input = input }, default);
        await ElsaRuntimeHarness.UntilAsync(running, $"{definitionId} running");
        // The stub records its issue while it runs; the run is saved as suspended a moment later.
        var store = provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>();
        for (var i = 0; i < 100; i++)
        {
            var saved = await store.FindManyAsync(new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter
            {
                DefinitionId = definitionId,
                WorkflowStatus = Elsa.Workflows.WorkflowStatus.Running,
                WorkflowSubStatus = Elsa.Workflows.WorkflowSubStatus.Suspended,
            });
            if (saved.Any()) return;
            await Task.Delay(50);
        }
        throw new TimeoutException($"{definitionId} was never saved as suspended");
    }

    private static async Task<WorkflowState> RunItemAsync(CapturingHandler capture, DebtIssue issue)
    {
        await using var provider = BuildProvider(capture, null, elsa =>
        {
            elsa.AddWorkflow<TechDebtItemTriageWorkflow>();
            elsa.AddWorkflow<StubDocumentLifecycleWorkflow>();
        });
        return await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtItemTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object>
            {
                ["repository"] = Repo,
                ["debtItemJson"] = TechDebtTriage.ItemJson(issue),
                ["tenantId"] = Tenant,
            });
    }

    private static ServiceProvider BuildSweepProvider(CapturingHandler capture, FakeSource source, IDebtItemRunStarter? starter = null)
        => BuildProvider(capture, source, elsa =>
        {
            elsa.AddWorkflow<TechDebtTriageWorkflow>();
            elsa.AddWorkflow<StubItemTriageWorkflow>();
            elsa.AddWorkflow<StubTriageItemCycleWorkflow>();
        }, starter: starter);

    private static ServiceProvider BuildProvider(
        CapturingHandler capture, FakeSource? source, Action<Elsa.Features.Services.IModule> workflows,
        bool reEntryFails = false, IDebtItemRunStarter? starter = null)
    {
        var services = new ServiceCollection();
        services.AddLogging();
        if (source is not null) services.AddSingleton<IDebtIssueSource>(source);
        if (starter is not null) services.AddSingleton(starter);
        if (reEntryFails) services.AddSingleton<ILifecycleReEntryService, FailingReEntryService>();
        else services.AddSingleton<ILifecycleReEntryService, NullLifecycleReEntryService>();
        services.AddElsa(elsa =>
        {
            elsa.AddActivitiesFrom<EmitTechDebtEventActivity>();
            workflows(elsa);
            elsa.AddWorkflow<StubUpdateIssueStatusWorkflow>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());
        });
        var config = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Tamma:ApiUrl"] = "http://tamma.test" })
            .Build();
        services.AddSingleton<IConfiguration>(config);
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(capture), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));
        return ElsaRuntimeHarness.Start(services.BuildServiceProvider());
    }

    private sealed class FakeSource(DebtIssue[] techDebt, DebtIssue[] knownIssues) : IDebtIssueSource
    {
        public string? FailWith { get; init; }
        public bool Truncated { get; init; }
        /// <summary>Throw an error the activity does not expect, so the sweep faults.</summary>
        public bool Crash { get; init; }
        public int Calls;

        public Task<DebtIssueListing> ListOpenAsync(string repository, string? tenantId, string label, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Crash) throw new InvalidOperationException("unexpected");
            if (FailWith is not null) throw new DebtIssueSourceException(FailWith);
            repository.Should().Be(Repo);
            tenantId.Should().Be(Tenant);
            return Task.FromResult(new DebtIssueListing(label == TechDebtTriage.TechDebtLabel ? techDebt : knownIssues, Truncated));
        }
    }

    private static class Script
    {
        /// <summary>Issue number → what the stub lifecycle returns; no entry → it returns nothing.</summary>
        public static readonly ConcurrentDictionary<int, (string Status, string? Outcome, string DocumentJson)> Lifecycle = new();
        public static readonly ConcurrentBag<int> LabelWriteFails = new();
        public static readonly List<int> StartedNumbers = new();
        public static readonly List<int> CycleNumbers = new();
        private static readonly List<(int Number, string[] Add, string[] Remove)> Writes = new();

        public static List<int> MarkOrder
        {
            get
            {
                lock (Writes)
                    return Writes.Where(w => w.Add.Contains(TriageLabels.Triaging)).Select(w => w.Number).ToList();
            }
        }

        public static List<(string[] Add, string[] Remove)> WritesFor(int number)
        {
            lock (Writes) return Writes.Where(w => w.Number == number).Select(w => (w.Add, w.Remove)).ToList();
        }

        public static void Write(int number, string[] add, string[] remove)
        {
            lock (Writes) Writes.Add((number, add, remove));
        }

        public static void Reset()
        {
            Lifecycle.Clear();
            LabelWriteFails.Clear();
            lock (StartedNumbers) StartedNumbers.Clear();
            lock (CycleNumbers) CycleNumbers.Clear();
            lock (Writes) Writes.Clear();
        }

        public static int NumberOf(string? itemJson)
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(itemJson) ? "{}" : itemJson);
            return doc.RootElement.TryGetProperty("number", out var n) ? n.GetInt32() : 0;
        }

        public static string[] Strings(object? raw)
        {
            if (raw is null) return Array.Empty<string>();
            using var doc = JsonDocument.Parse(JsonSerializer.Serialize(raw));
            return doc.RootElement.ValueKind == JsonValueKind.Array
                ? doc.RootElement.EnumerateArray().Select(e => e.GetString() ?? "").ToArray()
                : Array.Empty<string>();
        }
    }

    /// <summary>Stub <c>tech-debt-item-triage</c>: records the item, then waits for a person forever.</summary>
    public class StubItemTriageWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = TechDebtItemTriageWorkflow.WorkflowDefinitionId;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutStarted", OutputName = new("started"), OutputValue = new(ctx =>
                    {
                        var number = Script.NumberOf(ctx.GetInput<string>("debtItemJson"));
                        lock (Script.StartedNumbers) Script.StartedNumbers.Add(number);
                        return (object)number;
                    }) },
                    new Event("tech-debt-test-never") { Id = "WaitForever" },
                },
            };
        }
    }

    /// <summary>Stub <c>triage-item-cycle</c> (issue-triage's run): records the item, then waits forever.</summary>
    public class StubTriageItemCycleWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "triage-item-cycle";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutCycle", OutputName = new("started"), OutputValue = new(ctx =>
                    {
                        using var doc = JsonDocument.Parse(ctx.GetInput<string>("itemJson") ?? "{}");
                        var number = doc.RootElement.GetProperty("Number").GetInt32();
                        lock (Script.CycleNumbers) Script.CycleNumbers.Add(number);
                        return (object)number;
                    }) },
                    new Event("triage-cycle-test-never") { Id = "WaitForever" },
                },
            };
        }
    }

    /// <summary>A starter that fails for one issue and records the others without starting anything.</summary>
    private sealed class ScriptedStarter(int failFor) : IDebtItemRunStarter
    {
        public List<int> Started { get; } = new();

        public Task<string> StartAsync(string repository, string debtItemJson, string tenantId, int issueNumber, CancellationToken ct)
        {
            if (issueNumber == failFor) throw new InvalidOperationException("dispatcher down");
            lock (Started) Started.Add(issueNumber);
            return Task.FromResult($"instance-{issueNumber}");
        }
    }

    /// <summary>A re-entry read that fails like a database error, so the item run faults.</summary>
    private sealed class FailingReEntryService : ILifecycleReEntryService
    {
        public Task<Tamma.Core.Documents.Resume.LifecycleResumePosition> ReconstructAsync(
            Guid? tenantId, string issueId, string documentTypeKey, CancellationToken ct)
            => throw new InvalidOperationException("database unavailable");

        public Task<Tamma.Core.Documents.DocumentEnvelope?> GetDocumentBodyAsync(Guid? tenantId, Guid documentId, CancellationToken ct)
            => throw new InvalidOperationException("database unavailable");
    }

    /// <summary>Stub <c>document-lifecycle</c>: returns the scripted exit for the issue, or nothing.</summary>
    public class StubDocumentLifecycleWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "document-lifecycle";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutStatus", OutputName = new("status"), OutputValue = new(ctx => (object)(Scripted(ctx)?.Status ?? "")) },
                    new SetOutput { Id = "OutOutcome", OutputName = new("outcome"), OutputValue = new(ctx => (object)(Scripted(ctx)?.Outcome ?? "")) },
                    new SetOutput { Id = "OutDocumentJson", OutputName = new("documentJson"), OutputValue = new(ctx => (object)(Scripted(ctx)?.DocumentJson ?? "")) },
                    new SetOutput { Id = "OutDocumentId", OutputName = new("documentId"), OutputValue = new(_ => (object)"doc-1") },
                },
            };
        }

        private static (string Status, string? Outcome, string DocumentJson)? Scripted(Elsa.Expressions.Models.ExpressionExecutionContext ctx)
        {
            var issueId = ctx.GetInput<string>("issueId") ?? "";
            var number = int.TryParse(issueId[(issueId.LastIndexOf('#') + 1)..], out var n) ? n : 0;
            return Script.Lifecycle.TryGetValue(number, out var exit) ? exit : null;
        }
    }

    /// <summary>Stub <c>update-issue-status</c>: records the label change; fails for scripted issues.</summary>
    public class StubUpdateIssueStatusWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "update-issue-status";
            builder.Root = new Sequence
            {
                Activities =
                {
                    new SetOutput { Id = "OutSuccess", OutputName = new("success"), OutputValue = new(ctx =>
                    {
                        var number = Convert.ToInt32(ctx.GetInput<object>("issueNumber")?.ToString());
                        Script.Write(number, Script.Strings(ctx.GetInput<object>("addLabels")),
                            Script.Strings(ctx.GetInput<object>("removeLabels")));
                        return (object)!Script.LabelWriteFails.Contains(number);
                    }) },
                    new SetOutput { Id = "OutReason", OutputName = new("exitReason"), OutputValue = new(_ => (object)"issue-update-failed") },
                },
            };
        }
    }

    private sealed class CapturingHandler : HttpMessageHandler
    {
        public List<string> Bodies { get; } = new();

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            if (request.Content is not null)
            {
                var body = await request.Content.ReadAsStringAsync(cancellationToken);
                lock (Bodies) Bodies.Add(body);
            }
            return new HttpResponseMessage(HttpStatusCode.Created) { Content = new StringContent("{\"ok\":true,\"persisted\":1}") };
        }
    }
}
