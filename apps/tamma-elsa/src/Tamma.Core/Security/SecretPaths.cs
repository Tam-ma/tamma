using System.Text.Json;

namespace Tamma.Core.Security;

/// <summary>
/// The shared list of secret file paths (<c>secret-paths.v1.json</c>, the same file Tamma
/// Desktop's <c>tamma-sensitive-paths</c> crate publishes) and a matcher over it.
///
/// <para>Path and file name only. Nothing here opens, stats or reads a file.</para>
/// </summary>
public static class SecretPaths
{
    public const int Version = 1;
    private const string ResourceName = "Tamma.Core.Security.Spec.secret-paths.v1.json";

    private static readonly Spec s_spec = Load();

    /// <summary><c>.gitignore</c> lines that cover the secret list.</summary>
    public static IReadOnlyList<string> GitignoreLines => s_spec.Gitignore;

    /// <summary>
    /// True when <paramref name="path"/> (repository-relative, <c>/</c> or <c>\</c> separated)
    /// names a secret file. <c>.env</c> templates and <c>*.pub</c> are never secret.
    /// </summary>
    public static bool IsSecret(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var parts = path.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries)
            .Where(p => p != ".")
            .Select(p => p.ToLowerInvariant())
            .ToArray();
        if (parts.Length == 0) return false;

        var name = parts[^1];
        if (s_spec.NeverSecretSuffixes.Any(name.EndsWith)) return false;
        if (s_spec.Templates.Contains(name)) return false;

        if (s_spec.Names.Contains(name)
            || s_spec.Prefixes.Any(name.StartsWith)
            || s_spec.Suffixes.Any(name.EndsWith)
            || (name.StartsWith(s_spec.ServiceAccountPrefix) && name.EndsWith(s_spec.ServiceAccountSuffix)))
            return true;

        for (var i = 0; i < parts.Length; i++)
        {
            if (s_spec.Dirs.Contains(parts[i])) return true;
            foreach (var rule in s_spec.DirFiles)
            {
                if (i + rule.Length > parts.Length) continue;
                var hit = true;
                for (var j = 0; j < rule.Length && hit; j++)
                    hit = rule[j] == "*" || rule[j] == parts[i + j];
                if (hit) return true;
            }
        }
        return false;
    }

    /// <summary>
    /// True when the list says <paramref name="path"/> is never secret, wherever it sits:
    /// an <c>.env</c> template or a <c>*.pub</c> public key.
    /// </summary>
    public static bool IsNeverSecret(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        var name = path.Replace('\\', '/').Split('/', StringSplitOptions.RemoveEmptyEntries).LastOrDefault()?.ToLowerInvariant();
        return name is not null && (s_spec.NeverSecretSuffixes.Any(name.EndsWith) || s_spec.Templates.Contains(name));
    }

    /// <summary>How many of <paramref name="paths"/> are secret files.</summary>
    public static int CountSecrets(IEnumerable<string?>? paths)
        => paths?.Count(IsSecret) ?? 0;

    private sealed record Spec(
        HashSet<string> Templates,
        string[] NeverSecretSuffixes,
        HashSet<string> Names,
        string[] Prefixes,
        string[] Suffixes,
        string ServiceAccountPrefix,
        string ServiceAccountSuffix,
        HashSet<string> Dirs,
        string[][] DirFiles,
        string[] Gitignore);

    private static Spec Load()
    {
        using var stream = typeof(SecretPaths).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"Embedded resource {ResourceName} is missing.");
        using var doc = JsonDocument.Parse(stream);
        if (doc.RootElement.GetProperty("version").GetInt32() != Version)
            throw new InvalidOperationException("secret-paths spec version mismatch.");
        var s = doc.RootElement.GetProperty("secret");

        static string[] List(JsonElement e) => e.EnumerateArray()
            .Select(x => x.GetString()!.ToLowerInvariant()).ToArray();

        var sa = s.GetProperty("service_account");
        return new Spec(
            List(s.GetProperty("templates")).ToHashSet(),
            List(s.GetProperty("never_secret_suffixes")),
            List(s.GetProperty("names")).ToHashSet(),
            List(s.GetProperty("prefixes")),
            List(s.GetProperty("suffixes")),
            sa.GetProperty("prefix").GetString()!.ToLowerInvariant(),
            sa.GetProperty("suffix").GetString()!.ToLowerInvariant(),
            List(s.GetProperty("dirs")).ToHashSet(),
            s.GetProperty("dir_files").EnumerateArray().Select(List).ToArray(),
            s.GetProperty("gitignore").EnumerateArray().Select(x => x.GetString()!).ToArray());
    }
}
