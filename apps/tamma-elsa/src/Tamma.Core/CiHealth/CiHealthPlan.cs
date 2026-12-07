using System.Globalization;
using System.Text;
using System.Text.Json;

namespace Tamma.Core.CiHealth;

/// <summary>The devops diagnosis of a broken main.</summary>
/// <param name="Cause"><c>code</c>, <c>infra</c>, <c>flaky</c> or <c>unknown</c>.</param>
/// <param name="CulpritSha">The commit that broke main, when the diagnosis names one.</param>
/// <param name="Summary">What broke, in plain words.</param>
public sealed record CiDiagnosis(string Cause, string? CulpritSha, string Summary)
{
    public static readonly CiDiagnosis Unknown = new("unknown", null, "The diagnosis could not be read.");
}

/// <summary>A pull request Tamma merged, with the commit it landed as.</summary>
public sealed record TammaMerge(string Sha, int PrNumber);

/// <summary>
/// Pure helpers for the <c>ci-health</c> workflow: the diagnosis prompt and its parse, the
/// revert choice, the issue drafts and the agent plans. No I/O.
/// </summary>
public static class CiHealthPlan
{
    public const string ModeBroken = "broken";
    public const string ModeQuarantine = "quarantine";

    /// <summary>The role that diagnoses a broken main.</summary>
    public const string DiagnoseRole = "devops";

    /// <summary>The step name recorded for the diagnosis (devops/diagnose-incident).</summary>
    public const string DiagnoseAction = "diagnose-incident";

    /// <summary>The step name recorded for the quarantine (tester/manage-regression).</summary>
    public const string QuarantineRole = "tester";
    public const string QuarantineAction = "manage-regression";

    public static string ShortSha(string? sha) =>
        string.IsNullOrEmpty(sha) ? "" : sha.Length > 7 ? sha[..7] : sha;

