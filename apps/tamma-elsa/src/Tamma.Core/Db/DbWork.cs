using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace Tamma.Core.Db;

/// <summary>Audit events of the <c>db</c> flow. Counts and ids only: never rows, statements or secrets.</summary>
public static class DbEvents
{
    /// <summary>A run started (<c>Data.kind</c>, <c>Data.environment</c>).</summary>
    public const string Started = "DB.TASK.STARTED";

    /// <summary>The access table refused the work (an admin disabled the key, or the role may not do it).</summary>
    public const string AccessDenied = "DB.ACCESS.DENIED";

    /// <summary>A read finished (<c>Data.rowCount</c>).</summary>
    public const string ReadSucceeded = "DB.READ.SUCCESS";

    /// <summary>A read failed.</summary>
    public const string ReadFailed = "DB.READ.FAILED";

    /// <summary>The dry run finished and rolled back (<c>Data.rowsAffected</c>).</summary>
    public const string WriteDryRun = "DB.WRITE.DRY_RUN";

    /// <summary>The checked write committed with the dry-run count.</summary>
    public const string WriteSucceeded = "DB.WRITE.SUCCESS";

    /// <summary>The write did not commit (count mismatch, error, unreadable report).</summary>
    public const string WriteFailed = "DB.WRITE.FAILED";

    /// <summary>A person was asked to approve the step (<c>Data.step</c>).</summary>
    public const string ApprovalRequested = "DB.APPROVAL.REQUESTED";

    /// <summary>A person approved the step.</summary>
    public const string Approved = "DB.APPROVAL.GRANTED";

    /// <summary>A person rejected the step.</summary>
    public const string Rejected = "DB.APPROVAL.REJECTED";

    /// <summary>No recent backup in a staging or prod database: the work stopped and a finding was filed.</summary>
    public const string BackupMissing = "DB.BACKUP.MISSING";

    /// <summary>The migration was planned and written (<c>Data.files</c>).</summary>
    public const string MigrationPlanned = "DB.MIGRATION.PLANNED";

    /// <summary>The migration passed up, down, up on a throwaway database.</summary>
    public const string MigrationTested = "DB.MIGRATION.TESTED";

    /// <summary>The data-loss review approved the migration.</summary>
    public const string MigrationReviewed = "DB.MIGRATION.REVIEWED";

    /// <summary>Migrations were applied and the schema matched (<c>Data.applied</c>).</summary>
    public const string MigrationApplied = "DB.MIGRATION.APPLIED";

    /// <summary>A migration step failed.</summary>
    public const string MigrationFailed = "DB.MIGRATION.FAILED";

    /// <summary>The run ended (<c>Data.outcome</c>, <c>Data.detail</c>).</summary>
    public const string Completed = "DB.TASK.COMPLETED";

    /// <summary>True for the event types that record a failure.</summary>
    public static bool IsFailure(string type)
        => type is AccessDenied or ReadFailed or WriteFailed or BackupMissing or MigrationFailed;
}

/// <summary>How a <c>db</c> run ended.</summary>
public static class DbOutcome
{
    public const string Done = "done";
    public const string Denied = "denied";
    public const string Rejected = "rejected";
    public const string NoBackup = "no_backup";
    public const string NeedsHuman = "needs_human";
    public const string Failed = "failed";

    /// <summary>True for an outcome that is not a success.</summary>
    public static bool IsFailure(string? outcome) => outcome is not Done;
}

/// <summary>The environments of the shared access table.</summary>
public static class DbEnvironments
{
    public const string Local = "local";
    public const string Dev = "dev";
    public const string Qa = "qa";
    public const string Staging = "staging";
    public const string Prod = "prod";

    public static IReadOnlyList<string> All { get; } = new[] { Local, Dev, Qa, Staging, Prod };

    /// <summary>The canonical environment. Anything unlabelled or unknown counts as prod.</summary>
    public static string Normalize(string? environment)
        => (environment ?? "").Trim().ToLowerInvariant() switch
        {
            Local => Local,
            "development" or Dev => Dev,
            Qa => Qa,
            "stage" or Staging => Staging,
            _ => Prod,
        };

