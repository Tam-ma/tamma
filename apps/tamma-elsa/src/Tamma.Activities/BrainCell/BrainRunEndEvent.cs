using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Tamma.Activities.Core;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// The one event at the end of a catalog run in the tenant's stream: <c>BRAIN.RUN.FINISHED</c> with the
/// flow, how the run ended and the last counts a stage reported. It is built from what the run saved, and
/// its id follows from the run, so sending it again adds nothing. Closed ids and numbers, never text.
/// </summary>
public static class BrainRunEndEvent
{
    public const string EventType = "BRAIN.RUN.FINISHED";

    /// <summary>Set when a run ends: the outcome the flow declared, or empty. A run without it ended before this event had a fixed id.</summary>
    public const string EndProperty = "Tamma:BrainCell:End";

    /// <summary>The counts of the last stage that reported any.</summary>
    public const string LastReportProperty = "Tamma:BrainCell:LastReport";

    /// <summary>A JSON list of the stages where a person's choice accepted open findings. Not set without one.</summary>
    public const string AcceptedOpenFindingsProperty = "Tamma:BrainCell:AcceptedOpenFindings";

    public static Guid IdOf(string? tenant, string instanceId)
    {
        var g = SHA256.HashData(Encoding.UTF8.GetBytes($"{EventType}|{tenant}|{instanceId}"))[..16];
        g[7] = (byte)((g[7] & 0x0F) | 0x50); // version 5-style (name-based)
        g[8] = (byte)((g[8] & 0x3F) | 0x80); // RFC 4122 variant
        return new Guid(g);
    }

    /// <summary>The event for a run with these properties; null when it did not end, or ended before it was marked.</summary>
    public static TammaEvent? From(string instanceId, IDictionary<string, object> props)
    {
        string? Text(string key) => props.TryGetValue(key, out var raw) ? DesktopStepMailbox.ExtractString(raw) : null;
        if (Text(EndProperty) is not { } flowOutcome
            || DesktopEventLedger.ReadEvents(props).LastOrDefault(e => e.Kind == DesktopRunEventKinds.RunFinished) is not { } end) return null;

        var data = new Dictionary<string, object?> { ["seq"] = end.Seq, ["kind"] = end.Kind };
        void Add(string name, string? value) { if (!string.IsNullOrEmpty(value)) data[name] = value; }
        Add("stageId", end.StageId);
        Add("outcome", end.Outcome);
        Add("reasonCode", end.ReasonCode);
        Add("flowId", end.FlowId);
        Add("flowVersion", end.FlowVersion);
        Add("flowOutcome", flowOutcome);
        if (Text(LastReportProperty) is { Length: > 0 } last) data["lastReport"] = JsonSerializer.Deserialize<JsonElement>(last);
        if (Text(AcceptedOpenFindingsProperty) is { Length: > 0 } accepted) data["acceptedOpenFindings"] = JsonSerializer.Deserialize<JsonElement>(accepted);
        return new TammaEvent
        {
            Id = IdOf(Text(EventPersistenceMiddleware.BrainCellTenantProperty), instanceId),
            EventType = EventType,
            Status = end.Outcome is "escalated" or "halted" ? "warning" : "info",
            Timestamp = DateTimeOffset.FromUnixTimeMilliseconds(end.AtMs).UtcDateTime,
            WorkflowInstanceId = instanceId,
            Data = data,
            Tags = new Dictionary<string, object?> { ["component"] = "brain-cell", ["stage"] = end.StageId ?? string.Empty },
        };
    }
}
