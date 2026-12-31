using Microsoft.Extensions.Logging;
using Elsa.Common.Models;
using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Management.Materializers;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Real Elsa runtime execution tests (in-memory management + runtime stores, seeded through
/// <see cref="WorkflowSeeder"/> as editable JSON definitions): covers full cycle through
/// push/open_pull_request/merge, per-action outcomes (done / needs_approval / denied), pause/resume
/// bookmarks with auto vs user answers, wait expiry, run/stage events with owning-seat isolation,
/// Studio edits that never start a run, and version pinning for in-flight runs.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class BrainCellBridgeExecutionTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";
    private ElsaRuntimeHarness.Host _provider = null!;
    private MutableClock _clock = null!;
    private OutputCapture _output = null!;

    [SetUp]
    public async Task SetUp()
    {
        _clock = new MutableClock(DateTimeOffset.UtcNow);
        var services = new ServiceCollection();
        _output = new OutputCapture();
        services.AddLogging(b => b.SetMinimumLevel(LogLevel.Trace).AddProvider(_output));
        services.AddSingleton<TimeProvider>(_clock);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);

        // The made-up flows, seeded into the management store by the real seeder.
        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown()
    {
        await _provider.DisposeAsync();
        _output.Dispose();
    }

    [Test]
    public async Task Desktop_triage_redacts_input_and_answers_and_can_finish_a_no_deadline_wait()
    {
        var start = await Bridge(b => b.StartAsync(StartRequest(
            "private-triage-title", summary: "private-triage-description", labels: ["private-triage-label"],
            workflowId: DesktopTriagePolicy.WorkflowId), default));
        start.Ok.Should().BeTrue(start.Error);
        var r = start.Value!;
        var state = await StoredStateAsync(r.ElsaInstanceId);
        state.Properties[ElsaBrainCellBridgeService.PropIssueJson].ToString().Should().NotContain("private-triage");

        r = await NextAsync(r, DesktopTriagePolicy.Mark, Receipt(ReceiptStatus.Succeeded, notes: "private-triage-note"));
        ExpectExecute(r, DesktopTriagePolicy.Context);
        r = await NextAsync(r, DesktopTriagePolicy.Context, Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, DesktopTriagePolicy.Score, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, Triage = new TriageReceipt { Clarity = "ambiguous" },
        });
        r = await NextAsync(r, DesktopTriagePolicy.Ask, Receipt(ReceiptStatus.Succeeded));
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        _clock.Advance(TimeSpan.FromDays(7));
        r = await RespondAsync(r, wait.WaitId, "answer", answer: "private-triage-answer", answeredBy: AnsweredBy.User);
        ExpectExecute(r, DesktopTriagePolicy.Fold).Brief.Should().NotContain("private-triage");
    }

    [Test]
    public async Task Desktop_triage_start_of_split_child_returns_complete()
    {
        var start = await Bridge(b => b.StartAsync(StartRequest(
            "Split child", labels: ["tamma:feature", "tamma:auto"], workflowId: DesktopTriagePolicy.WorkflowId), default));
        start.Ok.Should().BeTrue(start.Error);
        start.Value!.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    // ── v1 backward compatibility ───────────────────────────────────────

    [Test]
    public async Task V1Client_RunsDesktopCycleUnchanged_NeverReceivesAwaitHumanOrDeliveryStages()
    {
        var start = await StartAsync("Ship v1 client unchanged", labels: new() { "plan-approval" }, protocolVersion: "v1");
        ExpectExecute(start, "plan");

        var r = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "implement");
        r = await NextAsync(r, "implement", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "verify");
        r = await NextAsync(r, "verify", Verified());
        ExpectExecute(r, "sync");
        r = await NextAsync(r, "sync", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "review");
        r = await NextAsync(r, "review", Approved());
        ExpectExecute(r, "accept");
        r = await NextAsync(r, "accept", Accepted());
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Blocked on v1 escalates directly, never awaits human.
        var blockedStart = await StartAsync("Blocked v1 run", protocolVersion: "v1");
        var blocked = await NextAsync(blockedStart, "plan", Receipt(ReceiptStatus.Blocked));
        blocked.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("blocked");
    }

    // ── the happy path with a revision loop and per-action stages (v2) ──

    [Test]
    public async Task Cycle_PlanImplementRevisionVerifyReviewActions_Completes_OnARealSeededInstance()
    {
        var start = await StartAsync("Add a CSV export to the reports page");
        var step = ExpectExecute(start, "plan");
        step.Role.Should().Be(BrainRole.Planner);
        step.Brief.Should().Contain("Add a CSV export to the reports page");
        start.WorkflowVersion.Should().Be("desktop-issue-cycle@1");
        start.PackVersion.Should().Be("tamma-elsa@9.9.9");

        // The instance is genuinely suspended in the store, on the bookmark the token names.
        var stored = await StoredStateAsync(start.ElsaInstanceId);
        stored.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
        stored.Bookmarks.Select(b => b.Id).Should().Equal(start.BookmarkToken);

        var r = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "implement");

        r = await NextAsync(r, "implement", Receipt(ReceiptStatus.NeedsRevision, notes: "missing header row"));
        var revision = ExpectExecute(r, "implement");
        revision.Brief.Should().Contain("Revision").And.Contain("missing header row");

        r = await NextAsync(r, "implement", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "verify").ExactCalls.Should().ContainSingle().Which.Should().BeOfType<ExactCall.VerifyGate>();

        // A "succeeded" receipt with failing tests is a revision (verify → repair).
        r = await NextAsync(r, "verify", Receipt(ReceiptStatus.Succeeded, testsPassed: false));
        ExpectExecute(r, "repair").Role.Should().Be(BrainRole.Repairer);
        r = await NextAsync(r, "repair", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "verify");
        r = await NextAsync(r, "verify", Verified());
        ExpectExecute(r, "sync");
        // The base moved: sync merged it in, so verify runs again before review.
        r = await NextAsync(r, "sync", Receipt(ReceiptStatus.Succeeded, changed: true));
        ExpectExecute(r, "verify");
        r = await NextAsync(r, "verify", Verified());
        r = await NextAsync(r, "sync", Receipt(ReceiptStatus.Succeeded, changed: false));
        ExpectExecute(r, "review").Role.Should().Be(BrainRole.Reviewer);

        r = await NextAsync(r, "review", Approved());
        ExpectExecute(r, "accept").ExactCalls.OfType<ExactCall.ProviderTurn>().Select(c => c.Role)
            .Should().Equal(BrainRole.Tester, BrainRole.Reviewer);
        r = await NextAsync(r, "accept", Accepted());
        ExpectExecute(r, "push").ExactCalls.Should().ContainSingle().Which.Should().Be(new ExactCall.GitAction("push"));

        r = await NextAsync(r, "push", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done, actionKey: "push"));
        ExpectExecute(r, "open_pull_request").ExactCalls.Should().ContainSingle().Which.Should().Be(new ExactCall.GitAction("open_pull_request"));

        r = await NextAsync(r, "open_pull_request", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done, actionKey: "open_pull_request"));
        ExpectExecute(r, "merge").ExactCalls.Should().ContainSingle().Which.Should().Be(new ExactCall.GitAction("merge"));

        r = await NextAsync(r, "merge", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done, actionKey: "merge"));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        r.BookmarkToken.Should().Be("done:" + r.ElsaInstanceId);
        r.WorkflowVersion.Should().Be(start.WorkflowVersion, "the run stays pinned to its versions");
        r.PackVersion.Should().Be(start.PackVersion);

        (await StoredStateAsync(start.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);

        // Events were recorded in order and are readable by the owning seat only.
        var evs = await EventsAsync(start.ElsaInstanceId);
        evs.Events.Select(e => e.Kind).Should().ContainInOrder(
            DesktopRunEventKinds.RunStarted,
            DesktopRunEventKinds.StageChanged,
            DesktopRunEventKinds.ActionOutcome,
            DesktopRunEventKinds.RunFinished);
        evs.Events.Last().Outcome.Should().Be("completed");
        evs.Events.Last().Acceptance.Should().Be(DesktopCyclePolicy.AcceptanceJudged, "accept ran and its counts passed");
        BrainCellWire.Serialize(evs.Events.Last()).Should().Contain("\"acceptance\":\"judged\"");
        evs.Events.Where(e => e.Kind != DesktopRunEventKinds.RunFinished).Should().OnlyContain(e => e.Acceptance == null);
    }

    [Test]
    public async Task ClientWithoutAcceptanceSupport_SkipsAccept_GoesToDelivery_AndRecordsTheSkip()
    {
        // Today's Desktop client and gateway: no "acceptance" capability.
        var start = await StartAsync("Add a CSV export without acceptance support", acceptance: false);
        var r = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, "implement", Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, "verify", Verified());
        r = await NextAsync(r, "sync", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(r, "review");
        r = await NextAsync(r, "review", Approved());
        r.Decision.Should().NotBeOfType<InternalCellDecision.AwaitHuman>();
        ExpectExecute(r, "push");

        var evs = await EventsAsync(start.ElsaInstanceId);
        evs.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.AcceptanceNotJudged
                                         && e.StageId == "accept"
                                         && e.ReasonCode == DesktopCyclePolicy.AcceptanceNotJudgedReason);

        // The run still completes as delivered, and run.finished says nothing was judged.
        r = await NextAsync(r, "push", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done, actionKey: "push"));
        r = await NextAsync(r, "open_pull_request", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done, actionKey: "open_pull_request"));
        r = await NextAsync(r, "merge", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done, actionKey: "merge"));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        var finished = (await EventsAsync(start.ElsaInstanceId)).Events.Last();
        finished.Kind.Should().Be(DesktopRunEventKinds.RunFinished);
        finished.Outcome.Should().Be("completed");
        finished.Acceptance.Should().Be(DesktopCyclePolicy.AcceptanceNotJudged);
    }

    [Test]
    public async Task ClientWithAcceptanceSupport_GapsStillGoBackToImplement()
    {
        var r = await DriveToAsync("Add a CSV export with acceptance support", "accept");
        ExpectExecute(r, "accept");
        r = await NextAsync(r, "accept", Receipt(ReceiptStatus.Succeeded,
            acceptance: new AcceptanceCounts { Criteria = 3, Met = 2, Unmet = 1, Untested = 0 }));
        ExpectExecute(r, "implement").Brief.Should().Contain("acceptance.json");
        (await EventsAsync(r.ElsaInstanceId)).Events.Should().NotContain(e => e.Kind == DesktopRunEventKinds.AcceptanceNotJudged);
    }

    [TestCase(ReceiptStatus.Blocked)]
    [TestCase(ReceiptStatus.Failed)]
    public async Task A_step_that_writes_and_commits_asks_the_person_about_a_denied_commit(ReceiptStatus status)
    {
        var r = await DriveToAsync("Describe the CSV export", "implement");
        r = await NextAsync(r, "implement", Receipt(status, actionOutcome: ActionOutcome.Denied));
        var wait = WaitOf(r);
        (wait.StageId, wait.Kind, wait.ReasonCode).Should().Be(("implement", HumanWaitKind.ActionApproval, DesktopCyclePolicy.CommitDenied));
        (await Bridge(b => b.RespondAsync(RespondRequest(r, wait.WaitId, "approve", answeredBy: AnsweredBy.Auto), default))).StatusCode.Should().Be(400);
        ExpectExecute(await RespondAsync(r, wait.WaitId, "approve", answeredBy: AnsweredBy.User), "implement");
    }

    [Test]
    public async Task A_part_whose_commit_was_denied_ends_and_the_issue_asks_the_person()
    {
        var r = await StartAsync("Describe the CSV export", labels: new() { "tamma:docs", "fanout:2" });
        r = await NextAsync(r, "plan", Receipt(ReceiptStatus.Succeeded));
        var parts = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        parts.Should().HaveCount(2);

        var first = await NextAsync(ChildEnvelope(parts[0], r), "implement", Receipt(ReceiptStatus.Blocked, actionOutcome: ActionOutcome.Denied));
        first.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be("action_denied_in_child");
        var second = await NextAsync(ChildEnvelope(parts[1], r), "implement", Receipt(ReceiptStatus.Blocked, actionOutcome: ActionOutcome.Denied));

        r = await NextAsync(r, "implement", Receipt(ReceiptStatus.Blocked), new()
        {
            new InternalChildResult { ElsaInstanceId = first.ElsaInstanceId, Outcome = ChildOutcome.Escalated },
            new InternalChildResult { ElsaInstanceId = second.ElsaInstanceId, Outcome = ChildOutcome.Escalated },
        });
        var wait = WaitOf(r);
        (wait.StageId, wait.Kind, wait.ReasonCode).Should().Be(("implement", HumanWaitKind.ActionApproval, DesktopCyclePolicy.CommitDenied));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task Work_the_person_sent_back_at_final_acceptance_waits_for_them_when_it_passes(bool accepts)
    {
        var r = await DriveToAsync("Add a CSV export with a header row", "accept");
        r = await NextAsync(r, "accept", Receipt(ReceiptStatus.Blocked));
        r = await RespondAsync(r, WaitOf(r).WaitId, "revise", answeredBy: AnsweredBy.User);
        ExpectExecute(r, "implement");
        r = await AgainToAcceptAsync(r);
        r = await NextAsync(r, "accept", Accepted());

        var wait = WaitOf(r);
        (wait.StageId, wait.Kind, wait.ReasonCode, wait.ActionKey, wait.ExpiresAtMs, wait.Purpose)
            .Should().Be(("accept", HumanWaitKind.Escalation, DesktopCyclePolicy.AcceptanceReview, null, 0L, WaitPurposes.Approval));
        wait.Options.Select(o => o.Id).Should().Equal("accept", "revise", "abort");
        wait.Options.Should().OnlyContain(o => o.Orchestrator != true);

        foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
            foreach (var choice in new[] { "accept", "revise", "abort" })
                (await Bridge(b => b.RespondAsync(RespondRequest(r, wait.WaitId, choice, answeredBy: by), default))).StatusCode.Should().Be(400, choice);

        r = await RespondAsync(r, wait.WaitId, accepts ? "accept" : "revise", answeredBy: AnsweredBy.User);
        if (accepts)
        {
            ExpectExecute(r, "push");
            return;
        }
        ExpectExecute(r, "implement");
        r = await AgainToAcceptAsync(r);
        WaitOf(await NextAsync(r, "accept", Accepted())).ReasonCode.Should().Be(DesktopCyclePolicy.AcceptanceReview, "sent back twice");
    }

    [Test]
    public async Task What_the_person_writes_when_sending_work_back_reaches_the_next_step_whole_and_no_output()
    {
        const string marker = "zebra-marker";
        var words = (marker + string.Concat(Enumerable.Repeat(" The header row is missing.\nSort by date.", 120)))[..3_990] + " " + "last-word";
        words.Length.Should().Be(4_000, "the most a client lets the person write");
        var r = await DriveToAsync("Add a CSV export with a header row", "accept");
        r = await NextAsync(r, "accept", Receipt(ReceiptStatus.Blocked));
        r = await RespondAsync(r, WaitOf(r).WaitId, "revise", answer: words, answeredBy: AnsweredBy.User);

        var brief = ExpectExecute(r, "implement").Brief;
        brief.Should().Contain("Answer from the person:").And.Contain(words.Replace("\n", "\n> "));

        // Another round with other words: those count, the ones before stay readable.
        r = await AgainToAcceptAsync(r);
        r = await NextAsync(r, "accept", Accepted());
        r = await RespondAsync(r, WaitOf(r).WaitId, "revise", answer: "zebra-marker Use a semicolon instead.", answeredBy: AnsweredBy.User);
        brief = ExpectExecute(r, "implement").Brief;
        brief.Should().Contain("Answer from the person:\n\n> zebra-marker Use a semicolon instead.").And.Contain("The header row is missing.");

        // An empty field, and what is written next to another choice.
        r = await AgainToAcceptAsync(r);
        r = await NextAsync(r, "accept", Accepted());
        r = await RespondAsync(r, WaitOf(r).WaitId, "revise", answer: null, answeredBy: AnsweredBy.User);
        ExpectExecute(r, "implement").Brief.Should().NotContain("Answer from the person:");
        r = await AgainToAcceptAsync(r);
        r = await NextAsync(r, "accept", Accepted());
        r = await RespondAsync(r, WaitOf(r).WaitId, "accept", answer: "giraffe-marker", answeredBy: AnsweredBy.User);
        ExpectExecute(r, "push");
        BrainCellWire.Serialize((await StoredStateAsync(r.ElsaInstanceId)).Properties.ToDictionary(p => p.Key, p => p.Value?.ToString())).Should().NotContain("giraffe-marker");

        BrainCellWire.Serialize(await EventsAsync(r.ElsaInstanceId)).Should().NotContain(marker);
        _output.Seen.Should().NotBeEmpty("the capture is on");
        _output.Seen.Should().NotContain(line => line.Contains(marker) || line.Contains("giraffe-marker"));
    }

    private static InternalAwaitHuman WaitOf(InternalCellDirectiveResponse r) => r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    private async Task<InternalCellDirectiveResponse> AgainToAcceptAsync(InternalCellDirectiveResponse r)
    {
        r = await NextAsync(r, "implement", Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, "verify", Verified());
        r = await NextAsync(r, "sync", Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, "review", Approved());
        ExpectExecute(r, "accept");
        return r;
    }

    [Test]
    public async Task ReviewRevision_GoesBackToImplement()
    {
        var r = await DriveToAsync("Rename the settings menu entry to Preferences", "review");
        r = await NextAsync(r, "review", Receipt(ReceiptStatus.NeedsRevision, notes: "also update the docs"));
        ExpectExecute(r, "implement").Brief.Should().Contain("also update the docs");
    }

    // ── per-action outcomes + pause / respond / resume ──────────────────

    [Test]
    public async Task PerAction_NeedsApproval_SuspendsOnBookmark_AndAcceptsUserOrAutoAnswersIdentically()
    {
        var r = await DriveToAsync("Wire pagination on reports", "push");

        // push reports needs_approval → pauses on WaitForHumanResponseActivity.
        var waitPush = await NextAsync(r, "push",
            Receipt(ReceiptStatus.Blocked, actionOutcome: ActionOutcome.NeedsApproval, actionKey: "push"));
        var pushDirective = waitPush.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        pushDirective.StageId.Should().Be("push");
        pushDirective.Kind.Should().Be(HumanWaitKind.ActionApproval);
        pushDirective.ReasonCode.Should().Be("action_approval_required");
        pushDirective.ActionKey.Should().Be("push");
        pushDirective.Options.Select(o => (o.Id, o.ActionKey)).Should().Equal(("approve", "git.push"), ("skip", "git.merge.local"), ("deny", null));
        pushDirective.Purpose.Should().Be("approval");
        pushDirective.Options.Should().OnlyContain(o => !string.IsNullOrWhiteSpace(o.Label));
        pushDirective.ExpiresAtMs.Should().Be(0, "a question waits until it is answered");

        // Calling next-step while paused on a human wait is rejected with 409.
        var wrongOp = await Bridge(b => b.NextStepAsync(NextRequest(waitPush, "push", Receipt(ReceiptStatus.Succeeded)), default));
        wrongOp.StatusCode.Should().Be(409);

        // Invalid choice is rejected with 400 without burning the bookmark.
        var badChoice = await Bridge(b => b.RespondAsync(RespondRequest(waitPush, pushDirective.WaitId, "bogus"), default));
        badChoice.StatusCode.Should().Be(400);

        // Desktop orchestrator answers automatically ("auto") to approve push → re-emits push step with approval.
        r = await RespondAsync(waitPush, pushDirective.WaitId, "approve", answeredBy: AnsweredBy.Auto);
        var approvedPush = ExpectExecute(r, "push");
        approvedPush.Brief.Should().Contain("Approval granted for action `push`");

        r = await NextAsync(r, "push", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done, actionKey: "push"));
        ExpectExecute(r, "open_pull_request");

        // open_pull_request reports needs_approval → user skips PR creation (local merge only).
        var waitPr = await NextAsync(r, "open_pull_request",
            Receipt(ReceiptStatus.Blocked, actionOutcome: ActionOutcome.NeedsApproval, actionKey: "open_pull_request"));
        var prDirective = waitPr.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        r = await RespondAsync(waitPr, prDirective.WaitId, "skip", answeredBy: AnsweredBy.User);
        ExpectExecute(r, "merge");

        // merge reports needs_approval → user approves → done → complete!
        var waitMerge = await NextAsync(r, "merge",
            Receipt(ReceiptStatus.Blocked, actionOutcome: ActionOutcome.NeedsApproval, actionKey: "merge"));
        var mergeDirective = waitMerge.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        mergeDirective.Options.Select(o => o.Id).Should().Equal("approve", "deny");
        r = await RespondAsync(waitMerge, mergeDirective.WaitId, "approve", answer: "ship it", answeredBy: AnsweredBy.User);
        ExpectExecute(r, "merge").Brief.Should().Contain("ship it");

        r = await NextAsync(r, "merge", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done, actionKey: "merge"));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        // Audit trail records both "auto" and "user" answered_by values.
        var evs = await EventsAsync(r.ElsaInstanceId);
        var resumed = evs.Events.Where(e => e.Kind == DesktopRunEventKinds.Resumed).ToList();
        resumed.Should().HaveCount(3);
        resumed[0].AnsweredBy.Should().Be(AnsweredBy.Auto);
        resumed[1].AnsweredBy.Should().Be(AnsweredBy.User);
        resumed[2].AnsweredBy.Should().Be(AnsweredBy.User);
    }

    [Test]
    public async Task PerAction_Denied_FallsBackToMerge_AndFinishesAsNotDelivered()
    {
        var r = await DriveToAsync("Migrate billing job", "push");
        // Denied push falls back directly to local merge.
        r = await NextAsync(r, "push",
            Receipt(ReceiptStatus.Blocked, actionOutcome: ActionOutcome.Denied, actionKey: "push"));
        ExpectExecute(r, "merge");

        // Denied merge too -> normal terminal finish NotDelivered (not Halt).
        r = await NextAsync(r, "merge",
            Receipt(ReceiptStatus.Blocked, actionOutcome: ActionOutcome.Denied, actionKey: "merge"));
        r.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();

        var evs = await EventsAsync(r.ElsaInstanceId);
        evs.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.ActionOutcome && e.ActionOutcome == "denied");
        evs.Events.Last().Kind.Should().Be(DesktopRunEventKinds.RunFinished);
        evs.Events.Last().Outcome.Should().Be("not_delivered");
    }

    [TestCase("push")]
    [TestCase("open_pull_request")]
    [TestCase("merge")]
    public async Task A_delivery_whose_change_is_not_verified_goes_back_to_verify_and_is_delivered(string found)
    {
        var r = await DriveToAsync("Resume with a new commit", found);
        r = await NextAsync(r, found, Receipt(ReceiptStatus.NeedsRevision, notes: "git_action.unverified_change"));
        r = await DeliverAsync(r);
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        (await EventsAsync(r.ElsaInstanceId)).Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.StageChanged && e.FromStage == found && e.ToStage == "verify");
    }

    [Test]
    public async Task Only_a_person_starts_the_budget_over_when_the_change_stays_unverified()
    {
        var r = await DriveToAsync("Resume with a new commit", "push");
        async Task<InternalCellDirectiveResponse> UnverifiedAsync(InternalCellDirectiveResponse at)
            => await NextAsync(at, "push", Receipt(ReceiptStatus.NeedsRevision, notes: "git_action.unverified_change"));
        async Task<InternalAwaitHuman> RefusedAsync(InternalCellDirectiveResponse at, string reason)
        {
            var wait = at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
            wait.ReasonCode.Should().Be(reason);
            foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
                foreach (var choice in new[] { "retry", "abort" })
                {
                    var refused = await Bridge(b => b.RespondAsync(RespondRequest(at, wait.WaitId, choice, answeredBy: by), default));
                    (refused.StatusCode, refused.Error).Should().Be((400, "approval_requires_user"));
                }
            return wait;
        }

        r = await UnverifiedAsync(r);
        while (r.Decision is InternalCellDecision.Execute)
            r = await UnverifiedAsync(await DeliverAsync(r, until: "push"));
        var asked = await RefusedAsync(r, DesktopCyclePolicy.UnverifiedChange);

        // The person starts it over; the same thing straight after asks again, and that is theirs too.
        r = await RespondAsync(r, asked.WaitId, "retry", answeredBy: AnsweredBy.User);
        r = await UnverifiedAsync(await DeliverAsync(r, until: "push"));
        await RefusedAsync(r, DesktopCyclePolicy.SameResultAfterAnswer);
    }

    /// <summary>From verify through every step to the end, or to <paramref name="until"/>.</summary>
    private async Task<InternalCellDirectiveResponse> DeliverAsync(InternalCellDirectiveResponse r, string? until = null)
    {
        foreach (var (stage, receipt) in new[]
                 {
                     ("verify", Verified()), ("sync", Receipt(ReceiptStatus.Succeeded, changed: false)), ("review", Approved()), ("accept", Accepted()),
                     ("push", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done)),
                     ("open_pull_request", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done)),
                     ("merge", Receipt(ReceiptStatus.Succeeded, actionOutcome: ActionOutcome.Done)),
                 })
        {
            ExpectExecute(r, stage);
            if (stage == until) return r;
            r = await NextAsync(r, stage, receipt);
        }
        return r;
    }

    [Test]
    public async Task ClientSuspended_ResumeState_ReEmitsActiveStep()
    {
        var start = await StartAsync("Resume after laptop sleep");
        var resumed = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1",
            Caller = Caller(),
            ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken,
            ResumeState = ResumeState.Suspended,
        }, default));
        resumed.Ok.Should().BeTrue();
        ExpectExecute(resumed.Value!, "plan");
        resumed.Value!.BookmarkToken.Should().Be(start.BookmarkToken);

        // Client can still submit next-step normally afterwards.
        var next = await NextAsync(resumed.Value, "plan", Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(next, "implement");
    }

    [Test]
    public async Task ClientSuspended_ExpiredResumeState_TerminatesInstanceAndRecordsRunFinished()
    {
        var start = await StartAsync("Resume after suspension window elapsed");
        var expired = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1",
            Caller = Caller(),
            ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken,
            ResumeState = ResumeState.Suspended,
            Expired = true,
        }, default));
        expired.Ok.Should().BeTrue($"expired resume failed: {expired.StatusCode} {expired.Error}");
        expired.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.WaitExpired);

        var stored = await StoredStateAsync(start.ElsaInstanceId);
        stored.Status.Should().Be(WorkflowStatus.Finished, "expired suspension must burn the bookmark and close the instance");
        stored.Bookmarks.Should().BeEmpty();

        var evs = await EventsAsync(start.ElsaInstanceId);
        evs.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired && e.ReasonCode == "suspension_expired");
        evs.Events.Last().Kind.Should().Be(DesktopRunEventKinds.RunFinished);
        evs.Events.Last().ReasonCode.Should().Be("wait_expired");

        // Calling respond again with expired=true is idempotent.
        var replay = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1",
            Caller = Caller(),
            ElsaInstanceId = start.ElsaInstanceId,
            BookmarkToken = start.BookmarkToken,
            ResumeState = ResumeState.Suspended,
            Expired = true,
        }, default));
        replay.Ok.Should().BeTrue();
        replay.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.WaitExpired);
    }

    [Test]
    public async Task FanOutParent_ExpiredResumeState_EndsAsWaitExpired_AndClosesAllChildren()
    {
        var start = await StartAsync("Fan-out expiry cleanup", labels: new() { "fanout:2" });
        var spawnResponse = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        var children = spawnResponse.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children;
        children.Should().HaveCount(2);

        // Complete child 0, leave child 1 still parked at implement.
        var c0 = await NextAsync(ChildEnvelope(children[0], spawnResponse), "implement", Receipt(ReceiptStatus.Succeeded));
        c0 = await NextAsync(c0, "verify", Verified());
        c0.Decision.Should().BeOfType<InternalCellDecision.Complete>();

        var c1Before = await StoredStateAsync(children[1].ElsaInstanceId);
        c1Before.Status.Should().Be(WorkflowStatus.Running);

        // Parent's suspension expires while waiting at fan-in (AwaitChildren).
        var expired = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1",
            Caller = Caller(),
            ElsaInstanceId = spawnResponse.ElsaInstanceId,
            BookmarkToken = spawnResponse.BookmarkToken,
            ResumeState = ResumeState.Suspended,
            Expired = true,
        }, default));

        expired.Ok.Should().BeTrue($"expired fan-out resume failed: {expired.StatusCode} {expired.Error}");
        expired.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.WaitExpired,
                "N4: expired fan-out parent must end as wait_expired, not escalate(child_not_completed)");

        var parentAfter = await StoredStateAsync(spawnResponse.ElsaInstanceId);
        parentAfter.Status.Should().Be(WorkflowStatus.Finished);
        parentAfter.Bookmarks.Should().BeEmpty();

        var parentEvents = await EventsAsync(spawnResponse.ElsaInstanceId);
        parentEvents.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired && e.ReasonCode == "suspension_expired");
        parentEvents.Events.Last().Kind.Should().Be(DesktopRunEventKinds.RunFinished);
        parentEvents.Events.Last().ReasonCode.Should().Be("wait_expired");

        // Every spawned child must also be closed with no orphaned bookmarks left parked.
        foreach (var child in children)
        {
            var childAfter = await StoredStateAsync(child.ElsaInstanceId);
            childAfter.Status.Should().Be(WorkflowStatus.Finished, "N4: expired fan-out children must not stay parked");
            childAfter.Bookmarks.Should().BeEmpty();
        }
    }

    [Test]
    public async Task TwoCells_TimerAndRespondRace_ProducesSingleWinnerAndNoDuplicateEvents()
    {
        // Simulate TWO independent cell processes sharing one backing store and one cross-process
        // IDistributedLockProvider, both running through DistributedLockingWorkflowRuntime.
        var sharedLockProvider = new InMemoryCrossCallerLockProvider();
        using var scope = _provider.CreateScope();
        var rawRuntime = scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>();
        var bookmarks = scope.ServiceProvider.GetRequiredService<IBookmarkStore>();
        var instances = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
        var options = _provider.GetRequiredService<BrainCellOptions>();

        var cell1Runtime = new DistributedLockingWorkflowRuntime(rawRuntime, sharedLockProvider);
        var cell2Runtime = new DistributedLockingWorkflowRuntime(rawRuntime, sharedLockProvider);
        var cell1Bridge = new ElsaBrainCellBridgeService(
            cell1Runtime, bookmarks, instances, scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>(),
            _provider.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>(), options, new BrainCellInstanceLocks(),
            NullLogger<ElsaBrainCellBridgeService>.Instance, sharedLockProvider);

        for (var i = 0; i < 8; i++)
        {
            var started = (await cell1Bridge.StartAsync(
                StartRequest($"Two-cell race #{i}", labels: new() { "plan-approval", "wait-timeout:60" }), default)).Value!;
            var paused = (await cell1Bridge.NextStepAsync(
                NextRequest(started, "plan", Receipt(ReceiptStatus.Succeeded)), default)).Value!;
            var wait = paused.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

            var stateBefore = await StoredStateAsync(started.ElsaInstanceId);
            var delayBookmark = stateBefore.Bookmarks.Single(b => b.Id != paused.BookmarkToken);

            // Race Cell 1's /respond against Cell 2's DelayFor ResumeWorkflowTask simultaneously!
            using var gate = new ManualResetEventSlim(false);
            var cell1Task = Task.Run(async () =>
            {
                gate.Wait();
                return await cell1Bridge.RespondAsync(
                    RespondRequest(paused, wait.WaitId, "approve", answeredBy: AnsweredBy.User), default);
            });
            var cell2TimerTask = Task.Run(async () =>
            {
                gate.Wait();
                var client2 = await cell2Runtime.CreateClientAsync(started.ElsaInstanceId, default);
                return await client2.RunInstanceAsync(
                    new Elsa.Workflows.Runtime.Messages.RunWorkflowInstanceRequest { BookmarkId = delayBookmark.Id }, default);
            });

            gate.Set();
            var cell1Res = await cell1Task;
            await cell2TimerTask;

            cell1Res.Ok.Should().BeTrue($"cell-1 respond failed on iteration {i}: {cell1Res.StatusCode} {cell1Res.Error}");

            var finalState = await StoredStateAsync(started.ElsaInstanceId);
            var events = (await cell1Bridge.EventsAsync(new InternalCellEventsRequest
            {
                RunId = "run-1", Caller = Caller(), ElsaInstanceId = started.ElsaInstanceId, AfterSeq = 0,
            }, default)).Value!.Events;

            var resumedCount = events.Count(e => e.Kind == DesktopRunEventKinds.Resumed);
            var expiredCount = events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired);
            var finishedCount = events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished);

            (resumedCount + expiredCount).Should().Be(1,
                $"iteration {i}: exactly one of respond or timer must win (resumed={resumedCount}, expired={expiredCount})");

            if (resumedCount == 1)
            {
                // Respond won: cell 1 received Execute(implement), workflow is suspended at implement, no expiry recorded.
                ExpectExecute(cell1Res.Value!, "implement");
                finalState.Status.Should().Be(WorkflowStatus.Running);
                finishedCount.Should().Be(0);
            }
            else
            {
                // Timer won: cell 1 observed Halt(WaitExpired), workflow is Finished, exactly one run.finished.
                cell1Res.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
                    .Which.Reason.Code.Should().Be(HaltCode.WaitExpired);
                finalState.Status.Should().Be(WorkflowStatus.Finished);
                finishedCount.Should().Be(1);
            }
        }
    }

    [Test]
    public async Task WaitTimer_DelayForFiresAutonomouslyWithoutRespond()
    {
        // Stand up a real Elsa runtime with TimeProvider.System so Elsa's DelayFor scheduler
        // fires on its own wall-clock timer without any /respond call triggering it.
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton(TimeProvider.System);
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
        services.AddSingleton<WorkflowSeedReadiness>();
        services.AddElsa(elsa =>
        {
            elsa.UseWorkflowManagement();
            elsa.UseWorkflowRuntime();
            elsa.UseScheduling();
            elsa.AddActivitiesFrom<WaitForDesktopStepActivity>();
            elsa.AddActivitiesFrom<DesktopCycleInitActivity>();
        });
        services.AddSingleton(new BrainCellOptions
        {
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-timer",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        await using var sp = await ElsaRuntimeHarness.StartHostAsync(services);

        await SampleFlowCell.SeedAsync(sp);

        using var scope = sp.CreateScope();
        var bridge = scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        var start = (await bridge.StartAsync(StartRequest("Autonomous timer expiry", labels: new() { "plan-approval", "wait-timeout:1" }), default)).Value!;
        var paused = (await bridge.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded)), default)).Value!;
        var wait = paused.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Do NOT call RespondAsync! Poll the workflow instance until Elsa's DelayFor fires autonomously.
        var deadline = DateTimeOffset.UtcNow.AddSeconds(10);
        Elsa.Workflows.State.WorkflowState? state = null;
        while (DateTimeOffset.UtcNow < deadline)
        {
            using var pollScope = sp.CreateScope();
            var client = await pollScope.ServiceProvider.GetRequiredService<IWorkflowRuntime>()
                .CreateClientAsync(start.ElsaInstanceId);
            state = await client.ExportStateAsync();
            if (state.Status == WorkflowStatus.Finished) break;
            await Task.Delay(150);
        }

        state.Should().NotBeNull();
        state!.Status.Should().Be(WorkflowStatus.Finished, "Elsa's DelayFor timer must fire autonomously and finish the run");

        var evs = (await bridge.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, AfterSeq = 0,
        }, default)).Value!;
        evs.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired);
        evs.Events.Last().Kind.Should().Be(DesktopRunEventKinds.RunFinished);
        evs.Events.Last().ReasonCode.Should().Be("wait_expired");

        // A late /respond after the timer already fired returns WaitExpired cleanly with no duplicate ledger events.
        var late = await bridge.RespondAsync(RespondRequest(paused, wait.WaitId, "approve", answeredBy: AnsweredBy.User), default);
        late.Ok.Should().BeTrue();
        late.Value!.EndedByCell.Should().BeTrue("the timer ended the run");
        late.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.WaitExpired);

        var evsAfter = (await bridge.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, AfterSeq = 0,
        }, default)).Value!;
        evsAfter.Events.Count(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired).Should().Be(1);
        evsAfter.Events.Count(e => e.Kind == DesktopRunEventKinds.RunFinished).Should().Be(1);
    }

    [Test]
    public async Task WaitExpiry_ProducesWaitExpiredTerminalOutcome_OnV2()
    {
        var r = await DriveToAsync("Clean up stale sessions", "merge", labels: new() { "wait-timeout:10" });
        var waitResp = await NextAsync(r, "merge",
            Receipt(ReceiptStatus.Blocked, actionOutcome: ActionOutcome.NeedsApproval, actionKey: "merge"));
        var wait = waitResp.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Advance clock past expiry and attempt to respond → clear terminal WaitExpired halt on v2.
        _clock.Advance(TimeSpan.FromSeconds(15));
        var expired = await RespondAsync(waitResp, wait.WaitId, "approve", answeredBy: AnsweredBy.User);
        expired.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.Code.Should().Be(HaltCode.WaitExpired);

        var evs = await EventsAsync(r.ElsaInstanceId);
        evs.Events.Should().Contain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired);
        evs.Events.Last().Kind.Should().Be(DesktopRunEventKinds.RunFinished);
        evs.Events.Last().ReasonCode.Should().Be("wait_expired");
    }

    [Test]
    public async Task PlanDecision_SupportsReviseAndApprove()
    {
        var start = await StartAsync("Refactor auth middleware", labels: new() { "plan-approval" });
        var waitResp = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        var wait = waitResp.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Kind.Should().Be(HumanWaitKind.PlanDecision);
        wait.ReasonCode.Should().Be("plan_decision_required");
        wait.Options.Select(o => o.Id).Should().Equal("approve", "revise", "abort");

        var revise = await RespondAsync(waitResp, wait.WaitId, "revise", answer: "split middleware cleanly");
        ExpectExecute(revise, "plan").Brief.Should().Contain("split middleware cleanly");

        var wait2 = await NextAsync(revise, "plan", Receipt(ReceiptStatus.Succeeded));
        var w2 = wait2.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var approved = await RespondAsync(wait2, w2.WaitId, "approve", answeredBy: AnsweredBy.Auto);
        ExpectExecute(approved, "implement");
    }

    // ── escalation pause and abort/retry ────────────────────────────────

    [Test]
    public async Task RetryExhaustion_PausesForDecision_AndEscalatesOnAbortOrResumesOnRetry()
    {
        var r = await StartAsync("Tighten the password policy for new accounts");
        for (var i = 0; i < DesktopCyclePolicy.MaxRetriesFor("plan"); i++)
        {
            r = await NextAsync(r, "plan", Receipt(ReceiptStatus.NeedsRevision));
            ExpectExecute(r, "plan");
        }
        r = await NextAsync(r, "plan", Receipt(ReceiptStatus.NeedsRevision));

        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Kind.Should().Be(HumanWaitKind.Escalation);
        wait.ReasonCode.Should().Be("retries_exhausted");
        wait.StageId.Should().Be("plan");
        wait.Options.Select(o => o.Id).Should().Equal("retry", "abort");

        // Retrying resets the stage budget and resumes execution.
        var retried = await RespondAsync(r, wait.WaitId, "retry", answer: "try smaller scope");
        ExpectExecute(retried, "plan").Brief.Should().Contain("try smaller scope");

        // The same result straight after the answer asks again at once (port of tamma-desktop
        // #538), and choosing abort terminates with Escalate(retries_exhausted).
        r = await NextAsync(retried, "plan", Receipt(ReceiptStatus.NeedsRevision));
        var wait2 = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait2.ReasonCode.Should().Be(DesktopCyclePolicy.SameResultAfterAnswer);
        var aborted = await RespondAsync(r, wait2.WaitId, "abort", answeredBy: AnsweredBy.User);
        var escalate = aborted.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Subject.Directive;
        escalate.StageId.Should().Be("plan");
        escalate.ReasonCode.Should().Be("retries_exhausted");
    }

    [Test]
    public async Task BlockedReceipt_PausesForDecision_AndEscalatesOnAbort()
    {
        var r = await StartAsync("Migrate the billing cron to the new scheduler");
        var waitResp = await NextAsync(r, "plan", Receipt(ReceiptStatus.Blocked));
        var wait = waitResp.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.Kind.Should().Be(HumanWaitKind.Escalation);

        var aborted = await RespondAsync(waitResp, wait.WaitId, "abort");
        aborted.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("blocked");
    }

    // ── fan-out / fan-in ────────────────────────────────────────────────

    [Test]
    public async Task FanOut_StartsRealChildInstances_AndFansInBeforeVerify()
    {
        var start = await StartAsync("Split the monolith settings page", labels: new() { "fanout:3" });
        var spawnResponse = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));

        var spawn = spawnResponse.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        spawn.StageId.Should().Be("implement");
        spawn.AwaitAll.Should().BeTrue();
        spawn.Children.Should().HaveCount(3);
        spawn.Children.Select(c => c.WorkflowId).Should().AllBe("desktop-subtask");
        spawn.Children.Select(c => c.Step.StageId).Should().AllBe("implement");
        spawnResponse.ElsaInstanceId.Should().Be(start.ElsaInstanceId);
        spawnResponse.BookmarkToken.Should().NotBe(start.BookmarkToken, "the parent now waits on its fan-in bookmark");

        // The fields a sub_flow adds stay out of the issue cycle's messages.
        using (var wire = JsonDocument.Parse(BrainCellWire.Serialize(spawn)))
        {
            wire.RootElement.EnumerateObject().Select(p => p.Name).Should().Equal("stage_id", "await_all", "children");
            wire.RootElement.GetProperty("children")[0].EnumerateObject().Select(p => p.Name)
                .Should().Equal("elsa_instance_id", "bookmark_token", "workflow_id", "role", "step");
        }
        // Asking again still answers what it did before sub_flow.
        (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = NextRequest(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded)).Caller,
            ElsaInstanceId = spawnResponse.ElsaInstanceId, BookmarkToken = spawnResponse.BookmarkToken, ResumeState = ResumeState.Interrupted,
        }, default))).Error.Should().Be("not_resumable");

        foreach (var child in spawn.Children)
        {
            var cs = await StoredStateAsync(child.ElsaInstanceId);
            cs.SubStatus.Should().Be(WorkflowSubStatus.Suspended);
            cs.ParentWorkflowInstanceId.Should().Be(start.ElsaInstanceId);
        }

        // Fan-in before the children finish is refused.
        var early = await Bridge(b => b.NextStepAsync(NextRequest(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded),
            spawn.Children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList()), default));
        early.StatusCode.Should().Be(409);

        foreach (var child in spawn.Children)
        {
            var c = await NextAsync(ChildEnvelope(child, spawnResponse), "implement", Receipt(ReceiptStatus.Succeeded));
            c.WorkflowVersion.Should().Be(start.WorkflowVersion);
            c.PackVersion.Should().Be(start.PackVersion);
            c = await NextAsync(c, "verify", Verified());
            c.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        }

        var lie = await Bridge(b => b.NextStepAsync(NextRequest(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded),
            spawn.Children.Select((c, i) => new InternalChildResult
            {
                ElsaInstanceId = c.ElsaInstanceId, Outcome = i == 0 ? ChildOutcome.Escalated : ChildOutcome.Completed,
            }).ToList()), default));
        lie.StatusCode.Should().Be(409);
        lie.Error.Should().Be("child_outcome_mismatch");

        var r = await NextAsync(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded),
            spawn.Children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList());
        ExpectExecute(r, "verify");
        r = await NextAsync(r, "verify", Verified());
        r = await NextAsync(r, "sync", Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, "review", Approved());
        r = await NextAsync(r, "accept", Accepted());
        r = await NextAsync(r, "push", Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, "open_pull_request", Receipt(ReceiptStatus.Succeeded));
        r = await NextAsync(r, "merge", Receipt(ReceiptStatus.Succeeded));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task FanIn_WithAnEscalatedChild_PausesTheParentWithTheChildsReason()
    {
        var start = await StartAsync("Add dark mode to every screen", labels: new() { "fanout" });
        var spawnResponse = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        var children = ((InternalCellDecision.SpawnSubWorkflows)spawnResponse.Decision).Body.Children;
        children.Should().HaveCount(DesktopCyclePolicy.DefaultFanOutWidth);

        var outcomes = new List<InternalChildResult>();
        foreach (var child in children.Select((c, i) => (c, i)))
        {
            var env = ChildEnvelope(child.c, spawnResponse);
            InternalCellDirectiveResponse c;
            if (child.i == 0)
            {
                c = await NextAsync(env, "implement", Receipt(ReceiptStatus.Blocked));
                c.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
                outcomes.Add(new() { ElsaInstanceId = child.c.ElsaInstanceId, Outcome = ChildOutcome.Escalated });
            }
            else
            {
                c = await NextAsync(env, "implement", Receipt(ReceiptStatus.Succeeded));
                c = await NextAsync(c, "verify", Verified());
                c.Decision.Should().BeOfType<InternalCellDecision.Complete>();
                outcomes.Add(new() { ElsaInstanceId = child.c.ElsaInstanceId, Outcome = ChildOutcome.Completed });
            }
        }

        // A child that escalated does not end the parent, and the parent does not start the work
        // again on its own: it asks the person, with the reason the cell recorded for the child.
        var r = await NextAsync(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded), outcomes);
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be("child_escalated");
        wait.StageId.Should().Be("implement");
        wait.Question.Should().Contain("blocked");

        // The answer goes on: the parent implements again (it fans out once) with the answer in the brief.
        r = await RespondAsync(r, wait.WaitId, "retry", answer: "use the local fixture instead");
        ExpectExecute(r, "implement").Brief.Should().Contain("use the local fixture instead");
    }

    [Test]
    public async Task FanIn_NamingAForeignChild_IsRefused()
    {
        var start = await StartAsync("Add a CSV importer", labels: new() { "fanout" });
        var spawnResponse = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));
        var children = ((InternalCellDecision.SpawnSubWorkflows)spawnResponse.Decision).Body.Children;

        var other = await StartAsync("An unrelated issue for the same tenant");
        var bad = children.Select(c => new InternalChildResult { ElsaInstanceId = c.ElsaInstanceId, Outcome = ChildOutcome.Completed }).ToList();
        bad[0] = new InternalChildResult { ElsaInstanceId = other.ElsaInstanceId, Outcome = ChildOutcome.Completed };

        var result = await Bridge(b => b.NextStepAsync(NextRequest(spawnResponse, "implement", Receipt(ReceiptStatus.Succeeded), bad), default));
        result.StatusCode.Should().Be(409);
        result.Error.Should().Be("fan_in_mismatch");
    }

    // ── seeding, Studio edit survival, and version pinning ──────────────

    [Test]
    public async Task Seeder_IgnoresStudioEdits_AndRunsStayOnTheSeededVersion()
    {
        // Verify v1 was seeded editable into the DB store.
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var v1 = await store.FindLastVersionAsync(new WorkflowDefinitionFilter { DefinitionId = DesktopCyclePolicy.RootWorkflowId }, CancellationToken.None);
            v1.Should().NotBeNull();
            v1!.Version.Should().Be(1);
            v1.IsReadonly.Should().BeFalse("must be editable in Elsa Studio");
            v1.MaterializerName.Should().Be(JsonWorkflowMaterializer.MaterializerName);
        }

        // Unchanged restart is an idempotent no-op.
        await SampleFlowCell.SeedAsync(_provider);
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var stillV1 = await store.FindLastVersionAsync(new WorkflowDefinitionFilter { DefinitionId = DesktopCyclePolicy.RootWorkflowId }, CancellationToken.None);
            stillV1!.Version.Should().Be(1);
        }

        // Start an in-flight run on v1.
        var inFlightV1 = await StartAsync("In-flight run started on v1");
        inFlightV1.WorkflowVersion.Should().Be("desktop-issue-cycle@1");

        // Simulate an Elsa Studio edit saved & published as v2 (StringData changes, seed hash unchanged).
        using (var scope = _provider.CreateScope())
        {
            var publisher = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionPublisher>();
            var draft = await publisher.GetDraftAsync(DesktopCyclePolicy.RootWorkflowId, VersionOptions.Latest);
            draft.Should().NotBeNull();
            draft!.Description = "Edited in Elsa Studio";
            draft.StringData = draft.StringData!.Replace("\"Sample\"", "\"Sample (Studio)\"");
            var published = await publisher.PublishAsync(draft);
            published.Succeeded.Should().BeTrue();
            draft.Version.Should().Be(2);
        }

        // A restart keeps the edit in the database and seeds nothing new: the flow's own row is still there.
        await SampleFlowCell.SeedAsync(_provider);
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var latest = await store.FindLastVersionAsync(new WorkflowDefinitionFilter { DefinitionId = DesktopCyclePolicy.RootWorkflowId }, CancellationToken.None);
            latest!.Version.Should().Be(2);
            latest.Description.Should().Be("Edited in Elsa Studio");
            latest.StringData.Should().Contain("Sample (Studio)");
        }

        // A new run starts on the row seeded from the flow, never on the published edit.
        (await StartAsync("New run after the Studio edit")).WorkflowVersion.Should().Be("desktop-issue-cycle@1");

        var advancedV1 = await NextAsync(inFlightV1, "plan", Receipt(ReceiptStatus.Succeeded));
        advancedV1.WorkflowVersion.Should().Be("desktop-issue-cycle@1", "in-flight runs must stay pinned to v1");
    }

    [Test]
    public async Task Seeder_TakesOverExistingClrDefinition_WithEditableJsonVersion()
    {
        // Simulate an upgraded #587 database where desktop-issue-cycle was persisted by Elsa's
        // ClrWorkflowsProvider (MaterializerName="CLR", IsReadonly=true, no Tamma:SeedHash).
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            await store.DeleteAsync(new WorkflowDefinitionFilter { DefinitionId = DesktopCyclePolicy.RootWorkflowId });

            await store.SaveAsync(new Elsa.Workflows.Management.Entities.WorkflowDefinition
            {
                Id = Guid.NewGuid().ToString("N"),
                DefinitionId = DesktopCyclePolicy.RootWorkflowId,
                Name = "Desktop Issue Cycle",
                Version = 2,
                IsLatest = true,
                IsPublished = true,
                IsReadonly = true,
                MaterializerName = ClrWorkflowMaterializer.MaterializerName,
                ProviderName = "ClrWorkflowsProvider",
                CreatedAt = DateTimeOffset.UtcNow,
            });
        }

        // Running WorkflowSeeder must supersede the CLR row with an editable Json v3 row.
        await SampleFlowCell.SeedAsync(_provider);

        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowDefinitionStore>();
            var latest = await store.FindLastVersionAsync(
                new WorkflowDefinitionFilter { DefinitionId = DesktopCyclePolicy.RootWorkflowId },
                CancellationToken.None);
            latest.Should().NotBeNull();
            latest!.Version.Should().Be(3, "takeover publishes v+1 above the existing CLR version");
            latest.MaterializerName.Should().Be(JsonWorkflowMaterializer.MaterializerName);
            latest.ProviderName.Should().BeNull();
            latest.IsReadonly.Should().BeFalse();
            latest.IsPublished.Should().BeTrue();
            latest.CustomProperties.Should().ContainKey(WorkflowSeeder.SeedHashPropertyKey);
        }

        // Starting a run executes cleanly on the new editable Json v3 definition.
        var started = await StartAsync("Run after CLR-to-JSON upgrade");
        started.WorkflowVersion.Should().Be("desktop-issue-cycle@3");
        ExpectExecute(started, "plan");
    }

    [Test]
    public async Task Seeder_DoesNotMarkReady_WhenSeedingFails()
    {
        // Build a minimal container missing IWorkflowDefinitionStore so seeding fails.
        var services = new ServiceCollection();
        services.AddLogging();
        await using var brokenProvider = services.BuildServiceProvider();

        var readiness = new WorkflowSeedReadiness();
        var seeder = new WorkflowSeeder(
            brokenProvider.GetRequiredService<IServiceScopeFactory>(),
            new ConfigurationBuilder().Build(),
            NullLogger<WorkflowSeeder>.Instance,
            new BrainCellOptions { Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1", Key = new byte[32] },
            readiness);

        await seeder.RunSeedLoopAsync(maxAttempts: 2, retryDelay: TimeSpan.FromMilliseconds(5), CancellationToken.None);
        readiness.IsReady.Should().BeFalse("readiness must stay 503 when seeding fails");
        readiness.HasFailed.Should().BeTrue();
    }

    // ── refusals & seat isolation ───────────────────────────────────────

    [Test]
    public async Task UnsupportedDesktopRoot_Is422()
    {
        (await Bridge(b => b.StartAsync(StartRequest("x", workflowId: "no-such-workflow"), default))).StatusCode.Should().Be(422);
        (await Bridge(b => b.StartAsync(StartRequest("x", workflowId: "desktop-subtask"), default))).StatusCode.Should().Be(422);
    }

    [Test]
    public async Task AnotherTenantsOrSeatsInstance_Is404_AndStaleTokensAre409()
    {
        var start = await StartAsync("Cache the dashboard query");

        var foreignTenant = await Bridge(b => b.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded), tenant: "tenant-b"), default));
        foreignTenant.StatusCode.Should().Be(404, "another tenant must not learn the instance exists");

        // Another seat in the SAME tenant cannot read events or advance the run.
        var foreignSeatEvents = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-1", Caller = Caller(Tenant, seat: "seat-other"), ElsaInstanceId = start.ElsaInstanceId, AfterSeq = 0,
        }, default));
        foreignSeatEvents.StatusCode.Should().Be(404, "run events must be restricted to the owning seat");

        var unknown = await Bridge(b => b.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded), instanceId: "nope"), default));
        unknown.StatusCode.Should().Be(404);

        var wrongStage = await Bridge(b => b.NextStepAsync(NextRequest(start, "implement", Receipt(ReceiptStatus.Succeeded)), default));
        wrongStage.StatusCode.Should().Be(409);

        var advanced = await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded));

        var replay = await Bridge(b => b.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded)), default));
        replay.StatusCode.Should().Be(409);
        replay.Error.Should().Be("stale_bookmark");
        ExpectExecute(advanced, "implement");

        var children = await Bridge(b => b.NextStepAsync(NextRequest(advanced, "implement", Receipt(ReceiptStatus.Succeeded),
            new() { new InternalChildResult { ElsaInstanceId = "c", Outcome = ChildOutcome.Completed } }), default));
        children.StatusCode.Should().Be(400, "children are only valid at fan-in");
    }

    [Test]
    public async Task ConcurrentDuplicateDeliveries_AdvanceExactlyOnce()
    {
        var start = await StartAsync("Paginate the audit log");
        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ =>
            Bridge(b => b.NextStepAsync(NextRequest(start, "plan", Receipt(ReceiptStatus.Succeeded)), default))));

        results.Count(r => r.Ok).Should().Be(1);
        results.Where(r => !r.Ok).Should().OnlyContain(r => r.StatusCode == 409);
    }

    [Test]
    public async Task ReplayedStart_ReturnsTheSameInstance_AndNeverCreatesASecond()
    {
        var request = StartRequest("Paginate the audit log");
        var results = await Task.WhenAll(Enumerable.Range(0, 3).Select(_ =>
            Bridge(b => b.StartAsync(request, default))));

        results.Should().OnlyContain(r => r.Ok);
        results.Select(r => r.Value!.ElsaInstanceId).Distinct().Should().ContainSingle();
        results.Select(r => r.Value!.BookmarkToken).Distinct().Should().ContainSingle();

        var advanced = await Bridge(b => b.NextStepAsync(NextRequest(results[0].Value!, "plan", Receipt(ReceiptStatus.Succeeded)), default));
        var replay = await Bridge(b => b.StartAsync(request, default));
        replay.Value!.ElsaInstanceId.Should().Be(advanced.Value!.ElsaInstanceId);
        replay.Value.BookmarkToken.Should().Be(advanced.Value.BookmarkToken);

        (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = request.RunId, Caller = Caller("tenant-b"), WorkflowId = request.WorkflowId, Issue = request.Issue,
        }, default))).Value!.ElsaInstanceId.Should().NotBe(advanced.Value.ElsaInstanceId, "run ids are tenant-scoped");
    }

    /// <summary>A success whose fixed words say otherwise is none here either.</summary>
    [TestCase(null, GateVerdict.Pass, true)]
    [TestCase("git_action.no_remote", GateVerdict.Pass, true)]
    [TestCase("It is in step.failed form.", GateVerdict.Pass, true)]
    [TestCase("step.failed", GateVerdict.Revise, false)]
    [TestCase("sub_flow.a_new_word", GateVerdict.Revise, false)]
    public async Task An_evaluation_judges_the_receipt_as_it_counts(string? notes, GateVerdict verdict, bool proceeds)
    {
        var start = await StartAsync("Add a CSV export to the reports page");
        var judged = await Bridge(b => b.EvaluateAsync(new InternalCellEvaluateRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
            Kind = EvaluateKind.Gate, Autonomy = AutonomyLevel.Guided, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Notes = notes },
        }, default));
        (judged.Value!.Verdict, judged.Value.ProceedAutonomously).Should().Be((verdict, proceeds));
    }

    [Test]
    public async Task EvaluateAndOrc_RequireTheLiveToken_AndAnswerFromTheCurrentStep()
    {
        var start = await StartAsync("Add a CSV export to the reports page",
            summary: "Users must be able to download the report as CSV. Expected: a button on the page that downloads all rows.");

        var eval = await Bridge(b => b.EvaluateAsync(new InternalCellEvaluateRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
            Kind = EvaluateKind.Ambiguity, Autonomy = AutonomyLevel.Autonomous,
        }, default));
        eval.Value!.Verdict.Should().Be(GateVerdict.Pass);
        eval.Value.ProtocolVersion.Should().Be("v1");

        var orc = await Bridge(b => b.OrcDecideAsync(new InternalCellOrcRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
            Providers = new() { Offer("anthropic", ModelTier.Frontier) },
        }, default));
        orc.Value!.StageId.Should().Be("plan");
        orc.Value.Role.Should().Be(BrainRole.Planner);
        orc.Value.Selection!.Provider.Should().Be("anthropic");

        var stale = await Bridge(b => b.OrcDecideAsync(new InternalCellOrcRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = "bogus",
        }, default));
        stale.StatusCode.Should().Be(409);

        var noReceipt = await Bridge(b => b.EvaluateAsync(new InternalCellEvaluateRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
            Kind = EvaluateKind.Gate, Autonomy = AutonomyLevel.Guided,
        }, default));
        noReceipt.StatusCode.Should().Be(400);
    }

    // ── Protocol v3 (D14-1) ─────────────────────────────────────────────

    private static InternalCellFireTriggerRequest FireRequest(
        TriggerKind trigger, string clientRequestId = "req-1", PullFacts? pull = null) => new()
    {
        Caller = Caller(),
        Trigger = trigger,
        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-1", Origin = RunOrigin.Chat },
        ClientRequestId = clientRequestId,
        PullFacts = pull,
        Capabilities = [BrainCellCapabilities.FullV3],
        ProtocolVersion = "v3",
    };

    [Test]
    public async Task FireTrigger_rejects_bad_requests_with_400_before_anything_else()
    {
        (await Bridge(b => b.FireTriggerAsync(FireRequest(TriggerKind.ProjectOpened, clientRequestId: " "), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 400, Error = "invalid_client_request_id" });
        (await Bridge(b => b.FireTriggerAsync(FireRequest(TriggerKind.RepoPulled), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 400, Error = "pull_facts_required" });
        var pull = new PullFacts
        {
            Source = PullSource.LivePull, CommitsReceived = 1, FilesChanged = 1, IgnoreFilesChanged = true,
            HygieneRelevantFilesChanged = false, TrackedFilesAdded = false, HygieneSeq = 1,
        };
        (await Bridge(b => b.FireTriggerAsync(FireRequest(TriggerKind.ProjectOpened, pull: pull), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 400, Error = "pull_facts_forbidden" });
    }

    [Test]
    public async Task V3_routes_are_off_unless_full_v3_is_enabled()
    {
        (await Bridge(b => b.FireTriggerAsync(FireRequest(TriggerKind.ProjectOpened), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 422, Error = "full_v3_disabled" });
        (await Bridge(b => b.PendingTriggersAsync(new InternalCellPendingTriggersRequest
            {
                Caller = Caller(), DeviceId = "dev-1", ProjectIds = ["prj-1"],
            }, default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 422, Error = "full_v3_disabled" });
    }

    private void FullV3Gate(bool on) => _provider.GetRequiredService<BrainCellOptions>().EnableFullV3 = on;

    private static InternalCellStartRequest V3Start(string workflowId = DesktopTriagePolicy.WorkflowId, bool fullV3 = true)
    {
        var r = StartRequest("Fix the login button", workflowId: workflowId, protocolVersion: "v3");
        var caps = r.Capabilities?.ToList() ?? new List<string>();
        if (fullV3) caps.Add(BrainCellCapabilities.FullV3);
        return new InternalCellStartRequest
        {
            RunId = r.RunId, Caller = r.Caller, WorkflowId = r.WorkflowId, Issue = r.Issue,
            ProtocolVersion = r.ProtocolVersion, Capabilities = caps,
            RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "th-1", Origin = RunOrigin.Chat },
        };
    }

    private async Task<(InternalCellDirectiveResponse Start, string StoredVersion, string? FullV3)> StartStoredAsync(InternalCellStartRequest request)
    {
        var start = await Bridge(b => b.StartAsync(request, default));
        start.Ok.Should().BeTrue($"start failed: {start.StatusCode} {start.Error}");
        var state = await StoredStateAsync(start.Value!.ElsaInstanceId);
        state.Properties.TryGetValue(ElsaBrainCellBridgeService.PropFullV3, out var full);
        return (start.Value!, state.Properties[ElsaBrainCellBridgeService.PropProtocolVersion].ToString()!, full?.ToString());
    }

    /// <summary>D14-1 AC5: with EnableFullV3 off a v3 request runs and is stored as v2, so no v3 behaviour applies.</summary>
    [Test]
    public async Task Start_with_v3_and_the_gate_off_runs_as_v2()
    {
        FullV3Gate(false);
        var (start, version, full) = await StartStoredAsync(V3Start());
        version.Should().Be("v2");
        full.Should().BeNullOrEmpty();
        // Triage keeps the v2 roles: the context scan is a planner step, not a developer one.
        start = await NextAsync(start, DesktopTriagePolicy.Mark, Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(start, DesktopTriagePolicy.Context).Role.Should().Be(BrainRole.Planner);
    }

    [Test]
    public async Task Start_with_v3_but_without_full_v3_runs_as_v2_even_with_the_gate_on()
    {
        FullV3Gate(true);
        var (_, version, full) = await StartStoredAsync(V3Start(fullV3: false));
        version.Should().Be("v2");
        full.Should().BeNullOrEmpty();
    }

    [Test]
    public async Task Start_with_v3_full_v3_and_the_gate_on_is_v3()
    {
        FullV3Gate(true);
        var (start, version, full) = await StartStoredAsync(V3Start());
        version.Should().Be("v3");
        full.Should().Be("true");
        start = await NextAsync(start, DesktopTriagePolicy.Mark, Receipt(ReceiptStatus.Succeeded));
        ExpectExecute(start, DesktopTriagePolicy.Context).Role.Should().Be(BrainRole.Developer);
    }

    /// <summary>D15-2 / D15-2b: end-to-end v3 desktop-triage 3-1 majority approve emits exact Brain-supplied labels on labels.write.</summary>
    [Test]
    public async Task V3_desktop_triage_three_to_one_approve_supplies_exact_labels_on_labels_write()
    {
        FullV3Gate(true);
        var (r, version, _) = await StartStoredAsync(V3Start());
        version.Should().Be("v3");

        var markStep = ExpectExecute(r, DesktopTriagePolicy.Mark);
        markStep.Role.Should().Be(BrainRole.Orchestrator);
        markStep.Labels.Should().BeNull();

        r = await NextAsync(r, DesktopTriagePolicy.Mark, new StepReceipt { Status = ReceiptStatus.Succeeded });
        ExpectExecute(r, DesktopTriagePolicy.Context).Role.Should().Be(BrainRole.Developer);
        r = await NextAsync(r, DesktopTriagePolicy.Context, new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer });
        ExpectExecute(r, DesktopTriagePolicy.Score).Role.Should().Be(BrainRole.ProductOwner);
        r = await NextAsync(r, DesktopTriagePolicy.Score, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ExecutedRole = BrainRole.ProductOwner,
            Triage = new TriageReceipt { Clarity = "clear" },
        });
        ExpectExecute(r, DesktopTriagePolicy.Criteria).Role.Should().Be(BrainRole.ProductOwner);
        r = await NextAsync(r, DesktopTriagePolicy.Criteria, new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.ProductOwner });
        ExpectExecute(r, DesktopTriagePolicy.Draft).Role.Should().Be(BrainRole.ProductOwner);
        r = await NextAsync(r, DesktopTriagePolicy.Draft, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            ExecutedRole = BrainRole.ProductOwner,
            Triage = new TriageReceipt { Kind = "backend-bug", Priority = "p1", Automation = "auto", Split = false },
        });

        // 4 specialist review seats: 3 approve + 1 reject (tester rejects) → 3-1 majority approve.
        var devReview = ExpectExecute(r, "decision.review.developer");
        devReview.Role.Should().Be(BrainRole.Developer);
        devReview.ReviewVote.Should().BeTrue();
        devReview.OutputSchema.Should().Be(DesktopTriagePolicy.ReviewVoteOutputSchema);
        r = await NextAsync(r, "decision.review.developer", new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true, ExecutedRole = BrainRole.Developer });

        var testerReview = ExpectExecute(r, "decision.review.tester");
        testerReview.Role.Should().Be(BrainRole.Tester);
        r = await NextAsync(r, "decision.review.tester", new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = false, ExecutedRole = BrainRole.Tester });

        var pentesterReview = ExpectExecute(r, DesktopTriagePolicy.PentesterReviewStage);
        pentesterReview.Role.Should().Be(BrainRole.Pentester);
        r = await NextAsync(r, DesktopTriagePolicy.PentesterReviewStage, new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true, ExecutedRole = BrainRole.Pentester });

        var devopsReview = ExpectExecute(r, "decision.review.devops");
        devopsReview.Role.Should().Be(BrainRole.Devops);
        r = await NextAsync(r, "decision.review.devops", new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true, ExecutedRole = BrainRole.Devops });

        // Brain supplies exact final tamma: labels on labels.write (never tamma:error on a 3-1 vote).
        var writeLabels = ExpectExecute(r, DesktopTriagePolicy.WriteLabels);
        writeLabels.Role.Should().Be(BrainRole.Orchestrator);
        writeLabels.ExactCalls.Should().BeEmpty();
        writeLabels.Labels.Should().Equal("tamma:backend-bug", "tamma:p1", "tamma:auto");
        BrainCellWire.Serialize(r).Should().Contain("\"labels\":[\"tamma:backend-bug\",\"tamma:p1\",\"tamma:auto\"]");

        r = await NextAsync(r, DesktopTriagePolicy.WriteLabels, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var unmark = ExpectExecute(r, DesktopTriagePolicy.Unmark);
        unmark.Labels.Should().BeNull();
        r = await NextAsync(r, DesktopTriagePolicy.Unmark, new StepReceipt { Status = ReceiptStatus.Succeeded });
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [Test]
    public async Task Start_with_v3_on_the_general_cycle_and_the_gate_off_is_not_downgraded_to_v1()
    {
        FullV3Gate(false);
        var (start, version, _) = await StartStoredAsync(V3Start(DesktopCyclePolicy.RootWorkflowId));
        version.Should().Be("v2");
        start.Decision.Should().BeOfType<InternalCellDecision.Execute>();
        start.WorkflowId.Should().Be(DesktopCyclePolicy.RootWorkflowId);
    }

    private static InternalCellInterveneRequest Intervene(
        InternalCellDirectiveResponse run, string tenant = Tenant, string? bookmark = null, string? clientRequestId = "iv-1") => new()
    {
        RunId = "run-1",
        Caller = Caller(tenant),
        ElsaInstanceId = run.ElsaInstanceId,
        BookmarkToken = bookmark ?? run.BookmarkToken!,
        Kind = InterventionKind.SkipStep,
        Instruction = "skip this one",
        ClientRequestId = clientRequestId,
    };

    [Test]
    public async Task Intervene_is_refused_while_the_gate_is_off()
    {
        FullV3Gate(true);
        var (start, _, _) = await StartStoredAsync(V3Start());
        FullV3Gate(false);
        (await Bridge(b => b.InterveneAsync(Intervene(start), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 422, Error = "full_v3_disabled" });
    }

    [Test]
    public async Task Intervene_needs_a_v3_run()
    {
        FullV3Gate(true);
        var (start, _, _) = await StartStoredAsync(V3Start(fullV3: false));
        (await Bridge(b => b.InterveneAsync(Intervene(start), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 422, Error = "protocol_v3_required" });
    }

    [Test]
    public async Task Intervene_needs_the_run_to_hold_full_v3()
    {
        FullV3Gate(true);
        var (start, _, _) = await StartStoredAsync(V3Start());
        // A run stored as v3 without the full_v3 mark (as an older cell could have left it).
        using (var scope = _provider.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(start.ElsaInstanceId);
            var state = await client.ExportStateAsync();
            state.Properties.Remove(ElsaBrainCellBridgeService.PropFullV3);
            await client.ImportStateAsync(state);
        }
        (await Bridge(b => b.InterveneAsync(Intervene(start), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 422, Error = "full_v3_capability_required" });
    }

    [Test]
    public async Task Intervene_refuses_a_stale_bookmark_and_another_tenant()
    {
        FullV3Gate(true);
        var (start, _, _) = await StartStoredAsync(V3Start());
        (await Bridge(b => b.InterveneAsync(Intervene(start, bookmark: "bm-stale"), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 409, Error = "stale_bookmark" });
        var foreign = await Bridge(b => b.InterveneAsync(Intervene(start, tenant: "tenant-b"), default));
        foreign.StatusCode.Should().Be(404, "another tenant must not learn the instance exists");
    }

    [Test]
    public async Task Intervene_refuses_a_client_request_id_with_a_control_character()
        => (await Bridge(b => b.InterveneAsync(Intervene(new InternalCellDirectiveResponse
            {
                ElsaInstanceId = "i-1", BookmarkToken = "bm-1", WorkflowVersion = "1", PackVersion = "p",
                Decision = new InternalCellDecision.Complete(),
            }, clientRequestId: "iv\n1"), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 400, Error = "invalid_client_request_id" });

    /// <summary>
    /// No intervention has an effect yet: a valid request is answered 422 not_implemented and
    /// writes nothing, so a retry with the same client_request_id gets the same answer and no
    /// duplicate intervention.applied / step.skipped events.
    /// </summary>
    [Test]
    public async Task Intervene_is_not_implemented_yet_writes_no_events_and_retries_the_same()
    {
        FullV3Gate(true);
        var (start, _, _) = await StartStoredAsync(V3Start());
        var before = await StoredStateAsync(start.ElsaInstanceId);
        before.Properties.TryGetValue(DesktopStepMailbox.EventsProperty, out var eventsBefore);
        for (var i = 0; i < 2; i++)
        {
            (await Bridge(b => b.InterveneAsync(Intervene(start), default)))
                .Should().BeEquivalentTo(new { Ok = false, StatusCode = 422, Error = "not_implemented" });
        }
        var after = await StoredStateAsync(start.ElsaInstanceId);
        after.Properties.TryGetValue(DesktopStepMailbox.EventsProperty, out var eventsAfter);
        (eventsAfter?.ToString()).Should().Be(eventsBefore?.ToString());
        (eventsAfter?.ToString() ?? string.Empty).Should().NotContain("intervention.applied").And.NotContain("step.skipped");
        // The run is untouched: the pending step still takes its receipt.
        ExpectExecute(await NextAsync(start, DesktopTriagePolicy.Mark, Receipt(ReceiptStatus.Succeeded)), DesktopTriagePolicy.Context);
    }

    [Test]
    public async Task FireTrigger_needs_the_full_v3_capability_when_the_gate_is_on()
    {
        FullV3Gate(true);
        var noCapability = FireRequest(TriggerKind.ProjectOpened);
        noCapability = new InternalCellFireTriggerRequest
        {
            Caller = noCapability.Caller, Trigger = noCapability.Trigger, RunContext = noCapability.RunContext,
            ClientRequestId = noCapability.ClientRequestId, Capabilities = [], ProtocolVersion = "v3",
        };
        (await Bridge(b => b.FireTriggerAsync(noCapability, default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 422, Error = "full_v3_capability_required" });
        var fired = await Bridge(b => b.FireTriggerAsync(FireRequest(TriggerKind.ProjectOpened), default));
        fired.Ok.Should().BeTrue(fired.Error);
        fired.Value.Should().BeOfType<InternalCellTriggerDecision.NoOp>();
        (await Bridge(b => b.FireTriggerAsync(FireRequest(TriggerKind.ProjectOpened, clientRequestId: "req\u00071"), default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 400, Error = "invalid_client_request_id" });
    }

    [Test]
    public async Task PendingTriggers_answers_when_the_gate_is_on_and_caps_project_ids()
    {
        FullV3Gate(true);
        var ok = await Bridge(b => b.PendingTriggersAsync(new InternalCellPendingTriggersRequest
        {
            Caller = Caller(), DeviceId = "dev-1", ProjectIds = Enumerable.Range(0, BrainCellValidation.MaxProjectIds).Select(i => $"prj-{i}").ToList(),
        }, default));
        ok.Ok.Should().BeTrue(ok.Error);
        ok.Value!.ProtocolVersion.Should().Be("v3");
        ok.Value.Due.Should().BeEmpty();
        (await Bridge(b => b.PendingTriggersAsync(new InternalCellPendingTriggersRequest
            {
                Caller = Caller(), DeviceId = "dev-1",
                ProjectIds = Enumerable.Range(0, BrainCellValidation.MaxProjectIds + 1).Select(i => $"prj-{i}").ToList(),
            }, default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 400 });
    }

    [Test]
    public async Task Start_rejects_an_autonomy_dial_over_100()
    {
        var request = StartRequest("Fix the login button");
        var bad = new InternalCellStartRequest
        {
            RunId = request.RunId, Caller = request.Caller, WorkflowId = request.WorkflowId, Issue = request.Issue,
            ProtocolVersion = request.ProtocolVersion, Capabilities = request.Capabilities,
            ClientFacts = new ClientStartFacts { AutonomyDial = 101 },
        };
        (await Bridge(b => b.StartAsync(bad, default)))
            .Should().BeEquivalentTo(new { Ok = false, StatusCode = 400, Error = "invalid_autonomy_dial" });
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(
        string title, List<string>? labels = null, string? summary = null, string protocolVersion = "v2", bool acceptance = true)
    {
        var result = await Bridge(b => b.StartAsync(StartRequest(title, labels, summary, protocolVersion: protocolVersion, acceptance: acceptance), default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> NextAsync(
        InternalCellDirectiveResponse current, string stage, StepReceipt receipt, List<InternalChildResult>? children = null)
    {
        var result = await Bridge(b => b.NextStepAsync(NextRequest(current, stage, receipt, children), default));
        result.Ok.Should().BeTrue($"next-step at '{stage}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> RespondAsync(
        InternalCellDirectiveResponse current, string waitId, string choice, string? answer = null, AnsweredBy? answeredBy = null)
    {
        var result = await Bridge(b => b.RespondAsync(RespondRequest(current, waitId, choice, answer, answeredBy), default));
        result.Ok.Should().BeTrue($"respond at '{waitId}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<RunEventsResponse> EventsAsync(string instanceId, uint afterSeq = 0)
    {
        var result = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = instanceId, AfterSeq = afterSeq,
        }, default));
        result.Ok.Should().BeTrue($"events failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> DriveToAsync(string title, string stage, List<string>? labels = null)
    {
        var r = await StartAsync(title, labels);
        foreach (var s in new[] { "plan", "implement", "verify", "sync", "review", "accept", "push", "open_pull_request", "merge" })
        {
            if (s == stage) return r;
            r = await NextAsync(r, s, s switch
            {
                "verify" => Verified(),
                "review" => Approved(),
                "accept" => Accepted(),
                _ => Receipt(ReceiptStatus.Succeeded),
            });
        }
        return r;
    }

    private async Task<Elsa.Workflows.State.WorkflowState> StoredStateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        return await client.ExportStateAsync();
    }

    private static InternalStep ExpectExecute(InternalCellDirectiveResponse r, string stage)
    {
        var step = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    private static InternalCellDirectiveResponse ChildEnvelope(InternalChildSpawn child, InternalCellDirectiveResponse parent) => new()
    {
        ElsaInstanceId = child.ElsaInstanceId,
        BookmarkToken = child.BookmarkToken,
        WorkflowVersion = parent.WorkflowVersion,
        PackVersion = parent.PackVersion,
        Decision = new InternalCellDecision.Execute(child.Step),
    };

    private static InternalCaller Caller(string tenant = Tenant, string seat = Seat)
        => new() { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest StartRequest(
        string title, List<string>? labels = null, string? summary = null,
        string workflowId = DesktopCyclePolicy.RootWorkflowId, string? protocolVersion = "v2", bool acceptance = true) => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = title, Summary = summary ?? string.Empty, Labels = ChoreUnlessKind(labels), Language = "csharp" },
        ProtocolVersion = protocolVersion,
        // Most tests drive a client that runs accept itself; the skip has its own test.
        Capabilities = acceptance ? new List<string> { BrainCellCapabilities.Acceptance } : null,
    };

    /// <summary>
    /// These tests cover the general cycle with its single implement step, so the task is a chore
    /// unless a test names a kind. Code tasks delegate to desktop-coding (DesktopCodingBridgeTests).
    /// </summary>
    private static List<string> ChoreUnlessKind(List<string>? labels)
    {
        var list = labels?.ToList() ?? new();
        if (!list.Any(l => l.StartsWith("tamma:", StringComparison.Ordinal))) list.Add("tamma:chore");
        return list;
    }

    private static InternalCellNextStepRequest NextRequest(
        InternalCellDirectiveResponse current, string stage, StepReceipt receipt,
        List<InternalChildResult>? children = null, string tenant = Tenant, string? instanceId = null)
        => new()
        {
            RunId = "run-1",
            Caller = Caller(tenant),
            ElsaInstanceId = instanceId ?? current.ElsaInstanceId,
            BookmarkToken = current.BookmarkToken,
            StepSeq = 1,
            StageId = stage,
            Receipt = receipt,
            Children = children,
        };

    private static InternalCellRespondRequest RespondRequest(
        InternalCellDirectiveResponse current, string waitId, string choice,
        string? answer = null, AnsweredBy? answeredBy = null)
        => new()
        {
            RunId = "run-1",
            Caller = Caller(),
            ElsaInstanceId = current.ElsaInstanceId,
            BookmarkToken = current.BookmarkToken,
            WaitId = waitId,
            Choice = choice,
            Answer = answer,
            AnsweredBy = answeredBy,
        };

    private static StepReceipt Receipt(
        ReceiptStatus status, bool? testsPassed = null, bool? reviewApproved = null, string? notes = null, bool? lintPassed = null,
        ActionOutcome? actionOutcome = null, string? actionKey = null, AcceptanceCounts? acceptance = null, bool? changed = null) => new()
    {
        Status = status,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('a', 64), ByteLen = 10, Summary = "s" } },
        TestsPassed = testsPassed,
        LintPassed = lintPassed,
        ReviewApproved = reviewApproved,
        Notes = notes,
        ActionOutcome = actionOutcome,
        ActionKey = actionKey,
        Acceptance = acceptance,
        Changed = changed,
    };

    /// <summary>An accept-stage receipt with every criterion met.</summary>
    /// <summary>What the Desktop client's verify gate sends when the tests and the linter pass.</summary>
    private static StepReceipt Verified() => Receipt(ReceiptStatus.Succeeded, testsPassed: true, lintPassed: true);

    /// <summary>What the Desktop client's reviewer turn sends when it approves.</summary>
    private static StepReceipt Approved() => Receipt(ReceiptStatus.Succeeded, reviewApproved: true);

    private static StepReceipt Accepted()
        => Receipt(ReceiptStatus.Succeeded, acceptance: new AcceptanceCounts { Criteria = 2, Met = 2, Unmet = 0, Untested = 0 });

    private static ProviderOffer Offer(string provider, ModelTier tier)
        => new() { Provider = provider, Models = new() { new ModelOffer { ModelId = provider + "-" + tier, Tier = tier } } };

    private sealed class MutableClock(DateTimeOffset start) : TimeProvider
    {
        private DateTimeOffset _now = start;
        public override DateTimeOffset GetUtcNow() => _now;
        public void Advance(TimeSpan delta) => _now = _now.Add(delta);
    }

    /// <summary>
    /// Cross-caller <see cref="Medallion.Threading.IDistributedLockProvider"/> for unit-testing
    /// two independent cell runtimes racing on the same workflow instance id.
    /// </summary>
    private sealed class InMemoryCrossCallerLockProvider : Medallion.Threading.IDistributedLockProvider
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> _gates = new(StringComparer.Ordinal);

        public Medallion.Threading.IDistributedLock CreateLock(string name)
            => new GateLock(name, _gates.GetOrAdd(name, _ => new SemaphoreSlim(1, 1)));

        private sealed class GateLock(string name, SemaphoreSlim gate) : Medallion.Threading.IDistributedLock
        {
            public string Name => name;

            public Medallion.Threading.IDistributedSynchronizationHandle? TryAcquire(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => gate.Wait(timeout, cancellationToken) ? new Handle(gate) : null;

            public Medallion.Threading.IDistributedSynchronizationHandle Acquire(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => TryAcquire(timeout ?? Timeout.InfiniteTimeSpan, cancellationToken) ?? throw new TimeoutException();

            public async ValueTask<Medallion.Threading.IDistributedSynchronizationHandle?> TryAcquireAsync(TimeSpan timeout = default, CancellationToken cancellationToken = default)
                => await gate.WaitAsync(timeout, cancellationToken).ConfigureAwait(false) ? new Handle(gate) : null;

            public async ValueTask<Medallion.Threading.IDistributedSynchronizationHandle> AcquireAsync(TimeSpan? timeout = null, CancellationToken cancellationToken = default)
                => await TryAcquireAsync(timeout ?? Timeout.InfiniteTimeSpan, cancellationToken).ConfigureAwait(false) ?? throw new TimeoutException();
        }

        private sealed class Handle(SemaphoreSlim gate) : Medallion.Threading.IDistributedSynchronizationHandle
        {
            private int _disposed;
            public CancellationToken HandleLostToken => CancellationToken.None;
            public void Dispose() { if (Interlocked.Exchange(ref _disposed, 1) == 0) gate.Release(); }
            public ValueTask DisposeAsync() { Dispose(); return ValueTask.CompletedTask; }
        }
    }

    [Test]
    public async Task A_workflow_without_reasons_or_calls_takes_neither_and_stores_no_text_of_them()
    {
        var start = await StartAsync("Closed codes only");
        async Task RefusedAsync(string code, StepReceipt receipt)
        {
            var res = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run", Caller = Caller(), ElsaInstanceId = start.ElsaInstanceId, BookmarkToken = start.BookmarkToken,
                StepSeq = 1, StageId = "plan", Receipt = receipt,
            }, default));
            (res.StatusCode, res.Error).Should().Be((400, code));
        }
        foreach (var reason in new[] { "private free text", "fill_too_long", "" })
            await RefusedAsync("invalid_reason_code", new StepReceipt { Status = ReceiptStatus.Succeeded, ReasonCode = reason });
        await RefusedAsync("unexpected_calls", new StepReceipt { Status = ReceiptStatus.Succeeded, Calls = new() { new StepReceiptCall { Id = "private free text", Status = "done" } } });
        await RefusedAsync("unexpected_calls", new StepReceipt { Status = ReceiptStatus.Succeeded, Calls = new() });
        System.Text.Json.JsonSerializer.Serialize((await StoredStateAsync(start.ElsaInstanceId)).Properties).Should().NotContain("private free text");
        ExpectExecute(await NextAsync(start, "plan", Receipt(ReceiptStatus.Succeeded)), "implement");
    }

    /// <summary>Everything the cell puts out besides its answers: log lines, metric names and tags, traces.</summary>
    private sealed class OutputCapture : ILoggerProvider, ILogger
    {
        private readonly System.Collections.Concurrent.ConcurrentQueue<string> _seen = new();
        private readonly System.Diagnostics.Metrics.MeterListener _meters = new();
        private readonly System.Diagnostics.ActivityListener _traces;

        public OutputCapture()
        {
            _meters.InstrumentPublished = (i, l) => l.EnableMeasurementEvents(i);
            _meters.SetMeasurementEventCallback<long>((i, _, tags, _) => Add(i.Name, tags));
            _meters.SetMeasurementEventCallback<int>((i, _, tags, _) => Add(i.Name, tags));
            _meters.SetMeasurementEventCallback<double>((i, _, tags, _) => Add(i.Name, tags));
            _meters.Start();
            _traces = new System.Diagnostics.ActivityListener
            {
                ShouldListenTo = _ => true,
                Sample = (ref System.Diagnostics.ActivityCreationOptions<System.Diagnostics.ActivityContext> _) => System.Diagnostics.ActivitySamplingResult.AllData,
                ActivityStopped = a => _seen.Enqueue($"{a.DisplayName} {a.StatusDescription} {string.Join(' ', a.TagObjects)} {string.Join(' ', a.Events.SelectMany(e => e.Tags))}"),
            };
            System.Diagnostics.ActivitySource.AddActivityListener(_traces);
        }

        public IReadOnlyCollection<string> Seen => _seen;
        private void Add(string name, ReadOnlySpan<KeyValuePair<string, object?>> tags) => _seen.Enqueue($"{name} {string.Join(' ', tags.ToArray())}");
        public ILogger CreateLogger(string categoryName) => this;
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter)
            => _seen.Enqueue($"{logLevel} {eventId} {formatter(state, exception)} {exception}");
        public void Dispose()
        {
            _meters.Dispose();
            _traces.Dispose();
        }
    }
}