    /// <summary>Staging and prod: writes and migrations there need a recent backup first.</summary>
    public static bool NeedsBackup(string environment) => environment is Staging or Prod;
}

/// <summary>What a <c>db</c> run is asked to do.</summary>
public static class DbKinds
{
    public const string Read = "read";
    public const string Update = "update";
    public const string Delete = "delete";
    public const string Migration = "migration";
    public const string Apply = "apply";

    /// <summary>The canonical kind, or "" when unknown. A schema change is always a migration (no ad-hoc DDL).</summary>
    public static string Normalize(string? kind)
        => (kind ?? "").Trim().ToLowerInvariant() switch
        {
            Read => Read,
            Update => Update,
            Delete => Delete,
            "schema-change" or "schema_change" or "schema" or Migration => Migration,
            Apply => Apply,
            _ => "",
        };

    public static bool IsWrite(string kind) => kind is Update or Delete;

    /// <summary>Kinds that touch the environment's database and so need its credential.</summary>
    public static bool UsesDatabase(string kind) => kind is Read or Update or Delete or Apply or Migration;
}

/// <summary>The access-table gate keys (<c>effect:db.*</c>) and the credential naming rule.</summary>
public static class DbAccess
{
    /// <summary>
    /// The secret names an environment can use: <c>TAMMA_DB_&lt;ENV&gt;</c> and the read-only
    /// <c>TAMMA_DB_&lt;ENV&gt;_RO</c>. The runner's workflow lists the same names one by one, so a
    /// job gets only the secrets it names (RunnerContractTests compares them).
    /// </summary>
    public static IReadOnlyList<string> CredentialNames(string environment)
    {
        var name = "TAMMA_DB_" + environment.ToUpperInvariant();
        return new[] { name, name + "_RO" };
    }

    /// <summary>The gate key for a kind in an environment, or null when the environment is local (never gated).</summary>
    public static string? GateKey(string kind, string environment)
    {
        if (environment == DbEnvironments.Local) return null;
        return kind switch
        {
            DbKinds.Read => "effect:db.read",
            DbKinds.Update or DbKinds.Delete => $"effect:db.write.{environment}",
            DbKinds.Migration or DbKinds.Apply => $"effect:db.migrate.{environment}",
            _ => null,
        };
    }

    /// <summary>
    /// A database credential is the NAME of a repository secret on the runner, never its value.
    /// The runner only hands the secrets of <see cref="CredentialNames"/> to a database step, so
    /// the flow refuses any other name up front.
    /// </summary>
    public static bool IsValidCredentialName(string? name)
        => name is not null && DbEnvironments.All.Any(e => CredentialNames(e).Contains(name, StringComparer.Ordinal));

    /// <summary>
    /// The credential must belong to the environment the gate checked. Otherwise a task
    /// labelled local could carry the prod secret past every gate.
    /// </summary>
    public static bool CredentialMatchesEnvironment(string? name, string environment)
        => IsValidCredentialName(name) && CredentialNames(environment).Contains(name, StringComparer.Ordinal);

    /// <summary>A prod change (write, migration, apply) always waits for a person, whatever the dial says.</summary>
    public static bool AlwaysNeedsHuman(string kind, string environment)
        => environment == DbEnvironments.Prod && kind is not DbKinds.Read;
}

/// <summary>A backup the agent found for the environment's database.</summary>
public sealed record DbBackup(bool Found, DateTimeOffset? TakenAt)
{
    /// <summary>How old a backup may be and still count as recent.</summary>
    public static readonly TimeSpan MaxAge = TimeSpan.FromHours(24);

    /// <summary>True when a backup was found and was taken in the last 24 hours.</summary>
    public bool IsRecent(DateTimeOffset now) => Found && TakenAt is { } t && now - t <= MaxAge;
}

/// <summary>The read report: how many rows and a short answer (no personal data).</summary>
public sealed record DbReadReport(int RowCount, string Answer);

