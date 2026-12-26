using FluentAssertions;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;
using static Tamma.Activities.Tests.BrainCell.RealKill.RealKillScenarioRunner;

namespace Tamma.Activities.Tests.BrainCell.RealKill;

/// <summary>
/// Real-process, real-PostgreSQL kill and restart tests for a plain catalog flow
/// (<c>kill-catalog-basic</c>: <c>first</c> -&gt; <c>ask</c> gate -&gt; <c>last</c> -&gt; complete).
/// Covers all 7 reachable matrix points (DuringFanOut and WhenChildrenComeBack are N/A because
/// this plain catalog flow has no <c>sub_flow</c> stages; those are covered by
/// <see cref="CatalogFanOutRealKillTests"/> and <see cref="CatalogNestedSubFlowRealKillTests"/>).
/// </summary>
[TestFixture]
[Category("RealKill")]
[Category("RealKillCatalogBasic")]
public class CatalogBasicRealKillTests
{
    private PostgresKillHarness _harness = null!;

    private static readonly InternalCaller CatalogCaller = new()
    {
        TenantId = "7d1f6a52-3a51-4a5e-9a52-0b8d1d1a7c01",
        SeatId = "seat-rk-cat-basic",
        SeatTier = SeatTier.Pro,
        Pool = CellPool.Desktop,
    };

    internal static readonly RealKillFlowSpec Spec = new()
    {
        ShortName = "catbasic",
        Caller = CatalogCaller,
        StartAsync = (client, runId, thread) => MustOk(client.StartAsync(new InternalCellStartRequest
        {
            RunId = runId,
            Caller = CatalogCaller,
            WorkflowId = PostgresKillHarness.CatalogBasicFlowId,
            Issue = new IssueContext { Title = "Real kill catalog basic", Summary = string.Empty, Labels = new(), Language = "csharp" },
            ProtocolVersion = "v3",
            RunContext = new RunContext { DeviceId = "dev-rk-1", ThreadId = thread, ProjectId = "proj-rk-1", Origin = RunOrigin.Chat },
            Capabilities = new() { BrainCellCapabilities.FullV3 },
        })),
        PrepareTransitionToQuestionAsync = (_, _, atFirst) =>
        {
            ExpectExecute(atFirst, "first");
            return Task.FromResult((atFirst, "first", new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer }));
        },
        QuestionStageId = "ask",
        AcceptedChoice = "approve",
        ConflictingChoice = "decline",
        AcceptedBy = AnsweredBy.User,
        FinishAfterQuestionAsync = async (client, runId, atLast) =>
        {
            ExpectExecute(atLast, "last");
            var done = await MustOk(client.NextStepAsync(NextReq(CatalogCaller, runId, atLast, "last",
                new StepReceipt { Status = ReceiptStatus.Succeeded, ExecutedRole = BrainRole.Developer })));
            done.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        },
        ExpectedStagesInOrder = new[] { "first", "ask", "last" },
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
