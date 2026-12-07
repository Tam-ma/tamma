using System.Text.Json;
using Tamma.Api.Services.RunnerChannel;
using Tamma.Data.Entities;

namespace Tamma.Api.Services.Actions.ShellReader;

/// <summary>
/// The shell commands Tamma could not read, from a tenant's runner tool-approval records (port
/// of Desktop's <c>scripts/unread-shell.py</c>, #584). A shell decision is watched when the
/// reading, or any part of it, is one of <see cref="WatchedActions"/>, when a part is one of the
/// reader's <see cref="Placeholders"/>, or when the reader failed. Decisions are grouped by
/// shape: each part's program (and subcommand), with the action and cause of each watched part.
/// The records hold no command text, so the shape is all there is to group by.
/// </summary>
public static class UnreadShellReport
{
    /// <summary>The reading actions that mean Tamma did not fully read the command.</summary>
    public static readonly IReadOnlyList<string> WatchedActions =
        new[] { "unknown", "shell.invalid", "shell.oversize", "shell.opaque", "shell.run" };

    /// <summary>The reader's placeholder part names.</summary>
    public static readonly IReadOnlyList<string> Placeholders =
        new[] { "<unread>", "<invalid>", "<size>", "<dynamic>", "<grammar_rejected>" };

    public sealed record ShapeCount(string Action, string Shape, int Count, DateTime LastSeenUtc);

    public sealed record Report(
        int ShellDecisions,
        IReadOnlyDictionary<string, int> Watched,
        IReadOnlyList<ShapeCount> Shapes);

    /// <summary>Build the report from <c>RUNNER.MESSAGE.RECEIVED</c> events; other events are skipped.</summary>
    public static Report Build(IEnumerable<DomainEvent> events)
    {
        ArgumentNullException.ThrowIfNull(events);
        var total = 0;
        var watched = new SortedDictionary<string, int>(StringComparer.Ordinal);
        var shapes = new Dictionary<(string Action, string Shape), (int Count, DateTime Last)>();
        foreach (var e in events)
        {
            if (e.Type != RunnerChannelEventTypes.MessageReceived || ReadingOf(e.Data) is not { } reading) continue;
            total++;
            var action = Text(reading, "actionId") ?? "unknown";
            var failure = Text(reading, "failure");
            var parts = reading.TryGetProperty("parts", out var p) && p.ValueKind == JsonValueKind.Array
                ? p.EnumerateArray().Where(x => x.ValueKind == JsonValueKind.Object).ToList()
                : new List<JsonElement>();
            if (failure is null && !WatchedActions.Contains(action) && !parts.Any(IsWatchedPart)) continue;

            var shape = failure is not null ? $"(the reader failed: {failure})"
                : parts.Count == 0 ? "(no parts)"
                : string.Join(" ; ", parts.Select(ShapeOf));
            watched[action] = watched.GetValueOrDefault(action) + 1;
            var key = (action, shape);
            var at = DateTime.SpecifyKind(e.CreatedAt, DateTimeKind.Utc);
            shapes[key] = shapes.TryGetValue(key, out var seen)
                ? (seen.Count + 1, at > seen.Last ? at : seen.Last)
                : (1, at);
        }
        return new Report(
            total,
            watched,
            shapes.Select(s => new ShapeCount(s.Key.Action, s.Key.Shape, s.Value.Count, s.Value.Last))
                .OrderByDescending(s => s.Count)
                .ThenBy(s => s.Action, StringComparer.Ordinal)
                .ThenBy(s => s.Shape, StringComparer.Ordinal)
                .ToList());
    }

    private static bool IsWatchedPart(JsonElement part) =>
        (Text(part, "actionId") is { } a && WatchedActions.Contains(a))
        || (Text(part, "command") is { } c && Placeholders.Contains(c));

    /// <summary><c>program[ subcommand]</c>, plus <c>=action(cause)</c> when the part is watched; the cause is the opaque cause, else what raised it, else the reader's reason.</summary>
    private static string ShapeOf(JsonElement part)
    {
        var name = Text(part, "command") ?? "?";
        if (Text(part, "subcommand") is { Length: > 0 } sub) name += " " + sub;
        if (IsWatchedPart(part))
            name += $"={Text(part, "actionId") ?? "?"}({Text(part, "opaqueCause") ?? Text(part, "raisedBy") ?? Text(part, "reason") ?? ""})";
        return name;
    }

    /// <summary>The <c>record.reading</c> object of a tool-approval message, or null.</summary>
    private static JsonElement? ReadingOf(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return null;
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || Text(root, "type") != RunnerToolApprovalHandler.MessageType
                || !root.TryGetProperty("record", out var record) || record.ValueKind != JsonValueKind.Object
                || !record.TryGetProperty("reading", out var reading) || reading.ValueKind != JsonValueKind.Object)
                return null;
            return reading.Clone();
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>A non-empty string field, else null (an empty string counts as absent, as in Desktop's script).</summary>
    private static string? Text(JsonElement obj, string name) =>
        obj.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String && v.GetString() is { Length: > 0 } s ? s : null;
}
