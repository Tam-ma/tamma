using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Activities.Security;
using Tamma.Activities.ToolExecution;
using Tamma.Api.Services.Providers;
using Tamma.Core;
using Tamma.Core.Actions;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Story 32-5 (AC4) — the agentic tool loop, extracted VERBATIM from
/// <c>CallLlmInlineActivity.AgenticToolLoop(...)</c> and its private helpers
/// (multi-turn callers, body builders, response parsers, single-turn callers
/// used by the compaction summarizer, and the BYOK→platform provider-config
/// resolution). No logic change: the only mechanical edits are the namespace,
/// the constructor-injected collaborators (replacing the activity's
/// <c>this.</c> fields), and replacing <c>context.WorkflowExecutionContext.Id</c>
/// with the <c>correlationId</c> argument and <c>context.CancellationToken</c>
/// with the <c>ct</c> argument.
///
/// <para>This is the single home of the loop, shared by the engine activity
/// (locally, today) and <c>Tamma.Api</c> (T3+). KEY SAFETY: the resolved
/// <see cref="LlmProviderConfig.ApiKey"/> is used for the outbound header only;
/// it is never logged, returned, or persisted.</para>
/// </summary>
public sealed class InlineToolLoopRunner : IInlineToolLoopRunner
{
    /// <summary>
    /// The runner's <see cref="HttpClient"/> is deliberately a PLAIN client:
    /// every call clears <c>DefaultRequestHeaders</c> and targets an absolute
    /// URL, with base URL / auth header / version header applied per call from
    /// the <see cref="ProviderCatalog"/> descriptor + resolved (BYOK-aware)
    /// provider config. This replaces the phantom
    /// <c>CreateClient($"llm-{provider}")</c> lookup — no <c>llm-*</c> named
    /// client was ever registered, so those names always resolved to
    /// unconfigured default clients; one shared name keeps the exact same
    /// wire behaviour while pooling handlers sanely.
    /// </summary>
    public const string RunnerHttpClientName = "llm-provider";

    /// <summary>
    /// The tool result for a call refused because the tenant's dial could not be read
    /// (port of Tamma Desktop #595). Nothing about the call itself was judged.
    /// </summary>
    internal static string ComposeDialUnavailableMessage(string toolName) =>
        $"Tool call refused: Tamma could not read this team's autonomy level just now, so '{toolName}' "
        + "does not run on its own (fail closed). Continue without it.";

    private readonly IHttpClientFactory? _httpClientFactory;
    private readonly IConfiguration? _configuration;
    private readonly ILogger? _logger;
    private readonly IContentSanitizer? _sanitizer;
    private readonly IToolLoopAutonomyGate _autonomyGate;
    private readonly IToolExecutorRegistry? _toolRegistry;
    private readonly IToolCallValidator? _toolCallValidator;
    private readonly ContextCompactor? _contextCompactor;
    private readonly ToolLoopEventEmitter? _eventEmitter;
    private readonly ParallelToolExecutor? _parallelExecutor;
    private readonly IProviderCredentialResolver? _credentialResolver;
    private readonly IProviderSettingsStore? _settingsStore;
    private readonly Tamma.Api.Services.Actions.ActionGateEventsService? _actionGateEvents;
    private readonly ToolLoopAuthorizationBroker? _authorizationBroker;
    // 2026-08-13 — the opt-in in-process "scripted" provider seam. Registered
    // ONLY when Llm:EnableScriptedProvider=true on a non-production host
    // (AddScriptedLlmProvider); null everywhere else ⇒ the dispatch below is
    // byte-identical to before the seam existed.
    private readonly Scripted.IScriptedLlmResponder? _scriptedResponder;
    // Story 42-5 (D1) — durable DCB invocation audit emitter (TOOL.INVOKED /
    // TOOL.SUCCEEDED / TOOL.FAILED). Optional trailing collaborator so pre-42-5
    // unit compositions keep compiling; DI registers ToolAuditEmitter in production.
    private readonly IToolAuditEmitter? _toolAuditEmitter;
    // Port of Tamma Desktop #595 — the tenant's own dial for this loop's tool calls.
    private readonly IToolLoopDialSource? _dialSource;
    private readonly Tamma.Api.Services.PromptStore.IStoredPromptReader? _prompts;
    private readonly Tamma.Data.ITenantContext? _tenantContext;

    public InlineToolLoopRunner(
        ILogger<InlineToolLoopRunner>? logger,
        IHttpClientFactory? httpClientFactory,
        IConfiguration? configuration,
        IContentSanitizer? sanitizer,
        // Epic 43 Seam B — the tool-dispatch autonomy gate. REQUIRED, not
        // optional-nullable like every other collaborator on this path: an
        // optional gate would be absent exactly when the optional validator
        // is absent, which is the failure the epic's siting decision forbids
        // (epic README, Seam B). Sits post-sanitization, pre-fork below.
        IToolLoopAutonomyGate autonomyGate,
        IToolExecutorRegistry? toolRegistry = null,
        IToolCallValidator? toolCallValidator = null,
        ContextCompactor? contextCompactor = null,
        ToolLoopEventEmitter? eventEmitter = null,
        ParallelToolExecutor? parallelExecutor = null,
        IProviderCredentialResolver? credentialResolver = null,
        IProviderSettingsStore? settingsStore = null,
        // Epic 43 F11 — the durable record of a BREAK-GLASS BYPASS at Seam B.
        // It lives here rather than in the gate because the gate is sync by
        // design (43-5 AC12: the per-tool-call path must never block on a
        // database) while this loop is async, and the append is deliberately
        // NON-swallowing: a bypass that cannot be recorded must not happen
        // quietly. Optional only so pre-43 unit compositions still construct;
        // production DI always supplies it.
        Tamma.Api.Services.Actions.ActionGateEventsService? actionGateEvents = null,
        // Story 43-14 (D6) — the DENIAL-path ledger broker. Optional-nullable
        // (registration decides): with it, a Seam B denial first checks whether a
        // correlation-standing grant already covers the run (one shell ask per run,
        // not per call). The sync gate above stays REQUIRED and untouched.
        ToolLoopAuthorizationBroker? authorizationBroker = null,
        // 2026-08-13 — the opt-in scripted-provider responder. Optional
        // trailing arg (the established pattern) so every existing composition
        // is untouched; DI supplies it only when the flag is on.
        Scripted.IScriptedLlmResponder? scriptedResponder = null,
        // 2026-08-14 — the COMPOSED allowlist. Binding the raw config section
        // here missed `PostConfigure<ProviderAllowlistOptions>` widenings, which
        // is exactly how the scripted provider is admitted in both hosts, so a
        // provider that passed selection was rejected at the last moment and the
        // caller silently fell back to another provider's model. Optional
        // trailing arg (the established pattern): DI supplies the composed
        // options; unit compositions without it fall back to the config bind.
        IOptions<ProviderAllowlistOptions>? allowlistOptions = null,
        // Story 42-5 (D1) — durable DCB tool-use audit emitter. Optional trailing
        // arg so existing unit compositions stay untouched; DI wires ToolAuditEmitter.
        IToolAuditEmitter? toolAuditEmitter = null,
        // Port of Tamma Desktop #595 — the tenant's dial, read once per loop. Optional
        // trailing arg: without it (unit compositions, a host with no acceptance rules) the
        // gate keeps its shipped dial. DI supplies TenantToolLoopDialSource in the API.
        IToolLoopDialSource? dialSource = null,
        // The stored summarizer prompt. Optional trailing args: without the reader a long
        // conversation is not compacted. The tenant is the scope's, for a run that names none.
        Tamma.Api.Services.PromptStore.IStoredPromptReader? prompts = null,
        Tamma.Data.ITenantContext? tenantContext = null)
    {
        _logger = logger;
        _httpClientFactory = httpClientFactory;
        _configuration = configuration;
        _sanitizer = sanitizer;
        _autonomyGate = autonomyGate ?? throw new ArgumentNullException(
            nameof(autonomyGate),
            "The Seam B autonomy gate is a required collaborator (Epic 43): "
            + "pass CatalogDefaultToolLoopAutonomyGate for the behaviour-preserving v1 default.");
        _toolRegistry = toolRegistry;
        _toolCallValidator = toolCallValidator;
        _contextCompactor = contextCompactor;
        _eventEmitter = eventEmitter;
        _parallelExecutor = parallelExecutor;
        _credentialResolver = credentialResolver;
        // Story 46-1 — the persisted-model-selection layer. OPTIONAL (null in
        // the standalone engine and in pre-46 unit-test compositions): with no
        // store, default-model resolution is byte-identical to pre-46-1.
        _settingsStore = settingsStore;
        _actionGateEvents = actionGateEvents;
        _authorizationBroker = authorizationBroker;
        _dialSource = dialSource;
        _scriptedResponder = scriptedResponder;
        _allowlistOptions = allowlistOptions;
        _toolAuditEmitter = toolAuditEmitter;
        _prompts = prompts;
        _tenantContext = tenantContext;
    }

    /// <summary>The registry a tools-off call runs against: it holds no executor.</summary>
    private static readonly IToolExecutorRegistry NoTools = new ToolExecutorRegistry(
        Array.Empty<IToolExecutor>(), Microsoft.Extensions.Logging.Abstractions.NullLogger<ToolExecutorRegistry>.Instance);

    /// <inheritdoc />
    public async Task<InlineToolLoopResult> RunAsync(
        string provider,
        LlmProviderConfig providerConfig,
        string model,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        double temperature,
        IReadOnlyList<ResolvedTool>? tools,
        bool enableToolLoop,
        ToolLoopConfig loopConfig,
        string correlationId,
        RepairRingPlan? repair,
        AgentTrailContext? trailContext,
        CancellationToken ct)
    {
        // The loop already folds the cumulative totals onto the response's
        // PromptTokens/CompletionTokens (their sum == the old TotalTokens), so
        // we discard the redundant scalar and surface the split counts below.
        // Story 39-9 — the loop also runs the deterministic repair ring (when
        // `repair` is supplied) inside the SAME conversation before returning.
        // Tools off: the model is offered no tools and gets one call (the repair ring, which
        // does not use tools, still runs). A tool call it makes anyway finds no executor, so
        // nothing runs. Before this, enableToolLoop was ignored here and the agent's tools ran.
        var offeredTools = enableToolLoop ? tools : null;
        var effectiveLoopConfig = enableToolLoop ? loopConfig : loopConfig with { MaxSteps = 1 };
        var registryForCall = enableToolLoop ? null : NoTools;

        return await RunCoreAsync(provider, providerConfig, model, systemPrompt, userPrompt, maxTokens, temperature,
            offeredTools, effectiveLoopConfig, registryForCall, correlationId, repair, trailContext, ct);
    }

    /// <inheritdoc />
    public Task<InlineToolLoopResult> RunWithToolsAsync(
        string provider,
        LlmProviderConfig providerConfig,
        string model,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        double temperature,
        IReadOnlyList<ResolvedTool>? tools,
        IToolExecutorRegistry registry,
        ToolLoopConfig loopConfig,
        string correlationId,
        RepairRingPlan? repair,
        AgentTrailContext? trailContext,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(registry);
        return RunCoreAsync(provider, providerConfig, model, systemPrompt, userPrompt, maxTokens, temperature,
            tools, loopConfig, registry, correlationId, repair, trailContext, ct);
    }

