using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.Core.Debugging;

/// <summary>
/// The pure rules of the <c>debug-by-environment</c> and <c>debug-without-data</c>
/// workflows: the route per environment, the agent-run plans, the report parsers and the
/// finding issues. No I/O.
///
/// <para>The flows fix the steps, roles, gates and outcomes. The agent picks the tools
/// (log provider, debugger, telemetry query) from what the project already uses. A project
/// with no logs or telemetry gets a finding, never a workaround.</para>
/// </summary>
public static class DebugFlows
{
    /// <summary>The runner task of a read-only agent run (no commit, no push).</summary>
    public const string InvestigateTask = "investigate";

    /// <summary>The runner task of an agent run that commits a test or fixtures to the branch.</summary>
    public const string WriteTask = "implement";

    /// <summary>A reproduction gets two tries, the second with the first try's notes.</summary>
    public const int MaxReproduceTries = 2;

    /// <summary>Evidence handed to the next step is capped so the plan stays under the
    /// dispatch input limit.</summary>
    public const int MaxEvidenceChars = 24_000;

    /// <summary>The label of every finding these flows file.</summary>
    public const string FindingLabel = "tamma:observability";

    /// <summary>The first step for an environment: local is reproduced at once; every
    /// other environment starts from its logs, metrics and traces.</summary>
    public static string FirstStep(string? environment)
        => DebugEnvironment.Normalize(environment) == DebugEnvironment.Local ? Step.Reproduce : Step.Telemetry;

    /// <summary>
    /// What happens after the telemetry run.
    /// <list type="bullet">
    ///   <item>no usable report → failed</item>
    ///   <item>the project has no logs or telemetry → file a finding, needs a person</item>
    ///   <item>the evidence still holds user data or a secret → drop it, file a finding, needs a person</item>
    ///   <item>prod → reproduce locally without prod data (debug-without-data)</item>
    ///   <item>dev, qa, staging → diagnose from the evidence</item>
    /// </list>
    /// </summary>
    public static string AfterTelemetry(string? environment, TelemetryReport? report)
    {
        if (report is null) return Step.Failed;
        // An attach the access table does not allow is a broken gate, never evidence.
        if (report.Attached && !MayAttach(environment)) return Step.Failed;
        if (report.Unredacted) return Step.Leak;
        if (!report.Available) return Step.NoTelemetry;
        if (!RedactionCheck.IsClean(report.Evidence)) return Step.Leak;
        return DebugEnvironment.Normalize(environment) == DebugEnvironment.Prod ? Step.WithoutData : Step.Diagnose;
    }

    /// <summary>True when the flow may attach a debugger itself in this environment. Only
    /// <see cref="DebugAccess.Auto"/> attaches; ask, human and never work from logs only.</summary>
    public static bool MayAttach(string? environment) => DebugAccessTable.Attach(environment) == DebugAccess.Auto;

    /// <summary>The plan of the telemetry run (devops / collect-telemetry, read-only).</summary>
    public static string TelemetryPlanJson(string? environment, string? symptom)
    {
        var env = DebugEnvironment.Normalize(environment);
        var plan = new JsonObject
        {
            ["kind"] = "debug-telemetry",
            ["environment"] = env,
            ["symptom"] = Cap(symptom, 8_000),
            ["redacted"] = env == DebugEnvironment.Prod,
            ["attachDebugger"] = MayAttach(env) ? "allowed" : "not-allowed",
            ["serverShell"] = "not-allowed",
            ["instructions"] =
                $"Read the {env} environment's logs, metrics and traces around the symptom, using the tools this project " +
                "already uses. Change no files. Never copy user data, secrets or request bodies: keep the redaction " +
                "markers the source left and describe values by shape only. If the project has no logs or telemetry you " +
                "can query, say so (telemetry: missing) and stop. Write .tamma/report.json as " +
                "{\"telemetry\":\"available|missing\",\"evidence\":\"redacted excerpts\",\"missingSignal\":\"the fields or spans that would have shown the cause, without values\",\"attached\":false}.",
        };
        return plan.ToJsonString();
    }

