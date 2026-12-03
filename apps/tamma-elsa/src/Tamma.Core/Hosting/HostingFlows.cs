using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using Tamma.Core.Debugging;

namespace Tamma.Core.Hosting;

/// <summary>
/// The row of the shared environment access table for hosting and config changes. Pure.
/// An unlabelled environment is prod (<see cref="DebugEnvironment.Normalize"/>).
///
/// <code>
///                          local  dev  qa   staging  prod
/// hosting / config change  auto   ask  ask  human    human
/// </code>
///
/// <para>Ask and human both wait for a person. Only local may change alone, and the hosting
/// flow never changes local. Prod is never automatic.</para>
/// </summary>
public static class HostingAccess
{
    /// <summary>Who may apply a hosting or config change in an environment.</summary>
    public static DebugAccess Change(string? environment)
        => DebugEnvironment.Normalize(environment) switch
        {
            DebugEnvironment.Local => DebugAccess.Auto,
            DebugEnvironment.Dev or DebugEnvironment.Qa => DebugAccess.Ask,
            _ => DebugAccess.Human,
        };

    /// <summary>True when a person must approve a change in this environment.</summary>
    public static bool NeedsPerson(string? environment) => Change(environment) != DebugAccess.Auto;
}

/// <summary>
/// The pure rules of the <c>hosting</c> workflow: the agent-run plans, the report parsers,
/// the plan check, the pull request body and the issues it files. No I/O.
///
/// <para>The flow fixes the steps, roles, gates and outcomes. The agent picks the host, the
/// infrastructure tool, the secret store and the deploy commands from what the project
/// already uses. Tamma never reads a secret value: plans, reports, pull requests, issues and
/// events carry secret <b>names</b> only. A missing practice (backups, logging, CI) becomes a
/// finding, never a substitute.</para>
/// </summary>
public static class HostingFlows
{
    /// <summary>The runner task of a read-only run (no git token, no commit, no push).</summary>
    public const string ReadTask = DebugFlows.InvestigateTask;

    /// <summary>The runner task of the run that commits the infrastructure code and the record.</summary>
    public const string WriteTask = DebugFlows.WriteTask;

    /// <summary>The label of the issues this flow files (missing secrets, DNS, backups, CI).</summary>
    public const string FindingLabel = "tamma:hosting";

    /// <summary>The label of a missing-logging finding (the observability flows pick it up).</summary>
    public const string ObservabilityLabel = DebugFlows.FindingLabel;

    /// <summary>Agent text that goes into outputs, the pull request and issues is capped.</summary>
    public const int MaxSummaryChars = 4_000;

    /// <summary>The environments the deployment pipeline deploys, in order. The record must
    /// name all three before the flow hands it to the pipeline.</summary>
    public static readonly IReadOnlyList<string> PipelineEnvironments =
        new[] { DebugEnvironment.Dev, DebugEnvironment.Staging, DebugEnvironment.Prod };

    private static readonly string[] Order =
        { DebugEnvironment.Local, DebugEnvironment.Dev, DebugEnvironment.Qa, DebugEnvironment.Staging, DebugEnvironment.Prod };

    private static readonly TimeSpan RegexTimeout = TimeSpan.FromMilliseconds(200);

    // A secret is referenced by its name, never its value: letters, digits and _ - . /
    private static readonly Regex SecretName = new(@"^[A-Za-z_][A-Za-z0-9_\-./]{0,127}$", RegexOptions.Compiled, RegexTimeout);

    private static readonly Regex HostName = new(
        @"^(?=.{1,253}$)(?:[A-Za-z0-9](?:[A-Za-z0-9\-]{0,61}[A-Za-z0-9])?\.)+[A-Za-z]{2,63}$", RegexOptions.Compiled, RegexTimeout);

    /// <summary>The two ways to start the flow.</summary>
    public static class Mode
    {
        /// <summary>Plan, write the code and the record, open a PR, wait for a person to merge,
        /// then apply.</summary>
        public const string Setup = "setup";

        /// <summary>Apply the record already merged (after a person added the missing secrets
        /// or fixed DNS).</summary>
        public const string Apply = "apply";

        /// <summary>The canonical mode. Empty is setup; anything else is null (refused).</summary>
        public static string? Normalize(string? mode)
            => (mode?.Trim().ToLowerInvariant()) switch
            {
                null or "" or Setup => Setup,
                Apply => Apply,
                _ => null,
            };
    }

