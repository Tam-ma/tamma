using System.Globalization;
using System.Text.Json;
using Tamma.Activities.Core;
using Tamma.Activities.Documents;

namespace Tamma.Activities.Standup;

/// <summary>A blocker flagged in an accepted digest.</summary>
public sealed record FlaggedBlocker(string Title, string OwningRole, string IssueId, IReadOnlyList<string> EvidenceEventIds);

/// <summary>
/// Story 41-7 — the pure parts of the standup digest: which event families a standup reads, what the
/// model is shown, the evidence context the <c>findings</c> citation rule checks, and the blocker
/// events an accepted digest emits. Elsa-free and total.
/// </summary>
public static class StandupWindow
{
    /// <summary>
    /// The event families a standup reads: the work moving through the cycle and what stopped it.
    /// Internal machinery (document lifecycle steps, model calls, agent telemetry) is left out, so it
    /// cannot crowd the window's cap.
    /// </summary>
    public static IReadOnlyList<string> Families { get; } = new[]
    {
        "CYCLE.", "BLOCKER.", "PR.", "MERGE.", "CI.", "CODE_REVIEW.", "ACCEPTANCE.", "DEPLOY.", "INCIDENT.",
    };

    /// <summary>The longest event detail shown to the model.</summary>
    public const int MaxDetailLength = 300;

    /// <summary>The window as the model sees it: <c>{"truncated":…,"events":[{eventId,type,at,issueId,detail}]}</c>.</summary>
    public static string ProjectForPrompt(IReadOnlyList<WindowEvent> events, bool truncated)
        => JsonSerializer.Serialize(new
        {
            truncated,
            events = events.Select(e => new
            {
                eventId = e.EventId,
                type = e.Type,
                at = e.CreatedAt?.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture) ?? "",
                issueId = e.IssueId ?? "",
                detail = e.Detail.Length > MaxDetailLength ? e.Detail[..MaxDetailLength] + "…" : e.Detail,
            }),
        });

    /// <summary>The validation context for the <c>findings</c> citation rule: the window's event ids.
    /// Empty for an empty window (the rule is then off; such a window is never sent to the model).</summary>
    public static string BuildEvidenceContext(IReadOnlyList<WindowEvent> events)
        => events.Count == 0
            ? ""
            : JsonSerializer.Serialize(new { evidenceEventIds = events.Select(e => e.EventId).Where(id => id.Length > 0) });

    /// <summary>The blockers an accepted digest flags, each with the window events it cites (read
    /// from the evidence context). Empty for a digest with none, or one that cannot be read.</summary>
    public static IReadOnlyList<FlaggedBlocker> ReadBlockers(string? digestJson, string? evidenceContextJson)
    {
        if (string.IsNullOrWhiteSpace(digestJson)) return [];
        var evidence = ReadEvidence(evidenceContextJson);
        try
        {
            using var doc = JsonDocument.Parse(digestJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object
                || !doc.RootElement.TryGetProperty("findings", out var findings)
                || findings.ValueKind != JsonValueKind.Array)
                return [];

            var list = new List<FlaggedBlocker>();
            foreach (var f in findings.EnumerateArray())
            {
                if (f.ValueKind != JsonValueKind.Object
                    || !f.TryGetProperty("blocker", out var b) || b.ValueKind != JsonValueKind.Object)
                    continue;
                var citations = f.TryGetProperty("citations", out var c) && c.ValueKind == JsonValueKind.Array
                    ? c.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                    : new List<string>();
                list.Add(new FlaggedBlocker(
                    Title: Str(f, "title"),
                    OwningRole: Str(b, "owningRole"),
                    IssueId: Str(b, "issueId"),
                    EvidenceEventIds: evidence
                        .Where(id => citations.Any(cit => cit.Contains(id, StringComparison.OrdinalIgnoreCase)))
                        .ToList()));
            }
            return list;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>The <see cref="StandupEvents.BlockerFlagged"/> event for one blocker, tagged with the
    /// repository, tenant, window, issue and digest.</summary>
    public static TammaEvent BuildBlockerEvent(
        FlaggedBlocker blocker, string repository, string tenantId, string correlationId, string documentId,
        DateTimeOffset windowStartUtc, DateTimeOffset windowEndUtc)
    {
        var evt = EmitDomainLifecycleEventActivity.BuildTammaEvent(
            StandupEvents.BlockerFlagged,
            blocker.IssueId,
            repository,
            correlationId,
            EmitDomainLifecycleEventActivity.ParseTenantId(tenantId),
            documentId,
            blocker.Title,
            dataJson: null);
        evt.Tags!["windowStartUtc"] = windowStartUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        evt.Tags["windowEndUtc"] = windowEndUtc.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture);
        evt.Data["owningRole"] = blocker.OwningRole;
        evt.Data["evidenceEventIds"] = blocker.EvidenceEventIds;
        return evt;
    }

    private static IReadOnlyList<string> ReadEvidence(string? evidenceContextJson)
    {
        if (string.IsNullOrWhiteSpace(evidenceContextJson)) return [];
        try
        {
            using var doc = JsonDocument.Parse(evidenceContextJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("evidenceEventIds", out var ids)
                   && ids.ValueKind == JsonValueKind.Array
                ? ids.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.String).Select(x => x.GetString()!).ToList()
                : [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string Str(JsonElement e, string name)
        => e.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}
