using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tamma.Core.Security;

/// <summary>One scanner the runner tried, and whether it ran.</summary>
/// <param name="Name"><c>gitleaks</c>, <c>dependency-review</c>, <c>npm-audit</c>, <c>dotnet-vulnerable</c>, <c>semgrep</c>.</param>
/// <param name="Kind"><c>secrets</c>, <c>dependencies</c> or <c>sast</c>.</param>
/// <param name="Status"><c>ran</c>, <c>unavailable</c> or <c>not_applicable</c>.</param>
/// <param name="Reason">Why it did not run.</param>
public sealed record SecurityScanner(string Name, string Kind, string Status, string? Reason)
{
    public const string Ran = "ran";
    public const string Unavailable = "unavailable";
    public const string NotApplicable = "not_applicable";

    public const string KindSecrets = "secrets";
    public const string KindDependencies = "dependencies";
    public const string KindSast = "sast";

    /// <summary>The platform's own advisory check of the dependencies the PR changes.</summary>
    public const string DependencyReview = "dependency-review";
}

/// <summary>
/// One finding. Never carries the secret itself — only where it is.
/// <paramref name="Preexisting"/> means the base branch already had it, so the pull
/// request did not add it and it does not block.
/// </summary>
public sealed record SecurityFinding(
    string Scanner, string Kind, string Severity, string? Rule, string Title,
    string? File, int? Line, string? Package, string? Version, string? Url, bool Preexisting = false);

/// <summary>
/// The <c>security_scan</c> object of a <c>task=security-scan</c> run's result.json.
/// <see cref="Status"/> is what the runner claimed; <see cref="SecurityScanGate"/> decides
/// from the scanners and findings and never trusts it.
/// </summary>
/// <param name="HeadSha">The commit the runner scanned. The API uses the report only when
/// the branch is still at this commit.</param>
public sealed record SecurityScanReport(
    string? Status, IReadOnlyList<SecurityScanner> Scanners, IReadOnlyList<SecurityFinding> Findings, bool Truncated = false,
    string? HeadSha = null)
{
    public const int MaxScanners = 32;
    public const int MaxFindings = 500;
    public const int MaxTextChars = 1024;

    private static readonly JsonSerializerOptions s_json = new(JsonSerializerDefaults.Web);

    public string ToJson() => JsonSerializer.Serialize(this, s_json);

    /// <summary>Null when the text is not a report (no scanner list). Every string is clamped.</summary>
    public static SecurityScanReport? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            return Read(doc.RootElement);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    public static SecurityScanReport? Read(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty("scanners", out var ss) || ss.ValueKind != JsonValueKind.Array) return null;

        var scanners = new List<SecurityScanner>();
        foreach (var s in ss.EnumerateArray())
        {
            if (scanners.Count >= MaxScanners) break;
            if (s.ValueKind != JsonValueKind.Object) continue;
            var name = Text(s, "name");
            if (string.IsNullOrWhiteSpace(name)) continue;
            scanners.Add(new SecurityScanner(
                name, (Text(s, "kind") ?? "").ToLowerInvariant(), (Text(s, "status") ?? "").ToLowerInvariant(), Text(s, "reason")));
        }

        var findings = new List<SecurityFinding>();
        var truncated = root.TryGetProperty("truncated", out var t) && t.ValueKind == JsonValueKind.True;
        if (root.TryGetProperty("findings", out var fs) && fs.ValueKind == JsonValueKind.Array)
        {
            foreach (var f in fs.EnumerateArray())
            {
                if (findings.Count >= MaxFindings) { truncated = true; break; }
                if (f.ValueKind != JsonValueKind.Object) continue;
                findings.Add(new SecurityFinding(
                    Text(f, "scanner") ?? "unknown",
                    (Text(f, "kind") ?? "").ToLowerInvariant(),
                    (Text(f, "severity") ?? "").ToLowerInvariant(),
                    Text(f, "rule"),
                    Text(f, "title") ?? "(no title)",
                    Text(f, "file"),
                    Number(f, "line"),
                    Text(f, "package"),
                    Text(f, "version"),
                    Text(f, "url"),
                    f.TryGetProperty("preexisting", out var pre) && pre.ValueKind == JsonValueKind.True));
            }
        }
        return new SecurityScanReport(Text(root, "status"), scanners, findings, truncated,
            Text(root, "head_sha") ?? Text(root, "headSha"));
    }

    private static string? Text(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var v) || v.ValueKind != JsonValueKind.String) return null;
        var s = v.GetString();
        return s is { Length: > MaxTextChars } ? s[..MaxTextChars] : s;
    }

    private static int? Number(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var v) switch
        {
            true when v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out var n) => n,
            true when v.ValueKind == JsonValueKind.String
                && int.TryParse(v.GetString(), NumberStyles.None, CultureInfo.InvariantCulture, out var n) => n,
            _ => null,
        };
}