/// <summary>The dry-run report of an update / delete: the statement, the rows it changes, the backup.</summary>
public sealed record DbDryRunReport(string Statement, int RowsAffected, IReadOnlyList<string> Tables, DbBackup Backup);

/// <summary>The checked-write report.</summary>
public sealed record DbWriteReport(int RowsAffected, bool Committed);

/// <summary>The write-migration report.</summary>
public sealed record DbMigrationReport(string Plan, IReadOnlyList<string> Files, bool RoundTripPassed, bool DataLoss, string Detail);

/// <summary>The data-loss review verdict.</summary>
public sealed record DbReviewReport(bool Approved, IReadOnlyList<string> Concerns);

/// <summary>The pre-apply check: pending migrations and the backup.</summary>
public sealed record DbPreflightReport(int Pending, DbBackup Backup);

/// <summary>The apply report.</summary>
public sealed record DbApplyReport(int Applied, bool SchemaMatches, bool RolledBack, string Detail);

/// <summary>Pure rules of the <c>db</c> flow: runner plans, report parsing, comments and issue drafts.</summary>
public static class DbWork
{
    /// <summary>Runner tasks. <c>db-*</c> tasks get the database credential, never push, and run with a read-only token.</summary>
    public const string ReadTask = "db-read";
    public const string DryRunTask = "db-dry-run";
    public const string WriteTask = "db-write";
    public const string ApplyTask = "db-apply";
    public const string WriteMigrationTask = "write-migration";
    public const string ReviewMigrationTask = "review-migration";

    /// <summary>Plan steps the <c>developer/query-data</c> prompt branches on.</summary>
    public const string StepRead = "read";
    public const string StepDryRun = "dry-run";
    public const string StepWrite = "write";
    public const string StepPreflight = "apply-preflight";
    public const string StepApply = "apply";

    /// <summary>Retries of the write-migration step after a failed round trip or review concerns.</summary>
    public const int MaxMigrationRetries = 2;

    /// <summary>The label on the missing-backup finding.</summary>
    public const string BackupFindingLabel = "tamma:db-backup";

    // ── Plans (plan_json of each runner task) ────────────────────────────

    /// <summary>A database step's plan. <c>credentialName</c> is read by the runner to pick the secret.</summary>
    public static string StepPlanJson(string step, string kind, string environment, string credentialName,
        string request, string? statement = null, int expectedRows = 0)
    {
        var plan = new JsonObject
        {
            ["step"] = step,
            ["kind"] = kind,
            ["environment"] = environment,
            ["credentialName"] = credentialName,
            ["request"] = request,
            ["readOnly"] = step is StepRead or StepDryRun or StepPreflight,
            ["noUserDataColumns"] = environment == DbEnvironments.Prod && step == StepRead,
            ["needsBackupCheck"] = DbEnvironments.NeedsBackup(environment) && step is StepDryRun or StepPreflight,
        };
        if (statement is not null) plan["statement"] = statement;
        // write: the dry run's row count; apply: the preflight's pending count. The agent stops
        // before changing anything when the database no longer matches.
        if (statement is not null || expectedRows > 0) plan["expectedRows"] = expectedRows;
        return plan.ToJsonString();
    }

    /// <summary>The write-migration plan; earlier concerns and failures ride along on a retry.</summary>
    public static string MigrationPlanJson(string request, string environment, string baseBranch, int attempt, string? previousProblem)
        => new JsonObject
        {
            ["step"] = "write-migration",
            ["request"] = request,
            ["environment"] = environment,
            ["baseBranch"] = baseBranch,
            ["attempt"] = attempt,
            ["previousProblem"] = string.IsNullOrWhiteSpace(previousProblem) ? null : previousProblem,
        }.ToJsonString();

