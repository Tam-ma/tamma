using System.Text.Json;
using Elsa.Extensions;
using Elsa.Workflows.Management;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer;
using Tamma.ElsaServer.BrainCell;
using C = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using D = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using L = Tamma.ElsaServer.BrainCell.DesktopLoopSettle;
using P = Tamma.ElsaServer.BrainCell.DesktopCyclePolicy;
using W = Tamma.Activities.BrainCell.WaitForDesktopStepActivity;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// Direction by salted hash (<c>direction document sha256:&lt;64 lowercase hex&gt;</c>) for automatic <c>retry</c>
/// answers in stuck review loops across <c>desktop-coding</c>, <c>desktop-issue-cycle</c>, and <c>desktop-debug</c>.
/// </summary>
[TestFixture]
public class DesktopDirectionByHashTests
{
    private const string ValidHex = "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";
    private const string ValidDirectionDoc = "direction document sha256:" + ValidHex;
    private const string ValidRootCauseDoc = "root cause document sha256:" + ValidHex;

    [Test]
    public void IsDirectionDocument_matches_only_the_exact_closed_form()
    {
        L.IsDirectionDocument(ValidDirectionDoc).Should().BeTrue();
        L.IsDirectionDocument("direction document sha256:" + new string('a', 64)).Should().BeTrue();

        L.IsDirectionDocument(null).Should().BeFalse();
        L.IsDirectionDocument("").Should().BeFalse();
        L.IsDirectionDocument("   ").Should().BeFalse();
        L.IsDirectionDocument("Use a different cache key").Should().BeFalse();
        L.IsDirectionDocument(ValidRootCauseDoc).Should().BeFalse("root cause form is not a direction form");
        L.IsDirectionDocument("direction document sha256:" + ValidHex.ToUpperInvariant()).Should().BeFalse("uppercase hex rejected");
        L.IsDirectionDocument("direction document sha256:" + ValidHex[..63]).Should().BeFalse("63 hex chars rejected");
        L.IsDirectionDocument("direction document sha256:" + ValidHex + "0").Should().BeFalse("65 hex chars rejected");
        L.IsDirectionDocument("direction document sha256:" + new string('g', 64)).Should().BeFalse("non-hex rejected");
        L.IsDirectionDocument(" " + ValidDirectionDoc).Should().BeFalse("leading space rejected");
        L.IsDirectionDocument(ValidDirectionDoc + " ").Should().BeFalse("trailing space rejected");
        L.IsDirectionDocument(ValidDirectionDoc + " extra").Should().BeFalse("trailing text rejected");
        L.IsDirectionDocument(L.DirectionIsLocal).Should().BeFalse("literal internal sentence is not a wire direction document");
    }

    private static ReviewSettle StuckSettle(string reviewStage) => new()
    {
        Seq = 1,
        ReviewStage = reviewStage,
        Mode = DesktopReviewSettle.Orchestrator,
        Trigger = DesktopReviewProgress.StuckReason,
        Decision = DesktopReviewSettle.Person,
        DecidedBy = DesktopReviewSettle.ByRule,
        ReviseAllowed = true,
        Issues = new[] { new SettleIssue("sum_order", "major", "acceptance") },
    };

