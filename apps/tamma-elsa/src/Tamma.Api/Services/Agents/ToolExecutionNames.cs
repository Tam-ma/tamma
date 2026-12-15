namespace Tamma.Api.Services.Agents;

/// <summary>
/// The registry name each Claude Code tool name runs as in the API's own tool loop.
///
/// <para>The shipped default personas (<see cref="DefaultAgentConfig"/>) name their tools the
/// Claude Code way (<c>Read</c>, <c>Write</c>, <c>Edit</c>, <c>Bash</c>, <c>Grep</c>, <c>Glob</c>),
/// which the Claude Code runner uses as they are. The API's executors are keyed on registry names
/// (<c>file_read</c>, <c>file_write</c>, <c>shell_execute</c>, <c>search_code</c>), so offering the
/// Claude Code names there gave the model tools that failed with "Unknown tool".
/// <c>ManagedAgent.ToResolvedTools</c> offers the registry name instead, with its executor's
/// description and schema.</para>
///
/// <para>This is the execution map. It is separate from <c>ToolNameAliases</c>, which maps a
/// name to its catalog action for policy only. The autonomy gate still decides every call:
/// <c>shell_execute</c>, for example, runs only at the dial its catalog level allows.</para>
/// </summary>
public static class ToolExecutionNames
{
    private static readonly Dictionary<string, string> s_map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Read"] = "file_read",
        ["Write"] = "file_write",
        ["Edit"] = "file_write",
        ["Bash"] = "shell_execute",
        ["Grep"] = "search_code",
        ["Glob"] = "search_code",
    };

    /// <summary>The registry name <paramref name="advertised"/> runs as; any other name is returned unchanged.</summary>
    public static string ToExecutorName(string advertised) =>
        s_map.TryGetValue(advertised, out var executor) ? executor : advertised;
}
