using System.Globalization;
using System.Text.Json;
using Tamma.Activities.Standup;
using Tamma.Core.Documents;
using Tamma.Core.Git;

namespace Tamma.ElsaServer.Workflows.Helpers;

/// <summary>
/// Story 41-7 — the standup binding's pure rules (Elsa-free, total): the window a run covers, the
/// document key that makes a re-run of the same window a re-read, the previous window's key, the
/// inputs a run cannot start without, and the event data.
/// </summary>
public static class StandupBindingHelper
{
    /// <summary>The longest window one digest covers.</summary>
    public static readonly TimeSpan MaxWindow = TimeSpan.FromDays(7);

    /// <summary>
    /// The window: both ends given (any offset, used in UTC), or neither — then the previous whole UTC
    /// day before <paramref name="nowUtc"/>. A window must start before it ends, span at most
    /// <see cref="MaxWindow"/>, and not end in the future. <c>Error</c> is empty when the window is valid.
    /// </summary>
    public static (DateTimeOffset Start, DateTimeOffset End, string Error) ResolveWindow(
        string? windowStartUtc, string? windowEndUtc, DateTimeOffset nowUtc)
    {
        var hasStart = !string.IsNullOrWhiteSpace(windowStartUtc);
        var hasEnd = !string.IsNullOrWhiteSpace(windowEndUtc);
        if (!hasStart && !hasEnd)
        {
            var today = new DateTimeOffset(nowUtc.UtcDateTime.Date, TimeSpan.Zero);
            return (today.AddDays(-1), today, "");
        }
        if (hasStart != hasEnd)
            return (default, default, "Give both windowStartUtc and windowEndUtc, or neither (the previous UTC day).");
        if (!TryParse(windowStartUtc, out var start))
            return (default, default, "windowStartUtc is not a date and time.");
        if (!TryParse(windowEndUtc, out var end))
            return (default, default, "windowEndUtc is not a date and time.");
        if (start >= end)
            return (default, default, "windowStartUtc must be before windowEndUtc.");
        if (end - start > MaxWindow)
            return (default, default, "A standup window covers at most 7 days.");
        if (end > nowUtc)
            return (default, default, "The window ends in the future; a digest covers events that have happened.");
        return (start, end, "");
    }

    /// <summary>The digest's lifecycle key: <c>{repo}#standup@{start}..{end}</c>, each end in UTC to the
    /// tick (<c>yyyy-MM-ddTHH:mm:ss.fffffffZ</c>). The same repository and window always give the same
    /// key, so a re-run finds the earlier digest; two different windows never share one, however
    /// close (09:30:00–09:30:10 and 09:30:20–09:30:30 are two keys).</summary>
    public static string LifecycleIssueId(string repository, DateTimeOffset start, DateTimeOffset end)
        => $"{RepositoryName.Key(repository).TrimStart('|')}#standup@{Stamp(start)}..{Stamp(end)}";

    /// <summary>The key of the window of the same length that ends where this one starts.</summary>
    public static string PreviousLifecycleIssueId(string repository, DateTimeOffset start, DateTimeOffset end)
        => LifecycleIssueId(repository, start - (end - start), start);

    /// <summary>Empty when a run has what it needs; else what is missing.</summary>
    public static string DescribeMissingInput(string? repository)
        => string.IsNullOrWhiteSpace(repository)
            ? "A standup digest needs a repository. No digest was written."
            : "";

    /// <summary>Why a run wrote no digest (<c>STANDUP.SYNTHESIS.SKIPPED</c> data <c>reason</c>).</summary>
    public const string SkipNoEvents = "no-events";

    /// <summary>A digest for the same window is still waiting for a decision.</summary>
    public const string SkipDecisionPending = "decision-pending";

    /// <summary>The <c>STANDUP.*</c> event data: the window, its event count, whether the read was cut
    /// short, (on a digest) the finding and blocker counts, and (on a skip) the reason.</summary>
    public static string BuildWindowDataJson(
        DateTimeOffset start, DateTimeOffset end, int eventCount, bool truncated, int? findingCount = null, int? blockerCount = null,
        string? reason = null)
    {
        var data = new Dictionary<string, object>
        {
            ["windowStartUtc"] = start.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["windowEndUtc"] = end.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture),
            ["eventCount"] = eventCount,
            ["truncated"] = truncated,
        };
        if (findingCount is int f) data["findingCount"] = f;
        if (blockerCount is int b) data["blockerCount"] = b;
        if (!string.IsNullOrWhiteSpace(reason)) data["reason"] = reason;
        return JsonSerializer.Serialize(data);
    }

    /// <summary>The number of findings in a digest; 0 when it cannot be read.</summary>
    public static int CountFindings(string? digestJson)
    {
        if (string.IsNullOrWhiteSpace(digestJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(digestJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("findings", out var f) && f.ValueKind == JsonValueKind.Array
                ? f.GetArrayLength()
                : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary>The number of findings in a digest that flag a blocker; 0 when it cannot be read.</summary>
    public static int CountBlockers(string? digestJson) => StandupWindow.ReadBlockers(digestJson, null).Count;

    /// <summary>
    /// Why an accepted digest cannot be reported, or <c>""</c> when it can: the lifecycle (or the
    /// stored copy a re-run reads) must give a real document id and a body that is a non-empty
    /// <c>findings</c> document that still validates. A missing or corrupt stored digest is a failure,
    /// never a "completed" run with an empty document.
    /// </summary>
    public static string DescribeAcceptedDigestProblem(string? documentId, string? documentJson)
    {
        if (!Guid.TryParse(documentId, out var id) || id == Guid.Empty)
            return "The accepted digest has no document id; it may be missing from the document store. Nothing was reported.";
        JsonElement payload;
        try
        {
            using var doc = JsonDocument.Parse(string.IsNullOrWhiteSpace(documentJson) ? "null" : documentJson);
            payload = doc.RootElement.Clone();
        }
        catch (JsonException)
        {
            return "The accepted digest's body could not be read. Nothing was reported.";
        }
        if (payload.ValueKind != JsonValueKind.Object || !payload.EnumerateObject().Any())
            return "The accepted digest's body is missing or empty. Nothing was reported.";
        var result = DocumentTypeRegistry.Resolve(DocumentTypeKey.Findings).Validate(payload);
        return result.IsValid
            ? ""
            : "The accepted digest does not validate (" + string.Join(", ", result.Violations.Select(v => v.Code).Distinct())
              + "). Nothing was reported.";
    }

    /// <summary>The id and body of the stored document a re-entry read returned (a serialized
    /// envelope); empty strings when there is none or it cannot be read.</summary>
    public static (string DocumentId, string DocumentJson) ReadStoredDocument(string? envelopeJson)
    {
        if (string.IsNullOrWhiteSpace(envelopeJson)) return ("", "");
        try
        {
            using var doc = JsonDocument.Parse(envelopeJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return ("", "");
            var id = root.TryGetProperty("id", out var i) && i.ValueKind == JsonValueKind.String ? i.GetString() ?? "" : "";
            var body = root.TryGetProperty("payload", out var p) && p.ValueKind != JsonValueKind.Null ? p.GetRawText() : "";
            return (id, body);
        }
        catch (JsonException)
        {
            return ("", "");
        }
    }

    private static string Stamp(DateTimeOffset at)
        => at.ToUniversalTime().ToString("yyyy-MM-dd'T'HH:mm:ss.fffffff'Z'", CultureInfo.InvariantCulture);

    private static bool TryParse(string? value, out DateTimeOffset at)
        => DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture,
            DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out at);
}
