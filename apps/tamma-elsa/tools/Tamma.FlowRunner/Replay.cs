using System.Text.Json.Nodes;

namespace Tamma.FlowRunner;

/// <summary>A recorded run: the start request, the client's replies and the steps' outcomes, from runner JSON lines.</summary>
public sealed record Recording(StartSpec Start, IReadOnlyList<ClientReply> Replies, IReadOnlyList<StepOutcome> Outcomes, StepOutcome? End, string? FlowId, string? FlowVersion,
    IReadOnlyList<ListedTargets> Listed)
{
    /// <summary>
    /// Reads a recording: the JSON lines a runner wrote (<c>dry-run</c>, <c>sandbox</c> or a cell
    /// trace in the same shape). Uses <c>run.started</c> (its <c>start</c>), every
    /// <c>client.reply</c>, the <c>targets</c> of every <c>bridge.fan_in</c>, every <c>stage.finished</c>, and <c>run.finished</c> when there is one. Lines of a second run (<c>run</c> =
    /// <c>"b"</c>) are ignored.
    /// </summary>
    public static Recording Parse(IEnumerable<string> lines)
    {
        StartSpec? start = null;
        StepOutcome? end = null;
        string? flowId = null, flowVersion = null;
        var replies = new List<ClientReply>();
        var outcomes = new List<StepOutcome>();
        var listed = new List<ListedTargets>();
        foreach (var raw in lines)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;
            if (JsonNode.Parse(raw) is not JsonObject line) continue;
            if (line["run"]?.GetValue<string>() is { } run && run != "a") continue;
            switch (line["type"]?.GetValue<string>())
            {
                case "run.started":
                    start ??= StartSpec.FromJson(line["start"] as JsonObject);
                    flowId ??= line["flow_id"]?.GetValue<string>();
                    flowVersion ??= line["flow_version"]?.GetValue<string>();
                    break;
                case "client.reply":
                    replies.Add(ClientReply.FromJson(line));
                    break;
                case "bridge.fan_in" when line.ContainsKey("targets"):
                    listed.Add(new ListedTargets(line["stage_id"]?.GetValue<string>() ?? "", line["targets"]?.GetValue<int>()));
                    break;
                case "stage.finished":
                    outcomes.Add(StepOutcome.From(line));
                    break;
                case "run.finished":
                    end = StepOutcome.EndOf(line);
                    break;
            }
        }
        if (start is null) throw new FormatException("the recording has no run.started line");
        return new Recording(start, replies, outcomes, end, flowId, flowVersion, listed);
    }
}

/// <summary>How many targets the child flow of a stage listed; null when the client did not say.</summary>
public sealed record ListedTargets(string StageId, int? Count);

/// <summary>One step's result: which activity, its n-th run in this flow, and the port it left by.</summary>
public sealed record StepOutcome(string ActivityId, string ActivityType, string Outcome)
{
    public static StepOutcome From(JsonObject line) => new(
        line["activity_id"]?.GetValue<string>() ?? "",
        line["activity_type"]?.GetValue<string>() ?? "",
        line["outcome"]?.GetValue<string>() ?? "");

    /// <summary>How the whole run ended (<c>status</c> and <c>detail</c> of its <c>run.finished</c>), compared like a step.</summary>
    public static StepOutcome EndOf(JsonObject line) => new(
        "run.finished", "", $"{line["status"]?.GetValue<string>()} {line["detail"]?.GetValue<string>()}".Trim());
}

/// <summary>Compares two step sequences activity by activity (the n-th run of each activity against the n-th run).</summary>
public static class OutcomeDiff
{
    public sealed record Difference(string ActivityId, int Occurrence, string? Expected, string? Actual, string? ExpectedType, string? ActualType);

    /// <summary>The steps' differences, plus how the runs ended when both ends are known and differ.</summary>
    public static IReadOnlyList<Difference> Compare(
        IReadOnlyList<StepOutcome> expected, StepOutcome? expectedEnd, IReadOnlyList<StepOutcome> actual, StepOutcome? actualEnd)
    {
        var diffs = Compare(expected, actual).ToList();
        if (expectedEnd is not null && actualEnd is not null && expectedEnd.Outcome != actualEnd.Outcome)
            diffs.Add(new Difference(expectedEnd.ActivityId, 1, expectedEnd.Outcome, actualEnd.Outcome, "", ""));
        return diffs;
    }

    public static IReadOnlyList<Difference> Compare(IReadOnlyList<StepOutcome> expected, IReadOnlyList<StepOutcome> actual)
    {
        var a = Keyed(expected);
        var b = Keyed(actual);
        var keys = a.Keys.Concat(b.Keys).Distinct().ToList();
        var order = keys
            .Select(k => (Key: k, Index: Math.Min(a.TryGetValue(k, out var x) ? x.Index : int.MaxValue, b.TryGetValue(k, out var y) ? y.Index : int.MaxValue)))
            .OrderBy(k => k.Index)
            .Select(k => k.Key);
        var diffs = new List<Difference>();
        foreach (var key in order)
        {
            a.TryGetValue(key, out var left);
            b.TryGetValue(key, out var right);
            if (left.Step is not null && right.Step is not null && left.Step.Outcome == right.Step.Outcome) continue;
            diffs.Add(new Difference(key.Id, key.N, left.Step?.Outcome, right.Step?.Outcome, left.Step?.ActivityType, right.Step?.ActivityType));
        }
        return diffs;
    }

    private static Dictionary<(string Id, int N), (StepOutcome? Step, int Index)> Keyed(IReadOnlyList<StepOutcome> steps)
    {
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        var keyed = new Dictionary<(string, int), (StepOutcome?, int)>();
        for (var i = 0; i < steps.Count; i++)
        {
            var n = seen[steps[i].ActivityId] = seen.GetValueOrDefault(steps[i].ActivityId) + 1;
            keyed[(steps[i].ActivityId, n)] = (steps[i], i);
        }
        return keyed;
    }

    public static JsonObject ToJson(Difference d, string expectedLabel, string actualLabel) => new()
    {
        ["activity_id"] = d.ActivityId,
        ["occurrence"] = d.Occurrence,
        ["activity_type"] = d.ActualType ?? d.ExpectedType,
        [expectedLabel] = d.Expected,
        [actualLabel] = d.Actual,
        ["kind"] = d.Expected is null ? $"only_in_{actualLabel}" : d.Actual is null ? $"only_in_{expectedLabel}" : "outcome_differs",
    };
}
