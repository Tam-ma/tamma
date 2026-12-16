using Elsa.KeyValues.Contracts;
using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Tamma.Core;
using Tamma.Core.Documents;
using Tamma.Core.Documents.Policy;

namespace Tamma.Activities.Documents;

/// <summary>
/// Story 39-6 (Design Decision D5/D6) — the ACCEPT-stage publish step. Deserializes
/// the <see cref="AcceptanceRequest"/> the lifecycle built and hands it to the
/// registered <see cref="IAcceptanceRequestPublisher"/> (resolved via
/// <c>context.GetService&lt;T&gt;()</c> — the <c>EventPersistenceMiddleware</c>
/// service-resolution pattern, no captive dependency).
///
/// <para><b>Delivery is reported.</b> A missing publisher or an unreadable request throws
/// <c>DOCUMENT.ACCEPT.PUBLISH_FAILED</c> — a wiring bug. A request that was not delivered sets
/// <see cref="Delivered"/> false and <see cref="DeliveryError"/>; the decision wait that comes
/// next reads them and escalates at once (<c>request-undelivered</c>) with an
/// <c>APPROVAL.REQUEST.FAILED</c> event. This activity registers NO bookmark and takes NO
/// decision, so nothing sits between it and the wait.</para>
/// </summary>
[Activity(
    "Tamma.Documents",
    "Publish Acceptance Request",
    "Publish the AcceptanceRequest on the workflow↔orchestrator channel before the decision gate suspends",
    Kind = ActivityKind.Task
)]
public class PublishAcceptanceRequestActivity : Activity
{
    private readonly ILogger<PublishAcceptanceRequestActivity>? _logger;

    [Input(Description = "The serialized AcceptanceRequest (DocumentJson.Options)")]
    public Input<string> RequestJson { get; set; } = default!;

    [Input(Description = "The run's tenant id; the channel write is scoped to it")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Output(Description = "True when the acceptance request reached the channel")]
    public Output<bool> Delivered { get; set; } = default!;

    [Output(Description = "Why the acceptance request was not delivered; empty when it was")]
    public Output<string> DeliveryError { get; set; } = default!;

    [Output(Description = "The kind of delivery failure (no-tenant, refused, unreachable, publisher-error); empty when delivered")]
    public Output<string> DeliveryFailure { get; set; } = default!;

    [JsonConstructor]
    public PublishAcceptanceRequestActivity() { }

    public PublishAcceptanceRequestActivity(ILogger<PublishAcceptanceRequestActivity> logger)
    {
        _logger = logger;
    }

    private async Task ExpectDecisionAsync(ActivityExecutionContext context, Guid sessionId, int round)
    {
        var name = WaitForDocumentDecisionActivity.DecisionBookmarkName(TenantId.GetOrDefault(context), sessionId);
        try
        {
            await new EarlyDocumentDecisions(
                    context.GetRequiredService<IKeyValueStore>(), context.GetService<Medallion.Threading.IDistributedLockProvider>())
                .ExpectAsync(name, round, context.CancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Without the mark an answer that beats the gate is refused (404) as before; the request
            // still goes out and a later answer still lands. Say so rather than fail the run.
            _logger?.LogWarning(ex,
                "Could not mark decision gate {Bookmark} as expected; an answer that arrives before the gate is stored will be refused",
                name);
        }
    }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var publisher = context.GetService<IAcceptanceRequestPublisher>();
        if (publisher is null)
        {
            throw new TammaError(
                "DOCUMENT.ACCEPT.PUBLISH_FAILED",
                "No IAcceptanceRequestPublisher is registered — the ACCEPT stage cannot publish the " +
                "acceptance request. Register LoggingAcceptanceRequestPublisher (or the 39-18 delivery " +
                "implementation) in the engine's service collection.",
                retryable: false,
                severity: TammaErrorSeverity.High);
        }

        var requestJson = RequestJson.Get(context);
        AcceptanceRequest? request;
        try
        {
            request = JsonSerializer.Deserialize<AcceptanceRequest>(requestJson, DocumentJson.Options);
        }
        catch (JsonException ex)
        {
            throw new TammaError(
                "DOCUMENT.ACCEPT.PUBLISH_FAILED",
                $"The acceptance-request payload could not be deserialized: {ex.Message}",
                new Dictionary<string, object?> { ["jsonLength"] = requestJson?.Length ?? 0 },
                retryable: false,
                severity: TammaErrorSeverity.High);
        }

        if (request is null)
        {
            throw new TammaError(
                "DOCUMENT.ACCEPT.PUBLISH_FAILED",
                "The acceptance-request payload deserialized to null.",
                retryable: false,
                severity: TammaErrorSeverity.High);
        }

        // Review of #758 round 2 (finding 1): the answer can arrive before the wait stores its gate.
        // Mark the gate as expected first, so the resume endpoint keeps such an answer instead of
        // refusing it. This also clears an answer kept from an earlier round of the same session.
        await ExpectDecisionAsync(context, request.DecisionSessionId, request.RoundsUsed).ConfigureAwait(false);

        AcceptanceRequestDelivery delivery;
        try
        {
            delivery = await publisher.DeliverAsync(
                request, DocumentEvents.ParseTenantId(TenantId.GetOrDefault(context)), context.CancellationToken);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            delivery = AcceptanceRequestDelivery.Failed(AcceptanceDeliveryFailure.PublisherError, ex.Message);
        }

        if (delivery.Delivered)
        {
            _logger?.LogInformation(
                "Published AcceptanceRequest for session {Session} document {Document}",
                request.DecisionSessionId, request.Document.Id);
        }
        else
        {
            _logger?.LogError(
                "AcceptanceRequest for session {Session} was not delivered ({Failure}): {Detail}. The decision wait escalates.",
                request.DecisionSessionId, delivery.Failure.ToWire(), delivery.Detail);
        }
        context.Set(Delivered, delivery.Delivered);
        context.Set(DeliveryError, delivery.Detail);
        context.Set(DeliveryFailure, delivery.Failure.ToWire());
        await context.CompleteActivityAsync(); // 2026-08-13 — bare Activity does NOT auto-complete (see EmitEscalationEventActivity precedent); without this the workflow hangs here forever
    }
}
