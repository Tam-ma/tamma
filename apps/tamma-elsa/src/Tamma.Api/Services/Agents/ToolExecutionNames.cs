namespace Tamma.Api.Services.Agents;

/// <summary>
/// What each tool name an agent offers runs as in the API's own tool loop.
///
/// <para>The shipped default personas (<see cref="DefaultAgentConfig"/>) name their tools the
/// Claude Code way. In the API, <c>Read</c> runs as <see cref="RepoRead"/>: the tenant's
/// repository, read through its platform API with the tenant's credentials. Nothing on the API
/// host is read.</para>
///
/// <para><c>Grep</c> and <c>Glob</c> run as nothing: there is no search through the platform API
/// yet, and the host's <c>search_code</c> must never stand in for one. <c>Write</c>, <c>Edit</c>
/// and <c>Bash</c> map to the host tools they used to run as, so that an agent still naming them
/// is refused, and recorded, rather than silently ignored. In SaaS, code is written in the
/// customer's GitHub Actions run, not in the API.</para>
///
/// <para>This is the execution map. It is separate from <c>ToolNameAliases</c>, which maps a
/// name to its catalog action for policy only.</para>
/// </summary>
public static class ToolExecutionNames
{
    /// <summary>The mediated, read-only repository tool (<c>GitReadTool</c>).</summary>
    public const string RepoRead = "git_read";

    /// <summary>
    /// The executors that act on the API host itself: its filesystem, its shell, its git and its
    /// test runner. They act on <c>ToolExecution:WorkspaceRoot</c>, else the process's working
    /// directory (the app). <see cref="HostToolAccess"/> decides when one may run.
    /// </summary>
    public static readonly IReadOnlySet<string> HostLocal = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        "file_read", "file_write", "search_code", "shell_execute", "git_operations", "run_tests",
    };

    /// <summary>The tools built per call from the tenant's own platform access.</summary>
    public static readonly IReadOnlySet<string> Mediated = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        RepoRead,
    };

    private static readonly Dictionary<string, string?> s_map = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Read"] = RepoRead,
        ["Grep"] = null,
        ["Glob"] = null,
        ["Write"] = "file_write",
        ["Edit"] = "file_write",
        ["Bash"] = "shell_execute",
    };

    /// <summary>
    /// The tool <paramref name="advertised"/> runs as in the API, or <c>null</c> when nothing
    /// in the API can run it. Any name not in the map is returned unchanged.
    /// </summary>
    public static string? ToApiTool(string advertised) =>
        s_map.TryGetValue(advertised, out var tool) ? tool : advertised;

    /// <summary>True when <paramref name="tool"/> (an API tool name) acts on the API host.</summary>
    public static bool IsHostLocal(string tool) => HostLocal.Contains(tool);
}