    /// <summary>The plan of the local reproduction run (tester / write-regression-test).</summary>
    public static string ReproducePlanJson(string? symptom, string? evidence, int attempt, string? previousNotes)
    {
        var plan = new JsonObject
        {
            ["kind"] = "debug-reproduce",
            ["environment"] = DebugEnvironment.Local,
            ["attempt"] = attempt,
            ["symptom"] = Cap(symptom, 8_000),
            ["evidence"] = Cap(evidence, MaxEvidenceChars),
            ["attachDebugger"] = "allowed",
            ["instructions"] =
                "Reproduce the failure in this checkout. Commit a failing test (or a script under the project's test " +
                "folders) that shows it. Use the debugger and tools this project already uses. Do not fix the bug. " +
                "Write .tamma/report.json as {\"reproduced\":true|false,\"how\":\"the test and the command that runs it\"}.",
        };
        if (!string.IsNullOrWhiteSpace(previousNotes)) plan["previousAttempt"] = Cap(previousNotes, 4_000);
        return plan.ToJsonString();
    }

    /// <summary>The plan of the rebuild run (developer / plan-debugging, read-only).</summary>
    public static string RebuildPlanJson(string? symptom, string? evidence)
        => new JsonObject
        {
            ["kind"] = "debug-rebuild",
            ["symptom"] = Cap(symptom, 8_000),
            ["evidence"] = Cap(evidence, MaxEvidenceChars),
            ["instructions"] =
                "Rebuild the failing path from the redacted evidence and the code in this checkout: the request " +
                "sequence, the code path and the data shape (types, nulls, sizes, counts). Use the schema in the repo. " +
                "Change no files. Never copy values from the evidence. Write .tamma/report.json as " +
                "{\"enoughSignal\":true|false,\"path\":\"…\",\"requestSequence\":\"…\",\"dataShape\":\"…\",\"missingSignal\":\"fields that would have shown the cause, without values\"}.",
        }.ToJsonString();

    /// <summary>The plan of the fake-data and reproduction run (tester / generate-test-data).</summary>
    public static string GenerateDataPlanJson(string? symptom, string? rebuildJson, int attempt, string? previousNotes)
    {
        var plan = new JsonObject
        {
            ["kind"] = "debug-fake-data",
            ["attempt"] = attempt,
            ["symptom"] = Cap(symptom, 8_000),
            ["rebuild"] = Cap(rebuildJson, MaxEvidenceChars),
            ["instructions"] =
                "Generate fake data with the data shape above as fixtures or a seed script in the project's test " +
                "folders. Build it from the shape only: copy no value from the evidence, and keep redaction markers as " +
                "markers. Seed it and replay the request sequence locally. Commit the fixtures. " +
                "Write .tamma/report.json as {\"reproduced\":true|false,\"how\":\"the fixtures and the command that replays the failure\"}.",
        };
        if (!string.IsNullOrWhiteSpace(previousNotes)) plan["previousAttempt"] = Cap(previousNotes, 4_000);
        return plan.ToJsonString();
    }

    /// <summary>The plan of the regression-test run (tester / write-regression-test).</summary>
    public static string RegressionPlanJson(string? symptom, string? reproduceNotes)
        => new JsonObject
        {
            ["kind"] = "debug-regression-test",
            ["symptom"] = Cap(symptom, 8_000),
            ["reproduction"] = Cap(reproduceNotes, 8_000),
            ["instructions"] =
                "Turn the reproduction above into a regression test that fails now and passes once the bug is fixed. " +
                "Use the fake fixtures already on this branch. Do not fix the bug. Commit the test.",
        }.ToJsonString();