    /// <summary>The basic practices a hosted project needs. The plan run reports the missing ones.</summary>
    public static class Practice
    {
        public const string Backup = "backup";
        public const string Logging = "logging";
        public const string Ci = "ci";

        public static readonly IReadOnlyList<string> All = new[] { Backup, Logging, Ci };

        /// <summary>What a person should set up for each missing practice.</summary>
        public static string Describe(string practice) => practice switch
        {
            Backup => "automatic, restorable backups of every data store in staging and prod",
            Logging => "structured logs, metrics and traces for every environment, redacted at the source in prod",
            Ci => "a CI workflow that builds and tests every pull request",
            _ => practice,
        };
    }

    /// <summary>The <c>status</c> output.</summary>
    public static class Status
    {
        public const string Completed = "completed";
        public const string NeedsHuman = "needs-human";
        public const string Rejected = "rejected";
        public const string Refused = "refused";
        public const string Failed = "failed";
    }

    // ── Plans of the three agent runs ──

    /// <summary>The plan of the planning run (devops / plan-deployment, read-only).</summary>
    public static string PlanRunJson(string? request)
        => new JsonObject
        {
            ["kind"] = "hosting-plan",
            ["request"] = DebugFlows.Cap(request, 8_000),
            ["environments"] = new JsonArray(Order.Select(e => (JsonNode)e).ToArray()),
            ["instructions"] =
                "Plan where and how this project is hosted. Read the repository: the host, infrastructure code, " +
                "deploy scripts, CI and secret store it already uses come first, and an existing .tamma/config.json " +
                "\"hosting\" record is the current state. If a request is given, plan only that change. Pick the " +
                "environments the project needs from local, dev, qa, staging and prod (usually dev, staging and prod). " +
                "Per environment give its domain (or empty) and the NAMES of the secrets it needs; never read, print or " +
                "copy a secret value. Estimate the monthly cost. Check whether the project has backups of its data " +
                "stores, logging, and CI that runs on pull requests, and list the missing ones; do not build a substitute. " +
                "Change no files. Write .tamma/report.json as {\"host\":\"the host you chose\",\"secretStore\":\"where the " +
                "secrets live\",\"environments\":[{\"name\":\"dev\",\"domain\":\"dev.example.com\",\"secrets\":[\"DATABASE_URL\"]}]," +
                "\"monthlyCost\":\"an estimate, e.g. 'about $25 per month'\",\"missing\":[\"backup|logging|ci\"]," +
                "\"summary\":\"why this host and setup, in a few lines, without secret values\"}.",
        }.ToJsonString();

    /// <summary>The plan of the run that writes the infrastructure code and the deploy-target
    /// record (devops / implement-infrastructure, commits on the hosting branch).</summary>
    public static string WriteRunJson(HostingPlan plan, string? request)
        => new JsonObject
        {
            ["kind"] = "hosting-write",
            ["request"] = string.IsNullOrWhiteSpace(request) ? null : request.Trim(),
            ["plan"] = JsonNode.Parse(plan.ToJson()),
            ["instructions"] =
                "Make the hosting plan above (and the request, when there is one) real as code in this repository, with the infrastructure and deploy tools " +
                "the project already uses (or the ones the plan names). Write or update the \"hosting\" record in " +
                ".tamma/config.json: {\"host\":\"…\",\"secretStore\":\"…\",\"environments\":[{\"name\":\"dev\",\"domain\":\"…\"," +
                "\"deployCommand\":\"…\",\"healthUrl\":\"…\",\"secrets\":[\"NAME\"]}]} with the environments in order " +
                "(dev, qa, staging, prod). Reference every secret by name only; never write a secret value, a key or a " +
                "token into any file. Do not apply anything to a live environment: a person merges this first. Do not add a " +
                "deploy that runs on merge for staging or prod; those deploys wait for a person in Tamma's pipeline.",
        }.ToJsonString();

