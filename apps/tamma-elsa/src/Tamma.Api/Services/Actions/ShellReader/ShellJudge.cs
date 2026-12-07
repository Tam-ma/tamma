using System.Collections.Concurrent;
using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Orchestrator;
using Tamma.Core.Actions;

namespace Tamma.Api.Services.Actions.ShellReader;

/// <summary>The Orchestrator's model, asked one judge prompt with no tools.</summary>
public interface IShellJudgeModel
{
    Task<ShellJudgeModelAnswer> AskAsync(Guid tenantId, string prompt, CancellationToken ct);
}

/// <summary>
/// The model's reply text, or why there is none (<see cref="Error"/>); <see cref="Model"/> names
/// the model asked, with the call's tokens and cost.
/// </summary>
public sealed record ShellJudgeModelAnswer(
    string? Text, string Model, string? Error, int InputTokens = 0, int OutputTokens = 0, decimal CostUsd = 0m)
{
    /// <summary>The tenant's daily judge spend, or its account budget, is used up.</summary>
    public const string BudgetExceeded = "BUDGET_EXCEEDED";
}

/// <summary>
/// What the judge spent per tenant today (UTC), held by the API process like the
/// Orchestrator's own daily spend. Judge turns stop when it reaches the tenant's
/// <see cref="OrchestratorAgentConfig.MaxUsdPerDay"/>.
/// </summary>
public sealed class ShellJudgeSpend(TimeProvider? time = null)
{
    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly ConcurrentDictionary<Guid, (DateOnly Day, decimal Usd)> _spent = new();

    private DateOnly Today => DateOnly.FromDateTime(_time.GetUtcNow().UtcDateTime);

    public decimal SpentToday(Guid tenantId) =>
        _spent.TryGetValue(tenantId, out var s) && s.Day == Today ? s.Usd : 0m;

    public void Add(Guid tenantId, decimal usd)
    {
        if (usd <= 0m) return;
        var today = Today;
        _spent.AddOrUpdate(tenantId, (today, usd), (_, s) => s.Day == today ? (today, s.Usd + usd) : (today, usd));
    }
}

/// <summary>
/// The tenant's Orchestrator model (its configured provider and model, budget and credentials,
/// through <see cref="IOrchestratorTurnRunner"/>) on a turn of its own: a fresh
/// <c>orc-judge-…</c> correlation, no tools, one step. It never joins the Orchestrator's chat.
/// Judge turns count against the tenant's <see cref="OrchestratorAgentConfig.MaxUsdPerDay"/>
/// (<see cref="ShellJudgeSpend"/>); the turn runner also refuses a tenant whose account budget is used up.
/// </summary>
public sealed class OrchestratorShellJudgeModel(IOrchestratorConfigService configs, IOrchestratorTurnRunner turns, ShellJudgeSpend spend)
    : IShellJudgeModel
{
    private static readonly IToolExecutorRegistry NoTools =
        new ToolExecutorRegistry(Array.Empty<IToolExecutor>(), NullLogger<ToolExecutorRegistry>.Instance);

    public async Task<ShellJudgeModelAnswer> AskAsync(Guid tenantId, string prompt, CancellationToken ct)
    {
        var config = (await configs.ResolveForTenantAsync(tenantId, ct).ConfigureAwait(false)).Config with { MaxToolSteps = 1 };
        var model = $"{config.Provider}/{config.Model}";
        if (spend.SpentToday(tenantId) >= config.MaxUsdPerDay)
            return new ShellJudgeModelAnswer(null, model, ShellJudgeModelAnswer.BudgetExceeded);

        var result = await turns.RunTurnAsync(new OrchestratorTurnRequest(
            TenantId: tenantId,
            UserId: null,
            Config: config,
            Messages: new List<ConversationMessage> { new() { Role = "user", Content = prompt } },
            Registry: NoTools,
            Tools: Array.Empty<ResolvedTool>(),
            CorrelationId: $"orc-judge-{Guid.NewGuid():N}"), ct).ConfigureAwait(false);
        spend.Add(tenantId, result.CostUsd);
        return result.Success && !string.IsNullOrWhiteSpace(result.ResponseText)
            ? new ShellJudgeModelAnswer(result.ResponseText, model, null, result.InputTokens, result.OutputTokens, result.CostUsd)
            : new ShellJudgeModelAnswer(null, model, result.ErrorCode ?? "empty_reply", result.InputTokens, result.OutputTokens, result.CostUsd);
    }
}

/// <summary>
/// What the judge decided for one unclear shell call: <see cref="Allowed"/> only when the
/// reader's engine allowed the model's action list at a level within the dial and the tenant's
/// policy allows each named action. Everything else goes to a person. Names, levels, tokens and
/// cost only: never the command, the prompt or the reply.
/// </summary>
public sealed record ShellJudgement(
    string Outcome, bool Allowed, bool ModelCalled, string? Model, string? ActionId, int? Level,
    IReadOnlyList<ShellJudgedAction> Actions, double DelayMs,
    int InputTokens = 0, int OutputTokens = 0, decimal CostUsd = 0m);

