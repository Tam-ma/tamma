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
            .Should().OnlyContain(e => !string.IsNullOrEmpty(Data(e).GetProperty("instanceId").GetString())
                && Data(e).GetProperty("outcome").GetString() == "started");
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
        // Started the way the sweep starts it: named for its issue, with its hold saved.
        var starter = new DispatchDebtItemRunStarter(
            provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowDispatcher>(),
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(),
            provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>(),
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceManager>());
        await starter.StartAsync(Repo, TechDebtTriage.ItemJson(Issue(2, "tech-debt")), Tenant, 2, default);
        await ElsaRuntimeHarness.UntilAsync(() => Script.StartedNumbers.Contains(2), "item run #2 started");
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

    // ── round 3: runs that end badly after a resume, cancels, overlapping sweeps, stuck runs ──

    [Test]
    public async Task An_item_run_that_faults_after_it_resumed_still_clears_its_mark_and_names_its_issue()
    {
        // Elsa keeps only declared inputs once a run suspends, so the end-of-run cleanup must not
        // depend on the inputs the run was started with.
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, null, elsa => elsa.AddWorkflow<StubResumeThenFaultItemWorkflow>());
        await StartAndWaitAsync(provider, TechDebtItemTriageWorkflow.WorkflowDefinitionId, new Dictionary<string, object>
        {
            ["repository"] = Repo, ["tenantId"] = Tenant, ["debtItemJson"] = TechDebtTriage.ItemJson(Issue(9, "tech-debt")),
        }, () => Script.StartedNumbers.Contains(9));

        await provider.GetRequiredService<Elsa.Workflows.Runtime.IEventPublisher>()
            .PublishAsync(StubResumeThenFaultItemWorkflow.ResumeEvent);

        await ElsaRuntimeHarness.UntilAsync(() => Script.WritesFor(9).Count == 1, "the mark is cleared after the fault");
        var write = Script.WritesFor(9).Single();
        write.Add.Should().Equal(TriageLabels.Error);
        write.Remove.Should().Equal(TriageLabels.Triaging);
        await ElsaRuntimeHarness.UntilAsync(() => Events(capture).Contains(TechDebtTriage.Events.ItemFailed), "ITEM_FAILED written");
        var failed = EventsOf(capture, TechDebtTriage.Events.ItemFailed).Single();
        Data(failed).GetProperty("outcome").GetString().Should().Be("faulted");
        failed.GetProperty("tags").GetProperty("issueNumber").GetString().Should().Be("9");
        failed.GetProperty("tags").GetProperty("repository").GetString().Should().Be(Repo);
        failed.GetProperty("tags").GetProperty("tenantId").GetString().Should().Be(Tenant);
    }

    [Test]
    public async Task A_sweep_that_faults_after_it_resumed_records_its_repository_and_tenant()
    {
        var capture = new CapturingHandler();
        var source = new FakeSource(techDebt: new[] { Issue(1, "tech-debt") }, knownIssues: Array.Empty<DebtIssue>());
        await using var provider = BuildProvider(capture, source, elsa =>
        {
            elsa.AddWorkflow<TechDebtTriageWorkflow>();
            elsa.AddWorkflow<StubItemTriageWorkflow>();
            elsa.AddWorkflow<StubTriageItemCycleWorkflow>();
        }, starter: new ThrowingStarter());   // throws past the start activity's catch, so the sweep faults

        // The sweep suspends while it marks #1 (the label write waits), then faults on resume.
        Script.HoldMarks = true;
        var dispatcher = provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowDispatcher>();
        var versionId = await PublishedWorkflowDispatch.ResolvePublishedVersionIdAsync(
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(), TechDebtTriageWorkflow.WorkflowDefinitionId);
        await dispatcher.DispatchAsync(new Elsa.Workflows.Runtime.Requests.DispatchWorkflowDefinitionRequest(versionId)
        {
            Input = new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant },
        }, default);
        await ElsaRuntimeHarness.UntilAsync(() => Script.HeldMarks == 1, "the sweep waits on its mark");
        await SuspendedAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId);
        await provider.GetRequiredService<Elsa.Workflows.Runtime.IEventPublisher>().PublishAsync(StubUpdateIssueStatusWorkflow.ReleaseEvent);

        await ElsaRuntimeHarness.UntilAsync(() => Events(capture).Contains(TechDebtTriage.Events.SweepFailed), "SWEEP.FAILED written");
        var failed = EventsOf(capture, TechDebtTriage.Events.SweepFailed).Single();
        failed.GetProperty("tags").GetProperty("repository").GetString().Should().Be(Repo);
        failed.GetProperty("tags").GetProperty("tenantId").GetString().Should().Be(Tenant);
    }

    [Test]
    public async Task A_cancelled_item_run_clears_its_mark_and_is_recorded()
    {
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, null, elsa => elsa.AddWorkflow<StubItemTriageWorkflow>());
        await StartAndWaitAsync(provider, TechDebtItemTriageWorkflow.WorkflowDefinitionId, new Dictionary<string, object>
        {
            ["repository"] = Repo, ["tenantId"] = Tenant, ["debtItemJson"] = TechDebtTriage.ItemJson(Issue(6, "tech-debt")),
        }, () => Script.StartedNumbers.Contains(6));
        var instanceId = (await SuspendedAsync(provider, TechDebtItemTriageWorkflow.WorkflowDefinitionId)).Id;

        await provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowCancellationService>().CancelWorkflowAsync(instanceId);

        await ElsaRuntimeHarness.UntilAsync(() => Script.WritesFor(6).Count == 1, "the mark is cleared after the cancel");
        Script.WritesFor(6).Single().Remove.Should().Equal(TriageLabels.Triaging);
        await ElsaRuntimeHarness.UntilAsync(() => Events(capture).Contains(TechDebtTriage.Events.ItemFailed), "ITEM_FAILED written");
        Data(EventsOf(capture, TechDebtTriage.Events.ItemFailed).Single()).GetProperty("outcome").GetString().Should().Be("cancelled");
    }

    [Test]
    public async Task A_run_that_faults_after_its_labels_were_written_keeps_them()
    {
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, null, elsa => elsa.AddWorkflow<StubLabelsWrittenThenFaultItemWorkflow>());
        await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtItemTriageWorkflow.WorkflowDefinitionId, new Dictionary<string, object>
        {
            ["repository"] = Repo, ["tenantId"] = Tenant, ["debtItemJson"] = TechDebtTriage.ItemJson(Issue(8, "tech-debt")),
        });

        await ElsaRuntimeHarness.UntilAsync(() => Events(capture).Contains(TechDebtTriage.Events.ItemFailed), "ITEM_FAILED written");
        var failed = Data(EventsOf(capture, TechDebtTriage.Events.ItemFailed).Single());
        failed.GetProperty("outcome").GetString().Should().Be("faulted");
        failed.GetProperty("labelsAlreadyWritten").GetBoolean().Should().BeTrue();
        await Task.Delay(500);
        Script.WritesFor(8).Should().BeEmpty("an issue whose labels were written is not marked as an error");
    }

    [Test]
    public async Task A_second_sweep_for_the_same_repository_exits_while_one_is_running()
    {
        var capture = new CapturingHandler();
        var gate = new TaskCompletionSource();
        var source = new FakeSource(techDebt: new[] { Issue(1, "tech-debt") }, knownIssues: Array.Empty<DebtIssue>()) { Gate = gate.Task };
        await using var provider = BuildSweepProvider(capture, source);

        var dispatcher = provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowDispatcher>();
        var versionId = await PublishedWorkflowDispatch.ResolvePublishedVersionIdAsync(
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(), TechDebtTriageWorkflow.WorkflowDefinitionId);
        await dispatcher.DispatchAsync(new Elsa.Workflows.Runtime.Requests.DispatchWorkflowDefinitionRequest(versionId)
        {
            Input = new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant },
        }, default);
        await ElsaRuntimeHarness.UntilAsync(() => source.Calls >= 1, "the first sweep is reading");

        // A second sweep that wrongly went on would block on the same gate; it must end on its own.
        try
        {
            WorkflowState second;
            try
            {
                second = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
                    new Dictionary<string, object> { ["repository"] = Repo.ToUpperInvariant(), ["tenantId"] = Tenant })
                    .WaitAsync(TimeSpan.FromSeconds(60));
            }
            catch (TimeoutException)
            {
                throw new AssertionException("the second sweep did not end while the first was running");
            }

            Output(second, "outcome").Should().Be("already-running");
            Output(second, "started").Should().Be("0");
            source.Calls.Should().Be(1, "the second sweep reads nothing");
            var skipped = EventsOf(capture, TechDebtTriage.Events.SweepFailed).Single();
            Data(skipped).GetProperty("outcome").GetString().Should().Be("already-running");
        }
        finally
        {
            gate.TrySetResult();
        }
        await ElsaRuntimeHarness.UntilAsync(() => Events(capture).Contains(TechDebtTriage.Events.Completed), "the first sweep finishes");
        Script.MarkOrder.Should().Equal(1);
    }

    [Test]
    public async Task A_sweep_for_another_repository_or_tenant_is_not_blocked()
    {
        var capture = new CapturingHandler();
        var gate = new TaskCompletionSource();
        var source = new FakeSource(techDebt: Array.Empty<DebtIssue>(), knownIssues: Array.Empty<DebtIssue>()) { Gate = gate.Task, AnyRepository = true };
        await using var provider = BuildSweepProvider(capture, source);
        var dispatcher = provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowDispatcher>();
        var versionId = await PublishedWorkflowDispatch.ResolvePublishedVersionIdAsync(
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(), TechDebtTriageWorkflow.WorkflowDefinitionId);
        await dispatcher.DispatchAsync(new Elsa.Workflows.Runtime.Requests.DispatchWorkflowDefinitionRequest(versionId)
        {
            Input = new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant },
        }, default);
        await ElsaRuntimeHarness.UntilAsync(() => source.Calls >= 1, "the first sweep is reading");

        source.Gate = null;
        try
        {
            var other = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
                    new Dictionary<string, object> { ["repository"] = "acme/other", ["tenantId"] = Tenant })
                .WaitAsync(TimeSpan.FromSeconds(60));
            Output(other, "outcome").Should().Be("completed");
        }
        finally
        {
            gate.TrySetResult();
        }
    }

    [Test]
    public async Task A_started_item_run_holds_its_issue_before_it_has_run()
    {
        // The stale-mark check must not take an issue whose run was just handed out but has not
        // executed yet: the run is saved, with the issue it holds, before the start returns.
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, null, elsa => elsa.AddWorkflow<StubItemTriageWorkflow>());
        var starter = new DispatchDebtItemRunStarter(
            provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowDispatcher>(),
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(),
            provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>(),
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceManager>());
        Script.BlockItemStart = true;

        var instanceId = await starter.StartAsync(Repo, TechDebtTriage.ItemJson(Issue(12, "tech-debt")), Tenant, 12, default);

        var saved = await provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>().FindAsync(
            new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter { Id = instanceId });
        saved.Should().NotBeNull("the run is saved before the start returns");
        MarkingRunHold.TryRead(saved!.WorkflowState.Properties, Repo, Tenant, out var held).Should().BeTrue();
        held.Should().Be(12);
        Script.BlockItemStart = false;
        await ElsaRuntimeHarness.UntilAsync(() => Script.StartedNumbers.Contains(12), "the run then starts with its inputs");
    }

    [TestCase(1.0, "0", TestName = "A run waiting two days on a child that is still live keeps its issue")]
    [TestCase(48.0, "1", TestName = "A run waiting two days on a child that went stale too lets its issue go")]
    public async Task A_run_waiting_on_a_live_child_keeps_its_issue_past_the_limit(double childHoursOld, string expectedStarted)
    {
        // The item run waits (saved at T0) while its lifecycle child drafts, reviews and then
        // waits at its own decision gate. The parent's last save stays at T0.
        var source = new FakeSource(techDebt: new[] { Issue(5, "tech-debt", TriageLabels.Triaging) }, knownIssues: Array.Empty<DebtIssue>());
        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        var store = provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>();
        var properties = new Dictionary<string, object>();
        MarkingRunHold.Remember("tech-debt-item-triage", new Dictionary<string, object>
        {
            ["repository"] = Repo, ["tenantId"] = Tenant, ["debtItemJson"] = TechDebtTriage.ItemJson(Issue(5, "tech-debt")),
        }, properties);
        var parentId = await SaveRunAsync(store, TechDebtItemTriageWorkflow.WorkflowDefinitionId, WorkflowSubStatus.Suspended, 48.0,
            MarkingRunHold.RunName(Tenant, Repo, 5), properties, parent: null);
        var childId = await SaveRunAsync(store, "document-lifecycle", WorkflowSubStatus.Suspended, 47.0, null, new(), parent: parentId);
        // The child itself waits on its own children: the review it dispatched, still live or not.
        await SaveRunAsync(store, "document-review", WorkflowSubStatus.Suspended, childHoursOld, null, new(), parent: childId);

        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "started").Should().Be(expectedStarted);
    }

    private static async Task<string> SaveRunAsync(Elsa.Workflows.Management.IWorkflowInstanceStore store, string definitionId,
        WorkflowSubStatus subStatus, double hoursOld, string? name, Dictionary<string, object> properties, string? parent)
    {
        var at = DateTimeOffset.UtcNow.AddHours(-hoursOld);
        var id = Guid.NewGuid().ToString();
        await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
        {
            Id = id, DefinitionId = definitionId, DefinitionVersionId = "v1", Version = 1,
            Status = WorkflowStatus.Running, SubStatus = subStatus, Name = name, ParentWorkflowInstanceId = parent,
            CreatedAt = at, UpdatedAt = at,
            WorkflowState = new WorkflowState
            {
                Id = id, DefinitionId = definitionId, DefinitionVersionId = "v1", ParentWorkflowInstanceId = parent,
                Status = WorkflowStatus.Running, SubStatus = subStatus, Properties = properties,
                CreatedAt = at, UpdatedAt = at,
            },
        });
        return id;
    }

    [TestCase(WorkflowSubStatus.Executing, 24.0, "1", TestName = "A run left mid-step by a crash stops holding its issue")]
    [TestCase(WorkflowSubStatus.Suspended, 48.0, "1", TestName = "A run waiting for two days stops holding its issue")]
    [TestCase(WorkflowSubStatus.Pending, 48.0, "1", TestName = "A run never dispatched stops holding its issue")]
    [TestCase(WorkflowSubStatus.Suspended, 2.0, "0", TestName = "A run waiting for two hours still holds its issue")]
    public async Task A_run_left_running_by_a_crash_does_not_hold_its_issue_for_good(WorkflowSubStatus subStatus, double hoursOld, string expectedStarted)
    {
        var source = new FakeSource(techDebt: new[] { Issue(5, "tech-debt", TriageLabels.Triaging) }, knownIssues: Array.Empty<DebtIssue>());
        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        // A run that crashed mid-step: still Running, not suspended, untouched for a day.
        var store = provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>();
        var properties = new Dictionary<string, object>();
        MarkingRunHold.Remember("tech-debt-item-triage", new Dictionary<string, object>
        {
            ["repository"] = Repo, ["tenantId"] = Tenant, ["debtItemJson"] = TechDebtTriage.ItemJson(Issue(5, "tech-debt")),
        }, properties);
        var old = DateTimeOffset.UtcNow.AddHours(-hoursOld);
        var id = Guid.NewGuid().ToString();
        await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
        {
            Id = id, DefinitionId = TechDebtItemTriageWorkflow.WorkflowDefinitionId, DefinitionVersionId = "v1", Version = 1,
            Status = WorkflowStatus.Running, SubStatus = subStatus,
            Name = MarkingRunHold.RunName(Tenant, Repo, 5),
            CreatedAt = old, UpdatedAt = old,
            WorkflowState = new WorkflowState
            {
                Id = id, DefinitionId = TechDebtItemTriageWorkflow.WorkflowDefinitionId, DefinitionVersionId = "v1",
                Status = WorkflowStatus.Running, SubStatus = subStatus, Properties = properties,
                CreatedAt = old, UpdatedAt = old,
            },
        });

        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "started").Should().Be(expectedStarted);
        EventData(capture, TechDebtTriage.Events.Completed).GetProperty("staleMarks").GetInt32().Should().Be(expectedStarted == "1" ? 1 : 0);
    }

    [TestCase(48.0, "completed", TestName = "A sweep left waiting for two days does not block the next sweep")]
    [TestCase(2.0, "already-running", TestName = "A sweep waiting for two hours still blocks the next sweep")]
    public async Task A_sweep_lost_while_waiting_does_not_block_its_repository_for_good(double hoursOld, string expectedOutcome)
    {
        var source = new FakeSource(techDebt: Array.Empty<DebtIssue>(), knownIssues: Array.Empty<DebtIssue>());
        var capture = new CapturingHandler();
        await using var provider = BuildSweepProvider(capture, source);
        // A sweep whose mark child was lost in a restart: waiting, and never resumed.
        var store = provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>();
        var properties = new Dictionary<string, object>();
        MarkingRunHold.RememberSweep(TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant }, properties);
        var old = DateTimeOffset.UtcNow.AddHours(-hoursOld);
        var id = Guid.NewGuid().ToString();
        await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowInstance
        {
            Id = id, DefinitionId = TechDebtTriageWorkflow.WorkflowDefinitionId, DefinitionVersionId = "v1", Version = 1,
            Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended,
            Name = MarkingRunHold.SweepName(Tenant, Repo),
            CreatedAt = old, UpdatedAt = old,
            WorkflowState = new WorkflowState
            {
                Id = id, DefinitionId = TechDebtTriageWorkflow.WorkflowDefinitionId, DefinitionVersionId = "v1",
                Status = WorkflowStatus.Running, SubStatus = WorkflowSubStatus.Suspended, Properties = properties,
                CreatedAt = old, UpdatedAt = old,
            },
        });

        var state = await ElsaRuntimeHarness.RunUntilDoneAsync(provider, TechDebtTriageWorkflow.WorkflowDefinitionId,
            new Dictionary<string, object> { ["repository"] = Repo, ["tenantId"] = Tenant });

        Output(state, "outcome").Should().Be(expectedOutcome);
    }

    [Test]
    public async Task A_failed_dispatch_reports_its_own_error_even_when_the_cleanup_fails()
    {
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, null, elsa => elsa.AddWorkflow<StubItemTriageWorkflow>());
        var dispatcher = new Moq.Mock<Elsa.Workflows.Runtime.IWorkflowDispatcher>();
        dispatcher.Setup(d => d.DispatchAsync(Moq.It.IsAny<Elsa.Workflows.Runtime.Requests.DispatchWorkflowInstanceRequest>(),
                Moq.It.IsAny<Elsa.Workflows.Runtime.DispatchWorkflowOptions>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromException<Elsa.Workflows.Runtime.Responses.DispatchWorkflowResponse>(new InvalidOperationException("the queue is down")));
        var instances = new Moq.Mock<Elsa.Workflows.Management.IWorkflowInstanceManager>();
        instances.Setup(m => m.DeleteAsync(Moq.It.IsAny<Elsa.Workflows.Management.Filters.WorkflowInstanceFilter>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromException<bool>(new TimeoutException("the store is down too")));
        var logger = new ListLogger();
        var starter = new DispatchDebtItemRunStarter(
            dispatcher.Object,
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(),
            provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>(),
            instances.Object, logger);

        var act = () => starter.StartAsync(Repo, TechDebtTriage.ItemJson(Issue(12, "tech-debt")), Tenant, 12, default);

        (await act.Should().ThrowAsync<InvalidOperationException>()).WithMessage("the queue is down");
        logger.Messages.Should().Contain(m => m.Contains("the queue is down"), "the dispatch error is logged before the cleanup");
        logger.Messages.Should().Contain(m => m.Contains("could not be deleted"));
    }

    private sealed class ListLogger : Microsoft.Extensions.Logging.ILogger
    {
        public List<string> Messages { get; } = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(Microsoft.Extensions.Logging.LogLevel logLevel) => true;
        public void Log<TState>(Microsoft.Extensions.Logging.LogLevel logLevel, Microsoft.Extensions.Logging.EventId eventId, TState state,
            Exception? exception, Func<TState, Exception?, string> formatter)
            => Messages.Add(formatter(state, exception) + (exception is null ? "" : " | " + exception.Message));
    }

    [Test]
    public async Task A_run_that_could_not_be_dispatched_is_removed_and_holds_nothing()
    {
        var capture = new CapturingHandler();
        await using var provider = BuildProvider(capture, null, elsa => elsa.AddWorkflow<StubItemTriageWorkflow>());
        var dispatcher = new Moq.Mock<Elsa.Workflows.Runtime.IWorkflowDispatcher>();
        dispatcher.Setup(d => d.DispatchAsync(Moq.It.IsAny<Elsa.Workflows.Runtime.Requests.DispatchWorkflowInstanceRequest>(),
                Moq.It.IsAny<Elsa.Workflows.Runtime.DispatchWorkflowOptions>(), Moq.It.IsAny<CancellationToken>()))
            .Returns(Task.FromException<Elsa.Workflows.Runtime.Responses.DispatchWorkflowResponse>(new InvalidOperationException("the queue is down")));
        var starter = new DispatchDebtItemRunStarter(
            dispatcher.Object,
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowDefinitionService>(),
            provider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>(),
            provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceManager>());

        var act = () => starter.StartAsync(Repo, TechDebtTriage.ItemJson(Issue(12, "tech-debt")), Tenant, 12, default);

        await act.Should().ThrowAsync<InvalidOperationException>();
        var left = await provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>().FindManyAsync(
            new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter { Name = MarkingRunHold.RunName(Tenant, Repo, 12) });
        left.Should().BeEmpty("a run that was never handed out must not hold its issue");
    }

    private static async Task<Elsa.Workflows.Management.Entities.WorkflowInstance> SuspendedAsync(ServiceProvider provider, string definitionId)
    {
        var store = provider.GetRequiredService<Elsa.Workflows.Management.IWorkflowInstanceStore>();
        for (var i = 0; i < 100; i++)
        {
            var found = (await store.FindManyAsync(new Elsa.Workflows.Management.Filters.WorkflowInstanceFilter
            {
                DefinitionId = definitionId,
                WorkflowStatus = WorkflowStatus.Running,
                WorkflowSubStatus = WorkflowSubStatus.Suspended,
            })).FirstOrDefault();
            if (found is not null) return found;
            await Task.Delay(50);
        }
        throw new TimeoutException($"{definitionId} was never saved as suspended");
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
        /// <summary>When set, a read waits for it (a sweep that is still reading).</summary>
        public Task? Gate { get; set; }
        /// <summary>Accept any repository (a second sweep for another one).</summary>
        public bool AnyRepository { get; init; }
        public string? FailWith { get; init; }
        public bool Truncated { get; init; }
        /// <summary>Throw an error the activity does not expect, so the sweep faults.</summary>
        public bool Crash { get; init; }
        public int Calls;

        public async Task<DebtIssueListing> ListOpenAsync(string repository, string? tenantId, string label, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Gate is { } gate) await gate;
            if (Crash) throw new InvalidOperationException("unexpected");
            if (FailWith is not null) throw new DebtIssueSourceException(FailWith);
            if (!AnyRepository) repository.Should().Be(Repo);
            tenantId.Should().Be(Tenant);
            return new DebtIssueListing(label == TechDebtTriage.TechDebtLabel ? techDebt : knownIssues, Truncated);
        }
    }

    private static class Script
    {
        /// <summary>Issue number → what the stub lifecycle returns; no entry → it returns nothing.</summary>
        public static readonly ConcurrentDictionary<int, (string Status, string? Outcome, string DocumentJson)> Lifecycle = new();
        public static readonly ConcurrentBag<int> LabelWriteFails = new();
        public static readonly List<int> StartedNumbers = new();
        public static readonly List<int> CycleNumbers = new();
        /// <summary>The label writer waits for <see cref="StubUpdateIssueStatusWorkflow.ReleaseEvent"/>.</summary>
        public static volatile bool HoldMarks;
        public static int HeldMarks;
        /// <summary>The stub item run blocks its first step until <see cref="ItemGate"/> is set.</summary>
        public static volatile bool BlockItemStart;
        public static readonly ManualResetEventSlim ItemGate = new(true);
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
            HoldMarks = false;
            HeldMarks = 0;
            BlockItemStart = false;
            ItemGate.Set();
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
                        if (Script.BlockItemStart) Script.ItemGate.Wait(TimeSpan.FromSeconds(30));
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

    /// <summary>Stub <c>tech-debt-item-triage</c>: records the item, waits to be resumed, then faults.</summary>
    public class StubResumeThenFaultItemWorkflow : WorkflowBase
    {
        public const string ResumeEvent = "tech-debt-test-resume";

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
                    new Event(ResumeEvent) { Id = "WaitResume" },
                    new Inline(() => throw new InvalidOperationException("failed after the resume")) { Id = "Crash" },
                },
            };
        }
    }

    /// <summary>Stub <c>tech-debt-item-triage</c>: its labels are confirmed written, then it faults.</summary>
    public class StubLabelsWrittenThenFaultItemWorkflow : WorkflowBase
    {
        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = TechDebtItemTriageWorkflow.WorkflowDefinitionId;
            builder.Root = new Sequence
            {
                Activities =
                {
                    new RememberLabelsWrittenActivity { Id = "LabelsWritten" },
                    new Inline(() => throw new InvalidOperationException("failed after the labels")) { Id = "Crash" },
                },
            };
        }
    }

    /// <summary>A starter whose failure the start activity does not catch, so the sweep faults.</summary>
    private sealed class ThrowingStarter : IDebtItemRunStarter
    {
        public Task<string> StartAsync(string repository, string debtItemJson, string tenantId, int issueNumber, CancellationToken ct)
            => throw new OperationCanceledException("the host is shutting down");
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
        public const string ReleaseEvent = "tech-debt-test-release-mark";

        protected override void Build(IWorkflowBuilder builder)
        {
            builder.DefinitionId = "update-issue-status";
            builder.Root = new Sequence
            {
                Activities =
                {
                    // With HoldMarks the write waits, so the sweep that started it suspends.
                    new If(_ => Script.HoldMarks)
                    {
                        Then = new Sequence
                        {
                            Activities =
                            {
                                new Inline(() => Interlocked.Increment(ref Script.HeldMarks)),
                                new Event(ReleaseEvent) { Id = "WaitRelease" },
                            },
                        },
                    },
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
