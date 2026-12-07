using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Core.Docs;

namespace Tamma.Core.Observability;

/// <summary>
/// Rules shared by the two logging flows (<c>add-logging</c> and <c>prod-logging-setup</c>).
/// No I/O.
///
/// <para>The flows set the steps, roles and gates. The agent picks the logging library,
/// backend and hosting from what the project already uses; nothing here names one.</para>
/// </summary>
public static class LoggingFlow
{
    /// <summary>The issue and pull request label of both flows.</summary>
    public const string Label = "tamma:observability";

    /// <summary>The label put on an issue a person must pick up.</summary>
    public const string NeedsHumanLabel = "needs-human";

    /// <summary>One write plus at most two rewrites after a review asks for changes.</summary>
    public const int MaxWrites = 3;

    /// <summary>What every log line may and may not carry. Sent to the writer and the data check.</summary>
    public const string DataRules =
        "Logs may carry: event names, ids, counts, durations, status and error codes. "
        + "Logs must never carry: secrets, tokens, passwords, keys, connection strings, "
        + "user data (names, emails, phone numbers, addresses, IPs tied to a person, free text a user typed), "
        + "or request and response bodies.";

    /// <summary>A reviewer's verdict: approve, changes or none (no usable verdict).</summary>
    public static string ReadVerdict(bool runSucceeded, string? decision)
        => DocsWork.ReadVerdict(runSucceeded, decision) switch
        {
            DocsWork.Verdict.Approve => Verdict.Approve,
            DocsWork.Verdict.Changes => Verdict.Changes,
            _ => Verdict.None,
        };

    /// <summary>The reviewer's notes handed to the next write.</summary>
    public static string ReviewNotes(string? summary, string? commentsJson)
        => DocsWork.ReviewNotes(summary, commentsJson);

    /// <summary>
    /// The step after a review. <paramref name="next"/> is where an approval goes.
    /// <list type="bullet">
    ///   <item>approve → <paramref name="next"/>.</item>
    ///   <item>changes → write again while under <see cref="MaxWrites"/>, then needs-human.</item>
    ///   <item>no verdict → failed.</item>
    /// </list>
    /// </summary>
    public static string AfterReview(string verdict, int writes, string next) => verdict switch
    {
        Verdict.Approve => next,
        Verdict.Changes => writes < MaxWrites ? Step.Write : Step.NeedsHuman,
        _ => Step.Failed,
    };

    /// <summary>The event a data check records: passed, a leak, or failed (no verdict).</summary>
    public static string DataCheckEventType(string verdict) => verdict switch
    {
        Verdict.Approve => ObservabilityEvents.DataCheckPassed,
        Verdict.Changes => ObservabilityEvents.RedactionLeak,
        _ => ObservabilityEvents.DataCheckFailed,
    };

    /// <summary>The first issue number in a create-issues <c>itemsJson</c>; 0 when none.</summary>
    public static int FirstIssueNumber(string? itemsJson)
    {
        if (string.IsNullOrWhiteSpace(itemsJson)) return 0;
        try
        {
            using var doc = JsonDocument.Parse(itemsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return 0;
            foreach (var item in doc.RootElement.EnumerateArray())
                if (item.ValueKind == JsonValueKind.Object
                    && item.TryGetProperty("number", out var n) && n.TryGetInt32(out var number) && number > 0)
                    return number;
        }
        catch (JsonException)
        {
        }
        return 0;
    }

    /// <summary>One issue draft (create-issues input) labelled <see cref="Label"/>.</summary>
    public static string IssueDraftJson(string title, string body)
        => JsonSerializer.Serialize(new[] { new { title, body, labels = new[] { Label } } });

    internal static string Cap(string? text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max];
    }

    /// <summary>Reviewer verdicts.</summary>
    public static class Verdict
    {
        public const string Approve = "approve";
        public const string Changes = "changes";
        public const string None = "none";
    }

    /// <summary>The steps of the write-and-check loop.</summary>
    public static class Step
    {
        public const string Write = "Write";
        public const string DataCheck = "DataCheck";
        public const string CodeReview = "CodeReview";
        public const string Ship = "Ship";
        public const string NeedsHuman = "NeedsHuman";
        public const string Failed = "Failed";
    }

