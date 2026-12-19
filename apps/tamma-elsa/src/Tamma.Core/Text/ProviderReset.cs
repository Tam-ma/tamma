using System.Globalization;
using System.Text.RegularExpressions;

namespace Tamma.Core.Text;

/// <summary>
/// Reads when a provider's usage comes back out of its limit error (port of tamma-desktop
/// <c>limits::reset_from_text</c>), so "out of usage" can say until when. Only a time in the
/// future, at most <see cref="Horizon"/> (31 days) ahead, counts: a stale or misread time must
/// never look like "back now", nor like "out for years".
///
/// Understood shapes (case-insensitive):
/// <list type="bullet">
///   <item><c>…|1797620400</c>: Claude Code's epoch suffix, in seconds or milliseconds.</item>
///   <item><c>resets at 2026-12-18T19:00:00Z</c>, with an offset, a zone name or none.</item>
///   <item><c>try again at Dec 18th, 2026 2:00 PM EST</c>.</item>
///   <item><c>resets Dec 18, 2pm (America/New_York)</c>: no year, so the next such date.</item>
///   <item><c>resets in 20h44m38s</c>, <c>try again in 2 days 4 hours</c>, <c>retry after 86400 seconds</c>.</item>
///   <item><c>resets 3pm</c>, <c>resets 9:30am (UTC)</c>: the next such clock time.</item>
/// </list>
/// A time with no zone is UTC: unlike the desktop app, which reads it as the machine's own
/// time, the SaaS runs its tools on servers kept in UTC. A time in a zone that can't be read
/// (an offset beyond ±14:00, an unknown zone name such as "(Mars/Olympus)") gives no time:
/// guessing UTC could say the provider is back hours early or late.
/// </summary>
public static class ProviderReset
{
    private const RegexOptions Options = RegexOptions.IgnoreCase | RegexOptions.CultureInvariant;
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(250);

    // An optional zone after a time: Z, UTC, GMT, an offset, a US abbreviation, or a zone
    // name in brackets ("(America/New_York)", "(UTC)").
    private const string Zone =
        @"(?:\s*(?<zone>(?:Z|UTC|GMT|EST|EDT|CST|CDT|MST|MDT|PST|PDT)\b|[+-]\d{2}:?\d{2}\b|\([A-Za-z_]+(?:/[A-Za-z_+-]+)*\)))?";

    private const string Month = @"(?<month>jan|feb|mar|apr|may|jun|jul|aug|sep|sept|oct|nov|dec)[a-z]*\.?";

    private const string Duration =
        @"(?<dur>(?:[0-9]+(?:\.[0-9]+)?\s*(?:days?|d|hours?|hrs?|hr|h|minutes?|mins?|min|m|seconds?|secs?|sec|s)\b[\s,]*(?:and\s+)?)+)";

    private static readonly Regex Epoch = new(@"\|\s*(?<n>\d{10}|\d{13})\b", Options, Timeout);

    private static readonly Regex Context = new(
        @"\b(?:reset|resets|try again|retry|available again|available at|until|renew|renews)\b", Options, Timeout);

    private static readonly Regex Iso = new(
        @"\b(?<y>\d{4})-(?<mo>\d{2})-(?<d>\d{2})[T ](?<h>\d{1,2}):(?<mi>\d{2})(?::(?<s>\d{2}))?(?:\.\d+)?" + Zone,
        Options, Timeout);

    private static readonly Regex Named = new(
        @"\b" + Month + @"\s+(?<d>\d{1,2})(?:st|nd|rd|th)?,?\s+(?<y>\d{4})(?:,?\s+(?:at\s+)?(?<h>\d{1,2})(?::(?<mi>\d{2}))?\s*(?<ampm>am|pm)?" + Zone + ")?",
        Options, Timeout);

    private static readonly Regex NamedNoYear = new(
        @"\b(?:resets?|try again|available again|until)\s+(?:on\s+)?" + Month
        + @"\s+(?<d>\d{1,2})(?:st|nd|rd|th)?(?:,?\s+(?:at\s+)?(?<h>\d{1,2})(?::(?<mi>\d{2}))?\s*(?<ampm>am|pm)?)?\b" + Zone,
        Options, Timeout);

    private static readonly Regex Relative = new(
        @"\b(?:resets?|try\s+again|retry|available\s+again|wait)\s+(?:in|after)\s+~?" + Duration, Options, Timeout);

    private static readonly Regex Compact = new(@"([0-9][dhms])([0-9])", Options, Timeout);

    private static readonly Regex Part = new(
        @"(?<v>[0-9]+(?:\.[0-9]+)?)\s*(?<u>days?|d|hours?|hrs?|hr|h|minutes?|mins?|min|m|seconds?|secs?|sec|s)\b", Options, Timeout);

