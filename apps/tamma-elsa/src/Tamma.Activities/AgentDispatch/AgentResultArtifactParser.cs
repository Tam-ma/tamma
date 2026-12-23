using System.Text.Json;
using Tamma.Activities.AgentDispatch.Models;
using Tamma.Core.CodeReview;

namespace Tamma.Activities.AgentDispatch;

/// <summary>
/// Story 38-2 — pure parser for the <c>.tamma/result.json</c> artifact produced
/// by the agent runner (story 19-1). Extracted from the former
/// <c>AgentResultCollectorService</c> so it can be reused by the server-side
/// <c>ActionsResultAggregator</c> (Tamma.Api) — where the multi-read aggregation
/// now lives after the Class-C cutover — WITHOUT dragging the credential-holding
/// <c>IGitHubActionsClient</c> into Tamma.Activities. Contains NO platform calls;
/// it only decodes + clamps attacker-controlled JSON.
/// </summary>
public static class AgentResultArtifactParser
{
    // Review-session 2026-04-20 finding 6: cap the decompressed result.json entry
    // size so a 4 MB zip that decompresses to hundreds of MB of attacker-controlled
    // JSON cannot OOM the process. 4 MB is the same cap used on the artifact
    // download path.
    public const long MaxResultJsonBytes = 4L * 1024 * 1024;

    // Review-session 2026-04-20 finding 8 hint: clamp individual string fields so a
    // malicious agent cannot bloat the workflow_instances JSONB column. 32 KB for
    // the log summary (verbose tool traces), 2 KB for the short error / branch / sha
    // fields.
    public const int MaxAgentLogSummaryChars = 32 * 1024;
    public const int MaxShortStringChars = 2 * 1024;

    // Review-session 2026-06-30 finding 6: the per-string clamp above bounds each entry
    // but NOT the array LENGTH — a 4 MB result.json can carry ~1M tiny file entries
    // (~50-90 MB alloc across API+engine per collect, persisted to JSONB). Cap the
    // files_changed COUNT (enumeration stops at the cap, bounding allocation), and clamp
    // tokens_used to a sane ceiling so a poisoned value can't corrupt cost/analytics.
    public const int MaxFilesChangedCount = 2000;
    public const int MaxTokensUsed = 100_000_000;

    public static AgentResultArtifact? ParseResultJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            var filesChanged = new List<string>();
            if (root.TryGetProperty("files_changed", out var fc) && fc.ValueKind == JsonValueKind.Array)
            {
                foreach (var f in fc.EnumerateArray())
                {
                    // Finding 6: bound the COUNT (not just each entry) — stop enumerating
                    // at the cap so a million-entry array can't balloon the allocation.
                    if (filesChanged.Count >= MaxFilesChangedCount) break;
                    if (f.ValueKind == JsonValueKind.String)
                    {
                        var s = f.GetString();
                        if (!string.IsNullOrEmpty(s))
                        {
                            filesChanged.Add(Clamp(s, MaxShortStringChars)!);
                        }
                    }
                }
            }

