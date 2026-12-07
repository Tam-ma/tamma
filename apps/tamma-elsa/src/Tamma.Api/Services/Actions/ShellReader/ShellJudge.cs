using System.Diagnostics;
using Microsoft.Extensions.Logging.Abstractions;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Orchestrator;

namespace Tamma.Api.Services.Actions.ShellReader;

/// <summary>The Orchestrator's model, asked one judge prompt with no tools.</summary>
public interface IShellJudgeModel
{
    Task<ShellJudgeModelAnswer> AskAsync(Guid tenantId, string prompt, CancellationToken ct);
}

/// <summary>The model's reply text, or why there is none; <see cref="Model"/> names the model asked.</summary>
public sealed record ShellJudgeModelAnswer(string? Text, string Model, string? Error);

/// <summary>
/// The tenant's Orchestrator model (its configured provider and model, budget and credentials,
/// through <see cref="IOrchestratorTurnRunner"/>) on a turn of its own: a fresh
/// <c>orc-judge-…</c> correlation, no tools, one step. It never joins the Orchestrator's chat.
/// </summary>
public sealed class OrchestratorShellJudgeModel(IOrchestratorConfigService configs, IOrchestratorTurnRunner turns) : IShellJudgeModel
{
    private static readonly IToolExecutorRegistry NoTools =
        new ToolExecutorRegistry(Array.Empty<IToolExecutor>(), NullLogger<ToolExecutorRegistry>.Instance);

    public async Task<ShellJudgeModelAnswer> AskAsync(Guid tenantId, string prompt, CancellationToken ct)
    {
        var config = (await configs.ResolveForTenantAsync(tenantId, ct).ConfigureAwait(false)).Config with { MaxToolSteps = 1 };
        var model = $"{config.Provider}/{config.Model}";
        var result = await turns.RunTurnAsync(new OrchestratorTurnRequest(
            TenantId: tenantId,
            UserId: null,
            Config: config,
            Messages: new List<ConversationMessage> { new() { Role = "user", Content = prompt } },
            Registry: NoTools,
            Tools: Array.Empty<ResolvedTool>(),
            CorrelationId: $"orc-judge-{Guid.NewGuid():N}"), ct).ConfigureAwait(false);
        return result.Success && !string.IsNullOrWhiteSpace(result.ResponseText)
            ? new ShellJudgeModelAnswer(result.ResponseText, model, null)
            : new ShellJudgeModelAnswer(null, model, result.ErrorCode ?? "empty_reply");
    }
}

/// <summary>
/// What the judge decided for one unclear shell call: <see cref="Allowed"/> only when the
/// reader's engine allowed the model's action list at a level within the dial. Everything else
/// goes to a person. Names and levels only: never the command, the prompt or the reply.
/// </summary>
public sealed record ShellJudgement(
    string Outcome, bool Allowed, bool ModelCalled, string? Model, string? ActionId, int? Level,
    IReadOnlyList<ShellJudgedAction> Actions, double DelayMs);

/// <summary>
/// Desktop #587's judge on the API server. Only an ask the reader marked <c>unclear</c> reaches
/// it; policy and known always-ask actions never do. The reader builds the prompt and checks the
/// reply (one judge for both products); the Orchestrator's model only names actions, and the
/// engine decides by their levels. At most <see cref="MaxRunning"/> judges run at once (past
/// that, <c>busy</c>: a person decides), and each has <see cref="Deadline"/> (then
/// <c>timeout</c>). A judged answer is never remembered.
/// </summary>
public sealed class ShellJudge(ILogger<ShellJudge> logger, TimeSpan? deadline = null) : IDisposable
{
    public const int MaxRunning = 4;

    public static readonly TimeSpan DefaultDeadline = TimeSpan.FromSeconds(20);

    private readonly SemaphoreSlim _running = new(MaxRunning, MaxRunning);

    public TimeSpan Deadline { get; } = deadline ?? DefaultDeadline;

    public async Task<ShellJudgement> JudgeAsync(
        Guid tenantId, string command, ShellReadContext context, int dial,
        IShellCommandReader reader, IShellJudgeModel model, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentNullException.ThrowIfNull(model);
        var watch = Stopwatch.StartNew();
        if (!_running.Wait(0)) return ToPerson("busy", false, null, watch);
        string? modelName = null;
        var called = false;
        try
        {
            using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
            limit.CancelAfter(Deadline);
            var prompt = await reader.JudgePromptAsync(command, context, dial, limit.Token).ConfigureAwait(false);
            if (prompt.Prompt is null) return ToPerson(prompt.ToPerson ?? "unreadable", false, null, watch);

            called = true;
            var answer = await model.AskAsync(tenantId, prompt.Prompt, limit.Token).ConfigureAwait(false);
            modelName = answer.Model;
            if (answer.Text is null) return ToPerson("model_failed", true, modelName, watch);

            var verdict = await reader.JudgeReplyAsync(command, context, dial, answer.Text, limit.Token).ConfigureAwait(false);
            // The reader's engine allows; the level is checked against this tenant's dial again.
            var allowed = verdict.Outcome == ShellJudgeVerdict.Allowed && verdict.Level <= dial && verdict.Level < ShellReading.AlwaysAsk;
            return new ShellJudgement(
                allowed || verdict.Outcome != ShellJudgeVerdict.Allowed ? verdict.Outcome : "escalated",
                allowed, true, modelName, verdict.ActionId, verdict.Level, verdict.Actions, Ms(watch));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return ToPerson("timeout", called, modelName, watch);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "The shell judge failed (tenant {TenantId}); the call goes to a person.", tenantId);
            return ToPerson("failed", called, modelName, watch);
        }
        finally
        {
            _running.Release();
        }
    }

    private static ShellJudgement ToPerson(string outcome, bool called, string? model, Stopwatch watch) =>
        new(outcome, false, called, model, null, null, Array.Empty<ShellJudgedAction>(), Ms(watch));

    private static double Ms(Stopwatch watch) => Math.Round(watch.Elapsed.TotalMilliseconds, 3);

    public void Dispose() => _running.Dispose();
}
