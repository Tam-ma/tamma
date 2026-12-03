using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tamma.Core.ProjectSetup;

/// <summary>The <c>PROJECT.*</c> events of the <c>project-setup</c> flow. Data holds the template
/// key, environment names, counts and the pull request; never the conventions text.</summary>
public static class ProjectSetupEvents
{
    /// <summary>A setup run started for a repository.</summary>
    public const string Started = "PROJECT.SETUP.STARTED";

    /// <summary>The flow is waiting for a person to pick the conventions (<c>Data.requestId</c>,
    /// <c>Data.suggestedTemplate</c>). The dashboard form answers it.</summary>
    public const string ConventionsRequested = "PROJECT.CONVENTIONS.REQUESTED";

    /// <summary>A person picked a convention template and the environments.</summary>
    public const string ConventionsSelected = "PROJECT.CONVENTIONS.SELECTED";

    /// <summary>The bootstrap pull request is open (<c>Data.files</c>), or nothing needed changing.</summary>
    public const string BootstrapPrOpened = "PROJECT.BOOTSTRAP_PR.OPENED";

    /// <summary>The CI and hygiene check finished (<c>Data.ci</c>, <c>Data.gitignore</c>, <c>Data.issuesFiled</c>).</summary>
    public const string CiConfigured = "PROJECT.CI.CONFIGURED";

    /// <summary>The project is ready: config and runner are on the default branch.</summary>
    public const string Ready = "PROJECT.SETUP.READY";

    /// <summary>The run ended without a ready project (<c>Data.outcome</c>, <c>Data.detail</c>).</summary>
    public const string Failed = "PROJECT.SETUP.FAILED";
}

/// <summary>How a setup run ended.</summary>
public static class ProjectSetupOutcome
{
    public const string Ready = "ready";
    public const string Cancelled = "cancelled";
    public const string NeedsHuman = "needs-human";
    public const string Failed = "failed";
}

/// <summary>
/// Suggests a convention template key (<c>GET /api/convention-templates</c>) from the file names
/// at the repository root. Only a suggestion: a person always picks. The markers are each
/// language's own project file; nothing here chooses a tool for the project.
/// </summary>
public static class StackDetector
{
    // Checked in order; the first rule with a marker wins.
    private static readonly (string Key, Func<IReadOnlySet<string>, bool> Has)[] Rules =
    [
        ("csharp", f => f.Any(n => n.EndsWith(".sln", StringComparison.Ordinal) || n.EndsWith(".csproj", StringComparison.Ordinal))),
        ("go", f => f.Contains("go.mod")),
        ("rust", f => f.Contains("cargo.toml")),
        ("dart-flutter", f => f.Contains("pubspec.yaml")),
        ("elixir-phoenix", f => f.Contains("mix.exs")),
        ("scala", f => f.Contains("build.sbt")),
        ("kotlin", f => f.Contains("build.gradle.kts") || f.Contains("settings.gradle.kts")),
        ("java", f => f.Contains("pom.xml") || f.Contains("build.gradle")),
        ("swift", f => f.Contains("package.swift")),
        ("ruby-rails", f => f.Contains("gemfile")),
        ("php-laravel", f => f.Contains("composer.json")),
        ("python-django", f => f.Contains("manage.py")),
        ("python", f => f.Contains("pyproject.toml") || f.Contains("requirements.txt") || f.Contains("setup.py")),
        ("typescript-react-native", f => f.Contains("package.json") && (f.Contains("app.json") || f.Contains("metro.config.js"))),
        ("typescript-react", f => f.Contains("package.json") && f.Any(n => n.StartsWith("vite.config.", StringComparison.Ordinal) || n.StartsWith("next.config.", StringComparison.Ordinal))),
        ("typescript-node", f => f.Contains("package.json")),
        ("cpp", f => f.Contains("cmakelists.txt")),
        ("c", f => f.Any(n => n.EndsWith(".c", StringComparison.Ordinal))),
    ];

    /// <summary>The suggested template key, or null when no marker matches.</summary>
    public static string? Suggest(IEnumerable<string>? rootFileNames)
    {
        var names = (rootFileNames ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n.Trim().ToLowerInvariant())
            .ToHashSet(StringComparer.Ordinal);
        if (names.Count == 0) return null;
        foreach (var (key, has) in Rules)
            if (has(names)) return key;
        return null;
    }
}

/// <summary>The environment list written to <c>.tamma/config.json</c>. Gates read it through the
/// access table: <c>local</c>, <c>dev</c>, <c>qa</c> and <c>staging</c> are labels; any other
/// name counts as prod.</summary>
public static partial class ProjectEnvironments
{
    /// <summary>Used when the person gives no list.</summary>
    public static readonly IReadOnlyList<string> Default = ["local", "prod"];