    /// <summary>The plan of the secret check (devops / monitor-health, read-only), run on the
    /// merged record before anything is applied.</summary>
    public static string SecretsCheckJson()
        => new JsonObject
        {
            ["kind"] = "hosting-secrets-check",
            ["instructions"] =
                "Read the \"hosting\" record in .tamma/config.json. For every environment it lists, check that each named " +
                "secret exists in the secret store the record names, by NAME only: list or look up names, never read, " +
                "print or copy a value. Change nothing. Write .tamma/report.json as {\"secretStore\":\"…\",\"environments\":[{\"name\":\"dev\",\"missingSecrets\":[\"NAME\"]}]} " +
                "with every environment in the record, in order. No hosting record: write {\"environments\":[]}.",
        }.ToJsonString();

    /// <summary>The plan of the check after the first deploy (devops / monitor-health,
    /// read-only): DNS, TLS and the health URL of each deployed environment.</summary>
    public static string VerifyJson(IEnumerable<string> environments)
        => new JsonObject
        {
            ["kind"] = "hosting-verify",
            ["environments"] = new JsonArray(environments.Select(e => (JsonNode)DebugEnvironment.Normalize(e)).ToArray()),
            ["instructions"] =
                "Read the \"hosting\" record in .tamma/config.json. For each environment above: check that its domain " +
                "resolves to the host, that it serves a valid TLS certificate, and that its health URL answers. An " +
                "environment with no domain is checked by its health URL only. Change nothing. Write .tamma/report.json as " +
                "{\"environments\":[{\"name\":\"dev\",\"dns\":\"ok|failed|none\",\"tls\":\"ok|failed|none\",\"health\":\"ok|failed\"," +
                "\"note\":\"what a person must fix, without secret values\"}]}.",
        }.ToJsonString();

    // ── Reports ──

    /// <summary>The plan report, checked. Null when missing, unreadable or unsafe (a
    /// secret-looking value, a bad secret name or domain, no environments, a repeated environment).</summary>
    public static HostingPlan? ParsePlan(string? reportJson)
    {
        var o = ParseObject(reportJson);
        if (o is null) return null;
        var host = Str(o, "host")?.Trim();
        if (string.IsNullOrWhiteSpace(host) || !IsCleanText(host)) return null;
        var store = Str(o, "secretStore")?.Trim() ?? "";
        var cost = Str(o, "monthlyCost")?.Trim() ?? "";
        var summary = DebugFlows.Cap(Str(o, "summary"), MaxSummaryChars);
        if (!IsCleanText(store) || !IsCleanText(cost) || !IsCleanText(summary)) return null;

        if (!o.TryGetPropertyValue("environments", out var envNode) || envNode is not JsonArray envs || envs.Count == 0)
            return null;
        var list = new List<HostingEnvironment>();
        foreach (var item in envs)
        {
            if (item is not JsonObject e) return null;
            var name = DebugEnvironment.Normalize(Str(e, "name"));
            if (list.Any(x => x.Name == name)) return null; // two labels that both mean the same environment
            var domain = Str(e, "domain")?.Trim() ?? "";
            if (domain.Length > 0 && (!IsHostName(domain) || !IsCleanText(domain))) return null;
            var secrets = Strings(e, "secrets");
            if (secrets is null || secrets.Any(s => !IsSecretName(s))) return null;
            list.Add(new HostingEnvironment(name, domain, secrets.Distinct(StringComparer.Ordinal).ToList()));
        }

        var missing = (Strings(o, "missing") ?? new List<string>())
            .Select(m => m.Trim().ToLowerInvariant())
            .Where(Practice.All.Contains)
            .Distinct()
            .ToList();
        return new HostingPlan(host, store, InOrder(list), cost, missing, summary);
    }

    /// <summary>The secret check, or null when missing or unreadable. A missing name that is
    /// not a valid secret name makes the report unreadable (it may be a value).</summary>
    public static SecretsCheck? ParseSecretsCheck(string? reportJson)
    {
        var o = ParseObject(reportJson);
        if (o is null) return null;
        var store = Str(o, "secretStore")?.Trim() ?? "";
        if (!IsCleanText(store)) return null;
        if (!o.TryGetPropertyValue("environments", out var envNode) || envNode is not JsonArray envs || envs.Count == 0)
            return null;
        var list = new List<EnvironmentSecrets>();
        foreach (var item in envs)
        {
            if (item is not JsonObject e) return null;
            var name = DebugEnvironment.Normalize(Str(e, "name"));
            if (list.Any(x => x.Environment == name)) return null;
            // An environment without the list was not checked: that is not "nothing missing".
            if (e["missingSecrets"] is not JsonArray) return null;
            var missing = Strings(e, "missingSecrets");
            if (missing is null || missing.Any(s => !IsSecretName(s))) return null;
            list.Add(new EnvironmentSecrets(name, missing.Distinct(StringComparer.Ordinal).ToList()));
        }
        return new SecretsCheck(store, list.OrderBy(x => Array.IndexOf(Order, x.Environment)).ToList());
    }

