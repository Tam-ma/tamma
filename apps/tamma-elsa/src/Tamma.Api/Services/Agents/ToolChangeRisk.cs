using Tamma.Api.Services.Actions;
using Tamma.Core.Actions;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// Whether a tool call may change something (port of tamma-desktop #598, rounds 2 and 3). A
/// call whose tool loop ran such a tool and then failed is never run again, on the same
/// provider or another one: a new run would start the work over on a workspace the first run
/// already changed. Only a call the action catalog grades <see cref="ActionRisk.ReadOnly"/>
/// changes nothing; a name the catalog cannot resolve may change anything. <c>git_operations</c>
/// is graded by its subcommand, as the autonomy gate grades it (unreadable arguments grade as a
/// write). Pure.
/// </summary>
public static class ToolChangeRisk
{
    public static bool MayChange(string? toolName, string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(toolName)) return true;
        var name = toolName.Trim();
        ActionKey key;
        var resolved = string.Equals(name, "git_operations", StringComparison.OrdinalIgnoreCase)
            ? ToolNameAliases.TryResolveGit(CatalogDefaultToolLoopAutonomyGate.TryReadSubcommand(argumentsJson), out key)
            : ToolNameAliases.TryResolve(name, out key);
        return !resolved || !ActionCatalog.TryGet(key, out var descriptor) || descriptor is null
            || descriptor.Risk != ActionRisk.ReadOnly;
    }
}
