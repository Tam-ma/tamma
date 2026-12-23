using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Activities;
using Elsa.Workflows.Management.Activities.SetOutput;
using Elsa.Workflows.Models;
using Elsa.Workflows.Runtime;
using Elsa.Workflows.Runtime.Filters;
using Elsa.Workflows.Runtime.Messages;
using Elsa.Workflows.State;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Activities.ADL;
using Tamma.Activities.AgentDispatch;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;
using Tamma.Api.Dtos.Engine;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.AgentDispatch;
using Tamma.Core.AgentDispatch.Resume;
using Tamma.Core.CodeReview;
using Tamma.Data;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;
using Tamma.ElsaServer.Endpoints;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.Workflows;

/// <summary>
/// Story 40-7 — the coding cycle's crash re-entry, end to end. The REAL
/// <see cref="SingleIssueCycleWorkflow"/> runs on Elsa's runtime with stub sub-workflows for the
/// non-coding stages, the REAL <see cref="WaitForAgentRunActivity"/> suspending on its durable
/// bookmark, completions delivered through the REAL <see cref="AgentRunResumeEndpoint"/>, and the
/// REAL <see cref="TaskLoopReEntryService"/> reading the AGENT_RUN.* rows the run actually wrote
/// (engine events → the API's engine-events handler → an in-memory event store).
///
/// <para><b>What is shared across a "crash"</b> — exactly what survives one in production: the
/// event store, the accepted task-breakdown plan, and the branch (a set of files the fake
/// collector "pushes" when a task's run is collected). The Elsa host itself is disposed and a
/// fresh one built; the new cycle never sees the old instance.</para>
///
/// <para><b>Not covered here</b> (and where it is): cross-pod resume of a still-suspended instance
/// needs a shared Elsa store, which this in-process harness does not have — 40-3's
/// <c>AgentRunResumeEndpointTests</c> and <c>AgentRunResumerTests</c> cover that path. The real
/// GitHub runner contract is 40-1's <c>RunnerContractTests</c>.</para>
///
/// <para>Runs in the normal CI gate (not <c>[Explicit]</c>), in-process, in its own CI slice
/// (<c>cycle-reentry</c>, category <c>CycleReEntry</c>): each test drives the whole cycle (8–50 s),
/// about 6 minutes together, which pushed the <c>other</c> slice past its 12-minute guard.</para>
/// </summary>
[TestFixture]
[NonParallelizable]
[Category("CycleReEntry")]
public class SingleIssueCycleCrashReEntryTests
{
    private static readonly Guid Tenant = Guid.Parse("40704070-4070-4070-4070-407040704070");
    private const string Repo = "acme/widgets";
    private const string Branch = "tamma/issue-42";
    private const int Issue = 42;

    /// <summary>The accepted task-breakdown plan (what task-creation stored on the first run).</summary>
    private static readonly (string Id, string File)[] StoredTasks = { ("T1", "src/a.cs"), ("T2", "src/b.cs"), ("T3", "src/c.cs") };

    private World _world = null!;

    [SetUp]
    public void SetUp()
    {
        _world = new World();
        Stubs.Reset();
    }

    // ── AC1 + AC3 + AC4 (+ AC9's precondition): crash after two tasks ─────

    [Test]
    public async Task Crash_after_two_tasks_restarts_at_task_two_and_runs_only_task_two()
    {
        // Host A: run the cycle, land tasks 0 and 1 through the durable wait, crash on task 2.
        await using (var a = await HostAsync("github_actions"))
        {
            await StartCycleAsync(a);
            await DeliverAsync(a, taskIndex: 0);
            await DeliverAsync(a, taskIndex: 1);
            await WaitUntilAsync(() => _world.Dispatched.Contains(TaskSessionId.For(Issue, 2)), "task 2 dispatched on host A");
        } // ← the crash: host A and its instance are gone; task 2's run never reports back.

        _world.Dispatched.Should().Equal(Sessions(0, 1, 2));
        _world.Dispatched.Clear();

        // Host B: a FRESH cycle for the same issue. Task creation now returns a reordered list;
        // the loop must run the STORED list its indices refer to (40-4 AC9).
        Stubs.TasksJson = TasksJson(Enumerable.Reverse(StoredTasks).ToArray());
        await using var b = await HostAsync("github_actions");
        await StartCycleAsync(b);
        await DeliverAsync(b, taskIndex: 2);
        await DeliverReviewAsync(b);
        await WaitUntilAsync(() => Stubs.Invoked.Contains("merge-approval"), "the cycle got past the task loop");

        _world.Dispatched.Should().Equal(new[] { TaskSessionId.For(Issue, 2) },
            "tasks 0 and 1 landed (run recorded + files on the branch); only task 2 is re-run");

        var reentered = _world.Events(AgentRunWaitEventTypes.TaskReentered).Should().ContainSingle().Subject;
        Data(reentered).GetProperty("resumeIndex").GetInt32().Should().Be(2);
        Data(reentered).GetProperty("landedIndices").EnumerateArray().Select(x => x.GetInt32()).Should().Equal(0, 1);
        Data(reentered).GetProperty("taskId").GetString().Should().Be("T3", "index 2 of the STORED list, not the regenerated one");

        // AC4: exactly one successful run per task across the crash.
        _world.Events(AgentRunWaitEventTypes.Received)
            .Where(e => Data(e).GetProperty("success").GetBoolean())
            .Where(e => Data(e).TryGetProperty("taskIndex", out var ti) && ti.ValueKind == JsonValueKind.Number) // task runs, not the PR review
            .Select(e => Data(e).GetProperty("taskIndex").GetInt32())
            .Should().BeEquivalentTo(new[] { 0, 1, 2 }, o => o.WithStrictOrdering());
    }

    // ── AC6: git and the events disagree → loud failure, nothing re-run ──

    [Test]
    public async Task Events_say_landed_but_the_branch_lost_the_files_fails_the_cycle_loud()
    {
        await using (var a = await HostAsync("github_actions"))
        {
            await StartCycleAsync(a);
            await DeliverAsync(a, taskIndex: 0);
            await WaitUntilAsync(() => Dispatched(TaskSessionId.For(Issue, 1)), "task 1 dispatched");
        }
        _world.BranchFiles.Clear(); // e.g. the branch was force-pushed: task 0's work is gone
        _world.Dispatched.Clear();

        await using var b = await HostAsync("github_actions");
        await StartCycleAsync(b);
        await WaitUntilAsync(() => _world.Events("CYCLE.STEP_FAILED").Any(), "the cycle failed");

        var failed = _world.Events("CYCLE.STEP_FAILED").Should().ContainSingle().Subject;
        failed.GetRawText().Should().Contain("task-reentry").And.Contain("not on the branch");
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the failed cycle ended");
        _world.CycleResults.Should().Equal(new[] { "error" }, "a failed step reports an error to the engine");
        _world.Dispatched.Should().BeEmpty("nothing is skipped or re-run on a guess");
        _world.Events(AgentRunWaitEventTypes.TaskReentered).Should().BeEmpty();
    }

    // ── AC5: no completion ever arrives → durable deadline → escalate ───

    [Test]
    public async Task A_run_that_never_reports_times_out_and_the_cycle_escalates()
    {
        await using var a = await HostAsync("github_actions");
        var instanceId = await StartCycleAsync(a);
        await WaitUntilAsync(() => Dispatched(TaskSessionId.For(Issue, 0)), "task 0 dispatched");

        // The wait arms two durable timers: the 30 s reconcile read and the deadline. The deadline
        // is the one that resumes latest.
        var store = a.GetRequiredService<IBookmarkStore>();
        List<Elsa.Workflows.Runtime.Entities.StoredBookmark> timers = new();
        await WaitUntilAsync(() =>
        {
            timers = store.FindManyAsync(new BookmarkFilter { WorkflowInstanceId = instanceId }, CancellationToken.None)
                .GetAwaiter().GetResult().Where(b => ResumeAt(b) is not null).ToList();
            return timers.Count >= 2;
        }, "the wait's two durable timers");
        var deadline = timers.OrderByDescending(b => ResumeAt(b)).First();
        ResumeAt(deadline).Should().BeAfter(DateTimeOffset.UtcNow.AddMinutes(30), "the deadline is the agent budget plus a margin");
        await ElsaRuntimeHarness.ResumeBookmarkAsync(a, instanceId, deadline.Id);

        await WaitUntilAsync(() => _world.Events("CYCLE.STEP_FAILED").Any(), "the cycle escalated");
        _world.Events(AgentRunWaitEventTypes.TimedOut).Should().ContainSingle();
        _world.Events("CYCLE.STEP_FAILED").Single().GetRawText().Should().Contain("timed out");
        Stubs.Invoked.Should().NotContain("merge-approval", "a timed-out task never advances the cycle");
    }

    // ── AC7: the same crash, restarted on the supported executor ───────