    private async Task<InlineToolLoopResult> RunCoreAsync(
        string provider,
        LlmProviderConfig providerConfig,
        string model,
        string systemPrompt,
        string userPrompt,
        int maxTokens,
        double temperature,
        IReadOnlyList<ResolvedTool>? offeredTools,
        ToolLoopConfig effectiveLoopConfig,
        IToolExecutorRegistry? registryForCall,
        string correlationId,
        RepairRingPlan? repair,
        AgentTrailContext? trailContext,
        CancellationToken ct)
    {
        var messages = new List<ConversationMessage>
        {
            new() { Role = "system", Content = systemPrompt },
            new() { Role = "user", Content = userPrompt }
        };

        var attempt = new ToolAttempt();
        (NormalizedLlmResponse Response, int TotalTokens, int Turns, bool Exhausted,
            bool? ContentValid, int RepairTurns, IReadOnlyList<RepairTurnRecord> RepairHistory) loopOut;
        try
        {
            loopOut = await AgenticToolLoop(
                provider, providerConfig, model, messages,
                maxTokens, temperature, offeredTools, effectiveLoopConfig, registryOverride: registryForCall,
                correlationId, repair, trailContext, attempt, ct);
        }
        catch (Exception ex) when (attempt.ChangedTools.Count > 0
            && !(ex is OperationCanceledException && ct.IsCancellationRequested))
        {
            // Port of tamma-desktop #598: a throw after a tool that may change something ran
            // (a network error, a timeout, a bad reply) must still say which tools ran, so the
            // caller never runs the call again on this or another provider.
            throw new ToolLoopFailedAfterChangeException(attempt.ChangedTools.ToArray(), ex) { Attempt = attempt };
        }
        var (response, _, turns, exhausted, contentValid, repairTurns, repairHistory) = loopOut;

        return new InlineToolLoopResult
        {
            Response = response,
            // The loop already writes cumulative totals onto the response;
            // surface them split (their sum equals the old TotalTokens).
            InputTokens = response.PromptTokens,
            OutputTokens = response.CompletionTokens,
            Turns = turns,
            Exhausted = exhausted,
            // Story 39-9 (D1) — repair-ring outcome. All default (ContentValid == null)
            // when no validator was supplied ⇒ behaviour byte-identical to before.
            ContentValid = contentValid,
            RepairTurns = repairTurns,
            RepairHistory = repairHistory,
            ChangedTools = attempt.ChangedTools,
            Attempt = attempt,
        };
    }

    /// <inheritdoc />
    public async Task<InlineToolLoopResult> RunConversationAsync(
        string provider,
        LlmProviderConfig providerConfig,
        string model,
        List<ConversationMessage> messages,
        int maxTokens,
        double temperature,
        IReadOnlyList<ResolvedTool>? tools,
        ToolLoopConfig loopConfig,
        IToolExecutorRegistry? registryOverride,
        string correlationId,
        AgentTrailContext? trailContext,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(messages);

        var attempt = new ToolAttempt();
        var (response, _, turns, exhausted, contentValid, repairTurns, repairHistory) =
            await AgenticToolLoop(
                provider, providerConfig, model, messages,
                maxTokens, temperature, tools, loopConfig, registryOverride,
                correlationId, repair: null, trailContext, attempt, ct);

        // Append the final assistant text turn so the caller-owned persistent
        // session transcript retains the agent's answer across turns.
        if (response.Success && !string.IsNullOrEmpty(response.ResponseText))
        {
            var reply = new ConversationMessage
            {
                Role = "assistant",
                Content = response.ResponseText,
            };
            messages.Add(reply);
            attempt.NewMessages.Add(reply);
        }

        return new InlineToolLoopResult
        {
            Response = response,
            InputTokens = response.PromptTokens,
            OutputTokens = response.CompletionTokens,
            Turns = turns,
            Exhausted = exhausted,
            ContentValid = contentValid,
            RepairTurns = repairTurns,
            RepairHistory = repairHistory,
            NewMessages = attempt.NewMessages,
            ChangedTools = attempt.ChangedTools,
            Attempt = attempt,
        };
    }

    // =======================================================================
    // Story 42-5 (D1) — shared durable tool-audit helpers (both branches)
    // =======================================================================

    private static AgentTrailContext BuildTurnTrailContext(
        AgentTrailContext? baseContext,
        string correlationId,
        string provider,
        string model,
        int turn) =>
        baseContext is not null
            ? baseContext with { Iteration = turn }
            : new AgentTrailContext
            {
                TenantId = null,
                AgentId = Guid.Empty,
                AgentVersion = 0,
                Role = string.Empty,
                Provider = provider,
                Model = model,
                IssueId = null,
                Iteration = turn,
                CorrelationId = correlationId,
                CredentialSource = "platform",
            };

    private Task EmitToolAuditInvokedAsync(
        AgentTrailContext trailContext,
        LlmToolCall toolCall,
        ToolDescriptor? descriptor,
        CancellationToken ct) =>
        _toolAuditEmitter is null
            ? Task.CompletedTask
            : _toolAuditEmitter.EmitInvokedAsync(
                trailContext,
                toolCall.ToolName,
                toolCall.Id,
                toolCall.ArgumentsJson,
                descriptor,
                ct);

    private Task EmitToolAuditOutcomeAsync(
        AgentTrailContext trailContext,
        ToolExecutionResult result,
        CancellationToken ct)
    {
        if (_toolAuditEmitter is null)
        {
            return Task.CompletedTask;
        }

        if (result.Success)
        {
            var outputSizeBytes = Encoding.UTF8.GetByteCount(result.Output ?? string.Empty);
            return _toolAuditEmitter.EmitSucceededAsync(
                trailContext,
                result.ToolName,
                result.ToolCallId,
                result.DurationMs,
                outputSizeBytes,
                ct);
        }

        return _toolAuditEmitter.EmitFailedAsync(
            trailContext,
            result.ToolName,
            result.ToolCallId,
            result.DurationMs,
            result.Output,
            ct);
    }

    // =======================================================================
    // Agentic Tool Loop  (moved VERBATIM from CallLlmInlineActivity)
    // =======================================================================

