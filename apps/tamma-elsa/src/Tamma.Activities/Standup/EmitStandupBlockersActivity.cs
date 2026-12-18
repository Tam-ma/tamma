using System.Globalization;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Elsa.Workflows.Attributes;
using Elsa.Workflows.Models;
using Microsoft.Extensions.Logging;
using Tamma.Activities.Core;

namespace Tamma.Activities.Standup;

/// <summary>
/// Story 41-7 — emits one <see cref="StandupEvents.BlockerFlagged"/> event per blocker flagged in an
/// accepted digest (none when it flags none). Each carries the owning role, the issue, and the window
/// events it cites, tagged with the repository, tenant and window. Recording only: the event does not
/// deliver the blocker to anyone.
/// </summary>
[Activity("Tamma.Standup", "Emit Standup Blockers", "Emit one STANDUP.BLOCKER.FLAGGED event per blocker in an accepted digest", Kind = ActivityKind.Task)]
public class EmitStandupBlockersActivity : CodeActivity
{
    [Input(Description = "The accepted digest (findings JSON)")]
    public Input<string?> DigestJson { get; set; } = new((string?)null);

    [Input(Description = "The window's evidence context")]
    public Input<string?> EvidenceContextJson { get; set; } = new((string?)null);

    [Input(Description = "Repository")]
    public Input<string?> Repository { get; set; } = new((string?)null);

    [Input(Description = "Tenant id")]
    public Input<string?> TenantId { get; set; } = new((string?)null);

    [Input(Description = "Correlation id (the digest's lifecycle key)")]
    public Input<string?> CorrelationId { get; set; } = new((string?)null);

    [Input(Description = "The digest document id")]
    public Input<string?> DocumentId { get; set; } = new((string?)null);

    [Input(Description = "Window start (UTC, ISO 8601)")]
    public Input<string?> WindowStartUtc { get; set; } = new((string?)null);

    [Input(Description = "Window end (UTC, ISO 8601)")]
    public Input<string?> WindowEndUtc { get; set; } = new((string?)null);

    [Output(Description = "How many blocker events were emitted")]
    public Output<int> BlockerCount { get; set; } = default!;

    [JsonConstructor]
    public EmitStandupBlockersActivity() { }

    protected override void Execute(ActivityExecutionContext context)
    {
        var blockers = StandupWindow.ReadBlockers(DigestJson.GetOrDefault(context), EvidenceContextJson.GetOrDefault(context));
        var start = Parse(WindowStartUtc.GetOrDefault(context));
        var end = Parse(WindowEndUtc.GetOrDefault(context));
        var logger = context.GetService<ILogger<EmitStandupBlockersActivity>>();
        foreach (var blocker in blockers)
        {
            TammaEventEmitter.Emit(context, this, logger, StandupWindow.BuildBlockerEvent(
                blocker,
                Repository.GetOrDefault(context) ?? "",
                TenantId.GetOrDefault(context) ?? "",
                CorrelationId.GetOrDefault(context) ?? "",
                DocumentId.GetOrDefault(context) ?? "",
                start, end));
        }
        BlockerCount.Set(context, blockers.Count);
    }

    private static DateTimeOffset Parse(string? value)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out var at) ? at : default;
}
