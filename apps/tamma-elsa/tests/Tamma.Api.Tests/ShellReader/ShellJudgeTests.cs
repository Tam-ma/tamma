using FluentAssertions;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using NUnit.Framework;
using Tamma.Api.Services.Actions.ShellReader;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Actions;

namespace Tamma.Api.Tests.ShellReader;

/// <summary>
/// Desktop #587's judge on the API server: the reader builds the prompt and checks the reply, the
/// Orchestrator's model only names actions. At most four run at once, each within its deadline;
/// anything that goes wrong is a person's.
/// </summary>
[TestFixture]
public sealed class ShellJudgeTests
{
    private static readonly Guid Tenant = Guid.NewGuid();

    private sealed class Reader : IShellCommandReader, IDisposable
    {
        public bool Disposed { get; private set; }
        public void Dispose() => Disposed = true;

        public ShellJudgePrompt Prompt { get; set; } = new("prompt", null);
        public ShellJudgeVerdict Verdict { get; set; } = new("allowed", "fs.read", 30, new[] { new ShellJudgedAction(1, "fs.read", 30) });
        public bool IsConfigured => true;

        public Task<ShellReading> ReadAsync(string command, ShellReadContext context, int? dial = null, CancellationToken ct = default) =>
            throw new NotSupportedException();

        public Task<ShellJudgePrompt> JudgePromptAsync(string command, ShellReadContext context, int dial, CancellationToken ct = default) =>
            Task.FromResult(Prompt);

        public Task<ShellJudgeVerdict> JudgeReplyAsync(string command, ShellReadContext context, int dial, string reply, CancellationToken ct = default) =>
            Task.FromResult(Verdict);
    }

    private sealed class Model : IShellJudgeModel
    {
        public TaskCompletionSource? Hold { get; set; }
        public Exception? Throw { get; set; }
        public string? Reply { get; set; } = "reply";
        public string? Error { get; set; }
        public int Calls;

        public async Task<ShellJudgeModelAnswer> AskAsync(Guid tenantId, string prompt, CancellationToken ct)
        {
            Interlocked.Increment(ref Calls);
            if (Throw is not null) throw Throw;
            if (Hold is not null) await Hold.Task.WaitAsync(ct);
            return new ShellJudgeModelAnswer(Reply, "p/m", Reply is null ? Error ?? "PROVIDER_ERROR" : null, 7, 2, 0.02m);
        }
    }

    private static ShellJudge Judge(TimeSpan? deadline = null, Reader? reader = null) =>
        new(NullLogger<ShellJudge>.Instance, reader ?? new Reader(), deadline);

    private static Task<ShellJudgement> Run(ShellJudge judge, Model model, CancellationToken ct = default) =>
        judge.JudgeAsync(Tenant, "eval x", ShellReadContext.None, 70, model, ct);

    [Test]
    public async Task TheEnginesAllow_WithinTheDial_Allows()
    {
        using var judge = Judge();

        var j = await Run(judge, new Model());

        j.Should().BeEquivalentTo(new { Outcome = "allowed", Allowed = true, ModelCalled = true, Model = "p/m", Level = 30, InputTokens = 7, OutputTokens = 2, CostUsd = 0.02m });
    }

    [Test]
    public async Task AFifthJudgeAtOnce_IsBusy_APersonsCall()
    {
        using var judge = Judge();
        var model = new Model { Hold = new TaskCompletionSource() };
        var running = Enumerable.Range(0, ShellJudge.MaxRunning).Select(_ => Run(judge, model)).ToList();
        while (Volatile.Read(ref model.Calls) < ShellJudge.MaxRunning) await Task.Delay(5);

        var fifth = await Run(judge, model);

        fifth.Should().BeEquivalentTo(new { Outcome = "busy", Allowed = false, ModelCalled = false });
        model.Hold.SetResult();
        (await Task.WhenAll(running)).Should().OnlyContain(j => j.Allowed);
        (await Run(judge, new Model())).Allowed.Should().BeTrue("a place is freed when a judge ends");
    }

    [Test]
    public async Task PastTheDeadline_ItIsAPersons()
    {
        using var judge = Judge(TimeSpan.FromMilliseconds(50));

        var j = await Run(judge, new Model { Hold = new TaskCompletionSource() });

        j.Should().BeEquivalentTo(new { Outcome = "timeout", Allowed = false, ModelCalled = true });
    }

    [Test]
    public void TheDefaultDeadline_Is20Seconds_AsDesktop() =>
        Judge().Deadline.Should().Be(TimeSpan.FromSeconds(20));

    [Test]
    public async Task NoReplyFromTheModel_OrAFailure_IsAPersons()
    {
        using var judge = Judge();

        (await Run(judge, new Model { Reply = null })).Outcome.Should().Be("model_failed");
        (await Run(judge, new Model { Throw = new HttpRequestException("down") })).Outcome.Should().Be("failed");
    }

