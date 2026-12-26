using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using P = Tamma.ElsaServer.BrainCell.DesktopTriagePolicy;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL kill and restart tests for <c>desktop-triage</c>.
/// Covers all 7 reachable matrix points (DuringFanOut and WhenChildrenComeBack are N/A because
/// <c>desktop-triage</c> never spawns Elsa child runs; <c>split.create</c> is a client step).
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillTriage")]
public class TriageRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller TriageCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-triage",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    internal static readonly RealKillFlowSpec Spec = new()
    {
        ShortName = "triage",
        Caller = TriageCaller,
        StartAsync = (client, runId, thread) => MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = TriageCaller,
            WorkflowId = P.WorkflowId,
            Issue = new IssueContext { Title = "Real kill triage", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v2",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Issue },
        })),
        PrepareTransitionToQuestionAsync = async (client, runId, atMark) =>
        {
            ExpectExecute(atMark, P.Mark);
            var atContext = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, atMark, P.Mark, OkReceipt())));
            ExpectExecute(atContext, P.Context);
            var atScore = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, atContext, P.Context, OkReceipt())));
            ExpectExecute(atScore, P.Score);
            var atAsk = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, atScore, P.Score, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Triage = new TriageReceipt { Clarity = "ambiguous" },
            })));
            ExpectExecute(atAsk, P.Ask);
            // Completing ambiguity.ask transitions into AwaitHuman("ambiguity.ask").
            return (atAsk, P.Ask, OkReceipt());
        },
        QuestionStageId = P.Ask,
        AcceptedChoice = "answer",
        ConflictingChoice = "needs-human",
        AcceptedBy = AnsweredBy.User,
        AcceptedAnswerText = "clarified scope",
        AssertQuestion = wait =>
        {
            wait.ReasonCode.Should().NotBeNullOrWhiteSpace();
            wait.Options.Select(o => o.Choice).Should().Contain("answer");
        },
        FinishAfterQuestionAsync = async (client, runId, atFold) =>
        {
            ExpectExecute(atFold, P.Fold);
            var atAc = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, atFold, P.Fold, OkReceipt())));
            ExpectExecute(atAc, P.Criteria);
            var atDraft = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, atAc, P.Criteria, OkReceipt())));
            ExpectExecute(atDraft, P.Draft);
            var cur = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, atDraft, P.Draft, new StepReceipt
            {
                Status = ReceiptStatus.Succeeded,
                Triage = new TriageReceipt { Kind = "backend-bug", Priority = "p1", Automation = "auto", Split = false },
            })));

            for (var i = 0; i < 4; i++)
            {
                var reviewStage = P.ReviewStage(i, v3: false);
                ExpectExecute(cur, reviewStage);
                cur = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, cur, reviewStage, new StepReceipt
                {
                    Status = ReceiptStatus.Succeeded,
                    ReviewApproved = true,
                })));
            }

            ExpectExecute(cur, P.WriteLabels);
            var atUnmark = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, cur, P.WriteLabels, OkReceipt())));
            ExpectExecute(atUnmark, P.Unmark);
            var done = await MustOk(client.NextStepAsync(NextReq(TriageCaller, runId, atUnmark, P.Unmark, OkReceipt())));
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        },
        ExpectedStagesInOrder = new[]
        {
            P.Mark, P.Context, P.Score, P.Ask, P.Fold, P.Criteria, P.Draft,
            P.ReviewStage(0, v3: false), P.ReviewStage(1, v3: false), P.ReviewStage(2, v3: false), P.ReviewStage(3, v3: false),
            P.WriteLabels, P.Unmark,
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

    private static StepReceipt OkReceipt() => new() { Status = ReceiptStatus.Succeeded };
}
