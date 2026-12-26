using System.Text.Json;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Fail-closed safety policy for Part 1 automatic temporary-error retries (#912):
/// a step may be automatically retried after a temporary error ONLY when every one of its
/// calls is reading-only:
/// <list type="bullet">
///   <item><c>provider_turn</c>: explicit non-empty <c>allowed_tools</c> containing only reading tools (<c>read</c>, <c>grep</c>, <c>glob</c>, <c>git_read</c>, <c>forge_read</c>, <c>tracker_read</c>) — checked even when <c>read_only</c> is set.</item>
///   <item>Catalog calls (<c>verify_gate</c>, <c>git_action</c>, <c>forge_action</c>, <c>tracker_action</c>, <c>hygiene_action</c>, <c>project_probe</c>, etc.): explicitly marked as non-mutating (<c>Changes == false</c>) in the catalog.</item>
/// </list>
/// <c>edit</c>, <c>write</c>, <c>bash</c>, <c>push</c>, empty <c>exact_calls</c>, or unknown calls NEVER count as safe.
/// <c>stages[].safe_to_repeat</c> in flow data can only forbid (<c>false</c>), never allow a non-reading step.
/// </summary>
public static class SafeStepRetryPolicy
{
    private static readonly HashSet<string> s_readingOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "read",
        "grep",
        "glob",
        "git_read",
        "forge_read",
        "tracker_read",
    };

    /// <summary>True when <paramref name="toolName"/> is a pure reading tool (never <c>edit</c>, <c>write</c>, or <c>bash</c>).</summary>
    public static bool IsReadingTool(string? toolName)
        => !string.IsNullOrWhiteSpace(toolName) && s_readingOnlyTools.Contains(toolName.Trim());

    /// <summary>
    /// True ONLY when <paramref name="stageDeclaredSafe"/> is not <c>false</c> AND every call in the step
    /// is proven reading-only by the catalog/tool list. <c>stageDeclaredSafe == true</c> never bypasses the check.
    /// Fail-closed on <c>edit</c>, <c>write</c>, <c>bash</c>, empty calls, mutating catalog calls, or unreadable JSON.
    /// </summary>
    public static bool IsSafeToRepeat(
        string? stepJson,
        bool? stageDeclaredSafe = null,
        Func<string, string?, bool?>? callChangesLookup = null)
    {
        if (stageDeclaredSafe == false)
            return false;

        if (string.IsNullOrWhiteSpace(stepJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(stepJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            // Any step naming a top-level action_key is an external/mutating action.
            if (ReadString(root, "action_key") is not null)
                return false;

            var callCount = 0;

            if (root.TryGetProperty("exact_calls", out var exactCalls) && exactCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in exactCalls.EnumerateArray())
                {
                    callCount++;
                    if (!IsCallSafe(call, callChangesLookup))
                        return false;
                }
            }

            if (root.TryGetProperty("after_calls", out var afterCalls) && afterCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in afterCalls.EnumerateArray())
                {
                    callCount++;
                    if (!IsCallSafe(call, callChangesLookup))
                        return false;
                }
            }

            // Empty exact_calls / after_calls NEVER count as safe (e.g. DesktopTriagePolicy.CreateChildren/WriteLabels/Unmark).
            return callCount > 0;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// True when the receipt already reported success or an action as <c>done</c>:
    /// once a step reports <c>done</c> or <c>succeeded</c>, it must never be handed out again automatically.
    /// </summary>
    public static bool HasReportedDone(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            if (string.Equals(ReadString(root, "status"), "succeeded", StringComparison.Ordinal))
                return true;

            if (string.Equals(ReadString(root, "action_outcome"), "done", StringComparison.Ordinal))
                return true;

            if (root.TryGetProperty("calls", out var calls) && calls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in calls.EnumerateArray())
                {
                    if (call.ValueKind == JsonValueKind.Object
                        && string.Equals(ReadString(call, "status"), "done", StringComparison.Ordinal))
                        return true;
                }
            }

            return false;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsCallSafe(
        JsonElement call,
        Func<string, string?, bool?>? callChangesLookup)
    {
        if (call.ValueKind != JsonValueKind.Object)
            return false;

        var type = ReadString(call, "type");
        if (type is null)
            return false;

        if (string.Equals(type, "provider_turn", StringComparison.Ordinal))
        {
            // Always inspect allowed_tools even when read_only is set: non-empty reading-only tools only
            // (NO edit, write, or bash).
            if (!call.TryGetProperty("allowed_tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
                return false;

            var toolCount = 0;
            foreach (var tool in tools.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.String || !IsReadingTool(tool.GetString()))
                    return false;
                toolCount++;
            }
            return toolCount > 0;
        }

        if (callChangesLookup is null)
            return false;

        if (string.Equals(type, "verify_gate", StringComparison.Ordinal))
            return callChangesLookup(type, type) == false;

        if (string.Equals(type, "project_probe", StringComparison.Ordinal))
        {
            if (!call.TryGetProperty("probes", out var probes) || probes.ValueKind != JsonValueKind.Array)
                return false;

            var probeCount = 0;
            foreach (var probe in probes.EnumerateArray())
            {
                if (probe.ValueKind != JsonValueKind.String)
                    return false;
                var probeKey = probe.GetString()?.Trim();
                if (string.IsNullOrEmpty(probeKey) || callChangesLookup(type, probeKey) != false)
                    return false;
                probeCount++;
            }
            return probeCount > 0;
        }

        // Non-model call types (git_action, tracker_action, forge_action, hygiene_action, etc.):
        // ONLY safe when the activity catalog explicitly marks the call as Changes == false.
        var key = ReadString(call, "action_key")
            ?? ReadString(call, "action")
            ?? ReadString(call, "key");
        return key is not null && callChangesLookup(type, key) == false;
    }

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() is { Length: > 0 } s ? s : null
            : null;
}