    /// <summary>The post-deploy check, or null when missing or unreadable. Every environment
    /// asked about must be in the report; anything not exactly <c>ok</c> (or <c>none</c> for
    /// DNS and TLS) fails.</summary>
    public static IReadOnlyList<EnvironmentCheck>? ParseVerify(string? reportJson, IEnumerable<string> asked)
    {
        var o = ParseObject(reportJson);
        if (o is null || !o.TryGetPropertyValue("environments", out var envNode) || envNode is not JsonArray envs)
            return null;
        var byName = new Dictionary<string, EnvironmentCheck>();
        foreach (var item in envs)
        {
            if (item is not JsonObject e) return null;
            var name = DebugEnvironment.Normalize(Str(e, "name"));
            if (byName.ContainsKey(name)) return null; // two rows for one environment
            var dns = Word(Str(e, "dns"));
            var tls = Word(Str(e, "tls"));
            var health = Word(Str(e, "health"));
            var ok = dns is "ok" or "none" && tls is "ok" or "none" && health == "ok";
            byName[name] = new EnvironmentCheck(name, ok, Failures(dns, tls, health), DebugFlows.Cap(CleanOrEmpty(Str(e, "note")), 1_000));
        }
        var result = new List<EnvironmentCheck>();
        foreach (var env in asked.Select(DebugEnvironment.Normalize).Distinct())
        {
            if (!byName.TryGetValue(env, out var check)) return null;
            result.Add(check);
        }
        return result;
    }

    /// <summary>True when the record names every environment the deployment pipeline deploys
    /// (dev, staging, prod). The pipeline cannot skip a stage yet, so a record without one of
    /// them is not handed to it.</summary>
    public static bool PipelineCovers(IEnumerable<string> environments)
    {
        var set = environments.Select(DebugEnvironment.Normalize).ToHashSet();
        return PipelineEnvironments.All(set.Contains);
    }

    // ── Pull request and issues ──

    /// <summary>The body of the hosting pull request. Secret names only.</summary>
    public static string PullRequestBody(HostingPlan plan, string? request)
    {
        var sb = new StringBuilder();
        sb.AppendLine(string.IsNullOrWhiteSpace(request) ? "## Hosting setup" : "## Hosting change");
        sb.AppendLine();
        sb.AppendLine("Merging this pull request approves the host, the cost and the changes below. Tamma never merges it.");
        sb.AppendLine();
        sb.AppendLine($"- Host: {plan.Host}");
        if (plan.MonthlyCost.Length > 0) sb.AppendLine($"- Estimated cost: {plan.MonthlyCost}");
        if (plan.SecretStore.Length > 0) sb.AppendLine($"- Secret store: {plan.SecretStore}");
        sb.AppendLine();
        sb.AppendLine("| Environment | Domain | Secrets to add (names only) | Applying it needs |");
        sb.AppendLine("|---|---|---|---|");
        foreach (var e in plan.Environments)
        {
            var who = HostingAccess.NeedsPerson(e.Name) ? "a person's approval" : "nothing";
            sb.AppendLine($"| {e.Name} | {(e.Domain.Length > 0 ? e.Domain : "—")} | {(e.Secrets.Count > 0 ? string.Join(", ", e.Secrets.Select(s => $"`{s}`")) : "—")} | {who} |");
        }
        sb.AppendLine();
        sb.AppendLine("Add each secret in the secret store before the first deploy. Tamma checks the names only and never reads a value.");
        if (plan.Missing.Count > 0)
        {
            sb.AppendLine();
            sb.AppendLine($"Missing practices, filed as separate issues after the merge: {string.Join(", ", plan.Missing)}.");
        }
        if (plan.Summary.Length > 0)
        {
            sb.AppendLine();
            sb.AppendLine("### Why");
            sb.AppendLine();
            sb.AppendLine(plan.Summary);
        }
        return sb.ToString().TrimEnd();
    }

