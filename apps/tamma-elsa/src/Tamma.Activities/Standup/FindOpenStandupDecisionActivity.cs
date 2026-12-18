using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;

namespace Tamma.Activities.Standup;

/// <summary>
/// Story 41-7 (review of #757) — finds a digest for this window that is still waiting for a decision,
/// so a re-run of the window does not write a second digest and send a second acceptance request
/// while the first is pending. The engine's re-entry read only recognises accepted documents, so a
/// pending digest would otherwise look like a fresh window.
///
/// <para>A failed read sets <see cref="ReadFailed"/>; it never reads as "nothing pending".</para>
/// </summary>
[Activity("Tamma.Standup", "Find Open Standup Decision", "Find a digest for this window that is still waiting for a decision", Kind = ActivityKind.Task)]
public class FindOpenStandupDecisionActivity : CodeActivity
{
    [Input(Description = "Verified tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "The window's key (the lifecycle's correlation id)")]
    public Input<string?> CorrelationId { get; set; } = new((string?)null);

    [Output(Description = "The decision session still waiting; empty when none is")]
    public Output<string> OpenSessionId { get; set; } = default!;

    [Output(Description = "True when earlier decisions could not be read")]
    public Output<bool> ReadFailed { get; set; } = default!;

    [Output(Description = "Why earlier decisions could not be read")]
    public Output<string> ReadError { get; set; } = default!;

    [JsonConstructor]
    public FindOpenStandupDecisionActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var (session, error) = await FindAsync(
            context.GetService<IEventWindowReader>(), TenantId.GetOrDefault(context), CorrelationId.GetOrDefault(context),
            context.CancellationToken).ConfigureAwait(false);
        if (error is not null)
            context.GetService<ILogger<FindOpenStandupDecisionActivity>>()?.LogWarning("Open standup decision read failed: {Error}", error);
        OpenSessionId.Set(context, session ?? "");
        ReadFailed.Set(context, error is not null);
        ReadError.Set(context, error ?? "");
    }

    /// <summary>The read, with every failure turned into an error message.</summary>
    public static async Task<(string? Session, string? Error)> FindAsync(
        IEventWindowReader? reader, string? tenantId, string? correlationId, CancellationToken ct)
    {
        if (reader is null) return (null, "no event window reader is registered");
        if (!Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty) return (null, "no verified tenant");
        if (string.IsNullOrWhiteSpace(correlationId)) return (null, "no window key");
        try
        {
            return (await reader.FindOpenDecisionAsync(tenant, correlationId, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (null, string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message);
        }
    }
}
