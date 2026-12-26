using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopCodingPolicy;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL kill and restart tests for <c>desktop-coding</c>.
/// Covers all 7 reachable matrix points (DuringFanOut and WhenChildrenComeBack are N/A because
/// <c>desktop-coding</c> is a single-run TDD flow without fan-out stages).
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillCoding")]
public class CodingRealKillTests
{
    private const string RedSha = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller CodingCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-coding",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    internal static readonly RealKillFlowSpec Spec = new()
    {
        ShortName = "coding",
        Caller = CodingCaller,
        StartAsync = (client, runId, thread) => MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = CodingCaller,
            WorkflowId = P.WorkflowId,
            Issue = new IssueContext { Title = "Real kill coding", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
        })),
        PrepareTransitionToQuestionAsync = async (client, runId, atDesign) =>
        {
            ExpectExecute(atDesign, P.Design);
            var atRed = await MustOk(client.NextStepAsync(NextReq(CodingCaller, runId, atDesign, P.Design, Ok(P.Design))));
            ExpectExecute(atRed, P.Red);
            var atGreen = await MustOk(client.NextStepAsync(NextReq(CodingCaller, runId, atRed, P.Red, Red())));
            ExpectExecute(atGreen, P.Green);

            var failGreen = new StepReceipt { Status = ReceiptStatus.Succeeded, TestsPassed = false, Notes = "failing" };
            for (var i = 0; i < P.DefaultMaxGreenAttempts - 1; i++)
                atGreen = await MustOk(client.NextStepAsync(NextReq(CodingCaller, runId, atGreen, P.Green, failGreen)));

            // The final failed green transitions into AwaitHuman("green", reason_code="needs_debug").
            return (atGreen, P.Green, failGreen);
        },
        QuestionStageId = P.Green,
        AcceptedChoice = "retry",
        ConflictingChoice = "abort",
        AcceptedBy = AnsweredBy.User,
        AcceptedAnswerText = "root cause isolated",
        AssertDirectiveAfterQuestion = resp =>
            ExpectExecute(resp, P.Green).Brief.Should().Contain(
                "root cause isolated",
                "the accepted direction text must be preserved in the recovered coding brief"),
        FinishAfterQuestionAsync = async (client, runId, atGreenAfterRetry) =>
        {
            ExpectExecute(atGreenAfterRetry, P.Green);
            var atRefactor = await MustOk(client.NextStepAsync(NextReq(CodingCaller, runId, atGreenAfterRetry, P.Green, Green())));
            ExpectExecute(atRefactor, P.Refactor);
            var atVerify = await MustOk(client.NextStepAsync(NextReq(CodingCaller, runId, atRefactor, P.Refactor, Refactor())));
            ExpectExecute(atVerify, P.Verify);
            var atReview = await MustOk(client.NextStepAsync(NextReq(CodingCaller, runId, atVerify, P.Verify, Verify())));
            ExpectExecute(atReview, P.SelfReview);
            var done = await MustOk(client.NextStepAsync(NextReq(CodingCaller, runId, atReview, P.SelfReview, Ok(P.SelfReview, approved: true, docs: DocumentKind.Summary))));
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        },
        ExpectedStagesInOrder = new[] { P.Design, P.Red, P.Green, P.Refactor, P.Verify, P.SelfReview },
        ExpectedHumanResumes = 1,
    };

    [OneTimeSetUp]
    public async Task OneTimeSetUp() => _harness = await PostgresKillHarness.CreateTemplateAsync();

    [SetUp]
    public void SetUp() => RealCellFailureLogScope.BeginTest();

    [TearDown]
    public void TearDown() => RealCellFailureLogScope.DumpIfFailed();

    [OneTimeTearDown]
    public async Task OneTimeTearDown()
    {
        if (_harness is not null) await _harness.DisposeAsync();
    }

    [Test] public Task BeforeStepSave() => RunBeforeStepSaveAsync(_harness, Spec);
    [Test] public Task DuringStepSave() => RunDuringStepSaveAsync(_harness, Spec);
    [Test] public Task AfterSaveBeforeReply() => RunAfterSaveBeforeReplyAsync(_harness, Spec);
    [Test] public Task WhileWaitingForQuestion() => RunWhileWaitingForQuestionAsync(_harness, Spec);
    [Test] public Task JustAfterAnswerAccepted() => RunJustAfterAnswerAcceptedAsync(_harness, Spec);
    [Test] public Task DuringDeploy() => RunDuringDeployAsync(_harness, Spec);
    [Test] public Task DatabaseRestart() => RunDatabaseRestartAsync(_harness, Spec);

    private static List<CodingCheck> AllDone(string stage)
        => P.RequiredChecks(stage).Select(id => new CodingCheck { Id = id, Status = P.StatusDone, Evidence = $"ran the project's command for {id}: ok" }).ToList();

    private static StepReceipt Ok(string stage, bool? approved = null, DocumentKind? docs = null) => new()
    {
        Status = ReceiptStatus.Succeeded,
        ReviewApproved = approved,
        Documents = docs is { } k ? new() { new DocumentSummary { Kind = k, Sha256 = new string('e', 64), ByteLen = 5 } } : new(),
        Coding = new CodingReceipt { Checks = AllDone(stage) },
    };

    private static StepReceipt Red() => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = false,
        Documents = new() { new DocumentSummary { Kind = DocumentKind.TestReport, Sha256 = new string('d', 64), ByteLen = 10 } },
        Coding = new CodingReceipt { Checks = AllDone(P.Red), TestsWritten = 3, TestsFailed = 3, FailReason = P.FailAssertion, RedTestsSha256 = RedSha },
    };

    private static StepReceipt Green() => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Green), RedTestsSha256 = RedSha },
    };

    private static StepReceipt Refactor() => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Refactor), RedTestsSha256 = RedSha },
    };

    private static StepReceipt Verify() => new()
    {
        Status = ReceiptStatus.Succeeded,
        TestsPassed = true,
        LintPassed = true,
        Coding = new CodingReceipt { Checks = AllDone(P.Verify) },
    };
}