    [Test]
    public void Coding_cycle_and_debug_accept_direction_document_without_leaking_hash_and_keep_limits()
    {
        // 1. DesktopCodingPolicy
        var codingSettle = StuckSettle(C.SelfReview);
        var codingWait = L.WaitFor(codingSettle, C.SettleOrchestrator, 1, 60, "Stuck.", null, "");
        var codingStuck = C.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with
        {
            Stage = C.SettleOrchestrator, Settle = codingSettle, PendingWait = codingWait,
        };
        var codingAfter = C.ApplyHumanResponse(codingStuck, false, L.ChoiceRetry, ValidDirectionDoc, L.ByOrchestrator);
        codingAfter.Stage.Should().Be(C.Green);
        codingAfter.Settle!.EmptyAnswers.Should().Be(0, "direction document counts as content");
        codingAfter.SettleExtraRounds[C.SelfReview].Should().Be(1, "automatic round limit still counts this round");
        codingAfter.LoopDirection.Should().Be(L.DirectionIsLocal);
        codingAfter.Said.Should().BeEmpty("hash must never enter Said");
        C.StepFor(codingAfter).Brief.Should().Contain(L.DirectionIsLocal).And.NotContain(ValidHex);
        C.DirectionForReview(codingAfter).Should().Contain(L.DirectionIsLocal).And.NotContain(ValidHex);
        C.Serialize(codingAfter).Should().NotContain(ValidHex);

        // 2. DesktopCyclePolicy
        var cycleSettle = StuckSettle(P.Review);
        var cycleWait = L.WaitFor(cycleSettle, P.SettleOrchestrator, 1, 60, "Stuck.", null, "");
        var cycleStuck = P.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with
        {
            Stage = P.SettleOrchestrator, Settle = cycleSettle, PendingWait = cycleWait,
        };
        var cycleAfter = P.ApplyHumanResponse(cycleStuck, false, L.ChoiceRetry, ValidDirectionDoc, L.ByOrchestrator);
        cycleAfter.Stage.Should().Be(P.Implement);
        cycleAfter.Settle!.EmptyAnswers.Should().Be(0);
        cycleAfter.SettleExtraRounds.Should().Be(1);
        cycleAfter.LoopDirection.Should().Be(L.DirectionIsLocal);
        cycleAfter.Said.Should().BeEmpty("hash must never enter Said");
        P.StepFor(cycleAfter).Brief.Should().Contain(L.DirectionIsLocal).And.NotContain(ValidHex);
        P.Serialize(cycleAfter).Should().NotContain(ValidHex);

        // 3. DesktopDebugPolicy
        var debugSettle = StuckSettle(D.Review);
        var debugWait = L.WaitFor(debugSettle, D.SettleOrchestrator, 1, 60, "Stuck.", null, "");
        var debugStuck = D.Initial() with
        {
            Stage = D.SettleOrchestrator, Settle = debugSettle, PendingWait = debugWait,
        };
        var debugAfter = D.ApplyHumanResponse(debugStuck, false, L.ChoiceRetry, ValidDirectionDoc, L.ByOrchestrator);
        debugAfter.Stage.Should().Be(D.Fix);
        debugAfter.Settle!.EmptyAnswers.Should().Be(0);
        debugAfter.SettleExtraRounds[D.Review].Should().Be(1);
        debugAfter.LoopDirection.Should().Be(L.DirectionIsLocal);
        debugAfter.Said.Should().BeEmpty("hash must never enter Said");
        D.StepFor(debugAfter).Brief.Should().Contain(L.DirectionIsLocal).And.NotContain(ValidHex);
        D.Serialize(debugAfter).Should().NotContain(ValidHex);
    }

    [Test]
    public void Empty_automatic_direction_still_increments_EmptyAnswers_and_invalid_forms_are_not_accepted()
    {
        var settle = StuckSettle(C.SelfReview);
        var wait = L.WaitFor(settle, C.SettleOrchestrator, 1, 60, "Stuck.", null, "");

        var empty = L.Answer(settle, wait, L.ChoiceRetry, "   ", L.ByOrchestrator)
            .Should().BeOfType<LoopAnswer.AskAgain>().Subject;
        empty.Settle.EmptyAnswers.Should().Be(1);

        // Root cause document form or free text is NOT accepted as an automatic direction!
        L.Answer(settle, wait, L.ChoiceRetry, ValidRootCauseDoc, L.ByOrchestrator)
            .Should().BeOfType<LoopAnswer.AskAgain>();
        L.Answer(settle, wait, L.ChoiceRetry, "Sort by raw value", L.ByOrchestrator)
            .Should().BeOfType<LoopAnswer.AskAgain>();

        // Person's free text and empty answers stay unchanged!
        L.Answer(settle, wait, L.ChoiceRetry, "Sort by raw value", L.ByPerson)
            .Should().BeOfType<LoopAnswer.Continue>().Which.Direction.Should().Be("Sort by raw value");
        L.Answer(settle, wait, L.ChoiceRetry, null, L.ByPerson)
            .Should().BeOfType<LoopAnswer.Continue>().Which.Direction.Should().Be(L.PersonsWordsAreLocal);
    }

    [Test]
    public void Direction_document_is_not_taken_as_a_root_cause_while_root_cause_document_still_works()
    {
        var s = C.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with { Stage = C.Green };
        for (var i = 0; i < C.DefaultMaxGreenAttempts; i++)
            s = C.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":false}""");
        s.PendingWait!.ReasonCode.Should().Be("needs_debug");

        // direction document form at needs_debug is NOT accepted as a root cause!
        var rejected = C.ApplyHumanResponse(s, false, "retry", ValidDirectionDoc, L.ByOrchestrator);
        rejected.PendingWait.Should().NotBeNull("direction document must not be taken as a root cause");
        rejected.PendingWait!.ReasonCode.Should().Be("needs_debug");