    /// <summary>The issue asking a person to add the missing secrets. Names only.</summary>
    public static string MissingSecretsIssueJson(SecretsCheck check)
    {
        var sb = new StringBuilder();
        sb.AppendLine($"Tamma checked the secrets the hosting record names{(check.SecretStore.Length > 0 ? $" in {check.SecretStore}" : "")}, by name only. These are missing:");
        sb.AppendLine();
        foreach (var e in check.Environments.Where(e => e.Missing.Count > 0))
            sb.AppendLine($"- **{e.Environment}**: {string.Join(", ", e.Missing.Select(s => $"`{s}`"))}");
        sb.AppendLine();
        sb.AppendLine("Add them in the secret store, then start the hosting flow again with `mode: apply`. Nothing was deployed.");
        return Draft("Hosting: add the missing secrets", sb.ToString().TrimEnd(), FindingLabel);
    }

    /// <summary>The issue asking a person to fix DNS, TLS or the health check after the first deploy.</summary>
    public static string DomainIssueJson(IEnumerable<EnvironmentCheck> failed)
    {
        var sb = new StringBuilder();
        sb.AppendLine("The first deploy finished, but these environments did not pass the domain and health check:");
        sb.AppendLine();
        foreach (var c in failed)
            sb.AppendLine($"- **{c.Environment}**: {c.Failed}{(c.Note.Length > 0 ? $" — {c.Note}" : "")}");
        sb.AppendLine();
        sb.AppendLine("DNS and certificates are set where the domain is registered. Fix them, then start the hosting flow again with `mode: apply`.");
        return Draft("Hosting: fix DNS, TLS or the health check", sb.ToString().TrimEnd(), FindingLabel);
    }

    /// <summary>One finding per missing practice. Logging goes to the observability label.</summary>
    public static string PracticeFindingsJson(IEnumerable<string> missing)
        => JsonSerializer.Serialize(missing
            .Where(Practice.All.Contains)
            .Distinct()
            .Select(p => new
            {
                title = $"Hosting: set up {p}",
                body = $"While planning this project's hosting, Tamma found no {Practice.Describe(p)}.\n\n" +
                       "Tamma does not build a substitute. Set it up with the tools the project already uses.",
                labels = new[] { p == Practice.Logging ? ObservabilityLabel : FindingLabel },
            })
            .ToArray());

    /// <summary>Merge several issue drafts (JSON arrays) into one.</summary>
    public static string MergeDrafts(params string?[] drafts)
    {
        var all = new JsonArray();
        foreach (var d in drafts)
        {
            if (string.IsNullOrWhiteSpace(d)) continue;
            try
            {
                if (JsonNode.Parse(d) is JsonArray a)
                    foreach (var item in a.ToList()) { a.Remove(item); all.Add(item); }
            }
            catch (JsonException)
            {
                // a draft this class did not build is dropped
            }
        }
        return all.Count == 0 ? "" : all.ToJsonString();
    }

    // ── helpers ──