/// <summary>The gate's decision.</summary>
public sealed record SecurityScanDecision(string Status, string Detail, IReadOnlyList<SecurityFinding> BlockingFindings);

/// <summary>
/// The security scan gate. Pure: no Elsa, no I/O.
///
/// <list type="bullet">
///   <item><c>blocked</c>: any finding the pull request adds whose severity is high or
///     critical, or a severity the gate does not know. A block goes to a person and never
///     to the merge gate. A finding the base branch already had is listed but does not block.</item>
///   <item><c>unavailable</c>: no report, findings were cut, the secrets scanner did not
///     run, or the dependencies were not covered. Not passed; the human merge gate decides.</item>
///   <item><c>passed</c>: everything else. SAST is optional: a missing SAST scanner is named
///     in the detail but does not change the status.</item>
/// </list>
///
/// <para>Dependencies are covered when the platform's dependency review ran, or when no
/// dependency scanner was unavailable (each one either ran or had nothing to scan).</para>
/// </summary>
public static class SecurityScanGate
{
    public const string Passed = "passed";
    public const string Blocked = "blocked";
    public const string Unavailable = "unavailable";

    private static readonly HashSet<string> s_nonBlocking = new(StringComparer.OrdinalIgnoreCase)
    {
        "medium", "moderate", "low", "info", "informational", "none", "style", "note", "warning",
    };

    /// <summary>Agent session id of the scan run. Not a task session id.</summary>
    public static string SessionId(int issueNumber, int round = 0)
        => string.Create(CultureInfo.InvariantCulture, $"adl-{issueNumber}-scan-{round}");

    /// <summary>High, critical or unknown severity, and added by the pull request.</summary>
    public static bool IsBlocking(SecurityFinding finding)
        => !finding.Preexisting && !s_nonBlocking.Contains(finding.Severity ?? "");

    public static SecurityScanDecision Evaluate(SecurityScanReport? report, string? missingReason = null)
    {
        if (report is null)
            return new SecurityScanDecision(Unavailable,
                string.IsNullOrWhiteSpace(missingReason) ? "the scan produced no report" : missingReason.Trim(),
                Array.Empty<SecurityFinding>());

        var blocking = report.Findings.Where(IsBlocking).ToList();
        if (blocking.Count > 0)
            return new SecurityScanDecision(Blocked,
                $"{blocking.Count} high or critical finding(s)", blocking);

        var gaps = new List<string>();
        if (report.Truncated) gaps.Add("the findings list was cut");

        var secrets = report.Scanners.Where(s => s.Kind == SecurityScanner.KindSecrets).ToList();
        if (!secrets.Any(s => s.Status == SecurityScanner.Ran))
            gaps.Add(secrets.Count == 0 ? "no secrets scanner reported" : Describe(secrets));

        var deps = report.Scanners.Where(s => s.Kind == SecurityScanner.KindDependencies).ToList();
        var platformRan = deps.Any(s => s.Name == SecurityScanner.DependencyReview && s.Status == SecurityScanner.Ran);
        var missingLocal = deps.Where(s => s.Name != SecurityScanner.DependencyReview && IsMissing(s)).ToList();
        if (deps.Count == 0)
            gaps.Add("no dependency scanner reported");
        else if (!platformRan && missingLocal.Count > 0)
            gaps.Add(Describe(missingLocal));

        if (gaps.Count > 0)
            return new SecurityScanDecision(Unavailable, string.Join("; ", gaps), Array.Empty<SecurityFinding>());

        var skipped = report.Scanners.Where(IsMissing).ToList();
        var ran = report.Scanners.Where(s => s.Status == SecurityScanner.Ran).Select(s => s.Name);
        var detail = $"no high or critical findings ({string.Join(", ", ran)} ran)";
        if (skipped.Count > 0) detail += $"; did not run: {Describe(skipped)}";
        return new SecurityScanDecision(Passed, detail, Array.Empty<SecurityFinding>());
    }

    private static bool IsMissing(SecurityScanner s)
        => s.Status != SecurityScanner.Ran && s.Status != SecurityScanner.NotApplicable;

