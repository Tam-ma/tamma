using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.Api.Services.Agents;

/// <summary>
/// One approval request from the tool loop: what was asked, by which step and role, and why
/// the autonomy gate did not allow it (ported from Tamma Desktop's approval record,
/// tamma-desktop #552). The command is shown with secrets hidden by their shape, because a
/// password typed into a command is not a value the redactor can know in advance
/// (tamma-desktop #577).
/// </summary>
/// <param name="ActionKey">The gated action, e.g. <c>tool:shell_execute</c>.</param>
/// <param name="CorrelationId">The run (workflow instance) the ask belongs to.</param>
/// <param name="Dial">The autonomy level the run had when it asked.</param>
/// <param name="MinAutonomy">The level the action needs (101 = always a person).</param>
/// <param name="GateReason">Why the gate said no (<c>always-human</c>, <c>below-min-autonomy</c>, …).</param>
/// <param name="ToolName">The tool the model called.</param>
/// <param name="Shown">The command or tool, secrets hidden.</param>
/// <param name="Role">The role of the agent that asked, when known.</param>
/// <param name="Turn">The tool-loop turn (1-based).</param>
public sealed record ToolApprovalAsk(
    string ActionKey,
    string CorrelationId,
    int Dial,
    int? MinAutonomy,
    string GateReason,
    string ToolName,
    string Shown,
    string? Role,
    int Turn)
{
    /// <summary>The shape a person can remember an answer under (<see cref="Tamma.Core.Actions.ApprovalShape"/>), when it has one.</summary>
    public string? ShapeKey { get; init; }

    /// <summary>The shape as a person reads it.</summary>
    public string? ShapeDisplay { get; init; }

    /// <summary>The longest shown command kept on the record.</summary>
    public const int MaxShownLength = 500;

    /// <summary>The authorization row's reason column holds at most this many characters.</summary>
    public const int MaxReasonLength = 1000;

    /// <summary>
    /// A longer command is not shown at all. Secrets are hidden before the command is cut, so
    /// the cut can never split a secret, and a bounded input keeps the regex work bounded.
    /// </summary>
    public const int MaxCommandLength = 8000;

    /// <summary>Who answers this ask and by which rule (see <see cref="Route"/>).</summary>
    public ApprovalRouting Routing => Route(GateReason);

    /// <summary>
    /// Who answers a tool-loop ask, decided by rule with no model call (port of
    /// tamma-desktop #578; the SaaS shape is the parent Orchestrator's call, 2026-12-06, not
    /// an owner decision). Every reason the SaaS gate denies for goes to a person: the level
    /// is above the dial, the action always needs a person, the tool maps to no action, or
    /// the policy could not be read. Desktop's Orchestrator answers only below-dial asks a
    /// guard blocked (a read-only step writing files); SaaS has no such class yet, so no
    /// ask goes to the Orchestrator Agent's model.
    /// </summary>
    public static ApprovalRouting Route(string gateReason) => gateReason switch
    {
        Tamma.Core.Actions.AutonomyGateEvaluator.ReasonBelowMinAutonomy => new(ApprovalRouting.Person, "above_dial"),
        Tamma.Core.Actions.AutonomyGateEvaluator.ReasonAlwaysHuman => new(ApprovalRouting.Person, "always_ask"),
        CatalogDefaultToolLoopAutonomyGate.ReasonUnknownTool => new(ApprovalRouting.Person, "unknown_tool"),
        Tamma.Core.Actions.AutonomyGateEvaluator.ReasonPolicySnapshotUnavailable
            => new(ApprovalRouting.Person, "policy_unavailable"),
        // Would be allowed, but the tenant's records cannot be saved (Desktop #860).
        RunnerChannel.RunnerToolApprovalHandler.StorageTroubleReason => new(ApprovalRouting.Person, "storage_trouble"),
        // A denial reason with no rule is a defect (every denial maps to a rule); it still
        // goes to a person, never to automation, and the rule name says it is unmapped.
        _ => new(ApprovalRouting.Person, "unmapped"),
    };

    /// <summary>The reason stored on the authorization row: one plain line a person can act on.</summary>
    public string Reason
    {
        get
        {
            var needs = MinAutonomy is int m
                ? m > Tamma.Core.Documents.Policy.AutonomyDial.Max
                    ? "always needs a person"
                    : string.Create(CultureInfo.InvariantCulture, $"needs {m}")
                : "has no level";
            var who = string.IsNullOrWhiteSpace(Role) ? "the agent" : Role;
            var line = string.Create(CultureInfo.InvariantCulture,
                $"{GateReason}: {who} asked to run {ToolName} at turn {Turn}; {ActionKey} {needs}, the dial is {Dial}. Command: {Shown}");
            return line.Length <= MaxReasonLength ? line : line[..(MaxReasonLength - 1)] + "…";
        }
    }

    // ── Secrets by shape. Each keeps the flag or name and hides the value. Hiding too much
    //    is safe; hiding too little is not, so the shapes are broad on purpose.
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(200);

    /// <summary>A secret-sounding word inside a flag, variable or key name.</summary>
    private const string SecretWord =
        "(?:password|passwd|passphrase|pass|pwd|secret|token|api[_-]?key|apikey|private[_-]?key|access[_-]?key|auth|cookie|session|credential|bearer)";

    /// <summary>A value: a quoted string or a run of non-space characters.</summary>
    private const string Value = @"(?:'[^'\n]*'|""[^""\n]*""|[^\s;]+)";

    // A heredoc body, whatever its delimiter (<<EOF, <<-EOF, <<'END-DATA', <<"X", <<\EOF).
    private static readonly Regex Heredoc = new(
        @"<<-?[ \t]*(?:\\|(?<q>['""]))?(?<d>[^\s'""<>|;&()]+)\k<q>?[^\n]*\n.*?(?:\n[ \t]*\k<d>[ \t]*(?=\n|$)|$)",
        RegexOptions.Compiled | RegexOptions.Singleline, Budget);
    private static readonly Regex PrivateKey = new(
        @"-----BEGIN[A-Z ]*PRIVATE KEY-----.*?(?:-----END[A-Z ]*PRIVATE KEY-----|$)",
        RegexOptions.Compiled | RegexOptions.Singleline, Budget);

    // Whatever is piped into a command that reads a password from stdin.
    private static readonly Regex PipedPassword = new(
        @"(?<head>\b(?:echo|printf)\s+(?:-[a-zA-Z]+\s+)*)" + Value
        + @"(?<tail>\s*\|\s*(?:sudo\b[^|\n]*\s-S\b|[^|\n]*--password-stdin|chpasswd|passwd))",
        RegexOptions.Compiled, Budget);

    // URL credentials: scheme://user:pw@ and scheme://:pw@ (the password may hold '@').
    private static readonly Regex UrlCredentials = new(
        @"(?<head>[a-z][a-z0-9+.-]*://[^\s:/@'""]*:)[^\s'""]*@",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);

    // -u user:pw, -uuser:pw, --user=user:pw, quoted or not (also hides -u 1000:1000; harmless).
    private static readonly Regex UserFlag = new(
        @"(?<flag>(?:^|\s)(?:-u|--user)(?:\s+|=)?)(?<q>['""]?)(?<user>[^\s:'""]*):[^\s'""]+\k<q>",
        RegexOptions.Compiled, Budget);

    // -p value and -pvalue for any program (passwords for mysql, docker, sshpass…).
    private static readonly Regex ShortPasswordFlag = new(
        @"(?<flag>(?:^|\s)-p)(?:\s+(?!-)|(?=[^\s-]))" + Value,
        RegexOptions.Compiled, Budget);

    // --password x, --db-password=x, --client-secret x, --token=x …
    private static readonly Regex SecretFlag = new(
        @"(?<flag>--[A-Za-z0-9_-]*" + SecretWord + @"[A-Za-z0-9_-]*(?:\s+(?!-)|=))" + Value,
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);

    // NAME=value and name: value where the name holds a secret word (PGPASSWORD=, api_key: …).
    private static readonly Regex SecretAssignment = new(
        @"(?<name>[A-Za-z0-9_.-]*" + SecretWord + @"[A-Za-z0-9_.-]*\s*[=:]\s*)" + Value,
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);

    // A secret-named key given as the next word: `_authToken x`, `aws_secret_access_key x`.
    private static readonly Regex SecretKeyThenValue = new(
        @"(?<name>(?:^|[\s/:])[A-Za-z0-9_.-]*" + SecretWord + @"[A-Za-z0-9_.-]*\s+)(?![-|;&])" + Value,
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);

    // Headers that carry credentials: Authorization, Cookie, X-…-Token/Key/Auth.
    private static readonly Regex SecretHeader = new(
        @"(?<head>\b(?:Proxy-)?Authorization:|\b(?:Set-)?Cookie:|\bX-[A-Za-z0-9-]*(?:Token|Key|Auth|Secret)[A-Za-z0-9-]*:)[^'""\n]*",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);

    // `vault login <token>` style logins.
    private static readonly Regex LoginToken = new(
        @"(?<head>\b(?:vault|bao)\s+login\s+)(?!-)" + Value,
        RegexOptions.Compiled, Budget);

    // Bare tokens with a known shape (JWT, GitLab, Vault).
    private static readonly Regex BareToken = new(
        @"\b(?:glpat-[A-Za-z0-9\-_]{20,}|eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_\-]+|hv[sbr]\.[A-Za-z0-9_-]{20,})",
        RegexOptions.Compiled, Budget);

    /// <summary>
    /// The command a person sees for a tool call: the shell command with secrets hidden by
    /// their shape and by the platform's credential patterns. A call with no command shows its
    /// target the same way: a web read's URL or query, a skill's name, a subagent's type.
    /// Anything else shows just the tool's name (its arguments are not shown).
    /// </summary>
    public static string ShownCommand(string toolName, string? argumentsJson)
    {
        var command = ReadCommand(argumentsJson);
        if (string.IsNullOrWhiteSpace(command)) return toolName;
        if (command.Length > MaxCommandLength)
        {
            return string.Create(CultureInfo.InvariantCulture,
                $"{toolName} (command not shown: {command.Length} characters)");
        }

        string shown;
        try
        {
            shown = Heredoc.Replace(command, m => m.Value[..(m.Value.IndexOf('\n') + 1)] + "<heredoc body hidden>");
            shown = PrivateKey.Replace(shown, "<private key hidden>");
            shown = PipedPassword.Replace(shown, m => $"{m.Groups["head"].Value}***{m.Groups["tail"].Value}");
            shown = UrlCredentials.Replace(shown, m => $"{m.Groups["head"].Value}***@");
            shown = UserFlag.Replace(shown, m => $"{m.Groups["flag"].Value}{m.Groups["q"].Value}{m.Groups["user"].Value}:***{m.Groups["q"].Value}");
            shown = ShortPasswordFlag.Replace(shown, m => $"{m.Groups["flag"].Value} ***");
            shown = SecretFlag.Replace(shown, m => $"{m.Groups["flag"].Value}***");
            shown = SecretHeader.Replace(shown, m => $"{m.Groups["head"].Value} ***");
            shown = SecretAssignment.Replace(shown, m => $"{m.Groups["name"].Value}***");
            shown = SecretKeyThenValue.Replace(shown, m => $"{m.Groups["name"].Value}***");
            shown = LoginToken.Replace(shown, m => $"{m.Groups["head"].Value}***");
            shown = BareToken.Replace(shown, "***");
            // Then the platform's credential patterns (bearer tokens, key prefixes, URL
            // credentials, key=value). Not ToolOutputHelper's: its connection-string rule
            // hides everything after "Password=" to the end of the line, losing the command.
            shown = Tamma.Core.Redaction.CredentialRedactor.Clean(shown, maxLength: MaxCommandLength);
        }
        catch (RegexMatchTimeoutException)
        {
            return $"{toolName} (command not shown: it could not be checked for secrets in time)";
        }
        return shown.Length <= MaxShownLength ? shown : shown[..MaxShownLength] + "…";
    }

    /// <summary>
    /// What the call targets, as the person sees it: a shell call's command, a web read's
    /// URL or query, a skill's name, a subagent's type. Null when the call has none.
    /// </summary>
    private static readonly string[] TargetFields = ["command", "url", "query", "skill", "subagent_type"];

    private static string? ReadCommand(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            if (doc.RootElement.ValueKind != JsonValueKind.Object) return null;
            foreach (var field in TargetFields)
            {
                if (doc.RootElement.TryGetProperty(field, out var c) && c.ValueKind == JsonValueKind.String)
                    return c.GetString();
            }
            return null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}

/// <summary>Who answers an approval ask (<see cref="To"/>) and the rule that decided it.</summary>
public sealed record ApprovalRouting(string To, string Rule)
{
    /// <summary>A person answers.</summary>
    public const string Person = "person";

    /// <summary>The routing is decided by rules, never by a model.</summary>
    public string DecidedBy => "rules";
}
