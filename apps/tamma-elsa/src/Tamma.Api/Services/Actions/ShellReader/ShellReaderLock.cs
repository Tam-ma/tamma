using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Tamma.Api.Services.Actions.ShellReader;

/// <summary>
/// The reader pinned in <c>apps/tamma-elsa/shell-reader.lock</c> (embedded in the API): its
/// version and, for this server's platform, the SHA-256 of the <c>tamma-shell-reader</c>
/// binary. Unpinned (no version) means no reader. A pinned lock with no binary hash for this
/// platform, or a malformed one, is still pinned: the reader then fails closed.
/// </summary>
public sealed record ShellReaderLock(int Protocol, string? Version, string? BinarySha256)
{
    public const string ResourceName = "shell-reader.lock";

    public static readonly ShellReaderLock Unpinned = new(1, null, null);

    public bool IsPinned => !string.IsNullOrEmpty(Version);

    /// <summary>The platform key this server's assets use (<c>linux-x64</c>, <c>linux-arm64</c>).</summary>
    public static string CurrentPlatform =>
        RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "linux-arm64" : "linux-x64";

    /// <summary>The lock embedded in this build.</summary>
    public static ShellReaderLock Embedded()
    {
        using var stream = typeof(ShellReaderLock).Assembly.GetManifestResourceStream(ResourceName)
            ?? throw new InvalidOperationException($"The embedded {ResourceName} is missing from Tamma.Api.");
        using var reader = new StreamReader(stream);
        return Parse(reader.ReadToEnd(), CurrentPlatform);
    }

    /// <summary>Parse a lock's text for one platform. Comments start with <c>#</c>; the last value of a key wins.</summary>
    public static ShellReaderLock Parse(string text, string platform)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') continue;
            var eq = line.IndexOf('=');
            if (eq <= 0) continue;
            values[line[..eq].Trim()] = line[(eq + 1)..].Trim();
        }
        var protocol = values.TryGetValue("protocol", out var p) && int.TryParse(p, out var n) ? n : 0;
        var version = values.TryGetValue("version", out var v) && v.Length > 0 ? v : null;
        var sha = values.TryGetValue($"{platform}.binary_sha256", out var h) && Sha256Pattern.IsMatch(h) ? h : null;
        return new ShellReaderLock(protocol, version, sha);
    }

    private static readonly Regex Sha256Pattern = new("^[0-9a-f]{64}$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
}

/// <summary>
/// <c>ShellReader</c> configuration. <see cref="Path"/> is where the image puts the pinned
/// binary; <see cref="BudgetMs"/> is the most one reading may take, queueing included (Desktop's
/// 100 ms for an automated answer); <see cref="StartBudgetMs"/> is the most a start, with its
/// ready line, may take; <see cref="JudgeBudgetMs"/> is the most a judge request may take.
/// </summary>
public sealed class ShellReaderOptions
{
    public const string Section = "ShellReader";

    public string Path { get; set; } = "/opt/tamma/shell-reader/tamma-shell-reader";

    public int BudgetMs { get; set; } = 100;

    public int StartBudgetMs { get; set; } = 3000;

    /// <summary>The most one judge request to the reader (#587's prompt or reply check) may take.</summary>
    public int JudgeBudgetMs { get; set; } = 1000;
}