    private static readonly Regex Clock = new(
        @"\b(?:resets?|try again|available again|until)\s+(?:at\s+)?(?<h>\d{1,2})(?::(?<mi>\d{2}))?\s*(?<ampm>am|pm)?\b" + Zone,
        Options, Timeout);

    /// <summary>Earliest and latest plausible reset instants (2020 to 2100).</summary>
    private static readonly DateTimeOffset Earliest = new(2020, 1, 1, 0, 0, 0, TimeSpan.Zero);
    private static readonly DateTimeOffset Latest = new(2100, 1, 1, 0, 0, 0, TimeSpan.Zero);

    /// <summary>When the error says the usage comes back, if it says so and that is after <paramref name="now"/>.</summary>
    public static DateTimeOffset? From(string? text, DateTimeOffset now)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        try
        {
            return Parse(text, now) is { } at && at > now && at <= now + Horizon ? at : null;
        }
        catch (Exception ex) when (ex is RegexMatchTimeoutException or UnreadableZoneException
            or ArgumentException or FormatException or OverflowException)
        {
            // Too odd to read quickly, a zone it can't read, or no real time: no time. Never
            // throws, so a caller never loses the problem it was telling.
            return null;
        }
    }

    /// <summary>
    /// The furthest a reset time may be: a provider's longest usage window is a month, so a time
    /// further out (2200, a wait of months) is a misread, and gives no time.
    /// </summary>
    public static readonly TimeSpan Horizon = TimeSpan.FromDays(31);

    /// <summary>A zone in the text that can't be read: the time it qualifies is no time.</summary>
    private sealed class UnreadableZoneException : Exception;

    private static DateTimeOffset? Parse(string text, DateTimeOffset now)
    {
        if (Epoch.Match(text) is { Success: true } e)
        {
            var v = long.Parse(e.Groups["n"].Value, CultureInfo.InvariantCulture);
            var at = e.Groups["n"].Value.Length == 13
                ? DateTimeOffset.FromUnixTimeMilliseconds(v)
                : DateTimeOffset.FromUnixTimeSeconds(v);
            if (at >= Earliest && at < Latest) return at;
        }
        if (!Context.IsMatch(text)) return null;

        if (Iso.Match(text) is { Success: true } iso)
        {
            return Wall(Int(iso, "y"), Int(iso, "mo"), Int(iso, "d"), Int(iso, "h"), Int(iso, "mi"),
                iso.Groups["s"].Success ? Int(iso, "s") : 0, Zoned(iso));
        }
        if (Named.Match(text) is { Success: true } named)
        {
            var hour = named.Groups["h"].Success ? To24h(Int(named, "h"), named.Groups["ampm"].Value) : 0;
            if (hour is null) return null;
            return Wall(Int(named, "y"), MonthIndex(named.Groups["month"].Value), Int(named, "d"), hour.Value,
                named.Groups["mi"].Success ? Int(named, "mi") : 0, 0, Zoned(named));
        }
        if (NamedNoYear.Match(text) is { Success: true } noYear)
        {
            // The next such date: this year's, or next year's only across a real Dec → Jan
            // rollover (within 60 days). A date just past or months away is no reset time.
            var hour = noYear.Groups["h"].Success ? To24h(Int(noYear, "h"), noYear.Groups["ampm"].Value) : 0;
            if (hour is null) return null;
            var month = MonthIndex(noYear.Groups["month"].Value);
            var minute = noYear.Groups["mi"].Success ? Int(noYear, "mi") : 0;
            var zone = Zoned(noYear);
            var thisYear = Wall(now.UtcDateTime.Year, month, Int(noYear, "d"), hour.Value, minute, 0, zone);
            if (thisYear > now) return thisYear;
            var nextYear = Wall(now.UtcDateTime.Year + 1, month, Int(noYear, "d"), hour.Value, minute, 0, zone);
            return nextYear is { } n && n - now <= TimeSpan.FromDays(60) ? n : null;
        }
        if (WaitAfter(text) is { } wait && wait < TimeSpan.FromDays(400))
            return now + wait;
        if (Clock.Match(text) is { Success: true } clock && (clock.Groups["mi"].Success || clock.Groups["ampm"].Success))
        {
            // A bare number is a clock time only with a minute part or am/pm.
            var hour = To24h(Int(clock, "h"), clock.Groups["ampm"].Value);
            var minute = clock.Groups["mi"].Success ? Int(clock, "mi") : 0;
            if (hour is null || minute > 59) return null;
            var zone = Zoned(clock);
            var day = zone is null ? now.UtcDateTime.Date : TimeZoneInfo.ConvertTime(now, zone).Date;
            for (var i = 0; i < 3; i++)
            {
                var at = Wall(day.Year, day.Month, day.Day, hour.Value, minute, 0, zone);
                if (at > now) return at;
                day = day.AddDays(1);
            }
        }
        return null;
    }

    /// <summary>The wait a "reset in" / "try again in" phrase gives; a compact one ("7m12s") reads as spaced.</summary>
    private static TimeSpan? WaitAfter(string text)
    {
        var spaced = text;
        for (var i = 0; i < 2; i++) spaced = Compact.Replace(spaced, "$1 $2");
        var m = Relative.Match(spaced);
        if (!m.Success) return null;
        double seconds = 0;
        foreach (Match p in Part.Matches(m.Groups["dur"].Value))
        {
            var v = double.Parse(p.Groups["v"].Value, CultureInfo.InvariantCulture);
            seconds += v * (char.ToLowerInvariant(p.Groups["u"].Value[0]) switch
            {
                'd' => 86_400,
                'h' => 3_600,
                'm' => 60,
                _ => 1,
            });
        }
        return seconds > 0 && seconds < TimeSpan.MaxValue.TotalSeconds ? TimeSpan.FromSeconds(seconds) : null;
    }

    private static int Int(Match m, string group) => int.Parse(m.Groups[group].Value, CultureInfo.InvariantCulture);

    private static int MonthIndex(string name) =>
        Array.IndexOf(new[] { "jan", "feb", "mar", "apr", "may", "jun", "jul", "aug", "sep", "oct", "nov", "dec" },
            name[..3].ToLowerInvariant()) + 1;

    private static int? To24h(int hour, string ampm) => ampm.ToLowerInvariant() switch
    {
        "" => hour is >= 0 and <= 23 ? hour : null,
        "am" => hour is >= 1 and <= 12 ? hour % 12 : null,
        "pm" => hour is >= 1 and <= 12 ? hour % 12 + 12 : null,
        _ => null,
    };

    /// <summary>
    /// The zone a match names, or null for UTC (or no zone at all). Throws
    /// <see cref="UnreadableZoneException"/> for an offset beyond ±14:00 or a zone name the
    /// server does not know.
    /// </summary>
    private static TimeZoneInfo? Zoned(Match m)
    {
        var z = m.Groups["zone"].Value.Trim();
        if (z.Length == 0) return null;
        if (z.StartsWith('(')) z = z[1..^1];
        var hours = z.ToUpperInvariant() switch
        {
            "Z" or "UTC" or "GMT" => 0,
            "EST" => -5, "EDT" => -4, "CST" => -6, "CDT" => -5,
            "MST" => -7, "MDT" => -6, "PST" => -8, "PDT" => -7,
            _ => (int?)null,
        };
        if (hours is { } h) return h == 0 ? null : Fixed(TimeSpan.FromHours(h));
        if (z[0] is '+' or '-')
        {
            var digits = z[1..].Replace(":", "", StringComparison.Ordinal);
            var hh = int.Parse(digits[..2], CultureInfo.InvariantCulture);
            var mm = int.Parse(digits[2..], CultureInfo.InvariantCulture);
            if (mm > 59 || hh > 14 || (hh == 14 && mm > 0)) throw new UnreadableZoneException();
            var offset = new TimeSpan(hh, mm, 0);
            return offset == TimeSpan.Zero ? null : Fixed(z[0] == '-' ? -offset : offset);
        }
        try
        {
            return TimeZoneInfo.FindSystemTimeZoneById(z);
        }
        catch (Exception ex) when (ex is TimeZoneNotFoundException or InvalidTimeZoneException)
        {
            throw new UnreadableZoneException();
        }
    }

    private static TimeZoneInfo Fixed(TimeSpan offset) =>
        TimeZoneInfo.CreateCustomTimeZone($"UTC{offset}", offset, null, null);

    /// <summary>A wall-clock time in <paramref name="zone"/> (UTC when null), or null when it is no real date.</summary>
    private static DateTimeOffset? Wall(int year, int month, int day, int hour, int minute, int second, TimeZoneInfo? zone)
    {
        if (year is < 2000 or > 2200 || month is < 1 or > 12 || day < 1 || day > DateTime.DaysInMonth(year, month)
            || hour is < 0 or > 23 || minute is < 0 or > 59 || second is < 0 or > 59)
            return null;
        var wall = new DateTime(year, month, day, hour, minute, second, DateTimeKind.Unspecified);
        if (zone is null) return new DateTimeOffset(wall, TimeSpan.Zero);
        if (zone.IsInvalidTime(wall)) wall = wall.AddHours(1);
        return new DateTimeOffset(wall, zone.GetUtcOffset(wall)).ToUniversalTime();
    }
}
