using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.Activities.LlmCall;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Channels;
using Tamma.Core.Documents.Policy;

namespace Tamma.Activities.Documents;

/// <summary>
/// Story 39-18 (D2, D8) — the engine→API channel publish hop. Implements 39-6's
/// <see cref="IAcceptanceRequestPublisher"/> seam (REPLACING
/// <see cref="LoggingAcceptanceRequestPublisher"/>) and the broader
/// <see cref="IEngineChannelPublisher"/>: it wraps a message in a
/// <see cref="ChannelEnvelope"/> and POSTs it to
/// <c>POST /api/engine/channel/outbox</c> (<c>EngineServiceOnly</c>), where the API
/// mints the durable outbox row(s) and best-effort fans out to the SignalR hub.
///
/// <para><b>Captive-dependency guard.</b> <see cref="TammaApiClient"/> is a typed
/// HTTP transient — captured in a singleton it is unsafe. This publisher resolves the
/// client per-call via <see cref="IServiceScopeFactory"/>, mirroring
/// <see cref="Tamma.Activities.TenantLifecycle.EngineApiPlatformEventPublisher"/>.</para>
///
/// <para><b>Never throws into the workflow.</b> An acceptance request's delivery is
/// REPORTED (<see cref="DeliverAsync"/>): a refused or failed write ends the decision wait as
/// a <c>request-undelivered</c> escalation with an event, instead of a wait nobody can answer.
/// Other envelopes (<see cref="PublishAsync(ChannelEnvelope, CancellationToken)"/>) still log
/// a failure at ERROR and carry on.</para>
/// </summary>
public sealed class EngineChannelPublisher : IAcceptanceRequestPublisher, IEngineChannelPublisher
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly ILogger<EngineChannelPublisher> _logger;

    /// <summary>How many times an unreachable outbox is tried before the request is reported undelivered.</summary>
    public const int MaxDeliveryAttempts = 3;

    private readonly TimeSpan _retryDelay;

    public EngineChannelPublisher(
        IServiceScopeFactory scopeFactory,
        ILogger<EngineChannelPublisher> logger,
        TimeSpan? retryDelay = null)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
        _retryDelay = retryDelay ?? TimeSpan.FromSeconds(1);
    }

    /// <summary>
    /// The outbox message id of one acceptance request: the same tenant, decision session and
    /// round always give the same id, so a re-entry, a retry or a resend after a lost response
    /// is stored once (the outbox insert is idempotent on the id) and the Orchestrator is asked
    /// once. A revision round is a new request with a new id.
    ///
    /// <para>The outbox replays rows in id order, so the id keeps a time prefix: the first 48 bits
    /// of a time-ordered (UUID v7) session id, which is when the run started. The rest is a
    /// SHA-256 hash of the three parts, with the RFC 9562 version 8 and variant bits set. A
    /// session id that is not time-ordered gives a fully hashed id.</para>
    /// </summary>
    public static Guid AcceptanceRequestMessageId(Guid tenantId, Guid decisionSessionId, int round)
    {
        var hash = System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(
            $"acceptance-request|{tenantId:N}|{decisionSessionId:N}|{round.ToString(System.Globalization.CultureInfo.InvariantCulture)}"));
        var bytes = hash.AsSpan(0, 16).ToArray();
        var session = decisionSessionId.ToByteArray(bigEndian: true);
        if (session[6] >> 4 == 7)
            session.AsSpan(0, 6).CopyTo(bytes);
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x80); // version 8
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80); // RFC variant
        return new Guid(bytes, bigEndian: true);
    }

    /// <summary>
    /// Publish with no tenant. The API cannot scope such a write and refuses it, so this is
    /// always undelivered; the ACCEPT stage uses <see cref="DeliverAsync"/>, which reports it.
    /// </summary>
    public async Task PublishAsync(AcceptanceRequest request, CancellationToken ct)
    {
        var delivery = await DeliverAsync(request, null, ct).ConfigureAwait(false);
        if (!delivery.Delivered)
            throw new InvalidOperationException(delivery.Detail);
    }

    /// <inheritdoc/>
    public async Task<AcceptanceRequestDelivery> DeliverAsync(AcceptanceRequest request, Guid? tenantId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(request);
        if (tenantId is not Guid tenant || tenant == Guid.Empty)
        {
            _logger.LogError(
                "channel_outbox.no_tenant session={Session} — the acceptance request has no tenant; the API " +
                "cannot scope it, so it was not sent.", request.DecisionSessionId);
            return AcceptanceRequestDelivery.Failed(AcceptanceDeliveryFailure.NoTenant,
                "The run has no tenant, so the acceptance request could not be sent to the Orchestrator.");
        }

        // The 39-5 AcceptanceRequest carries no tenant field, so the run's tenant is passed in and
        // put on the envelope; SendAsync also sends it as X-Tenant-Id.
        var envelope = new ChannelEnvelope(
            MessageId: AcceptanceRequestMessageId(tenant, request.DecisionSessionId, request.RoundsUsed),
            TenantId: tenant,
            Audience: ChannelAudience.Orchestrator,
            RecipientUserId: null,
            Message: new AcceptanceRequested(request),
            CreatedAt: DateTimeOffset.UtcNow);

        // The id is stable, so a retry cannot store the request twice: an unreachable outbox is
        // tried again a few times before the request is reported undelivered. A refusal is final.
        var delivery = await SendAsync(envelope, ct).ConfigureAwait(false);
        for (var attempt = 2;
             attempt <= MaxDeliveryAttempts && delivery.Failure == AcceptanceDeliveryFailure.Unreachable;
             attempt++)
        {
            if (_retryDelay > TimeSpan.Zero)
                await Task.Delay(_retryDelay * (attempt - 1), ct).ConfigureAwait(false);
            delivery = await SendAsync(envelope, ct).ConfigureAwait(false);
        }
        return delivery;
    }

    /// <inheritdoc/>
    public async Task PublishAsync(ChannelEnvelope envelope, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(envelope);
        // Non-acceptance envelopes: a failure is logged by SendAsync and the caller carries on.
        await SendAsync(envelope, ct).ConfigureAwait(false);
    }

    /// <summary>POST the envelope to the outbox; never throws, says whether it was written.</summary>
    private async Task<AcceptanceRequestDelivery> SendAsync(ChannelEnvelope envelope, CancellationToken ct)
    {
        try
        {
            var envelopeJson = JsonSerializer.Serialize(envelope, DocumentJson.Options);
            var tenantId = envelope.TenantId == Guid.Empty ? null : envelope.TenantId.ToString();

            using var scope = _scopeFactory.CreateScope();
            var api = scope.ServiceProvider.GetRequiredService<TammaApiClient>();

            // An acceptance request has its own route (it only asks for a decision, so no autonomy
            // level blocks it); every other message keeps the general outbox route and its level.
            var post = envelope.Message is AcceptanceRequested
                ? await api.PostAcceptanceRequestAsync(envelopeJson, tenantId, ct).ConfigureAwait(false)
                : await api.PostChannelOutboxAsync(envelopeJson, tenantId, ct).ConfigureAwait(false);
            if (post == ChannelOutboxPost.Written) return AcceptanceRequestDelivery.Ok;

            _logger.LogError(
                "channel_outbox.post_failed result={Result} kind={Kind} audience={Audience} tenantId={TenantId}",
                post, ChannelMessageKinds.KindOf(envelope.Message), envelope.Audience.ToWire(), envelope.TenantId);
            return post == ChannelOutboxPost.Refused
                ? AcceptanceRequestDelivery.Failed(AcceptanceDeliveryFailure.Refused, "The channel outbox refused the message.")
                : AcceptanceRequestDelivery.Failed(AcceptanceDeliveryFailure.Unreachable,
                    "The channel outbox could not be reached (the API answered with a server error).");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(
                ex,
                "channel_outbox.publish_error audience={Audience} tenantId={TenantId}",
                envelope.Audience.ToWire(), envelope.TenantId);
            return AcceptanceRequestDelivery.Failed(AcceptanceDeliveryFailure.Unreachable,
                "The channel outbox could not be reached: " + ex.Message);
        }
    }
}

/// <summary>
/// Story 39-18 — the engine-side seam for publishing any <see cref="ChannelEnvelope"/>
/// to the channel outbox (beyond 39-6's acceptance-request-only
/// <see cref="IAcceptanceRequestPublisher"/>). Implemented by
/// <see cref="EngineChannelPublisher"/>.
/// </summary>
public interface IEngineChannelPublisher
{
    /// <summary>Publish a channel envelope to the outbox via the engine→API hop.</summary>
    Task PublishAsync(ChannelEnvelope envelope, CancellationToken ct);
}