    [Test]
    public async Task Rolling_restart_skips_the_landed_tasks_too()
    {
        await using (var a = await HostAsync("github_actions"))
        {
            await StartCycleAsync(a);
            await DeliverAsync(a, taskIndex: 0);
            await WaitUntilAsync(() => Dispatched(TaskSessionId.For(Issue, 1)), "task 1 dispatched");
        }

        await using var b = await HostAsync("github_actions");
        await StartCycleAsync(b);
        await WaitUntilAsync(() => Dispatched(TaskSessionId.For(Issue, 1)), "task 1 dispatched after restart");
        await DeliverAsync(b, taskIndex: 1);
        await WaitUntilAsync(() => Dispatched(TaskSessionId.For(Issue, 2)), "task 2 dispatched after restart");
        await DeliverAsync(b, taskIndex: 2);
        await DeliverReviewAsync(b);
        await WaitUntilAsync(() => Stubs.Invoked.Contains("merge-approval"), "the cycle got past the task loop");

        _world.LocalRuns.TakeLast(2).Should().Equal(new[] { TaskSessionId.For(Issue, 1), TaskSessionId.For(Issue, 2) },
            "the restarted runner resumes at the first unlanded task");
        Data(_world.Events(AgentRunWaitEventTypes.TaskReentered).Single()).GetProperty("resumeIndex").GetInt32().Should().Be(1);
    }

    // ── Attempt scope (2026-11-07 audit): a finished attempt is never inherited ──

    [Test]
    public async Task After_a_loud_reentry_failure_the_next_attempt_starts_clean()
    {
        await using (var a = await HostAsync("github_actions"))
        {
            await StartCycleAsync(a);
            await DeliverAsync(a, taskIndex: 0);
            await WaitUntilAsync(() => Dispatched(TaskSessionId.For(Issue, 1)), "task 1 dispatched");
        }
        _world.BranchFiles.Clear();

        await using (var b = await HostAsync("github_actions"))
        {
            await StartCycleAsync(b);
            await WaitUntilAsync(() => _world.Events("CYCLE.STEP_FAILED").Any(), "attempt B failed loud");
        }
        _world.Events("CYCLE.STEP_FAILED").Should().ContainSingle();
        _world.Dispatched.Clear();

        // Attempt C, same issue, same (fresh) branch: it must not re-read attempt A's records.
        await using var c = await HostAsync("github_actions");
        await StartCycleAsync(c);
        await WaitUntilAsync(() => _world.Dispatched.Contains(TaskSessionId.For(Issue, 0)), "attempt C dispatched task 0");

        _world.Events("CYCLE.STEP_FAILED").Should().ContainSingle("attempt C did not fail on attempt A's records");
        _world.Events(AgentRunWaitEventTypes.TaskReentered).Should().BeEmpty();
    }

    [Test]
    public async Task A_finished_attempts_landed_tasks_are_not_skipped_by_a_new_attempt()
    {
        // Attempt A lands every task and finishes at the merge gate's reject terminal — a path that
        // wrote no COMPLETED / STEP_FAILED row before CYCLE.ENDED existed. Its files stay on the branch.
        await using (var a = await HostAsync("github_actions"))
        {
            await StartCycleAsync(a);
            for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(a, taskIndex: i);
            await DeliverReviewAsync(a);
            await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "attempt A ended at the reject terminal");
        }
        _world.Events("CYCLE.STEP_FAILED").Should().BeEmpty();
        _world.Events(CycleEvents.Completed).Should().BeEmpty();
        _world.BranchFiles.Should().BeEquivalentTo(StoredTasks.Select(t => t.File));
        _world.Dispatched.Clear();

        // Attempt B, same issue and branch: it starts over rather than skipping A's tasks.
        await using var b = await HostAsync("github_actions");
        await StartCycleAsync(b);
        await WaitUntilAsync(() => _world.Dispatched.Count > 0, "attempt B dispatched a task");

