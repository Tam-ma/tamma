using System.Globalization;
using System.Text.RegularExpressions;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>A Brain flow version: <c>major.minor.patch</c>, no pre-release or build parts.</summary>
public readonly partial record struct FlowSemVer(int Major, int Minor, int Patch) : IComparable<FlowSemVer>
{
    public static FlowSemVer Parse(string text)
        => TryParse(text, out var v) ? v : throw new FormatException($"'{text}' is not a major.minor.patch version");

    public static bool TryParse(string? text, out FlowSemVer version)
    {
        version = default;
        if (text is null) return false;
        var m = Pattern().Match(text);
        if (!m.Success) return false;
        version = new FlowSemVer(
            int.Parse(m.Groups[1].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[2].Value, CultureInfo.InvariantCulture),
            int.Parse(m.Groups[3].Value, CultureInfo.InvariantCulture));
        return true;
    }

    public int CompareTo(FlowSemVer other)
        => Major != other.Major ? Major.CompareTo(other.Major)
            : Minor != other.Minor ? Minor.CompareTo(other.Minor)
            : Patch.CompareTo(other.Patch);

    public static bool operator <(FlowSemVer a, FlowSemVer b) => a.CompareTo(b) < 0;
    public static bool operator >(FlowSemVer a, FlowSemVer b) => a.CompareTo(b) > 0;
    public static bool operator <=(FlowSemVer a, FlowSemVer b) => a.CompareTo(b) <= 0;
    public static bool operator >=(FlowSemVer a, FlowSemVer b) => a.CompareTo(b) >= 0;

    /// <summary>The kind of bump from this version to <paramref name="next"/> (<see cref="FlowBump.None"/> when not higher).</summary>
    public FlowBump BumpTo(FlowSemVer next)
        => next <= this ? FlowBump.None
            : next.Major > Major ? FlowBump.Major
            : next.Minor > Minor ? FlowBump.Minor
            : FlowBump.Patch;

    public override string ToString() => $"{Major}.{Minor}.{Patch}";

    [GeneratedRegex(@"^(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})\.(0|[1-9]\d{0,8})$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}

/// <summary>Semver bump size, ordered: a larger value satisfies a smaller requirement.</summary>
public enum FlowBump
{
    None = 0,
    Patch = 1,
    Minor = 2,
    Major = 3,
}

/// <summary>
/// A compatible range a parent pins a sub-flow to: <c>^1.2.0</c> (same major, at least 1.2.0),
/// <c>~1.2.0</c> (same major and minor, at least 1.2.0) or an exact <c>1.2.0</c>.
/// </summary>
public readonly record struct FlowVersionRange(char Operator, FlowSemVer Floor)
{
    public static bool TryParse(string? text, out FlowVersionRange range)
    {
        range = default;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var t = text.Trim();
        var op = t[0] is '^' or '~' ? t[0] : '=';
        if (!FlowSemVer.TryParse(op == '=' ? t : t[1..], out var floor)) return false;
        range = new FlowVersionRange(op, floor);
        return true;
    }

    public static FlowVersionRange Parse(string text)
        => TryParse(text, out var r) ? r : throw new FormatException($"'{text}' is not a version range (^x.y.z, ~x.y.z or x.y.z)");

    public bool Matches(FlowSemVer v) => Operator switch
    {
        '^' => v.Major == Floor.Major && v >= Floor,
        '~' => v.Major == Floor.Major && v.Minor == Floor.Minor && v >= Floor,
        _ => v == Floor,
    };

    public override string ToString() => Operator == '=' ? Floor.ToString() : $"{Operator}{Floor}";
}