    private static string Describe(IEnumerable<SecurityScanner> scanners)
        => string.Join(", ", scanners.Select(s =>
            string.IsNullOrWhiteSpace(s.Reason) ? $"{s.Name} did not run" : $"{s.Name} did not run ({OneLine(s.Reason)})"));

    private static int Rank(SecurityFinding f) => (f.Severity ?? "").ToLowerInvariant() switch
    {
        "critical" => 0,
        "high" => 1,
        "medium" or "moderate" => 3,
        "low" => 4,
        "info" or "informational" or "none" or "style" or "note" => 5,
        _ => 2,
    };

    public const int MaxCommentFindings = 100;

    /// <summary>The PR comment for a scan result. A block lists its findings; unavailable says so plainly.</summary>
    public static string BuildComment(SecurityScanDecision decision, SecurityScanReport? report)
    {
        var sb = new StringBuilder();
        switch (decision.Status)
        {
            case Blocked:
                sb.AppendLine("## Tamma security scan: blocked").AppendLine();
                sb.Append("The scan found ").Append(OneLine(decision.Detail))
                    .AppendLine(". Tamma will not take this pull request to the merge gate. A person must fix the findings or decide to override the block.");
                break;
            case Passed:
                sb.AppendLine("## Tamma security scan: passed").AppendLine();
                sb.Append(char.ToUpperInvariant(decision.Detail[0])).Append(OneLine(decision.Detail[1..])).AppendLine(".");
                break;
            default:
                sb.AppendLine("## Tamma security scan: could not run").AppendLine();
                sb.Append("This counts as not passed. Reason: ").Append(OneLine(decision.Detail))
                    .AppendLine(". The person at the merge gate decides.");
                break;
        }

        if (report is null) return sb.ToString();

        if (report.Findings.Count > 0)
        {
            sb.AppendLine().AppendLine("| Severity | Scanner | Where | Finding |").AppendLine("|---|---|---|---|");
            foreach (var f in report.Findings.OrderBy(f => f.Preexisting).ThenBy(Rank).Take(MaxCommentFindings))
            {
                var where = !string.IsNullOrWhiteSpace(f.File)
                    ? (f.Line is > 0 ? $"`{f.File}:{f.Line}`" : $"`{f.File}`")
                    : !string.IsNullOrWhiteSpace(f.Package) ? $"`{f.Package}{(string.IsNullOrWhiteSpace(f.Version) ? "" : "@" + f.Version)}`"
                    : "";
                var title = OneLine(f.Title);
                if (!string.IsNullOrWhiteSpace(f.Rule)) title += $" ({OneLine(f.Rule)})";
                if (IsHttpUrl(f.Url)) title += $" [details]({f.Url})";
                if (f.Preexisting) title += " — already on the base branch, does not block";
                sb.Append("| ").Append(OneLine(string.IsNullOrWhiteSpace(f.Severity) ? "unknown" : f.Severity)).Append(" | ")
                    .Append(OneLine(f.Scanner)).Append(" | ").Append(where).Append(" | ").Append(title).AppendLine(" |");
            }
            if (report.Findings.Count > MaxCommentFindings)
                sb.AppendLine().Append(report.Findings.Count - MaxCommentFindings).AppendLine(" more findings are not listed.");
        }

        if (report.Scanners.Count > 0)
        {
            sb.AppendLine().AppendLine("Scanners:");
            foreach (var s in report.Scanners)
            {
                var state = s.Status switch
                {
                    SecurityScanner.Ran => "ran",
                    SecurityScanner.NotApplicable => "nothing to scan",
                    _ => "did not run",
                };
                sb.Append("- ").Append(OneLine(s.Name)).Append(" (").Append(OneLine(s.Kind)).Append("): ").Append(state);
                if (s.Status != SecurityScanner.Ran && !string.IsNullOrWhiteSpace(s.Reason))
                    sb.Append(" — ").Append(OneLine(s.Reason));
                sb.AppendLine();
            }
        }
        return sb.ToString();
    }

    private static bool IsHttpUrl(string? url)
        => Uri.TryCreate(url, UriKind.Absolute, out var u) && (u.Scheme == Uri.UriSchemeHttps || u.Scheme == Uri.UriSchemeHttp)
           && !url!.Contains(')', StringComparison.Ordinal) && !url.Contains(' ', StringComparison.Ordinal);

    /// <summary>Scanner text is untrusted: no mentions, no HTML, no code-span break, one line.</summary>
    private static string OneLine(string? text)
        => Tamma.Core.Text.PostedText.OneLine(text).Replace("`", "'", StringComparison.Ordinal);
}