            // Review-session 2026-04-20 finding 6 (+ finding 8 hint): clamp every
            // string field so a malicious agent cannot bloat the
            // workflow_instances.Result JSONB column or other downstream persistence
            // with multi-MB strings.
            return new AgentResultArtifact(
                Success: ReadBool(root, "success") ?? false,
                Task: Clamp(ReadString(root, "task"), MaxShortStringChars) ?? string.Empty,
                IssueNumber: ReadInt(root, "issue_number") ?? 0,
                BranchName: Clamp(ReadString(root, "branch_name"), MaxShortStringChars) ?? string.Empty,
                TammaSessionId: Clamp(ReadString(root, "tamma_session_id"), MaxShortStringChars) ?? string.Empty,
                FilesChanged: filesChanged.ToArray(),
                PrNumber: ReadInt(root, "pr_number"),
                CommitSha: Clamp(ReadString(root, "commit_sha"), MaxShortStringChars) ?? string.Empty,
                ErrorMessage: Clamp(ReadString(root, "error_message"), MaxShortStringChars),
                AgentLogSummary: Clamp(ReadString(root, "agent_log_summary"), MaxAgentLogSummaryChars),
                TokensUsed: Math.Clamp(ReadInt(root, "tokens_used") ?? 0, 0, MaxTokensUsed),
                DurationSeconds: ReadInt(root, "duration_seconds") ?? 0,
                AgentProvider: Clamp(ReadString(root, "agent_provider"), MaxShortStringChars) ?? "claude-code",
                AgentVersion: Clamp(ReadString(root, "agent_version"), MaxShortStringChars),
                Review: ReadReview(root),
                SecurityScan: ReadSecurityScan(root),
                Report: ReadReport(root),
                Hygiene: ReadHygiene(root),
                FailureKind: AgentFailureKinds.Normalize(ReadString(root, "failure_kind")),
                Phases: ReadPhases(root),
                AgentModel: ReadModelId(root, "agent_model"),
                Tests: ReadTests(root),
                TestCheck: ReadTestCheck(root),
                Unavailable: ReadUnavailable(root),
                RefusedAddresses: ReadRefusedAddresses(root));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>The artifact a review run uploads after its result, holding the exact-string check.</summary>
    public const string ExactCheckArtifactName = "tamma-exact-check";

    /// <summary>The file in <see cref="ExactCheckArtifactName"/>.</summary>
    public const string ExactCheckFileName = "tamma-exact-check.json";

    /// <summary>
    /// The exact-string check file (<c>{ms, exact_check: [...]}</c>). It is written after the
    /// branch's code ran, so it is read with the same caps as everything else and never
    /// trusted further: an unknown outcome is not proven. Null when unreadable or empty.
    /// </summary>
    public static AgentExactCheckReport? ParseExactCheckJson(string json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object || ReadExactCheck(root) is not { } strings) return null;
            long? ms = root.TryGetProperty("ms", out var m) && m.ValueKind == JsonValueKind.Number
                && m.TryGetInt64(out var v) && v >= 0 && v <= 86_400_000 ? v : null;
            return new AgentExactCheckReport(strings, ms);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// The <c>security_scan</c> object, or null when absent or not a report. Clamped by
    /// <see cref="Tamma.Core.Security.SecurityScanReport.Read"/>.
    /// </summary>
    internal static Tamma.Core.Security.SecurityScanReport? ReadSecurityScan(JsonElement root)
        => root.TryGetProperty("security_scan", out var s)
            ? Tamma.Core.Security.SecurityScanReport.Read(s)
            : null;

    /// <summary>
    /// A model id (letters, digits, <c>. _ : / -</c>, an optional <c>[suffix]</c>), or null when
    /// absent or not a model id. The runner checks the same shape; this keeps other text out.
    /// </summary>
    internal static string? ReadModelId(JsonElement root, string name)
    {
        var value = ReadString(root, name);
        return value is not null && ModelIds.IsModelId(value) ? value : null;
    }

