using System.Text.Json;

namespace Tamma.Activities.BrainCell;

/// <summary>
/// Fail-closed safety policy for Part 1 automatic temporary-error retries (#912):
/// a step may be automatically retried after a temporary error ONLY when it is a pure reading AI step
/// (<c>provider_turn</c>) whose <c>allowed_tools</c> are non-empty and all from
/// <c>{ read, grep, glob, git_read, forge_read, tracker_read }</c>, with no <c>after_calls</c>,
/// no <c>action_key</c>, no <c>safe_to_repeat: false</c>, and not a stage name Desktop dispatches specially.
///
/// <para>No catalog calls are automatically retried in Part 1 (<c>verify_gate</c> and <c>project_probe</c>
/// execute project code; <c>local_flow.run</c> prepares worktrees; git/forge/tracker/hygiene calls mutate state).
/// <c>edit</c>, <c>write</c>, <c>bash</c>, empty <c>exact_calls</c>, and unknown calls NEVER count as safe.</para>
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

    /// <summary>
    /// Stage names that Desktop dispatches to mutating local/tracker handlers by <c>stage_id</c>
    /// even when the wire step carries a <c>provider_turn</c> or empty <c>exact_calls</c>
    /// (verified against <c>Tam-ma/tamma-desktop</c> <c>v0.1.78</c>):
    /// <list type="bullet">
    ///   <item><c>sync</c> — <c>crates/tammad/src/brain_exec.rs:2603, 3891</c> (runs <c>sync_branch</c> on <c>provider_turn</c>).</item>
    ///   <item><c>triage.mark</c> — <c>crates/tammad/src/brain_exec.rs:2606, 3888</c>; <c>crates/tammad/src/brain_exec/triage.rs:226</c>; <c>crates/tamma-brain-client/src/triage.rs:141</c> (writes tracker label).</item>
    ///   <item><c>triage.unmark</c> — <c>crates/tammad/src/brain_exec.rs:2606, 3888</c>; <c>crates/tammad/src/brain_exec/triage.rs:227</c>; <c>crates/tamma-brain-client/src/triage.rs:141</c> (removes tracker label).</item>
    ///   <item><c>labels.write</c> — <c>crates/tammad/src/brain_exec.rs:2606, 3888</c>; <c>crates/tammad/src/brain_exec/triage.rs:228</c>; <c>crates/tamma-brain-client/src/triage.rs:141</c> (writes tracker labels).</item>
    ///   <item><c>split.create</c> — <c>crates/tammad/src/brain_exec.rs:2606, 3888</c>; <c>crates/tammad/src/brain_exec/triage.rs:229</c>; <c>crates/tamma-brain-client/src/triage.rs:141</c> (creates child tracker issues).</item>
    /// </list>
    /// </summary>
    public static readonly IReadOnlySet<string> ExcludedStageNames = new HashSet<string>(StringComparer.Ordinal)
    {
        "sync",
        "triage.mark",
        "triage.unmark",
        "labels.write",
        "split.create",
    };

    /// <summary>True when <paramref name="toolName"/> is a pure reading tool (never <c>edit</c>, <c>write</c>, or <c>bash</c>).</summary>
    public static bool IsReadingTool(string? toolName)
        => !string.IsNullOrWhiteSpace(toolName) && s_readingOnlyTools.Contains(toolName.Trim());

    /// <summary>
    /// True ONLY when <paramref name="stageDeclaredSafe"/> is not <c>false</c> AND the step is a pure
    /// reading <c>provider_turn</c> with no <c>after_calls</c>, no <c>action_key</c>, and a non-excluded <c>stage_id</c>.
    /// Fail-closed on any catalog call, <c>edit</c>/<c>write</c>/<c>bash</c>, empty calls, or unreadable JSON.
    /// </summary>
    public static bool IsSafeToRepeat(string? stepJson, bool? stageDeclaredSafe = null)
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

            if (ReadString(root, "stage_id") is { } stageId && ExcludedStageNames.Contains(stageId))
                return false;

            // Any step naming a top-level action_key is an external/mutating action.
            if (ReadString(root, "action_key") is not null)
                return false;

            // On the wire after_calls is a whole-number count of non-model calls run after the turn (BrainCellDtos.cs).
            // Any step with after_calls (> 0, or any non-null/non-zero value) is NOT reading-only.
            if (root.TryGetProperty("after_calls", out var afterCalls)
                && afterCalls.ValueKind != JsonValueKind.Null
                && !(afterCalls.ValueKind == JsonValueKind.Number && afterCalls.TryGetInt64(out var n) && n == 0))
                return false;

            if (!root.TryGetProperty("exact_calls", out var exactCalls) || exactCalls.ValueKind != JsonValueKind.Array)
                return false;

            var callCount = 0;
            foreach (var call in exactCalls.EnumerateArray())
            {
                callCount++;
                if (!IsReadingProviderTurn(call))
                    return false;
            }

            // Empty exact_calls NEVER count as safe.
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

    private static bool IsReadingProviderTurn(JsonElement call)
    {
        if (call.ValueKind != JsonValueKind.Object)
            return false;

        if (!string.Equals(ReadString(call, "type"), "provider_turn", StringComparison.Ordinal))
            return false;

        // Always inspect allowed_tools even when read_only is set: non-empty reading-only tools only.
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

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var prop) && prop.ValueKind == JsonValueKind.String
            ? prop.GetString()?.Trim() is { Length: > 0 } s ? s : null
            : null;
}
