using System.Text.Json;
using System.Text.Json.Nodes;
using Elsa.Workflows;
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
    private ServiceProvider _provider = null!;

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
        _provider = services.BuildServiceProvider();
        await ElsaRuntimeHarness.StartAsync(_provider);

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
        var next = await AnswerAsync(r, D.RealBug, AnsweredBy.Auto);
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
        }, default));

    private async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, StepReceipt receipt)
        => Value(await SendAsync(current, stage, receipt));

    private Task<BrainCellResult<InternalCellDirectiveResponse>> AnswerAsync(
        InternalCellDirectiveResponse asked, string choice, AnsweredBy by, List<string>? capabilities = null)
        => Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run", Caller = Caller(), ElsaInstanceId = asked.ElsaInstanceId, BookmarkToken = asked.BookmarkToken,
            WaitId = Wait(asked).WaitId, Choice = choice, AnsweredBy = by, Capabilities = capabilities,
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
