using System.Text.Json;
using System.Text.Json.Nodes;
using Tamma.Core.Debugging;

namespace Tamma.Core.Access;

/// <summary>The two ways an agent may use access: change nothing, or change things.</summary>
public static class AccessMode
{
    public const string ReadOnly = "read-only";
    public const string Write = "write";

    /// <summary>The canonical mode. Empty is read-only; anything other than the two
    /// modes is null (the request is refused).</summary>
    public static string? Normalize(string? mode)
        => (mode?.Trim().ToLowerInvariant()) switch
        {
            null or "" or ReadOnly => ReadOnly,
            Write => Write,
            _ => null,
        };
}

/// <summary>
/// The rows of the shared environment access table that the access flows use. Pure. An
/// unlabelled environment is prod (<see cref="DebugEnvironment.Normalize"/>).
///
/// <code>
///                       local  dev   qa    staging  prod
/// server shell          auto   auto  ask   human    human (read-only)
/// server shell, write   yes    yes   yes   no       no
/// real user data        n/a    n/a   n/a   human    human (break-glass)
/// </code>
///
/// <para>The flows act alone only on <see cref="DebugAccess.Auto"/>, and only when the
/// autonomy gate also automates. Ask and human wait for a person. Prod is never automatic.
/// Local, dev and qa hold no real user data, so a user-data request there is refused.</para>
/// </summary>
public static class AccessTable
{
    /// <summary>Opening a shell on a server (same row as the debug flows).</summary>
    public static DebugAccess Shell(string? environment) => DebugAccessTable.Shell(environment);

    /// <summary>True where a write-mode shell may be offered. Changes on staging and prod
    /// go through the hosting and deployment flows, never a shell.</summary>
    public static bool ShellWriteAllowed(string? environment)
        => DebugEnvironment.Normalize(environment) is DebugEnvironment.Local or DebugEnvironment.Dev or DebugEnvironment.Qa;

    /// <summary>Reading or changing real user data.</summary>
    public static DebugAccess UserData(string? environment)
        => DebugEnvironment.Normalize(environment) is DebugEnvironment.Staging or DebugEnvironment.Prod
            ? DebugAccess.Human
            : DebugAccess.Never;

    /// <summary>True when the approver must be someone other than the requester (prod
    /// user data, when the org has more than one person).</summary>
    public static bool NeedsSecondPerson(string? environment, int memberCount)
        => DebugEnvironment.Normalize(environment) == DebugEnvironment.Prod && memberCount > 1;
}

/// <summary>
/// The pure rules of the <c>server-access</c> and <c>user-data-access</c> workflows: request
/// checks, the routes, the agent-run plans, the report parser and the issues they file. No
/// I/O.
///
/// <para>The flows fix the steps, roles, gates and outcomes. The agent picks the tools (the
/// project's broker, bastion, session manager or database client), the scope and the
/// duration. Tamma never holds the keys: the session runs in the customer's runner with the
/// credentials the project already set up there. A project without a basic practice (an
/// access path without long-lived keys, audit logging, least-privilege accounts, backups
/// before a write) gets a finding, never a workaround.</para>
/// </summary>
public static class AccessFlows
{
    /// <summary>The runner task of both flows: no stored git token, no commit, no push.</summary>
    public const string RunnerTask = DebugFlows.InvestigateTask;

    /// <summary>The label of every finding and alert these flows file.</summary>
    public const string FindingLabel = "tamma:access";

    /// <summary>Notes from the agent that go into outputs and issues are capped.</summary>
    public const int MaxSummaryChars = 4_000;

    /// <summary>The basic practices a session needs. The agent reports the missing ones.</summary>
    public static class Practice
    {
        public const string AccessPath = "access-path";
        public const string AuditLog = "audit-log";
        public const string LeastPrivilege = "least-privilege";
        public const string Backup = "backup";

        public static readonly IReadOnlyList<string> All = new[] { AccessPath, AuditLog, LeastPrivilege, Backup };

