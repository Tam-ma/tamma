using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.Core.Release;

/// <summary>
/// The fixed rules of the <c>release</c> flow: read the last version, pick the bump from the
/// commits, let the project_manager raise it (never lower it), and read the plan reply. No I/O,
/// so every rule is unit-tested directly.
/// </summary>
public static class ReleasePlan
{
    public const string Major = "major";
    public const string Minor = "minor";
    public const string Patch = "patch";

    /// <summary>Open issues with this label block a release. Humans or other flows set it.</summary>
    public const string BlockerLabel = "tamma:release-blocker";

    /// <summary>The version a repo's first release gets (with a minor or patch bump).</summary>
    public static readonly SemVersion FirstVersion = new(0, 1, 0);

    private static readonly Regex SemVer = new(
        @"^v?(?<major>0|[1-9]\d*)\.(?<minor>0|[1-9]\d*)\.(?<patch>0|[1-9]\d*)$",
        RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    // "feat!: ..." / "fix(api)!: ..." — the conventional-commit breaking marker.
    private static readonly Regex BreakingSubject = new(
        @"^[A-Za-z]+(\([^)]*\))?!:", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private static readonly Regex FeatureSubject = new(
        @"^feat(\([^)]*\))?:", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase, TimeSpan.FromSeconds(1));

    public sealed record SemVersion(int Major, int Minor, int Patch)
    {
        public override string ToString()
            => string.Create(CultureInfo.InvariantCulture, $"{Major}.{Minor}.{Patch}");

        public string Tag => "v" + ToString();
    }

    /// <summary>The project_manager's reply, after the rules are applied.</summary>
    public sealed record PlanReply(string Bump, IReadOnlyList<string> Blockers, string Summary);

    /// <summary>Reads <c>v1.2.3</c> or <c>1.2.3</c>. Anything else is null.</summary>
    public static SemVersion? ParseVersion(string? tag)
    {
        if (string.IsNullOrWhiteSpace(tag)) return null;
        var m = SemVer.Match(tag.Trim());
        if (!m.Success) return null;
        return int.TryParse(m.Groups["major"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var major)
               && int.TryParse(m.Groups["minor"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var minor)
               && int.TryParse(m.Groups["patch"].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var patch)
            ? new SemVersion(major, minor, patch)
            : null;
    }

    /// <summary>A known bump word, lower case, or null.</summary>
    public static string? NormalizeBump(string? bump)
    {
        var b = bump?.Trim().ToLowerInvariant();
        return b is Major or Minor or Patch ? b : null;
    }

    private static int Rank(string? bump) => NormalizeBump(bump) switch
    {
        Major => 3,
        Minor => 2,
        Patch => 1,
        _ => 0,
    };

    /// <summary>The larger of the bumps given. Unknown values count as nothing; none at all is patch.</summary>
    public static string Max(params string?[] bumps)
    {
        var best = Patch;
        foreach (var b in bumps)
            if (Rank(b) > Rank(best)) best = NormalizeBump(b)!;
        return best;
    }

    /// <summary>
    /// The bump the commits call for: a breaking change (<c>type!:</c> or a
    /// <c>BREAKING CHANGE</c> line) is major, any <c>feat</c> is minor, anything else is patch.
    /// </summary>
    public static string BumpFromCommits(IEnumerable<string> commitMessages)
    {
        var bump = Patch;
        foreach (var message in commitMessages)
        {
            if (string.IsNullOrWhiteSpace(message)) continue;
            var subject = message.Split('\n', 2)[0].Trim();
            if (BreakingSubject.IsMatch(subject)
                || message.Contains("BREAKING CHANGE", StringComparison.Ordinal)
                || message.Contains("BREAKING-CHANGE", StringComparison.Ordinal))
                return Major;
            if (FeatureSubject.IsMatch(subject)) bump = Minor;
        }
        return bump;
    }

    /// <summary>The next version. No previous release starts at <see cref="FirstVersion"/>
    /// (or 1.0.0 for a major bump).</summary>
    public static SemVersion Next(SemVersion? last, string bump)
    {
        var b = NormalizeBump(bump) ?? Patch;
        if (last is null) return b == Major ? new SemVersion(1, 0, 0) : FirstVersion;
        return b switch
        {
            Major => new SemVersion(last.Major + 1, 0, 0),
            Minor => new SemVersion(last.Major, last.Minor + 1, 0),
            _ => new SemVersion(last.Major, last.Minor, last.Patch + 1),
        };
    }

    /// <summary>The branch the release work lands on.</summary>
    public static string BranchName(SemVersion version) => $"tamma/release-{version.Tag}";

    /// <summary>
    /// Reads the project_manager/coordinate-release reply (the last JSON object in it):
    /// <c>{"bump": "...", "blockers": [...], "summary": "..."}</c>. The bump can only raise
    /// <paramref name="ruleBump"/>. Null when the reply has no readable JSON object or no
    /// known bump, or blockers that are not a list of strings: the flow fails closed.
    /// </summary>
    public static PlanReply? ParsePlan(string? reply, string ruleBump)
    {
        var json = LastJsonObject(reply);
        if (json is null) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            var bump = root.TryGetProperty("bump", out var b) && b.ValueKind == JsonValueKind.String
                ? NormalizeBump(b.GetString())
                : null;
            if (bump is null) return null;

            // A blockers field that is not a list of strings is unreadable, never "no blockers".
            var blockers = new List<string>();
            if (root.TryGetProperty("blockers", out var bl) && bl.ValueKind != JsonValueKind.Null)
            {
                if (bl.ValueKind != JsonValueKind.Array) return null;
                foreach (var item in bl.EnumerateArray())
                {
                    if (item.ValueKind != JsonValueKind.String) return null;
                    if (!string.IsNullOrWhiteSpace(item.GetString())) blockers.Add(item.GetString()!.Trim());
                }
            }

            var summary = root.TryGetProperty("summary", out var s) && s.ValueKind == JsonValueKind.String
                ? s.GetString()?.Trim() ?? ""
                : "";
            return new PlanReply(Max(ruleBump, bump), blockers, summary);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The last balanced <c>{...}</c> in the text (fenced or bare), or null.</summary>
    internal static string? LastJsonObject(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var end = text.LastIndexOf('}');
        while (end >= 0)
        {
            var depth = 0;
            var inString = false;
            for (var i = end; i >= 0; i--)
            {
                var c = text[i];
                if (c == '"' && (i == 0 || text[i - 1] != '\\')) inString = !inString;
                if (inString) continue;
                if (c == '}') depth++;
                else if (c == '{' && --depth == 0)
                    return text[i..(end + 1)];
            }
            end = text.LastIndexOf('}', end - 1);
        }
        return null;
    }
}
