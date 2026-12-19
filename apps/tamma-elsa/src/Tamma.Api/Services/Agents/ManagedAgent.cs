using System.Diagnostics;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tamma.Activities.LlmCall.Credentials;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;
using Tamma.Api.Services.Providers;
using Tamma.Api.Services.Security;
using Tamma.Core;
using Tamma.Core.Documents;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Story 32-5 (T3, AC3/AC8/AC10) — the managed execution layer behind
/// <c>POST /api/v1/llm/call</c>. Composes the rule-2 sequence ENTIRELY inside
/// <c>Tamma.Api</c> and ALWAYS returns a typed <see cref="AgentRunResult"/>: a
/// failure NEVER loses the run record and ALWAYS emits exactly one terminal
/// <c>AGENT.RUN.*</c> event.
///
/// <para><b>Compose order (with one operational deviation from the doc's
/// numbering, documented for T4):</b></para>
/// <list type="number">
///   <item><description><b>resolve agent + enablement + prompt</b> (32-2/32-18,
///     applying 32-16; the resolver ALSO renders the prompt — Epic 27 persona /
///     32-17 custom — so the doc's "step 4 render" is INTERNAL to this step).
///     Done FIRST because the gate (and credential) key off the resolved
///     <c>provider</c>, which is unknown until resolution.</description></item>
///   <item><description><b>gate</b> (32-4 <see cref="ISaaSProviderGate"/>) — on
///     the now-known provider name. A denial short-circuits to a failed run
///     (400 <c>SAAS_PROVIDER_NOT_ALLOWED</c> / 403 <c>TENANT_NOT_ENTITLED</c>)
///     BEFORE any credential resolution or provider call (fail-closed).</description></item>
///   <item><description><b>budget</b> (1b — <see cref="IBudgetGuard"/>,
///     fail-closed; over-budget ⇒ loop never invoked).</description></item>
///   <item><description><b>credential</b> (32-3 cabinet, BYOK→platform;
///     unavailable ⇒ <c>PROVIDER_CREDENTIAL_UNAVAILABLE</c>, provider never
///     called).</description></item>
///   <item><description>emit <c>AGENT.RUN.STARTED</c> (before the loop).</description></item>
///   <item><description><b>runner</b> (<see cref="IInlineToolLoopRunner"/>,
///     request-scoped key; provider error ⇒ <c>PROVIDER_ERROR</c> + preserved
///     <c>httpStatusCode</c>; exhausted, no usable text ⇒
///     <c>LOOP_EXHAUSTED</c>).</description></item>
///   <item><description><b>meter</b> (34-11 cost basis + 34-5 markup + 32-9
///     usage) → <b>terminal</b> <c>AGENT.RUN.SUCCESS</c>/<c>FAILED</c>.</description></item>
/// </list>
/// </summary>
public sealed class ManagedAgent : IManagedAgent
{
    private readonly ISaaSProviderGate _gate;
    private readonly IBudgetGuard _budget;
    private readonly IAgentResolverService _resolver;
    private readonly IProviderCredentialResolver _credentials;
    private readonly IInlineToolLoopRunner _runner;
    private readonly IProviderPricingService _pricing;
    private readonly IProviderMarkupEngine _markup;       // 34-5 (interim seam)
    private readonly IUsageEmitter _usage;                // 32-9 (interim seam)
    private readonly IEventRepository _events;
    // Finding I-3 — the SAME input sanitizer the legacy CallLlmInlineActivity ran
    // (Tamma.Activities.Security.IContentSanitizer.SanitizeInput): injection
    // detection + null-byte removal (text otherwise byte-exact) on the rendered system
    // prompt + the user prompt BEFORE the provider call. Optional (null ⇒ skip,
    // matching the legacy `if (_sanitizer == null) return raw;`).
    private readonly Tamma.Activities.Security.IContentSanitizer? _sanitizer;
    // Story 32-6 — the per-agent ACTION TRAIL emitter. Optional (null ⇒ no trail
    // emission) so the existing unit-test ctor arity is unchanged; DI-registered in
    // the API host so production always emits the trail. NEVER throws into the run
    // (the emitter swallows + breadcrumbs — AC7).
    private readonly IAgentTrailEmitter? _trail;
    // Story 32-23 — the in-process run-stream bus. Optional (null ⇒ no tap
    // publishes) so the existing unit-test ctors are unchanged; DI-registered in
    // the API host. Publishing the terminal `final` frame is a fire-and-forget
    // SIDE-EFFECT — never control flow — so the buffered AgentRunResult is
    // byte-for-byte identical whether 0 or N tap subscribers are attached (AC6),
    // and a publish failure NEVER faults the run (AC5, log-and-swallow).
    private readonly Tamma.Api.Services.Streaming.ILlmRunStreamBus? _runStreamBus;
    // Story 39-9 — GLOBAL repair-ring config (bounds + per-type gate). Optional
    // trailing ctor arg (null ⇒ new RepairRingOptions() = default OFF, cap 1) so the
    // existing unit-test ctors are unchanged; DI-registered in the API host.
    private readonly RepairRingOptions _repairOptions;
    // The tool catalogue, used to resolve each advertised tool's description and
    // JSON Schema. Optional (null ⇒ name-only tools) to keep older unit-test ctors
    // compiling; DI-registered in the API host.
    private readonly Tamma.Activities.LlmCall.Tools.IToolExecutorRegistry? _toolRegistry;
    private readonly ILogger<ManagedAgent> _logger;

    // NOTE: the process mode (single-user vs SaaS) is NOT a dependency here — the
    // ONLY mode decision in this composition lives inside ISaaSProviderGate (32-4),