        /// <summary>What a person should set up for each missing practice.</summary>
        public static string Describe(string practice) => practice switch
        {
            AccessPath => "a way to reach the target that issues short-lived access (a broker, bastion or session manager), so no long-lived key is handed to an agent",
            AuditLog => "audit logging that records who opened each session and every command or query run",
            LeastPrivilege => "an account scoped to this target with only the rights the task needs (read-only for read-only work)",
            Backup => "a recent, restorable backup of the data before anything writes to it",
            _ => practice,
        };
    }

    /// <summary>Why a request was refused before anyone was asked. Empty when it is valid.</summary>
    public static class Refusal
    {
        public const string MissingField = "missing-field";
        public const string BadMode = "bad-mode";
        public const string BadDuration = "bad-duration";
        public const string UnsafeText = "unsafe-text";
        public const string WriteNotAllowed = "write-not-allowed";
        public const string NoUserDataHere = "no-user-data-here";
    }

    /// <summary>
    /// Checks a server-access request. The agent fills in the host, purpose, mode and
    /// duration it needs; a person approves them where the table says so. Text that looks
    /// like user data or a secret is refused: it would land in the approval comment.
    /// </summary>
    public static string CheckServerRequest(string? environment, string? host, string? purpose, string? mode, int durationMinutes)
    {
        if (string.IsNullOrWhiteSpace(host) || string.IsNullOrWhiteSpace(purpose)) return Refusal.MissingField;
        var m = AccessMode.Normalize(mode);
        if (m is null) return Refusal.BadMode;
        if (durationMinutes <= 0) return Refusal.BadDuration;
        if (!RedactionCheck.IsClean(host) || !RedactionCheck.IsClean(purpose)) return Refusal.UnsafeText;
        if (m == AccessMode.Write && !AccessTable.ShellWriteAllowed(environment)) return Refusal.WriteNotAllowed;
        return "";
    }

    /// <summary>Checks a user-data request (reason, scope, mode, duration). Local, dev and qa
    /// hold no real user data, so a request there is refused.</summary>
    public static string CheckUserDataRequest(string? environment, string? reason, string? scope, string? mode, int durationMinutes)
    {
        if (AccessTable.UserData(environment) == DebugAccess.Never) return Refusal.NoUserDataHere;
        if (string.IsNullOrWhiteSpace(reason) || string.IsNullOrWhiteSpace(scope)) return Refusal.MissingField;
        if (AccessMode.Normalize(mode) is null) return Refusal.BadMode;
        if (durationMinutes <= 0) return Refusal.BadDuration;
        if (!RedactionCheck.IsClean(reason) || !RedactionCheck.IsClean(scope)) return Refusal.UnsafeText;
        return "";
    }

    /// <summary>True when the server-access flow may open the session without a person: the
    /// table says auto and the autonomy gate automated. Everything else waits for a person.</summary>
    public static bool ServerOpensAlone(string? environment)
        => AccessTable.Shell(environment) == DebugAccess.Auto;

    /// <summary>The approver's decision, checked. Approve only counts when the approver is
    /// known, and, for prod user data in an org of more than one person, the requester is known
    /// and is not the approver. Anything missing fails closed.</summary>
    public static string CheckDecision(string? decision, bool needsSecondPerson, string? requestedBy, string? approverUserId)
    {
        var d = decision?.Trim().ToLowerInvariant();
        if (d != "approve") return Decision.Rejected;
        if (!Guid.TryParse(approverUserId, out var approver) || approver == Guid.Empty) return Decision.UnknownPerson;
        if (!needsSecondPerson) return Decision.Approved;
        if (!Guid.TryParse(requestedBy, out var requester) || requester == Guid.Empty) return Decision.UnknownPerson;
        return requester == approver ? Decision.SelfApproval : Decision.Approved;
    }

    /// <summary>The checked approval decisions.</summary>
    public static class Decision
    {
        public const string Approved = "approved";
        public const string Rejected = "rejected";
        public const string SelfApproval = "self-approval";
        public const string UnknownPerson = "unknown-person";
    }

