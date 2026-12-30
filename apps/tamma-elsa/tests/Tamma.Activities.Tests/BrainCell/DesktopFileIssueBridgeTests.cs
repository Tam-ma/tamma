using Elsa.Extensions;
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
using F = Tamma.ElsaServer.BrainCell.DesktopFileIssue;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// <c>file_issue</c> on the real Elsa runtime: a stuck self-review deferred as tech debt (fix next)
/// is filed by the client, the run completes with the deferral and a follow-up run id, and starting
/// that follow-up links it back and replays on a second start.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopFileIssueBridgeTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";
    private const string RedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private ElsaRuntimeHarness.Host _provider = null!;

    [SetUp]
    public async Task SetUp()
    {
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
            Enabled = true, Pool = CellPool.Desktop, CellId = "desktop-cell-1",
            Key = new byte[32], PackVersion = "tamma-elsa@9.9.9",
        });
        services.AddSampleFlows();
        services.AddSingleton<BrainCellInstanceLocks>();
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);

        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    [Test]
    public async Task A_filed_fix_next_deferral_completes_with_a_follow_up_and_the_follow_up_links_back_once()
    {
        var start = Start(capabilities: new() { BrainCellCapabilities.FileIssue });
        var r = await StuckAtSettleAsync(start);
        r = await NextAsync(r, P.SettleOrchestrator, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = "tech_debt", Reason = "because", When = "fix_next", SuggestedFix = "Share one accumulator", Rationale = "the reason",
                Assessment = new() { DesktopReviewProgressTests.Assess("sum_order", "degraded", "rare", "minor") },
            },
        });
        if (r.Decision is InternalCellDecision.AwaitHuman approval)
            r = await RespondAsync(r, approval.Wait.WaitId, "approve");

        var call = Execute(r, F.Stage).ExactCalls.Should().ContainSingle().Which.Should().BeOfType<ExactCall.FileIssue>().Subject;
        call.Labels.Should().Equal(F.TechDebtLabel, "tamma:p2");
        call.When.Should().Be("fix_next");
        (await ActiveAsync()).Runs.Should().ContainSingle(a => a.ElsaInstanceId == r.ElsaInstanceId)
            .Which.StageLabel.Should().Be("Filing the deferred issue");

        r = await NextAsync(r, F.Stage, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done,
            FiledIssue = new FiledIssueReceipt { Number = 42, Url = "https://github.com/acme/app/issues/42", Reused = false, DocLocation = "dev_bugs" },
        });

        var body = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!;
        body.Coding!.DeferredAs.Should().Be("tech_debt");
        var deferral = body.Deferral!;
        (deferral.Kind, deferral.When, deferral.By, deferral.Filed, deferral.IssueNumber).Should().Be(("tech_debt", "fix_next", "orchestrator", true, 42L));
        deferral.Summary.Should().Be("Deferred as tech debt #42 (fix queued next).");
        deferral.FollowUp!.RunId.Should().Be(F.FollowUpRunId(start.RunId, 42));
        deferral.FollowUp.When.Should().Be("after_delivery");

        var events = await EventsAsync(r.ElsaInstanceId);
        events.Should().Contain(e => e.Kind == F.FiledLedgerKind && e.Outcome == "tech_debt");
        events.Should().ContainSingle(e => e.Kind == F.FollowUpScheduledLedgerKind).Which.Outcome.Should().Be(deferral.FollowUp.RunId);
        BrainCellWire.Serialize(events).Should().NotContain("Share one accumulator", "the ledger holds closed values and ids, never text");

        // The client starts the follow-up after delivery, with the run id the deferral handed out.
        var followUp = Start(runId: deferral.FollowUp.RunId, followUpOf: new FollowUpOf { RunId = start.RunId, IssueNumber = 42 });
        var first = await StartAsync(followUp);
        var again = await StartAsync(followUp);
        again.ElsaInstanceId.Should().Be(first.ElsaInstanceId, "a second start replays the first follow-up");
        var started = (await EventsAsync(first.ElsaInstanceId)).Where(e => e.Kind == F.FollowUpStartedLedgerKind).ToList();
        started.Should().ContainSingle().Which.Outcome.Should().Be(start.RunId, "the follow-up links back to the run that deferred it");
    }

    /// <summary>The name has no room in the title of an issue, so the run's own mark tells the two apart.</summary>
    [Test]
    public async Task Two_runs_with_a_long_name_and_the_same_finding_file_two_issues()
    {
        var titles = new List<string>();
        for (var i = 0; i < 2; i++)
        {
            var r = await DecideAsync(await StuckAtSettleAsync(Start(capabilities: new() { BrainCellCapabilities.FileIssue }, title: string.Concat(Enumerable.Repeat("export ", 28)).Trim())), "sum_order");
            titles.Add(Execute(r, F.Stage).ExactCalls.OfType<ExactCall.FileIssue>().Single().Title);
            titles[i].Should().Be($"Tech debt: self-review findings sum_order (run {F.RunMarkOf(r.ElsaInstanceId)})");
        }
        titles.Should().OnlyHaveUniqueItems();
    }

    [Test]
    public async Task A_follow_up_with_another_run_id_is_refused()
    {
        var bad = Start(runId: "run-x.follow-up.7", followUpOf: new FollowUpOf { RunId = "run-x", IssueNumber = 8 });
        (await Bridge(b => b.StartAsync(bad, default))).StatusCode.Should().Be(400);
        var zero = Start(runId: "run-x.follow-up.0", followUpOf: new FollowUpOf { RunId = "run-x", IssueNumber = 0 });
        (await Bridge(b => b.StartAsync(zero, default))).StatusCode.Should().Be(400);
    }

    [Test]
    public async Task Without_the_capability_the_run_completes_as_deferred_not_filed_with_no_follow_up()
    {
        var r = await StuckAtSettleAsync(Start());
        r = await NextAsync(r, P.SettleOrchestrator, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = "tech_debt", Reason = "because", When = "fix_next", SuggestedFix = "Share one accumulator", Rationale = "the reason",
                Assessment = new() { DesktopReviewProgressTests.Assess("sum_order", "degraded", "rare", "minor") },
            },
        });
        if (r.Decision is InternalCellDecision.AwaitHuman approval)
            r = await RespondAsync(r, approval.Wait.WaitId, "approve");

        var deferral = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!.Deferral!;
        deferral.Filed.Should().BeFalse();
        deferral.NotFiledReason.Should().Be(F.Unsupported);
        deferral.FollowUp.Should().BeNull();
        deferral.Summary.Should().Contain("not filed (unsupported)");
        var events = await EventsAsync(r.ElsaInstanceId);
        events.Should().Contain(e => e.Kind == F.NotFiledLedgerKind && e.ReasonCode == F.Unsupported);
        events.Should().NotContain(e => e.Kind == F.FollowUpScheduledLedgerKind);
    }

    [Test]
    public async Task A_follow_up_of_a_run_that_did_not_hand_it_out_is_refused()
    {
        // No such run.
        await RefusedAsync("run-none", 42);

        // A run that is still going.
        var running = Start();
        await StartAsync(running);
        await RefusedAsync(running.RunId, 42);

        // A run that completed with a deferral but no follow-up (not filed: no capability).
        var notFiled = Start();
        await CompleteDeferredAsync(notFiled);
        await RefusedAsync(notFiled.RunId, 42);

        // A run that handed out #42: another issue number is refused, #42 is accepted.
        var filed = Start(capabilities: new() { BrainCellCapabilities.FileIssue });
        await CompleteDeferredAsync(filed);
        await RefusedAsync(filed.RunId, 43);
        (await Bridge(b => b.StartAsync(Start(runId: F.FollowUpRunId(filed.RunId, 42),
            followUpOf: new FollowUpOf { RunId = filed.RunId, IssueNumber = 42 }), default))).Ok.Should().BeTrue();

        // A run that was cancelled.
        var cancelled = Start(capabilities: new() { BrainCellCapabilities.FileIssue });
        var c = await StartAsync(cancelled);
        (await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = c.ElsaInstanceId }, default)))
            .Ok.Should().BeTrue();
        await RefusedAsync(cancelled.RunId, 42);
    }

    [Test]
    public async Task A_v1_start_that_declares_file_issue_never_gets_the_directive()
    {
        var start = Start(capabilities: new() { BrainCellCapabilities.FileIssue }, workflowId: DesktopCyclePolicy.RootWorkflowId,
            labels: new() { "tamma:chore" }, protocol: "v1");
        var r = await StartAsync(start);
        var state = await StoredStateAsync(r.ElsaInstanceId);
        state.Properties.Should().NotContainKey(ElsaBrainCellBridgeService.PropFileIssue);
        state.Input.Should().NotContainKey(F.InputSupported);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task The_cycle_schedules_its_follow_up_only_when_it_is_delivered(bool delivered)
    {
        var start = Start(capabilities: new() { BrainCellCapabilities.FileIssue }, workflowId: DesktopCyclePolicy.RootWorkflowId,
            labels: new() { "tamma:chore" });
        var r = await StartAsync(start);
        r = await NextAsync(r, DesktopCyclePolicy.Plan, Plain());
        for (var i = 0; i < 12 && StageOf(r) != DesktopCyclePolicy.SettleOrchestrator; i++)
        {
            r = StageOf(r) switch
            {
                DesktopCyclePolicy.Review => await NextAsync(r, DesktopCyclePolicy.Review, new StepReceipt
                {
                    Status = ReceiptStatus.NeedsRevision, ReviewApproved = false,
                    ReviewIssues = new() { new ReviewIssueRef { Id = "ac1", Severity = "medium", Category = "plan" } },
                }),
                DesktopCyclePolicy.Verify => await NextAsync(r, DesktopCyclePolicy.Verify,
                    new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true }),
                DesktopCyclePolicy.Sync => await NextAsync(r, DesktopCyclePolicy.Sync, new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false }),
                var stage => await NextAsync(r, stage!, Plain()),
            };
        }
        r = await DecideAsync(r, "ac1");
        r = await NextAsync(r, F.Stage, FiledReceipt(42));

        StageOf(r).Should().Be(DesktopCyclePolicy.Push, "the client did not declare acceptance, so delivery is next");
        r = await NextAsync(r, DesktopCyclePolicy.Push, new StepReceipt
        {
            Status = delivered ? ReceiptStatus.Succeeded : ReceiptStatus.Blocked,
            ActionOutcome = delivered ? ActionOutcome.Done : ActionOutcome.Denied, ActionKey = "push",
        });
        if (delivered)
        {
            r = await NextAsync(r, DesktopCyclePolicy.OpenPr, new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, ActionKey = "open_pull_request" });
            r = await NextAsync(r, DesktopCyclePolicy.Merge, new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, ActionKey = "merge" });
            var deferral = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!.Deferral!;
            deferral.FollowUp!.RunId.Should().Be(F.FollowUpRunId(start.RunId, 42));
        }
        else
        {
            r = await NextAsync(r, DesktopCyclePolicy.Merge, new StepReceipt { Status = ReceiptStatus.Blocked, ActionOutcome = ActionOutcome.Denied, ActionKey = "merge" });
            r.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
        }

        var events = await EventsAsync(r.ElsaInstanceId);
        events.Should().Contain(e => e.Kind == F.FiledLedgerKind);
        events.Count(e => e.Kind == F.FollowUpScheduledLedgerKind).Should().Be(delivered ? 1 : 0);
    }

    [TestCase(true, "true")]
    [TestCase(false, "")]
    public async Task Coding_children_of_the_issue_cycle_inherit_the_capability(bool declared, string expected)
    {
        var start = Start(capabilities: declared ? new() { BrainCellCapabilities.FileIssue } : null,
            workflowId: DesktopCyclePolicy.RootWorkflowId, labels: new() { "tamma:feature" });
        var parent = await NextAsync(await StartAsync(start), DesktopCyclePolicy.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var child = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>().CreateClientAsync(child.ElsaInstanceId);
        var state = await client.ExportStateAsync();
        (state.Properties.TryGetValue(ElsaBrainCellBridgeService.PropFileIssue, out var v) ? v?.ToString() : null).Should().Be(expected);
    }

    [Test]
    public async Task A_follow_up_started_from_another_tenant_is_refused()
    {
        var filed = Start(capabilities: new() { BrainCellCapabilities.FileIssue });
        await CompleteDeferredAsync(filed);
        var followUp = Start(runId: F.FollowUpRunId(filed.RunId, 42), followUpOf: new FollowUpOf { RunId = filed.RunId, IssueNumber = 42 },
            tenant: "tenant-b");
        var result = await Bridge(b => b.StartAsync(followUp, default));
        result.StatusCode.Should().Be(400, "the parent run belongs to tenant-a, so tenant-b cannot link to it");
        result.Error.Should().Be("invalid_follow_up");
    }

    [Test]
    public async Task A_coding_child_of_the_cycle_defers_and_the_root_schedules_the_follow_up_after_delivery()
    {
        var start = Start(capabilities: new() { BrainCellCapabilities.FileIssue }, workflowId: DesktopCyclePolicy.RootWorkflowId,
            labels: new() { "tamma:feature" });
        var root = await NextAsync(await StartAsync(start), DesktopCyclePolicy.Plan, Plain());
        var spawn = root.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();

        // The child gets stuck at self-review, defers as tech debt (fix next) and files #42.
        var c = await StuckFromAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = spawn.ElsaInstanceId, BookmarkToken = spawn.BookmarkToken, WorkflowVersion = "x", PackVersion = "x",
            Decision = new InternalCellDecision.Execute(spawn.Step),
        });
        c = await DecideAsync(c, "sum_order");
        c = await NextAsync(c, F.Stage, FiledReceipt(42));
        var childBody = c.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!;
        childBody.Deferral!.Filed.Should().BeTrue();
        childBody.Deferral.FollowUp.Should().BeNull("a child carries its deferral up; only the root schedules");
        (await EventsAsync(c.ElsaInstanceId)).Should().NotContain(e => e.Kind == F.FollowUpScheduledLedgerKind);

        // Fan-in, then the root delivers.
        var fanIn = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = root.ElsaInstanceId, BookmarkToken = root.BookmarkToken,
            StepSeq = 2, StageId = DesktopCyclePolicy.Implement, Receipt = Plain(),
            Children = new() { new InternalChildResult { ElsaInstanceId = spawn.ElsaInstanceId, Outcome = ChildOutcome.Completed } },
        }, default));
        fanIn.Ok.Should().BeTrue(fanIn.Error);
        var r = fanIn.Value!;
        for (var i = 0; i < 12 && r.Decision is InternalCellDecision.Execute; i++)
        {
            var stage = StageOf(r)!;
            r = await NextAsync(r, stage, stage switch
            {
                DesktopCyclePolicy.Verify => new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true },
                DesktopCyclePolicy.Sync => new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false },
                DesktopCyclePolicy.Review => new StepReceipt { Status = ReceiptStatus.Succeeded, ReviewApproved = true },
                DesktopCyclePolicy.Push => new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, ActionKey = "push" },
                DesktopCyclePolicy.OpenPr => new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, ActionKey = "open_pull_request" },
                DesktopCyclePolicy.Merge => new StepReceipt { Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done, ActionKey = "merge" },
                _ => Plain(),
            });
        }

        var body = r.Decision.Should().BeOfType<InternalCellDecision.Complete>().Subject.Body!;
        body.ChildDeferrals.Should().ContainSingle().Which.FollowUp!.RunId.Should().Be(F.FollowUpRunId(start.RunId, 42));
        (await EventsAsync(r.ElsaInstanceId)).Count(e => e.Kind == F.FollowUpScheduledLedgerKind).Should().Be(1);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task Ending_a_run_while_file_issue_is_handed_out_names_it_in_open_actions(bool inAPart)
    {
        var start = Start(capabilities: new() { BrainCellCapabilities.FileIssue },
            workflowId: inAPart ? DesktopCyclePolicy.RootWorkflowId : P.WorkflowId,
            labels: new() { "tamma:feature" });
        var root = await StartAsync(start);
        InternalCellDirectiveResponse at;
        if (inAPart)
        {
            var spawned = await NextAsync(root, DesktopCyclePolicy.Plan, Plain());
            var child = spawned.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
            at = await DecideAsync(await StuckFromAsync(new InternalCellDirectiveResponse
            {
                ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken, WorkflowVersion = "x", PackVersion = "x",
                Decision = new InternalCellDecision.Execute(child.Step),
            }), "sum_order");
        }
        else
        {
            at = await DecideAsync(await StuckFromAsync(root), "sum_order");
        }
        Execute(at, F.Stage).ExactCalls.Should().ContainSingle().Which.Should().BeOfType<ExactCall.FileIssue>();

        // Continue stays without open_actions: it returns the live step (or waiting parent).
        var cont = await Bridge(b => b.ContinueAsync(new InternalCellContinueRequest
        {
            RunId = start.RunId, Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId,
        }, default));
        cont.Ok.Should().BeTrue(cont.Error);
        Execute(cont.Value!, F.Stage);
        BrainCellWire.Serialize(cont.Value!).Should().NotContain("open_actions");

        // Cancelling while file_issue is handed out and unreported names file_issue in open_actions.
        var cancelled = await Bridge(b => b.CancelAsync(new InternalCellCancelRequest
        {
            RunId = start.RunId, Caller = Caller(),
        }, default));
        cancelled.Ok.Should().BeTrue(cancelled.Error);
        cancelled.Value!.Decision.Should().BeOfType<InternalCellDecision.Halt>()
            .Which.Reason.OpenActions.Should().Equal(F.ActionKey);
        cancelled.Value.DoneActions.Should().BeNull();
    }

    /// <summary>
    /// The person puts the finding off with a fix that is too long. The question to shorten it is theirs: nobody else answers it, whatever
    /// they pick, and their next answer files the issue as they decided.
    /// </summary>
    [Test]
    public async Task The_question_to_shorten_a_fix_is_answered_by_the_person_only(
        [Values(P.WorkflowId, DesktopCyclePolicy.RootWorkflowId)] string flow, [Values] bool markedAnswers, [Values] bool handedOverFirst)
    {
        var capabilities = new List<string> { BrainCellCapabilities.FileIssue };
        if (markedAnswers) capabilities.Add(BrainCellCapabilities.MarkedAnswers);
        var cycle = flow == DesktopCyclePolicy.RootWorkflowId;
        var r = await StartAsync(Start(capabilities, workflowId: flow, labels: cycle ? new() { "tamma:chore" } : null));
        r = cycle ? await StuckCycleAsync(r) : await StuckFromAsync(r);
        r = await NextAsync(r, DesktopReviewSettle.OrchestratorStage, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = "revise", Reason = "because", Direction = "Sort NaN keys last.", Rationale = "the reason",
                Assessment = new() { DesktopReviewProgressTests.Assess(cycle ? "ac1" : "sum_order", "degraded", "rare", "minor") },
            },
        });
        InternalAwaitHuman WaitOf(InternalCellDirectiveResponse at) => at.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        Task<BrainCellResult<InternalCellDirectiveResponse>> Answer(InternalCellDirectiveResponse at, string choice, AnsweredBy? by, string? words = null)
            => Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
                WaitId = WaitOf(at).WaitId, Choice = choice, Answer = words, AnsweredBy = by,
            }, default));
        if (handedOverFirst && !markedAnswers)
        {
            var handed = await Answer(r, "tech_debt", AnsweredBy.Auto);
            handed.Ok.Should().BeTrue(handed.Error);
            r = handed.Value!;
        }

        var first = WaitOf(r);
        var asked = await Answer(r, "tech_debt", AnsweredBy.User, string.Concat(Enumerable.Repeat("fix ", 250)) + "x");
        asked.Ok.Should().BeTrue(asked.Error);
        r = asked.Value!;
        var again = WaitOf(r);
        again.WaitId.Should().NotBe(first.WaitId);
        again.Question.Should().StartWith("The suggested fix has 1,001 characters");
        // The levels 75, 95 and 100 are the client's: it answers by itself only what names an action or is marked for the Orchestrator.
        again.Options.Should().NotContain(o => o.Orchestrator || o.ActionKey != null);
        again.Options.Select(o => o.Id).Should().Contain("tech_debt");

        foreach (var option in again.Options)
        foreach (var by in new AnsweredBy?[] { AnsweredBy.Auto, null })
        {
            var refused = await Answer(r, option.Id, by, "Do it my way.");
            (refused.StatusCode, refused.Error).Should().Be((400, "approval_requires_user"), $"{option.Id} by {by}");
        }

        var filed = await Answer(r, "tech_debt", AnsweredBy.User, "Close them in finally.");
        filed.Ok.Should().BeTrue(filed.Error);
        var call = Execute(filed.Value!, F.Stage).ExactCalls.Should().ContainSingle().Which.Should().BeOfType<ExactCall.FileIssue>().Subject;
        call.Kind.Should().Be(F.TechDebtLabel);
        call.Body.Should().Contain("Close them in finally.").And.NotContain("Sort NaN keys last.");
        (await EventsAsync(r.ElsaInstanceId)).Should().NotContain(e => e.ToStage == DesktopCyclePolicy.Implement && e.FromStage == DesktopReviewSettle.OrchestratorStage);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    /// <summary>The issue cycle to the same finding again and again, until the Orchestrator settles.</summary>
    private async Task<InternalCellDirectiveResponse> StuckCycleAsync(InternalCellDirectiveResponse r)
    {
        for (var i = 0; i < 14 && StageOf(r) != DesktopCyclePolicy.SettleOrchestrator; i++)
        {
            r = StageOf(r) switch
            {
                DesktopCyclePolicy.Review => await NextAsync(r, DesktopCyclePolicy.Review, new StepReceipt
                {
                    Status = ReceiptStatus.NeedsRevision, ReviewApproved = false,
                    ReviewIssues = new() { new ReviewIssueRef { Id = "ac1", Severity = "medium", Category = "plan" } },
                }),
                DesktopCyclePolicy.Verify => await NextAsync(r, DesktopCyclePolicy.Verify,
                    new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true }),
                DesktopCyclePolicy.Sync => await NextAsync(r, DesktopCyclePolicy.Sync, new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false }),
                var stage => await NextAsync(r, stage!, Plain()),
            };
        }
        return r;
    }

    private async Task RefusedAsync(string parentRunId, long issue)
    {
        var start = Start(runId: F.FollowUpRunId(parentRunId, issue), followUpOf: new FollowUpOf { RunId = parentRunId, IssueNumber = issue });
        var result = await Bridge(b => b.StartAsync(start, default));
        result.StatusCode.Should().Be(400, $"a follow-up of {parentRunId} #{issue} was not handed out");
        result.Error.Should().Be("invalid_follow_up");
    }

    /// <summary>A coding run stuck at self-review, deferred as tech debt (fix next), filed when it can be, and complete.</summary>
    private async Task<InternalCellDirectiveResponse> CompleteDeferredAsync(InternalCellStartRequest start)
    {
        var r = await DecideAsync(await StuckAtSettleAsync(start), "sum_order");
        if (StageOf(r) == F.Stage) r = await NextAsync(r, F.Stage, FiledReceipt(42));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        return r;
    }

    /// <summary>The Orchestrator defers the stuck finding as tech debt, fixed next; the dial approves it.</summary>
    private async Task<InternalCellDirectiveResponse> DecideAsync(InternalCellDirectiveResponse r, string id)
    {
        r = await NextAsync(r, DesktopReviewSettle.OrchestratorStage, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Settle = new SettleReceipt
            {
                Decision = "tech_debt", Reason = "because", When = "fix_next", SuggestedFix = "Share one accumulator", Rationale = "the reason",
                Assessment = new() { DesktopReviewProgressTests.Assess(id, "degraded", "rare", "minor") },
            },
        });
        var approval = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject;
        return await RespondAsync(r, approval.Wait.WaitId, "approve");
    }

    private static StepReceipt FiledReceipt(long number) => new()
    {
        Status = ReceiptStatus.Succeeded, ActionOutcome = ActionOutcome.Done,
        FiledIssue = new FiledIssueReceipt { Number = number, Url = $"https://github.com/acme/app/issues/{number}", Reused = false, DocLocation = "dev_bugs" },
    };

    private static StepReceipt Plain() => new() { Status = ReceiptStatus.Succeeded };

    private async Task<Elsa.Workflows.State.WorkflowState> StoredStateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<Elsa.Workflows.Runtime.IWorkflowRuntime>().CreateClientAsync(instanceId);
        return await client.ExportStateAsync();
    }


    /// <summary>Design to self-review, then the same finding rejected until the Orchestrator settles.</summary>
    private async Task<InternalCellDirectiveResponse> StuckAtSettleAsync(InternalCellStartRequest start)
        => await StuckFromAsync(await StartAsync(start));

    private async Task<InternalCellDirectiveResponse> StuckFromAsync(InternalCellDirectiveResponse r)
    {
        r = await NextAsync(r, P.Design, Ok(P.Design));
        r = await NextAsync(r, P.Red, Red());
        r = await NextAsync(r, P.Green, Green(40, Sha('0')));
        r = await NextAsync(r, P.Refactor, Refactor());
        r = await NextAsync(r, P.Verify, Verify(40));
        for (var i = 0; i < 6; i++)
        {
            r = await NextAsync(r, P.SelfReview, Rejected(40, Sha((char)('1' + i))));
            if (StageOf(r) != P.Green) break;
            r = await NextAsync(r, P.Green, Green(40, Sha((char)('a' + i))));
            r = await NextAsync(r, P.Verify, Verify(40));
        }
        StageOf(r).Should().Be(P.SettleOrchestrator);
        return r;
    }

    private static string? StageOf(InternalCellDirectiveResponse r)
        => r.Decision is InternalCellDecision.Execute e ? e.Step.StageId : null;

    private static string Sha(char c) => new(c, 64);

    private static InternalCaller Caller(string tenant = Tenant) => new() { TenantId = tenant, SeatId = Seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest Start(
        List<string>? capabilities = null, string? runId = null, FollowUpOf? followUpOf = null,
        string workflowId = P.WorkflowId, List<string>? labels = null, string protocol = "v2", string tenant = Tenant, string title = "Add CSV export") => new()
    {
        RunId = runId ?? "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(tenant),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = title, Summary = "Export the orders list as CSV.", Labels = labels ?? new() },
        ProtocolVersion = protocol,
        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", Origin = RunOrigin.Chat },
        Capabilities = capabilities,
        FollowUpOf = followUpOf,
    };

    private async Task<InternalCellDirectiveResponse> StartAsync(InternalCellStartRequest start)
    {
        var result = await Bridge(b => b.StartAsync(start, default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private async Task<ActiveRunsResponse> ActiveAsync()
    {
        var result = await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default));
        result.Ok.Should().BeTrue(result.Error);
        return result.Value!;
    }

    private async Task<List<RunEventDto>> EventsAsync(string instanceId)
    {
        var result = await Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = instanceId }, default));
        result.Ok.Should().BeTrue(result.Error);
        return result.Value!.Events;
    }

    private async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, StepReceipt receipt)
    {
        StageOf(current).Should().Be(stage);
        var result = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = current.ElsaInstanceId, BookmarkToken = current.BookmarkToken,
            StepSeq = 1, StageId = stage, Receipt = receipt,
        }, default));
        result.Ok.Should().BeTrue($"next-step at '{stage}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> RespondAsync(InternalCellDirectiveResponse current, string waitId, string choice)
    {
        var result = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = current.ElsaInstanceId, BookmarkToken = current.BookmarkToken,
            WaitId = waitId, Choice = choice, AnsweredBy = AnsweredBy.User,
        }, default));
        result.Ok.Should().BeTrue(result.Error);
        return result.Value!;
    }

    private static InternalStep Execute(InternalCellDirectiveResponse r, string stage)
    {
        var step = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = $"ran the project's command for {id}: ok" }).ToList();

    private static StepReceipt Ok(string stage) => new()
    {
        Status = ReceiptStatus.Succeeded,
        Coding = new CodingReceipt { Checks = AllDone(stage) },
    };

    private static StepReceipt Red() => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = false,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
        Coding = new CodingReceipt { Checks = AllDone(P.Red), TestsWritten = 40, TestsFailed = 40, FailReason = P.FailAssertion, RedTestsSha256 = RedSha },
    };

    private static StepReceipt Green(int total, string sha) => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = RedSha, TestsTotal = total, ChangeSha256 = sha },
    };

    private static StepReceipt Refactor() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Refactor), RedTestsSha256 = RedSha },
    };

    private static StepReceipt Verify(int total) => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Verify), TestsTotal = total },
    };

    private static StepReceipt Rejected(int total, string sha) => new()
    {
        Status = ReceiptStatus.Succeeded,
        ReviewApproved = false,
        TestsPassed = true,
        ReviewIssues = new() { new ReviewIssueRef { Id = "sum_order", Severity = "medium", Category = "plan" } },
        Coding = new CodingReceipt { Checks = AllDone(P.SelfReview), TestsTotal = total, ChangeSha256 = sha },
    };
}