    public ManagedAgent(
        ISaaSProviderGate gate,
        IBudgetGuard budget,
        IAgentResolverService resolver,
        IProviderCredentialResolver credentials,
        IInlineToolLoopRunner runner,
        IProviderPricingService pricing,
        IProviderMarkupEngine markup,
        IUsageEmitter usage,
        IEventRepository events,
        ILogger<ManagedAgent> logger,
        Tamma.Activities.Security.IContentSanitizer? sanitizer = null,
        IAgentTrailEmitter? trail = null,
        Tamma.Api.Services.Streaming.ILlmRunStreamBus? runStreamBus = null,
        IOptions<RepairRingOptions>? repairOptions = null,
        Tamma.Activities.LlmCall.Tools.IToolExecutorRegistry? toolRegistry = null,
        Tamma.Api.Services.Providers.IProviderSettingsStore? providerSettings = null,
        Tamma.Api.Services.Compliance.ITranscriptStore? transcripts = null,
        IRepoReadToolFactory? repoRead = null,
        Microsoft.Extensions.Configuration.IConfiguration? configuration = null)
    {
        // Optional: builds the tenant's read-only repository tool (git_read). Absent ⇒ Read
        // runs as nothing. Host-local tools need ToolExecution:WorkspaceRoot from configuration;
        // absent ⇒ they never run (fail closed).
        _repoRead = repoRead;
        _workspaceRoot = configuration?["ToolExecution:WorkspaceRoot"];
        // Optional (issue #440): compliance storage of masked prompts/responses, off unless
        // the tenant switched it on. Absent ⇒ nothing is stored.
        _transcripts = transcripts;
        _gate = gate ?? throw new ArgumentNullException(nameof(gate));
        _budget = budget ?? throw new ArgumentNullException(nameof(budget));
        _resolver = resolver ?? throw new ArgumentNullException(nameof(resolver));
        _credentials = credentials ?? throw new ArgumentNullException(nameof(credentials));
        _runner = runner ?? throw new ArgumentNullException(nameof(runner));
        _pricing = pricing ?? throw new ArgumentNullException(nameof(pricing));
        _markup = markup ?? throw new ArgumentNullException(nameof(markup));
        _usage = usage ?? throw new ArgumentNullException(nameof(usage));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        // Optional (Finding I-3): when absent, prompts pass through unsanitized —
        // identical to the legacy `if (_sanitizer == null) return raw;`. It is
        // DI-registered in the API host (Program.cs), so production always has it.
        _sanitizer = sanitizer;
        // Optional (Story 32-6): the action-trail emitter. DI-registered in the API
        // host; absent in the minimal unit-test ctor. Its writes never affect the run.
        _trail = trail;
        // Optional (Story 32-23): the run-stream bus for the human tap. When present,
        // the terminal `final` frame is published as a side-effect after the run
        // completes. Absent ⇒ no publish (older unit-test ctors).
        _runStreamBus = runStreamBus;
        // Optional (Story 39-9): the global repair-ring config. When absent, the
        // default is repair OFF for every document type (EnabledDocumentTypes empty)
        // with a hard cap of 2 and a default of 1 — the mechanism ships dark.
        _repairOptions = repairOptions?.Value ?? new RepairRingOptions();
        // The tool catalogue. Optional trailing arg (null ⇒ name-only tools, the
        // pre-fix behaviour) so existing unit-test ctors are unchanged; DI-registered
        // in the API host so production always resolves real schemas. See
        // BuildToolSet: a tool offered without its schema gives the model nothing to call against.
        _toolRegistry = toolRegistry;
        // Optional (port of Desktop #540): tells whether the tenant named the model for
        // the provider. Absent ⇒ only a model the call asked for counts as named.
        _providerSettings = providerSettings;
    }

    private readonly Tamma.Api.Services.Providers.IProviderSettingsStore? _providerSettings;
    private readonly Tamma.Api.Services.Compliance.ITranscriptStore? _transcripts;
    private readonly IRepoReadToolFactory? _repoRead;
    private readonly string? _workspaceRoot;

    /// <inheritdoc />
    public async Task<AgentRunResult> RunAsync(ManagedAgentRequest request, CancellationToken ct = default)
    {
        // The ONLY case that may throw (a contract violation, AC10).
        ArgumentNullException.ThrowIfNull(request);

        // Run the buffered composition to a typed result (the engine's contract —
        // unchanged). THEN publish the terminal `final` frame to the run-stream bus
        // as a decoupled side-effect (Story 32-23, AC6). Cancellation propagates out
        // of RunCoreAsync (the host aborts) WITHOUT a `final` publish — an aborted
        // run has no terminal summary to tap.
        var result = await RunCoreAsync(request, ct).ConfigureAwait(false);
        await PublishFinalFrameAsync(request.TenantId, request.CorrelationId, result).ConfigureAwait(false);
        return result;
    }

