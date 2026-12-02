using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.Core.Dependencies;

/// <summary>Audit events of the <c>dependency-updates</c> flow. Each carries the repository
/// and the tracking issue in its tags.</summary>
public static class DependencyUpdateEvents
{
    /// <summary>A run started (<c>Data.mode</c> = scheduled or security; <c>Data.critical</c>).</summary>
    public const string Started = "DEPS.UPDATE.STARTED";

    /// <summary>The scan found nothing to update and no major version that needs work.</summary>
    public const string NothingToDo = "DEPS.UPDATE.NOTHING_TO_DO";

    /// <summary>The security review of the major versions finished (verdict counts).</summary>
    public const string MajorReviewed = "DEPS.MAJOR.REVIEWED";

    /// <summary>One or more update groups failed their build or tests and were reverted.</summary>
    public const string GroupFailed = "DEPS.GROUP.FAILED";

    /// <summary>The dependency pull request is open (or was refreshed).</summary>
    public const string PrOpened = "DEPS.PR.OPENED";

    /// <summary>Issues were filed: major versions that need work, or a run where every group failed.</summary>
    public const string IssueFiled = "DEPS.ISSUE.FILED";

    /// <summary>The run ended with a decision on the pull request (<c>Data.outcome</c>).</summary>
    public const string Completed = "DEPS.UPDATE.COMPLETED";

    /// <summary>CI failed on the dependency pull request: a person takes over.</summary>
    public const string Escalated = "DEPS.UPDATE.ESCALATED";

    /// <summary>A step failed; <c>Data.detail</c> says which.</summary>
    public const string Failed = "DEPS.UPDATE.FAILED";

    /// <summary>True for the event types that record a failure.</summary>
    public static bool IsFailure(string type) => type is Failed or GroupFailed or Escalated;
}

/// <summary>Labels the dependency flow puts on its issues and pull requests.</summary>
public static class DependencyUpdateLabels
{
    /// <summary>The tracking issue and the pull request of a dependency update.</summary>
    public const string Deps = "tamma:deps";

    /// <summary>A major version the security review says needs work. Triage picks it up as a normal issue.</summary>
    public const string DepsMajor = "tamma:deps-major";
}

/// <summary>Why a dependency run started.</summary>
public static class DependencyUpdateModes
{
    /// <summary>The tenant schedule (weekly by default).</summary>
    public const string Scheduled = "scheduled";

    /// <summary>Dependabot alerts routed from issue triage.</summary>
    public const string Security = "security";
}

/// <summary>How a dependency run ended (the workflow's <c>outcome</c> output).</summary>
public static class DependencyUpdateOutcome
{
    public const string NothingToDo = "nothing-to-do";
    public const string IssuesFiled = "issues-filed";
    public const string Merged = "merged";
    public const string Rejected = "rejected";
    public const string NeedsHuman = "needs-human";
    public const string Failed = "failed";
}

/// <summary>A Dependabot alert as issue triage reads it.</summary>
public sealed record DependencyAlert(string Package, string? CurrentVersion, string? FixVersion, string? Cve, string? Severity)
{
    /// <summary>A critical alert gets its own pull request right away.</summary>
    public bool IsCritical => string.Equals(Severity?.Trim(), "critical", StringComparison.OrdinalIgnoreCase);
}

/// <summary>Reads alerts and splits the triage item list.</summary>
public static class DependencyAlerts
{
    /// <summary>The triage item type of a Dependabot alert.</summary>
    public const string TriageItemType = "dependabot-alert";