/// <summary>
/// Desktop #587's judge on the API server. Only an ask the reader marked <c>unclear</c>, refused
/// by the dial alone, reaches it; a policy refusal and known always-ask actions never do. The
/// reader builds the prompt and checks the reply (one judge for both products), on a reader
/// process of the judge's own so a judge never makes an ordinary read wait; the Orchestrator's
/// model only names actions, and the engine decides by their levels. At most
/// <see cref="MaxRunning"/> judges run at once (past that, <c>busy</c>: a person decides), and
/// each has <see cref="Deadline"/> (then <c>timeout</c>). A judged answer is never remembered.
/// </summary>
public sealed class ShellJudge(ILogger<ShellJudge> logger, IShellCommandReader reader, TimeSpan? deadline = null) : IDisposable
{
    public const int MaxRunning = 4;

    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(20);

    /// <summary>A judged allow the tenant's policy refuses for one of the named actions.</summary>
    public const string PolicyRefused = "policy_refused";

    // Never disposed: a judge still running when the host stops releases it after Dispose.
    private readonly SemaphoreSlim _running = new(MaxRunning, MaxRunning);
    private readonly IShellCommandReader _reader = reader ?? throw new ArgumentNullException(nameof(reader));

    public TimeSpan Deadline { get; } = deadline ?? DefaultDeadline;

    public async Task<ShellJudgement> JudgeAsync(
        Guid tenantId, string command, ShellReadContext context, int dial, IShellJudgeModel model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(model);
        var watch = Stopwatch.StartNew();
        if (!_running.Wait(0)) return ToPerson("busy", false, null, watch);
        ShellJudgeModelAnswer? answer = null;
        var called = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Deadline);
            var prompt = await _reader.JudgePromptAsync(command, context, dial, limit.Token).ConfigureAwait(false);
            if (prompt.Prompt is null) return ToPerson(prompt.ToPerson ?? "unreadable", false, null, watch);

            called = true;
            answer = await model.AskAsync(tenantId, prompt.Prompt, limit.Token).ConfigureAwait(false);
            if (answer.Text is null)
                return ToPerson(answer.Error == ShellJudgeModelAnswer.BudgetExceeded ? "budget" : "model_failed", true, answer, watch);

            var verdict = await _reader.JudgeReplyAsync(command, context, dial, answer.Text, limit.Token).ConfigureAwait(false);
            // The reader's engine allows; the level is checked against this tenant's dial again.
            var allowed = verdict.Outcome == ShellJudgeVerdict.Allowed && verdict.Level <= dial && verdict.Level < ShellReading.AlwaysAsk;
            return new ShellJudgement(
                allowed || verdict.Outcome != ShellJudgeVerdict.Allowed ? verdict.Outcome : "escalated",
                allowed, true, answer.Model, verdict.ActionId, verdict.Level, verdict.Actions, Ms(watch),
                answer.InputTokens, answer.OutputTokens, answer.CostUsd);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToPerson("timeout", called, answer, watch);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The shell judge failed (tenant {TenantId}); the call goes to a person.", tenantId);
            return ToPerson("failed", called, answer, watch);
        }
        finally
        {
            _running.Release();
        }
    }

    /// <summary>
    /// A judged allow under the tenant's own policy: each action the model named, and the
    /// deciding one, is graded as a reading of that action would be (<see cref="ShellReadingGate"/>
    /// on the shell's decision). One the tenant's policy refuses makes it <see cref="PolicyRefused"/>,
    /// one above the dial <c>escalated</c>; either goes to a person.
    /// </summary>
    public static ShellJudgement UnderPolicy(
        ShellJudgement judgement, IToolLoopAutonomyGate gate, ToolLoopGateDecision shell, int dial)
    {
        ArgumentNullException.ThrowIfNull(judgement);
        if (!judgement.Allowed) return judgement;
        var named = judgement.Actions.Select(a => (a.ActionId, a.Level))
            .Append(judgement.ActionId is { } deciding
                ? (deciding, judgement.Level ?? ShellReading.AlwaysAsk)
                : (ShellReading.OpaqueAction, ShellReading.AlwaysAsk));
        foreach (var (actionId, level) in named)
        {
            var d = ShellReadingGate.Apply(gate, shell, new ShellReading(actionId, level, Array.Empty<ShellReadPart>(), null, null), dial);
            if (!d.IsDenied) continue;
            var byDial = d.Reason is AutonomyGateEvaluator.ReasonBelowMinAutonomy or AutonomyGateEvaluator.ReasonAlwaysHuman;
            return judgement with { Allowed = false, Outcome = byDial ? "escalated" : PolicyRefused };
        }
        return judgement;
    }

    private static ShellJudgement ToPerson(string outcome, bool called, ShellJudgeModelAnswer? answer, Stopwatch watch) =>
        new(outcome, false, called, answer?.Model, null, null, Array.Empty<ShellJudgedAction>(), Ms(watch),
            answer?.InputTokens ?? 0, answer?.OutputTokens ?? 0, answer?.CostUsd ?? 0m);

    private static double Ms(Stopwatch watch) => Math.Round(watch.Elapsed.TotalMilliseconds, 3);

    /// <summary>Stops the judge's own reader process.</summary>
    public void Dispose() => (_reader as IDisposable)?.Dispose();
}