    /// <summary>The comment posted on the issue so a person can approve. It names the request
    /// and how to answer; it holds no user data (the request text was checked).</summary>
    public static string ApprovalComment(string kind, string requestId, string environment, string target, string mode,
        int durationMinutes, string reason, bool needsSecondPerson)
    {
        var env = DebugEnvironment.Normalize(environment);
        var who = needsSecondPerson
            ? "A tenant owner or admin other than the person who asked for this task must approve."
            : "A tenant owner or admin must approve.";
        return
            $"**Tamma asks for {kind} access** ({mode}, {env}).\n\n" +
            $"- Target: {target}\n" +
            $"- For: {durationMinutes} minutes\n" +
            $"- Why: {reason}\n" +
            $"- Request: `{requestId}`\n\n" +
            $"{who} Answer with `POST /api/access/requests/{requestId}/decision` and the body " +
            "`{\"decision\": \"approve\"}` or `{\"decision\": \"reject\"}`. Nothing runs until then.";
    }

    /// <summary>The plan of the server session run (devops / access-server).</summary>
    public static string ServerPlanJson(string? environment, string host, string purpose, string mode, int durationMinutes)
        => new JsonObject
        {
            ["kind"] = "server-access",
            ["environment"] = DebugEnvironment.Normalize(environment),
            ["host"] = host,
            ["purpose"] = DebugFlows.Cap(purpose, 4_000),
            ["mode"] = mode,
            ["durationMinutes"] = durationMinutes,
            ["instructions"] =
                $"Open a session on the host above through the access path this project already uses, for at most {durationMinutes} " +
                "minutes, and do the purpose above. Before opening, check that the project has: an access path that issues " +
                "short-lived access (no long-lived key handed to you), audit logging of the session, and an account scoped to " +
                "this host with the least rights needed. If any is missing, do not open a session; report it. " +
                (mode == AccessMode.ReadOnly
                    ? "This is read-only: run only commands that change nothing. "
                    : "Write mode: change only what the purpose needs. ") +
                "Take credentials only from the runner's configured secrets; never print, copy or store a key, token or password. " +
                "Keep command output on the server side and never copy user data or secrets into the report. Close the session " +
                "when done. Write .tamma/report.json as {\"session\":\"opened|not-opened\",\"closed\":true|false,\"mode\":\"read-only|write\"," +
                "\"commands\":0,\"failedCommands\":0,\"missing\":[\"access-path|audit-log|least-privilege\"],\"summary\":\"what you found, without user data or secrets\"}.",
        }.ToJsonString();

    /// <summary>The plan of the user-data session run (developer / access-user-data).</summary>
    public static string UserDataPlanJson(string? environment, string reason, string scope, string mode, int durationMinutes)
        => new JsonObject
        {
            ["kind"] = "user-data-access",
            ["environment"] = DebugEnvironment.Normalize(environment),
            ["reason"] = DebugFlows.Cap(reason, 4_000),
            ["scope"] = DebugFlows.Cap(scope, 4_000),
            ["mode"] = mode,
            ["durationMinutes"] = durationMinutes,
            ["instructions"] =
                $"Get scoped, short-lived access to the data in the scope above through the access path this project already uses, " +
                $"for at most {durationMinutes} minutes, and do only what the reason needs. Before opening, check that the project " +
                "has: an access path that issues short-lived, scoped access (no long-lived key handed to you), audit logging of " +
                "every query, and an account limited to the scope" +
                (mode == AccessMode.Write ? ", and a recent restorable backup of the data you will change" : "") +
                ". If any is missing, do not open access; report it. " +
                (mode == AccessMode.ReadOnly
                    ? "This is read-only: run only queries that change nothing. "
                    : "Write mode: change only rows inside the scope. ") +
                "Stay inside the scope. Take credentials only from the runner's configured secrets; never print, copy or store a " +
                "key, token or password. Never copy rows, values or any user data into the report, the repository or the logs: " +
                "report counts only. Revoke the access when done. Write .tamma/report.json as {\"session\":\"opened|not-opened\"," +
                "\"closed\":true|false,\"mode\":\"read-only|write\",\"queries\":0,\"rows\":0,\"missing\":[\"access-path|audit-log|least-privilege|backup\"]," +
                "\"summary\":\"the outcome, without user data\"}.",
        }.ToJsonString();

