using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopRequirementsPolicy;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL kill and restart tests for <c>desktop-requirements</c>.
/// Covers all 7 reachable matrix points (DuringFanOut and WhenChildrenComeBack are N/A because
/// <c>desktop-requirements</c> never spawns child runs).
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillRequirements")]
public class RequirementsRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller ReqCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-req",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    internal static readonly RealKillFlowSpec Spec = new()
    {
        ShortName = "req",
        Caller = ReqCaller,
        StartAsync = (client, runId, thread) => MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = ReqCaller,
            WorkflowId = P.WorkflowId,
            Issue = new IssueContext { Title = "Real kill requirements", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
        })),
        PrepareTransitionToQuestionAsync = async (client, runId, atAssess) =>
        {
            ExpectExecute(atAssess, P.Assess);
            var atAsk = await MustOk(client.NextStepAsync(NextReq(ReqCaller, runId, atAssess, P.Assess, Verdict(P.VerdictClarify))));
            ExpectExecute(atAsk, P.Ask);
            // ask receipt transitions into AwaitHuman("ask", clarifying_questions).
            return (atAsk, P.Ask, Questions(("Which users can export?", new[] { "Admins", "Everyone" })));
        },
        QuestionStageId = P.Ask,
        AcceptedChoice = P.ChoiceAnswer,
        ConflictingChoice = P.ChoiceEscalate,
        AcceptedBy = AnsweredBy.User,
        AcceptedAnswerText = "Admins only",
        AssertQuestion = wait =>
        {
            wait.Questions.Should().ContainSingle(q => q.Text.Contains("export", StringComparison.OrdinalIgnoreCase));
        },
        FinishAfterQuestionAsync = async (client, runId, atIncorp) =>
        {
            _ = await FinishRequirementsAsync(client, runId, atIncorp);
        },
        FinishAfterQuestionWithResumesAsync = FinishRequirementsAsync,
        ExpectedStagesInOrder = new[] { P.Assess, P.Ask, P.Incorporate, P.Assess, P.Write, P.Approve },
        ExpectedHumanResumes = 2,
    };

    private static async Task<IReadOnlyList<(string WaitId, string Choice, AnsweredBy By)>> FinishRequirementsAsync(
        IBridgeClient client, string runId, InternalCellDirectiveResponse atIncorp)
    {
        ExpectExecute(atIncorp, P.Incorporate);
        var atAssess2 = await MustOk(client.NextStepAsync(NextReq(ReqCaller, runId, atIncorp, P.Incorporate, NewQuestions(false))));
        ExpectExecute(atAssess2, P.Assess);
        var atWrite = await MustOk(client.NextStepAsync(NextReq(ReqCaller, runId, atAssess2, P.Assess, Verdict(P.VerdictProceed))));
        ExpectExecute(atWrite, P.Write);
        var atApprove = await MustOk(client.NextStepAsync(NextReq(ReqCaller, runId, atWrite, P.Write, new StepReceipt
        {
            Status = ReceiptStatus.Succeeded,
            Documents = new() { new DocumentSummary { Kind = DocumentKind.Summary, Sha256 = new string('c', 64), ByteLen = 42 } },
        })));
        var approveWait = ExpectAwaitHuman(atApprove, P.Approve);
        var done = await MustOk(client.RespondAsync(RespondReq(ReqCaller, runId, atApprove, approveWait.WaitId, P.ChoiceApprove, AnsweredBy.User)));
        done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        return new[] { (approveWait.WaitId, P.ChoiceApprove, AnsweredBy.User) };
    }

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

    private static StepReceipt Verdict(string v)
        => new() { Status = ReceiptStatus.Succeeded, Requirements = new RequirementsReceipt { Verdict = v } };

    private static StepReceipt NewQuestions(bool v)
        => new() { Status = ReceiptStatus.Succeeded, Requirements = new RequirementsReceipt { NewQuestions = v } };

    private static StepReceipt Questions(params (string Text, string[] Options)[] qs) => new()
    {
        Status = ReceiptStatus.Succeeded,
        Requirements = new RequirementsReceipt
        {
            Questions = qs.Select(q => new WaitQuestion { Text = q.Text, Options = q.Options.ToList() }).ToList(),
        },
    };
}
