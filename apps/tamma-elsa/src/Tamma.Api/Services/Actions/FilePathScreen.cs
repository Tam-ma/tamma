using System.Text.Json;

namespace Tamma.Api.Services.Actions;

/// <summary>
/// Grades a file tool call by the path it touches, at the tool-loop gate (both the server's
/// tool loop and the runner agent's calls over the channel), as Tamma Desktop's action matrix
/// does (<c>fs.read.secrets</c>, <c>fs.write.agent_permissions</c>):
/// <list type="bullet">
///   <item>a read of secret material (an <c>.env</c> file, a credential file, a private key,
///   a process's environment under <c>/proc</c>) is <c>effect:secret.read</c> (level 90), not a
///   file read (level 5), so a read key cannot leave through a web read the dial allows;</item>
///   <item>a write to the files that decide what an agent runs unasked (<c>.claude/</c>, the
///   other agents' config folders, <c>.mcp.json</c>, <c>.tamma/config.json</c>) is
///   <c>effect:fs.write.agent-permissions</c> (level 100), not a file write (level 25): those
///   files hold hooks, subagents, skills and the test command, which run without a tool call
///   Tamma sees.</item>
/// </list>
/// Paths are matched by their segments, wherever they sit (the home folder is not known here).
/// </summary>
public static class FilePathScreen
{
    /// <summary>The arguments a file tool names its path in.</summary>
    private static readonly string[] PathFields = ["file_path", "path", "notebook_path"];

    private static readonly string[] SecretDirs = [".ssh", ".aws", ".azure", ".gnupg", ".password-store", ".kube"];
    private static readonly string[] SecretFiles = [".npmrc", ".netrc", ".git-credentials", ".pypirc"];
    private static readonly string[] AgentDirs = [".claude", ".codex", ".cursor", ".gemini", ".grok", ".opencode"];
    private static readonly string[] AgentFiles = [".mcp.json", "opencode.json"];

    /// <summary>True when any path the call names is secret material.</summary>
    public static bool ReadsSecret(string? argumentsJson) => Paths(argumentsJson).Any(IsSecretPath);

    /// <summary>True when any path the call names is an agent's permissions or config.</summary>
    public static bool WritesAgentPermissions(string? argumentsJson) => Paths(argumentsJson).Any(IsAgentPermissionsPath);

    internal static bool IsSecretPath(string path)
    {
        var p = Normalize(path);
        if (p == "/proc" || p.StartsWith("/proc/", StringComparison.Ordinal)) return true;
        if (p == "/run/secrets" || p.StartsWith("/run/secrets/", StringComparison.Ordinal)) return true;
        var segments = Segments(p);
        if (segments.Length == 0) return false;
        if (segments.Any(s => SecretDirs.Contains(s, StringComparer.OrdinalIgnoreCase))) return true;
        for (var i = 0; i + 1 < segments.Length; i++)
        {
            // ~/.config/gcloud/**, ~/.config/gh/**, ~/.docker/config.json, ~/.cargo/credentials*
            if (segments[i].Equals(".config", StringComparison.OrdinalIgnoreCase)
                && (segments[i + 1].Equals("gcloud", StringComparison.OrdinalIgnoreCase)
                    || segments[i + 1].Equals("gh", StringComparison.OrdinalIgnoreCase))) return true;
        }
        var name = segments[^1];
        var parent = segments.Length > 1 ? segments[^2] : string.Empty;
        if (name.Equals(".env", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.StartsWith(".env.", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".example", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".sample", StringComparison.OrdinalIgnoreCase)
            && !name.EndsWith(".template", StringComparison.OrdinalIgnoreCase)) return true;
        if (name.EndsWith(".pem", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith(".key", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("id_rsa", StringComparison.OrdinalIgnoreCase)
            || name.StartsWith("id_ed25519", StringComparison.OrdinalIgnoreCase)) return true;
        if (parent.Equals(".docker", StringComparison.OrdinalIgnoreCase) && name.Equals("config.json", StringComparison.OrdinalIgnoreCase)) return true;
        if (parent.Equals(".cargo", StringComparison.OrdinalIgnoreCase) && name.StartsWith("credentials", StringComparison.OrdinalIgnoreCase)) return true;
        return SecretFiles.Contains(name, StringComparer.OrdinalIgnoreCase);
    }

    internal static bool IsAgentPermissionsPath(string path)
    {
        var segments = Segments(Normalize(path));
        if (segments.Length == 0) return false;
        return segments.Any(s => AgentDirs.Contains(s, StringComparer.OrdinalIgnoreCase))
            || AgentFiles.Contains(segments[^1], StringComparer.OrdinalIgnoreCase)
            // Tamma's own config holds the test command the runner runs. The rest of .tamma/
            // is the agent's reports (report.json, conflicts.json), which it is told to write.
            || (segments.Length > 1 && segments[^2].Equals(".tamma", StringComparison.OrdinalIgnoreCase)
                && segments[^1].Equals("config.json", StringComparison.OrdinalIgnoreCase));
    }

    private static string Normalize(string path) => path.Trim().Replace('\\', '/');

    private static string[] Segments(string path) =>
        path.Split('/', StringSplitOptions.RemoveEmptyEntries).Where(s => s != ".").ToArray();

    private static IEnumerable<string> Paths(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) yield break;
        JsonDocument doc;
        try { doc = JsonDocument.Parse(argumentsJson); }
        catch (JsonException) { yield break; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Object) yield break;
            foreach (var field in PathFields)
            {
                if (doc.RootElement.TryGetProperty(field, out var v) && v.ValueKind == JsonValueKind.String
                    && v.GetString() is { Length: > 0 } s)
                    yield return s;
            }
        }
    }
}