    /// <summary>
    /// The <c>tests</c> list: each entry with a known phase, in the known shape. Unknown
    /// words become <c>none</c> / null, counts that are not whole and non-negative become 0,
    /// names are capped and the output tail is cut to its end; names and tail have
    /// credential shapes removed. Null when absent or when no entry has a known phase.
    /// </summary>
    internal static IReadOnlyList<AgentTestMeasurement>? ReadTests(JsonElement root)
    {
        if (!root.TryGetProperty("tests", out var ts) || ts.ValueKind != JsonValueKind.Array) return null;
        var tests = new List<AgentTestMeasurement>();
        foreach (var t in ts.EnumerateArray())
        {
            if (tests.Count >= AgentTestMeasurement.MaxPhases) break;
            if (t.ValueKind != JsonValueKind.Object) continue;
            var phase = ReadString(t, "phase");
            if (phase is null || !AgentTestMeasurement.Phases.Contains(phase)) continue;
            var source = ReadString(t, "source");
            var format = ReadString(t, "format");
            var counts = t.TryGetProperty("counts", out var c) && c.ValueKind == JsonValueKind.Object ? c : default;
            // Redacted before it is cut, so a cut cannot split a credential out of its shape.
            var tail = Tamma.Core.Redaction.CredentialRedactor.RedactKeepLines(ReadString(t, "tail") ?? "") ?? "";
            if (tail.Length > AgentTestMeasurement.MaxTailChars)
            {
                var start = tail.Length - AgentTestMeasurement.MaxTailChars;
                if (char.IsLowSurrogate(tail[start])) start++;
                tail = tail[start..];
            }
            source = source is not null && AgentTestMeasurement.Sources.Contains(source) ? source : "none";
            tests.Add(new AgentTestMeasurement(
                phase,
                source,
                format is not null && AgentTestMeasurement.Formats.Contains(format) ? format : null,
                t.TryGetProperty("exit_code", out var e) && e.ValueKind == JsonValueKind.Number && e.TryGetInt32(out var code) ? code : null,
                t.TryGetProperty("timed_out", out var to) && to.ValueKind == JsonValueKind.True,
                Count(counts, "passed"), Count(counts, "failed"), Count(counts, "skipped"),
                TestNames(t, "passed"), TestNames(t, "failed"), TestNames(t, "skipped"),
                tail,
                source == "none" && ReadString(t, "reason") is { } reason && AgentTestMeasurement.NoneReasons.Contains(reason) ? reason : null));
        }
        return tests.Count == 0 ? null : tests;

        static int Count(JsonElement counts, string name)
            => counts.ValueKind == JsonValueKind.Object && counts.TryGetProperty(name, out var n)
                && n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var v) && v >= 0 ? v : 0;
    }

    /// <summary>
    /// The <c>test_check</c> object: red and green each with a known outcome, known reason words,
    /// and capped, redacted name lists. A side with an unknown outcome is null; null when both are.
    /// </summary>
    internal static AgentTestCheck? ReadTestCheck(JsonElement root)
    {
        if (!root.TryGetProperty("test_check", out var c) || c.ValueKind != JsonValueKind.Object) return null;
        AgentRedCheck? red = null;
        if (c.TryGetProperty("red", out var r) && r.ValueKind == JsonValueKind.Object
            && ReadString(r, "outcome") is { } ro && AgentRedCheck.Outcomes.Contains(ro))
        {
            var reasons = new List<string>();
            if (r.TryGetProperty("reasons", out var rs) && rs.ValueKind == JsonValueKind.Array)
                foreach (var x in rs.EnumerateArray())
                    if (x.ValueKind == JsonValueKind.String && x.GetString() is { } w
                        && AgentRedCheck.ReasonWords.Contains(w) && !reasons.Contains(w))
                        reasons.Add(w);
            red = new AgentRedCheck(ro,
                r.TryGetProperty("attempts", out var a) && a.ValueKind == JsonValueKind.Number && a.TryGetInt32(out var n) && n is 1 or 2 ? n : null,
                reasons, TestNames(r, "new_failing"), TestNames(r, "broken"), TestNames(r, "environment"),
                TestNames(r, "already_passing"), TestNames(r, "guards"));
        }
        AgentGreenCheck? green = null;
        if (c.TryGetProperty("green", out var g) && g.ValueKind == JsonValueKind.Object
            && ReadString(g, "outcome") is { } go && AgentGreenCheck.Outcomes.Contains(go))
            green = new AgentGreenCheck(go, TestNames(g, "failing"));
        return red is null && green is null ? null : new AgentTestCheck(red, green);
    }

    /// <summary>
    /// The <c>unavailable</c> list: what the agent's job could not run and why. Entries with an
    /// unknown reason are dropped; names are capped and redacted. Null when nothing is left.
    /// </summary>
    internal static IReadOnlyList<AgentUnavailable>? ReadUnavailable(JsonElement root)
    {
        if (!root.TryGetProperty("unavailable", out var us) || us.ValueKind != JsonValueKind.Array) return null;
        var list = new List<AgentUnavailable>();
        foreach (var u in us.EnumerateArray())
        {
            if (list.Count >= AgentTestMeasurement.MaxNames) break;
            if (u.ValueKind != JsonValueKind.Object || ReadString(u, "needs") is not { } needs
                || !AgentUnavailable.Reasons.Contains(needs) || string.IsNullOrWhiteSpace(ReadString(u, "name"))) continue;
            list.Add(new AgentUnavailable(
                Clamp(Tamma.Core.Redaction.CredentialRedactor.RedactKeepLines(ReadString(u, "name")), AgentTestMeasurement.MaxNameChars)!, needs));
        }
        return list.Count == 0 ? null : list;
    }

    /// <summary>
    /// The <c>refused_addresses</c> list: name:port, in the runner's own shape. Anything else is
    /// dropped, since the names are text the agent chose. Null when nothing is left.
    /// </summary>
    internal static IReadOnlyList<string>? ReadRefusedAddresses(JsonElement root)
    {
        if (!root.TryGetProperty("refused_addresses", out var rs) || rs.ValueKind != JsonValueKind.Array) return null;
        var list = rs.EnumerateArray()
            .Where(r => r.ValueKind == JsonValueKind.String).Select(r => r.GetString()!)
            .Where(r => RefusedAddress.IsMatch(r)).Take(20).ToList();
        return list.Count == 0 ? null : list;
    }

    private static readonly System.Text.RegularExpressions.Regex RefusedAddress =
        new(@"\A[A-Za-z0-9._?*-]{1,60}:[0-9]{1,5}\z", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// The <c>exact_check</c> list: each entry with an id shaped like <c>ASK-2.1</c>, a known
    /// outcome (unknown words become <c>not_measured</c>, never <c>proven</c>), at most
    /// <see cref="AgentExactCheck.MaxRuns"/> runs with capped, redacted names. Null when absent or empty.
    /// </summary>
    internal static IReadOnlyList<AgentExactCheck>? ReadExactCheck(JsonElement root)
    {
        if (!root.TryGetProperty("exact_check", out var xs) || xs.ValueKind != JsonValueKind.Array) return null;
        var checks = new List<AgentExactCheck>();
        foreach (var x in xs.EnumerateArray())
        {
            if (checks.Count >= AgentExactCheck.MaxEntries) break;
            if (x.ValueKind != JsonValueKind.Object || ReadString(x, "id") is not { } id || !ExactId.IsMatch(id)) continue;
            var outcome = ReadString(x, "outcome") is { } o && AgentExactCheck.Outcomes.Contains(o) ? o : "not_measured";
            var runs = new List<AgentExactRun>();
            if (x.TryGetProperty("runs", out var rs) && rs.ValueKind == JsonValueKind.Array)
                foreach (var r in rs.EnumerateArray())
                {
                    if (runs.Count >= AgentExactCheck.MaxRuns) break;
                    if (r.ValueKind != JsonValueKind.Object) continue;
                    var point = ReadString(r, "point");
                    var failing = TestNames(r, "failing");
                    runs.Add(new AgentExactRun(
                        Whole(r, "place", AgentExactCheck.MaxPlaces),
                        point is not null && AgentExactRun.Points.Contains(point) ? point : null,
                        r.TryGetProperty("caught", out var c) && c.ValueKind == JsonValueKind.True,
                        Whole(r, "failing_count", int.MaxValue),
                        failing.Count > AgentExactCheck.MaxNames ? failing.Take(AgentExactCheck.MaxNames).ToList() : failing,
                        Whole(r, "ms", int.MaxValue)));
                }
            var files = new List<AgentExactFile>();
            if (x.TryGetProperty("files", out var fs) && fs.ValueKind == JsonValueKind.Array)
                foreach (var f in fs.EnumerateArray())
                {
                    if (files.Count >= AgentExactCheck.MaxFiles) break;
                    if (f.ValueKind == JsonValueKind.Object && ReadString(f, "path") is { Length: > 0 and <= AgentExactCheck.MaxPathChars } path
                        && ReadString(f, "sha256") is { } sha && Sha256Hex.IsMatch(sha))
                        files.Add(new AgentExactFile(path, sha));
                }
            var textSha = ReadString(x, "text_sha256");
            var changeSha = ReadString(x, "change_sha256") is { } cs && Sha256Hex.IsMatch(cs) ? cs : null;
            // A kept verdict is one the runner may keep: proven or not proven, for a string with
            // a hash, the change it was kept for and at least one file holding it. Anything else
            // claiming reuse is not.
            var isReused = x.TryGetProperty("reused", out var reused) && reused.ValueKind == JsonValueKind.True
                && Tamma.Core.Acceptance.ExactStrings.Reusable.Contains(outcome)
                && textSha is not null && Sha256Hex.IsMatch(textSha) && changeSha is not null && files.Count > 0 && runs.Count == 0;
            // Proven needs a run that caught the change, unless it is an earlier proof kept
            // because the files holding the string did not change: a check that ran nothing
            // new proved nothing new.
            if (outcome == "proven" && !isReused && !runs.Any(r => r.Caught)) outcome = "not_proven";
            checks.Add(new AgentExactCheck(id, outcome, Whole(x, "places", AgentExactCheck.MaxPlaces),
                x.TryGetProperty("cap_hit", out var cap) && cap.ValueKind == JsonValueKind.True, runs,
                textSha is not null && Sha256Hex.IsMatch(textSha) ? textSha : null,
                files,
                isReused,
                changeSha,
                x.TryGetProperty("in_tests", out var inTests) && inTests.ValueKind == JsonValueKind.True));
        }
        return checks.Count == 0 ? null : checks;

        static int Whole(JsonElement obj, string name, int max)
            => obj.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number
                && n.TryGetInt32(out var v) && v >= 0 && v <= max ? v : 0;
    }

    private static readonly System.Text.RegularExpressions.Regex Sha256Hex =
        new("^[0-9a-f]{64}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    private static readonly System.Text.RegularExpressions.Regex ExactId =
        new(@"^[A-Za-z]{1,16}-[0-9]{1,6}\.[0-9]{1,4}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>At most <see cref="AgentTestMeasurement.MaxNames"/> test names, each capped and redacted.</summary>
    private static IReadOnlyList<string> TestNames(JsonElement obj, string name)
    {
        var names = new List<string>();
        if (!obj.TryGetProperty(name, out var a) || a.ValueKind != JsonValueKind.Array) return names;
        foreach (var n in a.EnumerateArray())
        {
            if (names.Count >= AgentTestMeasurement.MaxNames) break;
            if (n.ValueKind != JsonValueKind.String || string.IsNullOrWhiteSpace(n.GetString())) continue;
            // Redacted before it is cut, so a cut cannot split a credential out of its shape.
            names.Add(Clamp(Tamma.Core.Redaction.CredentialRedactor.RedactKeepLines(n.GetString()),
                AgentTestMeasurement.MaxNameChars)!);
        }
        return names;
    }

    /// <summary>
    /// The <c>phases</c> list, or null when absent or when any entry is not a known phase
    /// with a whole, non-negative <c>ms</c>, or the phases are out of order.
    /// </summary>
    internal static IReadOnlyList<AgentRunPhase>? ReadPhases(JsonElement root)
    {
        if (!root.TryGetProperty("phases", out var ps) || ps.ValueKind != JsonValueKind.Array) return null;
        var phases = new List<AgentRunPhase>();
        var lastIndex = -1;
        foreach (var p in ps.EnumerateArray())
        {
            if (p.ValueKind != JsonValueKind.Object) return null;
            var name = ReadString(p, "phase");
            var index = name is null ? -1 : AgentRunPhase.Names.ToList().IndexOf(name);
            if (index <= lastIndex) return null;
            if (!p.TryGetProperty("ms", out var ms) || ms.ValueKind != JsonValueKind.Number
                || !ms.TryGetInt64(out var value) || value < 0) return null;
            phases.Add(new AgentRunPhase(name!, value));
            lastIndex = index;
        }
        return phases.Count == 0 ? null : phases;
    }

    /// <summary>The runner passes a report of at most 64 KB; anything larger is dropped here too.</summary>
    public const int MaxReportChars = 64 * 1024;

    /// <summary>
    /// The <c>report</c> object (the structured report a plan asked the agent to write at
    /// <c>.tamma/report.json</c>) as compact JSON, or null when absent, not an object, or too
    /// large. The flow that asked for it reads and checks the contents.
    /// </summary>
    internal static string? ReadReport(JsonElement root)
    {
        if (!root.TryGetProperty("report", out var r) || r.ValueKind != JsonValueKind.Object) return null;
        // Compact: result.json may be pretty-printed, which must not count against the cap.
        var json = JsonSerializer.Serialize(r);
        return json.Length > MaxReportChars ? null : json;
    }

    public const int MaxReviewComments = 200;
    public const int MaxReviewTextChars = 4 * 1024;

    /// <summary>
    /// The <c>review</c> object, or null when absent or not a valid verdict. The decision must
    /// be exactly approve or request_changes — anything else is no verdict (fail-closed).
    /// </summary>
    internal static ReviewVerdict? ReadReview(JsonElement root)
    {
        if (!root.TryGetProperty("review", out var r) || r.ValueKind != JsonValueKind.Object) return null;
        var decision = ReadString(r, "decision")?.Trim().ToLowerInvariant();
        if (decision is not (ReviewVerdict.Approve or ReviewVerdict.RequestChanges)) return null;

        var comments = new List<ReviewVerdictComment>();
        if (r.TryGetProperty("comments", out var cs) && cs.ValueKind == JsonValueKind.Array)
        {
            foreach (var c in cs.EnumerateArray())
            {
                if (comments.Count >= MaxReviewComments) break;
                if (c.ValueKind != JsonValueKind.Object) continue;
                var text = Clamp(ReadString(c, "comment"), MaxReviewTextChars);
                if (string.IsNullOrWhiteSpace(text)) continue;
                comments.Add(new ReviewVerdictComment(
                    Clamp(ReadString(c, "file"), MaxShortStringChars) ?? string.Empty,
                    ReadInt(c, "line"),
                    text,
                    Clamp(ReadString(c, "severity"), 32) ?? "minor"));
            }
        }
        return new ReviewVerdict(decision, Clamp(ReadString(r, "summary"), MaxReviewTextChars) ?? string.Empty, comments);
    }

    private static AgentHygieneReceipt? ReadHygiene(JsonElement root)
    {
        if (!root.TryGetProperty("hygiene", out var h) || h.ValueKind != JsonValueKind.Object) return null;
        var secrets = h.TryGetProperty("counts", out var c) && c.ValueKind == JsonValueKind.Object
            ? ReadInt(c, "secret") ?? 0
            : 0;
        return new AgentHygieneReceipt(
            WorkflowId: Clamp(ReadString(h, "workflow_id"), MaxShortStringChars) ?? string.Empty,
            StepId: Clamp(ReadString(h, "step_id"), MaxShortStringChars) ?? string.Empty,
            Outcome: Clamp(ReadString(h, "outcome"), MaxShortStringChars) ?? string.Empty,
            WorkflowOutcome: Clamp(ReadString(h, "workflow_outcome"), MaxShortStringChars) ?? string.Empty,
            SecretCount: Math.Max(0, secrets));
    }

    /// <summary>At most <paramref name="maxChars"/> characters, never ending in half of a surrogate pair.</summary>
    public static string? Clamp(string? value, int maxChars)
    {
        if (value is null) return null;
        if (value.Length <= maxChars) return value;
        var cut = maxChars;
        if (cut > 0 && char.IsHighSurrogate(value[cut - 1])) cut--;
        return value.Substring(0, cut);
    }

    private static string? ReadString(JsonElement el, string name) =>
        el.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;

    private static int? ReadInt(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.Number when p.TryGetInt32(out var n) => n,
            JsonValueKind.String when int.TryParse(p.GetString(), out var s) => s,
            _ => null
        };
    }

    private static bool? ReadBool(JsonElement el, string name)
    {
        if (!el.TryGetProperty(name, out var p)) return null;
        return p.ValueKind switch
        {
            JsonValueKind.True => true,
            JsonValueKind.False => false,
            JsonValueKind.String when bool.TryParse(p.GetString(), out var b) => b,
            _ => null
        };
    }
}
