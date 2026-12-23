using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Providers;
using Tamma.Core.Providers;
using Tamma.Api.Services.Security;
using Tamma.Core;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Story 39-17 (D2 / D4) — production <see cref="IOrchestratorTurnRunner"/>.
/// Mirrors <see cref="ManagedAgent"/>'s composition sequence for a persistent
/// conversation session:
/// <list type="number">
///   <item>SaaS provider gate (<see cref="ISaaSProviderGate"/>)</item>
///   <item>Server-side budget guard (<see cref="IBudgetGuard"/>)</item>
///   <item>Credential resolution (<see cref="IProviderCredentialResolver"/> — BYOK → platform)</item>
///   <item>Conversation tool loop (<see cref="IInlineToolLoopRunner.RunConversationAsync"/> with the per-tenant <c>AuditedToolRegistry</c>)</item>
///   <item>Cost accounting (<see cref="IProviderPricingService"/>)</item>
/// </list>
///
/// <para><b>Mediation allowlist authority (Story 39-17 D2):</b> alongside
/// <see cref="ManagedAgent"/>, this class is the ONLY other constructor in
/// <c>Tamma.Api</c> permitted to consume <see cref="IInlineToolLoopRunner"/>,
/// pinned by <c>OrchestratorMediationPinTests</c>.</para>
/// </summary>
public sealed class ToolLoopTurnRunner : IOrchestratorTurnRunner
{
    private readonly ISaaSProviderGate _gate;
    private readonly IBudgetGuard _budget;
    private readonly IProviderCredentialResolver _credentials;
    private readonly IInlineToolLoopRunner _runner;
    private readonly IProviderPricingService _pricing;
    private readonly ILogger<ToolLoopTurnRunner> _logger;
    private readonly IProviderSettingsStore? _providerSettings;
    private readonly Tamma.Api.Services.Compliance.ITranscriptStore? _transcripts;