    /// <summary>The session report, or null when missing or unreadable.</summary>
    public static AccessReport? ParseReport(string? reportJson)
    {
        if (string.IsNullOrWhiteSpace(reportJson)) return null;
        JsonObject? o;
        try
        {
            o = JsonNode.Parse(reportJson) as JsonObject;
        }
        catch (JsonException)
        {
            return null;
        }
        if (o is null) return null;

        var session = Str(o, "session")?.Trim().ToLowerInvariant();
        if (session is not ("opened" or "not-opened")) return null;
        var opened = session == "opened";
        if (opened && !TryBool(o, "closed", out _)) return null;
        TryBool(o, "closed", out var closed);

        var missing = new List<string>();
        if (o.TryGetPropertyValue("missing", out var m) && m is JsonArray arr)
            foreach (var item in arr)
                if (item is JsonValue v && v.TryGetValue<string>(out var s)
                    && Practice.All.Contains(s.Trim().ToLowerInvariant()) && !missing.Contains(s.Trim().ToLowerInvariant()))
                    missing.Add(s.Trim().ToLowerInvariant());

        return new AccessReport(
            opened,
            !opened || closed,
            AccessMode.Normalize(Str(o, "mode")) ?? "unknown",
            Int(o, "commands") + Int(o, "queries"),
            Int(o, "failedCommands"),
            Int(o, "rows"),
            missing,
            Str(o, "summary") ?? "");
    }

    /// <summary>
    /// What happens after the session run.
    /// <list type="bullet">
    ///   <item>no usable report → <see cref="Step.Unknown"/>: a person checks the access is closed</item>
    ///   <item>not opened because a basic practice is missing → <see cref="Step.Blocked"/>: a finding</item>
    ///   <item>not opened for no stated reason → <see cref="Step.Failed"/></item>
    ///   <item>opened but not closed → <see cref="Step.CloseFailed"/>: a person closes it</item>
    ///   <item>write used on a read-only grant → <see cref="Step.OutOfScope"/>: a person checks it</item>
    ///   <item>otherwise → <see cref="Step.Done"/></item>
    /// </list>
    /// </summary>
    public static string AfterSession(AccessReport? report, string approvedMode)
    {
        if (report is null) return Step.Unknown;
        if (!report.Opened) return report.Missing.Count > 0 ? Step.Blocked : Step.Failed;
        if (!report.Closed) return Step.CloseFailed;
        if (approvedMode == AccessMode.ReadOnly && report.Mode != AccessMode.ReadOnly) return Step.OutOfScope;
        return Step.Done;
    }

    /// <summary>The agent's summary when it looks clean, capped; else empty.</summary>
    public static string SafeSummary(string? summary) => DebugFlows.Cap(RedactionCheck.CleanOrEmpty(summary), MaxSummaryChars);

    /// <summary>The finding filed when a project lacks a basic practice the access needs.</summary>
    public static string MissingPracticeFindingJson(string kind, string? environment, string target, IReadOnlyList<string> missing, int issueNumber)
    {
        var env = DebugEnvironment.Normalize(environment);
        var list = string.Join("\n", missing.Select(p => $"- {p}: {Practice.Describe(p)}"));
        return Draft(
            $"Access: {env} {kind} access is missing basic practices",
            (issueNumber > 0 ? $"While working on #{issueNumber}, " : "") +
            $"Tamma needed {kind} access to {target} in {env} and did not open it, because the project lacks:\n\n{list}\n\n" +
            "Tamma does not work around a missing practice. Set these up, then ask again.");
    }

    /// <summary>The alert filed when Tamma cannot confirm the access is closed.</summary>
    public static string AlertIssueJson(string kind, string? environment, string target, string requestId, string step, int issueNumber)
    {
        var env = DebugEnvironment.Normalize(environment);
        var what = step switch
        {
            Step.CloseFailed => "the session was not closed",
            Step.OutOfScope => "the run reported write access on a read-only grant",
            _ => "the run ended without a readable report, so Tamma cannot tell whether access is still open",
        };
        return Draft(
            $"Access: check and close {kind} access in {env} (request {requestId})",
            (issueNumber > 0 ? $"While working on #{issueNumber}, " : "") +
            $"{what} (request `{requestId}`).\n\n" +
            "Check the project's access log for this request, revoke any session or account that is still open, " +
            "and review what ran. Tamma has stopped this task.");
    }