    [Test]
    public async Task ACancelledCall_IsNotSwallowed()
    {
        using var judge = Judge();
        using var cts = new CancellationTokenSource();
        var pending = Run(judge, new Model { Hold = new TaskCompletionSource() }, cts.Token);
        cts.Cancel();

        await FluentActions.Awaiting(() => pending).Should().ThrowAsync<OperationCanceledException>();
    }

    [Test]
    public async Task AReplyAllowedAboveTheDial_IsEscalated()
    {
        using var judge = Judge(reader: new Reader { Verdict = new ShellJudgeVerdict("allowed", "fs.write", 85, new[] { new ShellJudgedAction(1, "fs.write", 85) }) });

        var j = await Run(judge, new Model());

        j.Should().BeEquivalentTo(new { Outcome = "escalated", Allowed = false, Level = 85 });
    }

    [Test]
    public async Task ATenantOutOfJudgeBudget_IsAPersons_WithItsOwnOutcome()
    {
        using var judge = Judge();

        var j = await Run(judge, new Model { Reply = null, Error = ShellJudgeModelAnswer.BudgetExceeded });

        j.Should().BeEquivalentTo(new { Outcome = "budget", Allowed = false, ModelCalled = true });
    }

    [Test]
    public async Task AJudgeStillRunningWhenTheJudgeIsDisposed_EndsWithoutAnError()
    {
        var reader = new Reader();
        var judge = Judge(reader: reader);
        var model = new Model { Hold = new TaskCompletionSource() };
        var running = Run(judge, model);
        while (Volatile.Read(ref model.Calls) < 1) await Task.Delay(5);

        judge.Dispose();
        model.Hold.SetResult();

        (await running).Allowed.Should().BeTrue("the judge's places are not torn down under a running judge");
        reader.Disposed.Should().BeTrue("the judge stops its own reader process");
    }

    // ----- The tenant's own policy for each action the model named -----

    private const int ShellLevel = 10;

    private static CatalogDefaultToolLoopAutonomyGate Gate(Dictionary<string, int>? levels = null) =>
        new(70, d => levels is not null && levels.TryGetValue(d.Key.ToWire(), out var l) ? l : ShellLevel);

    private static ShellJudgement Allowed(params (string Action, int Level)[] named) =>
        new("allowed", true, true, "p/m", named[0].Action, named[0].Level,
            named.Select((n, i) => new ShellJudgedAction(i + 1, n.Action, n.Level)).ToList(), 1);

