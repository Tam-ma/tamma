using System.Collections.Concurrent;
using System.Text.Json;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall.Models;
using Tamma.Api.Endpoints;
using Tamma.Api.Services.Access;
using Tamma.Api.Services.Agents;
using Tamma.Api.Services.Chat;
using Tamma.Api.Services.Documents;
using Tamma.Api.Services.Orchestrator.Tools;
using Tamma.Api.Services.PromptStore;
using Tamma.Api.Services.StatusAnswer;
using Tamma.Core;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Core.Documents.Policy;
using Tamma.Core.Documents.Types;
using Tamma.Core.StatusAnswer;
using Tamma.Data.Entities;
using Tamma.Data.Repositories;

namespace Tamma.Api.Services.Orchestrator;

/// <summary>
/// Story 39-17 (AC1 / AC3 / AC4 / AC5 / AC7 / D9–D13) — one long-running
/// Orchestrator Agent instance bound to a SINGLE tenant (or the sole user's
/// personal tenant in single-user mode).
///
/// <para><b>Routing discipline (AC3 / D11):</b> there is NO <c>if (autonomy &gt;= X)</c>
/// branch anywhere in this class. The server-resolved rules and autonomy level ride
/// in the prompt context; the agent either decides itself (wrapped by
/// <see cref="AcceptanceGuardrails.Clamp"/> and delivered via Story 39-8's
/// idempotent <see cref="DocumentDecisionSubmissionService"/> on channel
/// <c>orchestrator</c>) or assigns to a role (validated by Story 39-20's
/// <see cref="ITaskAssignmentService"/>; unknown role / empty audience refused
/// and re-routed).</para>
///
/// <para><b>Per-user chat attenuation (AC4 / D12):</b> user chat turns execute
/// in isolated per-user conversation histories with a freshly constructed
/// <see cref="OrchestratorToolContext"/> carrying <c>ActingUserId = userId</c>
/// so tools carry X's authorization and user Y never sees user X's transcript.</para>
/// </summary>
public sealed class OrchestratorAgentInstance
{
    private const int MaxAssignmentRerouteAttempts = 2;

    /// <summary>The Orchestrator's role in the prompt store.</summary>
    internal const string PromptRole = "orchestrator";

    /// <summary>The stored prompt that answers a document acceptance request.</summary>
    internal const string DecideAcceptance = "decide-acceptance";

    /// <summary>The stored prompt that settles a raised escalation or hands it to a person.</summary>
    internal const string DecideEscalation = "decide-escalation";

    private readonly Guid _tenantId;
    private readonly Guid? _ownerUserId;
    private readonly IOrchestratorInbox _inbox;
    private readonly IOrchestratorTurnRunner _turnRunner;
    private readonly IOrchestratorConfigService _configService;
    private readonly OrchestratorToolDependencies _toolDeps;
    private readonly DocumentDecisionSubmissionService _decisionSubmission;
    /// <summary>What the session keeps of an acceptance request, in the closed data blocks the prompts use.</summary>
    private const string RequestRecord = "[request]\n{{request}}\n[/request]\n[review_facts]\n{{reviewFacts}}\n[/review_facts]";

    /// <summary>What the session keeps of an escalation, in the same closed data blocks.</summary>
    private const string EscalationRecord = "[escalation]\n{{escalationId}} {{issueId}} {{outcome}}\n[/escalation]\n[lineage]\n{{lineage}}\n[/lineage]";

    private readonly EscalationDispositionService _escalationDisposition;
    private readonly ITaskAssignmentService _taskAssignment;
    private readonly IEventRepository _events;
    private readonly IStoredPromptReader _prompts;
    private readonly TimeProvider _timeProvider;
    private readonly ILogger<OrchestratorAgentInstance> _logger;
    private readonly Func<Guid, AgentConversationMessage, CancellationToken, Task>? _sendToUser;
    private readonly IStatusAnswerService? _statusAnswer;

    private readonly SemaphoreSlim _turnLock = new(1, 1);
    private readonly SemaphoreSlim _acceptanceLock = new(1, 1);
    private readonly object _spendGate = new();
    private string? _modelKey;
    private OrchestratorHandoff? _handoff;
    private int _handoffVersion;
    private readonly ConcurrentDictionary<Guid, int> _chatHandoffVersion = new();

    /// <summary>What each person could read when their chat session started.</summary>
    private readonly Dictionary<Guid, string> _chatAccess = new();
    private int _busyTurns;
    private readonly ConcurrentDictionary<Guid, List<ConversationMessage>> _userChatSessions = new();
    private DateOnly _spendDayUtc;
    private decimal _dailySpendUsd;
    private DateTimeOffset _lastActivityUtc;
    private bool _started;

    public Guid TenantId => _tenantId;
    public OrchestratorSession Session { get; }
    /// <summary>Now while a turn runs (a long acceptance turn is not idle), else the last activity.</summary>
    public DateTimeOffset LastActivityUtc => Volatile.Read(ref _busyTurns) > 0 ? _timeProvider.GetUtcNow() : _lastActivityUtc;
    public decimal DailySpendUsd => _dailySpendUsd;

    public OrchestratorAgentInstance(
        Guid tenantId,
        Guid? ownerUserId,
        IOrchestratorInbox inbox,
        IOrchestratorTurnRunner turnRunner,
        IOrchestratorConfigService configService,
        OrchestratorToolDependencies toolDeps,
        DocumentDecisionSubmissionService decisionSubmission,
        EscalationDispositionService escalationDisposition,
        ITaskAssignmentService taskAssignment,
        IEventRepository events,
        IStoredPromptReader prompts,
        ILogger<OrchestratorAgentInstance> logger,
        TimeProvider? timeProvider = null,
        Func<Guid, AgentConversationMessage, CancellationToken, Task>? sendToUser = null,
        IStatusAnswerService? statusAnswer = null)
    {
        if (tenantId == Guid.Empty)
            throw new ArgumentException("TenantId is required for an OrchestratorAgentInstance.", nameof(tenantId));

        _tenantId = tenantId;
        _ownerUserId = ownerUserId;
        _inbox = inbox ?? throw new ArgumentNullException(nameof(inbox));
        _turnRunner = turnRunner ?? throw new ArgumentNullException(nameof(turnRunner));
        _configService = configService ?? throw new ArgumentNullException(nameof(configService));
        _toolDeps = toolDeps ?? throw new ArgumentNullException(nameof(toolDeps));
        _decisionSubmission = decisionSubmission ?? throw new ArgumentNullException(nameof(decisionSubmission));
        _escalationDisposition = escalationDisposition ?? throw new ArgumentNullException(nameof(escalationDisposition));
        _taskAssignment = taskAssignment ?? throw new ArgumentNullException(nameof(taskAssignment));
        _events = events ?? throw new ArgumentNullException(nameof(events));
        _prompts = prompts ?? throw new ArgumentNullException(nameof(prompts));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sendToUser = sendToUser;
        _statusAnswer = statusAnswer;

        Session = new OrchestratorSession(tenantId);
        var now = _timeProvider.GetUtcNow();
        _lastActivityUtc = now;
        _spendDayUtc = DateOnly.FromDateTime(now.UtcDateTime);
    }

    /// <summary>
    /// Start or re-hydrate this instance's bootstrap context from the tenant's
    /// DCB stream (D9), emitting <see cref="OrchestratorEvents.SessionRehydrated"/>
    /// if prior stream history existed or <see cref="OrchestratorEvents.SessionStarted"/>
    /// on a fresh start.
    /// </summary>
    public async Task StartOrRehydrateAsync(CancellationToken ct = default)
    {
        if (_started) return;
        var hadHistory = await Session.RehydrateFromStreamAsync(_events, maxEvents: 40, ct).ConfigureAwait(false);
        _started = true;
        TouchActivity();
        // The model the tenant's Orchestrator last ran on, so a model change made while this instance
        // was evicted or the app restarted is still handed over on the first turn.
        _modelKey = await LastModelKeyAsync().ConfigureAwait(false);

        await EmitSessionEventBestEffortAsync(
            hadHistory ? OrchestratorEvents.SessionRehydrated : OrchestratorEvents.SessionStarted,
            new Dictionary<string, object?>
            {
                ["rehydrated"] = hadHistory,
                ["bootstrapChars"] = Session.BootstrapContext?.Length ?? 0,
                ["modelKey"] = _modelKey,
            }).ConfigureAwait(false);
    }

    /// <summary>
    /// Long-running consumption loop over <see cref="IOrchestratorInbox.SubscribeAsync"/>.
    /// Idle = awaiting the async enumerable with ZERO LLM calls / token burn (AC1).
    /// Acknowledges each item ONLY after durable handling succeeds so a crash mid-request
    /// causes clean redelivery on restart.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        await StartOrRehydrateAsync(ct).ConfigureAwait(false);

        // Item 1 (Orchestrator audit): acceptance turns run on one worker beside the loop, in arrival
        // order, so escalations and questions are not queued behind a long acceptance turn. RunAsync
        // returns only after the worker stops, so the caller never disposes services under a running turn.
        var acceptances = Channel.CreateUnbounded<(Guid ItemId, AcceptanceRequest Request)>(
            new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        var worker = Task.Run(() => RunAcceptanceWorkerAsync(acceptances.Reader, ct), CancellationToken.None);
        try
        {
            await ConsumeInboxAsync(acceptances.Writer, ct).ConfigureAwait(false);
        }
        finally
        {
            acceptances.Writer.TryComplete();
            await worker.ConfigureAwait(false);
        }
    }

