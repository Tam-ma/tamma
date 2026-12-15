using Microsoft.Extensions.Logging.Abstractions;
using Tamma.Activities.LlmCall.Models;
using Tamma.Activities.LlmCall.Tools;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Decides whether a host-local tool (<see cref="ToolExecutionNames.HostLocal"/>) may run for a
/// call. Those tools act on the API host itself, so they fail closed:
/// <list type="bullet">
/// <item>never for a tenant's agent (a default persona, a custom or private agent, or a call's
/// own tool list). A tenant's model can be steered by untrusted text (an issue body), and the
/// autonomy dial is the tenant's own setting, so it is no guard here;</item>
/// <item>never when <c>ToolExecution:WorkspaceRoot</c> is unset, since the tools then act on the
/// process's working directory, the app;</item>
/// <item>never when the workspace is the app directory, inside it, or contains it.</item>
/// </list>
/// </summary>
public static class HostToolAccess
{
    /// <summary>Refusal reasons, as written to <see cref="AgentRunEventTypes.ToolRefused"/>.</summary>
    public const string TenantAgent = "tenant_agent";
    public const string WorkspaceRootUnset = "workspace_root_unset";
    public const string WorkspaceRootIsApp = "workspace_root_overlaps_app";
    /// <summary>A tenant's agent named a tool that is not a mediated tool.</summary>
    public const string NotMediated = "not_mediated_for_tenant";
    /// <summary><c>git_read</c> was asked for a repository other than the run's.</summary>
    public const string OtherRepository = "repository_not_the_runs";

    /// <summary>
    /// The reason a host-local tool is refused, or <c>null</c> when it may run.
    /// <paramref name="appDirectories"/> are the directories the app runs from
    /// (<see cref="AppContext.BaseDirectory"/> and the working directory).
    /// </summary>
    public static string? Refusal(Guid? tenantId, string? workspaceRoot, IEnumerable<string> appDirectories)
    {
        if (tenantId is { } t && t != Guid.Empty)
        {
            return TenantAgent;
        }
        if (string.IsNullOrWhiteSpace(workspaceRoot))
        {
            return WorkspaceRootUnset;
        }

        var workspace = Normalize(workspaceRoot);
        foreach (var dir in appDirectories)
        {
            if (string.IsNullOrWhiteSpace(dir))
            {
                continue;
            }
            var app = Normalize(dir);
            if (IsSameOrUnder(workspace, app) || IsSameOrUnder(app, workspace))
            {
                return WorkspaceRootIsApp;
            }
        }
        return null;
    }

    /// <summary>The directories the running app occupies.</summary>
    public static IReadOnlyList<string> CurrentAppDirectories() =>
        new[] { AppContext.BaseDirectory, Environment.CurrentDirectory };

    private static string Normalize(string path)
    {
        // The root ("/") keeps its separator when trimmed, so add one only when missing.
        var full = Path.TrimEndingDirectorySeparator(RealPath(path));
        return Path.EndsInDirectorySeparator(full) ? full : full + Path.DirectorySeparatorChar;
    }

    /// <summary>
    /// The path with every symbolic link along it resolved, so a link pointing into the app
    /// cannot pass for a separate workspace. Parts that do not exist are kept as written.
    /// </summary>
    internal static string RealPath(string path)
    {
        var full = Path.GetFullPath(path);
        var root = Path.GetPathRoot(full) ?? "";
        var current = root;
        foreach (var part in full[root.Length..].Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            FileSystemInfo info = Directory.Exists(current) ? new DirectoryInfo(current) : new FileInfo(current);
            if (info.LinkTarget is not null)
            {
                try
                {
                    var target = info.ResolveLinkTarget(returnFinalTarget: true);
                    if (target is not null)
                    {
                        current = RealPath(target.FullName);
                    }
                }
                catch (IOException)
                {
                    // A broken or looping link: compare the path as written.
                }
            }
        }
        return current.Length == 0 ? full : current;
    }

