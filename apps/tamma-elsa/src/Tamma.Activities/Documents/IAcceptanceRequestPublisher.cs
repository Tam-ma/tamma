using Tamma.Core.Documents.Policy;

namespace Tamma.Activities.Documents;

/// <summary>
/// Story 39-6 (Design Decision D6) — the seam the ACCEPT stage publishes an
/// <see cref="AcceptanceRequest"/> through on the workflow↔orchestrator channel.
/// Story 39-18 swapped in the outbox delivery (<see cref="EngineChannelPublisher"/>) behind
/// this SAME interface (its D3 reuses 39-5's canonical <see cref="AcceptanceRequest"/> by
/// reference — one record, one name).
///
/// <para><b>Delivery is reported, never hidden.</b> The ACCEPT stage calls
/// <see cref="DeliverAsync"/>, which says whether the request reached the channel. An
/// undelivered request ends the decision wait at once as an escalation
/// (<c>request-undelivered</c>, with an <c>APPROVAL.REQUEST.FAILED</c> event): nobody can
/// answer a request they never received. Only the ABSENCE of a registered publisher is a
/// thrown programming error.</para>
/// </summary>
public interface IAcceptanceRequestPublisher
{
    /// <summary>Publish an acceptance request to the orchestrator channel.</summary>
    Task PublishAsync(AcceptanceRequest request, CancellationToken ct);

    /// <summary>
    /// Deliver an acceptance request for <paramref name="tenantId"/> and say whether it was
    /// delivered. The request record carries no tenant; the API scopes the channel write to the
    /// envelope's tenant or the <c>X-Tenant-Id</c> header, so a delivering publisher needs it.
    /// The default, for publishers that only record or log, calls
    /// <see cref="PublishAsync(AcceptanceRequest, CancellationToken)"/> and reports a throw as
    /// undelivered.
    /// </summary>
    async Task<AcceptanceRequestDelivery> DeliverAsync(AcceptanceRequest request, Guid? tenantId, CancellationToken ct)
    {
        try
        {
            await PublishAsync(request, ct).ConfigureAwait(false);
            return AcceptanceRequestDelivery.Ok;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return AcceptanceRequestDelivery.Failed(AcceptanceDeliveryFailure.PublisherError, ex.Message);
        }
    }
}

/// <summary>Whether an acceptance request reached the channel, and why not when it did not.</summary>
public sealed record AcceptanceRequestDelivery(bool Delivered, AcceptanceDeliveryFailure Failure, string Detail)
{
    /// <summary>The request was delivered.</summary>
    public static AcceptanceRequestDelivery Ok { get; } = new(true, AcceptanceDeliveryFailure.None, "");

    /// <summary>The request was not delivered, because of <paramref name="failure"/>.</summary>
    public static AcceptanceRequestDelivery Failed(AcceptanceDeliveryFailure failure, string detail) => new(false, failure, detail);
}

/// <summary>Why an acceptance request was not delivered, kept apart for diagnosis.</summary>
public enum AcceptanceDeliveryFailure
{
    /// <summary>It was delivered.</summary>
    None,
    /// <summary>The run has no tenant, so the request could not be scoped and was not sent.</summary>
    NoTenant,
    /// <summary>The API refused the write (a 4xx). Sending it again would not help.</summary>
    Refused,
    /// <summary>The API answered 5xx or could not be reached, after every retry.</summary>
    Unreachable,
    /// <summary>The publisher itself failed.</summary>
    PublisherError,
}

/// <summary>Wire names for <see cref="AcceptanceDeliveryFailure"/>, as the failure event carries them.</summary>
public static class AcceptanceDeliveryFailureWire
{
    /// <summary>The event spelling: <c>no-tenant</c>, <c>refused</c>, <c>unreachable</c> or <c>publisher-error</c>.</summary>
    public static string ToWire(this AcceptanceDeliveryFailure failure) => failure switch
    {
        AcceptanceDeliveryFailure.NoTenant => "no-tenant",
        AcceptanceDeliveryFailure.Refused => "refused",
        AcceptanceDeliveryFailure.Unreachable => "unreachable",
        AcceptanceDeliveryFailure.PublisherError => "publisher-error",
        _ => "",
    };
}
