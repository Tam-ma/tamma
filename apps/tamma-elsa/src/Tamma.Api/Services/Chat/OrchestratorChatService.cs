using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using Tamma.Api.Services.Channels;
using Tamma.Api.Services.Orchestrator;
using Tamma.Api.Services.Status;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Core.Status;

namespace Tamma.Api.Services.Chat;

/// <summary>
/// Story 39-19 (AC1 / AC5 / AC6 / D4) — the SOLE chat coordinator &amp; transcript
/// recorder, replacing Story 39-18's <see cref="AgentOfflineChatRelay"/> in DI.
///
/// <para><b>Availability before recording (D4):</b> when the tenant's orchestrator
/// agent is offline (not running and <see cref="OrchestratorHostOptions.Enabled"/>
/// is <c>false</c>), <see cref="RelayUserMessageAsync"/> returns
/// <see cref="ChatRelayResult.Offline"/> without recording any <c>CHAT.*</c> event
/// and without touching the user channel — offline chat fails loudly and never
/// forges history or silently queues turns.</para>
///
/// <para><b>Status questions (D15-26):</b> a status-shaped message — English or Arabic, see
/// <see cref="StatusQuestionRouter"/> — never reaches the orchestrator model. It goes to the
/// <see cref="IStatusAnswerJob"/>, which answers from live, tenant-scoped records with a source
/// link on every claim. That route needs no orchestrator agent (it calls no model), and records
/// <c>CHAT.MESSAGE.RECEIVED</c> then <c>CHAT.MESSAGE.SENT</c> like any other turn.</para>
///
/// <para><b>Ordering invariant:</b>
/// <list type="number">
///   <item>Check orchestrator availability (or start on-demand when host is enabled).</item>
///   <item>Record <c>CHAT.MESSAGE.RECEIVED</c> fail-loud via <see cref="IChatTranscriptRecorder"/>.</item>
///   <item>Dispatch turn to <see cref="OrchestratorAgentInstance.HandleConversationAsync"/>
///     with per-user attenuated scope (<c>ActingUserId = userId</c>).</item>
///   <item>Record <c>CHAT.MESSAGE.SENT</c> fail-loud and push the reply envelope to
///     <see cref="IUserChannelSender"/> (exact <c>(tenantId, userId)</c> group).</item>
/// </list></para>
/// </summary>
public sealed class OrchestratorChatService : IOrchestratorChatRelay
{
    private readonly IOrchestratorAgentRegistry _agents;
    private readonly IChatTranscriptRecorder _recorder;
    private readonly IUserChannelSender _userChannel;
    private readonly OrchestratorHostOptions _hostOptions;
    private readonly ILogger<OrchestratorChatService> _logger;
    private readonly IStatusAnswerJob? _statusJob;
    private readonly IStatusAnswerThrottle? _statusThrottle;

    /// <summary>The reply when the status job fails: it says so and asks nothing.</summary>
    internal const string StatusFailureReply =
        "Could not finish the status check; nothing was changed. Ask again in a moment.";

    /// <summary>The reply when a user asks status questions faster than the per-user limit allows.</summary>
    internal const string StatusThrottledReply =
        "That is a lot of status questions in a short time. Wait a minute and ask again; nothing was changed.";

    public OrchestratorChatService(
        IOrchestratorAgentRegistry agents,
        IChatTranscriptRecorder recorder,
        IUserChannelSender userChannel,
        IOptions<OrchestratorHostOptions> hostOptions,
        ILogger<OrchestratorChatService> logger,
        IStatusAnswerJob? statusJob = null,
        IStatusAnswerThrottle? statusThrottle = null)
    {
        _agents = agents ?? throw new ArgumentNullException(nameof(agents));
        _recorder = recorder ?? throw new ArgumentNullException(nameof(recorder));
        _userChannel = userChannel ?? throw new ArgumentNullException(nameof(userChannel));
        _hostOptions = hostOptions?.Value ?? new OrchestratorHostOptions();
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _statusJob = statusJob;
        _statusThrottle = statusThrottle;
    }