    private async Task ConsumeInboxAsync(ChannelWriter<(Guid ItemId, AcceptanceRequest Request)> acceptances, CancellationToken ct)
    {
        await foreach (var item in _inbox.SubscribeAsync(_tenantId, ct).ConfigureAwait(false))
        {
            if (item.TenantId != _tenantId)
            {
                _logger.LogError(
                    "Cross-tenant inbox item rejected: instance tenant={InstanceTenant}, item tenant={ItemTenant}, itemId={ItemId}",
                    _tenantId, item.TenantId, item.ItemId);
                continue;
            }

            if (item.Message is AcceptanceRequested accepted)
            {
                acceptances.TryWrite((item.ItemId, accepted.Request));
                continue;
            }

            try
            {
                switch (item.Message)
                {
                    case EscalationRaised esc:
                        var decided = await HandleEscalationAsync(esc, item.ItemId, ct).ConfigureAwait(false);
                        // An escalation a person closed first was not decided here.
                        await _inbox.FinishDecisionAsync(_tenantId, item.ItemId,
                            applied: decided.DispositionOutcome is null or EscalationDispositionOutcome.Resolved, ct).ConfigureAwait(false);
                        continue;
                    case AgentQuestionAsked question:
                        await HandleAgentQuestionAsync(question, ct).ConfigureAwait(false);
                        break;
                    case ProviderProblem problem:
                        await HandleProviderProblemAsync(problem, ct).ConfigureAwait(false);
                        break;
                    case AgentConversationMessage conv when item.ActingUserId is { } uid:
                        await HandleConversationAsync(uid, conv, allowWriteVerbs: false, recorder: null, ct).ConfigureAwait(false);
                        break;
                    default:
                        _logger.LogDebug(
                            "Orchestrator instance for tenant {TenantId} ignoring unsupported inbox kind {Kind}",
                            _tenantId, item.Message.GetType().Name);
                        break;
                }

                await _inbox.AckAsync(_tenantId, item.ItemId, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.LogError(ex,
                    "Orchestrator failed processing inbox item {ItemId} for tenant {TenantId}; it stays unacked and is delivered again later.",
                    item.ItemId, _tenantId);
                _inbox.RetryLater(_tenantId, item.ItemId);
            }
        }
    }

    private async Task RunAcceptanceWorkerAsync(ChannelReader<(Guid ItemId, AcceptanceRequest Request)> acceptances, CancellationToken ct)
    {
        try
        {
            await foreach (var (itemId, request) in acceptances.ReadAllAsync(ct).ConfigureAwait(false))
            {
                Interlocked.Increment(ref _busyTurns);
                try
                {
                    var decided = await HandleAcceptanceRequestAsync(request, itemId, ct).ConfigureAwait(false);
                    await _inbox.FinishDecisionAsync(_tenantId, itemId, applied: !decided.AlreadyAnswered, ct).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    return; // Shutting down: this item and the queued ones stay unacked for redelivery.
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex,
                        "Orchestrator failed processing acceptance item {ItemId} for tenant {TenantId}; it stays unacked and is delivered again later.",
                        itemId, _tenantId);
                    _inbox.RetryLater(_tenantId, itemId);
                }
                finally
                {
                    Interlocked.Decrement(ref _busyTurns);
                    TouchActivity();
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Shutting down while waiting for the next acceptance.
        }
    }

    public Task<OrchestratorAcceptanceResult> HandleAcceptanceRequestAsync(AcceptanceRequest request, CancellationToken ct = default) =>
        HandleAcceptanceRequestAsync(request, Guid.Empty, ct);

    /// <summary>
    /// Story 39-17 (AC3 / D11) — single routing &amp; acceptance decision handler.
    /// Pre-gates deterministically, then runs one audited turn, clamps any
    /// self-decision through <see cref="AcceptanceGuardrails.Clamp"/>, and lands
    /// either on 39-8's idempotent resume surface (channel <c>orchestrator</c>)
    /// or on 39-20's server-validated <see cref="ITaskAssignmentService"/>.
    /// </summary>
    /// <param name="requestId">The id of the request's row. The decision is saved on it before it takes effect, and the
    /// decision's events name it. Empty: nothing is saved.</param>
    public async Task<OrchestratorAcceptanceResult> HandleAcceptanceRequestAsync(
        AcceptanceRequest request,
        Guid requestId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        // Item 1 (Orchestrator audit): an acceptance turn runs off the inbox loop and holds only the
        // acceptance lock while the model works, so escalations and questions are not queued behind it.
        // The session is read (and handed off) and written back under the turn lock, briefly.
        await _acceptanceLock.WaitAsync(ct).ConfigureAwait(false);
        // What the session keeps of this turn. The turn's own list is no source for it: the tool loop may shorten that.
        List<ConversationMessage>? kept = null;
        try
        {
            TouchActivity();
            // An earlier attempt stopped after its decision took effect: that one stands, with its own reason.
            if (await EarlierDecisionAsync(requestId, Tamma.Activities.Documents.ApprovalEvents.Provided, ct).ConfigureAwait(false) is { } earlier)
                return new OrchestratorAcceptanceResult(
                    earlier == AssignToRole ? AssignToRole : "decide-self", Decision: null, AssignedRole: null, AlreadyAnswered: false,
                    PreGated: false, Clamped: false, ReasoningSummary: "Decided in an earlier attempt.");

            var docType = DocumentTypeKeyExtensions.TryParse(request.Document.Type, out var parsedType)
                ? parsedType
                : DocumentTypeKey.Review;
            var reviewFacts = ExtractReviewFacts(request.Review);
            // The person-required verdict: the type's rule over the body, else the resolved rules'
            // AcceptorRequirement.Human (acceptor_requirement_human). Either one means no LLM turn.
            var humanRequirement = HumanAcceptance.ForAcceptance(docType, request.Document.Payload, request.Rules.Rules);
            var gateCtx = new AcceptanceGateContext(
                docType,
                request.Document.ProducedBy?.Action,
                reviewFacts,
                request.RoundsUsed,
                request.Rules.Rules,
                ApprovalChannel.Orchestrator)
            {
                HumanRequirement = humanRequirement,
            };

            // 1. Deterministic pre-gate BEFORE any LLM call (AC3 / AC7).
            if (AcceptanceGuardrails.TryPreGate(gateCtx, out var preGateEsc))
            {
                var preResume = await SubmitDecisionAsync(
                    request, requestId, preGateEsc, preGateEsc.Detail, ct).ConfigureAwait(false);
                if (preResume == Landed.Now)
                {
                    await EmitDecisionMadeAsync(
                        kind: "acceptance",
                        routing: "decide-self",
                        decisionKind: "escalate",
                        reason: preGateEsc.Reason.ToWire(),
                        rulesVersion: request.Rules.Version,
                        decisionSessionId: request.DecisionSessionId,
                        issueId: request.IssueId,
                        correlationId: request.DecisionSessionId.ToString("D"),
                        assignedRole: null,
                        preGated: true,
                        clamped: false, requestId: requestId).ConfigureAwait(false);
                }

                return new OrchestratorAcceptanceResult(
                    Routing: "decide-self",
                    Decision: preGateEsc,
                    AssignedRole: null,
                    AlreadyAnswered: preResume == Landed.Elsewhere,
                    PreGated: true,
                    Clamped: false,
                    ReasoningSummary: preGateEsc.Detail);
            }

            // 1b. Only a person may accept this document (the type's rule holds, or its body
            // could not be read for it): hand it to a person without asking the model, whatever
            // the autonomy dial says. The clamp below refuses an orchestrator Accept as well.
            if (humanRequirement.Required)
            {
                return await HandOffToPersonAsync(request, requestId, docType, humanRequirement, ct).ConfigureAwait(false);
            }

            // 2. Load tenant config & enforce daily spend cap.
            var config = (await ResolveConfigAsync(ct).ConfigureAwait(false)).Config;

            if (IsDailySpendExhausted(config))
            {
                var spendEsc = new AcceptanceDecision.Escalate(
                    AcceptanceEscalationReason.AcceptorJudgment,
                    $"Orchestrator daily spend cap (${config.MaxUsdPerDay:F2}) reached; escalating for human decision.");
                var spendResume = await SubmitDecisionAsync(
                    request, requestId, spendEsc, spendEsc.Detail, ct).ConfigureAwait(false);
                if (spendResume == Landed.Now)
                {
                    await EmitDecisionMadeAsync(
                        "acceptance", "decide-self", "escalate", OrchestratorDecisionReasons.SpendCapReached,
                        request.Rules.Version, request.DecisionSessionId, request.IssueId,
                        request.DecisionSessionId.ToString("D"), null, false, false, requestId: requestId).ConfigureAwait(false);
                }
                return new OrchestratorAcceptanceResult(
                    "decide-self", spendEsc, null, spendResume == Landed.Elsewhere, false, false, spendEsc.Detail);
            }

            // 3. Build principal-bound audited tool registry for this decision turn.
            var correlationId = request.DecisionSessionId.ToString("D");
            var toolCtx = new OrchestratorToolContext(
                TenantId: _tenantId,
                UserId: _ownerUserId,
                ActingUserId: null,
                DecisionSessionId: request.DecisionSessionId,
                CorrelationId: correlationId,
                IssueId: request.IssueId,
                AllowWriteVerbs: true);
            var registry = OrchestratorToolCatalog.Build(toolCtx, _toolDeps);
            var tools = OrchestratorToolCatalog.ToResolvedTools(registry);

            // 4. The stored prompt with this request's values (the rules and the autonomy level ride in it;
            //    NO host-side `if (autonomy >= X)` branch). When it cannot be resolved nothing is decided:
            //    the error leaves the inbox item unacked and the request open.
            var values = AcceptanceValues(request, reviewFacts);
            StoredPromptCall prompt;
            List<ConversationMessage> turnMessages;
            await _turnLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                // Read again under the turn lock, as the other turns do: a model changed while this
                // acceptance waited is handed over once, and this turn runs on the current model.
                config = (await ResolveConfigAsync(ct).ConfigureAwait(false)).Config;
                await HandOffIfModelChangedAsync(config, ct).ConfigureAwait(false);
                Session.CompactIfNeeded(config.MaxSessionTokens, config.CompactAfterTurns);
                prompt = await _prompts.RenderAsync(_tenantId, PromptRole, DecideAcceptance, values).ConfigureAwait(false);
                turnMessages = Session.Snapshot().ToList();
            }
            finally
            {
                _turnLock.Release();
            }
            OrchestratorSession.UseSystemPrompt(turnMessages, prompt.SystemPrompt);
            turnMessages.Add(new ConversationMessage { Role = "user", Content = prompt.UserPrompt });
            // The session keeps what was asked, not this turn's instructions: a later turn must not
            // follow the text of a prompt that has changed since.
            var requestRecord = new ConversationMessage
            {
                Role = "user",
                Content = PromptStoreService.Render(RequestRecord, values).Rendered,
            };

            var turnResult = await RunDecisionTurnAsync(
                config, turnMessages, registry, tools, correlationId, ct).ConfigureAwait(false);
            kept = [requestRecord, .. turnResult.NewMessages];

            var outcome = turnResult.Success
                ? OrchestratorOutcomeParser.ParseAcceptanceOutcome(turnResult.ResponseText)
                : new OrchestratorTurnOutcome.DecideSelf(
                    new AcceptanceDecision.Escalate(
                        AcceptanceEscalationReason.AcceptorJudgment,
                        OrchestratorTurnFailure.Text(turnResult.ErrorCode)),
                    OrchestratorTurnFailure.Text(turnResult.ErrorCode)) { Reason = OrchestratorDecisionReasons.TurnFailed };

            // 5. Handle role assignment with bounded server-validated re-routing.
            var rerouteAttempt = 0;
            while (outcome is OrchestratorTurnOutcome.AssignToRole assign)
            {
                var taskRef = new TaskRef(
                    _tenantId,
                    InitiatorUserId: _ownerUserId,
                    RepoKey: RepositoryNames.Scope(request.Repository, request.IssueId).First,
                    IssueId: request.IssueId,
                    DocumentId: request.Document.Id,
                    DecisionReference: IdOf(requestId));

                if (!await SaveDecisionAsync(requestId, AssignToRole, assign.ReasoningSummary, ct).ConfigureAwait(false))
                    return new OrchestratorAcceptanceResult(AssignToRole, null, null, AlreadyAnswered: true, false, false, assign.ReasoningSummary);

                var assignResult = await _taskAssignment.AssignAsync(
                    _tenantId,
                    taskRef,
                    assign.RoleWire,
                    assign.Basis.ToWire(),
                    autonomyContextRef: $"autonomy={request.Rules.Rules.AutonomyLevel};rulesV={request.Rules.Version}",
                    ct).ConfigureAwait(false);

                if (assignResult.IsAccepted)
                {
                    await EmitDecisionMadeAsync(
                        kind: "acceptance",
                        routing: "assign-to-role",
                        decisionKind: null,
                        reason: assign.Reason,
                        rulesVersion: request.Rules.Version,
                        decisionSessionId: request.DecisionSessionId,
                        issueId: request.IssueId,
                        correlationId: correlationId,
                        assignedRole: assignResult.RoleWire,
                        preGated: false,
                        clamped: false, requestId: requestId).ConfigureAwait(false);

                    return new OrchestratorAcceptanceResult(
                        Routing: "assign-to-role",
                        Decision: null,
                        AssignedRole: assignResult.RoleWire,
                        AlreadyAnswered: false,
                        PreGated: false,
                        Clamped: false,
                        ReasoningSummary: assign.ReasoningSummary,
                        AssignedAudienceCount: assignResult.Audience.Count);
                }

                // Server refused the assignment (unknown role or empty audience) → re-route!
                rerouteAttempt++;
                if (rerouteAttempt > MaxAssignmentRerouteAttempts)
                {
                    var fallbackEsc = new AcceptanceDecision.Escalate(
                        AcceptanceEscalationReason.AcceptorJudgment,
                        $"Role assignment refused after {MaxAssignmentRerouteAttempts} attempts: {assignResult.RefusalReason}");
                    outcome = new OrchestratorTurnOutcome.DecideSelf(fallbackEsc, fallbackEsc.Detail) { Reason = OrchestratorDecisionReasons.AssignmentRefused };
                    break;
                }

                var refusal = new ConversationMessage { Role = "user", Content =
                    $"SERVER ASSIGNMENT REFUSED ({assignResult.Outcome}): {assignResult.RefusalReason}" };
                turnMessages.Add(refusal);
                kept.Add(refusal);
                // When this turn has to be tried again, so is the whole request: the session keeps nothing of it.
                var soFar = kept;
                kept = null;
                var retryTurn = await RunDecisionTurnAsync(
                    config, turnMessages, registry, tools, correlationId, ct).ConfigureAwait(false);
                kept = soFar;
                kept.AddRange(retryTurn.NewMessages);
                outcome = retryTurn.Success
                    ? OrchestratorOutcomeParser.ParseAcceptanceOutcome(retryTurn.ResponseText)
                    : new OrchestratorTurnOutcome.DecideSelf(
                        new AcceptanceDecision.Escalate(
                            AcceptanceEscalationReason.AcceptorJudgment,
                            OrchestratorTurnFailure.Text(retryTurn.ErrorCode)),
                        OrchestratorTurnFailure.Text(retryTurn.ErrorCode)) { Reason = OrchestratorDecisionReasons.TurnFailed };
            }

            // 6. Self-decision path: ALWAYS clamp via AcceptanceGuardrails BEFORE resume (AC3 / AC7).
            var decideSelf = outcome as OrchestratorTurnOutcome.DecideSelf
                ?? new OrchestratorTurnOutcome.DecideSelf(
                    new AcceptanceDecision.Escalate(
                        AcceptanceEscalationReason.AcceptorJudgment,
                        "Unexpected non-acceptance turn outcome; failing closed to escalate."),
                    "Unexpected turn outcome.") { Reason = OrchestratorDecisionReasons.ReplyRefused };

            var clampedDecision = AcceptanceGuardrails.Clamp(decideSelf.Decision, gateCtx);
            var wasClamped = !ReferenceEquals(clampedDecision, decideSelf.Decision);

            var resume = await SubmitDecisionAsync(
                request, requestId, clampedDecision, decideSelf.ReasoningSummary, ct).ConfigureAwait(false);

            // Idempotency on restart redelivery: if the gate is already answered (GateNotFound),
            // do NOT emit a duplicate decision event — ack and drop cleanly (AC1 / AC7).
            if (resume == Landed.Now)
            {
                await EmitDecisionMadeAsync(
                    kind: "acceptance",
                    routing: "decide-self",
                    decisionKind: DecisionKindWire(clampedDecision),
                    reason: decideSelf.Reason,
                    rulesVersion: request.Rules.Version,
                    decisionSessionId: request.DecisionSessionId,
                    issueId: request.IssueId,
                    correlationId: correlationId,
                    assignedRole: null,
                    preGated: false,
                    clamped: wasClamped, requestId: requestId).ConfigureAwait(false);
            }

            return new OrchestratorAcceptanceResult(
                Routing: "decide-self",
                Decision: clampedDecision,
                AssignedRole: null,
                AlreadyAnswered: resume == Landed.Elsewhere,
                PreGated: false,
                Clamped: wasClamped,
                ReasoningSummary: decideSelf.ReasoningSummary);
        }
        finally
        {
            if (kept is not null) await KeepAcceptanceTurnAsync(kept).ConfigureAwait(false);
            _acceptanceLock.Release();
        }
    }

    /// <summary>Writes an acceptance turn's messages back to the session, under the turn lock.</summary>
    private async Task KeepAcceptanceTurnAsync(List<ConversationMessage> turnMessages)
    {
        await _turnLock.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            Session.AppendTurnMessages(turnMessages);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    public Task<OrchestratorEscalationResult> HandleEscalationAsync(EscalationRaised escalation, CancellationToken ct = default) =>
        HandleEscalationAsync(escalation, Guid.Empty, ct);

    /// <summary>
    /// Story 39-17 (AC4) — consume a 39-8 <see cref="EscalationRaised"/> delivery
    /// and either disposition it (<c>ESCALATION.RESOLVED</c>) or assign it to an
    /// eligible role via <see cref="ITaskAssignmentService"/>.
    /// </summary>
    /// <param name="requestId">As for an acceptance: the id of the escalation's row.</param>
    public async Task<OrchestratorEscalationResult> HandleEscalationAsync(
        EscalationRaised escalation,
        Guid requestId,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(escalation);
        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TouchActivity();
            if (await EarlierDecisionAsync(requestId, Tamma.Activities.Documents.ApprovalEvents.EscalationResolved, ct).ConfigureAwait(false) is { } earlier)
                return new OrchestratorEscalationResult(
                    earlier == AssignToRole ? AssignToRole : "disposition",
                    earlier == AssignToRole ? null : EscalationDispositionOutcome.Resolved, null, "Decided in an earlier attempt.");

            var config = (await ResolveConfigAsync(ct).ConfigureAwait(false)).Config;
            await HandOffIfModelChangedAsync(config, ct).ConfigureAwait(false);
            Session.UseSystemPrompt(await SystemPromptAsync().ConfigureAwait(false));
            var correlationId = EscalationDispositionService.TranscriptOf(escalation.EscalationId);

            var toolCtx = new OrchestratorToolContext(
                TenantId: _tenantId,
                UserId: _ownerUserId,
                ActingUserId: null,
                DecisionSessionId: null,
                CorrelationId: correlationId,
                IssueId: escalation.IssueId,
                AllowWriteVerbs: true);
            var registry = OrchestratorToolCatalog.Build(toolCtx, _toolDeps);
            var tools = OrchestratorToolCatalog.ToResolvedTools(registry);

            // The stored prompt with this escalation's values. When it cannot be resolved nothing is decided:
            // the error leaves the inbox item unacked.
            var values = new Dictionary<string, string>
            {
                ["escalationId"] = escalation.EscalationId,
                ["issueId"] = escalation.IssueId ?? "",
                ["outcome"] = escalation.Outcome,
                ["lineage"] = escalation.LineageJson ?? "",
            };
            var prompt = await _prompts.RenderAsync(_tenantId, PromptRole, DecideEscalation, values).ConfigureAwait(false);
            Session.CompactIfNeeded(config.MaxSessionTokens, config.CompactAfterTurns);
            var turnMessages = Session.Snapshot().ToList();
            OrchestratorSession.UseSystemPrompt(turnMessages, prompt.SystemPrompt);
            turnMessages.Add(new ConversationMessage { Role = "user", Content = prompt.UserPrompt });

            var turn = await RunDecisionTurnAsync(
                config, turnMessages, registry, tools, correlationId, ct).ConfigureAwait(false);
            // As for an acceptance: the session keeps what was asked, not this turn's instructions.
            Session.AppendTurnMessages(
            [
                new ConversationMessage { Role = "user", Content = PromptStoreService.Render(EscalationRecord, values).Rendered },
                .. turn.NewMessages,
            ]);
            var parsed = turn.Success
                ? OrchestratorOutcomeParser.ParseEscalationOutcome(turn.ResponseText)
                : OrchestratorOutcomeParser.RefuseEscalation("the turn failed", OrchestratorDecisionReasons.TurnFailed);

            if (parsed is OrchestratorTurnOutcome.DispositionEscalation disp)
            {
                var kind = disp.Disposition.ToWire();
                var outcome = EscalationDispositionOutcome.AlreadyResolved;
                if (await SaveDecisionAsync(requestId, kind, disp.ReasoningSummary, ct).ConfigureAwait(false))
                {
                    outcome = (await _escalationDisposition.DispositionAsync(
                        _tenantId,
                        escalation.EscalationId,
                        disp.Disposition,
                        disp.Note,
                        ApprovalChannels.OrchestratorPrincipalType,
                        ApprovalChannel.Orchestrator,
                        requestId).ConfigureAwait(false)).Outcome;
                }

                // As for an acceptance: a decision that did not take effect here has no event.
                if (outcome == EscalationDispositionOutcome.Resolved)
                {
                    await EmitDecisionMadeAsync(
                        kind: "escalation",
                        routing: "disposition",
                        decisionKind: kind,
                        reason: disp.Reason,
                        rulesVersion: null,
                        decisionSessionId: null,
                        issueId: escalation.IssueId,
                        correlationId: correlationId,
                        assignedRole: null,
                        preGated: false,
                        clamped: false,
                        requestId: requestId).ConfigureAwait(false);
                }

                return new OrchestratorEscalationResult(
                    Routing: "disposition",
                    DispositionOutcome: outcome,
                    AssignedRole: null,
                    ReasoningSummary: disp.ReasoningSummary);
            }

            var roleAssign = (OrchestratorTurnOutcome.AssignToRole)parsed;
            if (roleAssign.RefusedReply is { } refused)
                _logger.LogWarning("The orchestrator's reply to escalation {EscalationId} of tenant {TenantId} was refused: {Reason}",
                    escalation.EscalationId, _tenantId, refused);
            var taskRef = new TaskRef(_tenantId, _ownerUserId, RepositoryNames.InIssue(escalation.IssueId), escalation.IssueId,
                DecisionReference: IdOf(requestId));
            if (!await SaveDecisionAsync(requestId, AssignToRole, roleAssign.ReasoningSummary, ct).ConfigureAwait(false))
                return new OrchestratorEscalationResult(AssignToRole, null, null, roleAssign.ReasoningSummary);
            var assignRes = await _taskAssignment.AssignAsync(
                _tenantId, taskRef, roleAssign.RoleWire, roleAssign.Basis.ToWire(), escalation.RulesReference, ct)
                .ConfigureAwait(false);
            if (!assignRes.IsAccepted && roleAssign.RoleWire != OrchestratorOutcomeParser.DefaultPersonRole)
                assignRes = await _taskAssignment.AssignAsync(_tenantId, taskRef, OrchestratorOutcomeParser.DefaultPersonRole,
                    roleAssign.Basis.ToWire(), escalation.RulesReference, ct).ConfigureAwait(false);
            // Nobody has it: not handled, so the item is not acknowledged and comes again.
            if (!assignRes.IsAccepted)
                throw new TammaError("ORCHESTRATOR.ESCALATION.UNASSIGNED", $"No one could take escalation {escalation.EscalationId}: {assignRes.RefusalReason}",
                    retryable: true, severity: TammaErrorSeverity.High);

            await EmitDecisionMadeAsync(
                kind: "escalation",
                routing: "assign-to-role",
                decisionKind: null,
                reason: roleAssign.Reason,
                rulesVersion: null,
                decisionSessionId: null,
                issueId: escalation.IssueId,
                correlationId: correlationId,
                assignedRole: assignRes.RoleWire,
                preGated: false,
                clamped: false,
                refusedReply: roleAssign.RefusedReply, requestId: requestId).ConfigureAwait(false);

            return new OrchestratorEscalationResult(
                Routing: "assign-to-role",
                DispositionOutcome: null,
                AssignedRole: assignRes.RoleWire,
                ReasoningSummary: roleAssign.ReasoningSummary);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    /// <summary>
    /// Story 39-17 (AC4 / AC5 / D12) — serve a user↔orchestrator chat turn with
    /// strict per-user tool attenuation and isolated per-user conversation state.
    /// User Y's session never sees user X's transcript; every tool invocation
    /// carries user X's <c>ActingUserId</c> tag and permission scope.
    /// </summary>
    public async Task<AgentConversationMessage> HandleConversationAsync(
        Guid userId,
        AgentConversationMessage message,
        bool allowWriteVerbs = false,
        IChatTranscriptRecorder? recorder = null,
        CancellationToken ct = default)
    {
        if (userId == Guid.Empty)
            throw new ArgumentException("userId is required for conversation handling.", nameof(userId));
        ArgumentNullException.ThrowIfNull(message);

        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TouchActivity();
            if (recorder is not null)
                await recorder.RecordReceivedAsync(_tenantId, userId, message, ct).ConfigureAwait(false);

            var correlationId = $"chat:{message.ConversationId:D}";

            // Story D15-26 flow-selection rule: any status-shaped question MUST route to `status-answer`
            // (live sources read in this turn), never a direct reply from cached session memory.
            if (_statusAnswer is not null && StatusAnswerFlowSelector.IsStatusQuestion(message.Text))
            {
                string statusText;
                string? statusIssueId = null;
                try
                {
                    var statusRequest = new StatusAnswerRequest(
                        TenantId: _tenantId,
                        ActingUserId: userId,
                        ConversationId: message.ConversationId,
                        Question: message.Text);
                    var statusResult = await _statusAnswer.AnswerAsync(statusRequest, ct).ConfigureAwait(false);
                    statusText = statusResult.Answer.RenderedReply;
                    statusIssueId = statusResult.Classification.IssueId;

                    // The caller sends this reply after we return: save the run's audit events
                    // alongside it instead of holding the reply for them. RecordAsync never throws.
                    _ = _statusAnswer.RecordAsync(statusRequest, statusResult, CancellationToken.None);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogError("status-answer failed for tenant {TenantId}: {Error}", _tenantId, ex.GetType().Name);
                    statusText = StatusAnswerService.FailedReplyFor(message.Text);
                }

                var statusReply = new AgentConversationMessage(
                    message.ConversationId,
                    userId,
                    Direction: "agent->user",
                    Text: statusText);

                if (recorder is not null)
                    await recorder.RecordSentAsync(_tenantId, userId, statusReply, ct).ConfigureAwait(false);

                await EmitDecisionMadeAsync(
                    kind: "chat",
                    routing: StatusAnswerPolicy.WorkflowDefinitionId,
                    decisionKind: StatusAnswerPolicy.WorkflowDefinitionId,
                    reason: OrchestratorDecisionReasons.StatusAnswer,
                    rulesVersion: null,
                    decisionSessionId: null,
                    issueId: statusIssueId,
                    correlationId: correlationId,
                    assignedRole: null,
                    preGated: true,
                    clamped: false,
                    actingUserId: userId).ConfigureAwait(false);

                return statusReply;
            }

            var config = (await ResolveConfigAsync(ct).ConfigureAwait(false)).Config;
            await HandOffIfModelChangedAsync(config, ct).ConfigureAwait(false);

            // Per-user attenuated tool context: tools enforce user X's 39-20 scope & write flag.
            var toolCtx = new OrchestratorToolContext(
                TenantId: _tenantId,
                UserId: _ownerUserId,
                ActingUserId: userId,
                DecisionSessionId: null,
                CorrelationId: correlationId,
                AllowWriteVerbs: allowWriteVerbs);
            var registry = OrchestratorToolCatalog.Build(toolCtx, _toolDeps);
            var tools = OrchestratorToolCatalog.ToResolvedTools(registry);

            // Isolated per-user conversation transcript (never shared with another user's session).
            // A new chat starts with the recent events (and any handoff) this person may read. When what
            // they may read has changed, it starts again: the old one holds what they read before.
            await ForgetChatIfAccessChangedAsync(userId, ct).ConfigureAwait(false);
            if (!_userChatSessions.TryGetValue(userId, out var userMessages))
                _userChatSessions[userId] = userMessages = await NewUserChatAsync(userId, ct).ConfigureAwait(false);
            await ApplyChatHandoffAsync(userId, userMessages, ct).ConfigureAwait(false);
            // The open questions ride on this turn only: the transcript keeps the person's own
            // words, so an answered question, and the agents' text, never stay in the chat.
            var openQuestions = await OpenAgentQuestionsNoteAsync(userId, ct).ConfigureAwait(false);
            var userMessage = new ConversationMessage
            {
                Role = "user",
                Content = openQuestions is null ? message.Text : $"{openQuestions}\n\nThe person's message:\n{message.Text}",
            };
            userMessages.Add(userMessage);

            OrchestratorTurnResult turn;
            try
            {
                OrchestratorSession.UseSystemPrompt(userMessages, await SystemPromptAsync().ConfigureAwait(false));
                turn = await RunTurnAndTrackSpendAsync(
                    config, userMessages, registry, tools, correlationId, ct).ConfigureAwait(false);
            }
            catch (TammaError ex) when (ex.Code.StartsWith("PROMPT.", StringComparison.Ordinal))
            {
                // Without its system prompt the model is not asked. The person gets the same reply as for any failed turn.
                _logger.LogError("No system prompt for the Orchestrator chat of tenant {TenantId}: {Code}", _tenantId, ex.Code);
                turn = new OrchestratorTurnResult(false, string.Empty, 0, 0, 0m, ex.Code, "the Orchestrator's prompt could not be read");
            }
            finally
            {
                if (openQuestions is not null)
                {
                    for (var i = userMessages.Count - 1; i >= 0; i--)
                    {
                        if (!ReferenceEquals(userMessages[i], userMessage)) continue;
                        userMessages[i] = userMessage with { Content = message.Text };
                        break;
                    }
                }
            }

            var replyText = turn.Success
                ? turn.ResponseText.Trim()
                : OrchestratorTurnFailure.ChatText(turn.ErrorCode);
            if (!turn.Success)
                _logger.LogWarning("The Orchestrator's chat turn failed for tenant {TenantId}: {Code}", _tenantId, turn.ErrorCode);

            var reply = new AgentConversationMessage(
                message.ConversationId,
                userId,
                Direction: "agent->user",
                Text: replyText);

            if (recorder is not null)
                await recorder.RecordSentAsync(_tenantId, userId, reply, ct).ConfigureAwait(false);

            await EmitDecisionMadeAsync(
                kind: "chat",
                routing: "reply",
                decisionKind: "chat-reply",
                reason: turn.Success ? OrchestratorDecisionReasons.ChatReply : OrchestratorDecisionReasons.TurnFailed,
                rulesVersion: null,
                decisionSessionId: null,
                issueId: null,
                correlationId: correlationId,
                assignedRole: null,
                preGated: false,
                clamped: false,
                actingUserId: userId).ConfigureAwait(false);

            return reply;
        }
        finally
        {
            _turnLock.Release();
        }
    }

    /// <summary>The most open agent questions put in one chat turn's context.</summary>
    internal const int MaxOpenQuestionsInContext = 5;

    /// <summary>
    /// The runner agent's question for a person (port of tamma-desktop #578). Routed by rule,
    /// with no model call: an agent's question is the person's (<c>agent_question</c>). It goes
    /// to the main chat of each admin or owner who can see the repository, in one conversation
    /// per question and person. The person's answer comes back through
    /// <see cref="WorkflowControlTool"/> (<c>resume</c> with <c>agentRun</c>). Emits
    /// <see cref="OrchestratorEvents.DecisionMade"/> (kind <c>agent_question</c>, routing
    /// <c>person</c>, or <c>unrouted</c> when nobody can be asked; the task still waits, and the
    /// question can be answered through <c>POST /api/adl/agent-run/rerun</c>).
    /// </summary>
    public async Task HandleAgentQuestionAsync(AgentQuestionAsked question, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(question);
        // Under the turn lock, as every other turn: the audience reads share this agent's
        // database context with the chat turns.
        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await RouteAgentQuestionAsync(question, ct).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    private async Task RouteAgentQuestionAsync(AgentQuestionAsked question, CancellationToken ct)
    {
        TouchActivity();
        var issueId = question.IssueNumber > 0 ? question.IssueNumber.ToString(System.Globalization.CultureInfo.InvariantCulture) : null;
        IReadOnlyList<AudienceMember> people = Array.Empty<AudienceMember>();
        if (_toolDeps.AudienceResolver is { } audience)
            people = await AgentQuestionAudience.PeopleAsync(audience, _tenantId, question.Repository, issueId).ConfigureAwait(false);

        if (people.Count == 0 || _sendToUser is null)
        {
            _logger.LogError(
                "The agent's question for session {SessionId} in tenant {TenantId} has nobody to go to ({Count} people, chat {Chat}); the task still waits",
                question.SessionId, _tenantId, people.Count, _sendToUser is null ? "not wired" : "wired");
            await EmitDecisionMadeAsync("agent_question", "unrouted", "agent_question",
                "Nobody who can see the repository can be asked in the main chat.", null, null, issueId,
                question.SessionId, null, preGated: true, clamped: false).ConfigureAwait(false);
            return;
        }

        var text = AgentQuestionChatText(question);
        foreach (var person in people)
        {
            await _sendToUser(_tenantId, new AgentConversationMessage(
                AgentQuestionConversationId(_tenantId, question.Repository, question.BranchName, question.SessionId, person.UserId),
                person.UserId, "agent->user", text), ct)
                .ConfigureAwait(false);
        }
        await EmitDecisionMadeAsync("agent_question", "person", "agent_question",
            $"Asked {people.Count} person(s) in the main chat.", null, null, issueId,
            question.SessionId, assignedRole: Tamma.Api.Authorization.TenantRoleHierarchy.Admin, preGated: true, clamped: false).ConfigureAwait(false);
    }

    /// <summary>
    /// A provider problem or its end (port of tamma-desktop #630). Told by rule, with no model
    /// call, in the main chat of each admin and owner of the tenant (the people who can change
    /// providers), in one conversation per person for provider news. The text says what Tamma
    /// does about it. Emits <see cref="OrchestratorEvents.DecisionMade"/> (kind
    /// <c>provider_problem</c>, routing <c>person</c>, or <c>unrouted</c> when nobody can be told).
    /// </summary>
    public async Task HandleProviderProblemAsync(ProviderProblem problem, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(problem);
        await _turnLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            TouchActivity();
            IReadOnlyList<AudienceMember> people = Array.Empty<AudienceMember>();
            if (_toolDeps.AudienceResolver is { } audience)
                people = await audience.EligibleAudienceAsync(
                    new TaskRef(_tenantId, InitiatorUserId: null, RepoKey: null, IssueId: null),
                    Tamma.Api.Authorization.TenantRoleHierarchy.Admin).ConfigureAwait(false);

            var text = ProviderProblemChatText(problem);
            if (people.Count == 0 || _sendToUser is null)
            {
                _logger.LogWarning(
                    "Provider news for {Provider} in tenant {TenantId} has nobody to go to ({Count} people, chat {Chat})",
                    problem.Provider, _tenantId, people.Count, _sendToUser is null ? "not wired" : "wired");
                await EmitDecisionMadeAsync("provider_problem", "unrouted", problem.Problem,
                    text, null, null, null, $"provider:{problem.Provider}", null, preGated: true, clamped: false).ConfigureAwait(false);
                return;
            }

            foreach (var person in people)
            {
                await _sendToUser(_tenantId, new AgentConversationMessage(
                    ProviderNewsConversationId(_tenantId, person.UserId), person.UserId, "agent->user", text), ct)
                    .ConfigureAwait(false);
            }
            await EmitDecisionMadeAsync("provider_problem", "person", problem.Problem,
                text, null, null, null, $"provider:{problem.Provider}",
                assignedRole: Tamma.Api.Authorization.TenantRoleHierarchy.Admin, preGated: true, clamped: false).ConfigureAwait(false);
        }
        finally
        {
            _turnLock.Release();
        }
    }

    /// <summary>What the person reads in the main chat about a provider (tamma-desktop #630 wording).</summary>
    internal static string ProviderProblemChatText(ProviderProblem p)
    {
        var what = p.Problem switch
        {
            ProviderProblems.OutOfUsage => p.Until is null
                ? $"{p.Provider} is out of usage and gave no reset time"
                : $"{p.Provider} is out of usage{Until(p.Until)}",
            ProviderProblems.NeedsKey => $"{p.Provider} refused its key",
            ProviderProblems.NotResponding => $"{p.Provider} isn't responding",
            ProviderProblems.PaymentDue => $"{p.Provider} can't run: a payment is past due",
            ProviderProblems.SubscriptionUnusable => $"{p.Provider} can't use its subscription",
            ProviderProblems.Back => null,
            _ => $"{p.Provider} has a problem",
        };
        if (what is null) return $"{p.Provider} is back and ready again.";
        if (!string.IsNullOrWhiteSpace(p.Fallback)) return $"{what}; I'll use {p.Fallback} meanwhile.";
        if (p.Down is { Count: > 1 } down)
        {
            var lines = down.Select(d => $"- {d.Provider}: {DownWords(d)}");
            return "No provider can take work right now:\n" + string.Join("\n", lines)
                + "\nWork waits until one is back. You can fix or add a provider in Settings → Providers.";
        }
        return p.Problem switch
        {
            ProviderProblems.NeedsKey =>
                $"{what}, and no other provider in the chain is ready, so work waits until its key is renewed in Settings → Providers.",
            ProviderProblems.PaymentDue or ProviderProblems.SubscriptionUnusable =>
                $"{what}, and no other provider in the chain is ready, so work waits until its billing is fixed. You can add another provider in Settings → Providers.",
            _ =>
                $"{what}, and no other provider in the chain is ready, so work waits until it's back. You can add another provider in Settings → Providers.",
        };
    }

    private static string Until(DateTimeOffset? until) =>
        until is { } u ? $" until {u.UtcDateTime.ToString("ddd d MMM HH:mm", System.Globalization.CultureInfo.InvariantCulture)} UTC" : "";

    /// <summary>Why one provider can't take work, for the list of every provider.</summary>
    private static string DownWords(ProviderDown d) => d.Problem switch
    {
        ProviderProblems.OutOfUsage => d.Until is null ? "out of usage, no reset time given" : $"out of usage{Until(d.Until)}",
        ProviderProblems.NeedsKey => "key refused",
        ProviderProblems.NotResponding => $"not responding{Until(d.Until)}",
        ProviderProblems.PaymentDue => "payment past due",
        ProviderProblems.SubscriptionUnusable => "subscription can't be used",
        _ => "not available",
    };

    /// <summary>One conversation per person for provider news.</summary>
    internal static Guid ProviderNewsConversationId(Guid tenantId, Guid userId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"provider-news:{tenantId:D}:{userId:D}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>What the person reads in the main chat.</summary>
    internal static string AgentQuestionChatText(AgentQuestionAsked q)
    {
        var task = q.IssueNumber > 0 ? $"issue #{q.IssueNumber} in {q.Repository}" : q.Repository;
        return $"The agent working on {task} (branch {q.BranchName}) asks:\n\n{q.Question}\n\n"
            + "Reply here with your answer, or say stop to end the task. The task waits for you; its work so far is on the branch.";
    }

    /// <summary>
    /// One conversation per task and person: the same task's later questions join it. A session
    /// id names a task within one repository and branch only (<c>adl-{issue}-task-{n}</c>), so
    /// the key holds all three, as the engine's hold does.
    /// </summary>
    internal static Guid AgentQuestionConversationId(Guid tenantId, string repository, string branchName, string sessionId, Guid userId)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"agent-question:{tenantId:D}:{JsonSerializer.Serialize(new[] { repository, branchName, sessionId })}:{userId:D}"));
        return new Guid(hash.AsSpan(0, 16));
    }