    public const int MaxCount = 10;

    [GeneratedRegex("^[a-z][a-z0-9-]{0,31}$")]
    private static partial Regex NameRegex();

    /// <summary>Lowercased, trimmed, de-duplicated names in the given order; the default when empty.</summary>
    public static IReadOnlyList<string> Normalize(IEnumerable<string?>? names)
    {
        var list = (names ?? [])
            .Where(n => !string.IsNullOrWhiteSpace(n))
            .Select(n => n!.Trim().ToLowerInvariant())
            .Distinct(StringComparer.Ordinal)
            .ToList();
        return list.Count == 0 ? Default : list;
    }

    /// <summary>Why the list cannot be used, or null when it can.</summary>
    public static string? Validate(IReadOnlyList<string> names)
    {
        if (names.Count > MaxCount) return $"at most {MaxCount} environments";
        var bad = names.FirstOrDefault(n => !NameRegex().IsMatch(n));
        return bad is null ? null : $"environment '{bad}' must be a lowercase name (letters, digits, '-')";
    }
}

/// <summary>The project's <c>.tamma/config.json</c>: the fields setup writes, merged into
/// whatever the file already holds.</summary>
public static class ProjectConfig
{
    public const string Path = ".tamma/config.json";

    /// <summary>
    /// The longest conventions text setup writes. Later flows pass the conventions into every
    /// agent dispatch, whose serialized input is capped at 64 KB, so the text must fit there
    /// even when every character takes three UTF-8 bytes.
    /// </summary>
    public const int MaxConventionsChars = 20_000;

    /// <summary>
    /// The new file content: the existing object with <c>conventions</c>,
    /// <c>conventionTemplate</c> and <c>environments</c> set. Null when the existing file is not a
    /// JSON object (fail closed: a person fixes it rather than setup overwriting it).
    /// </summary>
    public static string? Merge(string? existingJson, string conventions, string templateKey, IReadOnlyList<string> environments)
    {
        JsonObject root;
        if (string.IsNullOrWhiteSpace(existingJson))
        {
            root = new JsonObject();
        }
        else
        {
            try
            {
                if (JsonNode.Parse(existingJson) is not JsonObject o) return null;
                root = o;
            }
            catch (JsonException)
            {
                return null;
            }
        }

        root["conventions"] = conventions;
        root["conventionTemplate"] = templateKey;
        root["environments"] = new JsonArray(environments.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray());
        return root.ToJsonString(new JsonSerializerOptions { WriteIndented = true }) + "\n";
    }

    /// <summary>The template key and environments an existing file holds (to prefill the form).</summary>
    public static (string? TemplateKey, IReadOnlyList<string> Environments) Read(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return (null, []);
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return (null, []);
            var key = o["conventionTemplate"] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
            var envs = o["environments"] is JsonArray a
                ? a.Select(n => n is JsonValue ev && ev.TryGetValue<string>(out var e) ? e : null).OfType<string>().ToList()
                : [];
            return (key, envs);
        }
        catch (JsonException)
        {
            return (null, []);
        }
    }
}

/// <summary>What the read-only CI and hygiene check found (<c>.tamma/report.json</c>).</summary>
/// <param name="CiPresent">The project already runs CI on its pull requests.</param>
/// <param name="CiFiles">The CI files the agent found.</param>
/// <param name="GitignoreOk">The <c>.gitignore</c> covers the stack's build output and secrets.</param>
/// <param name="Notes">Short notes for the issues the flow files (no secrets, no file contents).</param>
public sealed record ProjectCiCheckReport(bool CiPresent, IReadOnlyList<string> CiFiles, bool GitignoreOk, string Notes);

/// <summary>Pure helpers of the <c>project-setup</c> flow.</summary>
public static class ProjectSetupWork
{
    /// <summary>The runner task of the CI and hygiene check: read-only, answer in <c>.tamma/report.json</c>.</summary>
    public const string CheckTask = "investigate";

    /// <summary>The branch the bootstrap pull request comes from.</summary>
    public const string BootstrapBranch = "tamma/project-setup";

    /// <summary>The label on issues setup files for missing CI or hygiene.</summary>
    public const string FindingLabel = "tamma:setup";

    /// <summary>One run per repository: the correlation id the start route checks.</summary>
    public static string CorrelationId(string? tenantId, string? repository)
        => $"project-setup:{(tenantId ?? "").Trim().ToLowerInvariant()}:{(repository ?? "").Trim().ToLowerInvariant()}";