        _world.Dispatched.First().Should().Be(TaskSessionId.For(Issue, 0), "a new attempt starts at task 0");
        _world.Events(AgentRunWaitEventTypes.TaskReentered).Should().BeEmpty();
    }

    // ── The PR review gates the merge on its verdict ─────────────────────

    [Test]
    public async Task ReviewAndAcceptanceUseTwoSharedReworkRoundsBeforeHandingOver()
    {
        _world.ReviewVerdicts.Enqueue("approve");
        _world.ReviewVerdicts.Enqueue("request_changes");
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host, round: 0);
        await DeliverSessionAsync(host, $"adl-{Issue}-acceptance-fix-1", 3001, hasRunKey: true);
        await DeliverReviewAsync(host, round: 1);
        await DeliverSessionAsync(host, $"adl-{Issue}-acceptance-fix-2", 3002, hasRunKey: true);
        await DeliverReviewAsync(host, round: 2);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        _world.CycleResults.Should().Equal("needsHuman");
        _world.ReworkPlans.Should().HaveCount(2);
        _world.ReworkPlans.First().Should().Contain("null check missing");
        _world.ReworkPlans.Last().Should().Contain("AC-1");
        Stubs.Calls.Where(c => c.Id == "final-acceptance")
            .Select(c => Convert.ToBoolean(c.Input["canRevise"])).Should().Equal(true, false);
        Stubs.Invoked.Should().NotContain("merge-approval");
        _world.Events("CYCLE.STEP_FAILED").Should().BeEmpty();
        _world.ReviewSessions.Should().HaveCount(12).And.OnlyHaveUniqueItems();
        _world.ScansDispatched.Should().Be(3);
    }

    [Test]
    public async Task The_panel_runs_one_read_only_review_per_role_and_only_all_approve_reaches_the_merge_gate()
    {
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
        await WaitUntilAsync(() => Stubs.Invoked.Contains("merge-approval"), "the merge gate opened");

        _world.RenderedPrompts.Should().Equal(
            "senior_developer/code-review", "security/code-review-security",
            "tester/code-review-coverage", "architect/code-review-architecture");
        _world.ReviewSessions.Select(s => s[..s.LastIndexOf('-')]).Should()
            .Equal(PanelRoles.Select(r => Tamma.Core.CodeReview.CodeReviewPanel.SessionId(Issue, r)));
        _world.Events(ReviewGateEvents.MemberReviewed).Should().HaveCount(4);
        _world.ReadOnlyRunRefs.Should().HaveCount(5, "one scan and four reviews")
            .And.OnlyContain(r => r.RunRef == BaseBranch && r.Branch == Branch,
                "each runs the base branch's runner and gets the PR branch only as data");
        Data(_world.Events(ReviewGateEvents.PanelCompleted).Single()).GetProperty("outcome").GetString().Should().Be("approve");
        _world.PrComments.Should().Contain(c => c.Contains("code review panel: approved"));
        _world.PrComments.Should().Contain(c => c.Contains("security scan: passed"));
        _world.Events(ReviewGateEvents.ScanPassed).Should().ContainSingle();
    }

    [Test]
    public async Task A_panel_result_that_cannot_be_posted_fails_the_cycle_and_never_reaches_the_merge_gate()
    {
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverScanAsync(host);
        await WaitUntilAsync(() => !_world.ReviewSessions.IsEmpty, "the panel started after the scan was posted");
        _world.PrCommentsAccepted = false; // the scan result landed; the panel's will not
        foreach (var role in PanelRoles) await DeliverMemberAsync(host, role);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        _world.CycleResults.Should().Equal(new[] { "error" });
        string.Join(",", _world.Events("CYCLE.STEP_FAILED").Select(e => e.GetRawText())).Should().Contain("could not be posted");
        Stubs.Invoked.Should().NotContain("merge-approval");
    }

    // ── The security scan can block the merge ─────────────────────────────

    [Test]
    public async Task A_high_or_critical_scan_finding_blocks_goes_to_a_human_and_posts_the_findings()
    {
        _world.ScanReportJson = BlockingScanJson;
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverScanAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");
        // The hand-over label can land just after the end event is recorded: wait for it too.
        await WaitUntilAsync(() => Stubs.Calls.Any(c => c.Id == "update-issue-status" && c.Input.TryGetValue("addLabels", out var l)
                                                        && l is string[] labels && labels.Contains("needs-human")), "the issue was handed to a person");

        _world.CycleResults.Should().Equal(new[] { "needsHuman" });
        Stubs.Invoked.Should().NotContain("merge-approval", "a blocked scan never reaches the merge gate");
        _world.ReviewSessions.Should().BeEmpty("the panel does not run on a blocked pull request");
        _world.PrComments.Should().ContainSingle().Which.Should().Contain("security scan: blocked")
            .And.Contain("src/a.cs:12").And.Contain("AWS access token");
        var blocked = _world.Events(ReviewGateEvents.ScanBlocked).Should().ContainSingle().Subject;
        Data(blocked).GetProperty("outcome").GetString().Should().Be("blocked");
        _world.Events("CYCLE.STEP_FAILED").Should().BeEmpty("a block is a hand-over, not an error");
        Stubs.Calls.Any(c => c.Id == "update-issue-status" && c.Input.TryGetValue("addLabels", out var l)
                             && l is string[] labels && labels.Contains("needs-human")).Should().BeTrue("the issue is handed to a person");
    }

    [Test]
    public async Task A_scan_that_could_not_run_is_recorded_as_not_passed_and_the_human_gate_decides()
    {
        _world.ScanReportJson = null; // the run came back without a report
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
        await WaitUntilAsync(() => Stubs.Invoked.Contains("merge-approval"), "the human merge gate opened");

        var unavailable = _world.Events(ReviewGateEvents.ScanUnavailable).Should().ContainSingle().Subject;
        Data(unavailable).GetProperty("detail").GetString().Should().Contain("The agent run failed. (agent_failed)")
            .And.NotContain("older than 1.2.0", "an event has a code and fixed words, not what the run wrote");
        _world.Events(ReviewGateEvents.ScanPassed).Should().BeEmpty("unavailable is never recorded as passed");
        _world.PrComments.Should().Contain(c => c.Contains("security scan: could not run") && c.Contains("not passed"));
        Stubs.Calls.Any(c => c.Id == "update-issue-status" && c.Input.TryGetValue("message", out var m)
                             && (m as string ?? "").Contains("did not pass")).Should().BeTrue("the issue says the scan did not pass");
    }

    [Test]
    public async Task A_scan_result_that_cannot_be_posted_fails_the_cycle()
    {
        _world.ScanReportJson = BlockingScanJson;
        _world.PrCommentsAccepted = false;
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverScanAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        _world.CycleResults.Should().Equal(new[] { "error" }, "findings nobody can read are a failure, not a hand-over");
        string.Join(",", _world.Events("CYCLE.STEP_FAILED").Select(e => e.GetRawText()))
            .Should().Contain("security scan result (blocked) could not be posted");
        Stubs.Invoked.Should().NotContain("merge-approval");
    }

    // ── Never merge a head nobody scanned ────────────────────────────────

    private async Task RunToTheGatesAsync(IServiceProvider host)
    {
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
    }

    [Test]
    public async Task The_merge_gate_gets_the_judged_commit_so_the_merge_is_conditional_on_it()
    {
        await using var host = await HostAsync("github_actions");
        await RunToTheGatesAsync(host);
        await WaitUntilAsync(() => Stubs.Invoked.Contains("merge-approval"), "the merge gate opened");

        Stubs.Calls.Single(c => c.Id == "merge-approval").Input["expectedHeadSha"].Should().Be(JudgedCommit,
            "the merge is asked to happen only for the commit that was scanned and reviewed");
        _world.Events(ReviewGateEvents.HeadMoved).Should().BeEmpty();
    }

    [Test]
    public async Task A_branch_that_moved_after_the_scan_and_review_never_opens_the_merge_gate()
    {
        _world.BranchHead = "1111111111111111111111111111111111111111"; // someone pushed after the review
        await using var host = await HostAsync("github_actions");
        await RunToTheGatesAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        Stubs.Invoked.Should().NotContain("merge-approval", "nobody is asked to approve merging a head nobody scanned");
        _world.CycleResults.Should().Equal(new[] { "needsHuman" });
        _world.Events("CYCLE.STEP_FAILED").Should().BeEmpty("stale results are a hand-over, not an error");
        var moved = _world.Events(ReviewGateEvents.HeadMoved).Should().ContainSingle().Subject;
        Data(moved).GetProperty("detail").GetString().Should().Contain("merge gate was about to open")
            .And.Contain(JudgedCommit[..12]).And.Contain("111111111111");
        await WaitUntilAsync(() => Stubs.Calls.Any(c => c.Id == "update-issue-status"
                && c.Input.TryGetValue("message", out var message) && message is string text
                && text.Contains("changed after the security scan and code review ran")
                && text.Contains("did not merge")),
            "the issue says why nothing was merged");
    }

    [Test]
    public async Task A_branch_head_that_cannot_be_read_is_not_treated_as_current()
    {
        _world.BranchHead = null;
        await using var host = await HostAsync("github_actions");
        await RunToTheGatesAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        Stubs.Invoked.Should().NotContain("merge-approval");
        _world.CycleResults.Should().Equal(new[] { "needsHuman" });
        Data(_world.Events(ReviewGateEvents.HeadMoved).Single()).GetProperty("detail").GetString().Should().Contain("could not be read");
    }

    [Test]
    public async Task A_scan_and_a_review_of_different_commits_are_stale_even_if_one_matches_the_head()
    {
        _world.ReviewedCommit = "2222222222222222222222222222222222222222"; // the branch moved between the scan and the review
        _world.BranchHead = _world.ReviewedCommit;
        await using var host = await HostAsync("github_actions");
        await RunToTheGatesAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        Stubs.Invoked.Should().NotContain("merge-approval", "the scan never saw the commit the branch is at");
        _world.CycleResults.Should().Equal(new[] { "needsHuman" });
        Data(_world.Events(ReviewGateEvents.HeadMoved).Single()).GetProperty("detail").GetString().Should().Contain("different commits");
    }

    [Test]
    public async Task A_merge_refused_because_the_branch_moved_goes_to_a_person_not_to_an_error()
    {
        Stubs.GateOutcome = MergeApprovalWorkflow.StaleOutcome; // the API refused the merge: HEAD_MOVED
        await using var host = await HostAsync("github_actions");
        await RunToTheGatesAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        _world.CycleResults.Should().Equal(new[] { "needsHuman" });
        _world.Events("CYCLE.STEP_FAILED").Should().BeEmpty();
        Data(_world.Events(ReviewGateEvents.HeadMoved).Single()).GetProperty("detail").GetString().Should().Contain("right before the merge");
        _world.Events(CycleEvents.DeliveryAcknowledged).Should().BeEmpty("nothing was merged");
    }

    [Test]
    public async Task A_merge_time_sync_rechecks_the_new_head_once_and_then_hands_off()
    {
        _world.SupportsCi = true;
        Stubs.GateOutcome = MergeApprovalWorkflow.SyncedOutcome;
        await using var host = await HostAsync("github_actions");
        await RunToTheGatesAsync(host);
        await WaitUntilAsync(() => Stubs.Invoked.Contains("merge-approval"), "first merge gate opened");

        const string newHead = "1111111111111111111111111111111111111111";
        _world.BranchHead = newHead;
        _world.ReviewedCommit = newHead;
        _world.ScanReportJson = CleanScanJson.Replace(JudgedCommit, newHead);

        await DeliverReviewAsync(host, round: 1);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "cycle handed off after a second sync");

        Stubs.Calls.Where(c => c.Id == "merge-approval").Select(c => c.Input["expectedHeadSha"])
            .Should().Equal(JudgedCommit, newHead);
        Stubs.Invoked.Count(id => id == "ci-with-debug-retry").Should().Be(2);
        _world.CycleResults.Should().Equal(new[] { "needsHuman" });
        _world.Events(CycleEvents.DeliveryAcknowledged).Should().BeEmpty();
    }

    // ── A base branch whose runner is too old ─────────────────────────────

    [Test]
    public async Task A_runner_too_old_to_scan_hands_the_issue_to_a_person_with_the_upgrade_note()
    {
        _world.RunnerOutdatedFor = "security-scan";
        await using var host = await HostAsync("github_actions");
        var instanceId = await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        var state = await WaitForFinishedAsync(host, instanceId);
        state.SubStatus.Should().Be(WorkflowSubStatus.Finished);

        _world.CycleResults.Should().Equal(new[] { "needsHuman" }, "an old runner is something a person fixes, not a cycle error");
        _world.Events("CYCLE.STEP_FAILED").Should().BeEmpty();
        _world.ReviewSessions.Should().BeEmpty("the same runner cannot review either");
        Stubs.Invoked.Should().NotContain("merge-approval");

        var note = Stubs.Calls.Single(c => c.Id == "update-issue-status" && c.Input.TryGetValue("message", out var m)
                                           && (m as string ?? "").Contains("Upgrade the Tamma runner"));
        note.Input["message"].Should().BeOfType<string>().Which.Should().Contain(CodeReviewPanel.RunnerUpgradeNote);
        note.Input["tenantId"].Should().Be(Tenant.ToString());
        ((string[])note.Input["addLabels"]).Should().Contain("needs-human");
        _world.PrComments.Should().ContainSingle().Which.Should().Contain("security scan: could not run")
            .And.Contain(CodeReviewPanel.RunnerUpgradeNote);
        var recorded = _world.Events(ReviewGateEvents.RunnerOutdated).Should().ContainSingle().Subject;
        Data(recorded).GetProperty("outcome").GetString().Should().Be("runner_outdated");
        await WaitUntilAsync(() => _world.Events(CycleEvents.OutcomeRecorded).Any(), "the attempt's outcome row");
        Data(_world.Events(CycleEvents.OutcomeRecorded).Single()).GetProperty("outcome").GetString().Should().Be("needsHuman");
    }

    [Test]
    public async Task A_runner_too_old_to_review_hands_the_issue_to_a_person_with_the_upgrade_note()
    {
        _world.RunnerOutdatedFor = "review";
        await using var host = await HostAsync("github_actions");
        var instanceId = await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverScanAsync(host);
        var state = await WaitForFinishedAsync(host, instanceId);
        state.SubStatus.Should().Be(WorkflowSubStatus.Finished);

        _world.CycleResults.Should().Equal(new[] { "needsHuman" });
        _world.Events("CYCLE.STEP_FAILED").Should().BeEmpty();
        Stubs.Invoked.Should().NotContain("merge-approval");
        var note = Stubs.Calls.Single(c => c.Id == "update-issue-status"
            && c.Input.TryGetValue("message", out var message)
            && message is string text && text.Contains(CodeReviewPanel.RunnerUpgradeNote));
        note.Input["tenantId"].Should().Be(Tenant.ToString());
        ((string[])note.Input["addLabels"]).Should().Contain("needs-human");
        _world.PrComments.Should().Contain(c => c.Contains("code review panel: did not run")
                                                && c.Contains(CodeReviewPanel.RunnerUpgradeNote) && c.Contains("not an approval"));
        _world.Events(ReviewGateEvents.RunnerOutdated).Should().ContainSingle();
    }

    // ── A platform with no read-only review mode (GitLab) ─────────────────

    [Test]
    public async Task On_a_platform_without_a_review_mode_the_panel_is_skipped_with_an_audit_event_and_the_human_gate_opens()
    {
        _world.PlatformKind = "gitlab";
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await WaitUntilAsync(() => Stubs.Invoked.Contains("merge-approval"), "the human merge gate opened");
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended at the gate's decision");

        _world.ReviewSessions.Should().BeEmpty("no review run is dispatched to a runner that cannot review");
        var skipped = _world.Events(ReviewGateEvents.PanelSkipped).Should().ContainSingle().Subject;
        Data(skipped).GetProperty("detail").GetString().Should().Contain("no read-only review mode");
        _world.Events(ReviewGateEvents.PanelCompleted).Should().BeEmpty();
        _world.PrComments.Should().Contain(c => c.Contains("code review panel: did not run") && c.Contains("not an approval"));
        // The scan has no mode there either: recorded as unavailable, never as passed.
        _world.Events(ReviewGateEvents.ScanUnavailable).Should().ContainSingle();
        // Nothing judged a commit, so the record says the merge is not pinned to one.
        var unpinned = _world.Events(ReviewGateEvents.HeadUnpinned).Should().ContainSingle().Subject;
        Data(unpinned).GetProperty("detail").GetString().Should().Contain("not pinned to a judged commit");
        _world.Events("CYCLE.STEP_FAILED").Should().BeEmpty("a platform without the mode must not end the cycle in error");
        _world.CycleResults.Should().Equal(new[] { "needsHuman" }, "the stub gate rejects; the point is that the gate was reached");
    }

    [Test]
    public async Task Review_run_without_a_verdict_fails_the_cycle_and_never_reaches_the_merge_gate()
    {
        _world.ReviewVerdicts.Enqueue(""); // senior_developer's run exited cleanly but gave no verdict
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        string.Join(",", _world.Events("CYCLE.STEP_FAILED").Select(e => e.GetRawText())).Should().Contain("no verdict");
        _world.CycleResults.Should().Equal(new[] { "error" }, "a clean exit is not an approval, even when the other three approve");
        Stubs.Invoked.Should().NotContain("merge-approval");
        _world.PrComments.Should().Contain(c => c.Contains("no usable result") && c.Contains("not an approval"));
    }

    // ── After the merge: deploy, then close (the merge never closes) ──────

    private void MergeApproved()
    {
        Stubs.GateOutcome = "merge";
        _world.MergeBuffer.Record(WaitForPRMergedActivity.BookmarkName(Tenant.ToString(), Repo, 7), "merge-sha");
    }

    private static bool IsClose((string Id, IDictionary<string, object> Input) c)
        => c.Id == "update-issue-status" && c.Input.TryGetValue("closeIssue", out var v) && v is true;

    [Test]
    public async Task A_merged_and_deployed_cycle_closes_the_issue_only_after_deploying_and_acknowledges_delivery()
    {
        MergeApproved();
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
        await WaitUntilAsync(() => _world.CycleResults.Contains("success"), "the cycle reported success");

        var calls = Stubs.Calls.ToList();
        calls.Single(c => c.Id == "merge-approval").Input["closeAssociatedIssue"].Should().Be(false,
            "the merge must not close the issue");
        var deployAt = calls.FindIndex(c => c.Id == "deployment-pipeline");
        var closeAt = calls.FindIndex(IsClose);
        deployAt.Should().BeGreaterThanOrEqualTo(0);
        closeAt.Should().BeGreaterThan(deployAt, "the issue is closed only after the deployment succeeded");
        calls.FindIndex(c => c.Id == "update-issue-status" && c.Input.TryGetValue("addLabels", out var l)
                                 && l is string[] labels && labels.Contains("tamma-completed"))
            .Should().BeGreaterThan(closeAt, "\"resolved\" is posted only once the close is confirmed");

        await WaitUntilAsync(() => _world.Events(CycleEvents.DeliveryAcknowledged).Any(), "the delivery acknowledgement");
        _world.Events(CycleEvents.Completed).Should().ContainSingle();
    }

    [Test]
    public async Task A_failed_deployment_never_closes_the_issue()
    {
        MergeApproved();
        Stubs.DeploymentStatus = "failed:dev";
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
        await WaitUntilAsync(() => _world.CycleResults.Contains("error"), "the cycle reported the failed deploy");

        Stubs.Calls.Should().NotContain(c => IsClose(c), "an undeployed change must leave the issue open");
        _world.Events(CycleEvents.DeliveryAcknowledged).Should().BeEmpty();
    }

    [Test]
    public async Task A_docs_task_that_leaves_docs_undone_still_closes_the_issue_after_deploy()
    {
        // Docs never block: the docs-task files its own issue; the cycle delivers.
        MergeApproved();
        Stubs.DocsStatus = "needs-human";
        Stubs.TasksJson = JsonSerializer.Serialize(StoredTasks.Select(t => (object)new
        {
            id = t.Id, kind = "code", description = $"implement {t.Id}", files = new[] { t.File }, dependsOn = Array.Empty<string>(), testing = "unit",
        }).Append(new
        {
            id = "T4", kind = "docs", description = "update the README", files = new[] { "README.md" }, dependsOn = Array.Empty<string>(), testing = "review",
        }));
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended");

        Stubs.Calls.Count(c => c.Id == "docs-task").Should().Be(2, "the docs task and the impact check");
        Stubs.Calls.Should().Contain(c => IsClose(c));
        _world.CycleResults.Should().Equal(new[] { "success" });
    }

    [Test]
    public async Task A_rejected_merge_reports_needs_human_before_the_cycle_ends()
    {
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended at the reject terminal");

        _world.CycleResults.Should().Equal(new[] { "needsHuman" }, "a rejected merge hands the issue to a human");

        // Finished, not delivered: one outcome row for the attempt, no delivery acknowledgement.
        await WaitUntilAsync(() => _world.Events(CycleEvents.OutcomeRecorded).Any(), "the attempt's outcome row");
        Data(_world.Events(CycleEvents.OutcomeRecorded).Single()).GetProperty("outcome").GetString().Should().Be("needsHuman");
        _world.Events(CycleEvents.DeliveryAcknowledged).Should().BeEmpty("a rejected merge delivered nothing");
    }

    [Test]
    public async Task An_escalated_merge_gate_reports_an_error_before_the_cycle_ends()
    {
        Stubs.GateOutcome = "escalated";
        await using var host = await HostAsync("github_actions");
        await StartCycleAsync(host);
        for (var i = 0; i < StoredTasks.Length; i++) await DeliverAsync(host, taskIndex: i);
        await DeliverReviewAsync(host);
        await WaitUntilAsync(() => _world.Events(CycleEvents.Ended).Any(), "the cycle ended at the escalated terminal");

        _world.CycleResults.Should().Equal(new[] { "error" }, "an escalated merge gate is a cycle error");
    }

    [Test]
    public async Task A_completion_delivered_the_instant_the_wait_appears_is_never_lost()
    {
        // Elsa stores the bookmark row a moment before the instance state. Deliver with no
        // delay, repeatedly: every completion must still move the cycle on to task 1.
        for (var round = 0; round < 8; round++)
        {
            _world = new World();
            Stubs.Reset();
            await using var host = await HostAsync("github_actions");
            await StartCycleAsync(host);
            var session = TaskSessionId.For(Issue, 0);
            var name = LifecycleBookmarks.ForAgentRun(Tenant.ToString(), Repo, Branch, session);
            var store = host.GetRequiredService<IBookmarkStore>();
            var watch = new ProgressWatch(this, $"round {round}: the wait for task 0");
            while (!(await store.FindManyAsync(new BookmarkFilter { Name = name }, CancellationToken.None)).Any())
                watch.FailIfStalled();

            var result = await AgentRunResumeEndpoint.Resume(
                new AgentRunResumeEndpoint.ResumeRequest(Tenant.ToString(), Repo, Branch, session, name, null,
                    WorkflowRunId: 1000, Status: "completed", Conclusion: "success",
                    WorkflowRunUrl: "u", ArtifactsUrl: "a", DurationSeconds: 60),
                store, host.GetRequiredService<IWorkflowRuntime>(),
                host.GetRequiredService<PendingAgentRunCompletionBuffer>(),
                host.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(), CancellationToken.None);

            result.GetType().Name.Should().StartWith("Ok", $"round {round}: the resume waits for the stored state, then resumes");
            await WaitUntilAsync(() => Dispatched(TaskSessionId.For(Issue, 1)), $"round {round}: task 1 dispatched after the resume");
        }
    }

    private bool Dispatched(string session)
    {
        lock (_world.Dispatched) return _world.Dispatched.Contains(session);
    }

    // ── AC9: the switch (default ON again: reads are scoped to the crashed attempt) ───

    [Test]
    public void Reentry_is_on_by_default_and_the_switch_turns_it_off()
    {
        TaskReEntryRegistration.DisabledByDefault.Should().BeFalse("reads are scoped to the crashed attempt (attempt-scope tests above)");
        TaskReEntryRegistration.IsDisabled(new ConfigurationBuilder().Build()).Should().BeFalse();
        TaskReEntryRegistration.IsDisabled(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [TaskReEntryRegistration.ConfigKey] = "false" })
            .Build()).Should().BeFalse();
        TaskReEntryRegistration.IsDisabled(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [TaskReEntryRegistration.ConfigKey] = "true" })
            .Build()).Should().BeTrue("the key stays as the operator kill-switch");
    }

    // ══ Harness ═══════════════════════════════════════════════════════════

    private static string[] Sessions(params int[] indices) => indices.Select(i => TaskSessionId.For(Issue, i)).ToArray();

    private static JsonElement Data(JsonElement e) => e.GetProperty("data");

    private static string TasksJson((string Id, string File)[] tasks) => JsonSerializer.Serialize(tasks.Select(t => new
    {
        id = t.Id, description = $"implement {t.Id}", files = new[] { t.File }, dependsOn = Array.Empty<string>(), testing = "unit",
    }));

    /// <summary>The commit the scan and the reviews judge, and (by default) the branch is at.</summary>
    private const string JudgedCommit = "9f2c1a7d4b6e8c05f31a2b4d6e8f0a1c3d5e7f90";

    private const string CleanScanJson =
        "{\"status\":\"passed\",\"head_sha\":\"" + JudgedCommit + "\",\"scanners\":[{\"name\":\"gitleaks\",\"kind\":\"secrets\",\"status\":\"ran\"}," +
        "{\"name\":\"npm-audit\",\"kind\":\"dependencies\",\"status\":\"ran\"}," +
        "{\"name\":\"semgrep\",\"kind\":\"sast\",\"status\":\"unavailable\",\"reason\":\"semgrep is not installed on this runner\"}],\"findings\":[]}";

    private const string BlockingScanJson =
        "{\"status\":\"blocked\",\"head_sha\":\"" + JudgedCommit + "\",\"scanners\":[{\"name\":\"gitleaks\",\"kind\":\"secrets\",\"status\":\"ran\"}," +
        "{\"name\":\"npm-audit\",\"kind\":\"dependencies\",\"status\":\"ran\"}]," +
        "\"findings\":[{\"scanner\":\"gitleaks\",\"kind\":\"secrets\",\"severity\":\"critical\",\"rule\":\"aws-access-token\"," +
        "\"title\":\"AWS access token\",\"file\":\"src/a.cs\",\"line\":12}]}";

    /// <summary>The default panel, in roster order.</summary>
    private static readonly string[] PanelRoles = { "senior_developer", "security", "tester", "architect" };

    /// <summary>Durable state that outlives a host: events, the stored plan, the branch.</summary>
    private sealed class World
    {
        private readonly List<DomainEvent> _rows = new();
        private readonly object _gate = new();

        public HashSet<string> BranchFiles { get; } = new(StringComparer.Ordinal);
        /// <summary>Merged-PR notifications that arrived before the cycle waited (consumed by WaitForPRMerged).</summary>
        public PendingPrMergeBuffer MergeBuffer { get; } = new();
        /// <summary>Verdicts the review runs return, in order ("approve" when empty; "" = no verdict).</summary>
        public ConcurrentQueue<string> ReviewVerdicts { get; } = new();
        /// <summary>Roles whose review run was dispatched, in order (from the session id).</summary>
        public ConcurrentQueue<string> ReviewSessions { get; } = new();
        /// <summary>The commit the platform says the PR branch is at; null = the read fails.</summary>
        public string? BranchHead { get; set; } = JudgedCommit;
        /// <summary>The commit the review runs report they reviewed.</summary>
        public string ReviewedCommit { get; set; } = JudgedCommit;
        /// <summary>A read-only task ("security-scan" / "review") whose dispatch is refused because the runner is too old.</summary>
        public string? RunnerOutdatedFor { get; set; }
        /// <summary>For each scan and review run: the ref it was dispatched on, and the branch it judges.</summary>
        public ConcurrentQueue<(string RunRef, string Branch)> ReadOnlyRunRefs { get; } = new();
        /// <summary>Prompt render calls, as "role/action".</summary>
        public ConcurrentQueue<string> RenderedPrompts { get; } = new();
        /// <summary>The scan report the scan run returns; null = the run failed with <see cref="ScanError"/>.</summary>
        public string? ScanReportJson { get; set; } = CleanScanJson;
        public string ScanError { get; set; } = "the runner is older than 1.2.0";
        public int ScansDispatched;
        /// <summary>What the capability probe names as the platform.</summary>
        public string PlatformKind { get; set; } = "test";
        public bool SupportsCi { get; set; }
        /// <summary>False makes the platform refuse pull-request comments.</summary>
        public bool PrCommentsAccepted { get; set; } = true;
        /// <summary>Summary comments posted on the PR, in order.</summary>
        public ConcurrentQueue<string> PrComments { get; } = new();
        /// <summary>Line-anchored review comments posted on the PR: "path:line body".</summary>
        public ConcurrentQueue<string> PrLineComments { get; } = new();
        public List<string> Dispatched { get; } = new();
        public ConcurrentQueue<string> ReworkPlans { get; } = new();
        public List<string> LocalRuns { get; } = new();
        public Mock<IEventRepository> EventRepo { get; } = new();
        public Mock<IDocumentInstanceRepository> Documents { get; } = new();
        public Mock<IAgentDispatchMediationService> Git { get; } = new();

        public World()
        {
            EventRepo.Setup(e => e.AppendAsync(It.IsAny<DomainEvent>())).ReturnsAsync((DomainEvent e) =>
            {
                lock (_gate) { e.SequenceNumber = _rows.Count + 1; _rows.Add(e); }
                return e;
            });
            EventRepo.Setup(e => e.QueryAsync(It.IsAny<Guid?>(), It.IsAny<string?>(), It.IsAny<int?>(), It.IsAny<int>()))
                .ReturnsAsync((Guid? t, string? type, int? issue, int limit) =>
                {
                    lock (_gate)
                        return _rows.Where(e => e.TenantId == t && e.Type == type && e.IssueNumber == issue)
                            .OrderByDescending(e => e.SequenceNumber).Take(limit).ToList();
                });

            Documents.Setup(d => d.GetLatestAcceptedAsync(Tenant, TaskBreakdownDocument.IssueIdFor(Repo, Issue), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => new[]
                {
                    new DocumentInstance
                    {
                        Id = Guid.NewGuid(), DocumentType = "plan", IssueId = TaskBreakdownDocument.IssueIdFor(Repo, Issue),
                        Status = "accepted", BodyJson = $"{{\"tasks\":{TasksJson(StoredTasks)}}}", TenantId = Tenant,
                    },
                });

            Git.Setup(g => g.ListBranchChangedFilesAsync(It.IsAny<Guid?>(), Repo, Branch, It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => { lock (_gate) return BranchFiles.ToList(); });
        }

        public void Push(string file) { lock (_gate) BranchFiles.Add(file); }

        /// <summary>Saved rows so far: grows every time the cycle runs an activity that reports.</summary>
        public int RowCount { get { lock (_gate) return _rows.Count; } }

        /// <summary>Every saved row's type, oldest first (for failure messages).</summary>
        public List<string> RowTypes() { lock (_gate) return _rows.OrderBy(r => r.SequenceNumber).Select(r => r.Type).ToList(); }

        /// <summary>Exit reasons the cycle reported to the engine callback.</summary>
        public System.Collections.Concurrent.ConcurrentQueue<string> CycleResults { get; } = new();

        /// <summary>Every saved row of a type, oldest first, as the engine wire shape.</summary>
        public List<JsonElement> Events(string type)
        {
            lock (_gate)
                return _rows.Where(r => r.Type == type).OrderBy(r => r.SequenceNumber)
                    .Select(r => JsonDocument.Parse(JsonSerializer.Serialize(new
                    {
                        eventType = r.Type,
                        tags = JsonDocument.Parse(r.Tags).RootElement,
                        data = JsonDocument.Parse(r.Data).RootElement,
                    })).RootElement.Clone())
                    .ToList();
        }
    }

    private async Task<TestHost> HostAsync(string mode)
    {
        var world = _world;
        var services = new ServiceCollection();
        services.AddLogging();

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Tamma:ApiUrl"] = "http://tamma.test",
            ["Engine:CallbackUrl"] = "http://engine.test",
            [TaskReEntryRegistration.ConfigKey] = "false",
        }).Build();
        services.AddSingleton<IConfiguration>(config);

        var api = new ScriptedApi(world);
        services.AddSingleton<IHttpClientFactory>(new SingleClientFactory(api));
        services.AddSingleton(_ => new Tamma.Activities.LlmCall.TammaApiClient(
            new HttpClient(api), NullLogger<Tamma.Activities.LlmCall.TammaApiClient>.Instance, config));

        services.AddSingleton<IAgentDispatchService>(new FakeDispatch(world));
        services.AddSingleton<IAgentResultCollectorService>(new FakeCollector(world));
        services.AddSingleton<PendingAgentRunCompletionBuffer>();
        services.AddSingleton(world.MergeBuffer);

        // AC3: the REAL re-entry read, registered explicitly (not inherited from a default).
        services.AddSingleton<ITaskLoopReEntryService>(new TaskLoopReEntryService(
            world.EventRepo.Object, world.Documents.Object, world.Git.Object, NullLogger<TaskLoopReEntryService>.Instance));

        services.AddElsa(elsa =>
        {
            elsa.AddActivitiesFrom<WaitForAgentRunActivity>();
            elsa.AddWorkflow<SingleIssueCycleWorkflow>();
            elsa.AddWorkflow<Stubs.AmbiguityScoring>();
            // The two pull-request gates run for real: scan and panel, on the same runtime.
            elsa.AddWorkflow<SecurityScanWorkflow>();
            elsa.AddWorkflow<CodeReviewPanelWorkflow>();
            elsa.AddWorkflow<Stubs.ContextGathering>();
            elsa.AddWorkflow<Stubs.PlanGeneration>();
            elsa.AddWorkflow<Stubs.PlanReview>();
            elsa.AddWorkflow<Stubs.TaskCreation>();
            elsa.AddWorkflow<Stubs.TaskReview>();
            elsa.AddWorkflow<Stubs.BranchCreation>();
            elsa.AddWorkflow<Stubs.PullRequest>();
            elsa.AddWorkflow<Stubs.TestCaseCreation>();
            elsa.AddWorkflow<Stubs.TddRetry>();
            elsa.AddWorkflow<Stubs.CiGate>();
            elsa.AddWorkflow<Stubs.FinalAcceptance>();
            elsa.AddWorkflow<Stubs.BranchSync>();
            elsa.AddWorkflow<Stubs.DocsTask>();
            elsa.AddWorkflow<Stubs.CodeReview>();
            elsa.AddWorkflow<Stubs.ReviewFix>();
            elsa.AddWorkflow<Stubs.MergeApproval>();
            elsa.AddWorkflow<Stubs.CreateIssues>();
            elsa.AddWorkflow<Stubs.Deployment>();
            elsa.AddWorkflow<Stubs.UpdateIssueStatus>();
            elsa.UseWorkflows(w => w.UseTammaEventPersistence());

        });

        var provider = services.BuildServiceProvider();
        provider.GetRequiredService<ITaskLoopReEntryService>().Should().BeOfType<TaskLoopReEntryService>();

        await provider.GetRequiredService<IRegistriesPopulator>().PopulateAsync(CancellationToken.None);
        var started = new List<IHostedService>();
        foreach (var hosted in provider.GetServices<IHostedService>())
        {
            await hosted.StartAsync(CancellationToken.None);
            started.Add(hosted);
        }
        _host = new TestHost(provider, started);
        return _host;
    }

    /// <summary>The host the test built last: what a failed wait describes.</summary>
    private TestHost? _host;

    /// <summary>
    /// An in-process Elsa host. Disposing it stops its hosted services before the container, so
    /// a "crashed" host is really gone: without the stop, its background workers (bookmark queue,
    /// dispatcher, recurring tasks) keep running against a disposed container for the rest of the
    /// test run, as load and as <c>ObjectDisposedException</c>s in the next host's time.
    /// </summary>
    private sealed class TestHost(ServiceProvider provider, List<IHostedService> hosted) : IServiceProvider, IAsyncDisposable
    {
        public object? GetService(Type serviceType) => provider.GetService(serviceType);

        public async ValueTask DisposeAsync()
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            for (var i = hosted.Count - 1; i >= 0; i--)
            {
                try { await hosted[i].StopAsync(cts.Token); }
                catch (OperationCanceledException) { } // a stop that cannot finish in time must not fail the test
            }
            await provider.DisposeAsync();
        }
    }

    private static async Task<string> StartCycleAsync(IServiceProvider provider)
    {
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync();
        var response = await client.CreateAndRunInstanceAsync(new CreateAndRunWorkflowInstanceRequest
        {
            WorkflowDefinitionHandle = WorkflowDefinitionHandle.ByDefinitionId("single-issue-cycle"),
            Input = new Dictionary<string, object>
            {
                ["repository"] = Repo,
                ["issueNumber"] = Issue,
                ["tenantId"] = Tenant.ToString(),
                ["workItemJson"] = $"{{\"number\":{Issue},\"type\":\"feature\",\"title\":\"widgets\"}}",
            },
        });
        return response.WorkflowInstanceId;
    }

    /// <summary>Wait for task <paramref name="taskIndex"/>'s bookmark, then deliver its completion like the webhook path.</summary>
    private Task DeliverAsync(IServiceProvider provider, int taskIndex)
        => DeliverSessionAsync(provider, TaskSessionId.For(Issue, taskIndex), 1000 + taskIndex);

    /// <summary>The PR's base branch: scans and reviews are dispatched on it, so their waits are keyed on it.</summary>
    private const string BaseBranch = "main";

    /// <summary>Deliver the security scan run (after the task loop and CI) like the webhook path.</summary>
    private Task DeliverScanAsync(IServiceProvider provider, int round = 0)
        => DeliverSessionAsync(provider, Tamma.Core.Security.SecurityScanGate.SessionId(Issue, round), 1990 + round * 100, BaseBranch, hasRunKey: true);

    /// <summary>Deliver one panel member's review run.</summary>
    private Task DeliverMemberAsync(IServiceProvider provider, string role, int round = 0)
        => DeliverSessionAsync(provider, Tamma.Core.CodeReview.CodeReviewPanel.SessionId(Issue, role, round),
            2000 + Array.IndexOf(PanelRoles, role) + round * 100, BaseBranch, hasRunKey: true);

    /// <summary>Deliver the scan, then every panel member's review run, in roster order.</summary>
    private async Task DeliverReviewAsync(IServiceProvider provider, int round = 0)
    {
        await DeliverScanAsync(provider, round);
        foreach (var role in PanelRoles) await DeliverMemberAsync(provider, role, round);
    }

    private async Task DeliverSessionAsync(IServiceProvider provider, string session, int runId, string runRef = Branch,
        bool hasRunKey = false)
    {
        var prefix = LifecycleBookmarks.ForAgentRun(Tenant.ToString(), Repo, runRef, session);
        // The bookmark normalizes delimiters. Recover the session from the original dispatch.
        var bookmark = await WaitForBookmarkAsync(provider,
            b => hasRunKey ? b.Name.StartsWith(prefix, StringComparison.Ordinal) && b.Name.Length == prefix.Length + 33 : b.Name == prefix,
            $"the wait for {session}");
        var name = bookmark.Name;
        if (hasRunKey) session += "-" + name[^32..];
        await WaitUntilResumableAsync(provider, bookmark, $"the stored state of the wait for {session}");

        var result = await AgentRunResumeEndpoint.Resume(
            new AgentRunResumeEndpoint.ResumeRequest(Tenant.ToString(), Repo, runRef, session, name, null,
                WorkflowRunId: runId, Status: "completed", Conclusion: "success",
                WorkflowRunUrl: "u", ArtifactsUrl: "a", DurationSeconds: 60),
            provider.GetRequiredService<IBookmarkStore>(),
            provider.GetRequiredService<IWorkflowRuntime>(),
            provider.GetRequiredService<PendingAgentRunCompletionBuffer>(),
            provider.GetRequiredService<Microsoft.Extensions.Logging.ILoggerFactory>(),
            CancellationToken.None);
        result.GetType().Name.Should().StartWith("Ok", $"the wait for {session} must be resumed, not buffered");
    }

    private async Task<Elsa.Workflows.Runtime.Entities.StoredBookmark> WaitForBookmarkAsync(
        IServiceProvider provider, Func<Elsa.Workflows.Runtime.Entities.StoredBookmark, bool> match, string what)
    {
        var store = provider.GetRequiredService<IBookmarkStore>();
        Elsa.Workflows.Runtime.Entities.StoredBookmark? found = null;
        await WaitUntilAsync(() =>
        {
            found = store.FindManyAsync(new BookmarkFilter(), CancellationToken.None).GetAwaiter().GetResult().FirstOrDefault(match);
            return found is not null;
        }, what);
        return found!;
    }

    private static DateTimeOffset? ResumeAt(Elsa.Workflows.Runtime.Entities.StoredBookmark b)
        => b.Payload?.GetType().GetProperty("ResumeAt")?.GetValue(b.Payload) switch
        {
            DateTimeOffset d => d,
            DateTime d => new DateTimeOffset(d, TimeSpan.Zero),
            _ => null,
        };

    /// <summary>
    /// Waits for <paramref name="condition"/> while the cycle is still moving. Every stage before
    /// the task loop is a <c>DispatchWorkflow</c> that Elsa resumes through its bookmark queue: one
    /// worker, oldest item first, and each finished child adds two items that never match and stay
    /// for a minute. So on a loaded machine each stage waits longer than the one before, and a
    /// fixed 30 s deadline from the start of the wait failed while the cycle was still advancing
    /// (every completion was resumed; none was lost). A cycle that stops moving still fails
    /// after <see cref="ProgressWatch.StallLimit"/>, and the message says where it stopped.
    /// </summary>
    private async Task WaitUntilAsync(Func<bool> condition, string what)
    {
        var watch = new ProgressWatch(this, what);
        while (!condition())
        {
            watch.FailIfStalled();
            await Task.Delay(50);
        }
    }

    /// <summary>
    /// Waits until the instance's stored state can continue <paramref name="bookmark"/>. Elsa
    /// stores the bookmark row before the instance state; the resume endpoint waits
    /// <see cref="ResumeGuard.MaxWait"/> (2 s) for that gap and otherwise buffers the completion
    /// for the wait's reconcile timer — by design. On a starved machine one stalled thread is
    /// enough for the gap to pass 2 s; a delivery made the moment the row appears is then
    /// buffered, not resumed, and the assertion below fails though nothing is lost. A real run reports
    /// minutes after its dispatch, so deliveries here wait for the state as a real one would; the
    /// gap itself is <see cref="A_completion_delivered_the_instant_the_wait_appears_is_never_lost"/>'s subject.
    /// </summary>
    private async Task WaitUntilResumableAsync(IServiceProvider provider, Elsa.Workflows.Runtime.Entities.StoredBookmark bookmark, string what)
    {
        var client = await provider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(bookmark.WorkflowInstanceId);
        await WaitUntilAsync(() =>
        {
            try
            {
                return ResumeGuard.IsResumable(client.ExportStateAsync().GetAwaiter().GetResult(), bookmark.Id);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return false; // instance not stored yet
            }
        }, what);
    }

    /// <summary>Waits, like <see cref="WaitUntilAsync"/>, until the cycle instance finishes.</summary>
    private async Task<WorkflowState> WaitForFinishedAsync(IServiceProvider host, string instanceId)
    {
        var client = await host.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        WorkflowState state = null!;
        await WaitUntilAsync(() => ElsaRuntimeHarness.IsFinished(state = client.ExportStateAsync().GetAwaiter().GetResult()),
            "the cycle finished");
        return state;
    }

    /// <summary>What the cycle has visibly done so far: rows saved, stages run, runs dispatched.</summary>
    private long Progress()
    {
        long dispatched;
        lock (_world.Dispatched) dispatched = _world.Dispatched.Count;
        return _world.RowCount + Stubs.Calls.Count + dispatched + _world.ReviewSessions.Count + _world.ScansDispatched;
    }

    /// <summary>
    /// Fails a wait when the cycle has made no progress for <see cref="StallLimit"/>, or the wait
    /// passes <see cref="Cap"/> even while it moves.
    /// </summary>
    private sealed class ProgressWatch(SingleIssueCycleCrashReEntryTests test, string what)
    {
        /// <summary>
        /// The longest a moving cycle has gone without visible progress, with margin. On a
        /// starved machine (test pinned to the efficiency cores at load ~100) a single stage
        /// took ~14 s from the child's end to the parent's resume.
        /// </summary>
        public static readonly TimeSpan StallLimit = TimeSpan.FromSeconds(60);

        /// <summary>The longest one wait may take even while the cycle moves.</summary>
        public static readonly TimeSpan Cap = TimeSpan.FromMinutes(5);

        private readonly DateTime _startedAt = DateTime.UtcNow;
        private DateTime _movedAt = DateTime.UtcNow;
        private long _progress = test.Progress();

        public void FailIfStalled()
        {
            var now = DateTime.UtcNow;
            var progress = test.Progress();
            if (progress != _progress)
            {
                _progress = progress;
                _movedAt = now;
            }
            if (now - _movedAt > StallLimit)
                Assert.Fail($"Waiting for: {what}. The cycle made no progress for {StallLimit.TotalSeconds:0}s.\n{test.Describe()}");
            if (now - _startedAt > Cap)
                Assert.Fail($"Waiting for: {what}. Still not there after {Cap.TotalMinutes:0} min.\n{test.Describe()}");
        }
    }

    /// <summary>Where the cycle stands, for a failed wait: the stages it ran and what it waits on.</summary>
    private string Describe()
    {
        var sb = new StringBuilder();
        sb.AppendLine("stages run: " + string.Join(", ", Stubs.Calls.Select(c => c.Id)));
        lock (_world.Dispatched) sb.AppendLine("task runs dispatched: " + string.Join(", ", _world.Dispatched));
        sb.AppendLine("rows saved: " + string.Join(", ", _world.RowTypes()));
        try
        {
            if (_host is { } host)
            {
                foreach (var b in host.GetRequiredService<IBookmarkStore>().FindManyAsync(new BookmarkFilter(), CancellationToken.None).GetAwaiter().GetResult())
                    sb.AppendLine($"bookmark: {b.Name} (instance {b.WorkflowInstanceId}, created {b.CreatedAt:O})");
                foreach (var q in host.GetRequiredService<IBookmarkQueueStore>().FindManyAsync(new BookmarkQueueFilter(), CancellationToken.None).GetAwaiter().GetResult())
                    sb.AppendLine($"bookmark queue: {q.ActivityTypeName} for instance {q.WorkflowInstanceId} (queued {q.CreatedAt:O})");
            }
        }
        catch (ObjectDisposedException)
        {
            sb.AppendLine("(the last host is already disposed)");
        }
        return sb.ToString();
    }

    // ── fakes: the coding step ───────────────────────────────────────────

    private static int IndexOf(string sessionId)
        => TaskSessionId.TryParse(sessionId, out _, out var index) ? index : throw new InvalidOperationException(sessionId);

    private sealed class FakeDispatch(World world) : IAgentDispatchService
    {
        public Task<AgentDispatchResult> DispatchAsync(AgentExecutionRequest request, CancellationToken cancellationToken = default)
        {
            // Dispatched records task runs only; the scan and the review runs are delivered separately.
            if (request.Task is "review" or "security-scan")
            {
                // As the API does: a platform whose runner has no read-only mode refuses these.
                if (world.PlatformKind == "gitlab")
                    return Task.FromResult(new AgentDispatchResult(false, null,
                        "This platform's runner has no read-only mode, so the run was not dispatched.", DateTime.UtcNow,
                        ErrorCode: "capability_unsupported"));
                // As the API does: the base branch's runner is older than 1.2.0.
                if (world.RunnerOutdatedFor == request.Task)
                    return Task.FromResult(new AgentDispatchResult(false, null,
                        "The Tamma runner in acme/widgets is version '1.1.0'; it needs 1.2.0 or later.", DateTime.UtcNow,
                        ErrorCode: "RUNNER_OUTDATED"));
                world.ReadOnlyRunRefs.Enqueue((request.RunRef, request.BranchName));
                if (request.Task == "review") world.ReviewSessions.Enqueue(request.SessionId);
                else Interlocked.Increment(ref world.ScansDispatched);
            }
            else if (request.Task == "fix")
                world.ReworkPlans.Enqueue(request.PlanJson ?? "");
            else
                lock (world.Dispatched) world.Dispatched.Add(request.SessionId);
            return Task.FromResult(new AgentDispatchResult(true, "https://gh.test/run", null, DateTime.UtcNow));
        }
    }

    /// <summary>Collecting a run = the agent pushed its task's file to the branch.</summary>
    private sealed class FakeCollector(World world) : IAgentResultCollectorService
    {
        public Task<AgentExecutionResult> CollectAsync(AgentExecutionRequest request, AgentMonitorResult monitor, CancellationToken cancellationToken = default)
        {
            if (request.Task == "security-scan")
            {
                var report = world.ScanReportJson;
                return Task.FromResult(new AgentExecutionResult(report is not null, 7, "https://gh.test/pr/7", "sha-scan",
                    Array.Empty<string>(), 0, null, 0, 30, report is null ? world.ScanError : null, "scan", request.AgentProvider, "1.2.0",
                    ExecutionModeNames.GitHubActions, SecurityScanJson: report));
            }
            if (request.Task == "review")
            {
                var verdict = world.ReviewVerdicts.TryDequeue(out var v) ? v : "approve";
                return Task.FromResult(new AgentExecutionResult(true, 7, "https://gh.test/pr/7", world.ReviewedCommit,
                    Array.Empty<string>(), 0, true, 10, 60, null, "review", request.AgentProvider, "1.0", ExecutionModeNames.GitHubActions,
                    ReviewDecision: verdict == "" ? null : verdict,
                    ReviewSummary: "s",
                    ReviewCommentsJson: verdict == "request_changes"
                        ? "[{\"File\":\"src/a.cs\",\"Line\":3,\"Comment\":\"null check missing\",\"Severity\":\"major\"}]"
                        : "[]"));
            }
            if (request.Task == "fix")
                return Task.FromResult(new AgentExecutionResult(true, 7, "https://gh.test/pr/7", $"sha-{request.SessionId}",
                    Array.Empty<string>(), 0, true, 10, 60, null, "fixed", request.AgentProvider, "1.0", ExecutionModeNames.GitHubActions));
            lock (world.LocalRuns) world.LocalRuns.Add(request.SessionId);
            var file = StoredTasks[IndexOf(request.SessionId)].File;
            world.Push(file);
            return Task.FromResult(new AgentExecutionResult(true, 7, "https://gh.test/pr/7", $"sha-{request.SessionId}",
                new[] { file }, 1, true, 10, 60, null, "ok", request.AgentProvider, "1.0", ExecutionModeNames.GitHubActions));
        }
    }

    // ── fakes: Tamma.Api over HTTP ───────────────────────────────────────

    /// <summary>
    /// Plays Tamma.Api for every engine→API call: engine events go through the REAL engine-events
    /// handler into the shared event store; the capability probe answers "nothing supported" so the
    /// cycle takes the short path to code review + the merge gate; everything else is a 200.
    /// </summary>
    private sealed class ScriptedApi(World world) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/api/engine/events", StringComparison.Ordinal) && request.Content is not null)
            {
                var body = await request.Content.ReadAsStringAsync(ct);
                var batch = JsonSerializer.Deserialize<AppendEventsRequest>(body, new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
                var tc = new TenantContext();
                tc.SetTenantId(Tenant);
                await EngineEndpoints.AppendEvents(batch, world.EventRepo.Object, tc);
                return Json(HttpStatusCode.Created, new { ok = true, persisted = batch.Events.Count });
            }
            if (path.EndsWith("/api/engine/cycle-result", StringComparison.Ordinal) && request.Content is not null)
            {
                using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                world.CycleResults.Enqueue(doc.RootElement.GetProperty("exitReason").GetString() ?? "");
            }
            if (path.Contains("/api/prompts/", StringComparison.Ordinal) && path.EndsWith("/render", StringComparison.Ordinal))
            {
                var parts = path.Split('/', StringSplitOptions.RemoveEmptyEntries);
                world.RenderedPrompts.Enqueue($"{parts[^3]}/{parts[^2]}");
                return Json(HttpStatusCode.OK, new { renderedTemplate = "Review this pull request.", renderedSystemPrompt = "" });
            }
            if (path.EndsWith("/capabilities", StringComparison.Ordinal))
                return Json(HttpStatusCode.OK, new { success = true, platformKind = world.PlatformKind, capabilities = world.SupportsCi ? new[] { "Actions" } : Array.Empty<string>() });
            if (path.EndsWith("/commits", StringComparison.Ordinal))
                return world.BranchHead is null
                    ? Json(HttpStatusCode.OK, new { success = false, outcome = "platform_error" })
                    : Json(HttpStatusCode.OK, new { success = true, commits = new[] { new { sha = world.BranchHead }, new { sha = "older" } } });
            if (path.Contains("/pull-requests/", StringComparison.Ordinal) && request.Content is not null
                && (path.EndsWith("/comments", StringComparison.Ordinal) || path.EndsWith("/review-comments", StringComparison.Ordinal)))
            {
                using var doc = JsonDocument.Parse(await request.Content.ReadAsStringAsync(ct));
                if (!world.PrCommentsAccepted)
                    return Json(HttpStatusCode.OK, new { success = false, outcome = "platform_error" });
                var body = doc.RootElement.GetProperty("body").GetString() ?? "";
                if (path.EndsWith("/review-comments", StringComparison.Ordinal))
                    world.PrLineComments.Enqueue($"{doc.RootElement.GetProperty("path").GetString()}:{doc.RootElement.GetProperty("line").GetInt32()} {body}");
                else
                    world.PrComments.Enqueue(body);
                return Json(HttpStatusCode.OK, new { success = true, outcome = "commented" });
            }
            return Json(HttpStatusCode.OK, new { ok = true, success = true });
        }

        private static HttpResponseMessage Json(HttpStatusCode status, object body)
            => new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }

    private sealed class SingleClientFactory(HttpMessageHandler handler) : IHttpClientFactory
    {
        public HttpClient CreateClient(string name) => new(handler, disposeHandler: false);
    }

    // ── stub sub-workflows for the non-coding stages ──────────────────────

    private static class Stubs
    {
        public static readonly ConcurrentBag<string> Invoked = new();
        /// <summary>Every stub run in order, with the input it received.</summary>
        public static readonly ConcurrentQueue<(string Id, IDictionary<string, object> Input)> Calls = new();
        public static string TasksJson = SingleIssueCycleCrashReEntryTests.TasksJson(StoredTasks);

        public static string GateOutcome = "reject";
        public static string DeploymentStatus = "success";
        public static string DocsStatus = "not-needed";

        public static void Reset()
        {
            Invoked.Clear();
            Calls.Clear();
            GateOutcome = "reject";
            DeploymentStatus = "success";
            DocsStatus = "not-needed";
            TasksJson = SingleIssueCycleCrashReEntryTests.TasksJson(StoredTasks);
        }

        public abstract class Stub : WorkflowBase
        {
            protected abstract string Id { get; }
            protected virtual Dictionary<string, Func<object>> Outputs => new() { ["success"] = () => true };

            protected override void Build(IWorkflowBuilder builder)
            {
                builder.DefinitionId = Id;
                var seq = new Sequence();
                var id = Id;
                seq.Activities.Add(new Record(id));
                foreach (var (key, value) in Outputs)
                    seq.Activities.Add(new SetOutput { OutputName = new(key), OutputValue = new(_ => value()) });
                builder.Root = seq;
            }
        }

        /// <summary>Records that a stub ran.</summary>
        private sealed class Record : CodeActivity
        {
            private readonly string _id;
            public Record(string id) => _id = id;
            protected override void Execute(ActivityExecutionContext context)
            {
                Invoked.Add(_id);
                Calls.Enqueue((_id, new Dictionary<string, object>(context.WorkflowExecutionContext.Input)));
            }
        }

        /// <summary>A clear request: the cycle goes straight on to context gathering.</summary>
        public class AmbiguityScoring : Stub
        {
            protected override string Id => "ambiguity-scoring";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["status"] = () => "scored", ["decision"] = () => "proceed" };
        }

        public class ContextGathering : Stub
        {
            protected override string Id => "context-gathering";
            protected override Dictionary<string, Func<object>> Outputs => new()
            { ["success"] = () => true, ["summary"] = () => "context", ["contextIds"] = () => "[\"c1\"]" };
        }

        public class PlanGeneration : Stub
        {
            protected override string Id => "plan-generation";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["success"] = () => true, ["planJson"] = () => "{\"plan\":1}" };
        }

        public class PlanReview : Stub
        {
            protected override string Id => "plan-review";
            protected override Dictionary<string, Func<object>> Outputs => new()
            { ["decision"] = () => "approved", ["planJson"] = () => "{\"plan\":1}" };
        }

        public class TaskCreation : Stub
        {
            protected override string Id => "task-creation";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["status"] = () => "completed", ["tasksJson"] = () => TasksJson };
        }

        public class TaskReview : Stub
        {
            protected override string Id => "task-review";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["decision"] = () => "approved", ["tasksJson"] = () => TasksJson };
        }

        public class BranchCreation : Stub
        {
            protected override string Id => "branch-creation";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["success"] = () => true, ["branchName"] = () => Branch };
        }

        public class PullRequest : Stub
        {
            protected override string Id => "pull-request";
            protected override Dictionary<string, Func<object>> Outputs => new()
            { ["success"] = () => true, ["prNumber"] = () => 7, ["prUrl"] = () => "https://gh.test/pr/7" };
        }

        public class TestCaseCreation : Stub { protected override string Id => "test-case-creation"; }
        public class TddRetry : Stub { protected override string Id => "tdd-with-debug-retry"; }
        public class CiGate : Stub
        {
            protected override string Id => "ci-with-debug-retry";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["passed"] = () => true };
        }
        public class BranchSync : Stub
        {
            protected override string Id => "branch-sync";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["outcome"] = () => "up_to_date", ["changed"] = () => false };
        }
        public class DocsTask : Stub
        {
            protected override string Id => "docs-task";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["success"] = () => DocsStatus == "not-needed", ["status"] = () => DocsStatus };
        }
        public class CodeReview : Stub { protected override string Id => "code-review"; }
        public class ReviewFix : Stub { protected override string Id => "review-fix"; }
        public class CreateIssues : Stub { protected override string Id => "create-issues"; }
        public class Deployment : Stub
        {
            protected override string Id => "deployment-pipeline";
            protected override Dictionary<string, Func<object>> Outputs => new() { ["deploymentStatus"] = () => DeploymentStatus };
        }
        public class UpdateIssueStatus : Stub { protected override string Id => "update-issue-status"; }

        /// <summary>Every criterion met, recorded on the issue: the cycle goes on to the un-draft.</summary>
        public class FinalAcceptance : Stub
        {
            protected override string Id => "final-acceptance";
            protected override Dictionary<string, Func<object>> Outputs => new()
            {
                ["decision"] = () => Calls.Last(c => c.Id == "final-acceptance").Input["round"] switch
                {
                    1 => "gaps",
                    2 => "needs_human",
                    _ => "accept",
                },
                ["recorded"] = () => true,
                ["gapsJson"] = () => """[{"criterionId":"AC-1","missing":"test the change"}]""",
            };
        }

        public class MergeApproval : Stub
        {
            protected override string Id => "merge-approval";
            // A reject ends the cycle at its human-handoff terminal — the test only needs to see it got here.
            protected override Dictionary<string, Func<object>> Outputs => new() { ["outcome"] = () => GateOutcome };
        }
    }
}