        // root cause document form at needs_debug keeps working as today!
        var accepted = C.ApplyHumanResponse(s, false, "retry", ValidRootCauseDoc, L.ByOrchestrator);
        accepted.PendingWait.Should().BeNull();
        accepted.Stage.Should().Be(C.Green);
        C.StepFor(accepted).Brief.Should().Contain(ValidRootCauseDoc);
    }
}

/// <summary>End-to-end bridge tests for direction-by-hash across coding, cycle, debug, and needs_debug.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopDirectionByHashBridgeTests
{
    private const string ValidHex = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
    private const string ValidDirectionDoc = "direction document sha256:" + ValidHex;
    private const string ValidRootCauseDoc = "root cause document sha256:" + ValidHex;

    private ServiceProvider _provider = null!;

    private static readonly InternalCaller Caller = new()
    {
        TenantId = "tenant-dir", SeatId = "seat-dir", SeatTier = SeatTier.Pro, Pool = CellPool.Desktop,
    };

    private static RunContext Context(string thread) => new() { DeviceId = "dev-1", ThreadId = thread, Origin = RunOrigin.Chat };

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
        await SampleFlowCell.SeedAsync(_provider);
    }

    [TearDown]
    public async Task TearDown() => await _provider.DisposeAsync();

    private async Task<TResult> Bridge<TResult>(Func<IBrainCellBridgeService, Task<TResult>> run)
    {
        using var scope = _provider.CreateScope();
        return await run(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private async Task<string> SerializedStateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        return JsonSerializer.Serialize(await client.ExportStateAsync());
    }

    [Test]
    public async Task Coding_stuck_loop_rejects_non_closed_automatic_direction_with_400_accepts_hash_without_leaking_and_replays_stale_409()
    {
        const string runId = "run-coding-dir-hash";
        var cur = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Fix sum" }, ProtocolVersion = "v2",
            RunContext = Context("t-cod"), Capabilities = new List<string> { BrainCellCapabilities.MarkedAnswers },
        }, default))).Value!;

        static List<CodingCheck> AllDone(string stage)
            => C.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ok" }).ToList();

        uint seq = 0;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            StepSeq = ++seq, StageId = C.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { Checks = AllDone(C.Design) } },
        }, default))).Value!;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            StepSeq = ++seq, StageId = C.Red,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, TestsPassed = false,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
                Coding = new CodingReceipt { Checks = AllDone(C.Red), TestsWritten = 1, TestsFailed = 1, FailReason = C.FailAssertion, RedTestsSha256 = new string('a', 64) },
            },
        }, default))).Value!;

        for (var i = 0; i < 3; i++)
        {
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = C.Green,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded, TestsPassed = true,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
                    Coding = new CodingReceipt { Checks = AllDone(C.Green), RedTestsSha256 = new string('a', 64) },
                },
            }, default))).Value!;
            if (i == 0)
            {
                cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
                {
                    RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                    StepSeq = ++seq, StageId = C.Refactor,
                    Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, Coding = new CodingReceipt { Checks = AllDone(C.Refactor), RedTestsSha256 = new string('a', 64) } },
                }, default))).Value!;
            }
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = C.Verify,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded, TestsPassed = true,
                    Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
                    Coding = new CodingReceipt { Checks = AllDone(C.Verify), RedTestsSha256 = new string('a', 64) },
                },
            }, default))).Value!;
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = C.SelfReview,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.NeedsRevision, ReviewApproved = false, TestsPassed = true,
                    ReviewIssues = new() { new ReviewIssueRef { Id = "sum_order", Severity = "major", Category = "acceptance" } },
                    Coding = new CodingReceipt { Checks = AllDone(C.SelfReview) },
                },
            }, default))).Value!;
        }

        // SettleOrchestrator fails 3 times -> stuck wait offered to Orchestrator on retry.
        for (var i = 0; i < 3; i++)
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = C.SettleOrchestrator,
                Receipt = new StepReceipt { Status = ReceiptStatus.Failed },
            }, default))).Value!;

        var wait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
        var stateBeforeInvalid = await SerializedStateAsync(cur.ElsaInstanceId);

        // Point 5 & 6: free text, malformed direction document, and root cause document ALL get 400 before anything changes!
        foreach (var bad in new[] { "Sort by raw value", "direction document sha256:bad", "direction document sha256:" + ValidHex.ToUpperInvariant(), ValidRootCauseDoc })
        {
            var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = bad, AnsweredBy = AnsweredBy.Auto,
            }, default));
            refused.StatusCode.Should().Be(400);
            refused.Error.Should().Be("invalid_direction_answer");
        }
        (await SerializedStateAsync(cur.ElsaInstanceId)).Should().Be(stateBeforeInvalid, "400 must not mutate state");

        // Point 1 & 3: valid direction document hash accepted, next brief has DirectionIsLocal, hash leaks nowhere!
        var accepted = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var nextStep = accepted.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        nextStep.StageId.Should().Be(C.Green);
        nextStep.Brief.Should().Contain(L.DirectionIsLocal).And.NotContain(ValidHex);
        (await SerializedStateAsync(cur.ElsaInstanceId)).Should().NotContain(ValidHex);
        var events = (await Bridge(b => b.EventsAsync(new InternalCellEventsRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId,
        }, default))).Value!;
        JsonSerializer.Serialize(events).Should().NotContain(ValidHex);

        // Point 2: resending the same answer after a lost reply gets 409 (not_awaiting_human / stale) like any repeated answer today.
        var repeated = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
        }, default));
        repeated.StatusCode.Should().Be(409);
    }

    [Test]
    public async Task Cycle_stuck_loop_rejects_non_closed_automatic_direction_and_accepts_hash_without_leaking()
    {
        const string runId = "run-cycle-dir-hash";
        var cur = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = P.RootWorkflowId,
            Issue = new IssueContext { Title = "Fix docs", Labels = new() { "tamma:docs" } }, ProtocolVersion = "v2",
            RunContext = Context("t-cyc"), Capabilities = new List<string> { BrainCellCapabilities.MarkedAnswers },
        }, default))).Value!;

        uint seq = 0;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            StepSeq = ++seq, StageId = P.Plan, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
        }, default))).Value!;

        for (var i = 0; i < 3; i++)
        {
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = P.Implement, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded },
            }, default))).Value!;
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = P.Verify, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true },
            }, default))).Value!;
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = P.Sync, Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false },
            }, default))).Value!;
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = P.Review,
                Receipt = new StepReceipt
                {
                    Status = ReceiptStatus.NeedsRevision, ReviewApproved = false, TestsPassed = true,
                    ReviewIssues = new() { new ReviewIssueRef { Id = "doc_gap", Severity = "major", Category = "acceptance" } },
                },
            }, default))).Value!;
        }

        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            StepSeq = ++seq, StageId = P.SettleOrchestrator,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Settle = new SettleReceipt { Decision = "person", Reason = "ask" } },
        }, default))).Value!;
        var wait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = "free text", AnsweredBy = AnsweredBy.Auto,
        }, default));
        refused.StatusCode.Should().Be(400);
        refused.Error.Should().Be("invalid_direction_answer");

        var accepted = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var nextStep = accepted.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        nextStep.StageId.Should().Be(P.Implement);
        nextStep.Brief.Should().Contain(L.DirectionIsLocal).And.NotContain(ValidHex);
        (await SerializedStateAsync(cur.ElsaInstanceId)).Should().NotContain(ValidHex);
    }

    [Test]
    public async Task Coding_needs_debug_rejects_direction_document_with_400_and_still_accepts_root_cause_document()
    {
        const string runId = "run-coding-rc-vs-dir";
        var cur = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Fix bug" }, ProtocolVersion = "v2",
            RunContext = Context("t-rc"), Capabilities = new List<string> { BrainCellCapabilities.MarkedAnswers },
        }, default))).Value!;

        static List<CodingCheck> AllDone(string stage)
            => C.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = "ok" }).ToList();

        uint seq = 0;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            StepSeq = ++seq, StageId = C.Design,
            Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { Checks = AllDone(C.Design) } },
        }, default))).Value!;
        cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            StepSeq = ++seq, StageId = C.Red,
            Receipt = new StepReceipt
            {
                Status = ReceiptStatus.Succeeded, TestsPassed = false,
                Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
                Coding = new CodingReceipt { Checks = AllDone(C.Red), TestsWritten = 1, TestsFailed = 1, FailReason = C.FailAssertion, RedTestsSha256 = new string('a', 64) },
            },
        }, default))).Value!;
        for (var i = 0; i < C.DefaultMaxGreenAttempts; i++)
            cur = (await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                StepSeq = ++seq, StageId = C.Green,
                Receipt = new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false },
            }, default))).Value!;

        var wait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be("needs_debug");

        // direction document form at needs_debug -> 400 before anything changes!
        var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
        }, default));
        refused.StatusCode.Should().Be(400);
        refused.Error.Should().Be("invalid_root_cause_answer");

        // root cause document form keeps working as today!
        var ok = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidRootCauseDoc, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var green = ok.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        green.StageId.Should().Be(C.Green);
        green.Brief.Should().Contain(ValidRootCauseDoc);
    }
}
