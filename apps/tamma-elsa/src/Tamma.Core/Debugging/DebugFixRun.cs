using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.Core.Debugging;

/// <summary>
/// The pure rules of how the SaaS <c>debugging</c> and <c>testing-pipeline</c> workflows
/// change code: the regression test and the fix are agent runs in the customer's runner on
/// the PR branch, which commit and push there. This class builds their plans and judges what
/// came back. No I/O.
///
/// <para>A debugging fix counts only when the run committed changed files, its receipt
/// (<c>.tamma/report.json</c>) carries the <see cref="DebugChecklist"/> evidence, the
/// regression test is on the branch, and CI then passed on exactly the fix commit. A
/// testing-pipeline auto-fix (<see cref="QualityFixPlanJson"/>) follows the same rules with
/// the quality checklist and no regression test.</para>
/// </summary>
public static class DebugFixRun
{
    /// <summary>The runner task of the fix run (commits and pushes to the branch).</summary>
    public const string FixTask = "fix";

    /// <summary>The runner task of the regression-test run (commits and pushes the test).</summary>
    public const string RegressionTask = DebugFlows.WriteTask;

    /// <summary>The plan kind the runner reads to give the fix run its own instructions.</summary>
    public const string FixPlanKind = "debug-fix";

    /// <summary>The plan kind of a testing-pipeline auto-fix run.</summary>
    public const string QualityFixPlanKind = "quality-fix";

    /// <summary>Why a debugging session was not resolved. Stamped on the escalation.</summary>
    public static class Reason
    {
        public const string NoBranch = "no-branch";
        public const string FixRunFailed = "fix-run-failed";
        public const string NoCommit = "fix-no-commit";
        public const string NoChangedFiles = "fix-no-changed-files";
        public const string ReceiptMissing = "fix-receipt-missing";
        public const string NotFixed = "fix-not-fixed";
        public const string Masking = "fix-masks-symptom";
        public const string EvidenceMissing = "fix-evidence-missing";
        public const string RegressionTestMissing = "regression-test-missing";
        public const string RegressionNotCommitted = "regression-test-not-committed";
        public const string CiShaMismatch = "ci-sha-mismatch";
        public const string CiUnsupported = "ci-unsupported";
    }

    /// <summary>The plain-English detail of a reason code.</summary>
    public static string DetailFor(string reason) => reason switch
    {
        Reason.NoBranch => "no repository or branch was given, so a fix could not be committed",
        Reason.FixRunFailed => "the fix run did not finish",
        Reason.NoCommit => "the fix run committed nothing to the branch",
        Reason.NoChangedFiles => "the fix run reported no changed files",
        Reason.ReceiptMissing => "the fix run wrote no readable .tamma/report.json",
        Reason.NotFixed => "the fix run reported that it did not fix the problem",
        Reason.Masking => "the fix hides the symptom instead of removing its cause",
        Reason.EvidenceMissing => "the fix run's receipt lacks required evidence",
        Reason.RegressionTestMissing => "no regression test for the defect is on the branch",
        Reason.RegressionNotCommitted => "the regression-test run did not commit a failing test to the branch",
        Reason.CiShaMismatch => "CI did not run on the commit under test",
        Reason.CiUnsupported => "the platform cannot run CI, so the fix could not be verified",
        _ => reason,
    };

    // ── Plans ────────────────────────────────────────────────────────────

    /// <summary>The plan of the regression-test run (tester / write-regression-test).</summary>
    public static string RegressionPlanJson(string? defect, string? hypothesis, string? errors, int attempt)
        => new JsonObject
        {
            ["kind"] = "debug-regression-test",
            ["attempt"] = attempt,
            ["defect"] = Cap(defect, 8_000),
            ["hypothesis"] = Cap(hypothesis, 4_000),
            ["errors"] = Cap(errors, DebugFlows.MaxEvidenceChars),
            ["instructions"] =
                "Write a regression test that reproduces the defect above: it fails now and passes once the defect " +
                "is fixed. Use the project's test framework and layout. Do not fix the defect. Run the test and " +
                "confirm it fails for the reason the defect gives. Write .tamma/report.json as " +
                "{\"reproduced\":true|false,\"how\":\"the test and the command that runs it\",\"testFiles\":[\"path\"]}.",
        }.ToJsonString();

