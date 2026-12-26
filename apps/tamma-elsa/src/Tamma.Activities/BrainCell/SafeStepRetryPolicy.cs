using System.Text.Json;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Fail-closed safety policy for Part 1 automatic temporary-error retries (#912):
/// a step may be automatically retried after a temporary error ONLY when it certainly has no
/// effect outside the computer's working copy:
/// <list type="bullet">
///   <item>Explicitly declared <c>safe_to_repeat: true</c> in the flow's stage spec (and not <c>false</c>); OR</item>
///   <item>Every call in the step is a read-only / local worktree call marked as non-mutating (<c>Changes == false</c>) in the catalog.</item>
/// </list>
/// Empty <c>exact_calls</c> (e.g. triage issue/label stages) and <c>bash</c> (e.g. cycle commit/merge turns)
/// NEVER count as safe. Any step that is not proven safe behaves on a temporary error as it does today
/// (question or stop, with <c>reason_code</c> and <c>retry_after_ms</c> preserved) with no automatic repeat.
/// </summary>
public static class SafeStepRetryPolicy
{
    private static readonly HashSet<string> s_localOnlyTools = new(StringComparer.OrdinalIgnoreCase)
    {
        "read",
        "grep",
        "glob",
        "edit",
        "write",
    };

    /// <summary>
    /// True ONLY when the step is declared safe to repeat or every call in the step is proven
    /// read-only / local to the computer's working copy. Fail-closed on empty calls, <c>bash</c>,
    /// mutating catalog calls, or unreadable JSON.
    /// </summary>
    public static bool IsSafeToRepeat(
        string? stepJson,
        bool? stageDeclaredSafe = null,
        Func<string, string?, bool?>? callChangesLookup = null)
    {
        if (stageDeclaredSafe == false)
            return false;
        if (stageDeclaredSafe == true)
            return true;

        if (string.IsNullOrWhiteSpace(stepJson))
            return false;

        try
        {
            using var doc = JsonDocument.Parse(stepJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return false;

            // Any step naming a top-level action_key is an external/mutating action unless explicitly declared safe.
            if (ReadString(root, "action_key") is not null)
                return false;

            var readOnlyTurn = root.TryGetProperty("read_only", out var ro) && ro.ValueKind == JsonValueKind.True;
            var callCount = 0;

            if (root.TryGetProperty("exact_calls", out var exactCalls) && exactCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in exactCalls.EnumerateArray())
                {
                    callCount++;
                    if (!IsCallSafe(call, readOnlyTurn, callChangesLookup))
                        return false;
                }
            }

            if (root.TryGetProperty("after_calls", out var afterCalls) && afterCalls.ValueKind == JsonValueKind.Array)
            {
                foreach (var call in afterCalls.EnumerateArray())
                {
                    callCount++;
                    if (!IsCallSafe(call, readOnlyTurn: false, callChangesLookup))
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
        bool readOnlyTurn,
        Func<string, string?, bool?>? callChangesLookup)
    {
        if (call.ValueKind != JsonValueKind.Object)
            return false;

        var type = ReadString(call, "type");
        if (type is null)
            return false;

        if (string.Equals(type, "verify_gate", StringComparison.Ordinal))
            return true;

        if (string.Equals(type, "provider_turn", StringComparison.Ordinal))
        {
            if (readOnlyTurn)
                return true;

            // Must declare allowed_tools explicitly, non-empty, and contain ONLY read/local worktree tools (NO bash!).
            if (!call.TryGetProperty("allowed_tools", out var tools) || tools.ValueKind != JsonValueKind.Array)
                return false;

            var toolCount = 0;
            foreach (var tool in tools.EnumerateArray())
            {
                if (tool.ValueKind != JsonValueKind.String)
                    return false;
                var name = tool.GetString()?.Trim();
                if (string.IsNullOrEmpty(name) || !s_localOnlyTools.Contains(name))
                    return false;
                toolCount++;
            }
            return toolCount > 0;
        }

        // Non-model call types (git_action, tracker_action, forge_action, hygiene_action, project_probe, etc.):
        // ONLY safe when the activity catalog explicitly marks the call as Changes == false.
        var key = ReadString(call, "action_key")
            ?? ReadString(call, "action")
            ?? ReadString(call, "key");
        if (key is null || callChangesLookup is null)
            return false;

        return callChangesLookup(type, key) == false;
    }

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() is { Length: > 0 } s ? s : null
            : null;
}
