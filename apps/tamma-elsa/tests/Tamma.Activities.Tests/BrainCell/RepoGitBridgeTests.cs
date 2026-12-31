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
    private ElsaRuntimeHarness.Host _provider = null!;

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
        _provider = await ElsaRuntimeHarness.StartHostAsync(services);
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

    [TestCase("pushed", "step.failed", "failed")]
    [TestCase("pushed", "pushed", "pushed")]
    public async Task A_push_that_its_own_words_deny_is_none(string outcome, string notes, string expected)
    {
        var r = await StartAsync(RepoGitPolicy.GitCommitPushId, RepoGitPolicy.AgentPushTrigger);
        r = await NextAsync(r, "push", new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = outcome, Notes = notes });
        (await OutcomeAsync(r)).Should().Be(expected);
    }

    /// <summary>An evaluation judges the receipt as advancing does, with the words this step may name.</summary>
    [TestCase("pushed", null, GateVerdict.Pass)]
    [TestCase("pushed", "pushed", GateVerdict.Pass)]
    [TestCase("pushed", "step.failed", GateVerdict.Revise)]
    [TestCase("committed", null, GateVerdict.Revise)]
    [TestCase("blocked-secret", "blocked-secret", GateVerdict.Escalate)]
    [TestCase("pushed", null, GateVerdict.Revise, ReceiptStatus.Failed)]
    [TestCase("pushed", null, GateVerdict.Revise, ReceiptStatus.Blocked)]
    [TestCase("pushed", null, GateVerdict.Revise, ReceiptStatus.NeedsRevision)]
    [TestCase("blocked-secret", null, GateVerdict.Escalate, ReceiptStatus.Failed)]
    [TestCase("blocked-secret", null, GateVerdict.Escalate, ReceiptStatus.Blocked)]
    [TestCase("blocked-secret", null, GateVerdict.Escalate, ReceiptStatus.NeedsRevision)]
    public async Task An_evaluation_judges_the_receipt_as_it_counts(string outcome, string? notes, GateVerdict verdict, ReceiptStatus status = ReceiptStatus.Succeeded)
    {
        var r = await StartAsync(RepoGitPolicy.GitCommitPushId, RepoGitPolicy.AgentPushTrigger);
        var judged = await Bridge(b => b.EvaluateAsync(new InternalCellEvaluateRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = r.ElsaInstanceId, BookmarkToken = r.BookmarkToken,
            Kind = EvaluateKind.Gate, Autonomy = AutonomyLevel.Guided,
            Receipt = new StepReceipt { Status = status, Outcome = outcome, Notes = notes },
        }, default));
        judged.Value!.Verdict.Should().Be(verdict);
    }

    [TestCase("skipped", "needs-you")]
    [TestCase("skipped; step.failed", "failed")]
    public async Task A_step_may_name_its_own_outcome_beside_a_success(string notes, string expected)
    {
        var r = await StartAsync(RepoGitPolicy.RepoHygieneId);
        r = await NextAsync(r, "hygiene-check", new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "gaps-found", Notes = "gaps-found" });
        r = await NextAsync(r, "propose", Receipt("proposed"));
        r = await RespondAsync(r, r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId, "approve");
        r = await NextAsync(r, "apply", new StepReceipt { Status = ReceiptStatus.Succeeded, Outcome = "skipped", Notes = notes });
        (await OutcomeAsync(r)).Should().Be(expected);
    }

    /// <summary>
    /// A receipt with nothing but a secret, in the shapes the contract allows: the outcome and the counts, and no notes and no action.
    /// Hygiene goes on to the repair.
    /// </summary>
    [TestCase("secret-staged", ReceiptStatus.Succeeded, "fixed")]
    [TestCase("secret-staged", ReceiptStatus.Blocked, "fixed")]
    [TestCase("secret-tracked", ReceiptStatus.Succeeded, "secret-tracked-rotate")]
    [TestCase("secret-tracked", ReceiptStatus.Blocked, "secret-tracked-rotate")]
    public async Task RepoHygiene_with_only_a_secret_goes_on_to_the_repair(string outcome, ReceiptStatus status, string expected)
    {
        var r = await StartAsync(RepoGitPolicy.RepoHygieneId);
        r = await NextAsync(r, "hygiene-check", Receipt(outcome, status, secret: 1));
        ExpectExecute(r, "propose");
        r = await NextAsync(r, "propose", Receipt("proposed"));
        r = await RespondAsync(r, r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId, "approve");
        ExpectExecute(r, "apply");
        (await OutcomeAsync(await NextAsync(r, "apply", Receipt("applied")))).Should().Be(expected);
    }

    /// <summary>Something else failed beside it: neither flow goes on, and both say that there is a secret.</summary>
    [Test]
    public async Task A_check_that_does_not_count_ends_the_run_and_the_secret_is_still_told(
        [Values("secret-staged", "secret-tracked")] string outcome, [Values("step.failed", "hygiene_action.a_new_word", null)] string? notes)
    {
        var receipt = new StepReceipt
        {
            Status = ReceiptStatus.Succeeded, Outcome = outcome, Notes = notes, ActionOutcome = notes is null ? ActionOutcome.Denied : null,
            Counts = new() { ["secret"] = 1 },
        };
        foreach (var (flow, expected) in new[] { (RepoGitPolicy.GitCommitPushId, "blocked-secret"), (RepoGitPolicy.RepoHygieneId, "secret-tracked-rotate") })
        {
            var r = await StartAsync(flow);
            if (flow == RepoGitPolicy.GitCommitPushId) r = await NextAsync(r, "stage", Receipt("staged"));
            r = await NextAsync(r, "hygiene-check", receipt);
            r.Decision.Should().BeOfType<InternalCellDecision.Escalate>().Which.Directive.ReasonCode.Should().Be(expected);
            (await OutcomeAsync(r)).Should().Be(expected);
        }
    }

    private const string ReplaceIt = "A secret was found in the repository and has to be replaced.";

    /// <summary>
    /// Every way a run ends after the check, as the client reads it: a receipt, an answer, a step the client gave up on, a cancel and
    /// the cell's deadline. The code of the end is the same with and without a tracked secret; what has to be replaced stands in its text.
    /// </summary>
    [TestCase("propose", "nothing-to-propose", "secret-tracked-rotate")]
    [TestCase("propose", "failed", "failed")]
    [TestCase("propose", "expired", "failed")]
    [TestCase("propose", "cancel", "cancelled")]
    [TestCase("propose", "deadline", "run_expired")]
    [TestCase("approve", "decline", "secret-tracked-rotate")]
    [TestCase("approve", "cancel", "cancelled")]
    [TestCase("apply", "applied", "secret-tracked-rotate")]
    [TestCase("apply", "skipped", "secret-tracked-rotate")]
    [TestCase("apply", "failed", "failed")]
    [TestCase("apply", "expired", "failed")]
    [TestCase("apply", "cancel", "cancelled")]
    [TestCase("apply", "deadline", "run_expired")]
    [TestCase("changed", "failed", "failed")]
    [TestCase("changed", "cancel", "cancelled")]
    public async Task RepoHygiene_every_end_after_a_tracked_secret_says_that_it_has_to_be_replaced(string at, string how, string code)
    {
        var (kind, reason, text) = await EndAsync("secret-tracked", at, how);
        (kind, reason).Should().Be((how is "cancel" or "deadline" ? "halt" : "escalate", code));
        text.Should().EndWith(ReplaceIt);
        if (code is not ("cancelled" or "run_expired")) text.Should().StartWith(code);
    }

    [TestCase("propose", "failed", "escalate", "failed")]
    [TestCase("propose", "cancel", "halt", "Cancelled by the user.")]
    [TestCase("apply", "deadline", "halt", "There was no news from the computer for too long, so the run was closed.")]
    [TestCase("approve", "decline", "not_delivered", null)]
    [TestCase("apply", "applied", "complete", null)]
    public async Task RepoHygiene_an_end_without_a_tracked_secret_reads_as_before(string at, string how, string kind, string? text)
    {
        var end = await EndAsync("secret-staged", at, how);
        (end.Kind, end.Text).Should().Be((kind, text));
    }

    /// <summary>A run saved by an earlier build has no mark of its own; it ends as it did.</summary>
    [Test]
    public async Task RepoHygiene_a_saved_run_can_still_be_cancelled()
    {
        var r = await AtAsync("secret-tracked", "propose");
        using (var scope = _provider.CreateScope())
        {
            var client = await scope.ServiceProvider.GetRequiredService<IWorkflowRuntime>().CreateClientAsync(r.ElsaInstanceId);
            var state = await client.ExportStateAsync();
            state.Properties.Remove("Tamma:BrainCell:SecretToReplace");
            await client.ImportStateAsync(state);
        }
        EndOf(await CancelAsync(r)).Should().Be(("halt", "cancelled", "Cancelled by the user."));
    }

    /// <summary>A repo-hygiene run after a check with <paramref name="found"/>, at propose, approve, apply, or at propose again after the proposal changed.</summary>
    private async Task<InternalCellDirectiveResponse> AtAsync(string found, string at)
    {
        var r = await StartAsync(RepoGitPolicy.RepoHygieneId);
        r = await NextAsync(r, "hygiene-check", Receipt(found, secret: 1));
        if (at == "propose") return r;
        r = await NextAsync(r, "propose", Receipt("proposed"));
        if (at == "approve") return r;
        r = await RespondAsync(r, WaitOf(r), "approve");
        return at == "apply" ? r : await NextAsync(r, "apply", Receipt("proposal-changed"));
    }

    private async Task<(string Kind, string? Reason, string? Text)> EndAsync(string found, string at, string how)
    {
        var r = await AtAsync(found, at);
        if (how == "deadline")
        {
            using (var scope = _provider.CreateScope())
            {
                var bridge = (ElsaBrainCellBridgeService)scope.ServiceProvider.GetRequiredService<IBrainCellBridgeService>();
                (await bridge.ExpireParkedRunAsync(r.ElsaInstanceId, DateTimeOffset.UtcNow.AddDays(1), default)).Should().BeTrue();
            }
            // The client reads the end when it comes back.
            return EndOf(await CancelAsync(r));
        }
        if (how != "cancel")
            return EndOf(how == "decline" ? await RespondAsync(r, WaitOf(r), how)
                : how == "expired" ? await ExpireAsync(r)
                : await NextAsync(r, at == "changed" ? "propose" : at, Receipt(how, how == "failed" ? ReceiptStatus.Failed : ReceiptStatus.Succeeded)));
        var first = EndOf(await CancelAsync(r));
        EndOf(await CancelAsync(r)).Should().Be(first, "asking again gives the same end");
        return first;
    }

    private static string WaitOf(InternalCellDirectiveResponse r) => r.Decision.Should().BeOfType<InternalCellDecision.AwaitHuman>().Subject.Wait.WaitId;

    private static (string Kind, string? Reason, string? Text) EndOf(InternalCellDirectiveResponse r) => r.Decision switch
    {
        InternalCellDecision.Escalate e => ("escalate", e.Directive.ReasonCode, e.Directive.Message),
        InternalCellDecision.Halt h => ("halt", h.Reason.Code == HaltCode.Cancelled ? "cancelled" : h.Reason.Code == HaltCode.RunExpired ? "run_expired" : h.Reason.Code.ToString(), h.Reason.Message),
        InternalCellDecision.NotDelivered => ("not_delivered", null, null),
        InternalCellDecision.Complete => ("complete", null, null),
        var other => (other.GetType().Name, null, null),
    };

    private async Task<InternalCellDirectiveResponse> CancelAsync(InternalCellDirectiveResponse at)
    {
        var result = await Bridge(b => b.CancelAsync(new InternalCellCancelRequest { RunId = "run-1", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId }, default));
        result.Ok.Should().BeTrue($"cancel failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    private async Task<InternalCellDirectiveResponse> ExpireAsync(InternalCellDirectiveResponse at)
    {
        var result = await Bridge(b => b.RespondAsync(new InternalCellRespondRequest
        {
            RunId = "run-1", Caller = Caller(), ElsaInstanceId = at.ElsaInstanceId, BookmarkToken = at.BookmarkToken,
            ResumeState = ResumeState.Interrupted, Expired = true,
        }, default));
        result.Ok.Should().BeTrue($"expiry failed: {result.StatusCode} {result.Error}");
        return result.Value!;
    }

    /// <summary>A client that does not have this step answers with a failure, without an outcome and without counts.</summary>
    [Test]
    public async Task RepoHygiene_a_client_without_the_step_ends_the_run_as_failed([Values("step.failed", null)] string? notes)
    {
        var r = await StartAsync(RepoGitPolicy.RepoHygieneId);
        r = await NextAsync(r, "hygiene-check", new StepReceipt { Status = ReceiptStatus.Failed, Notes = notes });
        (await OutcomeAsync(r)).Should().Be("failed");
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