    /// <summary>
    /// The plan of the fix run (developer / implement-fix). It names the root cause, the
    /// failures, the regression test already on the branch (if any), the checklist and the
    /// receipt the runner must write.
    /// </summary>
    public static string FixPlanJson(
        string? defect, string? rootCause, string? suggestedFix, IReadOnlyList<string>? affectedFiles,
        string? failures, IReadOnlyList<string>? regressionTestFiles, string? debugMode, int attempt)
    {
        var checklist = new JsonArray();
        foreach (var code in DebugChecklist.FixReport)
            checklist.Add(new JsonObject { ["check"] = code, ["mustRun"] = DebugChecklist.FixMustRun.Contains(code), ["what"] = DebugChecklist.Describe[code] });
        var after = new JsonArray();
        foreach (var code in DebugChecklist.VerifyReport)
            after.Add(new JsonObject { ["check"] = code, ["mustRun"] = DebugChecklist.VerifyMustRun.Contains(code), ["what"] = DebugChecklist.Describe[code] });

        var plan = new JsonObject
        {
            ["kind"] = FixPlanKind,
            ["attempt"] = attempt,
            ["debugMode"] = debugMode ?? "",
            ["defect"] = Cap(defect, 8_000),
            ["rootCause"] = Cap(rootCause, 4_000),
            ["suggestedFix"] = Cap(suggestedFix, 4_000),
            ["affectedFiles"] = ToArray(affectedFiles),
            ["failures"] = Cap(failures, DebugFlows.MaxEvidenceChars),
            ["regressionTestFiles"] = ToArray(regressionTestFiles),
            ["checklist"] = checklist,
            ["afterTheFix"] = after,
            ["masking"] = ToArray(DebugChecklist.MaskingCodes.OrderBy(c => c, StringComparer.Ordinal).ToList()),
            ["instructions"] =
                "Fix the defect at the root cause named above. Do every checklist step, then every afterTheFix step, " +
                "and record each in the receipt with the commands you ran and a short summary of what they showed. " +
                "A step you could not do is reported as unavailable or not_applicable, never left out; a mustRun step " +
                "must be done. Keep the regression test on the branch passing; if regressionTestFiles is empty, add one. " +
                "Do not weaken, skip or delete a test. List under masking any way the change hides the symptom (" +
                string.Join(", ", DebugChecklist.MaskingCodes.OrderBy(c => c, StringComparer.Ordinal)) + "); it should be empty. " +
                "Write .tamma/report.json as {\"fixed\":true|false,\"summary\":\"one line\",\"regressionTest\":\"path\"," +
                "\"checks\":[{\"check\":\"error_handling\",\"status\":\"done|failed|unavailable|not_applicable\",\"commands\":[\"…\"],\"evidence\":\"…\"}]," +
                "\"verify\":[{\"check\":\"repro\",\"status\":\"…\",\"commands\":[\"…\"],\"evidence\":\"…\"}],\"masking\":[]}.",
        };
        return plan.ToJsonString();
    }

    /// <summary>
    /// The plan of a testing-pipeline auto-fix run (developer / implement-fix, task fix). It
    /// lists the issues CI reported, the quality checklist and the receipt the runner must write.
    /// </summary>
    public static string QualityFixPlanJson(string? issuesJson, string? summary, int attempt)
    {
        var checklist = new JsonArray();
        foreach (var code in DebugChecklist.QualityFixReport)
            checklist.Add(new JsonObject { ["check"] = code, ["mustRun"] = DebugChecklist.QualityFixMustRun.Contains(code), ["what"] = DebugChecklist.Describe[code] });
        var masking = DebugChecklist.MaskingCodes.OrderBy(c => c, StringComparer.Ordinal).ToList();

        return new JsonObject
        {
            ["kind"] = QualityFixPlanKind,
            ["attempt"] = attempt,
            ["issues"] = ParseArray(issuesJson),
            ["summary"] = Cap(summary, 4_000),
            ["checklist"] = checklist,
            ["masking"] = ToArray(masking),
            ["instructions"] =
                "Fix each issue above at its cause. Do every checklist step and record each in the receipt with the " +
                "commands you ran and a short summary of what they showed. A step you could not do is reported as " +
                "unavailable or not_applicable, never left out; a mustRun step must be done. Do not weaken, skip or " +
                "delete a test, and do not add lint-disable comments, coverage exclusions or audit ignores to hide an " +
                "issue. List under masking any way the change hides an issue (" + string.Join(", ", masking) + "); it " +
                "should be empty. Write .tamma/report.json as {\"fixed\":true|false,\"summary\":\"one line\"," +
                "\"checks\":[{\"check\":\"fix_issues\",\"status\":\"done|failed|unavailable|not_applicable\",\"commands\":[\"…\"],\"evidence\":\"…\"}],\"masking\":[]}.",
        }.ToJsonString();
    }