    private static bool IsSameOrUnder(string path, string root) =>
        path.StartsWith(root, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
}

/// <summary>Builds the read-only repository tool for one tenant's call.</summary>
public interface IRepoReadToolFactory
{
    /// <summary>
    /// A <c>git_read</c> executor scoped to <paramref name="tenantId"/> and pinned to
    /// <paramref name="repository"/> (<c>owner/repo</c>): a call for any other repository is
    /// refused and recorded. Null when <paramref name="repository"/> is not a valid
    /// <c>owner/repo</c>: a call with no repository gets no repository tool.
    /// </summary>
    IToolExecutor? Create(Guid tenantId, string? repository, string correlationId, string? issueId);
}

/// <summary>A tool the call named that will not run, and why.</summary>
public sealed record RefusedTool(string Name, string RunsAs, string Reason);

/// <summary>
/// The tools one call offers, and the registry its tool calls run against. The registry holds
/// only the offered tools, so a tool the model names without being offered it finds no executor,
/// whatever the autonomy dial says.
/// </summary>
public sealed class AgentToolSet
{
    private AgentToolSet(IReadOnlyList<ResolvedTool> offered, IToolExecutorRegistry registry,
        IReadOnlyList<RefusedTool> refused, IReadOnlyList<string> unbacked)
    {
        Offered = offered;
        Registry = registry;
        Refused = refused;
        Unbacked = unbacked;
    }

    public IReadOnlyList<ResolvedTool> Offered { get; }
    public IToolExecutorRegistry Registry { get; }

    /// <summary>Tools refused by policy (host-local). Each is recorded as an audit event.</summary>
    public IReadOnlyList<RefusedTool> Refused { get; }

    /// <summary>Names that nothing in the API can run (offered as bare entries, or not at all).</summary>
    public IReadOnlyList<string> Unbacked { get; }

    /// <summary>
    /// Build the set for one call. <paramref name="hostRegistry"/> holds the singleton executors;
    /// a host-local one is taken only when <see cref="HostToolAccess.Refusal"/> allows it.
    /// <c>git_read</c> is built by <paramref name="repoRead"/> for the tenant.
    /// </summary>
    public static AgentToolSet Build(
        IReadOnlyList<string> names,
        Guid? tenantId,
        string correlationId,
        string? issueId,
        string? repository,
        IToolExecutorRegistry? hostRegistry,
        IRepoReadToolFactory? repoRead,
        string? workspaceRoot,
        IEnumerable<string> appDirectories)
    {
        var host = hostRegistry?.GetAll()
            .ToDictionary(e => e.ToolName, e => e, StringComparer.OrdinalIgnoreCase)
            ?? new Dictionary<string, IToolExecutor>(StringComparer.OrdinalIgnoreCase);
        var appDirs = appDirectories.ToArray();

        var executors = new List<IToolExecutor>();
        var offered = new List<ResolvedTool>();
        var refused = new List<RefusedTool>();
        var unbacked = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var name in names)
        {
            var tool = ToolExecutionNames.ToApiTool(name);
            if (tool is null)
            {
                unbacked.Add(name);
                continue;
            }
            if (!seen.Add(tool))
            {
                continue; // Edit and Write both run as file_write: one decision per tool.
            }

            IToolExecutor? executor = null;
            if (ToolExecutionNames.IsHostLocal(tool))
            {
                var reason = HostToolAccess.Refusal(tenantId, workspaceRoot, appDirs);
                if (reason is not null)
                {
                    refused.Add(new RefusedTool(name, tool, reason));
                    continue;
                }
                host.TryGetValue(tool, out executor);
            }
            else if (ToolExecutionNames.Mediated.Contains(tool))
            {
                if (tenantId is { } t && t != Guid.Empty && repoRead is not null)
                {
                    executor = repoRead.Create(t, repository, correlationId, issueId);
                }
                if (executor is null)
                {
                    // No tenant, no factory, or no repository for the run: no repository tool,
                    // not even a bare entry the model could reach for.
                    unbacked.Add(name);
                    continue;
                }
            }
            else if (tenantId is { } tenant && tenant != Guid.Empty)
            {
                // An allow-list, not a deny-list: a tenant's agent gets mediated tools only.
                // Any other registered tool, including one added later, is refused.
                refused.Add(new RefusedTool(name, tool, HostToolAccess.NotMediated));
                continue;
            }
            else
            {
                host.TryGetValue(tool, out executor);
            }

            if (executor is null)
            {
                // Kept as a bare entry (the model sees the agent's named capability), but the
                // registry has nothing to run under it.
                unbacked.Add(name);
                offered.Add(new ResolvedTool { Name = tool });
                continue;
            }

            executors.Add(executor);
            offered.Add(new ResolvedTool
            {
                // The executor's canonical spelling; every later comparison ignores case.
                Name = executor.ToolName,
                Description = executor.Description,
                InputSchema = executor.InputSchema,
            });
        }

        var registry = new ToolExecutorRegistry(executors, NullLogger<ToolExecutorRegistry>.Instance);
        return new AgentToolSet(offered, registry, refused, unbacked);
    }
}