    private static string Draft(string title, string body)
        => JsonSerializer.Serialize(new[] { new { title, body, labels = new[] { FindingLabel } } });

    private static string? Str(JsonObject o, string key)
        => o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<string>(out var s) ? s : null;

    private static int Int(JsonObject o, string key)
        => o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue<int>(out var n) && n > 0 ? n : 0;

    private static bool TryBool(JsonObject o, string key, out bool value)
    {
        value = false;
        return o.TryGetPropertyValue(key, out var v) && v is JsonValue jv && jv.TryGetValue(out value);
    }

    /// <summary>What can happen after the session run.</summary>
    public static class Step
    {
        public const string Done = "Done";
        public const string Blocked = "Blocked";
        public const string CloseFailed = "CloseFailed";
        public const string OutOfScope = "OutOfScope";
        public const string Unknown = "Unknown";
        public const string Failed = "Failed";
    }

    /// <summary>The <c>status</c> output of both flows.</summary>
    public static class Status
    {
        public const string Done = "done";
        public const string Refused = "refused";
        public const string Rejected = "rejected";
        public const string NeedsHuman = "needs-human";
        public const string Failed = "failed";
    }
}

/// <summary>What the session run reported. <see cref="Summary"/> is agent text and is checked
/// before use; it never goes into an event.</summary>
public sealed record AccessReport(
    bool Opened, bool Closed, string Mode, int Commands, int FailedCommands, int Rows,
    IReadOnlyList<string> Missing, string Summary);

/// <summary>The DCB events of the <c>server-access</c> flow. Data carries the environment,
/// mode, duration, outcomes and counts: never commands, output, user data or secrets.</summary>
public static class ServerAccessEvents
{
    public const string Requested = "SHELL.SESSION.REQUESTED";
    public const string Refused = "SHELL.SESSION.REFUSED";
    public const string Approved = "SHELL.SESSION.APPROVED";
    public const string Rejected = "SHELL.SESSION.REJECTED";
    public const string Opened = "SHELL.SESSION.OPENED";
    public const string CommandRun = "SHELL.SESSION.COMMAND_RUN";
    public const string Blocked = "SHELL.SESSION.BLOCKED";
    public const string Closed = "SHELL.SESSION.CLOSED";
    public const string CloseFailed = "SHELL.SESSION.CLOSE_FAILED";
    public const string Failed = "SHELL.SESSION.FAILED";
}

/// <summary>The DCB events of the <c>user-data-access</c> flow. Data carries the environment,
/// mode, duration, outcomes and counts: never the scope, queries, rows or any user data.</summary>
public static class UserDataAccessEvents
{
    public const string Requested = "USER_DATA.ACCESS.REQUESTED";
    public const string Refused = "USER_DATA.ACCESS.REFUSED";
    public const string Approved = "USER_DATA.ACCESS.APPROVED";
    public const string Rejected = "USER_DATA.ACCESS.REJECTED";
    public const string Granted = "USER_DATA.ACCESS.GRANTED";
    public const string QueryRun = "USER_DATA.ACCESS.QUERY_RUN";
    public const string Blocked = "USER_DATA.ACCESS.BLOCKED";
    public const string Closed = "USER_DATA.ACCESS.CLOSED";
    public const string RevokeFailed = "USER_DATA.REVOKE.FAILED";
    public const string Failed = "USER_DATA.ACCESS.FAILED";
}

/// <summary>Events both access flows emit.</summary>
public static class AccessEvents
{
    public const string FindingFiled = "ACCESS.FINDING.FILED";
    public const string FindingFailed = "ACCESS.FINDING.FAILED";

    /// <summary>True for an event that records a failure or a refusal.</summary>
    public static bool IsFailure(string? type)
        => type is ServerAccessEvents.Refused or ServerAccessEvents.Rejected or ServerAccessEvents.Blocked
            or ServerAccessEvents.CloseFailed or ServerAccessEvents.Failed
            or UserDataAccessEvents.Refused or UserDataAccessEvents.Rejected or UserDataAccessEvents.Blocked
            or UserDataAccessEvents.RevokeFailed or UserDataAccessEvents.Failed
            or FindingFailed;
}