    // ── Verdicts ─────────────────────────────────────────────────────────

    /// <summary>What the regression-test run left on the branch.</summary>
    public sealed record RegressionVerdict(bool Committed, string CommitSha, IReadOnlyList<string> TestFiles, string How);

    /// <summary>
    /// Read the regression-test run. It counts only when the run finished, reported
    /// <c>reproduced: true</c>, and committed changed files to the branch.
    /// </summary>
    public static RegressionVerdict EvaluateRegression(bool runOk, string? commitSha, string? filesChangedJson, string? reportJson)
    {
        var report = ParseObject(reportJson);
        var reproduced = report is not null && TryBool(report, "reproduced", out var r) && r;
        var files = ParseFiles(filesChangedJson);
        var testFiles = StrArray(report, "testFiles").Where(f => files.Contains(f, StringComparer.Ordinal)).ToList();
        if (testFiles.Count == 0) testFiles = files.ToList();
        var committed = runOk && reproduced && !string.IsNullOrWhiteSpace(commitSha) && files.Count > 0;
        return new RegressionVerdict(committed, committed ? commitSha!.Trim() : "", committed ? testFiles : Array.Empty<string>(),
            Str(report, "how") ?? "");
    }

    /// <summary>What the fix run left on the branch, and whether it is accepted.</summary>
    public sealed record FixVerdict(
        bool Accepted, string Reason, IReadOnlyList<string> Missing, string CommitSha,
        IReadOnlyList<string> FilesChanged, string RegressionTest, string Summary)
    {
        /// <summary>The reason and its plain-English detail, with the missing evidence codes.</summary>
        public string Detail => Accepted
            ? ""
            : DetailFor(Reason) + (Missing.Count > 0 ? $" ({string.Join(", ", Missing)})" : "");
    }

    /// <summary>
    /// Judge the fix run. In order: the run finished; it committed; it changed files; it wrote a
    /// readable receipt; the receipt says fixed; nothing masks the symptom; a regression test is on
    /// the branch (one the earlier regression run committed, or one this run committed); every
    /// checklist and after-the-fix check is reported, the must-run ones ran with a command, and none
    /// failed. Pure.
    /// </summary>
    public static FixVerdict EvaluateFix(
        bool runOk, string? commitSha, string? filesChangedJson, string? reportJson,
        IReadOnlyCollection<string>? regressionTestFiles)
    {
        var (rejected, report, sha, files, summary) = ReadCommittedFix(runOk, commitSha, filesChangedJson, reportJson);
        if (rejected is not null) return rejected;
        FixVerdict Reject(string reason, IReadOnlyList<string>? missing = null, string regression = "")
            => new(false, reason, missing ?? Array.Empty<string>(), sha, files, regression, summary);

        var known = new HashSet<string>(regressionTestFiles ?? Array.Empty<string>(), StringComparer.Ordinal);
        var named = Str(report, "regressionTest")?.Trim() ?? "";
        // The test is on the branch when the regression run committed it, or this run committed the file it names.
        var regression = known.Count > 0
            ? (known.Contains(named) ? named : known.First())
            : (named.Length > 0 && files.Contains(named, StringComparer.Ordinal) ? named : "");
        if (regression.Length == 0) return Reject(Reason.RegressionTestMissing);

        var missing = new List<string>();
        CheckSection(report!, "checks", DebugChecklist.FixReport, DebugChecklist.FixMustRun, missing);
        CheckSection(report!, "verify", DebugChecklist.VerifyReport, DebugChecklist.VerifyMustRun, missing);
        if (missing.Count > 0) return Reject(Reason.EvidenceMissing, missing, regression);

        return new FixVerdict(true, "", Array.Empty<string>(), sha, files, regression, summary);
    }

    /// <summary>
    /// Judge a testing-pipeline auto-fix run. The same order as <see cref="EvaluateFix"/> (the
    /// run finished, committed changed files, wrote a readable receipt that says fixed, masks
    /// nothing), then every <see cref="DebugChecklist.QualityFixReport"/> check is reported, the
    /// must-run ones ran with a command, and none failed. No regression test is required. Pure.
    /// </summary>
    /// <param name="previousHeadSha">The branch head CI ran on before the fix. A run that reports
    /// this same commit pushed nothing new (e.g. it only dirtied a submodule), so it is NoCommit.</param>
    public static FixVerdict EvaluateQualityFix(bool runOk, string? commitSha, string? filesChangedJson, string? reportJson,
        string? previousHeadSha = null)
    {
        if (runOk && CiRanOn(commitSha, previousHeadSha))
            return new FixVerdict(false, Reason.NoCommit, Array.Empty<string>(), commitSha!.Trim(),
                ParseFiles(filesChangedJson), "", "");
        var (rejected, report, sha, files, summary) = ReadCommittedFix(runOk, commitSha, filesChangedJson, reportJson);
        if (rejected is not null) return rejected;

        var missing = new List<string>();
        CheckSection(report!, "checks", DebugChecklist.QualityFixReport, DebugChecklist.QualityFixMustRun, missing);
        return missing.Count > 0
            ? new FixVerdict(false, Reason.EvidenceMissing, missing, sha, files, "", summary)
            : new FixVerdict(true, "", Array.Empty<string>(), sha, files, "", summary);
    }

