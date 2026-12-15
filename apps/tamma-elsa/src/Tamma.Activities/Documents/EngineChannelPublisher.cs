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

    public EngineChannelPublisher(
        IServiceScopeFactory scopeFactory,
        ILogger<EngineChannelPublisher> logger)
    {
        _scopeFactory = scopeFactory ?? throw new ArgumentNullException(nameof(scopeFactory));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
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
            return AcceptanceRequestDelivery.Failed(
                "The run has no tenant, so the acceptance request could not be sent to the Orchestrator.");
        }

        // The 39-5 AcceptanceRequest carries no tenant field, so the run's tenant is passed in and
        // put on the envelope; SendAsync also sends it as X-Tenant-Id.
        var envelope = new ChannelEnvelope(
            MessageId: UuidV7.NewGuid(),
            TenantId: tenant,
            Audience: ChannelAudience.Orchestrator,
            RecipientUserId: null,
            Message: new AcceptanceRequested(request),
            CreatedAt: DateTimeOffset.UtcNow);

        return await SendAsync(envelope, ct).ConfigureAwait(false);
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

            var ok = await api.PostChannelOutboxAsync(envelopeJson, tenantId, ct).ConfigureAwait(false);
            if (ok) return AcceptanceRequestDelivery.Ok;

            _logger.LogError(
                "channel_outbox.post_failed kind={Kind} audience={Audience} tenantId={TenantId}",
                ChannelMessageKinds.KindOf(envelope.Message), envelope.Audience.ToWire(), envelope.TenantId);
            return AcceptanceRequestDelivery.Failed("The channel outbox refused the message.");
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            _logger.LogError(
                ex,
                "channel_outbox.publish_error audience={Audience} tenantId={TenantId}",
                envelope.Audience.ToWire(), envelope.TenantId);
            return AcceptanceRequestDelivery.Failed("The channel outbox could not be reached: " + ex.Message);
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
