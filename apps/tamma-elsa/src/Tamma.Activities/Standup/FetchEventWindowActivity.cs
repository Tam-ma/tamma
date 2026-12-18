using System.Globalization;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;

namespace Tamma.Activities.Standup;

/// <summary>
/// Story 41-7 — reads a repository's team events in a time window through
/// <see cref="IEventWindowReader"/> and hands the workflow what the digest needs: the events as the
/// model sees them, how many there are, the evidence context for the citation rule, and whether the
/// read was cut short.
///
/// <para>A failed read (no reader registered, a bad window, the API down) sets
/// <see cref="ReadFailed"/> with the reason and never reads as an empty window: an empty window is a
/// quiet day, a failed read is not.</para>
/// </summary>
[Activity("Tamma.Standup", "Fetch Event Window", "Read a repository's team events in a time window from the DCB stream", Kind = ActivityKind.Task)]
public class FetchEventWindowActivity : CodeActivity
{
    [Input(Description = "Verified tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Repository whose events are read")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Window start (UTC, ISO 8601, inclusive)")]
    public Input<string?> WindowStartUtc { get; set; } = new((string?)null);

    [Input(Description = "Window end (UTC, ISO 8601, exclusive)")]
    public Input<string?> WindowEndUtc { get; set; } = new((string?)null);

    [Output(Description = "The window as the model sees it")]
    public Output<string> EventsJson { get; set; } = default!;

    [Output(Description = "How many events the window holds")]
    public Output<int> EventCount { get; set; } = default!;

    [Output(Description = "The evidence context for the findings citation rule (empty for no events)")]
    public Output<string> EvidenceContextJson { get; set; } = default!;

    [Output(Description = "Whether the read stopped before every event of the window")]
    public Output<bool> Truncated { get; set; } = default!;

    [Output(Description = "True when the window could not be read")]
    public Output<bool> ReadFailed { get; set; } = default!;

    [Output(Description = "Why the window could not be read")]
    public Output<string> ReadError { get; set; } = default!;

    [JsonConstructor]
    public FetchEventWindowActivity() { }

    protected override async ValueTask ExecuteAsync(ActivityExecutionContext context)
    {
        var result = await ReadAsync(
            context.GetService<IEventWindowReader>(),
            TenantId.GetOrDefault(context), Repository.GetOrDefault(context),
            WindowStartUtc.GetOrDefault(context), WindowEndUtc.GetOrDefault(context),
            context.CancellationToken).ConfigureAwait(false);

        if (result.Error is { } error)
            context.GetService<ILogger<FetchEventWindowActivity>>()?.LogWarning("Standup window read failed: {Error}", error);

        EventsJson.Set(context, result.Window is { } w ? StandupWindow.ProjectForPrompt(w.Events, w.Truncated) : "");
        EventCount.Set(context, result.Window?.Events.Count ?? 0);
        EvidenceContextJson.Set(context, result.Window is { } w2 ? StandupWindow.BuildEvidenceContext(w2.Events) : "");
        Truncated.Set(context, result.Window?.Truncated ?? false);
        ReadFailed.Set(context, result.Error is not null);
        ReadError.Set(context, result.Error ?? "");
    }

    /// <summary>The read, with every failure turned into an error message. Pure apart from the reader.</summary>
    public static async Task<(EventWindow? Window, string? Error)> ReadAsync(
        IEventWindowReader? reader, string? tenantId, string? repository, string? windowStartUtc, string? windowEndUtc,
        CancellationToken ct)
    {
        if (reader is null) return (null, "no event window reader is registered");
        if (!Guid.TryParse(tenantId, out var tenant) || tenant == Guid.Empty) return (null, "no verified tenant");
        if (string.IsNullOrWhiteSpace(repository)) return (null, "no repository");
        if (!TryParseUtc(windowStartUtc, out var from) || !TryParseUtc(windowEndUtc, out var to) || from >= to)
            return (null, "the window is not a valid start and end");
        try
        {
            return (await reader.ReadAsync(tenant, repository.Trim(), from, to, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            return (null, string.IsNullOrWhiteSpace(ex.Message) ? ex.GetType().Name : ex.Message);
        }
    }

    private static bool TryParseUtc(string? value, out DateTimeOffset at)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);
}
