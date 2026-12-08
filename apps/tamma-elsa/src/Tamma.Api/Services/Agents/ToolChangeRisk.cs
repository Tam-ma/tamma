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

    /// <summary>The <c>git_operations</c> subcommands that reach outside the workspace.</summary>
    public static readonly IReadOnlySet<string> OutsideGitSubcommands =
        new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "push" };

    /// <summary>
    /// Whether a tool call may reach outside the workspace (port of tamma-desktop #621): push a
    /// branch, run a command whose effects Tamma cannot read, or anything it cannot name. A call
    /// that only reads, writes a file in the workspace (<c>file_write</c>), runs the project's
    /// tests (<c>run_tests</c>) or runs a local git subcommand stays inside. An attempt that only
    /// stayed inside may be handed to another provider when it stops for a used-up limit or a
    /// model that is not there; one that reached outside never is, or the next provider might
    /// do it again. <c>shell_execute</c> always counts as outside: its command is not read here,
    /// so the check errs on the side of stopping. Pure.
    /// </summary>
    public static bool ReachesOutside(string? toolName, string? argumentsJson)
    {
        if (!MayChange(toolName, argumentsJson)) return false;
        if (string.IsNullOrWhiteSpace(toolName)) return true;
        var name = toolName.Trim();
        if (string.Equals(name, "git_operations", StringComparison.OrdinalIgnoreCase))
        {
            var subcommand = CatalogDefaultToolLoopAutonomyGate.TryReadSubcommand(argumentsJson)?.Trim();
            return subcommand is null || OutsideGitSubcommands.Contains(subcommand)
                || !Enum.GetValues<GitSubcommand>().Any(g => string.Equals(g.ToWire(), subcommand, StringComparison.OrdinalIgnoreCase));
        }
        if (!ToolNameAliases.TryResolve(name, out var key)) return true;
        if (key == new ActionKey(ActionNamespace.Tool, ToolAction.FileWrite.ToWire())) return false;
        // run_tests runs a shell line: it stays inside only with the project's own test command
        // (no `command` of the model's) and a project or filter with nothing a shell acts on.
        if (key == new ActionKey(ActionNamespace.Tool, ToolAction.RunTests.ToWire())) return !IsPlainTestRun(argumentsJson);
        return true;
    }

    private static bool IsPlainTestRun(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return true;
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != System.Text.Json.JsonValueKind.Object) return false;
            foreach (var p in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(p.Name, "command", StringComparison.OrdinalIgnoreCase)) return false;
                if (p.Value.ValueKind == System.Text.Json.JsonValueKind.String
                    && p.Value.GetString()!.IndexOfAny(ShellChars) >= 0) return false;
            }
            return true;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    private static readonly char[] ShellChars = { ';', '&', '|', '`', '$', '>', '<', '\n', '\r', '(', ')', '\\', '"', '\'' };
}
