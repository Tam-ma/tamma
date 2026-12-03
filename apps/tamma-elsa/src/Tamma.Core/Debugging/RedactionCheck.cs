using System.Text.RegularExpressions;

namespace Tamma.Core.Debugging;

/// <summary>
/// A pattern check on telemetry evidence before Tamma uses it. Evidence must already be
/// redacted at the source. Anything that still looks like user data or a secret is a
/// redaction bug: the evidence is dropped and a finding is filed. Pure.
///
/// <para>The check fails closed. A false alarm costs one human look; a miss would let
/// user data into a model prompt or a repository.</para>
/// </summary>
public static class RedactionCheck
{
    private static readonly TimeSpan Timeout = TimeSpan.FromMilliseconds(500);

    private static readonly (string Kind, Regex Pattern)[] Patterns =
    {
        ("email", new Regex(@"[A-Za-z0-9._%+\-]+@[A-Za-z0-9\-]+(?:\.[A-Za-z0-9\-]+)*\.[A-Za-z]{2,}", RegexOptions.Compiled, Timeout)),
        ("jwt", new Regex(@"\beyJ[A-Za-z0-9_\-]{8,}\.eyJ[A-Za-z0-9_\-]{8,}\.[A-Za-z0-9_\-]+", RegexOptions.Compiled, Timeout)),
        ("bearer-token", new Regex(@"\b[Bb]earer\s+[A-Za-z0-9\-_\.=+/~]{12,}", RegexOptions.Compiled, Timeout)),
        ("api-key", new Regex(@"\b(?:tamma_sk_|sk_live_|sk_test_|sk-ant-|sk-proj-|ghp_|gho_|ghs_|github_pat_|xoxb-|xoxp-|AKIA)[A-Za-z0-9_\-]{6,}", RegexOptions.Compiled, Timeout)),
        ("private-key", new Regex(@"-----BEGIN [A-Z ]*PRIVATE KEY-----", RegexOptions.Compiled, Timeout)),
        ("url-credentials", new Regex(@"[a-zA-Z][a-zA-Z0-9+\-.]*://[^/\s@:]+:[^/\s@]+@", RegexOptions.Compiled, Timeout)),
    };

    // 15 or 16 digits (the common card lengths), optionally split by single spaces or dashes;
    // checked with Luhn. 13-digit epoch-millisecond timestamps are left alone.
    private static readonly Regex CardCandidate = new(@"\b\d(?:[ \-]?\d){14,15}\b", RegexOptions.Compiled, Timeout);

    /// <summary>The kinds of leak found (email, jwt, card-number, …). Empty means clean.</summary>
    public static IReadOnlyList<string> Find(string? evidence)
    {
        if (string.IsNullOrEmpty(evidence)) return Array.Empty<string>();
        var kinds = new List<string>();
        foreach (var (kind, pattern) in Patterns)
        {
            if (Matches(pattern, evidence)) kinds.Add(kind);
        }
        if (HasCardNumber(evidence)) kinds.Add("card-number");
        return kinds;
    }

    /// <summary>True when the evidence looks clean.</summary>
    public static bool IsClean(string? evidence) => Find(evidence).Count == 0;

    /// <summary>The text when it is clean, else empty. For short agent-written notes that
    /// may go into an issue.</summary>
    public static string CleanOrEmpty(string? text) => IsClean(text) ? (text ?? "").Trim() : "";

    private static bool Matches(Regex pattern, string text)
    {
        try
        {
            return pattern.IsMatch(text);
        }
        catch (RegexMatchTimeoutException)
        {
            return true; // fail closed
        }
    }

    private static bool HasCardNumber(string text)
    {
        try
        {
            foreach (Match m in CardCandidate.Matches(text))
            {
                var digits = new string(m.Value.Where(char.IsDigit).ToArray());
                if (digits.Length is 15 or 16 && Luhn(digits)) return true;
            }
            return false;
        }
        catch (RegexMatchTimeoutException)
        {
            return true; // fail closed
        }
    }

    private static bool Luhn(string digits)
    {
        var sum = 0;
        var doubleIt = false;
        for (var i = digits.Length - 1; i >= 0; i--)
        {
            var d = digits[i] - '0';
            if (doubleIt)
            {
                d *= 2;
                if (d > 9) d -= 9;
            }
            sum += d;
            doubleIt = !doubleIt;
        }
        return sum % 10 == 0;
    }
}