    /// <summary>The error text handed to the <c>debugging</c> workflow: the symptom, the
    /// environment, the redacted evidence and how it was reproduced.</summary>
    public static string DebuggingInput(string? environment, string? symptom, string? evidence, string? reproduction)
    {
        var text = new StringBuilder();
        text.AppendLine($"Environment: {DebugEnvironment.Normalize(environment)}");
        text.AppendLine($"Symptom: {Cap(symptom, 8_000)}");
        if (!string.IsNullOrWhiteSpace(evidence)) text.AppendLine($"\nRedacted evidence:\n{Cap(evidence, MaxEvidenceChars)}");
        if (!string.IsNullOrWhiteSpace(reproduction)) text.AppendLine($"\nReproduction:\n{Cap(reproduction, 8_000)}");
        return text.ToString().Trim();
    }

    /// <summary>The telemetry report, or null when missing or unreadable.</summary>
    public static TelemetryReport? ParseTelemetry(string? reportJson)
    {
        var o = ParseObject(reportJson);
        if (o is null) return null;
        var status = Str(o, "telemetry")?.Trim().ToLowerInvariant();
        if (status is not ("available" or "missing" or "unredacted")) return null;
        var attached = o.TryGetPropertyValue("attached", out var a) && a is JsonValue av && av.TryGetValue<bool>(out var ab) && ab;
        // Unredacted at the source: the values are never kept, only the fact.
        if (status == "unredacted") return new TelemetryReport(true, "", "", attached, Unredacted: true);
        var evidence = Str(o, "evidence") ?? "";
        if (status == "available" && string.IsNullOrWhiteSpace(evidence)) return null;
        return new TelemetryReport(status == "available", Cap(evidence, MaxEvidenceChars), Str(o, "missingSignal") ?? "", attached);
    }

    /// <summary>The rebuild report, or null when missing or unreadable.</summary>
    public static RebuildReport? ParseRebuild(string? reportJson)
    {
        var o = ParseObject(reportJson);
        if (o is null || !TryBool(o, "enoughSignal", out var enough)) return null;
        return new RebuildReport(enough, Str(o, "missingSignal") ?? "", o.ToJsonString());
    }

    /// <summary>The reproduction report, or null when missing or unreadable.</summary>
    public static ReproduceReport? ParseReproduce(string? reportJson)
    {
        var o = ParseObject(reportJson);
        if (o is null || !TryBool(o, "reproduced", out var reproduced)) return null;
        return new ReproduceReport(reproduced, Str(o, "how") ?? "");
    }

    /// <summary>The finding filed when a project has no logs or telemetry Tamma can read.</summary>
    public static string NoTelemetryFindingJson(string? environment, int issueNumber)
    {
        var env = DebugEnvironment.Normalize(environment);
        return Draft(
            $"Observability: no logs or telemetry Tamma can read in {env}",
            $"While debugging #{issueNumber}, Tamma found no logs, metrics or traces it could query for the {env} environment.\n\n" +
            "Set up structured logging and telemetry the project can query (redacted at the source in prod). " +
            "Tamma does not work around a missing setup, so the bug waits for a person until then.");
    }

    /// <summary>The finding filed when telemetry evidence still holds user data or a secret.</summary>
    public static string LeakFindingJson(string? environment, IReadOnlyList<string> kinds, int issueNumber)
    {
        var env = DebugEnvironment.Normalize(environment);
        return Draft(
            $"Observability: {env} telemetry is not fully redacted",
            $"While debugging #{issueNumber}, telemetry from {env} still held data that looks like: {string.Join(", ", kinds)}.\n\n" +
            "Tamma dropped that evidence and did not copy it anywhere. Fix the redaction at the source so logs and " +
            "traces never carry user data or secrets.");
    }

    /// <summary>The finding filed when the evidence was not enough to find the cause. The
    /// agent's note is used only when it looks clean.</summary>
    public static string BlindSpotFindingJson(int issueNumber, string? missingSignal)
    {
        var note = Cap(RedactionCheck.CleanOrEmpty(missingSignal), 2_000);
        return Draft(
            $"Observability: add the signal that would have shown #{issueNumber}",
            $"Tamma could not find the cause of #{issueNumber} from the logs, metrics and traces it could read.\n\n" +
            (string.IsNullOrWhiteSpace(note) ? "" : $"What was missing:\n{note}\n\n") +
            "Add structured logs, spans or metrics at that spot. Never log user data or secrets.");
    }

