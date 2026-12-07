using Tamma.Api.Services.Actions;
using Tamma.Core.Actions;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Whether a tool call may change something (port of tamma-desktop #598, rounds 2 and 3). A
/// call whose tool loop ran such a tool and then failed is never run again, on the same
/// provider or another one: a new run would start the work over on a workspace the first run
/// already changed. Only a call the action catalog grades <see cref="ActionRisk.ReadOnly"/>
/// changes nothing; a name the catalog cannot resolve may change anything. <c>git_operations</c>
/// changes nothing only for a subcommand that only reads (<see cref="ReadOnlyGitSubcommands"/>):
/// the autonomy gate grades <c>branch</c> and <c>fetch</c> as reads because they never reach the
/// remote, but they create, delete or move local refs, which a second run would trip over.
/// Unreadable arguments may change anything. Pure.
/// </summary>
public static class ToolChangeRisk
{
    /// <summary>The <c>git_operations</c> subcommands that only read the repository.</summary>
    public static readonly IReadOnlySet<string> ReadOnlyGitSubcommands =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "status", "diff", "log", "show", "rev-parse", "ls-files" };

    public static bool MayChange(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return true;
        var name = toolName.Trim();
        if (string.Equals(name, "git_operations", StringComparison.OrdinalIgnoreCase))
        {
            var subcommand = CatalogDefaultToolLoopAutonomyGate.TryReadSubcommand(argumentsJson)?.Trim();
            return subcommand is null || !ReadOnlyGitSubcommands.Contains(subcommand);
        }
        return !ToolNameAliases.TryResolve(name, out var key) || !ActionCatalog.TryGet(key, out var descriptor)
            || descriptor is null || descriptor.Risk != ActionRisk.ReadOnly;
    }
}