    /// <summary>
    /// Alerts from a JSON array. Accepts both shapes: the flow's own
    /// <c>{package, currentVersion, fixVersion, cve, severity}</c> and a triage item
    /// (<c>severity</c> plus <c>metadata.package/currentVersion/fixVersion/cveId</c>).
    /// Entries without a package are dropped. Empty or invalid JSON gives no alerts.
    /// </summary>
    public static IReadOnlyList<DependencyAlert> Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            if (JsonNode.Parse(json) is not JsonArray array) return [];
            var alerts = new List<DependencyAlert>();
            foreach (var node in array)
            {
                if (node is not JsonObject o) continue;
                var meta = Get(o, "metadata") as JsonObject;
                var package = Str(o, "package") ?? Str(meta, "package");
                if (string.IsNullOrWhiteSpace(package)) continue;
                alerts.Add(new DependencyAlert(
                    package.Trim(),
                    Str(o, "currentVersion") ?? Str(meta, "currentVersion"),
                    Str(o, "fixVersion") ?? Str(meta, "fixVersion"),
                    Str(o, "cve") ?? Str(o, "cveId") ?? Str(meta, "cveId"),
                    Str(o, "severity")));
            }
            return alerts;
        }
        catch (JsonException)
        {
            return [];
        }
    }

    /// <summary>True when any alert is critical.</summary>
    public static bool AnyCritical(IEnumerable<DependencyAlert> alerts) => alerts.Any(a => a.IsCritical);

    /// <summary>Alerts as the flow's own JSON shape.</summary>
    public static string ToJson(IEnumerable<DependencyAlert> alerts)
        => JsonSerializer.Serialize(alerts.Select(a => new Dictionary<string, string?>
        {
            ["package"] = a.Package,
            ["currentVersion"] = a.CurrentVersion,
            ["fixVersion"] = a.FixVersion,
            ["cve"] = a.Cve,
            ["severity"] = a.Severity,
        }));

    /// <summary>
    /// Splits issue triage's item list. Dependabot alerts leave the triage list and become
    /// dependency runs: one run per critical alert (its own pull request), and one run for
    /// all other alerts together (added to the open dependency pull request). Every other
    /// item stays in triage, CodeQL alerts included.
    /// </summary>
    public static (string ItemsJson, int ItemCount, IReadOnlyList<string> RunAlertsJson) SplitTriageItems(string? itemsJson)
    {
        JsonArray items;
        try
        {
            items = (string.IsNullOrWhiteSpace(itemsJson) ? null : JsonNode.Parse(itemsJson) as JsonArray) ?? [];
        }
        catch (JsonException)
        {
            return (itemsJson ?? "[]", 0, []);
        }

        var kept = new JsonArray();
        var alertNodes = new JsonArray();
        foreach (var node in items)
        {
            var isAlert = node is JsonObject o
                && string.Equals(Str(o, "type"), TriageItemType, StringComparison.OrdinalIgnoreCase);
            (isAlert ? alertNodes : kept).Add(node?.DeepClone());
        }

        var alerts = Parse(alertNodes.ToJsonString());
        var runs = new List<string>();
        foreach (var critical in alerts.Where(a => a.IsCritical))
            runs.Add(ToJson([critical]));
        var rest = alerts.Where(a => !a.IsCritical).ToList();
        if (rest.Count > 0) runs.Add(ToJson(rest));

        return (kept.ToJsonString(), kept.Count, runs);
    }

    /// <summary>A property by name, ignoring case (triage items arrive PascalCase).</summary>
    internal static JsonNode? Get(JsonObject? o, string key)
    {
        if (o is null) return null;
        if (o.TryGetPropertyValue(key, out var v)) return v;
        foreach (var p in o)
            if (string.Equals(p.Key, key, StringComparison.OrdinalIgnoreCase)) return p.Value;
        return null;
    }

    internal static string? Str(JsonObject? o, string key)
    {
        var v = Get(o, key);
        if (v is not JsonValue value) return null;
        var s = value.TryGetValue<string>(out var text) ? text : value.ToJsonString();
        return string.IsNullOrWhiteSpace(s) ? null : s.Trim();
    }
}

/// <summary>Kinds of version change.</summary>
public static class DependencyChangeKind
{
    public const string Patch = "patch";
    public const string Minor = "minor";
    public const string Major = "major";

    public static bool IsKnown(string? kind) => kind is Patch or Minor or Major;
}

/// <summary>The security review's verdict on a major version.</summary>
public static class DependencyVerdict
{
    public const string Include = "include";
    public const string Skip = "skip";
    public const string NeedsWork = "needs-work";
}

/// <summary>One package the scan found to update.</summary>
public sealed record DependencyCandidate(
    string Package,
    string? Ecosystem,
    string? From,
    string To,
    string Kind,
    string? Cve,
    string? Severity,
    string? Verdict,
    string? Reason,
    IReadOnlyList<string> BreakingChanges)
{
    public bool IsMajor => Kind == DependencyChangeKind.Major;
    public bool IsSecurityFix => !string.IsNullOrWhiteSpace(Cve);
}

/// <summary>One group of updates, applied and tested together.</summary>
public sealed record DependencyGroup(string Name, IReadOnlyList<DependencyCandidate> Packages);

/// <summary>What the grouping decided.</summary>
public sealed record DependencyPlan(
    IReadOnlyList<DependencyGroup> Groups,
    IReadOnlyList<DependencyCandidate> MajorsNeedingWork,
    IReadOnlyList<DependencyCandidate> SkippedMajors,
    int MajorsReviewed)
{
    public bool HasUpdates => Groups.Count > 0;
    public bool NothingToDo => Groups.Count == 0 && MajorsNeedingWork.Count == 0;
}

