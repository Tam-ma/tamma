using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopDebugPolicy;
using T = Tamma.Activities.Tests.BrainCell.DesktopDebugPolicyTests;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL kill and restart tests for <c>desktop-debug</c>.
/// Covers all 7 reachable matrix points (DuringFanOut and WhenChildrenComeBack are N/A because
/// <c>desktop-debug</c> never spawns child runs).
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillDebug")]
public class DebugRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller DebugCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-debug",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    private static StepReceipt FromJson(string json) => BrainCellWire.Deserialize<StepReceipt>(json);

    internal static readonly RealKillFlowSpec Spec = new()
    {
        ShortName = "debug",
        Caller = DebugCaller,
        StartAsync = (client, runId, thread) => MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = DebugCaller,
            WorkflowId = P.WorkflowId,
            Issue = new IssueContext { Title = "Real kill debug", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
        })),
        PrepareTransitionToQuestionAsync = async (client, runId, atIntake) =>
        {
            ExpectExecute(atIntake, P.Intake);
            var atGather = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atIntake, P.Intake, FromJson(T.Intake(P.VerdictReady, P.EnvTargetRuntime)))));
            ExpectExecute(atGather, P.Gather);
            var atRepro = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atGather, P.Gather, FromJson(T.Gathered(P.EvidenceEnough)))));
            ExpectExecute(atRepro, P.Reproduce);
            var atRepro2 = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atRepro, P.Reproduce, FromJson(T.Repro(false)))));
            ExpectExecute(atRepro2, P.Reproduce);
            // Second failed reproduction transitions into AwaitHuman("reproduce", reason_code="not_reproduced").
            return (atRepro2, P.Reproduce, FromJson(T.Repro(false)));
        },
        QuestionStageId = P.Reproduce,
        AcceptedChoice = P.ChoiceNoRepro,
        ConflictingChoice = P.ChoiceEscalate,
        AcceptedBy = AnsweredBy.User,
        FinishAfterQuestionAsync = async (client, runId, atHyp) =>
        {
            ExpectExecute(atHyp, P.Hypothesize);
            var atExp = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atHyp, P.Hypothesize, FromJson(T.Hypotheses("h1", "h2")))));
            ExpectExecute(atExp, P.Experiment);
            var atRc = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atExp, P.Experiment, FromJson(T.Results(("h1", P.RuledOutResult), ("h2", P.Confirmed))))));
            ExpectExecute(atRc, P.RootCauseStage);
            var atRcRev = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atRc, P.RootCauseStage, FromJson(T.RootCauseDoc()))));
            ExpectExecute(atRcRev, P.RootCauseReview);
            var atFix = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atRcRev, P.RootCauseReview, FromJson(T.Approved(true)))));
            ExpectExecute(atFix, P.Fix);
            var atVerify = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atFix, P.Fix, FromJson(T.FixReceipt()))));
            ExpectExecute(atVerify, P.Verify);
            var atReview = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atVerify, P.Verify, FromJson(T.VerifyReceipt()))));
            ExpectExecute(atReview, P.Review);
            var done = await MustOk(client.NextStepAsync(NextReq(DebugCaller, runId, atReview, P.Review, FromJson(T.Approved(true)))));
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        },
        ExpectedStagesInOrder = new[]
        {
            P.Intake, P.Gather, P.Reproduce, P.Hypothesize, P.Experiment, P.RootCauseStage, P.RootCauseReview, P.Fix, P.Verify, P.Review,
        },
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
}