    /// <summary>The <c>outcome</c> output of both flows.</summary>
    public static class Outcome
    {
        /// <summary>add-logging: the new logging is merged and deployed.</summary>
        public const string Added = "added";

        /// <summary>prod-logging-setup: set up, merged and deployed.</summary>
        public const string SetUp = "set-up";

        /// <summary>prod-logging-setup: the scheduled check passed.</summary>
        public const string CheckPassed = "check-passed";

        /// <summary>prod-logging-setup: the check failed; an issue was filed.</summary>
        public const string CheckFailed = "check-failed";

        public const string NeedsHuman = "needs-human";
        public const string Failed = "failed";
    }
}

/// <summary>Where logging is missing and why (the <c>gapJson</c> input of add-logging).</summary>
/// <param name="Where">The code path, service or file.</param>
/// <param name="Missing">What signal was missing.</param>
/// <param name="Why">What the missing signal made hard to debug.</param>
/// <param name="SourceIssue">The issue being debugged, or 0.</param>
public sealed record LoggingGap(string Where, string Missing, string Why, int SourceIssue)
{
    /// <summary>Reads the gap. Null when <c>where</c> or <c>missing</c> is empty (fail closed).</summary>
    public static LoggingGap? Parse(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            using var doc = JsonDocument.Parse(json);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            var where = Str(r, "where");
            var missing = Str(r, "missing");
            if (string.IsNullOrWhiteSpace(where) || string.IsNullOrWhiteSpace(missing)) return null;
            var source = r.TryGetProperty("sourceIssue", out var s) && s.TryGetInt32(out var n) && n > 0 ? n : 0;
            return new LoggingGap(
                LoggingFlow.Cap(where, 300), LoggingFlow.Cap(missing, 2000), LoggingFlow.Cap(Str(r, "why"), 2000), source);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Str(JsonElement e, string key)
        => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

/// <summary>The pure rules of the <c>add-logging</c> workflow.</summary>
public static class AddLogging
{
    /// <summary>The tracking issue title. One per code path, so a second run reuses it.</summary>
    public static string IssueTitle(LoggingGap gap)
        => $"Add missing logging: {LoggingFlow.Cap(gap.Where, 80)}";

    /// <summary>The tracking issue body.</summary>
    public static string IssueBody(LoggingGap gap)
    {
        var body = new StringBuilder();
        body.AppendLine("Debugging found a spot with no useful log, trace or metric. Tamma will add one.");
        body.AppendLine($"\n**Where:** {gap.Where}");
        body.AppendLine($"\n**What was missing:** {gap.Missing}");
        if (!string.IsNullOrWhiteSpace(gap.Why)) body.AppendLine($"\n**Why it matters:** {gap.Why}");
        if (gap.SourceIssue > 0) body.AppendLine($"\nFound while working on #{gap.SourceIssue}.");
        return body.ToString();
    }

    /// <summary>The plan slice the writer runs on, plus the reviewer's notes on a rewrite.</summary>
    public static string WritePlanJson(LoggingGap gap, string? reviewNotes)
    {
        var plan = new JsonObject
        {
            ["id"] = "add-logging",
            ["kind"] = "observability",
            ["description"] = $"Add structured logging (or a trace span or metric) at: {gap.Where}. Missing: {gap.Missing}",
            ["why"] = gap.Why,
            ["how"] = "Use the logger, tracer and conventions this project already uses. Add a structured event at the gap "
                      + "with a stable event name. Add a test that the log line (or span or metric) is emitted.",
            ["dataRules"] = LoggingFlow.DataRules,
        };
        if (!string.IsNullOrWhiteSpace(reviewNotes)) plan["reviewNotes"] = reviewNotes.Trim();
        return plan.ToJsonString();
    }
}

/// <summary>A production logging plan, as the plan run reports it in <c>.tamma/report.json</c>.</summary>
/// <param name="Backend">The log, trace and metric backend the agent chose, in its words.</param>
/// <param name="Summary">The plan in a few sentences: redaction, retention, alerts, dashboards.</param>
/// <param name="Cost">The expected running cost, in the agent's words.</param>
/// <param name="PlanPath">Where the plan document was written in the repo.</param>
public sealed record ObservabilityPlan(string Backend, string Summary, string Cost, string PlanPath)
{
    /// <summary>Reads the plan report. Null unless backend and summary are set (fail closed).</summary>
    public static ObservabilityPlan? Parse(string? reportJson)
    {
        if (string.IsNullOrWhiteSpace(reportJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(reportJson);
            var r = doc.RootElement;
            if (r.ValueKind != JsonValueKind.Object) return null;
            var backend = Str(r, "backend");
            var summary = Str(r, "summary");
            if (string.IsNullOrWhiteSpace(backend) || string.IsNullOrWhiteSpace(summary)) return null;
            return new ObservabilityPlan(
                LoggingFlow.Cap(backend, 300), LoggingFlow.Cap(summary, 4000),
                LoggingFlow.Cap(Str(r, "cost"), 1000), LoggingFlow.Cap(Str(r, "planPath"), 300));
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static string Str(JsonElement e, string key)
        => e.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";
}

/// <summary>The pure rules of the <c>prod-logging-setup</c> workflow.</summary>
public static class ProdLogging
{
    /// <summary>
    /// The setup deploys only on an explicit <c>automated</c> answer from the governance gate.
    /// Unlike the deployment pipeline, an observe-only denial or human requirement does not pass:
    /// a person deploys it.
    /// </summary>
    public static bool GateAutomates(string? gateOutcome)
        => string.Equals(gateOutcome, "automated", StringComparison.OrdinalIgnoreCase);

    /// <summary>Set up production logging, then check it.</summary>
    public const string ModeSetup = "setup";

    /// <summary>Check that production logging still works (the scheduled run).</summary>
    public const string ModeCheck = "check";

    /// <summary>The tracking issue of a setup run. One per repo, so a second run reuses it.</summary>
    public const string SetupIssueTitle = "Set up production logging";

    /// <summary>The issue a failed check files. One per repo, so later failures reuse it.</summary>
    public const string CheckIssueTitle = "Production logging check failed";

    /// <summary>
    /// The mode: an explicit <c>setup</c> or <c>check</c>; otherwise check when the repo's
    /// <c>.tamma/config.json</c> already records an <c>observability</c> section, else setup.
    /// </summary>
    public static string ResolveMode(string? requested, string? observabilityConfigJson)
    {
        var m = requested?.Trim().ToLowerInvariant();
        if (m is ModeSetup or ModeCheck) return m;
        return IsSetUp(observabilityConfigJson) ? ModeCheck : ModeSetup;
    }

    /// <summary>True when the repo config records a non-empty <c>observability</c> object.</summary>
    public static bool IsSetUp(string? observabilityConfigJson)
    {
        if (string.IsNullOrWhiteSpace(observabilityConfigJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(observabilityConfigJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.EnumerateObject().Any();
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>The setup tracking issue body.</summary>
    public const string SetupIssueBody =
        "Tamma is setting up production logging for this project: logs, traces and metrics, "
        + "redaction, retention, alerts and dashboards, all as code in this repo. "
        + "The plan and its cost are posted on the pull request. A person approves by merging it.";

    /// <summary>The plan run's plan slice: what to plan and the report to write.</summary>
    public static string PlanPlanJson()
        => new JsonObject
        {
            ["id"] = "plan-observability",
            ["kind"] = "observability",
            ["description"] = "Plan production logging, tracing and metrics for this project. Do not change code or hosting yet.",
            ["decide"] = "Choose the backend from what this project, its host and its environments already use. "
                         + "If it uses none, choose the simplest fit for its host and say why.",
            ["cover"] = new JsonArray(
                "redaction at the source (logger config) and in the pipeline",
                "retention per environment (if the project sets none: production 30 days of logs and 7 of traces, other environments 7 days)",
                "alerts on errors, latency and saturation",
                "one dashboard per service",
                "the expected running cost"),
            ["dataRules"] = LoggingFlow.DataRules,
            ["output"] = "Write the plan as a document where this project keeps its docs. Then write .tamma/report.json: "
                         + "{\"backend\":\"...\",\"summary\":\"...\",\"cost\":\"...\",\"planPath\":\"...\"}.",
        }.ToJsonString();

    /// <summary>The implement run's plan slice: the approved plan, plus review notes on a rewrite.</summary>
    public static string ImplementPlanJson(ObservabilityPlan? plan, string? reviewNotes)
    {
        var slice = new JsonObject
        {
            ["id"] = "implement-observability",
            ["kind"] = "infra",
            ["description"] = "Implement the production logging plan as code in this repo.",
            ["backend"] = plan?.Backend ?? "",
            ["plan"] = plan?.Summary ?? "",
            ["planPath"] = plan?.PlanPath ?? "",
            ["must"] = new JsonArray(
                "redact at the source (the logger config) and again in the pipeline",
                "add a test that logs a fake secret and a fake email address and checks both arrive redacted",
                "set retention, alerts and dashboards as code",
                "record the setup in .tamma/config.json as an \"observability\" object (backend, planPath)"),
            ["dataRules"] = LoggingFlow.DataRules,
        };
        if (!string.IsNullOrWhiteSpace(reviewNotes)) slice["reviewNotes"] = reviewNotes.Trim();
        return slice.ToJsonString();
    }

    /// <summary>The pull request comment with the plan and its cost, for the person who merges.</summary>
    public static string PlanComment(ObservabilityPlan? plan)
    {
        var text = new StringBuilder();
        text.AppendLine("📈 **Production logging plan.** Merging this pull request approves it.");
        if (plan is null) return text.ToString();
        text.AppendLine($"\n**Backend:** {plan.Backend}");
        text.AppendLine($"\n{plan.Summary}");
        if (!string.IsNullOrWhiteSpace(plan.Cost)) text.AppendLine($"\n**Expected cost:** {plan.Cost}");
        if (!string.IsNullOrWhiteSpace(plan.PlanPath)) text.AppendLine($"\nFull plan: `{plan.PlanPath}`");
        return text.ToString();
    }

    /// <summary>The issue body when the scheduled check fails.</summary>
    public static string CheckIssueBody(string? detail, string? notes)
    {
        var body = new StringBuilder();
        body.AppendLine("Tamma's production logging check failed.");
        if (!string.IsNullOrWhiteSpace(detail)) body.AppendLine($"\n{detail.Trim()}");
        if (!string.IsNullOrWhiteSpace(notes)) body.AppendLine($"\n**What the check found:**\n{notes.Trim()}");
        body.AppendLine("\nThe check looks at: logs arriving, alerts wired, the redaction test passing, and retention set.");
        return body.ToString();
    }
}

/// <summary>The <c>LOG.*</c> and <c>OBS.*</c> DCB events of the logging flows.</summary>
public static class ObservabilityEvents
{
    // add-logging
    public const string SignalPlanned = "LOG.SIGNAL.PLANNED";
    public const string SignalWritten = "LOG.SIGNAL.WRITTEN";
    public const string SignalReviewed = "LOG.SIGNAL.REVIEWED";
    public const string SignalAdded = "LOG.SIGNAL.ADDED";
    public const string SignalRejected = "LOG.SIGNAL.REJECTED";
    public const string SignalFailed = "LOG.SIGNAL.FAILED";

    // both flows: the data check
    public const string DataCheckPassed = "LOG.DATA_CHECK.PASSED";
    public const string DataCheckFailed = "LOG.DATA_CHECK.FAILED";
    public const string RedactionLeak = "LOG.REDACTION.LEAK";

    // prod-logging-setup
    public const string SetupStarted = "OBS.SETUP.STARTED";
    public const string SetupPlanned = "OBS.SETUP.PLANNED";
    public const string SetupImplemented = "OBS.SETUP.IMPLEMENTED";
    public const string SetupBlocked = "OBS.SETUP.BLOCKED";
    public const string SetupCompleted = "OBS.SETUP.COMPLETED";
    public const string SetupFailed = "OBS.SETUP.FAILED";
    public const string CheckPassed = "OBS.CHECK.PASSED";
    public const string CheckFailed = "OBS.CHECK.FAILED";

    /// <summary>True for an event that records a failure or a leak.</summary>
    public static bool IsFailure(string? type)
        => type is SignalRejected or SignalFailed or DataCheckFailed or RedactionLeak
            or SetupBlocked or SetupFailed or CheckFailed;
}