    /// <summary>The data-loss review plan.</summary>
    public static string ReviewPlanJson(string request, string baseBranch, string branchName, DbMigrationReport? written)
        => new JsonObject
        {
            ["step"] = "review-migration",
            ["request"] = request,
            ["baseBranch"] = baseBranch,
            ["branchName"] = branchName,
            ["plan"] = written?.Plan ?? "",
            ["files"] = new JsonArray((written?.Files ?? []).Select(f => (JsonNode?)JsonValue.Create(f)).ToArray()),
        }.ToJsonString();

    // ── Report parsing (fail closed: anything unreadable is null) ────────

    public static DbReadReport? ParseRead(string? json)
        => Parse(json, o => Int(o, "rowCount") is { } n && n >= 0
            ? new DbReadReport(n, Str(o, "answer") ?? "")
            : null);

    public static DbDryRunReport? ParseDryRun(string? json)
        => Parse(json, o =>
        {
            var statement = Str(o, "statement");
            if (string.IsNullOrWhiteSpace(statement) || Int(o, "rowsAffected") is not { } n || n < 0) return null;
            return new DbDryRunReport(statement.Trim(), n, StrList(o, "tables"), Backup(o));
        });

    public static DbWriteReport? ParseWrite(string? json)
        => Parse(json, o => Int(o, "rowsAffected") is { } n && Bool(o, "committed") is { } c
            ? new DbWriteReport(n, c)
            : null);

    public static DbMigrationReport? ParseMigration(string? json)
        => Parse(json, o =>
        {
            var files = StrList(o, "files");
            var roundTrip = Str(o, "roundTrip")?.Trim().ToLowerInvariant();
            if (roundTrip is not ("pass" or "fail")) return null;
            // A passing migration must name its files; a failed one may not have any.
            if (roundTrip == "pass" && files.Count == 0) return null;
            return new DbMigrationReport(Str(o, "plan") ?? "", files, roundTrip == "pass",
                Bool(o, "dataLoss") ?? true, Str(o, "detail") ?? "");
        });

    public static DbReviewReport? ParseReview(string? json)
        => Parse(json, o =>
        {
            var decision = Str(o, "decision")?.Trim().ToLowerInvariant();
            if (decision is not ("approve" or "concerns")) return null;
            var concerns = StrList(o, "concerns");
            // An approval that still lists concerns is not an approval.
            return new DbReviewReport(decision == "approve" && concerns.Count == 0, concerns);
        });

    public static DbPreflightReport? ParsePreflight(string? json)
        => Parse(json, o => Int(o, "pending") is { } n && n >= 0 ? new DbPreflightReport(n, Backup(o)) : null);

    public static DbApplyReport? ParseApply(string? json)
        => Parse(json, o => Int(o, "applied") is { } n && Bool(o, "schemaMatches") is { } m
            ? new DbApplyReport(n, m, Bool(o, "rolledBack") ?? false, Str(o, "detail") ?? "")
            : null);

    /// <summary>The apply ran exactly the migrations the preflight counted, and the schema matches.</summary>
    public static bool ApplyMatches(DbPreflightReport? preflight, DbApplyReport? apply)
        => preflight is not null && apply is { SchemaMatches: true } && apply.Applied == preflight.Pending;

    /// <summary>The write committed exactly the rows the dry run counted.</summary>
    public static bool WriteMatches(DbDryRunReport? dryRun, DbWriteReport? write)
        => dryRun is not null && write is { Committed: true } && write.RowsAffected == dryRun.RowsAffected;

    /// <summary>The backup check: only staging and prod need one, and it must be recent.</summary>
    public static bool BackupOk(string environment, DbBackup? backup, DateTimeOffset now)
        => !DbEnvironments.NeedsBackup(environment) || (backup?.IsRecent(now) ?? false);

    // ── Text for people ─────────────────────────────────────────────────