    /// <summary>How many of the tenant's latest questions a chat turn looks through.</summary>
    internal const int OpenQuestionScan = 500;

    /// <summary>
    /// The agents' questions that wait for this person, read from the tenant's stream, for this
    /// chat turn's context; null when there are none. A question is open when its task's latest
    /// <c>AGENT_RUN.QUESTION.ASKED</c> (by repository, branch and session: a session id alone
    /// repeats across repositories) has no later <c>ANSWERED</c> or <c>ESCALATED</c> for that
    /// task (by sequence number) and its workflow has not ended. Only questions this person may
    /// answer are listed: an admin or owner who can see the repository. Read each turn, so an
    /// answer days later works after a restart or an idle eviction. The question text is the
    /// agent's, so it is one JSON string inside a fenced, marked block.
    /// </summary>
    internal async Task<string?> OpenAgentQuestionsNoteAsync(Guid userId, CancellationToken ct)
    {
        if (_toolDeps.AudienceResolver is not { } audience) return null;
        var asked = await _events.QueryAsync(_tenantId, Tamma.Activities.AgentDispatch.AgentQuestionEventTypes.Asked, null, OpenQuestionScan).ConfigureAwait(false);
        if (asked is not { Count: > 0 }) return null;

        var lines = new List<string>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        var mayAnswer = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var e in asked.OrderByDescending(e => e.SequenceNumber).ThenByDescending(e => e.CreatedAt))
        {
            ct.ThrowIfCancellationRequested();
            var session = Tag(e.Tags, "correlationId");
            var repo = Tag(e.Tags, "repository");
            var branch = Tag(e.Tags, "branchName");
            if (session is null || repo is null || branch is null) continue;
            if (!seen.Add(JsonSerializer.Serialize(new[] { repo, branch, session }))) continue;

            if (!mayAnswer.TryGetValue(repo, out var may))
                mayAnswer[repo] = may = await AgentQuestionAudience.CanAnswerAsync(audience, _tenantId, repo, userId).ConfigureAwait(false);
            if (!may) continue;
            if (!await IsStillOpenAsync(e, session, repo, branch, ct).ConfigureAwait(false)) continue;

            var text = DataString(e.Data, "question") ?? string.Empty;
            lines.Add($"- repository={JsonSerializer.Serialize(repo)} branchName={JsonSerializer.Serialize(branch)} sessionId={JsonSerializer.Serialize(session)} question={JsonSerializer.Serialize(Bounded(text, 2000))}");
            if (lines.Count >= MaxOpenQuestionsInContext) break;
        }
        if (lines.Count == 0) return null;
        // How to answer one is in the stored role system prompt.
        return "<agent_questions untrusted=\"true\">\n" + string.Join("\n", lines) + "\n</agent_questions>";
    }

    /// <summary>
    /// Whether the question <paramref name="asked"/> still waits: no later answer or escalation
    /// for its task, and its workflow (when the event names it) has not ended. A status that
    /// cannot be read in time counts as waiting.
    /// </summary>
    private async Task<bool> IsStillOpenAsync(DomainEvent asked, string session, string repo, string branch, CancellationToken ct)
    {
        IReadOnlyList<DomainEvent>? related = null;
        try
        {
            related = await _events.ListByCorrelationIdAsync(_tenantId, session).ConfigureAwait(false);
        }
        catch (NotSupportedException) { }
        foreach (var later in related ?? Array.Empty<DomainEvent>())
        {
            if (later.Type is not (Tamma.Activities.AgentDispatch.AgentQuestionEventTypes.Answered
                or Tamma.Activities.AgentDispatch.AgentQuestionEventTypes.Escalated)) continue;
            if (Tag(later.Tags, "repository") != repo || Tag(later.Tags, "branchName") != branch) continue;
            var isLater = later.SequenceNumber > 0 && asked.SequenceNumber > 0
                ? later.SequenceNumber > asked.SequenceNumber
                : later.CreatedAt >= asked.CreatedAt;
            if (isLater) return false;
        }

        if (DataString(asked.Data, "workflowInstanceId") is not { } instanceId) return true;
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(OrchestratorHandoff.StatusTimeout);
            var status = await _toolDeps.Elsa.GetWorkflowStatusAsync(instanceId).WaitAsync(timeout.Token).ConfigureAwait(false);
            return !OrchestratorHandoff.IsFinished(status?.Status);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return true;
        }
    }

    private static string? Tag(string? json, string name)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                   && !string.IsNullOrWhiteSpace(v.GetString())
                ? v.GetString()
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static string? DataString(string? json, string name) => Tag(json, name);

    /// <summary>Inspect one user's isolated chat transcript (for tests / diagnostics).</summary>
    internal IReadOnlyList<ConversationMessage> GetUserChatTranscriptSnapshot(Guid userId) =>
        _userChatSessions.TryGetValue(userId, out var list) ? list.ToList() : Array.Empty<ConversationMessage>();

    // ── helpers ──────────────────────────────────────────────────────────────

    private async Task<ResolvedOrchestratorConfig> ResolveConfigAsync(CancellationToken ct)
    {
        return await _configService.ResolveForTenantAsync(_tenantId, ct).ConfigureAwait(false);
    }

    private async Task<OrchestratorTurnResult> RunTurnAndTrackSpendAsync(
        OrchestratorAgentConfig config,
        List<ConversationMessage> messages,
        AuditedToolRegistry registry,
        IReadOnlyList<ResolvedTool> tools,
        string correlationId,
        CancellationToken ct)
    {
        var result = await _turnRunner.RunTurnAsync(new OrchestratorTurnRequest(
            TenantId: _tenantId,
            UserId: _ownerUserId,
            Config: config,
            Messages: messages,
            Registry: registry,
            Tools: tools,
            CorrelationId: correlationId), ct).ConfigureAwait(false);

        if (result.CostUsd > 0m)
        {
            lock (_spendGate)
            {
                RollSpendDayIfNeeded();
                _dailySpendUsd += result.CostUsd;
            }
        }

        // A blank answer is a failed turn, for a decision, a reply, the log and the event.
        return result.Success && string.IsNullOrWhiteSpace(result.ResponseText)
            ? result with { Success = false, ErrorCode = AgentRunFailureCodes.EmptyReply }
            : result;
    }

    /// <summary>A turn that has to decide. A failure that may pass is thrown, so nothing is decided and the inbox delivers the
    /// item again later: people are asked only when a decision needs them. A failure that lasts is returned.</summary>
    private async Task<OrchestratorTurnResult> RunDecisionTurnAsync(
        OrchestratorAgentConfig config,
        List<ConversationMessage> messages,
        AuditedToolRegistry registry,
        IReadOnlyList<ResolvedTool> tools,
        string correlationId,
        CancellationToken ct)
    {
        var turn = await RunTurnAndTrackSpendAsync(config, messages, registry, tools, correlationId, ct).ConfigureAwait(false);
        if (!turn.Success && OrchestratorTurnFailure.Passes(turn.ErrorCode))
            throw new TammaError(turn.ErrorCode!, "The Orchestrator's turn failed for a reason that may pass; nothing was decided.",
                retryable: true, severity: TammaErrorSeverity.Medium);
        return turn;
    }

    private bool IsDailySpendExhausted(OrchestratorAgentConfig config)
    {
        lock (_spendGate)
        {
            RollSpendDayIfNeeded();
            return _dailySpendUsd >= config.MaxUsdPerDay;
        }
    }

    /// <summary>The Orchestrator's own system prompt for this tenant, read again for every turn.</summary>
    private Task<string> SystemPromptAsync() => _prompts.RoleSystemAsync(_tenantId, PromptRole);

    /// <summary>
    /// Drops the person's model session when their repository access is not what it was when the session
    /// started, or can't be read. Their chat history on the page is its own record and stays.
    /// </summary>
    private async Task ForgetChatIfAccessChangedAsync(Guid userId, CancellationToken ct)
    {
        string? now = string.Empty;
        if (_toolDeps.RepoAccessEvaluator is { } evaluator)
        {
            try
            {
                now = (await evaluator.GetReadScopeAsync(userId, _tenantId, ct).ConfigureAwait(false))?.Fingerprint ?? string.Empty;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "A person's access in tenant {TenantId} could not be read; their chat starts again", _tenantId);
                now = null;
            }
        }
        if (now is not null && _chatAccess.TryGetValue(userId, out var before) && before == now) return;
        _userChatSessions.Remove(userId, out _);
        _chatHandoffVersion.Remove(userId, out _);
        if (now is null) _chatAccess.Remove(userId, out _);
        else _chatAccess[userId] = now;
    }

    private async Task<List<ConversationMessage>> NewUserChatAsync(Guid userId, CancellationToken ct)
    {
        // The first message is the system prompt's place; each turn fills it.
        var chat = new List<ConversationMessage> { new() { Role = "system", Content = string.Empty } };
        if (Session.BootstrapContext is null || _toolDeps.RepoAccessEvaluator is not { } evaluator) return chat;
        var access = new EventAccess(evaluator, _events);
        try
        {
            var recent = await OrchestratorSession.RecentEventsAsync((prefix, limit) => access.NewestReadableAsync(
                userId, _tenantId, new EventSearch(prefix, TypeIsPrefix: true), null, limit, ct)).ConfigureAwait(false);
            if (OrchestratorSession.RecentEventsMessage(recent) is { } message) chat.Add(message);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "The recent events of a chat in tenant {TenantId} could not be read; it starts without them", _tenantId);
        }
        return chat;
    }

    /// <summary>
    /// Gives a user's chat the latest handoff once, built for that user: only the runs and the assignments
    /// the user can read (the same checks the chat's tools make). No evaluator: none.
    /// </summary>
    private async Task ApplyChatHandoffAsync(Guid userId, List<ConversationMessage> chat, CancellationToken ct)
    {
        if (_handoff is not { } handoff || _chatHandoffVersion.TryGetValue(userId, out var seen) && seen == _handoffVersion)
            return;
        var access = _toolDeps.RepoAccessEvaluator;
        var runs = access is null ? null : new EventAccess(access, _events);
        var text = await handoff.ForChatAsync(async repo => access is not null
            && !string.IsNullOrEmpty(await access.GetEffectiveAccessLevelAsync(userId, _tenantId, null, repo, ct).ConfigureAwait(false)),
            async run => runs is not null && await runs.CanReadRunAsync(userId, _tenantId, run, ct).ConfigureAwait(false))
            .ConfigureAwait(false);
        OrchestratorSession.SetHandoff(chat, text);
        _chatHandoffVersion[userId] = _handoffVersion;
    }

    /// <summary>
    /// Item 3 (Orchestrator audit): when the configured provider or model differs from the one the last
    /// turn used (a config update, or the resolver falling back), the new model is handed the context,
    /// a fresh event snapshot and each open dispatched workflow and assignment with its initial task,
    /// before its turn. The session and every user chat get it. Nothing is restarted. Call under the turn lock.
    /// </summary>
    private async Task HandOffIfModelChangedAsync(OrchestratorAgentConfig config, CancellationToken ct)
    {
        var key = $"{config.Provider}/{config.Model}";
        var previous = _modelKey;
        if (previous is null || string.Equals(previous, key, StringComparison.OrdinalIgnoreCase))
        {
            _modelKey = key;
            return;
        }

        OrchestratorHandoff handoff;
        try
        {
            handoff = await OrchestratorHandoff.BuildAsync(
                _tenantId, Session.BootstrapContext, previous, key, _events, _toolDeps.Elsa,
                maxChars: Math.Max(2000, config.MaxSessionTokens * 4 / 3), _timeProvider.GetUtcNow(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            // The key is not moved on, so the next turn tries again.
            _logger.LogWarning(ex, "Orchestrator handoff from {From} to {To} could not be built for tenant {TenantId}", previous, key, _tenantId);
            await EmitSessionEventBestEffortAsync(OrchestratorEvents.SessionHandoffFailed, new Dictionary<string, object?>
            {
                ["fromModel"] = previous,
                ["toModel"] = key,
                ["error"] = ex.GetType().Name,
            }).ConfigureAwait(false);
            return;
        }

        _modelKey = key;
        _handoff = handoff;
        _handoffVersion++;
        Session.SetHandoff(handoff.Text);
        // Each user chat gets its own version of it on its next turn (ApplyChatHandoffAsync).

        await EmitSessionEventBestEffortAsync(OrchestratorEvents.SessionHandedOff, new Dictionary<string, object?>
        {
            ["fromModel"] = previous,
            ["toModel"] = key,
            ["openWorkflows"] = handoff.OpenWorkflows,
            ["openAssignments"] = handoff.OpenAssignments,
            ["userChats"] = _userChatSessions.Count,
            ["chars"] = handoff.Text.Length,
        }).ConfigureAwait(false);
    }

    /// <summary>
    /// The model of the newest session event that names one: <c>toModel</c> of a handoff, or
    /// <c>modelKey</c> of a start. Null when none does (the first turn then only records its model).
    /// </summary>
    private async Task<string?> LastModelKeyAsync()
    {
        try
        {
            var (rows, _) = await _events.QueryEventsAsync(
                _tenantId, type: "ORCHESTRATOR.SESSION.", typeIsPrefix: true, correlationId: null, actor: null,
                from: null, to: null, cursor: null, limit: 20, includeTotal: false).ConfigureAwait(false);
            foreach (var row in rows ?? Array.Empty<DomainEvent>())
            {
                if (row.Type == OrchestratorEvents.SessionHandoffFailed) continue;
                using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(row.Data) ? "{}" : row.Data);
                var name = row.Type == OrchestratorEvents.SessionHandedOff ? "toModel" : "modelKey";
                if (doc.RootElement.ValueKind == JsonValueKind.Object
                    && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String
                    && !string.IsNullOrWhiteSpace(v.GetString()))
                    return v.GetString();
            }
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or ArgumentException)
        {
            _logger.LogWarning(ex, "Orchestrator for tenant {TenantId} could not read its last model; the first turn records it", _tenantId);
        }
        return null;
    }

    private void RollSpendDayIfNeeded()
    {
        var today = DateOnly.FromDateTime(_timeProvider.GetUtcNow().UtcDateTime);
        if (today != _spendDayUtc)
        {
            _spendDayUtc = today;
            _dailySpendUsd = 0m;
        }
    }

    private void TouchActivity() => _lastActivityUtc = _timeProvider.GetUtcNow();

    // Review of #758 round 3 (finding 1): the answer names the round of the request it answers, so a
    // redelivered request from an earlier round cannot decide the round the gate is waiting on now.
    private async Task<Landed> SubmitDecisionAsync(
        AcceptanceRequest request,
        Guid requestId,
        AcceptanceDecision decision,
        string? reasoning,
        CancellationToken ct)
    {
        var kind = DecisionKindWire(decision);
        if (!await SaveDecisionAsync(requestId, kind, reasoning, ct).ConfigureAwait(false)) return Landed.Elsewhere;

        // The reasoning is not sent: it stays on the request's row.
        var result = await _decisionSubmission.ResumeAsync(
            request.DecisionSessionId,
            DocumentDecisionSubmissionService.SerializeDecision(decision),
            feedback: null,
            _tenantId,
            ApprovalChannels.OrchestratorPrincipalType,
            ApprovalChannel.Orchestrator,
            kind,
            request.RoundsUsed).ConfigureAwait(false);
        if (!result.GateNotFound) return Landed.Now;
        // The gate has its answer: from an earlier attempt that decided the same, or from someone else.
        return await TookEffectAsync(requestId, kind, Tamma.Activities.Documents.ApprovalEvents.Provided).ConfigureAwait(false)
            ? Landed.Earlier : Landed.Elsewhere;
    }

    /// <summary>Where a decision's request was answered: by this attempt, by an earlier one that decided the same, or by something else.</summary>
    private enum Landed { Now, Earlier, Elsewhere }

    /// <summary>The routing, and the saved kind, of a decision handed to people.</summary>
    private const string AssignToRole = "assign-to-role";

    /// <summary>How far back the event that applied a decision is looked for; as for an escalation's trigger.</summary>
    private const int AppliedScanLimit = 500;

    private static string? IdOf(Guid requestId) => requestId == Guid.Empty ? null : requestId.ToString("D");

    /// <summary>Saves the decision on its request before it takes effect. False: the request's decision already did, so this one is not applied.</summary>
    private async Task<bool> SaveDecisionAsync(Guid requestId, string kind, string? reasoning, CancellationToken ct)
    {
        if (requestId == Guid.Empty) return true;
        if (await _inbox.SaveDecisionAsync(_tenantId, requestId, kind, DecisionReason.ToSave(reasoning), ct).ConfigureAwait(false)) return true;
        _logger.LogWarning("Request {RequestId} of tenant {TenantId} is decided already (or gone); this decision is not applied.", requestId, _tenantId);
        return false;
    }

    /// <summary>The kind of the decision an earlier attempt saved, when it took effect; null when this attempt has to decide.</summary>
    private async Task<string?> EarlierDecisionAsync(Guid requestId, string appliedBy, CancellationToken ct) =>
        requestId != Guid.Empty
        && await _inbox.UnfinishedDecisionAsync(_tenantId, requestId, ct).ConfigureAwait(false) is { } kind
        && await TookEffectAsync(requestId, kind, appliedBy).ConfigureAwait(false) ? kind : null;

    /// <summary>Whether the event that applies such a decision names this request and this kind.</summary>
    private async Task<bool> TookEffectAsync(Guid requestId, string kind, string appliedBy)
    {
        if (IdOf(requestId) is not { } id) return false;
        var assigned = kind == AssignToRole;
        var applied = await _events.QueryAsync(_tenantId, assigned ? Tamma.Api.Services.Tasks.TaskEvents.Assigned : appliedBy, null, AppliedScanLimit)
            .ConfigureAwait(false);
        return (applied ?? []).Select(e => ChatHistoryProjection.ParseObject(e.Data)).Any(data =>
            Is(data, assigned ? "decisionReference" : "decisionId", id)
            && (assigned || Is(data, "decisionKind", kind) || Is(data, "disposition", kind)));

        static bool Is(Dictionary<string, JsonElement> data, string name, string value) =>
            data.TryGetValue(name, out var el) && el.ValueKind == JsonValueKind.String && el.GetString() == value;
    }

    /// <summary>
    /// The person-required path: record <c>DOCUMENT.ACCEPTANCE.HUMAN_REQUIRED</c>, then assign
    /// the decision to the rule's role. If no one can take it, escalate with
    /// <see cref="AcceptanceEscalationReason.HumanRequired"/>; never accept.
    /// </summary>
    private async Task<OrchestratorAcceptanceResult> HandOffToPersonAsync(
        AcceptanceRequest request, Guid requestId, DocumentTypeKey docType, HumanAcceptanceVerdict verdict, CancellationToken ct)
    {
        var correlationId = request.DecisionSessionId.ToString("D");
        // The rules name the expertise the decision needs, an agent role; the decision itself goes to people.
        var role = OrchestratorOutcomeParser.PersonRole(verdict.RoleWire);
        _logger.LogWarning(
            "Acceptance of {DocumentType} {DocumentId} needs a person ({Ids}); assigning to {Role}. tenant {TenantId}",
            docType.ToWire(), request.Document.Id, string.Join(", ", verdict.Ids), role, _tenantId);

        await _events.AppendAsync(new DomainEvent
        {
            Type = Tamma.Activities.Documents.DocumentEvents.AcceptanceHumanRequired,
            TenantId = _tenantId,
            Tags = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["tenantId"] = _tenantId.ToString("D"),
                ["correlationId"] = correlationId,
                ["decisionSessionId"] = correlationId,
                ["documentId"] = request.Document.Id.ToString(),
                ["issueId"] = request.IssueId,
            }),
            Metadata = """{"workflowVersion":"1.0.0","eventSource":"orchestrator-agent"}""",
            Data = JsonSerializer.Serialize(new Dictionary<string, object?>
            {
                ["reason"] = AcceptanceEscalationReason.HumanRequired.ToWire(),
                ["code"] = verdict.Code,
                ["detail"] = Bounded(verdict.Reason, 1024),
                ["ids"] = verdict.Ids,
                ["role"] = verdict.RoleWire ?? role,
                ["documentId"] = request.Document.Id.ToString(),
                ["documentType"] = docType.ToWire(),
                ["decisionSessionId"] = correlationId,
                ["autonomyLevel"] = request.Rules.Rules.AutonomyLevel,
            }),
        }).ConfigureAwait(false);

        if (!await SaveDecisionAsync(requestId, AssignToRole, verdict.Reason, ct).ConfigureAwait(false))
            return new OrchestratorAcceptanceResult(AssignToRole, null, null, AlreadyAnswered: true, true, false, verdict.Reason);

        var assignResult = await _taskAssignment.AssignAsync(
            _tenantId,
            new TaskRef(
                _tenantId,
                InitiatorUserId: _ownerUserId,
                RepoKey: RepositoryNames.Scope(request.Repository, request.IssueId).First,
                IssueId: request.IssueId,
                DocumentId: request.Document.Id,
                DecisionReference: IdOf(requestId)),
            role,
            AssignmentBasis.RepoAccess.ToWire(),
            autonomyContextRef: $"autonomy={request.Rules.Rules.AutonomyLevel};rulesV={request.Rules.Version};human-required",
            ct).ConfigureAwait(false);

        if (assignResult.IsAccepted)
        {
            await EmitDecisionMadeAsync(
                kind: "acceptance", routing: "assign-to-role", decisionKind: null,
                reason: AcceptanceEscalationReason.HumanRequired.ToWire(), rulesVersion: request.Rules.Version,
                decisionSessionId: request.DecisionSessionId, issueId: request.IssueId,
                correlationId: correlationId, assignedRole: assignResult.RoleWire,
                preGated: true, clamped: false, requestId: requestId).ConfigureAwait(false);
            return new OrchestratorAcceptanceResult(
                Routing: "assign-to-role", Decision: null, AssignedRole: assignResult.RoleWire,
                AlreadyAnswered: false, PreGated: true, Clamped: false,
                ReasoningSummary: verdict.Reason, AssignedAudienceCount: assignResult.Audience.Count);
        }

        var escalation = new AcceptanceDecision.Escalate(
            AcceptanceEscalationReason.HumanRequired,
            $"{verdict.Reason} No one in role '{role}' could take it: {assignResult.RefusalReason}");
        var resume = await SubmitDecisionAsync(
            request, requestId, escalation, escalation.Detail, ct).ConfigureAwait(false);
        if (resume == Landed.Now)
        {
            await EmitDecisionMadeAsync(
                kind: "acceptance", routing: "decide-self", decisionKind: "escalate",
                reason: AcceptanceEscalationReason.HumanRequired.ToWire(), rulesVersion: request.Rules.Version,
                decisionSessionId: request.DecisionSessionId, issueId: request.IssueId,
                correlationId: correlationId, assignedRole: null,
                preGated: true, clamped: false, requestId: requestId).ConfigureAwait(false);
        }
        return new OrchestratorAcceptanceResult(
            Routing: "decide-self", Decision: escalation, AssignedRole: null,
            AlreadyAnswered: resume == Landed.Elsewhere, PreGated: true, Clamped: false,
            ReasoningSummary: escalation.Detail);
    }

    private async Task EmitDecisionMadeAsync(
        string kind,
        string routing,
        string? decisionKind,
        string reason,
        int? rulesVersion,
        Guid? decisionSessionId,
        string? issueId,
        string correlationId,
        string? assignedRole,
        bool preGated,
        bool clamped,
        Guid? actingUserId = null,
        string? refusedReply = null,
        Guid requestId = default)
    {
        var tags = new Dictionary<string, object?>
        {
            ["tenantId"] = _tenantId.ToString("D"),
            ["correlationId"] = correlationId,
            ["kind"] = kind,
        };
        if (decisionSessionId is { } dsid && dsid != Guid.Empty) tags["decisionSessionId"] = dsid.ToString("D");
        if (!string.IsNullOrWhiteSpace(issueId)) tags["issueId"] = issueId;
        if (actingUserId is { } uid && uid != Guid.Empty) tags["userId"] = uid.ToString("D");
        // Whoever may read the repository may read the decision; a chat turn stays its person's.
        else if (RepositoryNames.InIssue(issueId) is { } repository) tags["repository"] = repository;

        var data = new Dictionary<string, object?>
        {
            ["kind"] = kind,
            ["routing"] = routing,
            ["decisionKind"] = decisionKind,
            ["assignedRole"] = assignedRole,
            // Codes only: the short reason is on the request's row, found by decisionId. What the model wrote is in the
            // turn's transcript, when the tenant keeps those.
            ["reason"] = reason,
            ["decisionId"] = IdOf(requestId),
            ["transcript"] = OrchestratorDecisionReasons.HasTranscript(reason) ? correlationId : null,
            ["rulesVersion"] = rulesVersion,
            ["preGated"] = preGated,
            ["clamped"] = clamped,
            ["channel"] = ApprovalChannel.Orchestrator.ToWire(),
        };
        if (refusedReply is not null) data["refusedReply"] = refusedReply;

        await _events.AppendAsync(new DomainEvent
        {
            Type = OrchestratorEvents.DecisionMade,
            TenantId = _tenantId,
            Tags = JsonSerializer.Serialize(tags),
            Metadata = """{"workflowVersion":"1.0.0","eventSource":"orchestrator-agent"}""",
            Data = JsonSerializer.Serialize(data),
        }).ConfigureAwait(false);
    }

    private async Task EmitSessionEventBestEffortAsync(string eventType, Dictionary<string, object?> data)
    {
        try
        {
            await _events.AppendAsync(new DomainEvent
            {
                Type = eventType,
                TenantId = _tenantId,
                Tags = JsonSerializer.Serialize(new Dictionary<string, object?>
                {
                    ["tenantId"] = _tenantId.ToString("D"),
                }),
                Metadata = """{"workflowVersion":"1.0.0","eventSource":"orchestrator-agent"}""",
                Data = JsonSerializer.Serialize(data),
            }).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Best-effort {EventType} emission failed for tenant {TenantId}", eventType, _tenantId);
        }
    }

    internal static ReviewFacts ExtractReviewFacts(DocumentEnvelope reviewEnvelope)
    {
        var decision = ReviewDecision.RequestChanges;
        var hasBlocking = false;

        try
        {
            var body = reviewEnvelope.Payload;
            if (body.ValueKind == JsonValueKind.Object)
            {
                if (body.TryGetProperty("decision", out var decEl) && decEl.ValueKind == JsonValueKind.String)
                {
                    var wire = decEl.GetString()?.Trim().ToLowerInvariant();
                    decision = wire switch
                    {
                        "approve" => ReviewDecision.Approve,
                        "needs-discussion" or "needs_discussion" => ReviewDecision.NeedsDiscussion,
                        _ => ReviewDecision.RequestChanges,
                    };
                }

                if (body.TryGetProperty("hasBlockingIssues", out var hbEl)
                    && hbEl.ValueKind is JsonValueKind.True or JsonValueKind.False)
                {
                    hasBlocking = hbEl.GetBoolean();
                }

                if (!hasBlocking && body.TryGetProperty("issues", out var issuesEl) && issuesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var item in issuesEl.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.Object
                            && item.TryGetProperty("severity", out var sevEl)
                            && sevEl.ValueKind == JsonValueKind.String)
                        {
                            var sev = sevEl.GetString()?.Trim().ToLowerInvariant();
                            if (sev is "critical" or "blocking")
                            {
                                hasBlocking = true;
                                break;
                            }
                        }
                    }
                }
            }
        }
        catch
        {
            // Fail closed: treat unreadable review as non-approved with blocking issues.
            return new ReviewFacts(ReviewDecision.RequestChanges, HasBlockingIssues: true);
        }

        return new ReviewFacts(decision, hasBlocking);
    }

    /// <summary>
    /// The values of the stored prompt. The lineage lists the documents without their bodies: the prompt has the model read
    /// those with its tools.
    /// </summary>
    private static Dictionary<string, string> AcceptanceValues(AcceptanceRequest req, ReviewFacts reviewFacts) => new()
    {
        ["request"] = JsonSerializer.Serialize(new
        {
            decisionSessionId = req.DecisionSessionId,
            issueId = req.IssueId,
            documentId = req.Document.Id,
            documentType = req.Document.Type,
            roundsUsed = req.RoundsUsed,
        }),
        ["reviewFacts"] = JsonSerializer.Serialize(new
        {
            reviewDocumentId = req.Review.Id,
            decision = reviewFacts.Decision.ToWire(),
            hasBlockingIssues = reviewFacts.HasBlockingIssues,
        }),
        ["lineage"] = JsonSerializer.Serialize(req.Lineage.Select(d => new
        {
            documentId = d.Id,
            type = d.Type,
            state = d.State.ToWire(),
            parentDocumentId = d.ParentDocumentId,
            supersedesDocumentId = d.SupersedesDocumentId,
            producedByRole = d.ProducedBy.Role,
            producedByAction = d.ProducedBy.Action,
            createdAt = d.CreatedAt,
        })),
        ["acceptanceRules"] = JsonSerializer.Serialize(req.Rules, AcceptanceRulesJson.Options),
        ["autonomyLevel"] = req.Rules.Rules.AutonomyLevel.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    private static string DecisionKindWire(AcceptanceDecision decision) => decision switch
    {
        AcceptanceDecision.Accept => "accept",
        AcceptanceDecision.RequestRevision => "request-revision",
        AcceptanceDecision.Reject => "reject",
        AcceptanceDecision.Escalate => "escalate",
        _ => "escalate",
    };

    private static string Bounded(string? text, int max) =>
        string.IsNullOrEmpty(text) ? string.Empty : (text.Length <= max ? text : text[..max]);
}

public sealed record OrchestratorAcceptanceResult(
    string Routing,
    AcceptanceDecision? Decision,
    string? AssignedRole,
    bool AlreadyAnswered,
    bool PreGated,
    bool Clamped,
    string ReasoningSummary,
    int AssignedAudienceCount = 0);

public sealed record OrchestratorEscalationResult(
    string Routing,
    EscalationDispositionOutcome? DispositionOutcome,
    string? AssignedRole,
    string ReasoningSummary);