    /// <summary>
    /// The checks every fix run shares: it finished, committed, changed files, wrote a readable
    /// receipt that says fixed, and lists no masking. Returns the rejection, or null and the receipt.
    /// </summary>
    private static (FixVerdict? Rejected, JsonObject? Report, string Sha, IReadOnlyList<string> Files, string Summary)
        ReadCommittedFix(bool runOk, string? commitSha, string? filesChangedJson, string? reportJson)
    {
        var files = ParseFiles(filesChangedJson);
        var sha = commitSha?.Trim() ?? "";
        FixVerdict Reject(string reason, string summary = "", IReadOnlyList<string>? missing = null)
            => new(false, reason, missing ?? Array.Empty<string>(), sha, files, "", summary);

        if (!runOk) return (Reject(Reason.FixRunFailed), null, sha, files, "");
        if (sha.Length == 0) return (Reject(Reason.NoCommit), null, sha, files, "");
        if (files.Count == 0) return (Reject(Reason.NoChangedFiles), null, sha, files, "");

        var report = ParseObject(reportJson);
        if (report is null) return (Reject(Reason.ReceiptMissing), null, sha, files, "");
        var summary = Cap(Str(report, "summary"), 300);
        if (!(TryBool(report, "fixed", out var fixedFlag) && fixedFlag)) return (Reject(Reason.NotFixed, summary), report, sha, files, summary);

        // Only known codes reach the escalation detail; anything else the agent wrote is "other".
        var masking = StrArray(report, "masking")
            .Select(m => DebugChecklist.MaskingCodes.Contains(m) ? m : "other").Distinct().ToList();
        if (masking.Count > 0)
            return (Reject(Reason.Masking, summary, masking.Select(m => "masking:" + m).ToList()), report, sha, files, summary);

        return (null, report, sha, files, summary);
    }