    /// <summary>Story 32-23 (AC6) — the buffered composition. Its return value is
    /// the engine's source of truth and is IDENTICAL regardless of tap subscribers;
    /// the tap publishes are layered on OUTSIDE this method so they can never touch
    /// its control flow.</summary>
    private async Task<AgentRunResult> RunCoreAsync(ManagedAgentRequest request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();

        // ── carries the identity stamped as composition advances, so a failure
        //    at ANY step still produces a fully-tagged terminal event + record.
        var ctx = new RunContext
        {
            TenantId = request.TenantId,
            Role = request.Role,
            CorrelationId = request.CorrelationId,
            IssueId = request.IssueId,
            ModelRequested = string.IsNullOrWhiteSpace(request.Model) ? null : request.Model,
            Action = request.Action,
            Phase = request.Phase,
            StageId = request.StageId,
            StepId = request.StepId,
            Workflow = request.Workflow,
        };

        try
        {
            // ── 1. resolve agent + enablement + prompt (32-2/32-18; renders prompt) ──
            ResolvedAgentConfig resolved;
            try
            {
                resolved = string.IsNullOrWhiteSpace(request.Phase)
                    ? await _resolver.ResolveForRoleAsync(request.Role, request.Action, ct)
                        .ConfigureAwait(false)
                    : await _resolver.ResolveForRoleAndPhaseAsync(request.Phase, request.Role, ct)
                        .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (TammaError ex)
            {
                // No enabled default / unresolved prompt / custom-prompt-unresolved —
                // a CONFIG fail-closed (no provider call), NOT a credential problem.
                // ⇒ AGENT_UNRESOLVED (non-retryable, 422 inside a 200 envelope).
                return await FailAsync(ctx, sw, AgentRunFailureCodes.AgentUnresolved,
                    ex.Message, httpStatus: 422, ct).ConfigureAwait(false);
            }
            catch (ArgumentException ex)
            {
                // An unknown role / bad argument from the resolver is a config /
                // validation error — NOT a provider failure. ⇒ AGENT_UNRESOLVED.
                return await FailAsync(ctx, sw, AgentRunFailureCodes.AgentUnresolved,
                    $"agent resolution rejected the request: {ex.Message}",
                    httpStatus: 422, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await FailAsync(ctx, sw, AgentRunFailureCodes.ProviderError,
                    $"agent resolution failed: {ex.Message}", httpStatus: null, ct).ConfigureAwait(false);
            }

            // Finding I-1 — honour the workflow's per-iteration provider override.
            // The role resolves the prompt/tools/budget/model-preference; but when
            // the request names an explicit provider (the ForEach<provider> chain),
            // THAT provider is the one this call runs against — so the gate, the
            // credential resolution, and the runner all key off it, making the
            // chain meaningful again. When no override is given, the role-resolved
            // provider stands. The model follows the provider: an explicit
            // request.Model wins; else the resolved model if it belongs to the
            // chosen provider; else the chosen provider's own default model
            // (never a model from a different provider).
            ctx.Provider = ResolveProvider(request, resolved);
            ctx.Model = ResolveModel(request, resolved, ctx.Provider);
            ctx.AgentId = resolved.AgentId;
            ctx.Version = resolved.AgentVersion ?? 0;

            // ── 1a. (port of Desktop #540) a model nobody named runs only when it is not
            //     weak and the prompt fits it. Both refusals are non-transient, so the
            //     workflow's chain moves on to its next provider, never to a weak model. ──
            if (!IsNamedModel(request, resolved, ctx.Provider, ctx.Model))
            {
                // A provider with no model of its own (a local runner with no default) borrowed
                // the role's model, which is another provider's: check it as having none.
                var ownModel = IsBorrowedModel(request, resolved, ctx.Provider) ? null : ctx.Model;
                if (Tamma.Core.Providers.ModelStanding.IsWeak(ctx.Provider, ownModel))
                    return await FailAsync(ctx, sw, Tamma.Core.Providers.ModelStanding.WeakerModelOnly,
                        Tamma.Core.Providers.ModelStanding.WeakMessage(ctx.Provider, ctx.Model ?? ""),
                        httpStatus: Tamma.Core.Providers.ModelStanding.RefusalHttpStatus, ct).ConfigureAwait(false);

                var needed = Tamma.Core.Providers.ModelStanding.Needed(
                    Tamma.Activities.LlmCall.Tools.TokenEstimator.EstimateTokens(resolved.SystemPrompt)
                    + Tamma.Activities.LlmCall.Tools.TokenEstimator.EstimateTokens(request.Prompt),
                    request.Params.MaxTokens);
                var window = Tamma.Core.Providers.ModelStanding.WindowOf(ctx.Provider, ctx.Model);
                if (needed > window)
                    return await FailAsync(ctx, sw, Tamma.Core.Providers.ModelStanding.ContextTooSmall,
                        Tamma.Core.Providers.ModelStanding.ContextMessage(ctx.Provider, ctx.Model ?? "", needed, window),
                        httpStatus: Tamma.Core.Providers.ModelStanding.RefusalHttpStatus, ct).ConfigureAwait(false);
            }

            // ── 2. gate (32-4) — on the resolved provider name (fail-closed) ──
            ProviderGateDecision gate;
            try
            {
                gate = await _gate.InspectAsync(
                    new ProviderGateContext(ctx.Provider, request.Role, request.Action, request.TenantId),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return await FailAsync(ctx, sw, AgentRunFailureCodes.SaasProviderNotAllowed,
                    $"gate evaluation failed: {ex.Message}", httpStatus: 400, ct).ConfigureAwait(false);
            }

            if (!gate.Allowed)
            {
                var code = gate.Outcome == ProviderGateOutcome.TenantNotEntitled
                    ? AgentRunFailureCodes.TenantNotEntitled
                    : AgentRunFailureCodes.SaasProviderNotAllowed;
                return await FailAsync(ctx, sw, code, gate.Reason ?? "provider gated",
                    httpStatus: gate.HttpStatusHint, ct).ConfigureAwait(false);
            }

            // ── 1b. budget (fail-closed) ──
            bool withinBudget;
            try
            {
                withinBudget = await _budget
                    .IsWithinBudgetAsync(request.TenantId, request.Params.BudgetCapUsd, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (Exception ex)
            {
                return await FailAsync(ctx, sw, AgentRunFailureCodes.BudgetExceeded,
                    $"budget evaluation failed: {ex.Message}", httpStatus: null, ct).ConfigureAwait(false);
            }

            if (!withinBudget)
            {
                return await FailAsync(ctx, sw, AgentRunFailureCodes.BudgetExceeded,
                    "per-call budget cap exceeded", httpStatus: null, ct).ConfigureAwait(false);
            }

            // ── 3. credential (32-3 cabinet, BYOK→platform; fail-closed) ──
            ProviderCredential credential;
            try
            {
                credential = await _credentials.ResolveAsync(request.TenantId, ctx.Provider, ct)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException) { throw; }
            catch (TammaError ex) when (ex.Code == "PROVIDER_CREDENTIAL_UNAVAILABLE")
            {
                return await FailAsync(ctx, sw, AgentRunFailureCodes.CredentialUnavailable,
                    ex.Message, httpStatus: null, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                return await FailAsync(ctx, sw, AgentRunFailureCodes.CredentialUnavailable,
                    $"credential resolution failed: {ex.Message}", httpStatus: null, ct).ConfigureAwait(false);
            }

            // Credential safety: the key lives only on this request-scoped config,
            // used for the outbound header inside the runner, never logged/returned.
            ctx.CredentialSource = CredentialSourceLabel.From(credential.Source);

            // ── 4. (render) — already done by the resolver: resolved.SystemPrompt ──

            // ── 5. AGENT.RUN.STARTED (exactly one, before the loop) ──
            await EmitAsync(AgentRunEventTypes.Started, ctx, failureCode: null, ct)
                .ConfigureAwait(false);

            // ── 5b. (Finding I-3) sanitize the input prompts SERVER-SIDE before the
            //     provider call — the same defence-in-depth the legacy activity ran
            //     (injection detection + null-byte removal; code, diffs and logs
            //     in the prompt stay byte-exact). The runner sanitizes tool OUTPUTS;
            //     the INPUT system+user prompts are sanitized HERE. ──
            var systemPrompt = SanitizeInputPrompt(resolved.SystemPrompt, "SystemPrompt", ctx);
            var userPrompt = SanitizeInputPrompt(request.Prompt, "UserPrompt", ctx);

            // ── 6. provider call via the extracted runner (request-scoped key) ──
            var providerConfig = new LlmProviderConfig
            {
                Name = ctx.Provider,
                ApiKey = credential.ApiKey, // request-scoped; dropped after the call
                // 2026-08-13 — call identity keys for the opt-in scripted
                // provider (deterministic response selection). Ignored by every
                // HTTP provider; never serialized onto a wire body.
                CallRole = request.Role,
                CallAction = request.Action,
            };

            // ── Story 39-9 — build the deterministic repair-ring plan (AC1/AC9). ──
            // null DocumentValidation ⇒ null plan ⇒ the runner's ring is inert and
            // behaviour is byte-identical to before. The gate + already-clamped cap
            // come from the GLOBAL RepairRingOptions (no per-call knob — D8).
            var repairPlan = request.DocumentValidation is null
                ? null
                : new RepairRingPlan(
                    request.DocumentValidation.DocumentTypeKey,
                    request.DocumentValidation.Validate,
                    _repairOptions.IsEnabledFor(request.DocumentValidation.DocumentTypeKey),
                    _repairOptions.EffectiveMaxRepairTurns);

            // A tools-on call runs against a registry built for it, holding only the tools it
            // offers. Host-local tools are refused for tenants (and without a safe workspace),
            // and each refusal is recorded.
            var toolSet = request.EnableToolLoop ? BuildToolSet(request, resolved) : null;
            if (toolSet is not null)
            {
                await EmitToolRefusalsAsync(ctx, toolSet, ct).ConfigureAwait(false);
            }

            InlineToolLoopResult loop;
            try
            {
                loop = toolSet is not null
                    ? await _runner.RunWithToolsAsync(
                        provider: ctx.Provider,
                        providerConfig: providerConfig,
                        model: ctx.Model,
                        systemPrompt: systemPrompt,
                        userPrompt: userPrompt,
                        maxTokens: request.Params.MaxTokens,
                        temperature: request.Params.Temperature,
                        tools: toolSet.Offered.Count > 0 ? toolSet.Offered : null,
                        registry: toolSet.Registry,
                        loopConfig: request.ToolLoopConfig ?? new ToolLoopConfig(),
                        correlationId: request.CorrelationId,
                        repair: repairPlan,
                        trailContext: ToTrailContext(ctx, iteration: 0),
                        ct).ConfigureAwait(false)
                    : await _runner.RunAsync(
                    provider: ctx.Provider,
                    providerConfig: providerConfig,
                    model: ctx.Model,
                    systemPrompt: systemPrompt,
                    userPrompt: userPrompt,
                    maxTokens: request.Params.MaxTokens,
                    temperature: request.Params.Temperature,
                    // A call that asks for no tools is offered none, whatever the agent has.
                    tools: null,
                    enableToolLoop: false,
                    loopConfig: request.ToolLoopConfig ?? new ToolLoopConfig(),
                    correlationId: request.CorrelationId,
                    repair: repairPlan,
                    trailContext: ToTrailContext(ctx, iteration: 0),
                    ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { throw; }
            catch (Exception ex)
            {
                // A timeout inside the runner (HttpClient's own) is a failed call, not a
                // cancelled request: only the caller's cancellation is rethrown.
                // An unexpected runner throw is still a typed run record (not lost).
                // CREDENTIAL SAFETY (load-bearing): the request-scoped key is on the
                // providerConfig handed to the runner, so a misbehaving runner COULD
                // echo it into ex.Message. We therefore NEVER interpolate the raw
                // collaborator exception message into the caller-facing FailureReason
                // (which is returned to the caller AND logged); the full detail is
                // captured server-side via the structured ERROR log below.
                _logger.LogError(ex,
                    "Inline tool-loop runner threw; failing the run as PROVIDER_ERROR. "
                    + "provider={Provider}, role={Role}, correlationId={CorrelationId}, tenantId={TenantId}",
                    ctx.Provider, ctx.Role, ctx.CorrelationId, ctx.TenantId);
                return await FailTerminalAsync(ctx, sw, AgentRunFailureCodes.ProviderError,
                    "provider call failed", httpStatus: 0,
                    inTok: 0, outTok: 0, toolLoopTokens: 0, turns: 0, exhausted: false, ct,
                    changedTools: (ex as ToolLoopFailedAfterChangeException)?.ChangedTools,
                    attempt: (ex as ToolLoopFailedAfterChangeException)?.Attempt)
                    .ConfigureAwait(false);
            }

            var inTok = loop.InputTokens;
            var outTok = loop.OutputTokens;
            var toolLoopTokens = request.EnableToolLoop ? inTok + outTok : 0;

            // ── provider error (preserve httpStatusCode) ──
            if (!loop.Response.Success)
            {
                // Port of tamma-desktop #540: a used-up limit (credits, plan, a daily window)
                // is not retried on the same provider; the engine moves to the next one.
                // On a 400 or 403 only the strong rule counts (credits, a plan window): there,
                // "quota" or "limit reached" can name a schema field or a context limit.
                if (loop.Response.HttpStatusCode is 429 or 400 or 402 or 403
                    && Tamma.Core.Text.ProviderLimit.Classify(
                        loop.Response.ErrorMessage, strongOnly: loop.Response.HttpStatusCode is 400 or 403)
                        == Tamma.Core.Text.ProviderLimitKind.UsedUp)
                {
                    return await FailTerminalAsync(ctx, sw, AgentRunFailureCodes.QuotaExhausted,
                        loop.Response.ErrorMessage ?? "provider limit used up",
                        httpStatus: AgentRunFailureCodes.QuotaExhaustedHttpStatus,
                        inTok, outTok, toolLoopTokens, loop.Turns, loop.Exhausted, ct, changedTools: loop.ChangedTools, attempt: loop.Attempt)
                        .ConfigureAwait(false);
                }

                return await FailTerminalAsync(ctx, sw, AgentRunFailureCodes.ProviderError,
                    loop.Response.ErrorMessage ?? "provider call failed",
                    httpStatus: loop.Response.HttpStatusCode,
                    inTok, outTok, toolLoopTokens, loop.Turns, loop.Exhausted, ct, changedTools: loop.ChangedTools, attempt: loop.Attempt,
                    fromProvider: true)
                    .ConfigureAwait(false);
            }

            // ── loop exhausted with no usable response ──
            if (loop.Exhausted && string.IsNullOrEmpty(loop.Response.ResponseText))
            {
                return await FailTerminalAsync(ctx, sw, AgentRunFailureCodes.LoopExhausted,
                    "tool loop exhausted maxSteps with no usable response",
                    httpStatus: loop.Response.HttpStatusCode,
                    inTok, outTok, toolLoopTokens, loop.Turns, loop.Exhausted, ct, changedTools: loop.ChangedTools, attempt: loop.Attempt)
                    .ConfigureAwait(false);
            }

            // ── empty reply (port of tamma-desktop #540) ──
            // A provider that finished with nothing to read, and made no tool call, did
            // no work. Passing it as a success lets the stage advance on nothing. It fails
            // with a non-transient status so the engine moves to the next provider. A
            // loop continues past turn 1 only after the model called tools (run, or
            // refused by the gate), so Turns > 1 means it acted through tools; that run
            // completes even if it ends silently. A repair turn's empty reply is left to
            // the content-validation path below (its events and its failure code).
            if (loop.Turns <= 1
                && loop.RepairTurns == 0
                && (loop.Response.ToolCalls is null || loop.Response.ToolCalls.Count == 0)
                && Tamma.Core.Text.EmptyReply.IsEmpty(loop.Response.ResponseText))
            {
                return await FailTerminalAsync(ctx, sw, AgentRunFailureCodes.EmptyReply,
                    "provider completed with an empty reply",
                    httpStatus: AgentRunFailureCodes.EmptyReplyHttpStatus,
                    inTok, outTok, toolLoopTokens, loop.Turns, loop.Exhausted, ct, changedTools: loop.ChangedTools, attempt: loop.Attempt)
                    .ConfigureAwait(false);
            }

            // ── Story 39-9 — repair-ring events + typed content-failure (D4/D5). ──
            // We reach here ONLY on a transport-successful loop (provider-error and
            // loop-exhausted paths already returned). Replay the per-turn validation
            // history into the LLM.* DCB events (best-effort — D4), then map an
            // exhausted content failure to the typed, non-transient
            // CONTENT_VALIDATION_FAILED (422): never a provider error, never a bare
            // exception, and it NEVER trips the circuit breaker (D6).
            if (repairPlan is not null && loop.RepairHistory.Count > 0)
            {
                await EmitRepairEventsAsync(ctx, request, repairPlan, loop, ct).ConfigureAwait(false);
            }

            if (loop.ContentValid == false)
            {
                var finalViolations = loop.RepairHistory.Count > 0
                    ? loop.RepairHistory[^1].Violations
                    : (IReadOnlyList<DocumentViolation>)Array.Empty<DocumentViolation>();

                // Token counts (INCLUDING repair-turn spend) ride the result via
                // FailTerminalAsync's inTok/outTok so budget accounting stays truthful.
                return await FailTerminalAsync(ctx, sw, AgentRunFailureCodes.ContentValidationFailed,
                    "produced document failed deterministic validation after the repair ring was exhausted",
                    httpStatus: 422,
                    inTok, outTok, toolLoopTokens, loop.Turns, loop.Exhausted, ct, changedTools: loop.ChangedTools, attempt: loop.Attempt,
                    contentValid: false, repairTurns: loop.RepairTurns,
                    repairHistory: loop.RepairHistory, contentViolations: finalViolations)
                    .ConfigureAwait(false);
            }

            // ── 7. meter (cost basis + markup + usage) ──
            var costBasis = _pricing.Compute(ctx.Provider, ctx.Model, inTok, outTok);
            var price = _markup.Apply(costBasis, ctx.CredentialSource, ctx.Provider, ctx.Model, request.TenantId);

            var result = new AgentRunResult
            {
                AgentId = ctx.AgentId,
                Version = ctx.Version,
                Provider = ctx.Provider,
                Model = ctx.Model,
                ModelRequested = ctx.ModelRequested,
                ModelReported = loop.Response.Model,
                Role = request.Role,
                InputTokens = inTok,
                OutputTokens = outTok,
                CostUsd = costBasis,
                PriceUsd = price,
                ToolLoopTokens = toolLoopTokens,
                ToolLoopTurns = loop.Turns,
                ToolLoopExhausted = loop.Exhausted,
                DurationMs = sw.ElapsedMilliseconds,
                Success = true,
                ToolCalls = loop.ToolCalls.Select(tc => new ToolCallDto
                {
                    Name = tc.ToolName,
                    Id = tc.ToolCallId,
                    ArgumentsJson = "{}",
                }).ToList(),
                CorrelationId = request.CorrelationId,
                CredentialSource = ctx.CredentialSource,
                ResponseText = loop.Response.ResponseText,
                // Story 39-9 — the repair-ring outcome rides the success result too
                // (additive; all null/empty when no validator applied).
                ContentValid = loop.ContentValid,
                RepairTurns = loop.RepairTurns,
                RepairHistory = repairPlan is null ? null : loop.RepairHistory,
                ContentViolations = null,
            };

            await EmitUsageAsync(result, request.TenantId, ct).ConfigureAwait(false);

            // ── issue #440 — compliance transcript (tenant opt-in; masked; tenant-key encrypted) ──
            if (_transcripts is not null && request.TenantId is Guid transcriptTenant && transcriptTenant != Guid.Empty)
            {
                await _transcripts.CaptureAsync(new Tamma.Api.Services.Compliance.TranscriptCapture(
                    transcriptTenant, request.CorrelationId, request.Role, request.Action,
                    ctx.Provider ?? "", ctx.Model ?? "", systemPrompt, userPrompt,
                    loop.Response.ResponseText), CancellationToken.None).ConfigureAwait(false); // never cancels a finished, billed run
            }

            // ── 8. terminal AGENT.RUN.SUCCESS ──
            await EmitAsync(AgentRunEventTypes.Success, ctx, failureCode: null, ct)
                .ConfigureAwait(false);

            // ── Story 32-6 — action trail: per-tool-call events + the terminal
            //    AGENT.TASK.SUCCESS. Best-effort, non-blocking (the emitter swallows). ──
            await EmitTrailToolCallsAsync(ctx, loop, ct).ConfigureAwait(false);
            await EmitTrailRunAsync(ctx, AgentRunStatus.Success, result, loop.Turns,
                failureCode: null, ct).ConfigureAwait(false);

            return result;
        }
        catch (OperationCanceledException)
        {
            // Cancellation is not a lost run; let it propagate (the host aborts).
            throw;
        }
    }

    // -----------------------------------------------------------------------
    // failure helpers — every failure produces a record + one terminal FAILED
    // -----------------------------------------------------------------------

    /// <summary>Fail BEFORE the STARTED event was emitted (gate / budget /
    /// credential / resolve). Emits exactly one terminal FAILED.</summary>
    private async Task<AgentRunResult> FailAsync(
        RunContext ctx, Stopwatch sw, string failureCode, string reason, int? httpStatus,
        CancellationToken ct)
        => await FailTerminalAsync(ctx, sw, failureCode, reason, httpStatus,
            inTok: 0, outTok: 0, toolLoopTokens: 0, turns: 0, exhausted: false, ct)
            .ConfigureAwait(false);

    /// <summary>Build the failed record, emit exactly one terminal FAILED, and
    /// return. Used for every failure path (pre- and post-loop) so the
    /// "exactly one terminal AGENT.RUN.* per run" invariant always holds.
    /// <para>No <c>IUsageEmitter</c> record is emitted on failure paths — that is
    /// a deliberate 32-9-era decision: the durable signal for a metered-but-failed
    /// run is the terminal <c>AGENT.RUN.FAILED</c> DCB event, not a usage row.</para></summary>
    private async Task<AgentRunResult> FailTerminalAsync(
        RunContext ctx, Stopwatch sw, string failureCode, string reason, int? httpStatus,
        int inTok, int outTok, int toolLoopTokens, int turns, bool exhausted, CancellationToken ct,
        bool? contentValid = null, int repairTurns = 0,
        IReadOnlyList<RepairTurnRecord>? repairHistory = null,
        IReadOnlyList<DocumentViolation>? contentViolations = null,
        IReadOnlyList<string>? changedTools = null,
        ToolAttempt? attempt = null,
        bool fromProvider = false)
    {
        var changed = changedTools is { Count: > 0 };
        // Port of tamma-desktop #621: tools that changed only the workspace do not stop the
        // call when the provider ran out (a used-up limit, or the model is gone): the next
        // provider carries on from the record. Anything that may have reached outside, an
        // unrecorded attempt, or any other failure stays held (#598).
        // A provider that refused the account (a payment past due, an unusable subscription, a
        // lost sign-in; tamma-desktop #897) fails every call the same way, like a used-up limit,
        // so the next provider carries on too. Read from the provider's own error only
        // (fromProvider: the provider's response, not a resolution failure or a runner throw),
        // and never from Tamma's own failure that quotes a tool's output (ProviderWire): a tool
        // error that mentions billing or a login is not the account being refused.
        var refused = fromProvider
            && failureCode == AgentRunFailureCodes.ProviderError
            && Tamma.Core.Text.ProviderWire.IsProvidersOwn(reason)
            && Tamma.Core.Text.AccountRefusal.Classify(reason) != Tamma.Core.Text.AccountRefusalKind.None;
        // A refusal that came with a status RetryCheck retries is not retried on the same
        // account (as a used-up limit carries 402).
        // The provider's own status is kept (logged, and on the result) for diagnostics.
        int? originalHttpStatus = null;
        if (refused && httpStatus is null or 0 or 429 or (>= 500 and <= 599))
        {
            originalHttpStatus = httpStatus;
            httpStatus = AgentRunFailureCodes.AccountRefusedHttpStatus;
        }
        var handover = changed && attempt is { ReachedOutside: false }
            && (failureCode == AgentRunFailureCodes.QuotaExhausted || httpStatus == 404 || refused)
            ? attempt.Record(failureCode == AgentRunFailureCodes.QuotaExhausted
                ? "its provider's usage limit was used up"
                : refused
                    ? "its provider refused the account"
                    : "its model was not available")
            : null;
        var held = changed && handover is null;
        _logger.LogWarning(
            "Managed run failed: failureCode={FailureCode}, httpStatus={HttpStatus}, originalHttpStatus={OriginalHttpStatus}, "
            + "provider={Provider}, role={Role}, correlationId={CorrelationId}, tenantId={TenantId}",
            failureCode, httpStatus, originalHttpStatus, ctx.Provider, ctx.Role, ctx.CorrelationId, ctx.TenantId);

        var result = new AgentRunResult
        {
            AgentId = ctx.AgentId,
            Version = ctx.Version,
            Provider = ctx.Provider ?? string.Empty,
            Model = ctx.Model ?? string.Empty,
            ModelRequested = ctx.ModelRequested,
            Role = ctx.Role,
            InputTokens = inTok,
            OutputTokens = outTok,
            CostUsd = 0m,
            PriceUsd = 0m,
            ToolLoopTokens = toolLoopTokens,
            ToolLoopTurns = turns,
            ToolLoopExhausted = exhausted,
            DurationMs = sw.ElapsedMilliseconds,
            Success = false,
            CorrelationId = ctx.CorrelationId,
            CredentialSource = ctx.CredentialSource,
            FailureCode = failureCode,
            FailureReason = reason,
            HttpStatusCode = httpStatus,
            OriginalHttpStatusCode = originalHttpStatus,
            // Story 39-9 — additive; set only on the CONTENT_VALIDATION_FAILED path.
            ContentValid = contentValid,
            RepairTurns = repairTurns,
            RepairHistory = repairHistory,
            ContentViolations = contentViolations,
            NoFailover = held,
            ChangedTools = changed ? changedTools!.ToArray() : Array.Empty<string>(),
            Handover = handover,
        };

        if (handover is not null)
        {
            await EmitAsync(AgentRunEventTypes.FailoverHandedOver, ctx, failureCode, ct, JsonSerializer.Serialize(new
            {
                failureCode,
                changedTools = result.ChangedTools,
                changedFiles = attempt!.ChangedFiles,
                steps = attempt.Steps.Count,
                reason = "Only the workspace was changed before the provider ran out, so the next "
                    + "provider carries on from a record of the steps.",
            })).ConfigureAwait(false);
        }

        // Port of tamma-desktop #598: a failure after a tool that may change something is
        // not run again anywhere; the event says why.
        if (held)
        {
            await EmitAsync(AgentRunEventTypes.FailoverHeld, ctx, failureCode, ct, JsonSerializer.Serialize(new
            {
                failureCode,
                changedTools = result.ChangedTools,
                reason = "A tool that may change something ran before the call failed, so the call "
                    + "is not run again on this or another provider; the result needs checking.",
            })).ConfigureAwait(false);
        }

        await EmitAsync(AgentRunEventTypes.Failed, ctx, failureCode, ct).ConfigureAwait(false);

        // Story 32-6 — action trail: the terminal AGENT.TASK.FAILED. Every run
        // (including gate/budget/credential denials) leaves a trail record.
        // Best-effort, non-blocking (the emitter swallows — AC7).
        await EmitTrailRunAsync(ctx, AgentRunStatus.Failed, result, turns, failureCode, ct)
            .ConfigureAwait(false);

        return result;
    }

    // -----------------------------------------------------------------------
    // Story 32-6 — action-trail emission (best-effort; the emitter never throws)
    // -----------------------------------------------------------------------

    /// <summary>Emit the terminal <c>AGENT.TASK.*</c> trail event for a completed
    /// run. No-op when the emitter is absent (unit-test ctor).</summary>
    private async Task EmitTrailRunAsync(
        RunContext ctx, AgentRunStatus status, AgentRunResult result, int iterations,
        string? failureCode, CancellationToken ct)
    {
        if (_trail is null)
        {
            return;
        }

        await _trail.RunCompletedAsync(
            ToTrailContext(ctx, iteration: 0),
            new AgentRunOutcome
            {
                Status = status,
                DurationMs = result.DurationMs,
                Iterations = iterations,
                InputTokens = result.InputTokens,
                OutputTokens = result.OutputTokens,
                CostUsd = result.CostUsd,
                FailureCode = failureCode,
            },
            ct).ConfigureAwait(false);
    }

    /// <summary>Emit one <c>AGENT.TOOL_CALL.*</c> trail event per tool call the
    /// loop made. The verbatim runner currently tracks a turn count only, so
    /// <c>loop.ToolCalls</c> is typically empty — this is forward-compatible with
    /// the per-call summary follow-on.</summary>
    private async Task EmitTrailToolCallsAsync(RunContext ctx, InlineToolLoopResult loop, CancellationToken ct)
    {
        if (_trail is null || loop.ToolCalls.Count == 0)
        {
            return;
        }

        foreach (var tc in loop.ToolCalls)
        {
            await _trail.ToolCallAsync(
                ToTrailContext(ctx, iteration: 0),
                new ToolCallRecord
                {
                    ToolName = tc.ToolName,
                    // Ref only — never the raw args/result (AC6). The loop summary
                    // carries no bodies; the tool-call id is a safe reference.
                    ArgsRef = tc.ToolCallId,
                    DurationMs = tc.DurationMs,
                    Success = tc.Success,
                },
                ct).ConfigureAwait(false);
        }
    }

    /// <summary>Project the mutable run identity carrier into the immutable
    /// trail context. <c>agentId</c>/<c>provider</c>/<c>model</c> default to
    /// empty when the run failed before they were resolved.
    /// <para><b>Sentinel:</b> a pre-resolution failure (unknown role / no enabled
    /// default / prompt-unresolved / gate-budget-credential denial evaluated before
    /// <c>ctx.AgentId</c> is set at resolve time) still emits a fully-tagged terminal
    /// <c>AGENT.TASK.FAILED</c> — but tagged <c>agentId = Guid.Empty</c>
    /// ("agent-unresolved"). The event is emitted deliberately so failures stay
    /// visible; per-agent attribution rollups (32-9 / 32-10) MUST EXCLUDE
    /// <c>Guid.Empty</c> — see <see cref="AgentTrailContext.AgentId"/>.</para></summary>
    private static AgentTrailContext ToTrailContext(RunContext ctx, int iteration) =>
        new()
        {
            TenantId = ctx.TenantId,
            // Guid.Empty = "agent-unresolved" sentinel (pre-resolution failure). Excluded
            // from per-agent rollups; documented on AgentTrailContext.AgentId.
            AgentId = ctx.AgentId ?? Guid.Empty,
            AgentVersion = ctx.Version,
            Role = ctx.Role,
            Provider = ctx.Provider ?? string.Empty,
            Model = ctx.Model ?? string.Empty,
            IssueId = ctx.IssueId,
            Iteration = iteration,
            CorrelationId = ctx.CorrelationId,
            CredentialSource = ctx.CredentialSource ?? "platform",
        };

    // -----------------------------------------------------------------------
    // events / usage (best-effort — never converts a returned run into a loss)
    // -----------------------------------------------------------------------

    private async Task EmitAsync(string type, RunContext ctx, string? failureCode, CancellationToken ct, string? dataJson = null)
    {
        try
        {
            var tagsObj = new Dictionary<string, object?>
            {
                ["agentId"] = ctx.AgentId?.ToString(),
                ["version"] = ctx.Version,
                ["provider"] = ctx.Provider,
                ["model"] = ctx.Model,
                ["role"] = ctx.Role,
                ["correlationId"] = ctx.CorrelationId,
                ["credentialSource"] = ctx.CredentialSource,
                ["tenantId"] = ctx.TenantId?.ToString(),
                // Run timing (Desktop #552): the step and role of every turn.
                ["action"] = ctx.Action,
                ["phase"] = ctx.Phase,
                ["stageId"] = ctx.StageId,
                ["stepId"] = ctx.StepId,
                ["workflow"] = ctx.Workflow,
            };
            if (failureCode is not null) tagsObj["failureCode"] = failureCode;

            // A finished turn records how long it took (the start event has no duration).
            var data = dataJson ?? (type == AgentRunEventTypes.Started
                ? "{}"
                : JsonSerializer.Serialize(new { durationMs = ctx.Clock.ElapsedMilliseconds }));

            await _events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = type,
                TenantId = ctx.TenantId,
                Tags = JsonSerializer.Serialize(tagsObj),
                Metadata = JsonSerializer.Serialize(new
                {
                    workflowVersion = "1.0.0",
                    eventSource = "system",
                }),
                Data = data,
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // AC8 / logging-requirements: an append failure is logged at ERROR,
            // NOT swallowed silently into losing the run — the run still returns.
            _logger.LogError(ex,
                "AGENT.RUN.* event append failed (type={Type}); the run result still returns. "
                + "correlationId={CorrelationId}, tenantId={TenantId}",
                type, ctx.CorrelationId, ctx.TenantId);
        }
    }

    // -----------------------------------------------------------------------
    // Story 39-9 — repair-ring DCB events (best-effort; D4). The runner returns
    // the per-turn history free of any event-store dependency; ManagedAgent — which
    // already owns IEventRepository and the best-effort EmitAsync posture — replays
    // it into LLM.VALIDATION.FAILED / LLM.REPAIR.SUCCEEDED / LLM.REPAIR.EXHAUSTED.
    // Tags carry issueId/documentType/role/action/repairTurn/correlationId/tenantId
    // so per-(role, action) × documentType rates are computable from events alone (AC7).
    // -----------------------------------------------------------------------

    private async Task EmitRepairEventsAsync(
        RunContext ctx, ManagedAgentRequest request, RepairRingPlan plan,
        InlineToolLoopResult loop, CancellationToken ct)
    {
        // One LLM.VALIDATION.FAILED per failed validation (including turn 0). Data
        // carries the redacted violation summaries (code + domain-phrased message).
        foreach (var record in loop.RepairHistory)
        {
            if (record.Valid)
            {
                continue;
            }

            var summaries = record.Violations
                .Select(v => new
                {
                    code = v.Code,
                    message = ToolOutputHelper.RedactSecrets(v.Message ?? string.Empty),
                })
                .ToArray();

            await EmitRepairEventAsync(
                RepairRingEventTypes.ValidationFailed, ctx, request, plan.DocumentTypeKey,
                repairTurn: record.Turn,
                data: new { violations = summaries },
                ct).ConfigureAwait(false);
        }

        // LLM.REPAIR.SUCCEEDED — the first repair turn (turn > 0) that validated.
        var succeeded = loop.RepairHistory.FirstOrDefault(r => r.Turn > 0 && r.Valid);
        if (succeeded is not null)
        {
            await EmitRepairEventAsync(
                RepairRingEventTypes.RepairSucceeded, ctx, request, plan.DocumentTypeKey,
                repairTurn: succeeded.Turn,
                data: new { turn = succeeded.Turn },
                ct).ConfigureAwait(false);
        }

        // LLM.REPAIR.EXHAUSTED — cap hit, still invalid, and repair was ENABLED (a
        // gate-off run never exhausts: it emits only LLM.VALIDATION.FAILED — AC9).
        if (loop.ContentValid == false && plan.RepairEnabled && loop.RepairTurns >= plan.MaxRepairTurns)
        {
            var finalViolationCount = loop.RepairHistory.Count > 0
                ? loop.RepairHistory[^1].Violations.Count
                : 0;

            await EmitRepairEventAsync(
                RepairRingEventTypes.RepairExhausted, ctx, request, plan.DocumentTypeKey,
                repairTurn: loop.RepairTurns,
                data: new { turnCount = loop.RepairTurns, finalViolationCount },
                ct).ConfigureAwait(false);
        }
    }

    private async Task EmitRepairEventAsync(
        string type, RunContext ctx, ManagedAgentRequest request, string documentType,
        int repairTurn, object data, CancellationToken ct)
    {
        try
        {
            var tagsObj = new
            {
                issueId = request.IssueId,
                documentType,
                role = ctx.Role,
                action = request.Action,
                repairTurn,
                stageId = ctx.StageId,
                stepId = ctx.StepId,
                workflow = ctx.Workflow,
                correlationId = ctx.CorrelationId,
                tenantId = ctx.TenantId?.ToString(),
            };

            await _events.AppendAsync(new DomainEvent
            {
                Id = Guid.NewGuid(),
                Type = type,
                TenantId = ctx.TenantId,
                Tags = JsonSerializer.Serialize(tagsObj),
                Metadata = JsonSerializer.Serialize(new
                {
                    workflowVersion = "1.0.0",
                    eventSource = "system",
                }),
                Data = JsonSerializer.Serialize(data),
                CreatedAt = DateTime.UtcNow,
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // Best-effort (D4): an append failure is logged at ERROR, never swallowed
            // into losing the run — the run result still returns.
            _logger.LogError(ex,
                "LLM.* repair event append failed (type={Type}); the run result still returns. "
                + "correlationId={CorrelationId}, tenantId={TenantId}",
                type, ctx.CorrelationId, ctx.TenantId);
        }
    }

    private async Task EmitUsageAsync(AgentRunResult run, Guid? tenantId, CancellationToken ct)
    {
        try
        {
            await _usage.EmitAsync(new UsageRecord
            {
                TenantId = tenantId,
                AgentId = run.AgentId,
                Provider = run.Provider,
                Model = run.Model,
                Role = run.Role,
                InputTokens = run.InputTokens,
                OutputTokens = run.OutputTokens,
                ProviderCostUsd = run.CostUsd,
                PriceUsd = run.PriceUsd,
                CredentialSource = run.CredentialSource,
                CorrelationId = run.CorrelationId,
            }, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex,
                "Usage emission failed; the run result still returns. correlationId={CorrelationId}",
                run.CorrelationId);
        }
    }

    // -----------------------------------------------------------------------
    // Story 32-23 — run-stream tap (side-effect only; never touches the run)
    // -----------------------------------------------------------------------

    /// <summary>Publish the terminal <c>final</c> frame to the run-stream bus so a
    /// human tap sees the run close. Pure side-effect: fire-and-forget, key-free,
    /// and wrapped log-and-swallow so a streaming failure can NEVER fault or alter
    /// the buffered run (AC5/AC6). No-op when the bus is absent (older ctors) — and
    /// the bus itself is a no-op when there are zero subscribers.</summary>
    private async Task PublishFinalFrameAsync(Guid? tenantId, string correlationId, AgentRunResult result)
    {
        if (tenantId is not Guid tid || tid == Guid.Empty || _runStreamBus is null || string.IsNullOrEmpty(correlationId))
        {
            return;
        }

        try
        {
            // Key-free turn summary (AC4/AC9): no prompt body, no key, no tool bodies.
            var payload = new
            {
                success = result.Success,
                totalTurns = result.ToolLoopTurns,
                totalTokens = result.InputTokens + result.OutputTokens,
                exhausted = result.ToolLoopExhausted,
                durationMs = result.DurationMs,
            };
            var frame = new Tamma.Api.Services.Streaming.RunStreamFrame(
                Tamma.Api.Services.Streaming.RunStreamFrameType.Final, correlationId, 0, payload);
            await _runStreamBus.PublishAsync(new Tamma.Api.Services.Streaming.RunStreamTopic(tid, correlationId), frame, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            // The bus is contracted never to throw; this is a bug guard. Logged at
            // ERROR per the story's logging requirements, NEVER propagated to the run.
            _logger.LogError(ex,
                "run-stream `final` publish threw despite the swallow guard; the run result still returns. "
                + "correlationId={CorrelationId}", correlationId);
        }
    }

    // -----------------------------------------------------------------------
    // pure helpers
    // -----------------------------------------------------------------------

    /// <summary>
    /// Finding I-3 — sanitize one INPUT prompt before the provider call (the same
    /// <c>SanitizeInput</c> the legacy <c>CallLlmInlineActivity.SanitizePrompts</c>
    /// ran: injection detection + null-byte removal; the text is otherwise kept
    /// byte-exact because prompts carry code, diffs and logs). When the
    /// sanitizer is absent (null) the raw text passes through, matching the
    /// legacy `if (_sanitizer == null) return raw;`. Detected injection patterns
    /// are logged at WARN with a COUNT only (never the prompt body — it may carry
    /// secrets), mirroring the legacy log.
    /// </summary>
    private string SanitizeInputPrompt(string? raw, string field, RunContext ctx)
    {
        if (_sanitizer is null || string.IsNullOrEmpty(raw))
        {
            return raw ?? string.Empty;
        }

        var result = _sanitizer.SanitizeInput(raw);
        if (result.Warnings.Count > 0)
        {
            _logger.LogWarning(
                "Injection pattern detected in {Field} for managed run; patterns matched: {Count}, "
                + "provider={Provider}, role={Role}, correlationId={CorrelationId}, tenantId={TenantId}",
                field, result.Warnings.Count, ctx.Provider, ctx.Role, ctx.CorrelationId, ctx.TenantId);
        }

        return result.Result;
    }

    /// <summary>Finding I-1 — the provider this call runs against: the explicit
    /// <see cref="ManagedAgentRequest.Provider"/> override (the workflow's
    /// per-iteration provider) when set, else the role-resolved provider.</summary>
    private static string ResolveProvider(ManagedAgentRequest request, ResolvedAgentConfig resolved)
        => !string.IsNullOrWhiteSpace(request.Provider) ? request.Provider!.Trim() : resolved.Provider;

    /// <summary>
    /// Finding I-1 — pick the model for <paramref name="chosenProvider"/>:
    /// an explicit <see cref="ManagedAgentRequest.Model"/> wins; else the resolved
    /// model IF the chosen provider is the role-resolved provider (i.e. no
    /// override, or the override matches); else the chosen provider's OWN default
    /// model (reusing the runner's legacy <c>LoadProviderConfig</c>/
    /// <c>GetDefaultModel</c>) — never a model that belongs to a different
    /// provider. When the runner has no default for the provider it falls back to
    /// the resolved model rather than an empty string.
    /// </summary>
    private string ResolveModel(ManagedAgentRequest request, ResolvedAgentConfig resolved, string chosenProvider)
    {
        if (!string.IsNullOrWhiteSpace(request.Model))
        {
            return request.Model!;
        }

        var providerMatchesResolved = string.Equals(
            chosenProvider, resolved.Provider, StringComparison.OrdinalIgnoreCase);
        if (providerMatchesResolved)
        {
            return resolved.Model;
        }

        // Override provider differs from the role-resolved one — the resolved model
        // is a model for a DIFFERENT provider, so use the override provider's own
        // default (legacy GetDefaultModel). Guard against an empty default.
        // Story 46-1 (AC3) — pass the request's tenant context so a per-tenant
        // model override (provider_settings) wins over the platform/config/
        // descriptor defaults for this tenant's runs.
        var providerDefault = _runner.GetDefaultModel(chosenProvider, request.TenantId);
        return string.IsNullOrWhiteSpace(providerDefault) ? resolved.Model : providerDefault;
    }

    /// <summary>True when <see cref="ResolveModel"/> fell back to the role's model because the
    /// chosen provider has no model of its own.</summary>
    private bool IsBorrowedModel(ManagedAgentRequest request, ResolvedAgentConfig resolved, string chosenProvider)
        => string.IsNullOrWhiteSpace(request.Model)
           && !string.Equals(chosenProvider, resolved.Provider, StringComparison.OrdinalIgnoreCase)
           && string.IsNullOrWhiteSpace(_runner.GetDefaultModel(chosenProvider, request.TenantId));

    /// <summary>
    /// Port of Desktop #540: the person's choice stands. A model the call asked for, the one
    /// the tenant set for this provider, or the one the tenant's own agent config names (when
    /// this call runs on that agent's provider), is never refused for being weak or too small.
    /// </summary>
    private bool IsNamedModel(ManagedAgentRequest request, ResolvedAgentConfig resolved, string provider, string? model)
    {
        if (!string.IsNullOrWhiteSpace(request.Model)) return true;
        if (string.IsNullOrWhiteSpace(model)) return false;
        if (resolved.Source.StartsWith("tenant-", StringComparison.OrdinalIgnoreCase)
            && string.Equals(provider, resolved.Provider, StringComparison.OrdinalIgnoreCase)
            && string.Equals(model, resolved.Model, StringComparison.OrdinalIgnoreCase))
            return true;
        if (_providerSettings is null) return false;
        try
        {
            return string.Equals(_providerSettings.TryGetModel(provider, request.TenantId), model,
                StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Provider settings unreadable for {Provider}; the model counts as not named", provider);
            return false;
        }
    }

    /// <summary>
    /// Build the tools one tools-on call offers, and the registry its tool calls run against
    /// (<see cref="AgentToolSet"/>). Each offered tool carries its executor's description and
    /// JSON Schema: a tool offered with no schema gives the model no signature to call against,
    /// on every provider dialect.
    ///
    /// <para>The request's tool list, else the agent's, is mapped by
    /// <see cref="ToolExecutionNames"/>: <c>Read</c> runs as the tenant's read-only
    /// <c>git_read</c>. Host-local tools (the API host's files, shell, git, tests) are refused for
    /// any tenant's agent and whenever no safe workspace is configured
    /// (<see cref="HostToolAccess"/>). A name nothing can run keeps a bare entry and is logged.</para>
    /// </summary>
    private AgentToolSet BuildToolSet(ManagedAgentRequest request, ResolvedAgentConfig resolved)
    {
        var names = request.Tools is { Count: > 0 } ? request.Tools : resolved.Tools;
        var set = AgentToolSet.Build(
            names ?? Array.Empty<string>(),
            request.TenantId,
            request.CorrelationId,
            request.IssueId,
            request.Repository,
            _toolRegistry,
            _repoRead,
            _workspaceRoot,
            HostToolAccess.CurrentAppDirectories());

        if (set.Unbacked.Count > 0)
        {
            _logger.LogWarning(
                "Agent names {UnbackedCount} tool(s) nothing in the API can run: {UnbackedTools}. "
                + "correlationId={CorrelationId}",
                set.Unbacked.Count, string.Join(", ", set.Unbacked), request.CorrelationId);
        }
        return set;
    }

    /// <summary>Record each refused tool, loudly: an error log and an
    /// <see cref="AgentRunEventTypes.ToolRefused"/> event.</summary>
    private async Task EmitToolRefusalsAsync(RunContext ctx, AgentToolSet set, CancellationToken ct)
    {
        foreach (var refused in set.Refused)
        {
            _logger.LogError(
                "Refused tool '{Tool}' (runs as '{RunsAs}' on the API host): {Reason}. "
                + "role={Role}, agentId={AgentId}, correlationId={CorrelationId}, tenantId={TenantId}",
                refused.Name, refused.RunsAs, refused.Reason, ctx.Role, ctx.AgentId, ctx.CorrelationId, ctx.TenantId);
            await EmitAsync(AgentRunEventTypes.ToolRefused, ctx, failureCode: null, ct,
                JsonSerializer.Serialize(new { tool = refused.Name, runsAs = refused.RunsAs, reason = refused.Reason }))
                .ConfigureAwait(false);
        }
    }

    /// <summary>Mutable carrier for the identity stamped as composition advances
    /// — so a failure at any step still produces a fully-tagged terminal event.</summary>
    private sealed class RunContext
    {
        public Guid? TenantId { get; init; }
        public required string Role { get; init; }
        public required string CorrelationId { get; init; }
        public string? IssueId { get; init; }
        public string? ModelRequested { get; init; }
        // Run timing (Desktop #552): where in the run this turn is, and how long it took.
        public string? Action { get; init; }
        public string? Phase { get; init; }
        public string? StageId { get; init; }
        public string? StepId { get; init; }
        public string? Workflow { get; init; }
        public Stopwatch Clock { get; } = Stopwatch.StartNew();
        public string? Provider { get; set; }
        public string? Model { get; set; }
        public Guid? AgentId { get; set; }
        public int Version { get; set; }
        public string? CredentialSource { get; set; }
    }
}
