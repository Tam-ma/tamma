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
/// answers in stuck review loops in <c>desktop-coding</c> and <c>desktop-debug</c> only (the cycle keeps
/// refusing automatic answers with <c>approval_requires_user</c>).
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
        L.StartsWithDirectionDocumentPrefix(ValidDirectionDoc).Should().BeTrue();
        L.StartsWithDirectionDocumentPrefix("direction document anything").Should().BeTrue();
        L.StartsWithDirectionDocumentPrefix("Use a different cache key").Should().BeFalse();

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

    private static ReviewSettle StuckSettle(string reviewStage, bool reviseAllowed = true) => new()
    {
        Seq = 1,
        ReviewStage = reviewStage,
        Mode = DesktopReviewSettle.Orchestrator,
        Trigger = DesktopReviewProgress.StuckReason,
        Decision = DesktopReviewSettle.Person,
        DecidedBy = DesktopReviewSettle.ByRule,
        ReviseAllowed = reviseAllowed,
        Issues = new[] { new SettleIssue("sum_order", "major", "acceptance") },
    };

    [Test]
    public void Coding_and_debug_accept_automatic_direction_document_without_leaking_hash_and_never_replace_persons_text()
    {
        // 1. DesktopCodingPolicy — automatic direction document hash maps to DirectionIsLocal and leaks nowhere.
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

        // Person's text is NEVER replaced or refused even when it looks like a direction document!
        var personWithDoc = C.ApplyHumanResponse(codingStuck, false, L.ChoiceRetry, ValidDirectionDoc, L.ByPerson);
        personWithDoc.Stage.Should().Be(C.Green);
        personWithDoc.LoopDirection.Should().Be(DesktopReviewSettle.Text(ValidDirectionDoc), "a person's own text goes through the usual redaction only");

        // 2. DesktopDebugPolicy — automatic direction document hash maps to DirectionIsLocal and leaks nowhere.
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
    public void Empty_automatic_direction_still_increments_EmptyAnswers_and_invalid_forms_are_not_accepted_in_coding_and_debug()
    {
        var settle = StuckSettle(C.SelfReview);
        var wait = L.WaitFor(settle, C.SettleOrchestrator, 1, 60, "Stuck.", null, "");

        var empty = L.Answer(settle, wait, L.ChoiceRetry, "   ", L.ByOrchestrator, requireDirectionDocument: true)
            .Should().BeOfType<LoopAnswer.AskAgain>().Subject;
        empty.Settle.EmptyAnswers.Should().Be(1);

        // Root cause document form or free text is NOT accepted as an automatic direction in coding/debug!
        L.Answer(settle, wait, L.ChoiceRetry, ValidRootCauseDoc, L.ByOrchestrator, requireDirectionDocument: true)
            .Should().BeOfType<LoopAnswer.AskAgain>();
        L.Answer(settle, wait, L.ChoiceRetry, "Sort by raw value", L.ByOrchestrator, requireDirectionDocument: true)
            .Should().BeOfType<LoopAnswer.AskAgain>();

        // Person's free text, direction-like text, and empty answers stay unchanged!
        L.Answer(settle, wait, L.ChoiceRetry, "Sort by raw value", L.ByPerson, requireDirectionDocument: true)
            .Should().BeOfType<LoopAnswer.Continue>().Which.Direction.Should().Be("Sort by raw value");
        L.Answer(settle, wait, L.ChoiceRetry, ValidDirectionDoc, L.ByPerson, requireDirectionDocument: true)
            .Should().BeOfType<LoopAnswer.Continue>().Which.Direction.Should().Be(DesktopReviewSettle.Text(ValidDirectionDoc));
        L.Answer(settle, wait, L.ChoiceRetry, null, L.ByPerson, requireDirectionDocument: true)
            .Should().BeOfType<LoopAnswer.Continue>().Which.Direction.Should().Be(L.PersonsWordsAreLocal);

        // Cycle is NOT in IsLoopDirectionWait (scope is coding and debug only).
        var loopDirective = new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.AwaitHuman,
            StageId = DesktopReviewSettle.OrchestratorStage,
            WaitReasonCode = DesktopReviewProgress.StuckReason,
        };
        L.IsLoopDirectionWait(C.WorkflowId, loopDirective).Should().BeTrue();
        L.IsLoopDirectionWait(D.WorkflowId, loopDirective).Should().BeTrue();
        L.IsLoopDirectionWait(P.RootWorkflowId, loopDirective).Should().BeFalse("cycle stays out of scope");
        L.IsLoopDirectionWait(P.ChildWorkflowId, loopDirective).Should().BeFalse("cycle subtask stays out of scope");
    }

    [Test]
    public void Direction_document_is_not_taken_as_a_root_cause_while_root_cause_document_still_works()
    {
        var s = C.Initial("""{"title":"Fix"}""", isChild: false, protocolVersion: "v2") with { Stage = C.Green };
        for (var i = 0; i < C.DefaultMaxGreenAttempts; i++)
            s = C.Advance(s, W.OutcomeSucceeded, """{"status":"succeeded","tests_passed":false}""");
        s.PendingWait!.ReasonCode.Should().Be("needs_debug");

        // direction document prefix at needs_debug is NOT accepted as a root cause!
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

/// <summary>End-to-end bridge tests for direction-by-hash across coding, debug, cycle refusal, order, wrong place, and unmarked runs.</summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class DesktopDirectionByHashBridgeTests
{
    private const string ValidHex = "fedcba9876543210fedcba9876543210fedcba9876543210fedcba9876543210";
    private const string ValidDirectionDoc = "direction document sha256:" + ValidHex;
    private const string ValidRootCauseDoc = "root cause document sha256:" + ValidHex;
    private const string RedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";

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

    private async Task<InternalCellDirectiveResponse> StepAsync(
        string runId, InternalCellDirectiveResponse current, uint seq, string stage, StepReceipt receipt, List<string>? capabilities = null)
    {
        var res = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = current.ElsaInstanceId, BookmarkToken = current.BookmarkToken,
            StepSeq = seq, StageId = stage, Receipt = receipt, Capabilities = capabilities,
        }, default));
        res.Ok.Should().BeTrue($"next-step at '{stage}' failed: {res.StatusCode} {res.Error} {res.Reason}");
        return res.Value!;
    }

    private async Task<string> SerializedStateAsync(string instanceId)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(instanceId);
        return JsonSerializer.Serialize(await client.ExportStateAsync());
    }

    private static List<CodingCheck> AllDone(string stage)
        => C.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = C.StatusDone, Evidence = $"ran the project's command for {id}: ok" }).ToList();

    private static StepReceipt CodingDesignOk() => new()
    {
        Status = ReceiptStatus.Succeeded, Coding = new CodingReceipt { Checks = AllDone(C.Design) },
    };

    private static StepReceipt CodingRedOk() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = false,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
        Coding = new CodingReceipt { Checks = AllDone(C.Red), TestsWritten = 3, TestsFailed = 3, FailReason = C.FailAssertion, RedTestsSha256 = RedSha },
    };

    private static StepReceipt CodingGreenOk() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(C.Green), RedTestsSha256 = RedSha },
    };

    private static StepReceipt CodingRefactorOk() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(C.Refactor), RedTestsSha256 = RedSha },
    };

    private static StepReceipt CodingVerifyOk() => new()
    {
        Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(C.Verify) },
    };

    private static StepReceipt CodingSelfReviewStuck() => new()
    {
        Status = ReceiptStatus.NeedsRevision, ReviewApproved = false, TestsPassed = true,
        ReviewIssues = new() { new ReviewIssueRef { Id = "sum_order", Severity = "major", Category = "acceptance" } },
        Coding = new CodingReceipt { Checks = AllDone(C.SelfReview) },
    };

    private async Task<(InternalCellDirectiveResponse AtWait, uint Seq)> DriveCodingToStuckWaitAsync(
        string runId, string thread, List<string>? capabilities)
    {
        var startRes = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Fix sum" }, ProtocolVersion = "v2",
            RunContext = Context(thread), Capabilities = capabilities,
        }, default));
        startRes.Ok.Should().BeTrue($"start failed: {startRes.StatusCode} {startRes.Error}");
        var cur = startRes.Value!;
        uint seq = 0;

        cur = await StepAsync(runId, cur, ++seq, C.Design, CodingDesignOk(), capabilities);
        cur = await StepAsync(runId, cur, ++seq, C.Red, CodingRedOk(), capabilities);

        for (var i = 0; i < 3; i++)
        {
            cur = await StepAsync(runId, cur, ++seq, C.Green, CodingGreenOk(), capabilities);
            if (i == 0)
                cur = await StepAsync(runId, cur, ++seq, C.Refactor, CodingRefactorOk(), capabilities);
            cur = await StepAsync(runId, cur, ++seq, C.Verify, CodingVerifyOk(), capabilities);
            cur = await StepAsync(runId, cur, ++seq, C.SelfReview, CodingSelfReviewStuck(), capabilities);
        }

        for (var i = 0; i < 3; i++)
            cur = await StepAsync(runId, cur, ++seq, C.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Failed }, capabilities);

        return (cur, seq);
    }

    [Test]
    public async Task Coding_stuck_loop_rejects_malformed_before_capability_loss_accepts_hash_without_leaking_and_keeps_persons_text()
    {
        const string runId = "run-coding-dir-hash";
        var caps = new List<string> { BrainCellCapabilities.MarkedAnswers, BrainCellCapabilities.RefusalDispute };
        var (cur, _) = await DriveCodingToStuckWaitAsync(runId, "t-cod", caps);

        var wait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be(DesktopReviewProgress.StuckReason);
        var stateBeforeInvalid = await SerializedStateAsync(cur.ElsaInstanceId);

        // Malformed automatic directions (even when refusal_dispute is dropped on the same call!) get 400 BEFORE anything changes.
        var capsWithoutDispute = new List<string> { BrainCellCapabilities.MarkedAnswers };
        foreach (var bad in new[] { "Sort by raw value", "direction document sha256:bad", "direction document sha256:" + ValidHex.ToUpperInvariant(), ValidRootCauseDoc })
        {
            var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = bad, AnsweredBy = AnsweredBy.Auto,
                Capabilities = capsWithoutDispute,
            }, default));
            refused.StatusCode.Should().Be(400);
            refused.Error.Should().Be("invalid_direction_answer");
        }
        (await SerializedStateAsync(cur.ElsaInstanceId)).Should().Be(stateBeforeInvalid, "400 must happen before lost-capability or state mutations");

        // Valid direction document hash accepted; next brief carries DirectionIsLocal and salted hash leaks nowhere!
        var accepted = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
            Capabilities = caps,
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

        // Resending after a lost reply gets 409 like any repeated answer today.
        var repeated = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
            Capabilities = caps,
        }, default));
        repeated.StatusCode.Should().Be(409);
    }

    [Test]
    public async Task Cycle_stuck_loop_still_refuses_automatic_direction_with_approval_requires_user()
    {
        const string runId = "run-cycle-dir-refused";
        var caps = new List<string> { BrainCellCapabilities.MarkedAnswers };
        var startRes = await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = runId, Caller = Caller, WorkflowId = P.RootWorkflowId,
            Issue = new IssueContext { Title = "Fix docs", Labels = new() { "tamma:docs" } }, ProtocolVersion = "v2",
            RunContext = Context("t-cyc"), Capabilities = caps,
        }, default));
        startRes.Ok.Should().BeTrue($"start failed: {startRes.StatusCode} {startRes.Error}");
        var cur = startRes.Value!;
        uint seq = 0;

        cur = await StepAsync(runId, cur, ++seq, P.Plan, new StepReceipt { Status = ReceiptStatus.Succeeded });
        for (var i = 0; i < 3; i++)
        {
            cur = await StepAsync(runId, cur, ++seq, P.Implement, new StepReceipt { Status = ReceiptStatus.Succeeded });
            cur = await StepAsync(runId, cur, ++seq, P.Verify, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = true, LintPassed = true });
            cur = await StepAsync(runId, cur, ++seq, P.Sync, new StepReceipt { Status = ReceiptStatus.Succeeded, Changed = false });
            cur = await StepAsync(runId, cur, ++seq, P.Review, new StepReceipt
            {
                Status = ReceiptStatus.NeedsRevision, ReviewApproved = false, TestsPassed = true,
                ReviewIssues = new() { new ReviewIssueRef { Id = "doc_gap", Severity = "major", Category = "acceptance" } },
            });
        }

        cur = await StepAsync(runId, cur, ++seq, P.SettleOrchestrator, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, Settle = new SettleReceipt { Decision = "person", Reason = "ask" },
        });
        var wait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Scope is coding and debug only: cycle refuses automatic answers here with approval_requires_user (both free text AND direction document).
        foreach (var answer in new[] { "free text", ValidDirectionDoc })
        {
            var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = answer, AnsweredBy = AnsweredBy.Auto,
            }, default));
            refused.StatusCode.Should().Be(400);
            refused.Error.Should().Be("approval_requires_user");
        }
    }

    [Test]
    public async Task Automatic_direction_document_prefix_is_refused_with_400_at_blocked_and_needs_debug_while_person_text_is_kept()
    {
        // 1. At a blocked wait: automatic answer starting with "direction document " gets 400 and is NEVER stored in Said/LastNotes.
        const string blockedRunId = "run-coding-blocked-dir";
        var caps = new List<string> { BrainCellCapabilities.MarkedAnswers };
        var started = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = blockedRunId, Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Blocked test" }, ProtocolVersion = "v2",
            RunContext = Context("t-blk"), Capabilities = caps,
        }, default))).Value!;
        var blocked = await StepAsync(blockedRunId, started, 1, C.Design, new StepReceipt { Status = ReceiptStatus.Blocked });
        var blockedWait = blocked.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        blockedWait.ReasonCode.Should().Be("blocked");
        var stateBefore = await SerializedStateAsync(blocked.ElsaInstanceId);

        foreach (var dirLike in new[] { ValidDirectionDoc, "direction document bad" })
        {
            var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = blockedRunId, Caller = Caller, ElsaInstanceId = blocked.ElsaInstanceId, BookmarkToken = blocked.BookmarkToken,
                WaitId = blockedWait.WaitId, Choice = L.ChoiceRetry, Answer = dirLike, AnsweredBy = AnsweredBy.Auto,
            }, default));
            refused.StatusCode.Should().Be(400);
            refused.Error.Should().Be("invalid_direction_answer");
        }
        (await SerializedStateAsync(blocked.ElsaInstanceId)).Should().Be(stateBefore);

        // A PERSON's text looking like a direction document is NEVER refused or replaced!
        var personOk = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = blockedRunId, Caller = Caller, ElsaInstanceId = blocked.ElsaInstanceId, BookmarkToken = blocked.BookmarkToken,
            WaitId = blockedWait.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.User,
        }, default))).Value!;
        personOk.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.Brief.Should().Contain(ValidDirectionDoc);

        // 2. At needs_debug: direction document prefix gets 400 invalid_root_cause_answer while root cause document still works!
        const string debugRunId = "run-coding-rc-vs-dir";
        var cur = (await Bridge(b => b.StartAsync(new InternalCellStartRequest
        {
            RunId = debugRunId, Caller = Caller, WorkflowId = C.WorkflowId,
            Issue = new IssueContext { Title = "Fix bug" }, ProtocolVersion = "v2",
            RunContext = Context("t-rc"), Capabilities = caps,
        }, default))).Value!;
        uint seq = 0;
        cur = await StepAsync(debugRunId, cur, ++seq, C.Design, CodingDesignOk());
        cur = await StepAsync(debugRunId, cur, ++seq, C.Red, CodingRedOk());
        for (var i = 0; i < C.DefaultMaxGreenAttempts; i++)
            cur = await StepAsync(debugRunId, cur, ++seq, C.Green, new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false });

        var wait = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.ReasonCode.Should().Be("needs_debug");

        var refusedRc = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = debugRunId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
        }, default));
        refusedRc.StatusCode.Should().Be(400);
        refusedRc.Error.Should().Be("invalid_root_cause_answer");

        var ok = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = debugRunId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait.WaitId, Choice = L.ChoiceRetry, Answer = ValidRootCauseDoc, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        var green = ok.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        green.StageId.Should().Be(C.Green);
        green.Brief.Should().Contain(ValidRootCauseDoc);
    }

    [Test]
    public async Task Unmarked_coding_run_past_automatic_round_limit_still_enforces_closed_direction_form()
    {
        const string runId = "run-coding-unmarked-exhausted";
        // Unmarked client (no marked_answers capability).
        var (cur, seq) = await DriveCodingToStuckWaitAsync(runId, "t-unmarked", capabilities: null);
        var wait1 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Round 1 automatic direction document succeeds (uses up the 1 automatic extra round).
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait1.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;

        // Stuck again (2 rounds after AfterDirection because OpenIds kept "sum_order") -> now automatic extra round is used up (ReviseAllowed == false).
        for (var i = 0; i < 4 && cur.Decision is InternalCellDecision.Execute { Step.StageId: C.Green }; i++)
        {
            cur = await StepAsync(runId, cur, ++seq, C.Green, CodingGreenOk());
            cur = await StepAsync(runId, cur, ++seq, C.Verify, CodingVerifyOk());
            cur = await StepAsync(runId, cur, ++seq, C.SelfReview, CodingSelfReviewStuck());
        }
        cur.Decision.Should().BeOfType<InternalCellDecision.Execute>().Which.Step.StageId.Should().Be(C.SettleOrchestrator);
        for (var i = 0; i < 3; i++)
            cur = await StepAsync(runId, cur, ++seq, C.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Failed });
        var wait2 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;

        // Malformed automatic text is still refused with 400 before anything changes.
        var bad = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait2.WaitId, Choice = L.ChoiceRetry, Answer = "free text past limit", AnsweredBy = AnsweredBy.Auto,
        }, default));
        bad.StatusCode.Should().Be(400);
        bad.Error.Should().Be("invalid_direction_answer");

        // On main, unmarked runs let a valid direction document continue past the automatic round limit (not changed here).
        var ok = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait2.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto,
        }, default))).Value!;
        ok.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step.Brief
            .Should().Contain(L.DirectionIsLocal).And.NotContain(ValidHex);
    }

    [Test]
    public async Task Marked_coding_run_with_its_automatic_round_used_up_refuses_a_direction_before_lost_capabilities_change_the_run()
    {
        const string runId = "run-coding-marked-exhausted";
        var caps = new List<string> { BrainCellCapabilities.MarkedAnswers, BrainCellCapabilities.RefusalDispute };
        var (cur, seq) = await DriveCodingToStuckWaitAsync(runId, "t-marked", caps);
        var wait1 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        cur = (await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
            WaitId = wait1.WaitId, Choice = L.ChoiceRetry, Answer = ValidDirectionDoc, AnsweredBy = AnsweredBy.Auto, Capabilities = caps,
        }, default))).Value!;
        for (var i = 0; i < 4 && cur.Decision is InternalCellDecision.Execute { Step.StageId: C.Green }; i++)
        {
            cur = await StepAsync(runId, cur, ++seq, C.Green, CodingGreenOk(), caps);
            cur = await StepAsync(runId, cur, ++seq, C.Verify, CodingVerifyOk(), caps);
            cur = await StepAsync(runId, cur, ++seq, C.SelfReview, CodingSelfReviewStuck(), caps);
        }
        for (var i = 0; i < 3 && cur.Decision is InternalCellDecision.Execute { Step.StageId: C.SettleOrchestrator }; i++)
            cur = await StepAsync(runId, cur, ++seq, C.SettleOrchestrator, new StepReceipt { Status = ReceiptStatus.Failed }, caps);
        var wait2 = cur.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        var before = await SerializedStateAsync(cur.ElsaInstanceId);

        foreach (var answer in new[] { "free text", ValidDirectionDoc })
        {
            var refused = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
            {
                RunId = runId, Caller = Caller, ElsaInstanceId = cur.ElsaInstanceId, BookmarkToken = cur.BookmarkToken,
                WaitId = wait2.WaitId, Choice = L.ChoiceRetry, Answer = answer, AnsweredBy = AnsweredBy.Auto,
                Capabilities = new List<string> { BrainCellCapabilities.MarkedAnswers },
            }, default));
            (refused.StatusCode, refused.Error).Should().Be((400, "approval_requires_user"));
        }
        (await SerializedStateAsync(cur.ElsaInstanceId)).Should().Be(before, "a refused answer changes nothing");
    }
}