    private static string Draft(string title, string body)
        => JsonSerializer.Serialize(new[] { new { title, body, labels = new[] { FindingLabel } } });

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

    private static bool TryBool(JsonObject o, string key, out bool value)
    {
        value = false;
        return o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue(out value);
    }

    /// <summary>The text cut to <paramref name="max"/> characters.</summary>
    public static string Cap(string? text, int max)
    {
        var t = (text ?? "").Trim();
        return t.Length <= max ? t : t[..max] + "\n[truncated]";
    }

    /// <summary>The steps of the two flows.</summary>
    public static class Step
    {
        public const string Telemetry = "Telemetry";
        public const string Reproduce = "Reproduce";
        public const string Diagnose = "Diagnose";
        public const string WithoutData = "WithoutData";
        public const string NoTelemetry = "NoTelemetry";
        public const string Leak = "Leak";
        public const string Failed = "Failed";
    }

    /// <summary>The <c>status</c> output of <c>debug-by-environment</c>.</summary>
    public static class Status
    {
        public const string Resolved = "resolved";
        public const string NeedsHuman = "needs-human";
        public const string Failed = "failed";
    }

    /// <summary>The <c>status</c> output of <c>debug-without-data</c>.</summary>
    public static class ReproStatus
    {
        public const string Reproduced = "reproduced";
        public const string NotReproduced = "not-reproduced";
        public const string Leak = "leak";
        public const string Failed = "failed";
    }
}

/// <summary>What the telemetry run found. <see cref="Evidence"/> is redacted text and is
/// never written to an event.</summary>
public sealed record TelemetryReport(bool Available, string Evidence, string MissingSignal, bool Attached, bool Unredacted = false);

/// <summary>What the rebuild run found. <see cref="Json"/> is handed to the fake-data run.</summary>
public sealed record RebuildReport(bool EnoughSignal, string MissingSignal, string Json);

/// <summary>Whether a reproduction run reproduced the failure, and how.</summary>
public sealed record ReproduceReport(bool Reproduced, string How);

/// <summary>The DCB events of the debug flows. Event data carries the environment, step
/// outcomes, counts and issue numbers only: never evidence, user data or tenant data.</summary>
public static class DebugFlowEvents
{
    // debug-by-environment
    public const string EnvSelected = "DEBUG.ENV.SELECTED";
    public const string TelemetryCollected = "DEBUG.TELEMETRY.COLLECTED";
    public const string TelemetryMissing = "DEBUG.TELEMETRY.MISSING";
    public const string TelemetryFailed = "DEBUG.TELEMETRY.FAILED";
    public const string AttachDenied = "DEBUG.ATTACH.DENIED";
    public const string ReproducedSuccess = "DEBUG.REPRODUCED.SUCCESS";
    public const string ReproducedFailed = "DEBUG.REPRODUCED.FAILED";
    public const string EnvCompleted = "DEBUG.ENV.COMPLETED";

    // debug-without-data
    public const string ReproStarted = "DEBUG.REPRO.STARTED";
    public const string ReproSuccess = "DEBUG.REPRO.SUCCESS";
    public const string ReproFailed = "DEBUG.REPRO.FAILED";
    public const string RedactionLeak = "LOG.REDACTION.LEAK";

    // both
    public const string FindingFiled = "DEBUG.FINDING.FILED";
    public const string FindingFailed = "DEBUG.FINDING.FAILED";

    /// <summary>True for an event that records a failure.</summary>
    public static bool IsFailure(string? type)
        => type is TelemetryMissing or TelemetryFailed or ReproducedFailed or ReproFailed or RedactionLeak or FindingFailed;
}