    /// <summary>The devops diagnosis prompt. Asks for one JSON object.</summary>
    public static string BuildDiagnosisPrompt(
        string repository, string failingSha, string? runUrl, string? logTail, string? commitsJson)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"CI on the default branch of {repository} failed twice at commit {failingSha} (the second run was a rerun of the failed jobs).");
        if (!string.IsNullOrWhiteSpace(runUrl)) sb.AppendLine($"Run: {runUrl}");
        sb.AppendLine();
        sb.AppendLine("Find the cause. Use only the evidence below.");
        sb.AppendLine();
        sb.AppendLine("## Recent commits on the default branch (newest first)");
        sb.AppendLine(string.IsNullOrWhiteSpace(commitsJson) ? "(not available)" : commitsJson);
        sb.AppendLine();
        sb.AppendLine("## End of the failed job logs");
        sb.AppendLine("```");
        sb.AppendLine(string.IsNullOrWhiteSpace(logTail) ? "(not available)" : logTail);
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Return ONLY one JSON object, nothing else:");
        sb.AppendLine("{\"cause\":\"code|infra|flaky|unknown\",\"culpritSha\":\"the full sha of the one commit that broke it, or empty\",\"summary\":\"what broke and why, in two or three plain sentences\"}");
        sb.AppendLine("Name a culpritSha only when the evidence points to exactly one commit from the list.");
        return sb.ToString();
    }

    /// <summary>Read the diagnosis JSON from the model's answer. Anything unreadable is <see cref="CiDiagnosis.Unknown"/>.</summary>
    public static CiDiagnosis ParseDiagnosis(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return CiDiagnosis.Unknown;
        var start = text.IndexOf('{');
        var end = text.LastIndexOf('}');
        if (start < 0 || end <= start) return CiDiagnosis.Unknown;
        try
        {
            using var doc = JsonDocument.Parse(text[start..(end + 1)]);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return CiDiagnosis.Unknown;
            var cause = Str(root, "cause")?.Trim().ToLowerInvariant();
            if (cause is not ("code" or "infra" or "flaky" or "unknown")) cause = "unknown";
            var culprit = Str(root, "culpritSha")?.Trim();
            if (string.IsNullOrEmpty(culprit) || !IsHex(culprit) || culprit.Length < 7) culprit = null;
            var summary = Str(root, "summary")?.Trim();
            return new CiDiagnosis(cause, culprit, string.IsNullOrEmpty(summary) ? "No summary given." : summary);
        }
        catch (JsonException)
        {
            return CiDiagnosis.Unknown;
        }
    }

    /// <summary>
    /// The Tamma merge to revert, or null. Only when the diagnosis says the cause is code
    /// and names one commit that is a pull request Tamma merged.
    /// </summary>
    public static TammaMerge? PickRevert(CiDiagnosis diagnosis, IReadOnlyList<TammaMerge> tammaMerges)
    {
        if (diagnosis.Cause != "code" || string.IsNullOrEmpty(diagnosis.CulpritSha)) return null;
        var culprit = diagnosis.CulpritSha;
        var matches = tammaMerges
            .Where(m => !string.IsNullOrEmpty(m.Sha)
                && (m.Sha.StartsWith(culprit, StringComparison.OrdinalIgnoreCase)
                    || culprit.StartsWith(m.Sha, StringComparison.OrdinalIgnoreCase)))
            .ToList();
        return matches.Count == 1 ? matches[0] : null;
    }

    public static IReadOnlyList<TammaMerge> ParseTammaMerges(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            return JsonSerializer.Deserialize<List<TammaMerge>>(json, JsonOptions) ?? [];
        }
        catch (JsonException)
        {
            return [];
        }
    }

    public static string SerializeTammaMerges(IEnumerable<TammaMerge> merges) =>
        JsonSerializer.Serialize(merges, JsonOptions);

    /// <summary>The title of the ci-broken issue. One per failing commit (create-issues skips a title that exists).</summary>
    public static string BrokenIssueTitle(string failingSha) => $"CI is broken on main at {ShortSha(failingSha)}";

    /// <summary>The ci-broken issue draft (a one-item create-issues array).</summary>
    public static string BrokenIssueDraftJson(
        string failingSha, string? runUrl, CiDiagnosis diagnosis, TammaMerge? revert)
    {
        var body = new StringBuilder();
        body.AppendLine($"CI failed twice on the default branch at `{failingSha}` (one rerun of the failed jobs did not fix it).");
        if (!string.IsNullOrWhiteSpace(runUrl)) body.AppendLine($"\nRun: {runUrl}");
        body.AppendLine($"\n**Cause:** {diagnosis.Cause}");
        if (!string.IsNullOrEmpty(diagnosis.CulpritSha)) body.AppendLine($"**Likely commit:** `{diagnosis.CulpritSha}`");
        body.AppendLine($"\n{diagnosis.Summary}");
        body.AppendLine(revert is not null
            ? $"\nThe likely commit is #{revert.PrNumber}, which Tamma merged. Tamma is opening a pull request that reverts it. A person merges it."
            : "\nTamma holds its own merges into this repository until main is green again. People can still merge.");
        var labels = new List<string> { CiHealthLabels.CiBroken };
        // With a revert coming, the issue only tracks it; otherwise it is ready work at top priority.
        if (revert is null) labels.AddRange(CiHealthLabels.Ready);
        return JsonSerializer.Serialize(new[]
        {
            new { title = BrokenIssueTitle(failingSha), body = body.ToString(), labels },
        });
    }

    /// <summary>The title of the flaky issue. One per job.</summary>
    public static string FlakyIssueTitle(string job) => $"Flaky CI job: {job}";

    public static string FlakyIssueDraftJson(string job, int flakeCount, string? runUrl)
    {
        var body = new StringBuilder();
        body.AppendLine($"The CI job `{job}` failed and then passed on a rerun with no change {flakeCount.ToString(CultureInfo.InvariantCulture)} times in the last 14 days.");
        if (!string.IsNullOrWhiteSpace(runUrl)) body.AppendLine($"\nLatest run: {runUrl}");
        body.AppendLine("\nTamma is opening a pull request that skips the flaky test, with a link back here. A person merges it. Fix the test, then remove the skip.");
        body.AppendLine("If you restore the test, Tamma will not quarantine it again.");
        return JsonSerializer.Serialize(new[]
        {
            new { title = FlakyIssueTitle(job), body = body.ToString(), labels = new[] { CiHealthLabels.Flaky } },
        });
    }

    /// <summary>The first issue number from create-issues' output, or 0.</summary>
    public static int FirstIssueNumber(string? issueNumbersJson)
    {
        if (string.IsNullOrWhiteSpace(issueNumbersJson)) return 0;
        try
        {
            var numbers = JsonSerializer.Deserialize<List<int>>(issueNumbersJson);
            return numbers is { Count: > 0 } ? numbers[0] : 0;
        }
        catch (JsonException)
        {
            return 0;
        }
    }

    /// <summary>The plan slice for the revert agent run.</summary>
    public static string RevertPlanJson(TammaMerge revert, string failingSha) => JsonSerializer.Serialize(new
    {
        id = "ci-health-revert",
        kind = "chore",
        title = $"Revert #{revert.PrNumber} ({ShortSha(revert.Sha)})",
        description =
            $"Main is broken at {failingSha}. The cause is commit {revert.Sha}, the merge of pull request #{revert.PrNumber}. " +
            $"Undo that commit and nothing else: run `git fetch --depth=50 origin` if the commit is missing, then `git revert --no-commit {revert.Sha}`. " +
            "If the revert has conflicts, run `git revert --abort` and change nothing. Do not edit any other file.",
        steps = new[]
        {
            $"git revert --no-commit {revert.Sha}",
            "If it conflicts: git revert --abort and stop",
        },
    });

    /// <summary>The plan slice for the quarantine agent run (tester/manage-regression).</summary>
    public static string QuarantinePlanJson(string job, int issueNumber, string? logTail) => JsonSerializer.Serialize(new
    {
        id = "ci-health-quarantine",
        kind = "chore",
        role = QuarantineRole,
        action = QuarantineAction,
        title = $"Quarantine the flaky test in CI job '{job}'",
        description =
            $"The CI job '{job}' is flaky: it failed and then passed on a rerun several times. " +
            "Find the test that fails in the log below and mark only that test as skipped, using the test framework's own skip marker. " +
            $"Put a comment on the skip that links issue #{issueNumber.ToString(CultureInfo.InvariantCulture)}. " +
            "Do not delete the test or change what it checks. If you cannot tell which test it is, change nothing.",
        logTail = Truncate(logTail, 6000),
    });

    /// <summary>The revert pull request body.</summary>
    public static string RevertPrBody(TammaMerge revert, string failingSha, int issueNumber, CiDiagnosis diagnosis) =>
        $"Reverts #{revert.PrNumber} (`{revert.Sha}`), which broke CI on main at `{failingSha}`.\n\n" +
        $"{diagnosis.Summary}\n\nRefs #{issueNumber}\n\nTamma never merges this itself. A person reviews and merges it.";

    /// <summary>The quarantine pull request body.</summary>
    public static string QuarantinePrBody(string job, int issueNumber) =>
        $"Skips the flaky test in CI job `{job}`. See #{issueNumber} for the flake record.\n\n" +
        "Refs #" + issueNumber.ToString(CultureInfo.InvariantCulture) + "\n\nTamma never merges this itself. A person reviews and merges it.";

    private static string? Truncate(string? s, int max) =>
        s is null ? null : s.Length <= max ? s : s[^max..];

    private static string? Str(JsonElement root, string name) =>
        root.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

    private static bool IsHex(string s) => s.All(Uri.IsHexDigit);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
    };
}