    /// <summary>The issue comment asking a person to approve a step. Names the environment, the
    /// step and what it will do; holds no row values and no secrets.</summary>
    public static string ApprovalComment(string step, string environment, string repository, int issueNumber,
        string approvalId, DbDryRunReport? dryRun, DbPreflightReport? preflight)
    {
        var sb = new StringBuilder();
        sb.AppendLine(CultureInfo.InvariantCulture, $"**Tamma needs approval for a database step in `{environment}`.**");
        sb.AppendLine();
        switch (step)
        {
            case StepWrite when dryRun is not null:
                var where = dryRun.Tables.Count > 0 ? $" in {string.Join(", ", dryRun.Tables.Select(t => $"`{t}`"))}." : ".";
                sb.AppendLine(CultureInfo.InvariantCulture, $"The dry run (rolled back) changes **{dryRun.RowsAffected}** row(s){where}");
                sb.AppendLine();
                sb.AppendLine("Statement:");
                sb.AppendLine("```sql");
                sb.AppendLine(dryRun.Statement);
                sb.AppendLine("```");
                sb.AppendLine("If approved, it runs in one transaction and commits only if the same number of rows change.");
                break;
            case StepApply when preflight is not null:
                sb.AppendLine(CultureInfo.InvariantCulture, $"**{preflight.Pending}** merged migration(s) are waiting to be applied.");
                break;
            default:
                sb.AppendLine("The step is a read of the database.");
                break;
        }
        sb.AppendLine();
        sb.AppendLine(CultureInfo.InvariantCulture,
            $"Approve or reject: `POST /api/adl/db-approval/resume` with `{{\"repository\":\"{repository}\",\"issueNumber\":{issueNumber},\"approvalId\":\"{approvalId}\",\"decision\":\"approve|reject\"}}`. The id belongs to this request only.");
        return sb.ToString();
    }

    /// <summary>The finding filed when staging or prod has no recent backup.</summary>
    public static (string Title, string Body) BackupFinding(string environment, int issueNumber, DbBackup? backup)
    {
        var title = $"No recent database backup in {environment}";
        var seen = backup is { Found: true, TakenAt: { } t }
            ? $"The newest backup found was taken at {t.UtcDateTime.ToString("u", CultureInfo.InvariantCulture)}."
            : "No backup was found.";
        var body =
            $"Tamma stopped a database change in `{environment}` (issue #{issueNumber}) because the database has no backup from the last 24 hours. {seen}\n\n" +
            "Tamma does not copy rows itself; it relies on the project's own backups. Set up regular backups for this database " +
            "(for example the host's automated snapshots), then run the task again.";
        return (title, body);
    }

    /// <summary>Why an agent run failed, in words a person can act on.</summary>
    public static string DescribeRunFailure(string step, string? agentError)
        => string.IsNullOrWhiteSpace(agentError)
            ? $"the {step} run finished without a readable report"
            : $"the {step} run stopped: {agentError.Trim()}";

    // ── JSON helpers ────────────────────────────────────────────────────

    private static T? Parse<T>(string? json, Func<JsonObject, T?> read) where T : class
    {
        if (string.IsNullOrWhiteSpace(json)) return null;
        try
        {
            return JsonNode.Parse(json) is JsonObject o ? read(o) : null;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    private static DbBackup Backup(JsonObject o)
    {
        if (o["backup"] is not JsonObject b) return new DbBackup(false, null);
        var found = Bool(b, "found") ?? false;
        DateTimeOffset? takenAt = null;
        if (DateTimeOffset.TryParse(Str(b, "takenAt"), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t))
            takenAt = t;
        return new DbBackup(found && takenAt is not null, takenAt);
    }

    private static string? Str(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static int? Int(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<int>(out var n) ? n
           : o[key] is JsonValue d && d.TryGetValue<double>(out var x) && x == Math.Floor(x) && x is >= 0 and <= int.MaxValue ? (int)x
           : null;

    private static bool? Bool(JsonObject o, string key)
        => o[key] is JsonValue v && v.TryGetValue<bool>(out var b) ? b : null;

    private static IReadOnlyList<string> StrList(JsonObject o, string key)
        => o[key] is JsonArray a
            ? a.OfType<JsonValue>().Select(v => v.TryGetValue<string>(out var s) ? s : null)
                .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).ToList()
            : [];
}