    /// <summary>
    /// Multi-turn agentic tool loop. Calls LLM, executes tools, feeds results back, repeats.
    /// An answer's record that was started after the answer (see <c>deferredRecords</c>) is
    /// always awaited: at the end of its turn, or here when the loop throws or is cancelled.
    /// </summary>
    private async Task<(NormalizedLlmResponse Response, int TotalTokens, int Turns, bool Exhausted,
            bool? ContentValid, int RepairTurns, IReadOnlyList<RepairTurnRecord> RepairHistory)>
        AgenticToolLoop(
            string providerName,
            LlmProviderConfig providerConfig,
            string model,
            List<ConversationMessage> messages,
            int maxTokens,
            double temperature,
            IReadOnlyList<ResolvedTool>? tools,
            ToolLoopConfig loopConfig,
            IToolExecutorRegistry? registryOverride,
            string workflowInstanceId,
            RepairRingPlan? repair,
            AgentTrailContext? trailContext,
            ToolAttempt changedTools,
            CancellationToken cancellationToken)
    {
        var deferredRecords = new List<Task>();
        try
        {
            return await AgenticToolLoopCore(
                providerName, providerConfig, model, messages, maxTokens, temperature, tools, loopConfig,
                registryOverride, workflowInstanceId, repair, trailContext, deferredRecords, changedTools, cancellationToken)
                .ConfigureAwait(false);
        }
        catch
        {
            await DrainRecordsAsync(deferredRecords).ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>Note a call before it runs (<see cref="ToolAttempt"/>; ports of tamma-desktop
    /// #598 and #621).</summary>
    private static void NoteChange(ToolAttempt attempt, string toolName, string? argumentsJson)
        => attempt.Started(toolName, argumentsJson);

    /// <summary>Await every started record; log a failure instead of hiding the original error.</summary>
    private async Task DrainRecordsAsync(List<Task> records)
    {
        foreach (var record in records)
        {
            try
            {
                await record.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _logger?.LogError(ex, "An approval record could not be written while the tool loop was failing");
            }
        }
        records.Clear();
    }

    private async Task<(NormalizedLlmResponse Response, int TotalTokens, int Turns, bool Exhausted,
            bool? ContentValid, int RepairTurns, IReadOnlyList<RepairTurnRecord> RepairHistory)>
        AgenticToolLoopCore(
            string providerName,
            LlmProviderConfig providerConfig,
            string model,
            List<ConversationMessage> messages,
            int maxTokens,
            double temperature,
            IReadOnlyList<ResolvedTool>? tools,
            ToolLoopConfig loopConfig,
            IToolExecutorRegistry? registryOverride,
            string workflowInstanceId,
            RepairRingPlan? repair,
            AgentTrailContext? trailContext,
            List<Task> deferredRecords,
            ToolAttempt changedTools,
            CancellationToken cancellationToken)
    {
        var activeRegistry = registryOverride ?? _toolRegistry;

        // Port of Tamma Desktop #595: this loop's tool calls are decided under the tenant's
        // own dial, read once, at the loop's first tool call (the gate is sync and never
        // reads a database; a loop with no tool call reads nothing). A dial that cannot be
        // read refuses every call of the loop: no grant, no remembered answer and no ask
        // (fail closed, as the runner channel does).
        int? loopDial = null;
        var dialRead = false;
        var dialUnavailable = false;

        var httpClient = _httpClientFactory?.CreateClient(RunnerHttpClientName)
                       ?? new HttpClient();
        httpClient.Timeout = TimeSpan.FromSeconds(providerConfig.TimeoutSeconds);

        // ONE dialect decision per loop, from the descriptor catalogue —
        // replaces the three duplicated Equals("anthropic") branches
        // (compaction summarizer, main loop, repair ring). Unknown providers
        // keep the legacy OpenAI-compatible fallback.
        var dialect = ProviderCatalog.ResolveDialect(providerName);

        // Messages before this index are not new, or already noted in the attempt.
        var noted = messages.Count;
        var totalPromptTokens = 0;
        var totalCompletionTokens = 0;
        var totalToolCalls = 0;
        var exhausted = false;
        NormalizedLlmResponse lastResponse = new() { Success = false, ErrorMessage = "No LLM call made" };
        var loopSw = System.Diagnostics.Stopwatch.StartNew();
        var completedTurns = 0;

        // Pending authorizations whose ask is already recorded in this run: later denied
        // calls join the same row (the ledger is idempotent per run), so the ask is
        // recorded once, not once per call.
        var recordedAsks = new HashSet<Guid>();

        for (var step = 0; step < loopConfig.MaxSteps; step++)
        {
            var turnSw = System.Diagnostics.Stopwatch.StartNew();

            _logger?.LogInformation(
                "Tool loop turn started: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, MessageCount={MessageCount}",
                workflowInstanceId, step, messages.Count);

            // Emit TURN_STARTED event if streaming is enabled
            if (loopConfig.EnableStreaming && _eventEmitter != null)
            {
                await _eventEmitter.EmitTurnStarted(
                    step, messages.Count, totalPromptTokens + totalCompletionTokens,
                    workflowInstanceId, cancellationToken);
            }

            // ═══ Context compaction check (Story 12.3) ═══
            // CompactIfNeeded handles the "fewer than 6 messages" edge case internally
            if (_contextCompactor != null)
            {
                var promptOverhead = 0;
                var (compactedMessages, compactionTokens, wasCompacted) =
                    await _contextCompactor.CompactIfNeeded(
                        messages,
                        loopConfig.ContextWindowTokens,
                        loopConfig.CompactionThreshold,
                        async (conversation, ct) =>
                        {
                            // Make a single-turn summarization LLM call using the same provider, with the
                            // stored prompt and no tools. Without a prompt it fails like any failed
                            // summary: the loop goes on with the full conversation.
                            // The scripted provider (2026-08-13) intercepts here too — a scripted
                            // run must never open an HTTP socket, compaction included.
                            var summaryResponse = TryScripted(providerName, providerConfig, model, repair, workflowInstanceId);
                            if (summaryResponse is null)
                            {
                                if (_prompts is null) return null;
                                var prompt = await _prompts.RenderAsync(
                                    trailContext?.TenantId ?? _tenantContext?.TenantId, "orchestrator", "summarize-conversation",
                                    new Dictionary<string, string> { ["messages"] = conversation }).ConfigureAwait(false);
                                promptOverhead = Math.Max(0, TokenEstimator.EstimateTokens(prompt.SystemPrompt)
                                    + TokenEstimator.EstimateTokens(prompt.UserPrompt) - TokenEstimator.EstimateTokens(conversation));
                                summaryResponse = dialect == ProviderWireDialect.Anthropic
                                    ? await CallAnthropicMessages(httpClient, providerConfig, model,
                                        prompt.SystemPrompt, prompt.UserPrompt, prompt.MaxTokens, 0.3, null)
                                    : await CallOpenAiCompatible(httpClient, providerConfig, model,
                                        prompt.SystemPrompt, prompt.UserPrompt, prompt.MaxTokens, 0.3, null);
                            }

                            return summaryResponse.Success ? summaryResponse.ResponseText : null;
                        },
                        workflowInstanceId,
                        step,
                        cancellationToken: cancellationToken);

                if (wasCompacted)
                {
                    // Update in-place so caller-owned conversation lists (D3)
                    // observe compaction rather than keeping an uncompacted ref.
                    changedTools.NewMessages.AddRange(messages.Skip(noted));
                    messages.Clear();
                    messages.AddRange(compactedMessages);
                    noted = messages.Count;
                    totalPromptTokens += compactionTokens + promptOverhead;
                }
            }

            // Call LLM with full conversation history. The opt-in scripted
            // provider (2026-08-13) intercepts BEFORE the wire dialects: when
            // the responder is registered AND this provider is "scripted", the
            // deterministic in-process response stands in for the HTTP call —
            // everything else in the loop (validation ring, token accounting,
            // events) runs identically.
            var llmSw = System.Diagnostics.Stopwatch.StartNew();
            NormalizedLlmResponse response;
            var scripted = TryScripted(providerName, providerConfig, model, repair, workflowInstanceId);
            if (scripted is not null)
            {
                response = scripted;
            }
            else if (dialect == ProviderWireDialect.Anthropic)
            {
                response = await CallAnthropicMultiTurn(
                    httpClient, providerConfig, model, messages, maxTokens, temperature, tools, cancellationToken);
            }
            else
            {
                response = await CallOpenAiMultiTurn(
                    httpClient, providerConfig, model, messages, maxTokens, temperature, tools, cancellationToken);
            }
            llmSw.Stop();

            lastResponse = response;

            _logger?.LogDebug(
                "LLM response received in loop: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, StopReason={StopReason}, ToolCallCount={ToolCallCount}, InputTokens={InputTokens}, OutputTokens={OutputTokens}, DurationMs={DurationMs}",
                workflowInstanceId, step, response.StopReason,
                response.ToolCalls?.Count ?? 0, response.PromptTokens, response.CompletionTokens,
                llmSw.ElapsedMilliseconds);

            if (!response.Success)
            {
                _logger?.LogWarning("Tool loop LLM call failed on turn {TurnNumber}: {Error}",
                    step, response.ErrorMessage);
                break;
            }

            // Accumulate tokens
            totalPromptTokens += response.PromptTokens;
            totalCompletionTokens += response.CompletionTokens;

            _logger?.LogDebug(
                "Token usage per turn: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, InputTokens={InputTokens}, OutputTokens={OutputTokens}, CumulativeInputTokens={CumulativeInputTokens}, CumulativeOutputTokens={CumulativeOutputTokens}",
                workflowInstanceId, step, response.PromptTokens, response.CompletionTokens,
                totalPromptTokens, totalCompletionTokens);

            completedTurns++;

            // Check if LLM is done (no tool calls, or explicit end_turn)
            if (response.StopReason != StopReason.ToolUse ||
                response.ToolCalls == null ||
                response.ToolCalls.Count == 0)
            {
                loopSw.Stop();
                _logger?.LogInformation(
                    "Tool loop completed ({Reason}): WorkflowInstanceId={WorkflowInstanceId}, TotalTurns={TotalTurns}, TotalToolCalls={TotalToolCalls}, TotalTokens={TotalTokens}, TotalDurationMs={TotalDurationMs}",
                    response.StopReason == StopReason.EndTurn ? "end_turn" : "text response",
                    workflowInstanceId, completedTurns, totalToolCalls,
                    totalPromptTokens + totalCompletionTokens, loopSw.ElapsedMilliseconds);
                break;
            }

            // ---- Tool call validation (Story 11.3) ----
            // Validate each tool call before execution. Build the allowlist from the
            // resolved tools sent to the LLM. Rejected calls produce error messages
            // that are tracked and fed back to the LLM as tool results (not crashes).
            var rejectedToolCalls = new Dictionary<string, string>(); // toolCallId -> errorMessage
            if (_toolCallValidator != null)
            {
                var allowedToolNames = tools?.Select(t => t.Name).ToList()
                    ?? new List<string>();

                foreach (var tc in response.ToolCalls)
                {
                    var validationResult = _toolCallValidator.Validate(tc, allowedToolNames);
                    if (validationResult.IsValid)
                    {
                        // Use sanitized arguments
                        tc.ArgumentsJson = validationResult.SanitizedArgumentsJson ?? tc.ArgumentsJson;
                    }
                    else
                    {
                        rejectedToolCalls[tc.Id] = validationResult.ErrorMessage
                            ?? "Tool call validation failed.";
                        _logger?.LogWarning(
                            "Tool call rejected by validator: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}",
                            workflowInstanceId, step, tc.Id, tc.ToolName);
                    }
                }
            }

            // ═══ Seam B — the tool-dispatch autonomy gate (Epic 43, Story 43-4) ═══
            // Sited POST-SANITIZATION (the validator above has already applied
            // sanitized arguments onto tc.ArgumentsJson) and PRE-FORK (before the
            // parallel/sequential execution split), and deliberately NOT nested
            // inside the optional validator block — every other dependency on
            // this path is optional-nullable, and a gate that vanished whenever
            // the validator was absent would be the exact siting failure the
            // epic forbids. The gate itself is a required constructor parameter.
            // A denial joins rejectedToolCalls, so the existing machinery below
            // feeds it back to the model as a tool result — no exception, no new
            // plumbing. The outcome is Denied, never RequiresHuman: there is no
            // human wait on this path. The two fail-open allowlist checks
            // further down are untouched — the gate is additive and cannot be
            // defeated by a null allowlist.
            // Owner rule (2026-12-06): a known action is answered at once — no model call and
            // no waiting on a write. The answer comes first; its record is written after the
            // tools ran (deferredRecords) and awaited before the turn ends, so it is never lost.
            // How long each answer took, and who gave it, is recorded per turn (gateTimes).
            var gateTimes = new List<Dictionary<string, object?>>();
            void Timed(LlmToolCall call, string decidedBy, System.Diagnostics.Stopwatch watch) => gateTimes.Add(new()
            {
                ["toolCallId"] = call.Id,
                ["tool"] = call.ToolName,
                ["decidedBy"] = decidedBy,
                ["decisionMs"] = Math.Round(watch.Elapsed.TotalMilliseconds, 3),
            });
            foreach (var tc in response.ToolCalls)
            {
                if (rejectedToolCalls.ContainsKey(tc.Id))
                {
                    continue; // already rejected by the validator — one result per call
                }

                var gateWatch = System.Diagnostics.Stopwatch.StartNew();
                if (_dialSource is not null && !dialRead)
                {
                    dialRead = true;
                    try
                    {
                        loopDial = await _dialSource.ResolveAsync(cancellationToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
                    {
                        throw;
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex,
                            "The tenant's autonomy dial could not be read: WorkflowInstanceId={WorkflowInstanceId}; this loop's tool calls are refused",
                            workflowInstanceId);
                    }
                    dialUnavailable = loopDial is null;
                }
                if (dialUnavailable)
                {
                    rejectedToolCalls[tc.Id] = ComposeDialUnavailableMessage(tc.ToolName);
                    Timed(tc, "failed", gateWatch);
                    _logger?.LogWarning(
                        "Tool call refused: the tenant's dial could not be read: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}",
                        workflowInstanceId, step, tc.Id, tc.ToolName);
                    continue;
                }
                var gateDecision = loopDial is int dial
                    ? _autonomyGate.Evaluate(tc.ToolName, tc.ArgumentsJson, dial)
                    : _autonomyGate.Evaluate(tc.ToolName, tc.ArgumentsJson);
                if (!gateDecision.IsDenied)
                {
                    Timed(tc, gateDecision.BreakGlass is null ? "rules" : "break_glass", gateWatch);
                }

                // Epic 43 F11 — one durable row per decision the break-glass
                // override let through a degraded policy read, on the
                // NON-swallowing append path. Emitted for the ALLOWED and the
                // DENIED shape alike: what is being recorded is "the fail-closed
                // posture was suspended for this call", which is a fact about
                // the operator's override, not about the outcome. If the append
                // throws, the run fails — deliberately: an unrecordable bypass
                // is indistinguishable from an unauthorised one.
                if (gateDecision.BreakGlass is { } breakGlassState
                    && _actionGateEvents is not null)
                {
                    await _actionGateEvents.EmitBreakGlassBypassAsync(
                        gateDecision.ActionKey?.ToWire() ?? tc.ToolName,
                        actionGroupWire: null,
                        breakGlassState,
                        seam: "tool-loop",
                        outcome: gateDecision.IsDenied ? "denied" : "automated",
                        autonomyLevel: gateDecision.Dial,
                        effectiveMinAutonomy: gateDecision.MinAutonomy,
                        correlationId: workflowInstanceId,
                        degradedReason: AutonomyGateEvaluator.ReasonPolicySnapshotUnavailable)
                        .ConfigureAwait(false);
                }

                if (gateDecision.IsDenied)
                {
                    // Story 43-14 (D6, AC5) — DENIAL-path ledger consult. A
                    // correlation-standing grant minted at run entry ("this run
                    // may use the shell") covers every subsequent shell call
                    // WITHOUT a second human ask, so a denied call whose run is
                    // already covered PROCEEDS instead of being rejected. Only the
                    // FIRST uncovered call mints a pending ask (idempotent per run
                    // via the open-row index → exactly one pending row for a loop
                    // of N shell calls).
                    var actionKeyWire = gateDecision.ActionKey?.ToWire();
                    // An unknown tool has no executor to run, so a grant can never let it
                    // through: it is not looked up, and the ask only tells a person that a
                    // tool is missing from the catalog.
                    var coveringGrant = _authorizationBroker is not null && actionKeyWire is not null
                        && !CatalogDefaultToolLoopAutonomyGate.IsRefusedOutright(gateDecision.Reason)
                        ? await _authorizationBroker
                            .TryCoverAsync(actionKeyWire, workflowInstanceId, cancellationToken)
                            .ConfigureAwait(false)
                        : null;
                    if (coveringGrant is not null)
                    {
                        // Review 5a — a denied call that PROCEEDS on a grant is a
                        // security-relevant override and must leave a durable audit
                        // row, exactly like the Seam-C consume path, not just a
                        // transient log. EmitAuthorizedAsync is best-effort (the
                        // grant ROW is the primary record; the block-not-recorded
                        // rule protects denials, and this is an authorization).
                        // Answer first: the row is written after the tools ran.
                        Timed(tc, "grant", gateWatch);
                        if (_actionGateEvents is not null)
                        {
                            deferredRecords.Add(_actionGateEvents.EmitAuthorizedAsync(
                                coveringGrant.TenantId, coveringGrant.UserId,
                                actionKeyWire!, workflowInstanceId, coveringGrant.Id));
                        }
                        _logger?.LogInformation(
                            "Tool call {ToolName} denied by the sync gate but COVERED by grant "
                            + "{AuthorizationId} ({Scope}) for run {Correlation}; proceeding.",
                            tc.ToolName, coveringGrant.Id, coveringGrant.Scope, workflowInstanceId);
                        continue; // covered — do not reject; fall through to execution
                    }

                    // A person's remembered answer for this request shape (port of
                    // tamma-desktop #581). Only an above-the-dial ask has a shape;
                    // always-ask actions, unknown tools and an unreadable policy never
                    // do, so memory never answers them (managed rules win). Nor does a
                    // break-glass decision: the tenant's policy was not read then, so
                    // memory could override a rule nobody could see. Memory also answers
                    // only when its answer can be recorded (events service present).
                    var shape = actionKeyWire is null || gateDecision.BreakGlass is not null
                        ? null
                        : ApprovalShape.For(actionKeyWire, tc.ToolName, tc.ArgumentsJson, gateDecision.Reason);
                    var remembered = _authorizationBroker is not null && _actionGateEvents is not null
                        && shape?.Key is { } shapeKey
                        ? await _authorizationBroker.RecallAsync(shapeKey, cancellationToken).ConfigureAwait(false)
                        : null;
                    if (remembered is not null)
                    {
                        var allow = remembered.Decision == "allow";
                        // Answer first; the record is written after the tools ran and awaited
                        // before the turn ends (an allow whose record fails still fails the run).
                        Timed(tc, "memory", gateWatch);
                        deferredRecords.Add(_actionGateEvents!.EmitAnsweredFromMemoryAsync(
                            remembered, actionKeyWire!, workflowInstanceId, tc.ToolName,
                            trailContext?.Role, step + 1));
                        if (allow)
                        {
                            _logger?.LogInformation(
                                "Tool call {ToolName} above the dial ALLOWED by remembered answer {EntryId} ({Shape}) for run {Correlation}.",
                                tc.ToolName, remembered.Id, remembered.ShapeDisplay, workflowInstanceId);
                            continue; // answered — fall through to execution
                        }
                        rejectedToolCalls[tc.Id] =
                            $"Tool call refused: a person chose to always refuse '{remembered.ShapeDisplay}' "
                            + "for this team. Continue without it.";
                        continue;
                    }

                    rejectedToolCalls[tc.Id] = ComposeDenialMessage(tc.ToolName, gateDecision);

                    // No cover — mint (idempotently) the pending ask a person
                    // decides on, so ONE approval covers the rest of the run.
                    // The ask carries what was asked and why (tamma-desktop #552): the
                    // command with secrets hidden, the turn, the role, the dial and the
                    // level the action needs, and the gate's own reason.
                    // An action the policy turned off or limited to roles, or a write to a
                    // secret file, is not asked about: a person's yes could not let it run.
                    if (_authorizationBroker is not null && actionKeyWire is not null
                        && gateDecision.Reason is not (AutonomyGateEvaluator.ReasonDisabled or AutonomyGateEvaluator.ReasonRoleNotAllowed
                            or CatalogDefaultToolLoopAutonomyGate.ReasonSecretFile))
                    {
                        var ask = new ToolApprovalAsk(
                            actionKeyWire, workflowInstanceId, gateDecision.Dial, gateDecision.MinAutonomy,
                            gateDecision.Reason, tc.ToolName,
                            ToolApprovalAsk.ShownCommand(tc.ToolName, tc.ArgumentsJson),
                            trailContext?.Role, step + 1)
                        {
                            ShapeKey = shape?.Key,
                            ShapeDisplay = shape?.Display,
                        };
                        var pending = await _authorizationBroker
                            .EnsurePendingAsync(ask, cancellationToken)
                            .ConfigureAwait(false);
                        // Recorded even when the ledger is down (no authorization id then),
                        // so the ask is never lost; once per pending row otherwise.
                        if (_actionGateEvents is not null
                            && (pending is null || recordedAsks.Add(pending.Id)))
                        {
                            await _actionGateEvents.EmitApprovalRequestedAsync(
                                pending?.TenantId ?? trailContext?.TenantId, pending?.UserId,
                                pending?.Id, ask)
                                .ConfigureAwait(false);
                        }
                        Timed(tc, "asked", gateWatch);
                    }
                    else
                    {
                        Timed(tc, "refused", gateWatch);
                    }

                    // A denial under enforcement is never swallowed silently
                    // (epic audit rule; the 43-9 audit event family joins here).
                    _logger?.LogWarning(
                        "Tool call denied by autonomy gate: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}, ActionKey={ActionKey}, MinAutonomy={MinAutonomy}, Dial={Dial}, Reason={Reason}",
                        workflowInstanceId, step, tc.Id, tc.ToolName,
                        gateDecision.ActionKey?.ToWire(), gateDecision.MinAutonomy,
                        gateDecision.Dial, gateDecision.Reason);
                }
            }

            // Append assistant message to conversation history
            messages.Add(new ConversationMessage
            {
                Role = "assistant",
                Content = response.ResponseText,
                ToolCalls = response.ToolCalls.Select(tc =>
                    new ToolCallInfo(tc.Id, tc.ToolName, tc.ArgumentsJson)).ToArray()
            });

            // ---- Execute tool calls ----
            // Separate rejected tool calls (from validator) and executable tool calls.
            // Rejected calls get immediate error results; executable calls may run in parallel.
            var toolsExecuted = 0;
            var toolsSucceeded = 0;
            var toolsFailed = 0;
            var turnTrailCtx = BuildTurnTrailContext(trailContext, workflowInstanceId, providerName, model, step);

            // First, handle all rejected tool calls
            foreach (var toolCall in response.ToolCalls)
            {
                if (rejectedToolCalls.TryGetValue(toolCall.Id, out var rejectionMsg))
                {
                    var rejResult = new ToolExecutionResult(toolCall.Id, toolCall.ToolName, false,
                        rejectionMsg, 0);
                    toolsFailed++;
                    totalToolCalls++;
                    toolsExecuted++;

                    // Story 42-5 (D2) — audit pre-execution rejections (validator / Seam B) as
                    // TOOL.INVOKED + TOOL.FAILED so refused model calls stay visible in the trail.
                    var rejDescriptor = activeRegistry?.GetExecutor(toolCall.ToolName)?.Descriptor;
                    await EmitToolAuditInvokedAsync(turnTrailCtx, toolCall, rejDescriptor, cancellationToken)
                        .ConfigureAwait(false);
                    await EmitToolAuditOutcomeAsync(turnTrailCtx, rejResult, cancellationToken)
                        .ConfigureAwait(false);

                    var rejOutput = rejResult.Output;
                    if (_sanitizer != null && !string.IsNullOrEmpty(rejOutput))
                    {
                        var sanitized = _sanitizer.SanitizeInput(rejOutput);
                        rejOutput = sanitized.Result;
                    }
                    rejOutput = ToolOutputHelper.RedactSecrets(rejOutput ?? string.Empty);

                    messages.Add(new ConversationMessage
                    {
                        Role = "tool",
                        Content = rejOutput,
                        ToolCallId = toolCall.Id,
                        ToolName = toolCall.ToolName
                    });
                }
            }

            // Collect executable tool calls (not rejected by validator)
            var executableToolCalls = response.ToolCalls
                .Where(tc => !rejectedToolCalls.ContainsKey(tc.Id))
                .ToList();

            // ---- Parallel execution path (Story 12.4) ----
            if (loopConfig.EnableParallelTools && _parallelExecutor != null && activeRegistry != null
                && executableToolCalls.Count > 0)
            {
                // Pre-filter: check allowlist and registry availability before sending to parallel executor
                var validForExecution = new List<LlmToolCall>();
                foreach (var toolCall in executableToolCalls)
                {
                    if (!activeRegistry.IsAllowed(toolCall.ToolName, loopConfig.AllowedTools))
                    {
                        _logger?.LogWarning(
                            "Tool call rejected (not allowed): WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}",
                            workflowInstanceId, step, toolCall.Id, toolCall.ToolName);
                        var notAllowedResult = new ToolExecutionResult(toolCall.Id, toolCall.ToolName, false,
                            $"Tool '{toolCall.ToolName}' is not allowed. Available tools: {string.Join(", ", loopConfig.AllowedTools ?? Array.Empty<string>())}",
                            0);
                        toolsFailed++;
                        totalToolCalls++;
                        toolsExecuted++;

                        await EmitToolAuditInvokedAsync(
                            turnTrailCtx, toolCall, activeRegistry.GetExecutor(toolCall.ToolName)?.Descriptor, cancellationToken)
                            .ConfigureAwait(false);
                        await EmitToolAuditOutcomeAsync(turnTrailCtx, notAllowedResult, cancellationToken)
                            .ConfigureAwait(false);

                        var naOutput = notAllowedResult.Output;
                        if (_sanitizer != null && !string.IsNullOrEmpty(naOutput))
                        {
                            var sanitized = _sanitizer.SanitizeInput(naOutput);
                            naOutput = sanitized.Result;
                        }
                        naOutput = ToolOutputHelper.RedactSecrets(naOutput ?? string.Empty);
                        messages.Add(new ConversationMessage
                        {
                            Role = "tool", Content = naOutput,
                            ToolCallId = toolCall.Id, ToolName = toolCall.ToolName
                        });
                    }
                    else
                    {
                        validForExecution.Add(toolCall);
                    }
                }

                if (validForExecution.Count > 0)
                {
                    // Story 42-5 (D2) — emit TOOL.INVOKED per entry before parallel execution.
                    foreach (var tc in validForExecution)
                    {
                        await EmitToolAuditInvokedAsync(
                            turnTrailCtx, tc, activeRegistry.GetExecutor(tc.ToolName)?.Descriptor, cancellationToken)
                            .ConfigureAwait(false);
                    }

                    // Port of tamma-desktop #598: each tool that may change something is
                    // recorded before it runs, so a failure after it is never run again.
                    // A tool with no executor never runs (as on the sequential path).
                    foreach (var tc in validForExecution)
                    {
                        if (activeRegistry.GetExecutor(tc.ToolName) is not null)
                            NoteChange(changedTools, tc.ToolName, tc.ArgumentsJson);
                    }

                    var parallelResults = await _parallelExecutor.ExecuteToolsInParallelAsync(
                        validForExecution.ToArray(), activeRegistry, loopConfig.ToolTimeoutMs,
                        workflowInstanceId, step,
                        loopConfig.EnableStreaming ? _eventEmitter : null,
                        cancellationToken);

                    foreach (var result in parallelResults)
                    {
                        totalToolCalls++;
                        toolsExecuted++;
                        if (result.Success) toolsSucceeded++;
                        else toolsFailed++;

                        // Story 42-5 (D2) — emit terminal TOOL.SUCCEEDED / TOOL.FAILED per returned result.
                        await EmitToolAuditOutcomeAsync(turnTrailCtx, result, cancellationToken)
                            .ConfigureAwait(false);

                        var toolOutput = result.Output;
                        if (_sanitizer != null && !string.IsNullOrEmpty(toolOutput))
                        {
                            var sanitized = _sanitizer.SanitizeInput(toolOutput);
                            toolOutput = sanitized.Result;
                        }
                        toolOutput = ToolOutputHelper.RedactSecrets(toolOutput ?? string.Empty);
                        changedTools.Finished(result.ToolName,
                            validForExecution.FirstOrDefault(tc => tc.Id == result.ToolCallId)?.ArgumentsJson,
                            result.Success, toolOutput);

                        messages.Add(new ConversationMessage
                        {
                            Role = "tool",
                            Content = toolOutput,
                            ToolCallId = result.ToolCallId,
                            ToolName = result.ToolName
                        });
                    }
                }
            }
            else
            {
                // ---- Sequential execution path (original behavior) ----
                foreach (var toolCall in executableToolCalls)
                {
                    ToolExecutionResult result;

                    if (activeRegistry == null)
                    {
                        result = new ToolExecutionResult(toolCall.Id, toolCall.ToolName, false,
                            "Tool execution not available (registry not configured)", 0);
                        toolsFailed++;
                        await EmitToolAuditInvokedAsync(turnTrailCtx, toolCall, descriptor: null, cancellationToken)
                            .ConfigureAwait(false);
                        await EmitToolAuditOutcomeAsync(turnTrailCtx, result, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else if (!activeRegistry.IsAllowed(toolCall.ToolName, loopConfig.AllowedTools))
                    {
                        _logger?.LogWarning(
                            "Tool call rejected (not allowed): WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}",
                            workflowInstanceId, step, toolCall.Id, toolCall.ToolName);
                        result = new ToolExecutionResult(toolCall.Id, toolCall.ToolName, false,
                            $"Tool '{toolCall.ToolName}' is not allowed. Available tools: {string.Join(", ", loopConfig.AllowedTools ?? Array.Empty<string>())}",
                            0);
                        toolsFailed++;
                        await EmitToolAuditInvokedAsync(
                            turnTrailCtx, toolCall, activeRegistry.GetExecutor(toolCall.ToolName)?.Descriptor, cancellationToken)
                            .ConfigureAwait(false);
                        await EmitToolAuditOutcomeAsync(turnTrailCtx, result, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    else
                    {
                        var executor = activeRegistry.GetExecutor(toolCall.ToolName);
                        if (executor == null)
                        {
                            _logger?.LogWarning(
                                "Tool call rejected (unknown tool): WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}",
                                workflowInstanceId, step, toolCall.Id, toolCall.ToolName);
                            result = new ToolExecutionResult(toolCall.Id, toolCall.ToolName, false,
                                $"Unknown tool: '{toolCall.ToolName}'", 0);
                            toolsFailed++;
                            await EmitToolAuditInvokedAsync(turnTrailCtx, toolCall, descriptor: null, cancellationToken)
                                .ConfigureAwait(false);
                            await EmitToolAuditOutcomeAsync(turnTrailCtx, result, cancellationToken)
                                .ConfigureAwait(false);
                        }
                        else
                        {
                            // Emit TOOL_EXECUTING event (sequential path)
                            if (loopConfig.EnableStreaming && _eventEmitter != null)
                            {
                                await _eventEmitter.EmitToolExecuting(
                                    step, toolCall.ToolName, toolCall.Id,
                                    workflowInstanceId, cancellationToken);
                            }

                            _logger?.LogDebug(
                                "Tool call dispatched: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}",
                                workflowInstanceId, step, toolCall.Id, toolCall.ToolName);

                            // Story 42-5 (D2) — emit durable TOOL.INVOKED immediately before execution.
                            await EmitToolAuditInvokedAsync(turnTrailCtx, toolCall, executor.Descriptor, cancellationToken)
                                .ConfigureAwait(false);

                            var toolSw = System.Diagnostics.Stopwatch.StartNew();
                            try
                            {
                                using var toolCts = CancellationTokenSource.CreateLinkedTokenSource(
                                    cancellationToken);
                                toolCts.CancelAfter(loopConfig.ToolTimeoutMs);

                                NoteChange(changedTools, toolCall.ToolName, toolCall.ArgumentsJson);
                                result = await activeRegistry.ExecuteAsync(
                                    toolCall.Id, toolCall.ToolName, toolCall.ArgumentsJson, toolCts.Token);
                                toolSw.Stop();

                                _logger?.LogDebug(
                                    "Tool call result received: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}, Success={Success}, DurationMs={DurationMs}, OutputSizeBytes={OutputSizeBytes}",
                                    workflowInstanceId, step, toolCall.Id, toolCall.ToolName,
                                    result.Success, toolSw.ElapsedMilliseconds,
                                    Encoding.UTF8.GetByteCount(result.Output ?? ""));

                                if (result.Success)
                                    toolsSucceeded++;
                                else
                                    toolsFailed++;
                            }
                            catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                            {
                                toolSw.Stop();
                                _logger?.LogWarning(
                                    "Tool call timed out: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}, TimeoutMs={TimeoutMs}",
                                    workflowInstanceId, step, toolCall.Id, toolCall.ToolName, loopConfig.ToolTimeoutMs);
                                result = new ToolExecutionResult(toolCall.Id, toolCall.ToolName, false,
                                    $"Tool execution timed out after {loopConfig.ToolTimeoutMs}ms", toolSw.ElapsedMilliseconds);
                                toolsFailed++;
                            }
                            catch (Exception ex)
                            {
                                toolSw.Stop();
                                _logger?.LogError(
                                    "Tool call exception: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolCallId={ToolCallId}, ToolName={ToolName}, ExceptionType={ExceptionType}, ExceptionMessage={ExceptionMessage}",
                                    workflowInstanceId, step, toolCall.Id, toolCall.ToolName,
                                    ex.GetType().Name, ex.Message);
                                result = new ToolExecutionResult(toolCall.Id, toolCall.ToolName, false,
                                    $"Tool execution error: {ex.Message}", toolSw.ElapsedMilliseconds);
                                toolsFailed++;
                            }

                            // Story 42-5 (D2) — emit terminal TOOL.SUCCEEDED / TOOL.FAILED for every exit path.
                            await EmitToolAuditOutcomeAsync(turnTrailCtx, result, cancellationToken)
                                .ConfigureAwait(false);

                            // Emit TOOL_COMPLETED event (sequential path)
                            if (loopConfig.EnableStreaming && _eventEmitter != null)
                            {
                                await _eventEmitter.EmitToolCompleted(
                                    step, toolCall.ToolName, toolCall.Id,
                                    result.Success, result.DurationMs,
                                    workflowInstanceId, cancellationToken);
                            }
                        }
                    }

                    totalToolCalls++;
                    toolsExecuted++;

                    // Sanitize tool output before feeding back to LLM (defense against
                    // indirect prompt injection via file contents, test output, CI logs, etc.)
                    var toolOutput = result.Output;
                    if (_sanitizer != null && !string.IsNullOrEmpty(toolOutput))
                    {
                        var sanitized = _sanitizer.SanitizeInput(toolOutput);
                        toolOutput = sanitized.Result;
                    }
                    toolOutput = ToolOutputHelper.RedactSecrets(toolOutput ?? string.Empty);
                    changedTools.Finished(toolCall.ToolName, toolCall.ArgumentsJson, result.Success, toolOutput);

                    // Append tool result to conversation history
                    messages.Add(new ConversationMessage
                    {
                        Role = "tool",
                        Content = toolOutput,
                        ToolCallId = toolCall.Id,
                        ToolName = toolCall.ToolName
                    });
                }
            }

            // The answers' records, written after the tools ran (see deferredRecords), and how
            // long each answer took. Awaited here so the turn never ends with a record unwritten.
            // A timing row only for a known tenant: it names tools and must stay in the tenant's stream.
            if (gateTimes.Count > 0 && _actionGateEvents is not null && trailContext?.TenantId is Guid timingTenant)
            {
                deferredRecords.Add(_actionGateEvents.EmitDecisionsTimedAsync(
                    timingTenant, workflowInstanceId, trailContext.Role, step + 1, gateTimes));
            }
            await Task.WhenAll(deferredRecords).ConfigureAwait(false);
            deferredRecords.Clear();

            turnSw.Stop();
            _logger?.LogInformation(
                "Tool loop turn completed: WorkflowInstanceId={WorkflowInstanceId}, TurnNumber={TurnNumber}, ToolsExecuted={ToolsExecuted}, ToolsSucceeded={ToolsSucceeded}, ToolsFailed={ToolsFailed}, TurnDurationMs={TurnDurationMs}, CumulativeTokens={CumulativeTokens}",
                workflowInstanceId, step, toolsExecuted, toolsSucceeded, toolsFailed,
                turnSw.ElapsedMilliseconds, totalPromptTokens + totalCompletionTokens);

            // Emit TURN_COMPLETED event if streaming is enabled
            if (loopConfig.EnableStreaming && _eventEmitter != null)
            {
                await _eventEmitter.EmitTurnCompleted(
                    step, toolsExecuted, turnSw.ElapsedMilliseconds,
                    totalPromptTokens + totalCompletionTokens,
                    workflowInstanceId, cancellationToken);
            }

            // Check if this is the last iteration (we executed tools but won't loop again)
            if (step == loopConfig.MaxSteps - 1)
            {
                exhausted = true;
                loopSw.Stop();
                _logger?.LogWarning(
                    "Tool loop exhausted (maxSteps): WorkflowInstanceId={WorkflowInstanceId}, MaxSteps={MaxSteps}, TotalToolCalls={TotalToolCalls}, TotalTokens={TotalTokens}, TotalDurationMs={TotalDurationMs}",
                    workflowInstanceId, loopConfig.MaxSteps, totalToolCalls,
                    totalPromptTokens + totalCompletionTokens, loopSw.ElapsedMilliseconds);
            }
        }

        // ═══ Story 39-9 — deterministic repair ring (AC1, AC2, D3, D9) ═══
        // Runs HERE — the only place the `messages` conversation, the resolved
        // provider config, the model, and the `tools` declarations are all in
        // scope — so validate-then-repair happens inside the SAME conversation
        // before the loop returns. When `repair` is null (no document validation)
        // this whole block is skipped and behaviour is byte-identical to before.
        bool? contentValid = null;
        var repairTurns = 0;
        var repairHistory = new List<RepairTurnRecord>();

        if (repair is not null && lastResponse.Success && !string.IsNullOrEmpty(lastResponse.ResponseText))
        {
            // Preserve the PRODUCED document in the conversation (AC1). The main loop
            // breaks on end_turn WITHOUT appending the final assistant text, so append
            // it here — otherwise the repair turn would ask the model to "fix the
            // document you produced" with that document absent from the history.
            messages.Add(new ConversationMessage { Role = "assistant", Content = lastResponse.ResponseText });

            // Turn 0 — validate the produced document. The validator never throws
            // (a malformed payload yields a synthetic PAYLOAD_NOT_JSON violation).
            var verdict = repair.Validate(lastResponse.ResponseText!);
            contentValid = verdict.IsValid;
            repairHistory.Add(new RepairTurnRecord(0, verdict.IsValid, verdict.Violations));

            while (!verdict.IsValid
                   && repair.RepairEnabled
                   && repairTurns < repair.MaxRepairTurns)
            {
                // Append the harness-generated, redacted repair message to the SAME
                // conversation (D9 — redaction at the append site, since violation
                // messages may quote model output). No system prompt / prior turns
                // are dropped — the conversation is not restarted (AC1).
                var repairMessage = ToolOutputHelper.RedactSecrets(
                    RepairMessageComposer.Compose(verdict.Violations));
                messages.Add(new ConversationMessage { Role = "user", Content = repairMessage });

                // Re-invoke ONCE (D3 — a repair turn is one model call; NO tool
                // execution). Same client/config/tools declarations (Anthropic
                // requires the tools when history carries tool blocks). Repair turns
                // NEVER touch loopConfig.MaxSteps / completedTurns.
                var repairResponse =
                    TryScripted(providerName, providerConfig, model, repair, workflowInstanceId)
                    ?? (dialect == ProviderWireDialect.Anthropic
                        ? await CallAnthropicMultiTurn(
                            httpClient, providerConfig, model, messages, maxTokens, temperature, tools, cancellationToken)
                        : await CallOpenAiMultiTurn(
                            httpClient, providerConfig, model, messages, maxTokens, temperature, tools, cancellationToken));

                repairTurns++;

                // A transport failure DURING a repair turn is orthogonal: it is a
                // provider failure, surfaced exactly as today (breaker/retry
                // semantics apply upstream), and it ends the ring. The content
                // verdict axis is not conflated with the transport axis.
                if (!repairResponse.Success)
                {
                    lastResponse = repairResponse;
                    break;
                }

                // Accumulate the repair-turn token spend so budget accounting stays
                // truthful (these land on the cumulative totals written below).
                totalPromptTokens += repairResponse.PromptTokens;
                totalCompletionTokens += repairResponse.CompletionTokens;
                lastResponse = repairResponse;

                // Preserve the repaired document in the conversation for any further
                // turn (again the produce loop's end_turn break would drop it).
                messages.Add(new ConversationMessage
                {
                    Role = "assistant",
                    Content = repairResponse.ResponseText,
                });

                // Re-validate. A ToolUse stop with no usable text simply re-validates
                // as invalid and consumes the turn (D3) — bounded by MaxRepairTurns.
                verdict = repair.Validate(repairResponse.ResponseText ?? string.Empty);
                contentValid = verdict.IsValid;
                repairHistory.Add(new RepairTurnRecord(repairTurns, verdict.IsValid, verdict.Violations));
            }
        }

        // Update token counts on last response to reflect cumulative totals
        // (INCLUDING any repair-turn spend accumulated above).
        lastResponse.PromptTokens = totalPromptTokens;
        lastResponse.CompletionTokens = totalCompletionTokens;

        var totalTokens = totalPromptTokens + totalCompletionTokens;
        var turns = completedTurns;

        changedTools.NewMessages.AddRange(messages.Skip(noted));
        return (lastResponse, totalTokens, turns, exhausted, contentValid, repairTurns, repairHistory);
    }

    /// <summary>
    /// The denial tool-result message fed back to the model for a Seam B gate
    /// denial. Internal for the message-shape tests (43-4 review, 2026-07-29):
    /// a decision with <see cref="ToolLoopGateDecision.MinAutonomy"/> == null
    /// and a reason other than <c>always-human</c> previously rendered
    /// "requires minimum autonomy , above ..." — the null case now omits the
    /// threshold clause and stays a well-formed sentence.
    /// </summary>
    internal static string ComposeDenialMessage(string toolName, ToolLoopGateDecision decision)
    {
        if (decision.Reason == CatalogDefaultToolLoopAutonomyGate.ReasonSecretFile)
        {
            return $"Tool call denied: '{toolName}' writes a secret file (an .env file, a credential "
                + "or a key). An agent never writes one, whatever the autonomy level. Leave it to a "
                + "person and continue without it.";
        }
        if (decision.Reason == CatalogDefaultToolLoopAutonomyGate.ReasonUnknownTool)
        {
            // Say the tool does not exist, so the model stops calling it.
            return $"Tool call denied: '{toolName}' is not a known tool (it maps to no catalog "
                + "action), so it cannot run. Use one of the tools you were given; continue without it.";
        }
        if (decision.Reason is AutonomyGateEvaluator.ReasonDisabled or AutonomyGateEvaluator.ReasonRoleNotAllowed)
        {
            return $"Tool call denied: '{toolName}'"
                + (decision.ActionKey is { } a ? $" (action '{a.ToWire()}')" : string.Empty)
                + (decision.Reason == AutonomyGateEvaluator.ReasonDisabled
                    ? " is turned off by this team's action policy"
                    : " is limited to other roles by this team's action policy")
                + ", so it cannot run. Continue without it.";
        }
        var detail = decision.Reason == AutonomyGateEvaluator.ReasonAlwaysHuman
            ? "is configured to always require a person"
            : decision.MinAutonomy is { } minAutonomy
                ? $"requires minimum autonomy {minAutonomy}, above the current autonomy level {decision.Dial}"
                : $"is not permitted at the current autonomy level {decision.Dial}";
        return $"Tool call denied by autonomy policy: '{toolName}'"
            + (decision.ActionKey is { } k ? $" (action '{k.ToWire()}')" : string.Empty)
            + $" {detail}. This action cannot run automatically; continue without it.";
    }

    /// <summary>
    /// 2026-08-13 — the scripted-provider dispatch guard. Returns the
    /// deterministic in-process response when (a) the responder is registered
    /// (opt-in flag on a non-production host) AND (b) this call's provider is
    /// the scripted key; null otherwise, in which case the caller proceeds to
    /// the real wire dialects untouched. The response is keyed on the call's
    /// (role, action) — stamped onto the provider config by ManagedAgent —
    /// plus the 39-9 repair plan's document-type key.
    /// </summary>
    private NormalizedLlmResponse? TryScripted(
        string providerName, LlmProviderConfig providerConfig, string model,
        RepairRingPlan? repair, string correlationId)
    {
        if (_scriptedResponder is null || !_scriptedResponder.CanHandle(providerName))
        {
            return null;
        }

        return _scriptedResponder.Respond(new Scripted.ScriptedLlmCall(
            providerName,
            providerConfig.CallRole,
            providerConfig.CallAction,
            repair?.DocumentTypeKey,
            model,
            correlationId));
    }

    // =======================================================================
    // Multi-Turn LLM Call Methods  (moved VERBATIM)
    // =======================================================================

    /// <summary>
    /// Call Anthropic Messages API with a multi-turn conversation history.
    /// </summary>
    private async Task<NormalizedLlmResponse> CallAnthropicMultiTurn(
        HttpClient httpClient, LlmProviderConfig config, string model,
        List<ConversationMessage> messages, int maxTokens, double temperature,
        IReadOnlyList<ResolvedTool>? tools, CancellationToken ct)
    {
        var baseUrl = !string.IsNullOrWhiteSpace(config.BaseUrl)
            ? config.BaseUrl.TrimEnd('/')
            : "https://api.anthropic.com";

        var descriptor = ProviderCatalog.Resolve(config.Name);
        httpClient.DefaultRequestHeaders.Clear();
        httpClient.DefaultRequestHeaders.Add("x-api-key", config.ApiKey);
        // Version header is per-descriptor DATA (Bedrock would differ); the
        // fallback preserves the legacy constant for descriptor-less configs.
        httpClient.DefaultRequestHeaders.Add(
            descriptor?.VersionHeaderName ?? "anthropic-version",
            descriptor?.VersionHeaderValue ?? "2023-06-01");

        var requestBody = BuildAnthropicMultiTurnBody(messages, model, maxTokens, temperature, tools);
        var json = JsonSerializer.Serialize(requestBody);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var path = ProviderCatalog.ChatPath(descriptor, ProviderWireDialect.Anthropic);
        // F1 — the single path-preserving join (identical bytes here since the
        // Anthropic base URLs carry no path, pinned by the golden tests).
        var response = await httpClient.PostAsync(ProviderCatalog.CombineUrl(baseUrl, path), content, ct);
        var statusCode = (int)response.StatusCode;

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            return new NormalizedLlmResponse
            {
                Success = false,
                HttpStatusCode = statusCode,
                ErrorMessage = $"Anthropic API error {statusCode}: {Truncate(errorBody)}"
            };
        }

        var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        return ParseAnthropicResponse(result, statusCode);
    }

    /// <summary>
    /// Call OpenAI-compatible API with a multi-turn conversation history.
    /// </summary>
    private async Task<NormalizedLlmResponse> CallOpenAiMultiTurn(
        HttpClient httpClient, LlmProviderConfig config, string model,
        List<ConversationMessage> messages, int maxTokens, double temperature,
        IReadOnlyList<ResolvedTool>? tools, CancellationToken ct)
    {
        var descriptor = ProviderCatalog.Resolve(config.Name);
        var (baseUrl, effectiveDescriptor) = ResolveOpenAiCompatibleBase(config, descriptor);

        httpClient.DefaultRequestHeaders.Clear();
        ApplyAuthHeader(httpClient, effectiveDescriptor, config.ApiKey);

        var requestBody = BuildOpenAiMultiTurnBody(messages, model, maxTokens, temperature, tools);
        var json = JsonSerializer.Serialize(requestBody);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var path = ProviderCatalog.ChatPath(effectiveDescriptor, ProviderWireDialect.OpenAiCompatible);
        var response = await httpClient.PostAsync(ProviderCatalog.CombineUrl(baseUrl, path), content, ct);
        var statusCode = (int)response.StatusCode;

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync(ct);
            return new NormalizedLlmResponse
            {
                Success = false,
                HttpStatusCode = statusCode,
                ErrorMessage = $"OpenAI-compatible API error {statusCode}: {Truncate(errorBody)}"
            };
        }

        var result = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken: ct);
        return ParseOpenAiResponse(result, statusCode);
    }

    // =======================================================================
    // Multi-Turn Body Builders — now thin wrappers over the ONE builder per
    // dialect in ProviderRequestShaper (Phase 1 of the provider abstraction).
    // Byte-identity with the pre-refactor inline builders is pinned by
    // ProviderGoldenRequestTests.
    // =======================================================================

    /// <summary>
    /// Build the Anthropic Messages API request body for a multi-turn conversation.
    /// </summary>
    internal Dictionary<string, object?> BuildAnthropicMultiTurnBody(
        List<ConversationMessage> messages,
        string model, int maxTokens, double temperature, IReadOnlyList<ResolvedTool>? tools)
        => ProviderRequestShaper.BuildAnthropicBody(messages, model, maxTokens, temperature, tools);

    /// <summary>
    /// Build the OpenAI Chat Completions API request body for a multi-turn conversation.
    /// </summary>
    internal Dictionary<string, object?> BuildOpenAiMultiTurnBody(
        List<ConversationMessage> messages,
        string model, int maxTokens, double temperature, IReadOnlyList<ResolvedTool>? tools)
        => ProviderRequestShaper.BuildOpenAiCompatibleBody(messages, model, maxTokens, temperature, tools);

    /// <summary>
    /// Apply the descriptor's auth scheme for an OpenAI-compatible call.
    /// Descriptor-less providers keep the legacy Bearer behaviour; the header
    /// is only sent when a key is present (unchanged). Callers pass a null
    /// descriptor when the base URL is a configuration override (see
    /// <see cref="ResolveOpenAiCompatibleBase"/>) so an override always gets
    /// the pre-refactor <c>Authorization: Bearer</c> semantics.
    /// </summary>
    private static void ApplyAuthHeader(
        HttpClient httpClient, ProviderDescriptor? descriptor, string apiKey)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            return;

        switch (descriptor?.AuthScheme ?? ProviderAuthScheme.BearerToken)
        {
            case ProviderAuthScheme.AnthropicApiKey:
                httpClient.DefaultRequestHeaders.Add("x-api-key", apiKey);
                if (descriptor?.VersionHeaderName is not null)
                    httpClient.DefaultRequestHeaders.Add(
                        descriptor.VersionHeaderName, descriptor.VersionHeaderValue);
                break;
            default:
                httpClient.DefaultRequestHeaders.Add("Authorization", $"Bearer {apiKey}");
                break;
        }
    }

    /// <summary>
    /// F3/F4 — resolve the effective base URL for an OpenAI-compatible call,
    /// plus the descriptor whose <c>ChatEndpointPath</c>/auth-scheme should
    /// shape the request (null ⇒ dialect defaults).
    ///
    /// <para><b>Config-override rule (F3):</b> a descriptor's
    /// <c>ChatEndpointPath</c> and auth scheme describe the provider's OWN
    /// endpoint at its OWN <c>DefaultBaseUrl</c>. When the config supplies an
    /// explicit BaseUrl override (e.g. <c>LlmProviders:gemini:BaseUrl</c>
    /// pointing at an OpenAI-compatible proxy), the pre-refactor semantics are
    /// restored exactly: <c>{base}/v1/chat/completions</c> with
    /// <c>Authorization: Bearer</c> — the descriptor's provider-specific path
    /// and auth scheme apply only when its own default base URL is in use.
    /// (The Anthropic dialect is untouched by this rule: its config-override
    /// behaviour is byte-identical to before.)</para>
    ///
    /// <para><b>Fail-loud rule (F4):</b> a known provider whose descriptor has
    /// no default base URL (azure-openai's per-resource endpoint) and no
    /// configured BaseUrl throws a <see cref="TammaError"/> naming the missing
    /// config key — the legacy silent fallback sent the provider's key to
    /// api.openai.com as a Bearer token. Descriptor-less (config-only)
    /// providers keep the legacy fallback.</para>
    /// </summary>
    private static (string BaseUrl, ProviderDescriptor? EffectiveDescriptor)
        ResolveOpenAiCompatibleBase(LlmProviderConfig config, ProviderDescriptor? descriptor)
    {
        if (!string.IsNullOrWhiteSpace(config.BaseUrl))
        {
            var configured = config.BaseUrl.TrimEnd('/');
            var isOverride = descriptor is null
                || !ProviderCatalog.IsDefaultBaseUrl(descriptor, configured);
            return (configured, isOverride ? null : descriptor);
        }

        if (descriptor is not null)
        {
            if (string.IsNullOrWhiteSpace(descriptor.DefaultBaseUrl))
            {
                throw new TammaError(
                    "PROVIDER.BASE_URL.MISSING",
                    $"Provider '{descriptor.Key}' has no default base URL (its endpoint " +
                    $"is deployment-specific) and none was configured. Set " +
                    $"'LlmProviders:{descriptor.Key}:BaseUrl' (or " +
                    $"'{descriptor.ConfigSection}:BaseUrl' for the dispatch client) " +
                    "before calling this provider.",
                    new Dictionary<string, object?>
                    {
                        ["provider"] = descriptor.Key,
                        ["configKey"] = $"LlmProviders:{descriptor.Key}:BaseUrl",
                    },
                    retryable: false,
                    severity: TammaErrorSeverity.High);
            }

            return (descriptor.DefaultBaseUrl.TrimEnd('/'), descriptor);
        }

        // Descriptor-less (config-only) provider — legacy fallback preserved.
        return ("https://api.openai.com", null);
    }

    // =======================================================================
    // Response Parsers (shared between single-turn and multi-turn)  (moved VERBATIM)
    // =======================================================================

    /// <summary>
    /// The model the provider said ran, or null (port of tamma-desktop #561/#573). It is never
    /// filled from the requested or resolved model: only a reported model is "the model that
    /// ran", and an unreported one stays unknown.
    /// </summary>
    internal static string? ReportedModel(JsonElement result)
        => result.ValueKind == JsonValueKind.Object
           && result.TryGetProperty("model", out var m)
           && m.ValueKind == JsonValueKind.String
           && !string.IsNullOrWhiteSpace(m.GetString())
            ? m.GetString()
            : null;

    /// <summary>
    /// Parse an Anthropic Messages API response into a NormalizedLlmResponse.
    /// </summary>
    internal static NormalizedLlmResponse ParseAnthropicResponse(JsonElement result, int statusCode)
    {
        var responseText = new StringBuilder();
        var toolCalls = new List<LlmToolCall>();

        if (result.TryGetProperty("content", out var contentArr))
        {
            foreach (var block in contentArr.EnumerateArray())
            {
                var blockType = block.GetProperty("type").GetString();
                if (blockType == "text" && block.TryGetProperty("text", out var t))
                    responseText.Append(t.GetString());
                else if (blockType == "tool_use")
                {
                    toolCalls.Add(new LlmToolCall
                    {
                        Id = block.TryGetProperty("id", out var id) ? id.GetString() ?? "" : "",
                        ToolName = block.TryGetProperty("name", out var n) ? n.GetString() ?? "" : "",
                        ArgumentsJson = block.TryGetProperty("input", out var inp) ? inp.GetRawText() : "{}"
                    });
                }
            }
        }

        int promptTokens = 0, completionTokens = 0;
        if (result.TryGetProperty("usage", out var usage))
        {
            if (usage.TryGetProperty("input_tokens", out var it)) promptTokens = it.GetInt32();
            if (usage.TryGetProperty("output_tokens", out var ot)) completionTokens = ot.GetInt32();
        }

        var stopReason = StopReason.Unknown;
        if (result.TryGetProperty("stop_reason", out var srProp))
        {
            stopReason = srProp.GetString() switch
            {
                "end_turn" => StopReason.EndTurn,
                "tool_use" => StopReason.ToolUse,
                "max_tokens" => StopReason.MaxTokens,
                "stop_sequence" => StopReason.EndTurn,
                _ => StopReason.Unknown
            };
        }

        return new NormalizedLlmResponse
        {
            Success = true,
            ResponseText = responseText.ToString(),
            Model = ReportedModel(result),
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            HttpStatusCode = statusCode,
            ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
            StopReason = stopReason
        };
    }

    /// <summary>
    /// Parse an OpenAI Chat Completions API response into a NormalizedLlmResponse.
    /// </summary>
    internal static NormalizedLlmResponse ParseOpenAiResponse(JsonElement result, int statusCode)
    {
        string? responseText = null;
        var toolCalls = new List<LlmToolCall>();
        var stopReason = StopReason.Unknown;

        if (result.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0)
        {
            var firstChoice = choices[0];

            if (firstChoice.TryGetProperty("finish_reason", out var frProp))
            {
                stopReason = frProp.GetString() switch
                {
                    "stop" => StopReason.EndTurn,
                    "tool_calls" => StopReason.ToolUse,
                    "length" => StopReason.MaxTokens,
                    "content_filter" => StopReason.EndTurn,
                    _ => StopReason.Unknown
                };
            }

            var msg = firstChoice.TryGetProperty("message", out var msgEl) ? msgEl : default;
            if (msg.ValueKind != JsonValueKind.Undefined)
            {
                if (msg.TryGetProperty("content", out var c))
                    responseText = c.GetString();
                if (msg.TryGetProperty("tool_calls", out var tcs))
                {
                    foreach (var tc in tcs.EnumerateArray())
                    {
                        var fn = tc.TryGetProperty("function", out var fnProp) ? fnProp : default;
                        toolCalls.Add(new LlmToolCall
                        {
                            Id = tc.TryGetProperty("id", out var tcId) ? tcId.GetString() ?? "" : "",
                            ToolName = fn.ValueKind != JsonValueKind.Undefined && fn.TryGetProperty("name", out var fnN)
                                ? fnN.GetString() ?? "" : "",
                            ArgumentsJson = fn.ValueKind != JsonValueKind.Undefined && fn.TryGetProperty("arguments", out var fnA)
                                ? fnA.GetString() ?? "{}" : "{}"
                        });
                    }
                }
            }
        }

        int promptTokens = 0, completionTokens = 0;
        if (result.TryGetProperty("usage", out var usg))
        {
            if (usg.TryGetProperty("prompt_tokens", out var pt)) promptTokens = pt.GetInt32();
            if (usg.TryGetProperty("completion_tokens", out var ct)) completionTokens = ct.GetInt32();
        }

        return new NormalizedLlmResponse
        {
            Success = true,
            ResponseText = responseText,
            Model = ReportedModel(result),
            PromptTokens = promptTokens,
            CompletionTokens = completionTokens,
            HttpStatusCode = statusCode,
            ToolCalls = toolCalls.Count > 0 ? toolCalls : null,
            StopReason = stopReason
        };
    }

    // =======================================================================
    // Single-Turn LLM Call Methods (used by the compaction summarizer)  (moved VERBATIM)
    // =======================================================================

    internal async Task<NormalizedLlmResponse> CallAnthropicMessages(
        HttpClient httpClient, LlmProviderConfig config, string model,
        string systemPrompt, string userPrompt, int maxTokens, double temperature,
        string? toolsJson)
    {
        var baseUrl = !string.IsNullOrWhiteSpace(config.BaseUrl)
            ? config.BaseUrl.TrimEnd('/')
            : "https://api.anthropic.com";

        var descriptor = ProviderCatalog.Resolve(config.Name);
        httpClient.DefaultRequestHeaders.Clear();
        httpClient.DefaultRequestHeaders.Add("x-api-key", config.ApiKey);
        httpClient.DefaultRequestHeaders.Add(
            descriptor?.VersionHeaderName ?? "anthropic-version",
            descriptor?.VersionHeaderValue ?? "2023-06-01");

        var requestBody = ProviderRequestShaper.BuildAnthropicBody(
            new List<ConversationMessage>
            {
                new() { Role = "system", Content = systemPrompt },
                new() { Role = "user", Content = userPrompt },
            },
            model, maxTokens, temperature, ParseToolsJson(toolsJson));

        var json = JsonSerializer.Serialize(requestBody);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var path = ProviderCatalog.ChatPath(descriptor, ProviderWireDialect.Anthropic);
        // F1 — the single path-preserving join (identical bytes here since the
        // Anthropic base URLs carry no path, pinned by the golden tests).
        var response = await httpClient.PostAsync(ProviderCatalog.CombineUrl(baseUrl, path), content);
        var statusCode = (int)response.StatusCode;

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            return new NormalizedLlmResponse
            {
                Success = false,
                HttpStatusCode = statusCode,
                ErrorMessage = $"Anthropic API error {statusCode}: {Truncate(errorBody)}"
            };
        }

        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return ParseAnthropicResponse(result, statusCode);
    }

    internal async Task<NormalizedLlmResponse> CallOpenAiCompatible(
        HttpClient httpClient, LlmProviderConfig config, string model,
        string systemPrompt, string userPrompt, int maxTokens, double temperature,
        string? toolsJson)
    {
        var descriptor = ProviderCatalog.Resolve(config.Name);
        var (baseUrl, effectiveDescriptor) = ResolveOpenAiCompatibleBase(config, descriptor);

        httpClient.DefaultRequestHeaders.Clear();
        ApplyAuthHeader(httpClient, effectiveDescriptor, config.ApiKey);

        var requestBody = ProviderRequestShaper.BuildOpenAiCompatibleBody(
            new List<ConversationMessage>
            {
                new() { Role = "system", Content = systemPrompt },
                new() { Role = "user", Content = userPrompt },
            },
            model, maxTokens, temperature, ParseToolsJson(toolsJson));

        var json = JsonSerializer.Serialize(requestBody);
        var content = new StringContent(json, Encoding.UTF8, "application/json");

        var path = ProviderCatalog.ChatPath(effectiveDescriptor, ProviderWireDialect.OpenAiCompatible);
        var response = await httpClient.PostAsync(ProviderCatalog.CombineUrl(baseUrl, path), content);
        var statusCode = (int)response.StatusCode;

        if (!response.IsSuccessStatusCode)
        {
            var errorBody = await response.Content.ReadAsStringAsync();
            return new NormalizedLlmResponse
            {
                Success = false,
                HttpStatusCode = statusCode,
                ErrorMessage = $"OpenAI-compatible API error {statusCode}: {Truncate(errorBody)}"
            };
        }

        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        return ParseOpenAiResponse(result, statusCode);
    }

    // =======================================================================
    // Provider Config Resolution (BYOK→platform)  (moved VERBATIM)
    // =======================================================================

    /// <summary>
    /// Load the provider's NON-secret config (BaseUrl / DefaultModel /
    /// TimeoutSeconds). Story 32-3 (AC3): this NO LONGER reads the API key —
    /// the key is resolved separately via <see cref="IProviderCredentialResolver"/>
    /// in <see cref="LoadProviderConfigWithKeyAsync"/>. <see cref="LlmProviderConfig.ApiKey"/>
    /// is always left empty here so the resolver is the single key source.
    /// Platform-scope overload — see <see cref="LoadProviderConfig(string, Guid?)"/>.
    /// </summary>
    internal LlmProviderConfig LoadProviderConfig(string providerName)
        => LoadProviderConfig(providerName, tenantId: null);

    /// <summary>
    /// Story 46-1 (AC3) — tenant-aware provider config load. BaseUrl /
    /// TimeoutSeconds resolution is UNCHANGED from the pre-46-1 shape;
    /// DefaultModel resolves through the four-step precedence in
    /// <see cref="ResolveDefaultModel"/> (tenant/user override → platform DB →
    /// config → descriptor). With no settings store wired — or no rows saved —
    /// the output is byte-identical to the pre-46-1 resolution.
    /// </summary>
    private readonly IOptions<ProviderAllowlistOptions>? _allowlistOptions;
    private ProviderAllowlist? _allowlist;

    /// <summary>
    /// The allowlist bound from <c>Security:ProviderAllowlist</c>, cached for
    /// the runner's lifetime. Falls back to the built-in defaults when no
    /// configuration is present (the pre-2026-08-14 behaviour).
    /// </summary>
    private ProviderAllowlist ResolveAllowlist()
    {
        if (_allowlist is not null) return _allowlist;

        if (_allowlistOptions is not null)
            return _allowlist = new ProviderAllowlist(_allowlistOptions);

        var options = new ProviderAllowlistOptions();
        _configuration?.GetSection("Security:ProviderAllowlist").Bind(options);
        return _allowlist = new ProviderAllowlist(Options.Create(options));
    }

    internal LlmProviderConfig LoadProviderConfig(string providerName, Guid? tenantId)
    {
        // F5 — the allowlist carries CANONICAL keys only; catalogue aliases
        // ("kimi" → moonshot, "z.ai"/"zai" → z-ai, "anthropic-claude" →
        // anthropic) are lookup spellings, deliberately NOT allowlist entries.
        // Normalize alias → canonical key via the catalogue BEFORE the
        // allowlist check, and use the canonical key for everything downstream
        // (config section, catalogue fallback, credential resolution).
        var canonicalName = ProviderCatalog.Resolve(providerName)?.Key
            ?? ProviderCatalog.ResolveNonHttp(providerName)?.Key
            ?? providerName;

        // Validate the canonical provider name against the allowlist.
        // 2026-08-14 (engine-driven E2E): this used the CONFIG-BLIND static
        // helper, so `Security:ProviderAllowlist:AdditionalProviders` — the
        // documented extension point for self-hosted/custom providers — was
        // dead on the main LLM path: a configured provider passed selection
        // and then got rejected here, and the caller silently fell back to the
        // platform default. Bind the configured allowlist instead (built once;
        // the defaults still apply when nothing is configured).
        if (!ResolveAllowlist().IsAllowed(canonicalName))
        {
            _logger?.LogWarning("Provider '{Provider}' is not in the allowlist, rejecting", providerName);
            return new LlmProviderConfig { Name = providerName, Enabled = false };
        }

        var resolvedModel = ResolveDefaultModel(canonicalName, tenantId).Model;

        var section = _configuration?.GetSection($"LlmProviders:{canonicalName}");
        if (section != null && section.Exists())
        {
            var config = new LlmProviderConfig { Name = canonicalName };
            config.BaseUrl = section["BaseUrl"] ?? "";
            // ApiKey deliberately NOT read here — resolved via IProviderCredentialResolver.
            config.DefaultModel = resolvedModel;
            if (int.TryParse(section["TimeoutSeconds"], out var t)) config.TimeoutSeconds = t;
            return config;
        }

        // No config section — fall back to the provider catalogue (Phase 1 of
        // the provider abstraction). This replaces a hardcoded three-arm
        // switch (anthropic / openai / openrouter, preserved byte-identical in
        // their descriptors) and is what makes the previously-unreachable
        // allow-listed providers (z-ai/GLM, deepseek, moonshot, together,
        // groq, …) callable through the runner without a config section.
        var descriptor = ProviderCatalog.Resolve(canonicalName);
        if (descriptor is null)
        {
            return new LlmProviderConfig { Name = canonicalName, DefaultModel = resolvedModel };
        }

        return new LlmProviderConfig
        {
            Name = canonicalName,
            BaseUrl = descriptor.DefaultBaseUrl,
            DefaultModel = resolvedModel,
        };
    }

    /// <summary>
    /// Story 46-1 (AC3, plan D4) — THE single implementation of the
    /// default-model precedence (epic 46 D2, binding):
    /// <b>tenant override → platform DB row → configuration → descriptor</b>.
    /// Called from <see cref="LoadProviderConfig(string, Guid?)"/> for every
    /// egress path AND surfaced (with provenance) to the settings endpoints —
    /// one implementation, two consumers, no restatement (the 43-1 lesson).
    ///
    /// <para><b>The config step preserves the pre-46-1 shape VERBATIM</b>
    /// (pinned by the no-row golden-comparison test): when the
    /// <c>LlmProviders:{key}</c> section EXISTS, the config answer is
    /// <c>section["DefaultModel"] ?? ""</c> — including the empty string (the
    /// legacy early return never fell through to the descriptor, and "" keeps
    /// meaning "caller must specify"). When the section does NOT exist,
    /// anthropic honours the legacy <c>Anthropic:Model</c> key, then the
    /// descriptor default. DB rows sit ABOVE all of that (epic D2: a UI choice
    /// takes effect without a deploy; config silently outranking the UI would
    /// make the UI a lie) and are never empty (validated on write).</para>
    /// </summary>
    /// <param name="canonicalName">Canonical provider key (alias-normalized).</param>
    /// <param name="tenantId">Verified tenant context; null never selects a user override.</param>
    internal ProviderDefaultModelResolution ResolveDefaultModel(
        string canonicalName, Guid? tenantId)
    {
        // 1) Tenant override. Store rows are validated non-empty on write.
        var overrideModel = _settingsStore?.TryGetModel(canonicalName, tenantId);
        if (!string.IsNullOrWhiteSpace(overrideModel))
        {
            return new ProviderDefaultModelResolution(overrideModel!, "tenant-override");
        }

        return ResolveBelowPrincipal(canonicalName);
    }

    /// <summary>
    /// Steps 2–4 of the precedence chain (platform DB → config → descriptor) —
    /// the resolution AS IF no principal override row existed. Extracted
    /// verbatim from <see cref="ResolveDefaultModel"/> so the tenant model
    /// routes can surface the fallback a reset would land on
    /// (<c>fallbackModel</c> — bug
    /// 2026-07-27-tenant-surface-cannot-name-platform-default-under-override)
    /// without restating the chain.
    /// </summary>
    private ProviderDefaultModelResolution ResolveBelowPrincipal(string canonicalName)
    {
        // 2) Platform DB row.
        var platformModel = _settingsStore?.TryGetPlatformModel(canonicalName);
        if (!string.IsNullOrWhiteSpace(platformModel))
        {
            return new ProviderDefaultModelResolution(platformModel!, "platform-db");
        }

        // 3) Configuration — the pre-46-1 resolution, shape-preserved.
        var section = _configuration?.GetSection($"LlmProviders:{canonicalName}");
        if (section != null && section.Exists())
        {
            return new ProviderDefaultModelResolution(section["DefaultModel"] ?? "", "config");
        }

        var descriptor = ProviderCatalog.Resolve(canonicalName);
        if (descriptor is null)
        {
            return new ProviderDefaultModelResolution("", "descriptor");
        }

        if (string.Equals(descriptor.Key, "anthropic", StringComparison.OrdinalIgnoreCase))
        {
            // Legacy Anthropic:Model (anthropic-only, no-section branch only —
            // exactly where the pre-46-1 code consulted it).
            var legacy = _configuration?["Anthropic:Model"];
            if (legacy is not null)
            {
                return new ProviderDefaultModelResolution(legacy, "config");
            }
        }

        // 4) Descriptor default (may be "" — "caller must always specify").
        return new ProviderDefaultModelResolution(descriptor.DefaultModel, "descriptor");
    }

    /// <summary>
    /// Story 32-3 (AC3) — load the provider config and populate its API key via
    /// the <see cref="IProviderCredentialResolver"/> (BYOK→platform). Returns
    /// the config plus the resolved <c>credentialSource</c> tag
    /// (<c>"byok"</c> | <c>"platform"</c>) for the diagnostic.
    ///
    /// <para>When the resolver is not wired (e.g. the standalone Elsa engine
    /// with no cabinet) the config's ApiKey is left empty and the source is
    /// null — the legacy platform/config call path (AC12) where the operator's
    /// config supplies the key directly. The fail-closed
    /// <c>PROVIDER_CREDENTIAL_UNAVAILABLE</c> guarantee applies whenever the
    /// resolver IS wired.</para>
    /// </summary>
    internal async Task<(LlmProviderConfig Config, string? CredentialSource)>
        LoadProviderConfigWithKeyAsync(
            string providerName, Guid? tenantId, CancellationToken ct)
    {
        // Story 46-1 — the tenant context flows into the default-model
        // resolution (tenant override → platform DB → config → descriptor).
        var config = LoadProviderConfig(providerName, tenantId); // BaseUrl / DefaultModel / Timeout only

        if (_credentialResolver is null)
        {
            // No resolver wired — legacy platform path. The HTTP callers treat an
            // empty ApiKey as "no auth header"; behaviour is identical to today
            // for deployments that never set a per-tenant key.
            return (config, null);
        }

        // F5 — resolve the credential under the CANONICAL key (config.Name is
        // already alias-normalized by LoadProviderConfig), so "kimi"/"z.ai"
        // spellings hit the same cabinet rows and allowlist entry as
        // moonshot/z-ai instead of failing the resolver's own allowlist check.
        var cred = await _credentialResolver.ResolveAsync(tenantId, config.Name, ct)
            .ConfigureAwait(false);

        // Plaintext used immediately for the outbound header; never stored/logged.
        config.ApiKey = cred.ApiKey;
        return (config, cred.Source.ToString().ToLowerInvariant());
    }

    /// <summary>
    /// Resolve the default model for a provider (BaseUrl / DefaultModel / Timeout
    /// only). Public per <see cref="IInlineToolLoopRunner.GetDefaultModel(string)"/>
    /// (Finding I-1) so <c>ManagedAgent</c> can pick the override provider's own
    /// default model instead of a role-resolved model for a different provider.
    /// No-tenant overload (Story 46-1): in SaaS mode this resolves the
    /// platform-DB → config → descriptor legs; in SINGLE-USER mode the store
    /// maps the null tenant id to the sole user's override row first (plan D3,
    /// deliberate) — so "platform-scope only" would be wrong there. See the
    /// interface doc on <see cref="IInlineToolLoopRunner.GetDefaultModel(string)"/>.
    /// </summary>
    public string GetDefaultModel(string providerName)
    {
        return GetDefaultModel(providerName, tenantId: null);
    }

    /// <summary>
    /// Story 46-1 (AC3) — tenant-aware default model: full four-step precedence
    /// (tenant/user override → platform DB → config → descriptor). Same
    /// empty-string contract as the platform overload.
    /// </summary>
    public string GetDefaultModel(string providerName, Guid? tenantId)
    {
        return LoadProviderConfig(providerName, tenantId).DefaultModel;
    }

    /// <summary>
    /// Story 46-1 — the default-model resolution WITH provenance, for the
    /// settings endpoints' <c>source</c> field (one implementation — this is
    /// the same <see cref="ResolveDefaultModel"/> the egress paths use).
    /// Alias-normalizes and allowlist-guards like <see cref="LoadProviderConfig(string, Guid?)"/>;
    /// a non-allowlisted key resolves to an empty model with source
    /// <c>"descriptor"</c>.
    /// </summary>
    public ProviderDefaultModelResolution ResolveDefaultModelWithSource(
        string providerName, Guid? tenantId)
    {
        return ResolveDefaultModelWithSource(providerName, tenantId, skipPrincipal: false);
    }

    /// <summary>
    /// Skip-principal overload (bug
    /// 2026-07-27-tenant-surface-cannot-name-platform-default-under-override):
    /// with <paramref name="skipPrincipal"/> <c>true</c> the principal
    /// (tenant/user override) leg is excluded REGARDLESS of mode — including
    /// the sole user's row in single-user mode, which a mere
    /// <c>tenantId: null</c> would still consult — so the answer is the
    /// platform DB → config → descriptor resolution a removed override would
    /// fall back to. <paramref name="tenantId"/> is then irrelevant (the
    /// remaining legs are principal-agnostic). <c>false</c> is byte-identical
    /// to the two-argument overload.
    /// </summary>
    public ProviderDefaultModelResolution ResolveDefaultModelWithSource(
        string providerName, Guid? tenantId, bool skipPrincipal)
    {
        var canonicalName = ProviderCatalog.Resolve(providerName)?.Key
            ?? ProviderCatalog.ResolveNonHttp(providerName)?.Key
            ?? providerName;
        if (!ProviderAllowlist.IsAllowedDefault(canonicalName))
        {
            return new ProviderDefaultModelResolution("", "descriptor");
        }
        return skipPrincipal
            ? ResolveBelowPrincipal(canonicalName)
            : ResolveDefaultModel(canonicalName, tenantId);
    }

    // =======================================================================
    // Helpers  (moved VERBATIM)
    // =======================================================================

    /// <summary>
    /// Parse the single-turn callers' serialized tools payload. Preserves the
    /// legacy semantics exactly: null/blank or malformed JSON yields no tools
    /// (the request simply omits the <c>tools</c> field).
    /// </summary>
    private static List<ResolvedTool>? ParseToolsJson(string? toolsJson)
    {
        if (string.IsNullOrWhiteSpace(toolsJson))
            return null;

        try
        {
            return JsonSerializer.Deserialize<List<ResolvedTool>>(toolsJson);
        }
        catch
        {
            return null; // ignore malformed tools
        }
    }

    // 2,000: long enough that a provider's limit body keeps its retry hint and status
    // (Gemini's 429 puts "Please retry in 36.5s" past 500), which ProviderLimit reads.
    private static string Truncate(string? s, int max = 2000)
    {
        if (string.IsNullOrEmpty(s)) return "(empty)";
        return s.Length > max ? s[..max] + "..." : s;
    }
}