    /// <summary>True for a secret name (never a value).</summary>
    public static bool IsSecretName(string? name)
    {
        if (string.IsNullOrWhiteSpace(name)) return false;
        try
        {
            return SecretName.IsMatch(name) && RedactionCheck.IsClean(name);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    /// <summary>True for a full 40-character git commit SHA.</summary>
    public static bool IsCommitSha(string? sha)
        => sha is { Length: 40 } && sha.All(c => c is >= '0' and <= '9' or >= 'a' and <= 'f');

    private static bool IsHostName(string domain)
    {
        try
        {
            return HostName.IsMatch(domain);
        }
        catch (RegexMatchTimeoutException)
        {
            return false;
        }
    }

    private static bool IsCleanText(string? text) => RedactionCheck.IsClean(text);

    private static string CleanOrEmpty(string? text) => RedactionCheck.CleanOrEmpty(text);

    private static IReadOnlyList<HostingEnvironment> InOrder(IEnumerable<HostingEnvironment> envs)
        => envs.OrderBy(e => Array.IndexOf(Order, e.Name)).ToList();

    private static string Word(string? s) => (s ?? "").Trim().ToLowerInvariant();

    private static string Failures(string dns, string tls, string health)
    {
        var parts = new List<string>();
        if (dns is not ("ok" or "none")) parts.Add("DNS");
        if (tls is not ("ok" or "none")) parts.Add("TLS");
        if (health != "ok") parts.Add("health check");
        return string.Join(", ", parts);
    }

    private static string Draft(string title, string body, string label)
        => JsonSerializer.Serialize(new[] { new { title, body, labels = new[] { label } } });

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

    private static string? Str(JsonObject o, string key)
        => o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    private static List<string>? Strings(JsonObject o, string key)
    {
        if (!o.TryGetPropertyValue(key, out var v) || v is null) return new List<string>();
        if (v is not JsonArray a) return null;
        var list = new List<string>();
        foreach (var item in a)
        {
            if (item is not JsonValue jv || !jv.TryGetValue<string>(out var s)) return null;
            list.Add(s.Trim());
        }
        return list;
    }
}

/// <summary>One environment of a hosting plan: its domain (or empty) and the names of its secrets.</summary>
public sealed record HostingEnvironment(string Name, string Domain, IReadOnlyList<string> Secrets);

/// <summary>A checked hosting plan. Holds secret names only.</summary>
public sealed record HostingPlan(
    string Host,
    string SecretStore,
    IReadOnlyList<HostingEnvironment> Environments,
    string MonthlyCost,
    IReadOnlyList<string> Missing,
    string Summary)
{
    /// <summary>The plan as JSON, for the write run.</summary>
    public string ToJson()
        => new JsonObject
        {
            ["host"] = Host,
            ["secretStore"] = SecretStore,
            ["environments"] = new JsonArray(Environments.Select(e => (JsonNode)new JsonObject
            {
                ["name"] = e.Name,
                ["domain"] = e.Domain,
                ["secrets"] = new JsonArray(e.Secrets.Select(s => (JsonNode)s).ToArray()),
            }).ToArray()),
            ["monthlyCost"] = MonthlyCost,
            ["summary"] = Summary,
        }.ToJsonString();
}

/// <summary>The missing secret names of one environment.</summary>
public sealed record EnvironmentSecrets(string Environment, IReadOnlyList<string> Missing);

/// <summary>The secret check: the store and, per environment in order, the missing names.</summary>
public sealed record SecretsCheck(string SecretStore, IReadOnlyList<EnvironmentSecrets> Environments)
{
    /// <summary>The number of missing names across all environments.</summary>
    public int MissingCount => Environments.Sum(e => e.Missing.Count);
}

/// <summary>The post-deploy check of one environment. <see cref="Failed"/> names the failed
/// checks (DNS, TLS, health check); <see cref="Note"/> is the agent's clean note.</summary>
public sealed record EnvironmentCheck(string Environment, bool Ok, string Failed, string Note);

/// <summary>The DCB events of the <c>hosting</c> workflow. Event data carries environment
/// names, outcomes, counts and issue and PR numbers only: never a secret name or value.</summary>
public static class HostingEvents
{
    public const string Refused = "HOSTING.RUN.REFUSED";
    public const string PlanFailed = "HOSTING.PLAN.FAILED";
    public const string PlanProposed = "HOSTING.PLAN.PROPOSED";
    public const string PlanAccepted = "HOSTING.PLAN.ACCEPTED";
    public const string PlanRejected = "HOSTING.PLAN.REJECTED";
    public const string SecretChecked = "HOSTING.SECRET.CHECKED";
    public const string SecretMissing = "HOSTING.SECRET.MISSING";
    public const string EnvProvisioned = "HOSTING.ENV.PROVISIONED";
    public const string EnvFailed = "HOSTING.ENV.FAILED";
    public const string DomainFailed = "HOSTING.DOMAIN.FAILED";
    public const string FindingFiled = "HOSTING.FINDING.FILED";
    public const string FindingFailed = "HOSTING.FINDING.FAILED";
    public const string SetupCompleted = "HOSTING.SETUP.COMPLETED";
    public const string ConfigChanged = "HOSTING.CONFIG.CHANGED";
    public const string Stopped = "HOSTING.RUN.STOPPED";

    /// <summary>True for an event that records a failure.</summary>
    public static bool IsFailure(string? type)
        => type is Refused or PlanFailed or PlanRejected or SecretMissing or EnvFailed or DomainFailed or FindingFailed or Stopped;
}