    private sealed class DisablingGate(CatalogDefaultToolLoopAutonomyGate inner, string disabled) : IToolLoopAutonomyGate
    {
        public ToolLoopGateDecision Evaluate(string toolName, string? argumentsJson) => inner.Evaluate(toolName, argumentsJson);
        public ToolLoopGateDecision Evaluate(string toolName, string? argumentsJson, int dial) => inner.Evaluate(toolName, argumentsJson, dial);
        public ToolLoopGateDecision EvaluateAction(ActionKey key, int dial) =>
            key.ToWire() == disabled
                ? new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, key, 5, dial, AutonomyGateEvaluator.ReasonDisabled)
                : inner.EvaluateAction(key, dial);
    }

    [Test]
    public void AJudgedAllow_ThePolicyAllowsForEveryNamedAction_Stands()
    {
        var gate = Gate();
        var shell = gate.Evaluate("Bash", """{"command":"eval x"}""", 70);
        var j = Allowed(("fs.read", 30), ("net.fetch", 40));

        ShellJudge.UnderPolicy(j, gate, shell, 70).Should().BeSameAs(j);
    }

    [Test]
    public void ANamedActionTheTenantTurnedOff_IsPolicyRefused()
    {
        var inner = Gate();
        var gate = new DisablingGate(inner, "effect:fs.read.outside");
        var shell = gate.Evaluate("Bash", """{"command":"eval x"}""", 70);

        var j = ShellJudge.UnderPolicy(Allowed(("fs.read", 30), ("fs.read.outside", 30)), gate, shell, 70);

        j.Should().BeEquivalentTo(new { Allowed = false, Outcome = ShellJudge.PolicyRefused });
    }

    [Test]
    public void ANamedActionAboveTheTenantsFloor_IsEscalated()
    {
        var gate = Gate(new Dictionary<string, int> { ["effect:shell.run"] = 85 });
        var shell = gate.Evaluate("Bash", """{"command":"eval x"}""", 70);

        var j = ShellJudge.UnderPolicy(Allowed(("fs.read", 30)), gate, shell, 70);

        j.Should().BeEquivalentTo(new { Allowed = false, Outcome = "escalated" });
    }

    [Test]
    public void AnAllowWithNoDecidingAction_IsAlwaysAsk_EvenWhereTheTenantLoweredShellOpaque()
    {
        var gate = Gate(new Dictionary<string, int> { ["effect:shell.opaque"] = 5 });
        var shell = gate.Evaluate("Bash", """{"command":"eval x"}""", 70);
        var j = new ShellJudgement("allowed", true, true, "p/m", null, 30, new[] { new ShellJudgedAction(1, "fs.read", 30) }, 1);

        ShellJudge.UnderPolicy(j, gate, shell, 70).Should().BeEquivalentTo(new { Allowed = false, Outcome = "escalated" });
    }

    [Test]
    public void AJudgementThatDidNotAllow_IsLeftAsItIs()
    {
        var gate = Gate();
        var j = new ShellJudgement("timeout", false, true, "p/m", null, null, Array.Empty<ShellJudgedAction>(), 1);

        ShellJudge.UnderPolicy(j, gate, gate.Evaluate("Bash", """{"command":"x"}""", 70), 70).Should().BeSameAs(j);
    }

    // ----- The Orchestrator's model, and the tenant's daily judge spend -----

    private sealed class Clock(DateTimeOffset now) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => now;
        public void Advance(TimeSpan by) => now += by;
    }

    private static (OrchestratorShellJudgeModel Model, Mock<IOrchestratorTurnRunner> Turns, ShellJudgeSpend Spend, Clock Time)
        OrchestratorModel(decimal maxUsdPerDay = 1m, OrchestratorTurnResult? result = null)
    {
        var configs = new Mock<IOrchestratorConfigService>();
        configs.Setup(c => c.ResolveForTenantAsync(Tenant, It.IsAny<CancellationToken>())).ReturnsAsync(new ResolvedOrchestratorConfig(
            new OrchestratorAgentConfig { Provider = "anthropic", Model = "m1", MaxUsdPerDay = maxUsdPerDay, MaxToolSteps = 9 }, "tenant", 1, DateTimeOffset.UtcNow));
        var turns = new Mock<IOrchestratorTurnRunner>();
        turns.Setup(t => t.RunTurnAsync(It.IsAny<OrchestratorTurnRequest>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result ?? new OrchestratorTurnResult(true, "reply", 100, 20, 0.4m));
        var time = new Clock(new DateTimeOffset(2026, 12, 7, 10, 0, 0, TimeSpan.Zero));
        var spend = new ShellJudgeSpend(time);
        return (new OrchestratorShellJudgeModel(configs.Object, turns.Object, spend), turns, spend, time);
    }

    [Test]
    public async Task TheOrchestratorsModel_IsAskedOnATurnOfItsOwn_WithNoToolsAndOneStep()
    {
        var (model, turns, _, _) = OrchestratorModel();
        OrchestratorTurnRequest? asked = null;
        turns.Setup(t => t.RunTurnAsync(It.IsAny<OrchestratorTurnRequest>(), It.IsAny<CancellationToken>()))
            .Callback<OrchestratorTurnRequest, CancellationToken>((r, _) => asked = r)
            .ReturnsAsync(new OrchestratorTurnResult(true, "reply", 100, 20, 0.4m));

        var answer = await model.AskAsync(Tenant, "PROMPT", CancellationToken.None);

        answer.Should().BeEquivalentTo(new { Text = "reply", Model = "anthropic/m1", Error = (string?)null, InputTokens = 100, OutputTokens = 20, CostUsd = 0.4m });
        asked!.TenantId.Should().Be(Tenant);
        asked.UserId.Should().BeNull();
        asked.Config.MaxToolSteps.Should().Be(1);
        asked.Tools.Should().BeEmpty();
        asked.Messages.Should().ContainSingle().Which.Content.Should().Be("PROMPT");
        asked.CorrelationId.Should().StartWith("orc-judge-");
    }

    [Test]
    public async Task AFailedTurn_GivesNoText_AndItsCode()
    {
        var (model, _, _, _) = OrchestratorModel(result: new OrchestratorTurnResult(false, "", 0, 0, 0m, ErrorCode: "BUDGET_EXCEEDED"));

        var answer = await model.AskAsync(Tenant, "PROMPT", CancellationToken.None);

        answer.Text.Should().BeNull();
        answer.Error.Should().Be(ShellJudgeModelAnswer.BudgetExceeded);
    }

    [Test]
    public async Task JudgeTurns_StopAtTheTenantsDailyLimit_AndStartAgainTheNextDay()
    {
        var (model, turns, spend, time) = OrchestratorModel(maxUsdPerDay: 1m);

        for (var i = 0; i < 3; i++) (await model.AskAsync(Tenant, "P", CancellationToken.None)).Text.Should().Be("reply");
        var fourth = await model.AskAsync(Tenant, "P", CancellationToken.None);

        fourth.Should().BeEquivalentTo(new { Text = (string?)null, Error = ShellJudgeModelAnswer.BudgetExceeded });
        turns.Verify(t => t.RunTurnAsync(It.IsAny<OrchestratorTurnRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(3));
        spend.SpentToday(Tenant).Should().Be(1.2m);
        spend.SpentToday(Guid.NewGuid()).Should().Be(0m, "each tenant has its own");

        time.Advance(TimeSpan.FromDays(1));
        (await model.AskAsync(Tenant, "P", CancellationToken.None)).Text.Should().Be("reply");
    }
}