    /// <summary>
    /// True when CI ran on exactly <paramref name="expectedSha"/>. Either side unknown is not a
    /// match: a pass on some other commit verifies nothing.
    /// </summary>
    public static bool CiRanOn(string? ciHeadSha, string? expectedSha)
        => !string.IsNullOrWhiteSpace(ciHeadSha) && !string.IsNullOrWhiteSpace(expectedSha)
           && string.Equals(ciHeadSha.Trim(), expectedSha.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>The outcome of the CI run on the fix commit.</summary>
    public static class Verification
    {
        public const string Verified = "Verified";
        public const string TestsFailed = "TestsFailed";
        public const string ShaMismatch = "ShaMismatch";
        public const string Unsupported = "Unsupported";
    }

    /// <summary>
    /// Read the <c>testing-pipeline</c> result for the fix commit: verified only when the CI run's
    /// own conclusion is a success on exactly that commit. The quality gate (coverage, lint) is
    /// not used here: the CI wait carries no coverage numbers. A pass on another commit is a
    /// mismatch (not resolved); a platform without CI cannot verify; anything else is a failed
    /// attempt.
    /// </summary>
    public static string Verify(IDictionary<string, object>? ciOutput, string? fixCommitSha)
    {
        if (ciOutput is null) return Verification.TestsFailed;
        if (Flag(ciOutput, "ciUnsupported")) return Verification.Unsupported;
        if (!CiSucceeded(ciOutput)) return Verification.TestsFailed;
        return CiRanOn(ReadString(ciOutput, "headSha"), fixCommitSha) ? Verification.Verified : Verification.ShaMismatch;
    }

    /// <summary>The CI run concluded <c>success</c>.</summary>
    public static bool CiSucceeded(IDictionary<string, object>? ciOutput)
        => ciOutput is not null
           && string.Equals(ReadString(ciOutput, "ciConclusion"), "success", StringComparison.OrdinalIgnoreCase);

    /// <summary>
    /// The CI run concluded as a failure (GitHub/Gitea <c>failure</c>, GitLab <c>failed</c>).
    /// A cancelled, timed-out or skipped run is not a failure: the tests may never have run.
    /// </summary>
    public static bool CiFailed(IDictionary<string, object>? ciOutput)
    {
        if (ciOutput is null || Flag(ciOutput, "ciUnsupported")) return false;
        var c = ReadString(ciOutput, "ciConclusion");
        return string.Equals(c, "failure", StringComparison.OrdinalIgnoreCase)
            || string.Equals(c, "failed", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The issue number for a run: the given one, else the digits after the last dash of a story
    /// id such as <c>adl-123</c>; 0 when neither has one.
    /// </summary>
    public static int IssueNumberFrom(int issueNumber, string? storyId)
    {
        if (issueNumber > 0) return issueNumber;
        if (string.IsNullOrWhiteSpace(storyId)) return 0;
        var tail = storyId[(storyId.LastIndexOf('-') + 1)..];
        return int.TryParse(tail, out var n) && n > 0 ? n : 0;
    }

    /// <summary>A JSON list of file paths, or empty.</summary>
    public static IReadOnlyList<string> ParseFiles(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return Array.Empty<string>();
        try
        {
            return (JsonSerializer.Deserialize<List<string>>(json) ?? new List<string>())
                .Where(f => !string.IsNullOrWhiteSpace(f)).Select(f => f.Trim()).Distinct(StringComparer.Ordinal).ToList();
        }
        catch (JsonException)
        {
            return Array.Empty<string>();
        }
    }

    private static void CheckSection(JsonObject report, string key, IReadOnlyList<string> required,
        IReadOnlyList<string> mustRun, List<string> missing)
    {
        var reported = new Dictionary<string, (string Status, int Commands)>(StringComparer.Ordinal);
        if (report.TryGetPropertyValue(key, out var node) && node is JsonArray items)
        {
            foreach (var item in items.OfType<JsonObject>())
            {
                var code = Str(item, "check");
                if (string.IsNullOrWhiteSpace(code)) continue;
                var commands = item.TryGetPropertyValue("commands", out var c) && c is JsonArray ca
                    ? ca.Count(x => x is JsonValue v && v.TryGetValue<string>(out var s) && !string.IsNullOrWhiteSpace(s))
                    : 0;
                reported[code] = (Str(item, "status")?.Trim() ?? "", commands);
            }
        }

        foreach (var code in required)
        {
            if (!reported.TryGetValue(code, out var c) || !DebugChecklist.Statuses.Contains(c.Status))
            {
                missing.Add("check:" + code);
                continue;
            }
            var ran = c.Status is DebugChecklist.Done or DebugChecklist.Failed;
            if (mustRun.Contains(code) && !ran) missing.Add("check:" + code);
            else if (ran && c.Commands < 1) missing.Add("commands:" + code);
            if (c.Status == DebugChecklist.Failed) missing.Add("failed:" + code);
        }
    }

    private static JsonArray ToArray(IReadOnlyList<string>? items)
    {
        var a = new JsonArray();
        foreach (var i in items ?? Array.Empty<string>())
            if (!string.IsNullOrWhiteSpace(i)) a.Add(i);
        return a;
    }

    private static JsonArray ParseArray(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return new JsonArray();
        try
        {
            return JsonNode.Parse(json) as JsonArray ?? new JsonArray();
        }
        catch (JsonException)
        {
            return new JsonArray();
        }
    }

    private static bool Flag(IDictionary<string, object> d, string key)
        => d.TryGetValue(key, out var v) && (v is true || (v is string s && bool.TryParse(s, out var b) && b)
                                             || (v is JsonElement e && e.ValueKind == JsonValueKind.True));

    private static string ReadString(IDictionary<string, object> d, string key)
        => d.TryGetValue(key, out var v) ? v?.ToString() ?? "" : "";

    private static JsonObject? ParseObject(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string? Str(JsonObject? o, string key)
        => o is not null && o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    private static IReadOnlyList<string> StrArray(JsonObject? o, string key)
        => o is not null && o.TryGetPropertyValue(key, out var v) && v is JsonArray a
            ? a.OfType<JsonValue>().Select(x => x.TryGetValue<string>(out var s) ? s.Trim() : "").Where(s => s.Length > 0).ToList()
            : Array.Empty<string>();

    private static bool TryBool(JsonObject o, string key, out bool value)
    {
        value = false;
        return o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue(out value);
    }

    private static string Cap(string? s, int max)
        => string.IsNullOrEmpty(s) ? "" : (s.Length <= max ? s : s[..max]);
}
