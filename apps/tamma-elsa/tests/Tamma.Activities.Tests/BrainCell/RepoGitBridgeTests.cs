using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Runtime;
using FluentAssertions;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using NUnit.Framework;
using Tamma.Activities.BrainCell;
using Tamma.Activities.Tests.BrainCell.BrainFlows;
using Tamma.Activities.Tests.Workflows;
using Tamma.ElsaServer.BrainCell;
using Tamma.ElsaServer.Workflows;

namespace Tamma.Activities.Tests.BrainCell;

/// <summary>
/// <c>git-commit-push</c> and <c>repo-hygiene</c> driven through the real bridge on the real
/// Elsa runtime (in-memory stores), the way a Desktop client drives them.
/// </summary>
[TestFixture]
[Category(ElsaRuntimeHarness.Category)]
public class RepoGitBridgeTests
{
    private const string Tenant = "tenant-a";
    private const string Seat = "seat-1";
    private ServiceProvider _provider = null!;

    [SetUp]
    public async Task SetUp()
    {
        var services = new ServiceCollection();
        services.AddLogging();
        services.AddSingleton<IConfiguration>(new ConfigurationBuilder().Build());
        services.AddSingleton<ICellCapabilityPolicy>(CellCapabilityPolicy.Desktop);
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

    [Test]
    public async Task GitCommitPush_happy_path_ends_pushed()
    {
        var r = await StartAsync(RepoGitPolicy.GitCommitPushId);
        ExpectExecute(r, "stage").ExactCalls.Should().ContainSingle().Which.Should().Be(new ExactCall.GitAction("stage"));
        r = await NextAsync(r, "stage", Receipt("staged"));
        ExpectExecute(r, "hygiene-check");
        r = await NextAsync(r, "hygiene-check", Receipt("clean", local: 2));

        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        wait.StageId.Should().Be("approve");
        wait.Kind.Should().Be(HumanWaitKind.ActionApproval);
        wait.Options.Select(o => (o.Id, o.ActionKey)).Should().Equal(("approve", "repo.commit"), ("decline", null));
        (wait.Purpose, wait.ActionKey).Should().Be(("approval", "repo.commit"));

        r = await RespondAsync(r, wait.WaitId, "approve");
        ExpectExecute(r, "commit").ExactCalls.Should().ContainSingle().Which
            .Should().Be(new ExactCall.GitAction("git-commit-push.commit"));
        r = await NextAsync(r, "commit", Receipt("committed"));
        ExpectExecute(r, "push").ExactCalls.Should().ContainSingle().Which
            .Should().Be(new ExactCall.GitAction("git-commit-push.push"));
        r = await NextAsync(r, "push", Receipt("pushed"));

        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        (await OutcomeAsync(r)).Should().Be("pushed");
    }

    [Test]
    public async Task GitCommitPush_staged_secret_blocks_before_approval()
    {
        var r = await StartAsync(RepoGitPolicy.GitCommitPushId);
        r = await NextAsync(r, "stage", Receipt("staged"));
        var preBlock = r;
        r = await NextAsync(r, "hygiene-check", Receipt("secret-staged", ReceiptStatus.Blocked, secret: 1));

        r.Decision.Should().BeOfType<InternalCellDecision.Escalate>()
            .Which.Directive.ReasonCode.Should().Be("blocked-secret");
        (await OutcomeAsync(r)).Should().Be("blocked-secret");

        var approval = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1",
            Caller = Caller(),
            ElsaInstanceId = r.ElsaInstanceId,
            BookmarkToken = preBlock.BookmarkToken,
            WaitId = "approve",
            Choice = "approve",
        }, default));
        approval.Error.Should().Be("instance_finished");
    }

    [TestCase("pushed", "pushed")]
    [TestCase("blocked-secret", "blocked-secret")]
    [TestCase("not-requested", "failed")]
    public async Task AgentPush_starts_at_the_checked_push_and_never_stages(string receipt, string expected)
    {
        var r = await StartAsync(RepoGitPolicy.GitCommitPushId, RepoGitPolicy.AgentPushTrigger);
        ExpectExecute(r, "push").ExactCalls.Should().ContainSingle().Which
            .Should().Be(new ExactCall.GitAction("git-commit-push.push"));
        r = await NextAsync(r, "push", Receipt(receipt));
        (await OutcomeAsync(r)).Should().Be(expected);
    }

    [Test]
    public async Task GitCommitPush_declined_is_not_delivered()
    {
        var r = await StartAsync(RepoGitPolicy.GitCommitPushId);
        r = await NextAsync(r, "stage", Receipt("staged"));
        r = await NextAsync(r, "hygiene-check", Receipt("clean"));
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        r = await RespondAsync(r, wait.WaitId, "decline");

        r.Decision.Should().BeOfType<InternalCellDecision.NotDelivered>();
        (await OutcomeAsync(r)).Should().Be("declined");
    }

    [Test]
    public async Task RepoHygiene_gaps_are_proposed_approved_and_applied()
    {
        var r = await StartAsync(RepoGitPolicy.RepoHygieneId);
        ExpectExecute(r, "hygiene-check");
        r = await NextAsync(r, "hygiene-check", Receipt("gaps-found", generated: 1));
        ExpectExecute(r, "propose");
        r = await NextAsync(r, "propose", Receipt("proposed"));
        var wait = r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait;
        (wait.Purpose, wait.ActionKey, wait.Options[0].ActionKey).Should().Be(("approval", "repo.untrack", "repo.untrack"));
        r = await RespondAsync(r, wait.WaitId, "approve");
        ExpectExecute(r, "apply");
        r = await NextAsync(r, "apply", Receipt("applied"));

        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        (await OutcomeAsync(r)).Should().Be("fixed");
    }

    [Test]
    public async Task RepoHygiene_clean_repo_completes_at_once()
    {
        var r = await StartAsync(RepoGitPolicy.RepoHygieneId);
        r = await NextAsync(r, "hygiene-check", Receipt("clean"));
        r.Decision.Should().BeOfType<InternalCellDecision.Complete>();
        (await OutcomeAsync(r)).Should().Be("clean");
    }

    [Test]
    public async Task V1_client_cannot_start_the_repo_workflows()
    {
        var result = await Bridge(b => b.StartAsync(StartRequest(RepoGitPolicy.GitCommitPushId, "v1"), default));
        result.Ok.Should().BeFalse();
        result.StatusCode.Should().Be(422);
    }

    // ── helpers ─────────────────────────────────────────────────────────

    private async Task<BrainCellResult<T>> Bridge<T>(Func<IBrainCellBridgeService, Task<BrainCellResult<T>>> call)
    {
        using var scope = _provider.CreateScope();
        return await call(scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>());
    }

    private async Task<InternalCellDirectiveResponse> StartAsync(string workflowId, string? trigger = null)
    {
        var result = await Bridge(b => b.StartAsync(StartRequest(workflowId, "v2", trigger), default));
        result.Ok.Should().BeTrue($"start failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> NextAsync(InternalCellDirectiveResponse current, string stage, StepReceipt receipt)
    {
        var result = await Bridge(b => b.NextStepAsync(new InternalCellNextStepRequest
        {
            RunId = "run-1",
            Caller = Caller(),
            ElsaInstanceId = current.ElsaInstanceId,
            BookmarkToken = current.BookmarkToken,
            StepSeq = 1,
            StageId = stage,
            Receipt = receipt,
        }, default));
        result.Ok.Should().BeTrue($"next-step at '{stage}' failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> RespondAsync(InternalCellDirectiveResponse current, string waitId, string choice)
    {
        var result = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1",
            Caller = Caller(),
            ElsaInstanceId = current.ElsaInstanceId,
            BookmarkToken = current.BookmarkToken,
            WaitId = waitId,
            Choice = choice,
        }, default));
        result.Ok.Should().BeTrue($"respond failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<string?> OutcomeAsync(InternalCellDirectiveResponse r)
    {
        using var scope = _provider.CreateScope();
        var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(r.ElsaInstanceId);
        var state = await client.ExportStateAsync();
        state.Status.Should().Be(WorkflowStatus.Finished);
        return state.Output.TryGetValue(RepoGitPolicy.OutcomeOutput, out var o) ? o?.ToString() : null;
    }

    private static InternalStep ExpectExecute(InternalCellDirectiveResponse r, string stage)
    {
        var step = r.Decision.Should().BeOfType<InternalCellDecision.Execute>().Subject.Step;
        step.StageId.Should().Be(stage);
        return step;
    }

    private static InternalCaller Caller()
        => new() { TenantId = Tenant, SeatId = Seat, SeatTier = SeatTier.Pro, Pool = CellPool.Desktop };

    private static InternalCellStartRequest StartRequest(string workflowId, string protocolVersion, string? trigger = null) => new()
    {
        RunId = "run-" + Guid.NewGuid().ToString("N")[..8],
        Caller = Caller(),
        WorkflowId = workflowId,
        Issue = new IssueContext { Title = "Commit agent changes" },
        ProtocolVersion = protocolVersion,
        Trigger = trigger,
    };

    private static StepReceipt Receipt(
        string outcome, ReceiptStatus status = ReceiptStatus.Succeeded, int secret = 0, int generated = 0, int local = 0) => new()
    {
        Status = status,
        Outcome = outcome,
        Counts = new Dictionary<string, int> { ["secret"] = secret, ["generated"] = generated, ["local"] = local },
    };
}