    /// <summary>Why the start inputs cannot run, or null when they can.</summary>
    public static string? InputsValid(string? repository, string? tenantId)
    {
        if (string.IsNullOrWhiteSpace(repository) || repository.Trim().Split('/') is not [{ Length: > 0 }, { Length: > 0 }])
            return "the repository must be owner/repo";
        if (!Guid.TryParse(tenantId, out var t) || t == Guid.Empty) return "a tenant is required";
        return null;
    }

    /// <summary>Why a person's answer cannot be written, or null when it can.</summary>
    public static string? AnswerValid(string? templateKey, string? conventions, IReadOnlyList<string> environments)
    {
        if (string.IsNullOrWhiteSpace(templateKey)) return "templateKey is required";
        if (string.IsNullOrWhiteSpace(conventions)) return "conventions text is required";
        if (conventions.Length > ProjectConfig.MaxConventionsChars) return $"conventions must be at most {ProjectConfig.MaxConventionsChars} characters";
        return ProjectEnvironments.Validate(environments);
    }

    /// <summary>The plan of the read-only check run (devops / configure-cicd).</summary>
    public static string CheckPlanJson(string templateKey, IReadOnlyList<string> environments)
        => new JsonObject
        {
            ["step"] = "project-setup-check",
            ["conventionTemplate"] = templateKey,
            ["environments"] = new JsonArray(environments.Select(e => (JsonNode?)JsonValue.Create(e)).ToArray()),
            ["ask"] = "Read the repository and answer two questions. 1) Does this project already run CI "
                      + "(build and tests) on its pull requests, with whatever CI system it uses? Ignore the Tamma "
                      + "agent runner workflow, which is not CI. 2) Does its "
                      + ".gitignore cover this stack's build output, dependencies and local secret files? "
                      + "Change nothing.",
            ["report"] = new JsonObject
            {
                ["ci"] = "present | missing",
                ["ciFiles"] = "[paths of the CI files you found]",
                ["gitignore"] = "ok | missing | incomplete",
                ["notes"] = "one or two sentences on what is missing; no file contents, no secrets",
            },
        }.ToJsonString();

    /// <summary>Reads the check report. Anything unreadable is null (fail closed).</summary>
    public static ProjectCiCheckReport? ParseCheck(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            if (JsonNode.Parse(json) is not JsonObject o) return null;
            var ci = Str(o, "ci")?.Trim().ToLowerInvariant();
            var gi = Str(o, "gitignore")?.Trim().ToLowerInvariant();
            if (ci is not ("present" or "missing") || gi is not ("ok" or "missing" or "incomplete")) return null;
            var files = o["ciFiles"] is JsonArray a
                ? a.Select(n => n is JsonValue v && v.TryGetValue<string>(out var s) ? s : null).OfType<string>().ToList()
                : [];
            var notes = Str(o, "notes") ?? "";
            if (notes.Length > 1000) notes = notes[..1000];
            return new ProjectCiCheckReport(ci == "present", files, gi == "ok", notes);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    /// <summary>One issue per missing practice: CI, then <c>.gitignore</c>. Tamma does not add
    /// them itself; the issue goes through the normal cycle like any other work.</summary>
    public static IReadOnlyList<(string Title, string Body)> FollowUpIssues(ProjectCiCheckReport report, string templateKey)
    {
        var issues = new List<(string, string)>();
        if (!report.CiPresent)
            issues.Add(("Set up CI for pull requests",
                "Project setup found no CI that builds and tests pull requests.\n\n"
                + $"Stack: `{templateKey}`. Add CI with the tools this project already uses, so every pull request is built and tested before it merges.\n\n"
                + (string.IsNullOrWhiteSpace(report.Notes) ? "" : $"Notes from the check: {report.Notes}\n\n")
                + "_Filed by Tamma project setup._"));
        if (!report.GitignoreOk)
            issues.Add(("Make .gitignore cover build output and local secrets",
                "Project setup found that `.gitignore` is missing or does not cover this stack's build output, dependencies or local secret files.\n\n"
                + $"Stack: `{templateKey}`.\n\n"
                + (string.IsNullOrWhiteSpace(report.Notes) ? "" : $"Notes from the check: {report.Notes}\n\n")
                + "_Filed by Tamma project setup._"));
        return issues;
    }

    /// <summary>The <c>create-issues</c> input for <see cref="FollowUpIssues"/>.</summary>
    public static string FollowUpIssuesJson(ProjectCiCheckReport report, string templateKey)
        => JsonSerializer.Serialize(FollowUpIssues(report, templateKey)
            .Select(i => new { title = i.Title, body = i.Body, labels = new[] { FindingLabel } }));

    private static string? Str(JsonObject o, string name)
        => o[name] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;
}