    public ToolLoopTurnRunner(
        ISaaSProviderGate gate,
        IBudgetGuard budget,
        IProviderCredentialResolver credentials,
        IInlineToolLoopRunner runner,
        IProviderPricingService pricing,
        ILogger<ToolLoopTurnRunner> logger,
        IProviderSettingsStore? providerSettings = null,
        Tamma.Api.Services.Compliance.ITranscriptStore? transcripts = null)
    {
        _providerSettings = providerSettings;
        _transcripts = transcripts;
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _pricing = pricing ?? throw new ArgumentNullException(nameof(pricing));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>The refusal for a weak model, or a conversation too large for the model; null when it may run.</summary>
    internal OrchestratorTurnResult? Refuse(OrchestratorTurnRequest request, string provider, string model)
    {
        var config = request.Config;
        // Named: the tenant set this model for the Orchestrator (not the shipped default),
        // or for the provider in its provider settings.
        var named = !string.IsNullOrWhiteSpace(config.Model)
                    && !string.Equals(config.Model, OrchestratorAgentDefaults.DefaultModel, StringComparison.OrdinalIgnoreCase);
        if (!named && _providerSettings is not null)
        {
            try
            {
                named = string.Equals(_providerSettings.TryGetModel(provider, request.TenantId), model, StringComparison.OrdinalIgnoreCase);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Provider settings unreadable for {Provider}; the model counts as not named", provider);
            }
        }
        if (named) return null;

        if (ModelStanding.IsWeak(provider, model))
        {
            _logger.LogWarning("Orchestrator turn refused: {Model} on {Provider} is a weak model nobody named", model, provider);
            return new OrchestratorTurnResult(false, string.Empty, 0, 0, 0m,
                ErrorCode: ModelStanding.WeakerModelOnly, ErrorMessage: ModelStanding.WeakMessage(provider, model));
        }

        var needed = ModelStanding.Needed(TokenEstimator.EstimateTokens(request.Messages), config.MaxTokensPerDecision);
        var window = ModelStanding.WindowOf(provider, model);
        if (needed > window)
        {
            _logger.LogWarning("Orchestrator turn refused: {Needed} tokens do not fit {Model} on {Provider} ({Window})",
                needed, model, provider, window);
            return new OrchestratorTurnResult(false, string.Empty, 0, 0, 0m,
                ErrorCode: ModelStanding.ContextTooSmall, ErrorMessage: ModelStanding.ContextMessage(provider, model, needed, window));
        }
        return null;
    }

    public async Task<OrchestratorTurnResult> RunTurnAsync(
        OrchestratorTurnRequest request,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);

        var config = request.Config;
        var provider = config.Provider;
        var model = string.IsNullOrWhiteSpace(config.Model)
            ? _runner.GetDefaultModel(provider, request.TenantId)
            : config.Model;

        // 0. (port of Desktop #540, the Orchestrator hold) a model nobody named runs only when it
        //    is not weak and the conversation fits it. A refused turn fails, and a failed turn
        //    escalates to a person; it is never retried on the weak or small model by itself.
        if (Refuse(request, provider, model) is { } refused) return refused;

        // 1. Provider gate (fail-closed in SaaS for disallowed providers / un-entitled tenants).
        var gateDecision = await _gate.InspectAsync(
            new ProviderGateContext(provider, Role: "orchestrator", Action: "orchestrate", TenantId: request.TenantId),
            ct).ConfigureAwait(false);
        if (!gateDecision.Allowed)
        {
            return new OrchestratorTurnResult(
                false, string.Empty, 0, 0, 0m,
                ErrorCode: gateDecision.Outcome.ToString(),
                ErrorMessage: gateDecision.Reason ?? "Provider denied by SaaS provider gate.");
        }

        // 2. Budget guard (fail-closed).
        var withinBudget = await _budget.IsWithinBudgetAsync(request.TenantId, config.MaxUsdPerDay, ct)
            .ConfigureAwait(false);
        if (!withinBudget)
        {
            return new OrchestratorTurnResult(
                false, string.Empty, 0, 0, 0m,
                ErrorCode: "BUDGET_EXCEEDED",
                ErrorMessage: "Orchestrator turn denied: tenant budget exhausted.");
        }

        // 3. Credential resolution (BYOK → platform).
        ProviderCredential credential;
        try
        {
            credential = await _credentials.ResolveAsync(request.TenantId, provider, ct)
                .ConfigureAwait(false);
        }
        catch (TammaError te)
        {
            return new OrchestratorTurnResult(
                false, string.Empty, 0, 0, 0m,
                ErrorCode: te.Code,
                ErrorMessage: te.Message);
        }

        // 4. Execute persistent conversation loop against the per-tenant AuditedToolRegistry.
        var descriptor = ProviderCatalog.HttpProviders.FirstOrDefault(
            p => string.Equals(p.Key, provider, StringComparison.OrdinalIgnoreCase));
        var providerConfig = new LlmProviderConfig
        {
            ApiKey = credential.ApiKey,
            BaseUrl = descriptor?.DefaultBaseUrl ?? string.Empty,
            DefaultModel = model,
            TimeoutSeconds = 120,
        };

        var loopConfig = new ToolLoopConfig
        {
            MaxSteps = config.MaxToolSteps,
            ContextWindowTokens = config.MaxSessionTokens,
            EnableParallelTools = false,
            EnableStreaming = false,
            AllowedTools = request.Tools.Select(t => t.Name).ToArray(),
        };

        InlineToolLoopResult loopResult;
        try
        {
            loopResult = await _runner.RunConversationAsync(
                provider,
                providerConfig,
                model,
                request.Messages,
                config.MaxTokensPerDecision,
                config.Temperature,
                request.Tools,
                loopConfig,
                registryOverride: request.Registry,
                correlationId: request.CorrelationId,
                trailContext: request.TrailContext,
                ct: ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // No connection, a timeout, or an answer that cannot be read: a failed turn, like an error answer. Only the
            // caller's own cancellation goes on. The exception's text can quote the answer, so only its type is logged.
            var thrownCode = ex is HttpRequestException or IOException or OperationCanceledException
                ? OrchestratorTurnFailure.Unreachable
                : AgentRunFailureCodes.ProviderError;
            _logger.LogError(
                "Orchestrator turn failed for tenant={TenantId} correlation={CorrelationId}: {Code} ({Exception}, inner {Inner})",
                request.TenantId, request.CorrelationId, thrownCode, ex.GetType().Name, ex.InnerException?.GetType().Name);
            return new OrchestratorTurnResult(
                false, string.Empty, 0, 0, 0m,
                ErrorCode: thrownCode,
                ErrorMessage: "The provider call did not finish.");
        }

        var costUsd = _pricing.Compute(provider, model, loopResult.InputTokens, loopResult.OutputTokens);

        if (!loopResult.Response.Success)
        {
            var code = OrchestratorTurnFailure.CodeOf(loopResult.Response.ProviderError);
            _logger.LogWarning(
                "Orchestrator turn failed for tenant={TenantId} correlation={CorrelationId}: {Code} (HTTP {Status})",
                request.TenantId, request.CorrelationId, code, loopResult.Response.HttpStatusCode);
            return new OrchestratorTurnResult(
                false,
                loopResult.Response.ResponseText ?? string.Empty,
                loopResult.InputTokens,
                loopResult.OutputTokens,
                costUsd,
                ErrorCode: code,
                ErrorMessage: loopResult.Response.ErrorMessage) { NewMessages = loopResult.NewMessages };
        }

        // Out of steps with nothing said. Not an empty answer that may pass: asking again takes the same steps.
        if (loopResult.Exhausted && string.IsNullOrWhiteSpace(loopResult.Response.ResponseText))
        {
            _logger.LogWarning("Orchestrator turn failed for tenant={TenantId} correlation={CorrelationId}: {Code}",
                request.TenantId, request.CorrelationId, AgentRunFailureCodes.LoopExhausted);
            return new OrchestratorTurnResult(false, string.Empty, loopResult.InputTokens, loopResult.OutputTokens, costUsd,
                ErrorCode: AgentRunFailureCodes.LoopExhausted, ErrorMessage: "The turn used all its steps without an answer.")
                { NewMessages = loopResult.NewMessages };
        }

        // Issue #440 — compliance transcript (tenant opt-in; masked; tenant-key encrypted).
        if (_transcripts is not null && request.TenantId is Guid tenant && tenant != Guid.Empty)
        {
            await _transcripts.CaptureAsync(new Tamma.Api.Services.Compliance.TranscriptCapture(
                tenant, request.CorrelationId, "orchestrator", "orchestrate", provider, model,
                string.Join("\n\n", request.Messages.Where(m => m.Role == "system").Select(m => m.Content)),
                string.Join("\n\n", request.Messages.Where(m => m.Role != "system")
                    .Select(m => $"[{m.Role}{(m.ToolName is null ? "" : " " + m.ToolName)}] {m.Content}")),
                loopResult.Response.ResponseText), CancellationToken.None).ConfigureAwait(false);
        }

        return new OrchestratorTurnResult(
            true,
            loopResult.Response.ResponseText ?? string.Empty,
            loopResult.InputTokens,
            loopResult.OutputTokens,
            costUsd) { NewMessages = loopResult.NewMessages };
    }
}