    /// <inheritdoc />
    public async Task<ChatRelayResult> RelayUserMessageAsync(
        Guid tenantId,
        Guid userId,
        AgentConversationMessage message,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (tenantId == Guid.Empty || userId == Guid.Empty)
            return new ChatRelayResult(false, "invalid-principal: tenantId and userId are required.");

        if (string.IsNullOrWhiteSpace(message.Text))
            return new ChatRelayResult(false, "empty-message: message text is required.");

        // D15-26 flow-selection rule: a status-shaped question ALWAYS goes to the status-answer
        // job, never to a direct model reply. It needs no orchestrator agent, so it is routed
        // before the availability check.
        if (_statusJob is not null && StatusQuestionRouter.IsStatusQuestion(message.Text))
            return await RelayStatusAnswerAsync(tenantId, userId, message, ct).ConfigureAwait(false);

        // 1. Availability check BEFORE recording any event (D4).
        var instance = await TryResolveAgentAsync(tenantId, ct).ConfigureAwait(false);
        if (instance is null)
        {
            _logger.LogInformation(
                "Chat turn refused because orchestrator agent is offline for tenant {TenantId}",
                tenantId);
            return ChatRelayResult.Offline;
        }

        // Server-stamp userId, direction, and ensure a valid conversationId.
        var conversationId = message.ConversationId == Guid.Empty
            ? UuidV7.NewGuid()
            : message.ConversationId;
        var stampedInbound = message with
        {
            ConversationId = conversationId,
            UserId = userId,
            Direction = "user->agent",
        };

        // 2. Fail-loud CHAT.MESSAGE.RECEIVED BEFORE invoking the agent.
        await _recorder.RecordReceivedAsync(tenantId, userId, stampedInbound, ct).ConfigureAwait(false);

        // 3. Execute the per-user attenuated agent turn (AC1 / AC2 / AC5).
        //    Pass recorder: null because OrchestratorChatService owns recording on both legs.
        //    AllowWriteVerbs: true lets WorkflowControlTool gate chat dispatch through
        //    IChatWorkflowInitiationService (39-20 authorizer + initiatedBy) and chat decision
        //    resume through 39-8 DocumentDecisionSubmissionService (server-derived user identity),
        //    while refusing raw cancel.
        var reply = await instance.HandleConversationAsync(
            userId,
            stampedInbound,
            allowWriteVerbs: true,
            recorder: null,
            ct).ConfigureAwait(false);

        // 4. Record CHAT.MESSAGE.SENT (fail-loud) and push to the user's SignalR group.
        var replyResult = await RelayAgentReplyAsync(tenantId, reply, ct).ConfigureAwait(false);
        return replyResult;
    }

    /// <inheritdoc />
    public async Task<ChatRelayResult> RelayAgentReplyAsync(
        Guid tenantId,
        AgentConversationMessage message,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);
        if (tenantId == Guid.Empty || message.UserId == Guid.Empty)
            return new ChatRelayResult(false, "invalid-reply: tenantId and userId are required.");

        var conversationId = message.ConversationId == Guid.Empty
            ? UuidV7.NewGuid()
            : message.ConversationId;
        var stampedReply = message with
        {
            ConversationId = conversationId,
            Direction = "agent->user",
        };

        // Record CHAT.MESSAGE.SENT fail-loud BEFORE pushing over SignalR (transport is never truth).
        await _recorder.RecordSentAsync(tenantId, stampedReply.UserId, stampedReply, ct).ConfigureAwait(false);

        var envelope = new ChannelEnvelope(
            MessageId: UuidV7.NewGuid(),
            TenantId: tenantId,
            Audience: ChannelAudience.User,
            RecipientUserId: stampedReply.UserId,
            Message: stampedReply,
            CreatedAt: DateTimeOffset.UtcNow);

        await _userChannel.SendToUserAsync(tenantId, stampedReply.UserId, envelope, ct).ConfigureAwait(false);
        return new ChatRelayResult(true, null);
    }

    private async Task<ChatRelayResult> RelayStatusAnswerAsync(
        Guid tenantId,
        Guid userId,
        AgentConversationMessage message,
        CancellationToken ct)
    {
        var conversationId = message.ConversationId == Guid.Empty
            ? UuidV7.NewGuid()
            : message.ConversationId;
        var stampedInbound = message with
        {
            ConversationId = conversationId,
            UserId = userId,
            Direction = "user->agent",
        };

        // Fail-loud RECEIVED before any read, like every other chat turn.
        await _recorder.RecordReceivedAsync(tenantId, userId, stampedInbound, ct).ConfigureAwait(false);

        string text;
        if (_statusThrottle is not null && !_statusThrottle.TryAcquire(tenantId, userId))
        {
            // Over the per-user limit: no reads at all, and the reply says why.
            _logger.LogInformation(
                "status-answer throttled for tenant {TenantId} user {UserId}", tenantId, userId);
            return await RelayAgentReplyAsync(
                tenantId,
                new AgentConversationMessage(conversationId, userId, "agent->user", StatusThrottledReply),
                ct).ConfigureAwait(false);
        }

        try
        {
            var result = await _statusJob!
                .RunAsync(tenantId, userId, conversationId, stampedInbound.Text, ct)
                .ConfigureAwait(false);
            text = result.Reply;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // The job never asks the person: if it could not finish, the reply says so. Ids and the
            // exception type only: the exception text and the question are never logged.
            _logger.LogWarning(
                "status-answer failed for tenant {TenantId} user {UserId}: {ExceptionType}",
                tenantId, userId, ex.GetType().Name);
            text = StatusFailureReply;
        }

        return await RelayAgentReplyAsync(
            tenantId,
            new AgentConversationMessage(conversationId, userId, "agent->user", text),
            ct).ConfigureAwait(false);
    }

    private async Task<OrchestratorAgentInstance?> TryResolveAgentAsync(Guid tenantId, CancellationToken ct)
    {
        if (_agents.TryGet(tenantId, out var running) && running is not null)
            return running;

        if (!_hostOptions.Enabled)
            return null;

        try
        {
            return await _agents.GetOrStartAsync(tenantId, ownerUserId: null, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Failed to start orchestrator instance for tenant {TenantId} during chat turn.", tenantId);
            return null;
        }
    }
}
