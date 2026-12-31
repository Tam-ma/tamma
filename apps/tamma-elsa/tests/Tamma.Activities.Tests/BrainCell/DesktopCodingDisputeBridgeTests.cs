using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows;
using Elsa.Workflows.Management;
using Elsa.Workflows.Management.Filters;
using Elsa.Workflows.Runtime;
using Elsa.Extensions;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.BrainFlows;
using Tamma.ElsaServer.Workflows;
using C = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopRefusals;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>A disputed refusal of <c>desktop-coding</c> over the bridge, on a sample version with <c>refusalRoutes</c> (#875).</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopCodingDisputeBridgeTests
{
    private const string Seat = "seat-1";
    private const string ClaimText = "CLAIM-TEXT-OF-THE-AGENT";
    private const string DisputeId = "dp-0000000000000001";
    private const string Routes = """
        {"refusal_wrong":"continue","refusal_agreed":"same_stage","real_bug":"flow:desktop-debug","tests_change":"stage:red_review","design_change":"stage:design"}
        """;
    private static readonly string RedSha = new('a', 64);
    private static readonly string EditedSha = new('b', 64);
    private static readonly string Evidence = new('e', 64);
    private static readonly List<string> Capable = new() { BrainCellCapabilities.RefusalDispute, BrainCellCapabilities.RedTestsEdited };
    private static readonly List<string> Older = new() { BrainCellCapabilities.RedTestsEdited };
    private ElsaRuntimeHarness.Host _provider = null!;

    private sealed class MovedTime : TimeProvider
    {
        public TimeSpan Ahead { get; set; }
        public override DateTimeOffset GetUtcNow() => base.GetUtcNow() + Ahead;
    }

    private MovedTime _time = null!;
    private InMemoryRunClaimFence _fence = null!;

    [SetUp]
    public async Task SetUp()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<TimeProvider>(_time = new());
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
        services.AddSingleton<IRunClaimFence>(_fence = new InMemoryRunClaimFence());
        services.AddScoped<IBrainCellBridgeService, ElsaBrainCellBridgeService>();
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);

        await SeedAsync(CodingWithRoutes(Routes));
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    // ── the version of the flow ─────────────────────────────────────────

    [Test]
    public void A_version_with_routes_is_checked_and_needs_engine_22()
    {
        // The sample takes its wait time from a variable, which a published version may not.
        var sample = Problems(SampleFlowCell.Flow(P.WorkflowId)).ToList();
        Problems(CodingWithRoutes(Routes)).Should().Equal(sample);
        Problems(CodingWithRoutes(Routes, engine: 21)).Except(sample).Should().NotBeEmpty("an older cell would drop the input");
        Problems(CodingWithRoutes("""{"real_bug":"stage:green"}""")).Should().Contain(BrainFlowValidator.InvalidRefusalRoutes);
        Problems(CodingWithRoutes("""{"other":"person"}""")).Should().Contain(BrainFlowValidator.InvalidRefusalRoutes);
        Problems(CodingWithRoutes(Routes, type: "JavaScript")).Should().Contain(BrainFlowValidator.InvalidRefusalRoutes);
        Problems(CodingWithRoutes(Routes, input: "RefusalRoutes")).Should().Contain(BrainFlowValidator.InvalidRefusalRoutes);
    }

    // ── a dispute ───────────────────────────────────────────────────────

    [Test]
    public async Task A_refusal_the_check_lifts_goes_on_without_a_question_and_keeps_the_claim_out_of_the_cell()
    {
        var r = await RefusedAsync();
        var refusal = Execute(r, P.Green).Refusal!;
        (refusal.Code, refusal.DisputeAllowed).Should().Be((D.RedTestsEdited, true));

        r = await NextAsync(r, P.Green, Dispute(refusal.RefusalId));
        Execute(r, P.VerifyRefusal).ExactCalls.Should().ContainSingle()
            .Which.Should().Be(new ExactCall.VerifyRefusal(refusal.RefusalId, DisputeId, Evidence));
        // Here the dispute is the last receipt the run keeps.
        JsonSerializer.Serialize(await StoredAsync(r.ElsaInstanceId)).Should().Contain(DisputeId).And.NotContain(ClaimText);
        // The app restarts here and finds the same step.
        var run = (await ActiveAsync()).Runs.Should().ContainSingle().Subject;
        (run.StageId, run.BookmarkToken).Should().Be((P.VerifyRefusal, r.BookmarkToken));

        r = await NextAsync(r, P.VerifyRefusal, Checked(refusal.RefusalId, D.Lifted, D.BlobEqual, D.RefusalWrong));
        Execute(r, P.Refactor).Refusal.Should().BeNull();

        var stored = JsonSerializer.Serialize(await StoredAsync(r.ElsaInstanceId));
        stored.Should().NotContain(ClaimText);
        var events = await EventsAsync(r.ElsaInstanceId);
        JsonSerializer.Serialize(events).Should().NotContain(ClaimText);
        events.Select(e => e.Kind).Where(k => k.StartsWith("refusal.", StringComparison.Ordinal))
            .Should().Equal("refusal.disputed", "refusal.verified", "refusal.fault", "refusal.settled", "refusal.routed");

        // The rest of the run is as it was.
        r = await NextAsync(r, P.Refactor, Passing(P.Refactor, 30));
        r = await NextAsync(r, P.Verify, Passing(P.Verify, 31));
        r = await NextAsync(r, P.SelfReview, Passing(P.SelfReview, 32, approved: true));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task The_orchestrator_answers_only_what_is_marked_and_allowed(bool marked)
    {
        var r = await AskedAsync(marked ? Capable.Append(BrainCellCapabilities.MarkedAnswers).ToList() : Capable);
        var wait = Wait(r);
        wait.ReasonCode.Should().Be(P.RefusalDisputed);
        wait.MeasuredFailure.Should().BeNull();
        wait.Options.Select(o => o.Id).Should().Equal(D.RefusalAgreed, D.Unsettled, "abort");
        if (marked) wait.Options.Select(o => o.Orchestrator).Should().Equal(true, false, false);

        foreach (var outcome in new[] { D.RefusalWrong, D.RealBug, D.TestsChange, D.ToolMissing })
            (await AnswerAsync(r, outcome, AnsweredBy.User)).Should().Match<BrainCellResult<InternalCellDirectiveResponse>>(
                x => x.StatusCode == 400 && x.Error == "outcome_not_allowed", outcome);
        foreach (var option in new[] { D.Unsettled, "abort" })
            (await AnswerAsync(r, option, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user", option);

        var next = await AnswerAsync(r, D.RefusalAgreed, AnsweredBy.Auto);
        next.Ok.Should().BeTrue(next.Error);
        Execute(next.Value!, P.Green).Refusal!.DisputeAllowed.Should().BeFalse("it was disputed once");
    }

    [Test]
    public async Task A_real_bug_starts_debugging_with_the_measured_failure()
    {
        var r = await RefusedAsync();
        var refusal = Execute(r, P.Green).Refusal!;
        var check = Verification(refusal.RefusalId, D.Upheld, D.BlobDiffers, D.RefusalAgreed, D.RealBug) with
        {
            Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 2, FailedChecks = new(), RedTestsSha256 = RedSha },
        };
        r = await NextAsync(r, P.Green, Dispute(refusal.RefusalId, check));
        var others = await AnswerAsync(r, D.RealBug, AnsweredBy.Auto);
        others.Ok.Should().BeTrue(others.Error);
        Wait(others.Value!).ReasonCode.Should().Be("refusal_disputed", "it is the person's question now");
        var next = await AnswerAsync(others.Value!, D.RealBug, AnsweredBy.User);
        next.Ok.Should().BeTrue(next.Error);
        var wait = Wait(next.Value!);
        wait.ReasonCode.Should().Be("needs_debug");
        var failure = wait.MeasuredFailure!;
        (failure.Stage, failure.TestsTotal, failure.TestsFailed, failure.MeasuredSeq, failure.RedTestsSha256).Should().Be((P.Green, 9, 2, 20u, RedSha));

        var debug = await Bridge(b => b.StartAsync(Start(DesktopDebugPolicy.WorkflowId, Capable, failure), default));
        debug.Ok.Should().BeTrue(debug.Error);
        Execute(debug.Value!, DesktopDebugPolicy.Intake).Brief.Should().Contain("2 failing tests");

        (await AnswerAsync(next.Value!, "abort", AnsweredBy.User)).Ok.Should().BeTrue();
        JsonSerializer.Serialize(await StoredAsync(r.ElsaInstanceId)).Should().NotContain(DesktopRefusalEvents.MeasuredFailureProperty);
    }

    /// <summary>
    /// "It is a bug" starts a normal debug run and allows nothing in it: its commit is asked about, refused or made exactly as in a debug
    /// run the person started by hand, when the client's level asks for every action and when it does not.
    /// </summary>
    [TestCase(0, false)]
    [TestCase(0, true)]
    [TestCase(50, false)]
    [TestCase(50, true)]
    public async Task The_commit_of_a_debug_run_follows_its_own_rule_however_the_run_started(int level, bool changesFirst)
    {
        var capabilities = changesFirst ? Capable.Append(BrainCellCapabilities.ApprovalChanges).ToList() : Capable;
        var r = await RefusedAsync();
        var refusal = Execute(r, P.Green).Refusal!;
        r = await NextAsync(r, P.Green, Dispute(refusal.RefusalId, Verification(refusal.RefusalId, D.Upheld, D.BlobDiffers, D.RefusalAgreed, D.RealBug) with
        {
            Measured = new RefusalMeasurement { TestsTotal = 9, TestsFailed = 2, FailedChecks = new(), RedTestsSha256 = RedSha },
        }));
        var click = Wait(r).Options!.Single(o => o.Id == D.RealBug);
        click.Label.Should().Be("It is a bug: find the cause and repair it");
        click.ActionKey.Should().BeNull("it stands for no action");
        r = Value(await AnswerAsync(r, D.RealBug, AnsweredBy.User));
        await EditStateAsync(r.ElsaInstanceId, state => (state["commitApproved"]?.GetValue<bool>() ?? false).Should().BeFalse());

        var clicked = await AtFixAsync(Start(DesktopDebugPolicy.WorkflowId, capabilities, Wait(r).MeasuredFailure!), capabilities);
        var byHand = await AtFixAsync(Start(DesktopDebugPolicy.WorkflowId, capabilities), capabilities);
        foreach (var run in new[] { clicked, byHand })
        {
            var step = Execute(run, DesktopDebugPolicy.Fix);
            step.ExactCalls!.OfType<ExactCall.GitAction>().Should().ContainSingle(c => c.ActionKey == "commit");
            step.Brief.Should().NotContain("approved");
        }

        // What the client answers for the commit at this level: it asks, or it makes it. A denied one is its own case at every level.
        foreach (var outcome in new[] { level == 0 ? ActionOutcome.NeedsApproval : ActionOutcome.Done, ActionOutcome.Denied })
        {
            var receipt = BrainCellWire.Deserialize<StepReceipt>(DesktopDebugPolicyTests.FixReceipt());
            var json = System.Text.Json.Nodes.JsonNode.Parse(BrainCellWire.Serialize(receipt))!;
            json["action_outcome"] = JsonSerializer.Serialize(outcome, BrainCellWire.Options).Trim('"');
            json["autonomy_dial"] = level;
            var sent = json.ToJsonString();
            var afterClick = await NextAsync(await AtFixAsync(Start(DesktopDebugPolicy.WorkflowId, capabilities, Wait(r).MeasuredFailure!), capabilities), DesktopDebugPolicy.Fix, BrainCellWire.Deserialize<StepReceipt>(sent), capabilities);
            var afterHand = await NextAsync(await AtFixAsync(Start(DesktopDebugPolicy.WorkflowId, capabilities), capabilities), DesktopDebugPolicy.Fix, BrainCellWire.Deserialize<StepReceipt>(sent), capabilities);
            // Without the change-first capability the client keeps the commit's outcome to itself, in both.
            Shape(afterClick).Should().Be(Shape(afterHand), outcome.ToString());
            if (outcome == ActionOutcome.Done) Execute(afterClick, DesktopDebugPolicy.Verify);
            else if (changesFirst)
            {
                var asked = Wait(afterClick);
                asked.ReasonCode.Should().Be(outcome == ActionOutcome.Denied ? "action_denied" : "action_approval_required");
                asked.ActionKey.Should().Be("commit");
                foreach (var by in new[] { AnsweredBy.Auto, AnsweredBy.User })
                {
                    var (one, two) = (await AnswerAsync(afterClick, "approve", by, capabilities), await AnswerAsync(afterHand, "approve", by, capabilities));
                    (one.StatusCode, one.Error).Should().Be((two.StatusCode, two.Error));
                    if (one.Ok) { Shape(one.Value!).Should().Be(Shape(two.Value!)); break; }
                }
            }
        }

        static string Shape(InternalCellDirectiveResponse r) => r.Decision switch
        {
            InternalCellDecision.Execute e => $"step {e.Step.StageId}",
            InternalCellDecision.AwaitHuman w => BrainCellWire.Serialize(w.Wait),
            var other => BrainCellWire.Serialize(other),
        };
    }

    private async Task<InternalCellDirectiveResponse> AtFixAsync(InternalCellStartRequest start, List<string> capabilities)
    {
        var r = Value(await Bridge(b => b.StartAsync(start, default)));
        foreach (var (stage, receipt) in new[]
        {
            (DesktopDebugPolicy.Intake, DesktopDebugPolicyTests.Intake(DesktopDebugPolicy.VerdictReady, DesktopDebugPolicy.EnvLocal)),
            (DesktopDebugPolicy.Gather, DesktopDebugPolicyTests.Gathered(DesktopDebugPolicy.EvidenceEnough)),
            (DesktopDebugPolicy.Reproduce, DesktopDebugPolicyTests.Repro(true)),
            (DesktopDebugPolicy.Hypothesize, DesktopDebugPolicyTests.Hypotheses("h1")),
            (DesktopDebugPolicy.Experiment, DesktopDebugPolicyTests.Results(("h1", DesktopDebugPolicy.Confirmed))),
            (DesktopDebugPolicy.RootCauseStage, DesktopDebugPolicyTests.RootCauseDoc()),
            (DesktopDebugPolicy.RootCauseReview, DesktopDebugPolicyTests.Approved(true)),
        }) r = await NextAsync(r, stage, BrainCellWire.Deserialize<StepReceipt>(receipt), capabilities);
        return r;
    }

    [Test]
    public async Task Another_automation_level_while_a_question_is_open_changes_nothing_about_who_answers()
    {
        var r = await RefusedAsync();
        var refusal = Execute(r, P.Green).Refusal!;
        r = await NextAsync(r, P.Green, Dispute(refusal.RefusalId, Verification(refusal.RefusalId, D.Upheld, D.BlobDiffers, D.RefusalAgreed, D.Unsettled)));
        (await AnswerAsync(r, "abort", AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        var louder = BrainCellWire.Deserialize<StepReceipt>(BrainCellWire.Serialize(Edited(30))[..^1] + ",\"autonomy_dial\":100}")!;
        (await SendAsync(r, P.Green, louder)).Ok.Should().BeFalse("the run waits for an answer");
        (await AnswerAsync(r, "abort", AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        (await AnswerAsync(r, "abort", AnsweredBy.User)).Ok.Should().BeTrue();
    }

    [Test]
    public async Task Only_debug_takes_a_measured_failure_and_only_a_real_one()
    {
        var failure = new MeasuredFailure { MeasuredSeq = 1, Stage = P.Green, TestsTotal = 3, TestsFailed = 1, FailedChecks = new(), RedTestsSha256 = RedSha };
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, Capable, failure), default))).Error.Should().Be("unexpected_measured_failure");
        (await Bridge(b => b.StartAsync(Start(DesktopDebugPolicy.WorkflowId, Capable, failure with { TestsFailed = 0 }), default))).Error.Should().Be("no_measured_failure");
        var plain = await Bridge(b => b.StartAsync(Start(DesktopDebugPolicy.WorkflowId, null), default));
        Execute(plain.Value!, DesktopDebugPolicy.Intake).Brief.Should().NotContain("Handed over");
    }

    [Test]
    public async Task Another_workflow_refuses_a_dispute()
    {
        var r = Value(await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, Capable), default)));
        (await SendAsync(r, C.Plan, Dispute("rf-0000000000000001"))).Error.Should().Be("unexpected_dispute");
    }

    /// <summary>The kill comes after the stop was accepted and before it was saved (#914). Turning disputes off first would make it a retry.</summary>
    [Test]
    public async Task An_accepted_stop_the_cell_was_killed_on_ends_the_run_when_a_client_without_disputes_starts_it_again()
    {
        const string runId = "run-stop-killed";
        var r = await AskedAsync(Start(P.WorkflowId, Capable, runId: runId));
        string before;
        using (var scope = _provider.CreateScope())
        {
            before = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Serialize(await StoredAsync(r.ElsaInstanceId));
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("killed");
            await FluentActions.Awaiting(() => bridge.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
                WaitId = Wait(r).WaitId, Choice = "abort", AnsweredBy = AnsweredBy.User, Capabilities = Capable,
            }, default)).Should().ThrowAsync<InvalidOperationException>();
        }
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var saved = (await store.FindAsync(new WorkflowInstanceFilter { Id = r.ElsaInstanceId }))!;
            saved.WorkflowState = scope.ServiceProvider.GetRequiredService<IWorkflowStateSerializer>().Deserialize(before);
            await store.SaveAsync(saved);
        }
        _fence.HasStoredInput(r.ElsaInstanceId).Should().BeTrue();

        var again = Value(await Bridge(b => b.StartAsync(Start(P.WorkflowId, Older, runId: runId), default)));
        again.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be(P.RefusalDisputed);
        _fence.HasStoredInput(r.ElsaInstanceId).Should().BeFalse();
        (await StoredAsync(r.ElsaInstanceId)).Status.Should().Be(Elsa.Workflows.WorkflowStatus.Finished);
    }

    // ── older clients and flows ─────────────────────────────────────────

    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task Without_the_capability_or_routes_the_run_is_as_before(bool capability, bool routes)
    {
        if (!routes) await SeedAsync(SampleFlowCell.Flow(P.WorkflowId));
        var r = await RefusedAsync(capability ? Capable : Older);
        Execute(r, P.Green).Refusal.Should().BeNull();
        JsonSerializer.Serialize(r).Should().NotContain("refusal");
        r = await NextAsync(r, P.Green, Edited(11));
        r = await NextAsync(r, P.Green, Edited(12));
        Wait(r).ReasonCode.Should().Be("red_tests_edited", "three refusals ask today's question");
        (await EventsAsync(r.ElsaInstanceId)).Should().NotContain(e => e.Kind.StartsWith("refusal.", StringComparison.Ordinal));
    }

    /// <summary>A run that was stored before engine 22 has neither the state fields nor the property.</summary>
    [Test]
    public async Task A_run_started_on_an_older_engine_finishes()
    {
        await SeedAsync(SampleFlowCell.Flow(P.WorkflowId));
        var r = await RefusedAsync(Older);
        await EditStateAsync(r.ElsaInstanceId, s =>
        {
            foreach (var name in new[] { "RefusalRoutes", "RefusalDisputeSupported", "InstanceKey", "Refusal", "Disputed", "LastMeasured", "DebugFact" })
                s.Remove(s.Select(p => p.Key).FirstOrDefault(k => string.Equals(k, name, StringComparison.OrdinalIgnoreCase)) ?? name);
        });
        r = await NextAsync(r, P.Green, Passing(P.Green, 12));
        r = await NextAsync(r, P.Refactor, Passing(P.Refactor, 13));
        r = await NextAsync(r, P.Verify, Passing(P.Verify, 14));
        r = await NextAsync(r, P.SelfReview, Passing(P.SelfReview, 15, approved: true));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
    }

    // ── a client that stops supporting it ───────────────────────────────

    public enum Lost { StartAgain, NextStep, Respond }

    [TestCase(Lost.StartAgain, true)]
    [TestCase(Lost.StartAgain, false)]
    [TestCase(Lost.NextStep, false)]
    [TestCase(Lost.Respond, true)]
    public async Task An_open_dispute_ends_as_a_normal_retry_when_the_client_loses_the_capability(Lost how, bool asked)
    {
        var start = Start(P.WorkflowId, Capable);
        var r = asked ? await AskedAsync(start) : await DisputedAsync(start);
        var next = how switch
        {
            Lost.StartAgain => await Bridge(b => b.StartAsync(Start(P.WorkflowId, Older, runId: start.RunId), default)),
            Lost.NextStep => await SendAsync(r, P.VerifyRefusal, new StepReceipt { Status = ReceiptStatus.Failed }, Older),
            _ => await AnswerAsync(r, D.RefusalAgreed, AnsweredBy.User, Older),
        };
        next.Ok.Should().BeTrue(next.Error);
        next.Value!.ElsaInstanceId.Should().Be(r.ElsaInstanceId);
        Execute(next.Value!, P.Green);
        JsonSerializer.Serialize(next.Value).Should().NotContain("refusal_");

        // It stays off, and the run goes on.
        var on = await NextAsync(next.Value!, P.Green, Edited(40));
        Execute(on, P.Green).Refusal.Should().BeNull();
        Execute(await NextAsync(on, P.Green, Passing(P.Green, 41)), P.Refactor);
    }

    [Test]
    public async Task Invalid_checks_absent_returns_400_and_preserves_the_current_step()
    {
        var start = Start(P.WorkflowId, Capable);
        var r = await DisputedAsync(start);

        var bad = await SendAsync(
            r,
            P.VerifyRefusal,
            new StepReceipt { Status = ReceiptStatus.Failed, ChecksAbsent = new List<string> { "tests" } },
            Older);
        bad.Ok.Should().BeFalse();
        bad.StatusCode.Should().Be(400);
        bad.Error.Should().Be(DesktopChecksAbsent.InvalidErrorCode);

        // The current step is unchanged.
        var active = (await ActiveAsync()).Runs.Single();
        active.BookmarkToken.Should().Be(r.BookmarkToken);
        active.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(P.VerifyRefusal);
    }

    [Test]
    public async Task A_client_that_loses_the_capability_with_no_dispute_open_just_goes_on()
    {
        var start = Start(P.WorkflowId, Capable);
        var r = await RefusedAsync(start);
        var again = Value(await Bridge(b => b.StartAsync(Start(P.WorkflowId, Older, runId: start.RunId), default)));
        again.BookmarkToken.Should().Be(r.BookmarkToken);
        Execute(again, P.Green).Refusal.Should().BeNull();
        (await ActiveAsync()).Runs.Single().Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.Refusal.Should().BeNull();
        Execute(await NextAsync(again, P.Green, Passing(P.Green, 12)), P.Refactor);
    }

    [Test]
    public async Task A_start_sent_again_by_the_same_client_finds_the_open_dispute()
    {
        var start = Start(P.WorkflowId, Capable);
        var r = await AskedAsync(start);
        var again = Value(await Bridge(b => b.StartAsync(start, default)));
        (Wait(again).WaitId, again.BookmarkToken).Should().Be((Wait(r).WaitId, r.BookmarkToken));
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A_run_is_cancelled_during_a_dispute(bool asked)
    {
        var start = Start(P.WorkflowId, Capable);
        var r = asked ? await AskedAsync(start) : await DisputedAsync(start);
        Value(await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId }, default)))
            .Decision.Should().BeOfType<InternalCellDecision.Halt>();
        (await StoredAsync(r.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    // ── a child run ─────────────────────────────────────────────────────

    [Test]
    public async Task A_coding_child_asks_about_a_disputed_refusal_and_nothing_else()
    {
        var (_, c) = await ChildAtGreenAsync(Capable);
        c = await NextAsync(c, P.Green, Edited(10));
        var id = Execute(c, P.Green).Refusal!.RefusalId;
        c = await NextAsync(c, P.Green, Dispute(id, Verification(id, D.Upheld, D.BlobDiffers, D.RefusalAgreed)));
        Wait(c).ReasonCode.Should().Be(P.RefusalDisputed);
        // A client that restarts finds the waiting child, with what it needs to answer it, under its parent.
        var parent = (await ActiveAsync()).Runs.Should().ContainSingle().Subject;
        parent.ChildStates!.Single().State.Should().Be(ChildRunState.WaitingForPerson);
        var listed = parent.Children!.Single();
        (listed.ElsaInstanceId, listed.BookmarkToken, listed.WaitingFor).Should().Be((c.ElsaInstanceId, c.BookmarkToken, "human"));
        listed.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Which.Wait.Should().BeEquivalentTo(Wait(c));
        c = Value(await AnswerAsync(c, D.RefusalAgreed, AnsweredBy.Auto));
        c = await NextAsync(c, P.Green, Edited(30));
        c = await NextAsync(c, P.Green, Edited(31));
        c.Decision.Should().BeOfType<InternalCellDecision.Escalate>("its other questions stay the parent's");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A_childs_dispute_ends_when_the_client_loses_the_capability(bool byTheParent)
    {
        var start = Start(C.RootWorkflowId, Capable);
        var (_, c) = await ChildAtGreenAsync(start);
        c = await NextAsync(c, P.Green, Edited(10));
        var id = Execute(c, P.Green).Refusal!.RefusalId;
        c = await NextAsync(c, P.Green, Dispute(id, Verification(id, D.Upheld, D.BlobDiffers, D.RefusalAgreed)));

        // A parent that waits for its children has no step to answer a start with; the client goes on from the active list.
        if (byTheParent) await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, Older, runId: start.RunId), default));
        else Execute(Value(await AnswerAsync(c, D.RefusalAgreed, AnsweredBy.User, Older)), P.Green);
        var child = (await ActiveAsync()).Runs.Single().Children.Should().ContainSingle().Subject;
        // A child cannot ask, so it is back at its step.
        (child.ElsaInstanceId, child.StageId).Should().Be((c.ElsaInstanceId, P.Green));
        var on = new InternalCellDirectiveResponse
        {
            ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = child.BookmarkToken!, WorkflowVersion = "x", PackVersion = "x", Decision = c.Decision,
        };
        on = await NextAsync(on, P.Green, Edited(30));
        Execute(on, P.Green).Refusal.Should().BeNull();
        Execute(await NextAsync(on, P.Green, Passing(P.Green, 30)), P.Refactor);
    }

    [TestCase("tenant-a", "seat-2")]
    [TestCase("tenant-b", Seat)]
    public async Task Nobody_else_sees_or_answers_a_childs_disputed_refusal(string tenant, string seat)
    {
        var (_, c) = await ChildAtGreenAsync(Capable);
        c = await NextAsync(c, P.Green, Edited(10));
        var id = Execute(c, P.Green).Refusal!.RefusalId;
        c = await NextAsync(c, P.Green, Dispute(id, Verification(id, D.Upheld, D.BlobDiffers, D.RefusalAgreed)));

        var other = new InternalCaller { TenantId = tenant, SeatId = seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
        Value(await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = other }, default))).Runs.Should().BeEmpty();
        // Also with a list of capabilities, which could otherwise end the dispute.
        foreach (var capabilities in new[] { null, Older })
        {
            (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run", Caller = other, ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken,
                WaitId = Wait(c).WaitId, Choice = D.RefusalAgreed, AnsweredBy = AnsweredBy.User, Capabilities = capabilities,
            }, default))).StatusCode.Should().Be(404);
            (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run", Caller = other, ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken,
                StepSeq = 1, StageId = P.Green, Receipt = Edited(11), Capabilities = capabilities,
            }, default))).StatusCode.Should().Be(404);
        }
        (await Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = other, ElsaInstanceId = c.ElsaInstanceId }, default))).StatusCode.Should().Be(404);
        // The question is still open for its owner.
        Execute(Value(await AnswerAsync(c, D.RefusalAgreed, AnsweredBy.User)), P.Green);
    }

    [Test]
    public async Task A_dispute_the_client_makes_itself_goes_through_in_one_receipt()
    {
        var r = await RefusedAsync();
        var id = Execute(r, P.Green).Refusal!.RefusalId;
        Execute(await NextAsync(r, P.Green, Dispute(id, Verification(id, D.Lifted, D.BlobEqual, D.RefusalWrong))), P.Refactor);
    }

    // ── the flows a refusal can start ───────────────────────────────────

    private const string ToolFlow = "tool-availability", QuestionFlow = "requirement-question", FlowStage = "refusal_flow";
    private const string FlowRoutes = """
        {"refusal_agreed":"same_stage","requirement_unclear":"flow:requirement-question","tool_missing":"flow:tool-availability"}
        """;
    private static readonly List<string> WithFlows = Capable.Append("refusal_flows").ToList();

    /// <summary>Made up: one step whose result is how the flow ends, or a question first. After <c>ask_next</c> a second step says how it ends.</summary>
    private static BrainFlowFile Made(string id, string codes, string inputs, string stop = "complete", int engine = 22)
    {
        var all = codes.Split(' ');
        JsonObject End(string code) => new() { ["end"] = code };
        var routes = new JsonObject(all.Select(c => KeyValuePair.Create(c, (JsonNode?)End(c))))
        {
            ["give_up"] = "escalate", ["failed"] = "escalate",
            ["ask"] = new JsonObject { ["ask"] = new JsonObject { ["choices"] = new JsonObject { ["yes"] = End(all[^1]), ["no"] = "halt" } } },
            ["ask_next"] = new JsonObject { ["ask"] = new JsonObject { ["answers"] = "orchestrator", ["choices"] = new JsonObject { ["on"] = new JsonObject { ["goto"] = "close" } } } },
        };
        routes["ask_twice"] = new JsonObject { ["ask"] = new JsonObject { ["choices"] = new JsonObject { ["on"] = "next" } } };
        var spec = new JsonObject
        {
            ["outcomes"] = new JsonObject(all.Select(c => KeyValuePair.Create(c, (JsonNode?)(c == all[^1] ? stop : "complete")))),
            ["stages"] = new JsonArray(new JsonObject
            {
                ["stage_id"] = "look", ["title"] = "Look", ["role"] = "developer", ["kind"] = "work", ["max_retries"] = 0,
                ["result"] = JsonSerializer.SerializeToNode(all.Append("give_up").Append("ask").Append("ask_next").Append("ask_twice")), ["routes"] = routes,
            }, new JsonObject
            {
                ["stage_id"] = "confirm", ["title"] = "Confirm", ["role"] = "developer", ["kind"] = "gate",
                ["routes"] = new JsonObject { ["pass"] = "next", ["denied"] = "halt", ["timed_out"] = stop == "complete" ? "halt" : End(all[^1]) },
            }, new JsonObject
            {
                ["stage_id"] = "close", ["title"] = "Close", ["role"] = "developer", ["kind"] = "work", ["max_retries"] = 0,
                ["result"] = JsonSerializer.SerializeToNode(all), ["routes"] = new JsonObject(all.Select(c => KeyValuePair.Create(c, (JsonNode?)End(c)))),
            }),
        };
        var contract = JsonSerializer.Serialize(new
        {
            inputs = inputs.Split(' ').Select(i => new { name = i, meaning = "Made up.", required = true }),
            outputs = new[] { new { name = "result", meaning = "How it ended.", codes = all } },
        });
        return SampleSubFlows.File(id, spec.ToJsonString(), contract, change: json => json["requires"]!["engine"] = $">={engine}");
    }

    private static BrainFlowFile Tool(string stop = "complete") => Made(ToolFlow, "available alternative not_available proceed_without stopped_by_person", "tool why needed_for checks from_run_id missing_code", stop);
    /// <summary>The same at engine 23, where the choice at <c>ask</c> is to install the tool.</summary>
    private static BrainFlowFile InstallTool(string stop = "complete", int engine = 23) => Made(ToolFlow, "available stopped_by_person install_requested", "tool why needed_for checks from_run_id missing_code", stop, engine);
    private static BrainFlowFile Question() => Made(QuestionFlow, "answered declined", "question_code question subject_refs from_run_id");

    private static BrainFlowFile CodingWithFlows(int engine = 22)
    {
        var coding = CodingWithRoutes(FlowRoutes, engine);
        var root = JsonNode.Parse(coding.Json)!;
        var flows = root["requires"]!["flows"] as JsonObject ?? new JsonObject();
        root["requires"]!["flows"] = flows;
        (flows[ToolFlow], flows[QuestionFlow]) = ("^1.0.0", "^1.0.0");
        return BrainFlowCatalog.Parse(root.ToJsonString(), coding.Path);
    }

    private Task SeedFlowsAsync(params BrainFlowFile[] children) => SeedFlowsAsync(22, children);

    private Task SeedFlowsAsync(int codingEngine, params BrainFlowFile[] children)
        => SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Where(f => f.FlowId != P.WorkflowId).Append(CodingWithFlows(codingEngine)).Concat(children).ToArray());

    private void SwitchOff(string id)
    {
        var store = _provider.GetRequiredService<Tamma.ElsaServer.BrainFlows.Store.BrainFlowStoreState>();
        store.Activate(store.Active! with { Index = store.Active.Index with { Disabled = new HashSet<string> { id } } });
    }

    private static StepReceipt ToolDispute(string id, string? tool = null)
    {
        var check = Verification(id, D.Upheld, D.CommandNotFound, D.RefusalAgreed, D.ToolMissing);
        return Dispute(id, check with { Facts = new() { check.Facts[0] with { ToolSha256 = tool } } });
    }

    /// <summary>Takes a run at green to the question about its missing tool, and picks that.</summary>
    private async Task<InternalCellDirectiveResponse> ToolMissingAsync(InternalCellDirectiveResponse green, AnsweredBy by = AnsweredBy.Auto, string? tool = null)
    {
        var r = await NextAsync(green, P.Green, Edited(10));
        r = await NextAsync(r, P.Green, ToolDispute(Execute(r, P.Green).Refusal!.RefusalId, tool));
        return Value(await AnswerAsync(r, D.ToolMissing, by));
    }

    private async Task<InternalCellDirectiveResponse> GreenAsync(InternalCellStartRequest? start = null)
        => await ToGreenAsync(Value(await Bridge(b => b.StartAsync(start ?? Start(P.WorkflowId, WithFlows), default))));

    private static InternalChildSpawn Spawned(InternalCellDirectiveResponse r)
    {
        var body = r.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body;
        body.StageId.Should().Be(FlowStage);
        return body.Children.Single();
    }

    private static StepReceipt Look(string result) => new() { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = result };

    private static InternalCellDirectiveResponse At(InternalChildSpawn c) => new()
    {
        ElsaInstanceId = c.ElsaInstanceId, BookmarkToken = c.BookmarkToken, WorkflowVersion = "x", PackVersion = "x", Decision = new InternalCellDecision.Execute(c.Step),
    };

    /// <summary>The receipt that brings a flow's result to the run: one that counts (null), one with a word that refuses it, or one sent as failed.</summary>
    private static StepReceipt Join(string? how) => how == SentFailed
        ? new() { Status = ReceiptStatus.Failed }
        : new() { Status = ReceiptStatus.Succeeded, Result = "available", Notes = how };

    private const string SentFailed = "sent as failed";

    private Task<BrainCellResult<InternalCellDirectiveResponse>> JoinAsync(InternalCellDirectiveResponse parent, string childId, ChildOutcome outcome, string? how = null)
        => Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = parent.ElsaInstanceId, BookmarkToken = parent.BookmarkToken, StepSeq = 1, StageId = FlowStage,
            Receipt = Join(how),
            Children = new() { new InternalChildResult { ElsaInstanceId = childId, Outcome = outcome } },
        }, default));

    private async Task<InternalCellDirectiveResponse> FlowEndsAsync(InternalCellDirectiveResponse parent, string result, ChildOutcome outcome = ChildOutcome.Completed)
    {
        var child = Spawned(parent);
        await NextAsync(At(child), "look", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = result });
        return Value(await JoinAsync(parent, child.ElsaInstanceId, outcome));
    }

    [Test]
    public void A_version_that_routes_to_a_flow_lists_it_in_its_requires()
    {
        Problems(CodingWithRoutes(FlowRoutes)).Should().Contain(BrainFlowValidator.InvalidRefusalRoutes);
        Problems(CodingWithFlows()).Should().Equal(Problems(SampleFlowCell.Flow(P.WorkflowId)));
    }

    [Test]
    public void A_flow_that_a_refusal_starts_is_left_out_when_it_needs_a_higher_engine_than_the_coding_version()
    {
        IReadOnlyList<BrainFlowSubflows.RefusedFlow> Check(int engine, params BrainFlowFile[] tools)
            => BrainFlowSubflows.Check(tools.Append(CodingWithFlows(engine)).Append(Question()).ToArray()).Refused;
        var above = InstallTool() with { Version = FlowSemVer.Parse("1.1.0") };
        var refused = Check(22, Tool(), above).Should().ContainSingle().Subject;
        refused.File.Key.Should().Be($"{ToolFlow}@1.1.0");
        refused.Problems.Should().Equal(new BrainFlowProblem(BrainFlowValidator.NeedsEngineAboveCaller,
            $"{ToolFlow}@1.1.0 needs engine 23, but {CodingWithFlows().Key}, which takes it by its range, declares engine 22"));
        Check(23, Tool(), above).Should().BeEmpty();
        Check(22, Tool()).Should().BeEmpty();
    }

    [Test]
    public void A_refusal_route_to_a_flow_that_the_version_does_not_list_does_not_count()
    {
        var coding = CodingWithRoutes(Routes);
        D.ReadRoutes(Routes)![D.RealBug].Should().Be("flow:desktop-debug");
        coding.Subflows.Should().NotContainKey("desktop-debug", "the client starts debugging, not this run");
        var debug = SampleFlowCell.Flow("desktop-debug") with { RequiresEngine = 23 };
        BrainFlowSubflows.Check(new[] { coding, debug }).Refused.Should().BeEmpty();

        // The same two do count once the version lists it: the cell then resolves it when a run starts.
        var listed = coding with { Subflows = new Dictionary<string, FlowVersionRange> { ["desktop-debug"] = FlowVersionRange.Parse("^1.0.0") } };
        BrainFlowSubflows.Check(new[] { listed, debug }).Refused.Should().ContainSingle().Which.File.Key.Should().Be(debug.Key);
    }

    [TestCase("available", ChildOutcome.Completed, true)]
    [TestCase("proceed_without", ChildOutcome.Completed, true)]
    [TestCase("give_up", ChildOutcome.Escalated, false)]
    public async Task A_missing_tool_starts_its_flow_and_the_run_goes_on_at_the_same_stage(string result, ChildOutcome outcome, bool noted)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var child = Spawned(r);
        child.WorkflowId.Should().Be(ToolFlow);
        child.Inputs.Should().Contain("needed_for", "green").And.Contain("missing_code", "exit_127").And.ContainKey("from_run_id").And.HaveCount(3);
        // A client that restarts finds the flow under its run.
        var run = (await ActiveAsync()).Runs.Should().ContainSingle().Subject;
        (run.StageId, run.WaitingFor, run.Children!.Single().ElsaInstanceId).Should().Be((FlowStage, "children", child.ElsaInstanceId));
        var stored = await StoredAsync(child.ElsaInstanceId);
        JsonSerializer.Serialize(stored).Should().NotContain(ClaimText).And.NotContain("Export the orders");

        r = await FlowEndsAsync(r, result, outcome);
        var step = Execute(r, P.Green);
        if (noted) step.Brief.Should().Contain(result);
        step.Refusal!.DisputeAllowed.Should().BeFalse();
        Execute(await NextAsync(r, P.Green, Passing(P.Green, 41)), P.Refactor);
    }

    [Test]
    public async Task Not_available_asks_the_person()
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await FlowEndsAsync(await ToolMissingAsync(await GreenAsync()), "not_available");
        Wait(r).ReasonCode.Should().Be(P.RefusalDisputed);
        (await AnswerAsync(r, D.RefusalAgreed, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        Execute(Value(await AnswerAsync(r, D.ToolMissing, AnsweredBy.User)), P.Green);
    }

    // What the flow's own record says holds, whatever the receipt says that brings it to the run. Such a receipt can only take away a good result.

    [Test]
    public async Task Not_available_asks_the_person_whatever_the_receipt_says([Values(null, "step.failed", "sub_flow.a_new_word", SentFailed)] string? how)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var flow = At(Spawned(r));
        await NextAsync(flow, "look", Look("not_available"));
        r = Value(await JoinAsync(r, flow.ElsaInstanceId, ChildOutcome.Completed, how));
        Wait(r).ReasonCode.Should().Be(P.RefusalDisputed);
        (await AnswerAsync(r, D.RefusalAgreed, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        Execute(Value(await AnswerAsync(r, D.ToolMissing, AnsweredBy.User)), P.Green);
    }

    [Test]
    public async Task The_persons_stop_ends_the_run_whatever_the_receipt_says([Values(null, "step.failed", "sub_flow.a_new_word", SentFailed)] string? how, [Values] bool byPerson)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var at = At(Spawned(r));
        if (byPerson) await AnswerAsync(await NextAsync(at, "look", Look("ask")), "yes", AnsweredBy.User);
        else await NextAsync(at, "look", Look("stopped_by_person"));
        r = Value(await JoinAsync(r, at.ElsaInstanceId, ChildOutcome.Completed, how));
        if (byPerson) r.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
        else Execute(r, P.Green);
    }

    /// <summary>The client took its support for these flows back after the person had answered.</summary>
    [Test]
    public async Task The_persons_stop_ends_the_run_also_after_a_cut_off_request([Values] bool disputes, [Values] bool child, [Values] bool joined)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(child ? (await ChildAtGreenAsync(WithFlows)).Child : await GreenAsync());
        var at = At(Spawned(r));
        await AnswerAsync(await NextAsync(at, "look", Look("ask")), "yes", AnsweredBy.User);
        var now = disputes ? Capable : Older;
        await CutOffAsync(r, now);
        if (joined) await JoinAsync(r, at.ElsaInstanceId, ChildOutcome.Completed);
        else await SendAsync(r, FlowStage, Look("available"), now);
        await ShouldBeStoppedAsync(r, child);
    }

    /// <summary>A coding run below an issue ends as cancelled, which stops the issue too.</summary>
    private async Task ShouldBeStoppedAsync(InternalCellDirectiveResponse r, bool child)
    {
        var coding = await StoredAsync(r.ElsaInstanceId);
        var at = DesktopStepMailbox.Read(coding.Properties[DesktopStepMailbox.DirectiveProperty])!;
        (coding.Status, at.Kind, at.ReasonCode).Should().Be(child
            ? (WorkflowStatus.Finished, DesktopDirectiveKinds.Halt, "cancelled") : (WorkflowStatus.Finished, DesktopDirectiveKinds.Escalate, P.RefusalDisputed));
    }

    /// <summary>
    /// The flow had ended before the client went on without the support, in one request and at once. What the person stopped is stopped. All else
    /// the flow brought counts for nothing there, also where that is <c>not_available</c>.
    /// </summary>
    [Test]
    public async Task A_stop_on_record_holds_when_the_client_goes_on_without_the_support(
        [Values("stop", "not_available", "available")] string ending, [Values] bool child, [Values] bool disputes, [Values("start", "step", "flow")] string by)
    {
        await SeedFlowsAsync(Tool(), Question());
        var start = Start(child ? C.RootWorkflowId : P.WorkflowId, WithFlows);
        var r = await ToolMissingAsync(child ? (await ChildAtGreenAsync(start)).Child : await GreenAsync(start));
        var flow = At(Spawned(r));
        if (ending == "stop") await AnswerAsync(await NextAsync(flow, "look", Look("ask")), "yes", AnsweredBy.User);
        else await NextAsync(flow, "look", Look(ending));

        var now = disputes ? Capable : Older;
        if (by == "start") await Bridge(b => b.StartAsync(Start(start.WorkflowId, now, runId: start.RunId), default));
        else if (by == "step") await SendAsync(r, FlowStage, Look("available"), now);
        else await SendAsync(flow, "look", Look("available"), now);

        if (ending == "stop")
        {
            await ShouldBeStoppedAsync(r, child);
            return;
        }
        var coding = await StoredAsync(r.ElsaInstanceId);
        var at = DesktopStepMailbox.Read(coding.Properties[DesktopStepMailbox.DirectiveProperty])!;
        (coding.Status, at.Kind, at.StageId).Should().Be((WorkflowStatus.Running, DesktopDirectiveKinds.Execute, P.Green));
        at.StepJson.Should().NotContain("(available)");
    }

    /// <summary>
    /// The person's answer in the flow was accepted between the moment the support was taken off and the end of the flow, and the cell was cut
    /// off before it carried the answer out. A stop is a stop. Any other answer only leads to the flow's next question, which ends as always.
    /// </summary>
    [Test]
    public async Task An_answer_accepted_in_the_flow_while_the_support_is_taken_off_is_carried_out_first([Values] bool stop, [Values] bool child, [Values] bool disputes)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(child ? (await ChildAtGreenAsync(WithFlows)).Child : await GreenAsync());
        var asked = await NextAsync(At(Spawned(r)), "look", Look(stop ? "ask" : "ask_twice"));
        using (var scope = _provider.CreateScope())
        {
            var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
            bridge.AfterSupportTakenOffForTesting = () =>
            {
                Task other;
                // Another request: it has none of this one's locks.
                using (ExecutionContext.SuppressFlow()) other = Task.Run(() => AcceptOnlyAsync(asked, stop ? "yes" : "on"));
                other.GetAwaiter().GetResult();
            };
            await bridge.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
                StepSeq = 1, StageId = FlowStage, Receipt = Look("available"), Capabilities = disputes ? Capable : Older,
            }, default);
        }
        var flow = await StoredAsync(asked.ElsaInstanceId);
        (flow.Status, flow.SubStatus).Should().Be((WorkflowStatus.Finished, stop ? WorkflowSubStatus.Finished : WorkflowSubStatus.Cancelled));
        _fence.HasStoredInput(asked.ElsaInstanceId).Should().BeFalse();
        if (stop) await ShouldBeStoppedAsync(r, child);
        else (await StoredDirectiveAsync(r)).Should().Match<DesktopStepDirective>(d => d.Kind == DesktopDirectiveKinds.Execute && d.StageId == P.Green);
    }

    /// <summary>The person cancels everything, so an answer that was still to be carried out in the flow changes nothing: it ends as cancelled.</summary>
    [Test]
    public async Task A_person_who_cancels_ends_a_flow_with_an_accepted_answer_as_cancelled()
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var asked = await NextAsync(At(Spawned(r)), "look", Look("ask"));
        await AcceptOnlyAsync(asked, "yes");
        Value(await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId }, default)));
        (await StoredAsync(asked.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
        (await StoredAsync(r.ElsaInstanceId)).SubStatus.Should().Be(WorkflowSubStatus.Cancelled);
    }

    /// <summary>The cell takes the person's answer and is cut off before it carries it out.</summary>
    private async Task AcceptOnlyAsync(InternalCellDirectiveResponse asked, string choice)
    {
        using var scope = _provider.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        bridge.AfterBookmarkClaimForTesting = () => throw new InvalidOperationException("cut off");
        await FluentActions.Awaiting(() => bridge.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = asked.ElsaInstanceId, BookmarkToken = asked.BookmarkToken,
            WaitId = Wait(asked).WaitId, Choice = choice, AnsweredBy = AnsweredBy.User, Capabilities = WithFlows,
        }, default)).Should().ThrowAsync<InvalidOperationException>();
        _fence.HasStoredInput(asked.ElsaInstanceId).Should().BeTrue();
    }

    private async Task<DesktopStepDirective> StoredDirectiveAsync(InternalCellDirectiveResponse r)
        => DesktopStepMailbox.Read((await StoredAsync(r.ElsaInstanceId)).Properties[DesktopStepMailbox.DirectiveProperty])!;

    /// <summary>The store says that another run is below this one's flow, and that run's own record does not. Neither it nor what it started is touched.</summary>
    [Test]
    public async Task A_run_that_does_not_name_this_parent_is_left_alone_with_all_below_it([Values] bool cancel)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync(Start(P.WorkflowId, WithFlows, runId: "run")));
        var other = await ToolMissingAsync(await GreenAsync(Start(P.WorkflowId, WithFlows, runId: "other")));
        using (var scope = _provider.CreateScope())
        {
            var store = scope.ServiceProvider.GetRequiredService<IWorkflowInstanceStore>();
            var saved = (await store.FindAsync(new WorkflowInstanceFilter { Id = other.ElsaInstanceId }))!;
            saved.ParentWorkflowInstanceId = saved.WorkflowState.ParentWorkflowInstanceId = Spawned(r).ElsaInstanceId;
            await store.SaveAsync(saved);
        }
        var before = (await StoredAsync(other.ElsaInstanceId)).Properties[ElsaBrainCellBridgeService.PropRefusalFlows].ToString();

        if (cancel) Value(await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId }, default)));
        else await SendAsync(r, FlowStage, Look("available"), Older);

        (await StoredAsync(Spawned(r).ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        var left = await StoredAsync(other.ElsaInstanceId);
        (left.Status, left.Properties[ElsaBrainCellBridgeService.PropRefusalFlows].ToString()).Should().Be((WorkflowStatus.Running, before));
        (await StoredAsync(Spawned(other).ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
    }

    /// <summary>A flow that names a good result as an escalation did not complete, so nothing is made of it. The person who chose it is asked.</summary>
    [Test]
    public async Task A_good_result_of_a_flow_that_escalated_is_not_used([Values(null, "step.failed", SentFailed)] string? how)
    {
        await SeedFlowsAsync(23, InstallTool(stop: "escalate"), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var at = At(Spawned(r));
        await AnswerAsync(await NextAsync(at, "look", Look("ask")), "yes", AnsweredBy.User);
        r = Value(await JoinAsync(r, at.ElsaInstanceId, ChildOutcome.Escalated, how));
        Wait(r).ReasonCode.Should().Be(P.RefusalDisputed);
        (await AnswerAsync(r, D.ToolMissing, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
    }

    /// <summary>No advice comes of it. That no tool is vouched for either is tested with the policy.</summary>
    [Test]
    public async Task A_good_result_is_not_used_when_the_receipt_does_not_count(
        [Values("available", "alternative", "proceed_without")] string result, [Values("step.failed", "sub_flow.a_new_word", SentFailed)] string how)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var flow = At(Spawned(r));
        await NextAsync(flow, "look", Look(result));
        r = Value(await JoinAsync(r, flow.ElsaInstanceId, ChildOutcome.Completed, how));
        Execute(r, P.Green).Brief.Should().NotContain(result);
    }

    /// <summary>The person had answered, and the answer could not be used: they are asked, and the question does not say more than is known.</summary>
    [TestCase("step.failed", AnsweredBy.User, true)]
    [TestCase(SentFailed, AnsweredBy.User, true)]
    [TestCase("step.failed", AnsweredBy.Auto, false)]
    [TestCase(null, AnsweredBy.User, false)]
    public async Task A_person_who_answered_in_the_flow_is_asked_when_the_receipt_does_not_count(string? how, AnsweredBy by, bool asked)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var at = Value(await AnswerAsync(await NextAsync(At(Spawned(r)), "look", Look("ask_next")), "on", by));
        await NextAsync(at, "close", Look("proceed_without"));
        r = Value(await JoinAsync(r, at.ElsaInstanceId, ChildOutcome.Completed, how));
        if (!asked)
        {
            Execute(r, P.Green);
            return;
        }
        var wait = Wait(r);
        (wait.ReasonCode, wait.Question!.Contains("not available"), wait.Question.Contains("could not be used")).Should().Be((P.RefusalDisputed, false, true));
        (await AnswerAsync(r, D.ToolMissing, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        // It ends: the person's answer goes to the stage and starts no second flow.
        Execute(Value(await AnswerAsync(r, D.ToolMissing, AnsweredBy.User)), P.Green);
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A_flow_that_waits_for_the_person_shows_its_question_and_its_cancel_is_a_normal_retry(bool cancelled)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var child = Spawned(r);
        var asked = await NextAsync(At(child), "look", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer, Result = "ask" });
        asked.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>();
        (await ActiveAsync()).Runs.Single().Children!.Single().WaitingFor.Should().Be("human");
        if (cancelled) Value(await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = child.ElsaInstanceId }, default)));
        else Value(await AnswerAsync(asked, "no", AnsweredBy.User));
        Execute(Value(await JoinAsync(r, child.ElsaInstanceId, ChildOutcome.Halted)), P.Green);
    }

    /// <summary>Only the person's choice that itself ends the flow makes it their stop: no answer before a step or an expiry does.</summary>
    [TestCase("ask", "yes", AnsweredBy.User, null, true)]
    [TestCase(null, null, null, "look", false)]
    [TestCase("ask_next", "on", AnsweredBy.User, "close", false)]
    [TestCase("ask_next", "on", AnsweredBy.Auto, "close", false)]
    public async Task A_stop_ends_the_run_only_when_the_person_gave_it(string? question, string? choice, AnsweredBy? by, string? stoppedAt, bool ends)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var at = At(Spawned(r));
        if (question is not null) at = Value(await AnswerAsync(await NextAsync(at, "look", Look(question)), choice!, by!.Value));
        if (stoppedAt is not null) await NextAsync(at, stoppedAt, Look("stopped_by_person"));
        r = Value(await JoinAsync(r, at.ElsaInstanceId, ChildOutcome.Completed));
        if (ends) r.Decision.Should().BeOfType<InternalCellDecision.Escalate>();
        else Execute(r, P.Green);
    }

    /// <summary>
    /// Only the person's own choice to install counts, and only for a coding version that needs engine 23 itself.
    /// </summary>
    [TestCase(23, "ask", "yes", AnsweredBy.User, null, true)]
    [TestCase(23, null, null, null, "look", false)]
    [TestCase(23, "ask_next", "on", AnsweredBy.User, "close", false)]
    [TestCase(23, "ask_next", "on", AnsweredBy.Auto, "close", false)]
    [TestCase(22, "ask", "yes", AnsweredBy.User, null, false)]
    public async Task An_install_goes_back_to_the_stage_only_when_the_person_chose_it(int engine, string? question, string? choice, AnsweredBy? by, string? endedAt, bool noted)
    {
        foreach (var child in new[] { false, true })
        {
            await SeedFlowsAsync(engine, InstallTool(engine: engine), Question());
            var r = await ToolMissingAsync(child ? (await ChildAtGreenAsync(WithFlows)).Child : await GreenAsync());
            var at = At(Spawned(r));
            if (question is not null)
            {
                at = await NextAsync(at, "look", Look(question));
                // A choice that ends the flow is never the Orchestrator's.
                if (endedAt is null) (await AnswerAsync(at, choice!, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
                at = Value(await AnswerAsync(at, choice!, by!.Value));
            }
            if (endedAt is not null) await NextAsync(at, endedAt, Look("install_requested"));
            DesktopStepMailbox.Read((await StoredAsync(at.ElsaInstanceId)).Properties[DesktopStepMailbox.DirectiveProperty])!.FlowOutcome.Should().Be("install_requested");
            r = Value(await JoinAsync(r, at.ElsaInstanceId, ChildOutcome.Completed));
            var step = Execute(r, P.Green);
            step.Brief!.Contains("install_requested").Should().Be(noted);
            step.Refusal!.DisputeAllowed.Should().BeFalse();
            Execute(await NextAsync(r, P.Green, Passing(P.Green, 41)), P.Refactor);
        }
    }

    /// <summary>
    /// A tool an agent said can be used is missing again: only the person is asked. It stays an agent's word when the Orchestrator told it to look again,
    /// but not when a person did. Another run, another tool and a coding version below engine 23 start the flow.
    /// </summary>
    [TestCase(23, null, true)]
    [TestCase(23, AnsweredBy.Auto, true)]
    [TestCase(23, AnsweredBy.User, false)]
    [TestCase(22, null, false)]
    public async Task A_tool_that_is_missing_again_goes_to_the_person(int engine, AnsweredBy? lookAgain, bool skipped)
    {
        var tool = new string('1', 64);
        foreach (var child in new[] { false, true })
        {
            await SeedFlowsAsync(engine, Tool(), Question());
            var r = await ToolMissingAsync(child ? (await ChildAtGreenAsync(WithFlows)).Child : await GreenAsync(), tool: tool);
            var flow = Spawned(r).ElsaInstanceId;
            if (lookAgain is { } by)
            {
                var at = Value(await AnswerAsync(await NextAsync(At(Spawned(r)), "look", Look("ask_next")), "on", by));
                await NextAsync(at, "close", Look("available"));
                r = Value(await JoinAsync(r, flow, ChildOutcome.Completed));
            }
            else r = await FlowEndsAsync(r, "available");
            r = await NextAsync(r, P.Green, Passing(P.Green, 41));

            // At another stage, under another code.
            r = await NextAsync(r, P.Refactor, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, Coding = new CodingReceipt { RedTestsSha256 = RedSha, MeasuredSeq = 42 } });
            var refusal = Execute(r, P.Refactor).Refusal!;
            refusal.Code.Should().NotBe("red_tests_edited");
            var (evidence, id) = (new string('f', 64), "dp-0000000000000002");
            var check = Verification(refusal.RefusalId, D.Upheld, D.CommandNotFound, D.RefusalAgreed, D.ToolMissing);
            check = check with { DisputeId = id, EvidenceSha256 = evidence, MeasuredSeq = 50, Facts = new() { new RefusalFact { Code = D.CommandNotFound, ToolSha256 = tool } } };
            r = await NextAsync(r, P.Refactor, new StepReceipt
            {
                Status = ReceiptStatus.NeedsRevision, Verification = check,
                Dispute = new RefusalDispute { RefusalId = refusal.RefusalId, DisputeId = id, ClaimCode = "tool_missing", EvidenceSha256 = evidence, EvidenceCount = 1 },
            });
            Wait(r).ReasonCode.Should().Be(P.RefusalDisputed);
            var events = DesktopEventLedger.ReadEvents(await StoredAsync(r.ElsaInstanceId)).Where(e => e.Kind == "refusal.flow_skipped").ToList();
            events.Should().HaveCount(skipped ? 1 : 0);
            var answered = await AnswerAsync(r, D.ToolMissing, AnsweredBy.Auto);
            if (skipped) answered.Error.Should().Be("approval_requires_user");
            else Spawned(Value(answered)).WorkflowId.Should().Be(ToolFlow);

            // The list is the run's own.
            Spawned(await ToolMissingAsync(await GreenAsync(Start(P.WorkflowId, WithFlows)), tool: tool));
        }
    }

    /// <summary>The person answered the first question; the second ran out, and that is what ended the flow.</summary>
    [TestCase("stopped_by_person")]
    [TestCase("install_requested")]
    public async Task A_question_that_runs_out_after_the_persons_answer_is_no_choice_of_theirs(string code)
    {
        await SeedFlowsAsync(23, code == "install_requested" ? InstallTool(stop: "escalate") : Tool(stop: "escalate"), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var second = Value(await AnswerAsync(await NextAsync(At(Spawned(r)), "look", Look("ask_twice")), "on", AnsweredBy.User));
        _time.Ahead = TimeSpan.FromDays(400);
        // Too late, so this answer is not one.
        await AnswerAsync(second, "approve", AnsweredBy.User);
        var ended = await StoredAsync(second.ElsaInstanceId);
        DesktopStepMailbox.Read(ended.Properties[DesktopStepMailbox.DirectiveProperty])!.FlowOutcome.Should().Be(code);
        DesktopEventLedger.ReadEvents(ended).Should().Contain(e => e.Kind == DesktopRunEventKinds.HumanWaitExpired);
        _time.Ahead = TimeSpan.Zero;
        Execute(Value(await JoinAsync(r, second.ElsaInstanceId, ChildOutcome.Escalated)), P.Green).Brief.Should().NotContain(code);
    }

    /// <summary>A coding child starts only its refusal flows, so what else its version lists does not stop the issue run, as before.</summary>
    [Test]
    public async Task Another_flow_the_coding_version_lists_does_not_stop_the_issue_run()
    {
        var coding = JsonNode.Parse(CodingWithFlows().Json)!;
        coding["requires"]!["flows"]!["sample-absent"] = "^1.0.0";
        await SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Where(f => f.FlowId != P.WorkflowId)
            .Append(BrainFlowCatalog.Parse(coding.ToJsonString())).Append(Tool()).Append(Question()).ToArray());
        (await Bridge(b => b.StartAsync(Start(P.WorkflowId, WithFlows), default))).Error.Should().Be("subflow_unavailable");
        Spawned(await ToolMissingAsync((await ChildAtGreenAsync(WithFlows)).Child)).WorkflowId.Should().Be(ToolFlow);
    }

    /// <summary>The rule every flow has: what it lists in <c>requires.flows</c> must be there and switched on.</summary>
    [TestCase(P.WorkflowId)]
    [TestCase(C.RootWorkflowId)]
    public async Task A_run_does_not_start_while_a_flow_it_routes_to_is_off_or_missing(string workflowId)
    {
        await SeedFlowsAsync(Tool(), Question());
        SwitchOff(ToolFlow);
        (await Bridge(b => b.StartAsync(Start(workflowId, WithFlows), default))).Error.Should().Be("WORKFLOW.NOT_AVAILABLE");
        await SeedFlowsAsync(Question());
        (await Bridge(b => b.StartAsync(Start(workflowId, WithFlows), default))).Error.Should().Be("subflow_unavailable");
    }

    /// <summary>What only the flow needs of a client is no reason to refuse the coding run of one that never starts it.</summary>
    [Test]
    public async Task What_the_flow_needs_of_a_client_does_not_stop_an_older_one()
    {
        var tool = Tool();
        var json = JsonNode.Parse(tool.Json)!;
        var spec = json["customProperties"]!["tamma:catalogSpec"]!;
        var parsed = JsonNode.Parse(spec.GetValueKind() == JsonValueKind.String ? spec.GetValue<string>() : spec.ToJsonString())!;
        parsed["stages"]![0]!["read_only"] = true;
        json["customProperties"]!["tamma:catalogSpec"] = spec.GetValueKind() == JsonValueKind.String ? parsed.ToJsonString() : parsed;
        await SeedFlowsAsync(BrainFlowCatalog.Parse(json.ToJsonString()), Question());
        // It has the flows, but not what this one needs.
        foreach (var (capabilities, starts) in new[] { (Older, false), (WithFlows, false), (WithFlows.Append(BrainCellCapabilities.ReadOnlySteps).ToList(), true) })
        {
            var start = Start(P.WorkflowId, capabilities);
            var green = await GreenAsync(start);
            if (!BrainCellCapabilities.Has(capabilities, BrainCellCapabilities.RefusalDispute)) continue;
            var r = await ToolMissingAsync(green, AnsweredBy.User);
            if (starts) Spawned(r); else Execute(r, P.Green);
        }
    }

    [Test]
    public async Task A_client_without_the_capability_keeps_the_persons_decision()
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await NextAsync(await GreenAsync(Start(P.WorkflowId, Capable)), P.Green, Edited(10));
        r = await NextAsync(r, P.Green, ToolDispute(Execute(r, P.Green).Refusal!.RefusalId));
        (await AnswerAsync(r, D.ToolMissing, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        Execute(Value(await AnswerAsync(r, D.ToolMissing, AnsweredBy.User)), P.Green);
    }

    [Test]
    public async Task A_coding_child_starts_the_flow_too()
    {
        await SeedFlowsAsync(Tool(), Question());
        var (parent, green) = await ChildAtGreenAsync(WithFlows);
        var c = await ToolMissingAsync(green);
        var flow = Spawned(c);
        (await StoredAsync(flow.ElsaInstanceId)).Properties[ElsaBrainCellBridgeService.PropDepth].ToString().Should().Be("3");
        var listed = (await ActiveAsync()).Runs.Should().ContainSingle().Subject;
        listed.ElsaInstanceId.Should().Be(parent.ElsaInstanceId);
        listed.Children!.Single().Children!.Single().ElsaInstanceId.Should().Be(flow.ElsaInstanceId);
        c = await FlowEndsAsync(c, "alternative");
        Execute(c, P.Green).Brief.Should().Contain("alternative");
        Execute(await NextAsync(c, P.Green, Passing(P.Green, 41)), P.Refactor);
    }

    [Test]
    public async Task A_flow_that_runs_out_of_time_is_a_normal_retry()
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var child = Spawned(r);
        Value(await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = child.ElsaInstanceId, BookmarkToken = child.BookmarkToken,
            ResumeState = ResumeState.Interrupted, Expired = true,
        }, default)));
        Execute(Value(await JoinAsync(r, child.ElsaInstanceId, ChildOutcome.Halted)), P.Green);
    }

    /// <summary>On the third level nothing more can start, so the outcome is the person's.</summary>
    [Test]
    public async Task A_coding_run_on_the_last_level_leaves_the_outcome_to_the_person()
    {
        await SeedFlowsAsync(Tool(), Question());
        var root = Value(await Bridge(b => b.StartAsync(Start(C.RootWorkflowId, WithFlows), default)));
        using (var scope = _provider.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(root.ElsaInstanceId);
            var state = await client.ExportStateAsync();
            state.Properties[ElsaBrainCellBridgeService.PropLevel] = "2";
            await client.ImportStateAsync(state);
        }
        var parent = await NextAsync(root, C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var spawned = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        var r = await NextAsync(await ToGreenAsync(At(spawned)), P.Green, Edited(10));
        r = await NextAsync(r, P.Green, ToolDispute(Execute(r, P.Green).Refusal!.RefusalId));
        (await AnswerAsync(r, D.ToolMissing, AnsweredBy.Auto)).Error.Should().Be("approval_requires_user");
        Execute(Value(await AnswerAsync(r, D.ToolMissing, AnsweredBy.User)), P.Green);
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task A_client_that_can_no_longer_run_the_flow_ends_it_with_the_refusal_standing(bool child, bool disputes)
    {
        await SeedFlowsAsync(Tool(), Question());
        var start = Start(child ? C.RootWorkflowId : P.WorkflowId, WithFlows);
        var r = await ToolMissingAsync(child ? (await ChildAtGreenAsync(start)).Child : await GreenAsync(start));
        var flow = Spawned(r);
        await Bridge(b => b.StartAsync(Start(start.WorkflowId, disputes ? Capable : Older, runId: start.RunId), default));
        (await StoredAsync(flow.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        var run = (await ActiveAsync()).Runs.Single();
        var coding = child ? run.Children!.Single() : run;
        (coding.ElsaInstanceId, coding.StageId, coding.WaitingFor).Should().Be((r.ElsaInstanceId, P.Green, "step"));
    }

    /// <summary>While the flow runs, the client names the flow's run and not the coding run.</summary>
    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, false, true)]
    [TestCase(false, true, true)]
    [TestCase(true, false, true)]
    [TestCase(true, true, true)]
    public async Task A_request_to_the_flow_without_the_capability_ends_the_flow(bool child, bool answers, bool disputes)
    {
        await SeedFlowsAsync(Tool(), Question());
        var start = Start(child ? C.RootWorkflowId : P.WorkflowId, WithFlows);
        var r = await ToolMissingAsync(child ? (await ChildAtGreenAsync(start)).Child : await GreenAsync(start));
        var flow = At(Spawned(r));
        var now = disputes ? Capable : Older;
        if (answers)
        {
            var asked = await NextAsync(flow, "look", Look("ask"));
            // Another seat ends nothing.
            var other = new InternalCaller { TenantId = "tenant-a", SeatId = "seat-2", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };
            (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = "run", Caller = other, ElsaInstanceId = asked.ElsaInstanceId, BookmarkToken = asked.BookmarkToken,
                WaitId = Wait(asked).WaitId, Choice = "yes", AnsweredBy = AnsweredBy.User, Capabilities = now,
            }, default))).StatusCode.Should().Be(404);
            (await StoredAsync(asked.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
            // As for any child that was cancelled: how it ended.
            Value(await AnswerAsync(asked, "yes", AnsweredBy.User, now)).Decision
                .Should().BeOfType<InternalCellDecision.Halt>().Subject.Reason.Code.Should().Be(HaltCode.Cancelled);
        }
        else
        {
            var refused = await SendAsync(flow, "look", Look("available"), now);
            (refused.StatusCode, refused.Error).Should().Be((409, "instance_finished"));
        }
        (await StoredAsync(flow.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        var run = (await ActiveAsync()).Runs.Single();
        var coding = child ? run.Children!.Single() : run;
        (coding.ElsaInstanceId, coding.StageId, coding.WaitingFor).Should().Be((r.ElsaInstanceId, P.Green, "step"));
    }

    /// <summary>The request dies after the support was taken off and before the flow was cancelled.</summary>
    [TestCase("available", true)]
    [TestCase("not_available", true)]
    [TestCase("available", false)]
    [TestCase("not_available", false)]
    public async Task What_the_flow_brings_after_a_cut_off_request_does_not_count(string result, bool disputes)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        await CutOffAsync(r, disputes ? Capable : Older);
        r = await FlowEndsAsync(r, result);
        Execute(r, P.Green).Brief.Should().NotContain("available");
    }

    [TestCase(true)]
    [TestCase(false)]
    public async Task A_cut_off_request_sent_again_finishes_what_it_began(bool toTheFlow)
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        var flow = At(Spawned(r));
        await CutOffAsync(r, Capable);
        (await StoredAsync(flow.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Running);
        await SendAsync(toTheFlow ? flow : r, toTheFlow ? "look" : FlowStage, Look("available"), Capable);
        (await StoredAsync(flow.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        (await ActiveAsync()).Runs.Single().StageId.Should().Be(P.Green);
    }

    [Test]
    public async Task A_question_left_open_by_a_cut_off_request_ends_with_the_next_one()
    {
        var r = await AskedAsync(Capable);
        await CutOffAsync(r, Older);
        Execute(await NextAsync(r, P.Green, Edited(30), Older), P.Green).Refusal.Should().BeNull();
    }

    /// <summary>Every request locks a parent before its child, so none waits for one that waits for it.</summary>
    [Test]
    public async Task Requests_to_the_run_and_its_flow_at_once_all_end()
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync((await ChildAtGreenAsync(WithFlows)).Child);
        var flow = At(Spawned(r));
        var all = Enumerable.Range(0, 4).SelectMany(_ => new[]
        {
            Task.Run(() => SendAsync(flow, "look", Look("available"), Older)),
            Task.Run(() => SendAsync(r, FlowStage, Look("available"), Older)),
            Task.Run(() => JoinAsync(r, flow.ElsaInstanceId, ChildOutcome.Halted)),
        });
        await Task.WhenAll(all).WaitAsync(TimeSpan.FromSeconds(30));
        (await StoredAsync(flow.ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
        (await ActiveAsync()).Runs.Single().Children!.Single().StageId.Should().Be(P.Green);
    }

    private async Task CutOffAsync(InternalCellDirectiveResponse r, List<string> capabilities)
    {
        using var scope = _provider.CreateScope();
        var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
        bridge.AfterSupportTakenOffForTesting = () => throw new OperationCanceledException();
        var cut = () => bridge.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            StepSeq = 1, StageId = FlowStage, Receipt = Look("available"), Capabilities = capabilities,
        }, default);
        await cut.Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task Cancelling_the_run_ends_the_flow_it_started()
    {
        await SeedFlowsAsync(Tool(), Question());
        var r = await ToolMissingAsync(await GreenAsync());
        Value(await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId }, default)));
        (await StoredAsync(Spawned(r).ElsaInstanceId)).Status.Should().Be(WorkflowStatus.Finished);
    }

    [Test]
    public async Task The_same_answer_sent_again_finds_the_same_flow()
    {
        await SeedFlowsAsync(Tool(), Question());
        var start = Start(P.WorkflowId, WithFlows);
        var r = await ToolMissingAsync(await GreenAsync(start));
        var again = Value(await Bridge(b => b.StartAsync(start, default)));
        Spawned(again).ElsaInstanceId.Should().Be(Spawned(r).ElsaInstanceId);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private static BrainFlowFile CodingWithRoutes(string routes, int engine = 22, string type = "Literal", string input = "refusalRoutes")
    {
        var flow = SampleFlowCell.Flow(P.WorkflowId);
        var root = JsonNode.Parse(flow.Json)!;
        root["requires"]!["engine"] = $">={engine}";
        ActivityIn(root)![input] = new JsonObject { ["typeName"] = "String", ["expression"] = new JsonObject { ["type"] = type, ["value"] = routes } };
        return BrainFlowCatalog.Parse(root.ToJsonString(), flow.Path);
    }

    private static JsonObject? ActivityIn(JsonNode? node) => node switch
    {
        JsonObject o when o["type"]?.ToString() == BrainEngine.CodingInitTypeName => o,
        JsonObject o => o.Select(p => ActivityIn(p.Value)).FirstOrDefault(x => x is not null),
        JsonArray a => a.Select(ActivityIn).FirstOrDefault(x => x is not null),
        _ => null,
    };

    private static IEnumerable<string> Problems(BrainFlowFile file) => BrainFlowValidator.Validate(file, BrainFlowLoader.PrivateServices()).Select(p => p.Rule);

    private Task SeedAsync(BrainFlowFile coding)
        => SampleFlowCell.SeedAsync(_provider, SampleFlowCell.Flows.Where(f => f.FlowId != P.WorkflowId).Append(coding).ToArray());

    private static InternalCaller Caller() => new() { TenantId = "tenant-a", SeatId = Seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest Start(string workflowId, List<string>? capabilities, MeasuredFailure? failure = null, string? runId = null) => new()
    {
        RunId = runId ?? "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = "Add CSV export", Summary = "Export the orders list as CSV.", Labels = new() },
        ProtocolVersion = "v2",
        RunContext = new RunContext { DeviceId = "dev-1", ThreadId = "thread-1", ProjectId = "prj-1", Origin = RunOrigin.Chat },
        Capabilities = capabilities,
        MeasuredFailure = failure,
    };

    private Task<InternalCellDirectiveResponse> RefusedAsync(List<string>? capabilities = null) => RefusedAsync(Start(P.WorkflowId, capabilities ?? Capable));

    private async Task<InternalCellDirectiveResponse> RefusedAsync(InternalCellStartRequest start)
        => await NextAsync(await ToGreenAsync(Value(await Bridge(b => b.StartAsync(start, default)))), P.Green, Edited(10));

    private async Task<InternalCellDirectiveResponse> DisputedAsync(InternalCellStartRequest start)
    {
        var r = await RefusedAsync(start);
        r = await NextAsync(r, P.Green, Dispute(Execute(r, P.Green).Refusal!.RefusalId));
        Execute(r, P.VerifyRefusal);
        return r;
    }

    private Task<InternalCellDirectiveResponse> AskedAsync(List<string> capabilities) => AskedAsync(Start(P.WorkflowId, capabilities));

    private async Task<InternalCellDirectiveResponse> AskedAsync(InternalCellStartRequest start)
    {
        var r = await RefusedAsync(start);
        var id = Execute(r, P.Green).Refusal!.RefusalId;
        r = await NextAsync(r, P.Green, Dispute(id, Verification(id, D.Upheld, D.BlobDiffers, D.RefusalAgreed)));
        Wait(r).ReasonCode.Should().Be(P.RefusalDisputed);
        return r;
    }

    private async Task<InternalCellDirectiveResponse> ToGreenAsync(InternalCellDirectiveResponse r)
    {
        r = await NextAsync(r, P.Design, Passing(P.Design, null));
        r = await NextAsync(r, P.Red, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, TestsPassed = false,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
            Coding = new CodingReceipt { Checks = AllDone(P.Red), TestsWritten = 3, TestsFailed = 3, FailReason = P.FailAssertion, RedTestsSha256 = RedSha },
        });
        Execute(r, P.Green);
        return r;
    }

    private Task<(InternalCellDirectiveResponse Parent, InternalCellDirectiveResponse Child)> ChildAtGreenAsync(List<string> capabilities)
        => ChildAtGreenAsync(Start(C.RootWorkflowId, capabilities));

    private async Task<(InternalCellDirectiveResponse Parent, InternalCellDirectiveResponse Child)> ChildAtGreenAsync(InternalCellStartRequest start)
    {
        var parent = await NextAsync(Value(await Bridge(b => b.StartAsync(start, default))), C.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        var spawned = parent.Decision.Should().BeOfType<InternalCellDecision.SpawnSubWorkflows>().Subject.Body.Children.Single();
        return (parent, await ToGreenAsync(new InternalCellDirectiveResponse
        {
            ElsaInstanceId = spawned.ElsaInstanceId, BookmarkToken = spawned.BookmarkToken, WorkflowVersion = "x", PackVersion = "x",
            Decision = new InternalCellDecision.Execute(spawned.Step),
        }));
    }

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = $"ran the project's command for {id}: ok" }).ToList();

    private static StepReceipt Passing(string stage, uint? seq, bool? approved = null) => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = seq is null ? null : true, LintPassed = stage == P.Verify ? true : null, ReviewApproved = approved,
        Coding = new CodingReceipt { Checks = AllDone(stage), RedTestsSha256 = seq is null ? null : RedSha, MeasuredSeq = seq },
    };

    private static StepReceipt Edited(uint seq) => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = EditedSha, ChangeSha256 = new string('c', 64), MeasuredSeq = seq },
    };

    private static StepReceipt Dispute(string refusalId, RefusalVerification? check = null) => new()
    {
        Status = ReceiptStatus.NeedsRevision, Notes = ClaimText,
        Dispute = new RefusalDispute { RefusalId = refusalId, DisputeId = DisputeId, ClaimCode = "not_edited", EvidenceSha256 = Evidence, EvidenceCount = 1 },
        Verification = check,
        Coding = new CodingReceipt { ChangeSha256 = new string('c', 64) },
    };

    private static RefusalVerification Verification(string refusalId, string verdict, string fact, params string[] allowed) => new()
    {
        RefusalId = refusalId, DisputeId = DisputeId, Verdict = verdict, 
        Facts = new() { new RefusalFact { Code = fact, ExpectedSha256 = fact == D.BlobEqual ? RedSha : null, ObservedSha256 = fact == D.BlobEqual ? RedSha : null } },
        MeasuredSeq = 20, EvidenceSha256 = Evidence, AllowedOutcomes = allowed.Append(D.Unsettled).ToList(),
    };

    private static StepReceipt Checked(string refusalId, string verdict, string fact, params string[] allowed)
        => new() { Status = ReceiptStatus.Succeeded, Notes = ClaimText, Verification = Verification(refusalId, verdict, fact, allowed) };

    private static T Value<T>(BrainCellResult<T> result)
    {
        result.Ok.Should().BeTrue($"{result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private Task<BrainCellResult<InternalCellDirectiveResponse>> SendAsync(
        InternalCellDirectiveResponse current, string stage, StepReceipt receipt, List<string>? capabilities = null)
        => Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = current.ElsaInstanceId, BookmarkToken = current.BookmarkToken,
            StepSeq = 1, StageId = stage, Receipt = receipt, Capabilities = capabilities,
            ApprovalChanges = capabilities?.Contains(BrainCellCapabilities.ApprovalChanges),
        }, default));

    private async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, StepReceipt receipt, List<string>? capabilities = null)
        => Value(await SendAsync(current, stage, receipt, capabilities));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> AnswerAsync(
        InternalCellDirectiveResponse asked, string choice, AnsweredBy by, List<string>? capabilities = null)
        => Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = asked.ElsaInstanceId, BookmarkToken = asked.BookmarkToken,
            WaitId = Wait(asked).WaitId, Choice = choice, AnsweredBy = by, Capabilities = capabilities,
            ApprovalChanges = capabilities?.Contains(BrainCellCapabilities.ApprovalChanges),
        }, default));

    private static InternalAwaitHuman Wait(InternalCellDirectiveResponse r) => r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

    private static InternalStep Execute(InternalCellDirectiveResponse r, string stage)
    {
        var step = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    private async Task<ActiveRunsResponse> ActiveAsync() => Value(await Bridge(b => b.ActiveAsync(new InternalCellActiveRequest { Caller = Caller() }, default)));

    private async Task<List<RunEventDto>> EventsAsync(string instanceId)
        => Value(await Bridge(b => b.EventsAsync(new InternalCellEventsRequest { RunId = "run", Caller = Caller(), ElsaInstanceId = instanceId }, default))).Events;

    private async Task<Elsa.Workflows.State.WorkflowState> StoredAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        return await (await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId)).ExportStateAsync();
    }

    /// <summary>Changes the policy state a run is stored with, wherever Elsa keeps it.</summary>
    private async Task EditStateAsync(string instanceId, Action<JsonObject> edit)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        var state = await client.ExportStateAsync();
        var edited = 0;
        foreach (var bag in state.ActivityExecutionContexts.SelectMany(c => c.Properties.Values).OfType<System.Collections.IDictionary>())
            foreach (var key in bag.Keys.Cast<object>().ToList())
            {
                if (bag[key]?.ToString() is not { } text || !text.StartsWith('{') || !text.Contains("\"attempts\"", StringComparison.Ordinal)) continue;
                var json = JsonNode.Parse(text)!.AsObject();
                edit(json);
                bag[key] = JsonValue.Create(json.ToJsonString());
                edited++;
            }
        edited.Should().BePositive();
        await client.ImportStateAsync(state);
    }
}