/// <summary>The apply run's result per group.</summary>
public sealed record DependencyApplyResult(IReadOnlyList<string> Applied, IReadOnlyList<(string Name, string Reason)> Failed)
{
    public bool AnyApplied => Applied.Count > 0;
}

/// <summary>
/// The pure rules of the dependency flow: reading the agent's reports, grouping, and the
/// text Tamma writes. No I/O.
/// </summary>
public static class DependencyGrouping
{
    public const string SecurityGroup = "security fixes";
    public const string PatchMinorGroup = "patch and minor updates";

    /// <summary>The name of a major version's own group.</summary>
    public static string MajorGroup(DependencyCandidate c) => $"major: {c.Package} {c.To}";

    /// <summary>
    /// Reads the scan report: <c>{"candidates":[{package, ecosystem, from, to, kind, cve,
    /// severity, verdict, reason, breakingChanges}]}</c>. Fails closed: anything that is not
    /// that shape, or a candidate without a package, a target version or a known kind,
    /// rejects the whole report (null).
    /// </summary>
    public static IReadOnlyList<DependencyCandidate>? ParseScanReport(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root
                || DependencyAlerts.Get(root, "candidates") is not JsonArray list)
                return null;

            var result = new List<DependencyCandidate>();
            foreach (var node in list)
            {
                if (node is not JsonObject o) return null;
                var package = DependencyAlerts.Str(o, "package");
                var to = DependencyAlerts.Str(o, "to");
                var kind = DependencyAlerts.Str(o, "kind")?.ToLowerInvariant();
                if (package is null || to is null || !DependencyChangeKind.IsKnown(kind)) return null;

                var breaking = DependencyAlerts.Get(o, "breakingChanges") is JsonArray b
                    ? b.OfType<JsonValue>().Select(v => v.ToString()).Where(s => !string.IsNullOrWhiteSpace(s)).ToList()
                    : new List<string>();
                result.Add(new DependencyCandidate(
                    package, DependencyAlerts.Str(o, "ecosystem"), DependencyAlerts.Str(o, "from"), to, kind!,
                    DependencyAlerts.Str(o, "cve"), DependencyAlerts.Str(o, "severity"),
                    DependencyAlerts.Str(o, "verdict")?.ToLowerInvariant(), DependencyAlerts.Str(o, "reason"), breaking));
            }
            return result;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Groups candidates in apply order: security fixes, then patch and minor updates, then
    /// each major version alone. A major version goes in only when the security review said
    /// <c>include</c>; <c>skip</c> leaves it out; <c>needs-work</c> or no readable verdict
    /// files an issue. A critical run takes only security fixes: everything else waits for
    /// the scheduled run.
    /// </summary>
    public static DependencyPlan Group(IReadOnlyList<DependencyCandidate> candidates, bool critical)
    {
        var security = new List<DependencyCandidate>();
        var patchMinor = new List<DependencyCandidate>();
        var majors = new List<DependencyGroup>();
        var needsWork = new List<DependencyCandidate>();
        var skipped = new List<DependencyCandidate>();
        var reviewed = 0;

        foreach (var c in candidates)
        {
            if (critical && !c.IsSecurityFix) continue;

            if (c.IsMajor)
            {
                reviewed++;
                switch (c.Verdict)
                {
                    case DependencyVerdict.Include:
                        if (c.IsSecurityFix) security.Add(c);
                        else majors.Add(new DependencyGroup(MajorGroup(c), [c]));
                        break;
                    case DependencyVerdict.Skip:
                        skipped.Add(c);
                        break;
                    default:
                        needsWork.Add(c);
                        break;
                }
                continue;
            }

            (c.IsSecurityFix ? security : patchMinor).Add(c);
        }

        var groups = new List<DependencyGroup>();
        if (security.Count > 0) groups.Add(new DependencyGroup(SecurityGroup, security));
        if (patchMinor.Count > 0) groups.Add(new DependencyGroup(PatchMinorGroup, patchMinor));
        groups.AddRange(majors);
        return new DependencyPlan(groups, needsWork, skipped, reviewed);
    }

    /// <summary>
    /// Reads the apply report: <c>{"groups":[{"name","applied","reason"}]}</c>. A planned group
    /// the report does not mark <c>applied: true</c> counts as failed. Null when the report is
    /// not readable (the run then counts as failed).
    /// </summary>
    public static DependencyApplyResult? ParseApplyReport(string? json, IReadOnlyList<DependencyGroup> planned)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        Dictionary<string, (bool Applied, string? Reason)> reported;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject root
                || DependencyAlerts.Get(root, "groups") is not JsonArray list)
                return null;
            reported = new(StringComparer.OrdinalIgnoreCase);
            foreach (var node in list)
            {
                if (node is not JsonObject o || DependencyAlerts.Str(o, "name") is not { } name) continue;
                var applied = DependencyAlerts.Get(o, "applied") is JsonValue v
                    && v.TryGetValue<bool>(out var b) && b;
                reported[name] = (applied, DependencyAlerts.Str(o, "reason"));
            }
        }
        catch (JsonException)
        {
            return null;
        }

        var ok = new List<string>();
        var failed = new List<(string, string)>();
        foreach (var g in planned)
        {
            if (reported.TryGetValue(g.Name, out var r) && r.Applied) ok.Add(g.Name);
            else failed.Add((g.Name, r.Reason ?? "the build or tests failed, so the group was reverted"));
        }
        return new DependencyApplyResult(ok, failed);
    }

    // ── Plans for the agent runs ───────────────────────────────────────────

    /// <summary>The plan slice of the scan run (security / audit-dependencies).</summary>
    public static string ScanPlanJson(IReadOnlyList<DependencyAlert> alerts, bool critical, string baseBranch)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["flow"] = "dependency-updates",
            ["step"] = "scan",
            ["baseBranch"] = baseBranch,
            ["scope"] = critical ? "only the packages in alerts" : "every dependency of the repository",
            ["alerts"] = alerts.Select(a => new { package = a.Package, currentVersion = a.CurrentVersion, fixVersion = a.FixVersion, cve = a.Cve, severity = a.Severity }),
            ["instructions"] = new[]
            {
                "Do not change any file in the repository. This step only reads.",
                "Find the dependencies that have a newer version, and the open security advisories, using the package tooling the project already uses. Respect `deps.ignore` in .tamma/config.json when it exists.",
                "List every update as a candidate. Give a cve and severity when the update fixes an advisory.",
                "For every major version, read its release notes and changelog, count where the project uses the package, and give a verdict: include (safe to take now), skip (not worth taking now), or needs-work (it needs code changes). Explain the verdict in reason and list the breaking changes.",
                "Leave Dependabot's pull requests and branches alone.",
                "Write the result to .tamma/report.json and nothing else.",
            },
            ["reportFormat"] = new
            {
                candidates = new[]
                {
                    new { package = "name", ecosystem = "npm|nuget|pip|...", from = "1.2.3", to = "1.4.0", kind = "patch|minor|major", cve = "CVE-... or null", severity = "critical|high|medium|low or null", verdict = "include|skip|needs-work (majors only)", reason = "why", breakingChanges = new[] { "..." } },
                },
            },
        });

    /// <summary>The plan slice of the apply run (developer / implement-fix).</summary>
    public static string ApplyPlanJson(DependencyPlan plan, string baseBranch)
        => JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["flow"] = "dependency-updates",
            ["step"] = "apply",
            ["baseBranch"] = baseBranch,
            ["groups"] = plan.Groups.Select(g => new
            {
                name = g.Name,
                packages = g.Packages.Select(p => new { package = p.Package, ecosystem = p.Ecosystem, from = p.From, to = p.To, cve = p.Cve }),
            }),
            ["instructions"] = new[]
            {
                "Apply the groups in the order given, using the package tooling the project already uses. Update the manifests and the lock files together.",
                "After each group, build and run the project's tests. When they fail, revert that group completely and go on with the next group. Do not retry a failed group.",
                "Change only what each group needs. Make code changes only where a major version in a group needs them.",
                "Leave Dependabot's pull requests and branches alone.",
                "Write the result to .tamma/report.json: one entry per group, with applied true only when the group's build and tests passed.",
            },
            ["reportFormat"] = new
            {
                groups = new[] { new { name = "the group name, exactly as given", applied = true, reason = "why it failed, when it failed" } },
            },
        });

    // ── Text Tamma writes ──────────────────────────────────────────────────

    /// <summary>The tracking issue: one for scheduled and non-critical runs, one per critical alert set.</summary>
    public static (string Title, string Body) TrackingIssue(IReadOnlyList<DependencyAlert> alerts, bool critical)
    {
        if (!critical)
            return ("Dependency updates",
                "Tamma keeps this repository's dependencies current here. Each run updates this issue's pull request "
                + "(label `tamma:deps`): security fixes, then patch and minor updates, then each major version the "
                + "security review accepted. A person approves the merge.");

        var names = string.Join(", ", alerts.Where(a => a.IsCritical)
            .Select(a => string.IsNullOrWhiteSpace(a.Cve) ? a.Package : $"{a.Package} ({a.Cve})"));
        var body = new StringBuilder("A critical security advisory needs a fix right away, in its own pull request.\n\n");
        foreach (var a in alerts.Where(a => a.IsCritical))
            body.Append(CultureInfo.InvariantCulture, $"- `{a.Package}` {a.CurrentVersion} → {a.FixVersion} {a.Cve}\n");
        return ($"Security update: {names}", body.ToString());
    }

    /// <summary>One issue draft per major version that needs work, labelled tamma:deps-major.</summary>
    public static IReadOnlyList<object> MajorIssueDrafts(IEnumerable<DependencyCandidate> majors)
        => majors.Select(m => (object)new
        {
            title = $"Update {m.Package} to {m.To} (major version)",
            body = MajorIssueBody(m),
            labels = new[] { DependencyUpdateLabels.DepsMajor },
        }).ToList();

    /// <summary>The issue filed when every group failed.</summary>
    public static object AllFailedIssueDraft(DependencyApplyResult result, DateOnly today)
    {
        var body = new StringBuilder("Tamma tried to update dependencies and every group failed its build or tests, so nothing was changed.\n\n");
        foreach (var (name, reason) in result.Failed)
            body.Append(CultureInfo.InvariantCulture, $"- **{name}**: {reason}\n");
        return new
        {
            title = $"Dependency updates failed ({today:yyyy-MM-dd})",
            body = body.ToString(),
            labels = new[] { DependencyUpdateLabels.Deps },
        };
    }

    /// <summary>The summary Tamma posts on the dependency pull request.</summary>
    public static string PullRequestSummary(DependencyPlan plan, DependencyApplyResult result)
    {
        var sb = new StringBuilder("## Dependency updates\n\n");
        foreach (var g in plan.Groups)
        {
            var applied = result.Applied.Contains(g.Name);
            sb.Append(CultureInfo.InvariantCulture, $"### {(applied ? "✅" : "❌")} {g.Name}\n");
            if (!applied)
            {
                var reason = result.Failed.FirstOrDefault(f => f.Name == g.Name).Reason;
                sb.Append(CultureInfo.InvariantCulture, $"Reverted: {reason}\n");
            }
            foreach (var p in g.Packages)
            {
                var cve = p.IsSecurityFix ? $" — fixes {p.Cve}" : "";
                sb.Append(CultureInfo.InvariantCulture, $"- `{p.Package}` {p.From} → {p.To}{cve}\n");
            }
            sb.Append('\n');
        }
        if (plan.SkippedMajors.Count > 0)
        {
            sb.Append("### Major versions left out\n");
            foreach (var m in plan.SkippedMajors)
                sb.Append(CultureInfo.InvariantCulture, $"- `{m.Package}` {m.To}: {m.Reason}\n");
            sb.Append('\n');
        }
        if (plan.MajorsNeedingWork.Count > 0)
        {
            sb.Append("### Major versions that need work (issues filed, label `tamma:deps-major`)\n");
            foreach (var m in plan.MajorsNeedingWork)
                sb.Append(CultureInfo.InvariantCulture, $"- `{m.Package}` {m.To}\n");
            sb.Append('\n');
        }
        sb.Append("A person approves the merge. Dependabot's own pull requests are left alone.");
        return sb.ToString();
    }

    /// <summary>The comment that hands a failing dependency pull request to a person.</summary>
    public static string CiFailedComment(string? error)
        => "⚠️ CI failed on this dependency pull request"
           + (string.IsNullOrWhiteSpace(error) ? "." : $": {error.Trim()}")
           + "\n\nA person needs to look at it. Tamma does not retry dependency updates.";

    private static string MajorIssueBody(DependencyCandidate m)
    {
        var sb = new StringBuilder();
        sb.Append(CultureInfo.InvariantCulture, $"Tamma's security review says `{m.Package}` {m.From} → {m.To} needs work before it can go in.\n\n");
        sb.Append(CultureInfo.InvariantCulture, $"**Why:** {(string.IsNullOrWhiteSpace(m.Reason) ? "the review gave no readable verdict" : m.Reason)}\n");
        if (m.IsSecurityFix) sb.Append(CultureInfo.InvariantCulture, $"\n**Fixes:** {m.Cve} ({m.Severity})\n");
        if (m.BreakingChanges.Count > 0)
        {
            sb.Append("\n**Breaking changes:**\n");
            foreach (var b in m.BreakingChanges) sb.Append(CultureInfo.InvariantCulture, $"- {b}\n");
        }
        return sb.ToString();
    }
}
