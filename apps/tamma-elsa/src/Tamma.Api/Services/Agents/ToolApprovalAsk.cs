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
    /// <summary>The longest shown command kept on the record.</summary>
    public const int MaxShownLength = 500;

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
            return string.Create(CultureInfo.InvariantCulture,
                $"{GateReason}: {who} asked to run {ToolName} at turn {Turn}; {ActionKey} {needs}, the dial is {Dial}. Command: {Shown}");
        }
    }

    // Secrets by shape. Each keeps the flag and hides the value.
    private static readonly TimeSpan Budget = TimeSpan.FromMilliseconds(200);
    private static readonly Regex Heredoc = new(
        @"<<-?\s*(['""]?)(?<d>[A-Za-z_][A-Za-z0-9_]*)\1[^\n]*\n.*?(?:\n[ \t]*\k<d>[ \t]*(?=\n|$)|$)",
        RegexOptions.Compiled | RegexOptions.Singleline, Budget);
    private static readonly Regex UserFlag = new(
        @"(?<flag>(?:^|\s)(?:-u|--user)(?:\s+|=))(?<user>[^\s:'""]+):\S+",
        RegexOptions.Compiled, Budget);
    private static readonly Regex SecretFlag = new(
        @"(?<flag>--(?:password|passwd|pass|token|secret|api-key|apikey|access-token|auth)(?:\s+|=))(?:'[^']*'|""[^""]*""|\S+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);
    private static readonly Regex MysqlPassword = new(
        @"(?<head>\b(?:mysql|mysqldump|mariadb|mysqladmin)\b[^\n|;&]*?\s)-p(?!\s)\S+",
        RegexOptions.Compiled, Budget);
    private static readonly Regex SecretAssignment = new(
        @"(?<name>\b[A-Za-z0-9_]*(?:PASSWORD|PASSWD|PASS|PWD|TOKEN|SECRET|API_KEY|APIKEY|CREDENTIAL)[A-Za-z0-9_]*)=(?:'[^']*'|""[^""]*""|[^\s;'""]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);
    private static readonly Regex AuthHeader = new(
        @"(?<head>Authorization:\s*(?:Bearer|Basic|Token)?\s*)[^'""\s]+",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);
    private static readonly Regex BareToken = new(
        @"\b(?:glpat-[A-Za-z0-9\-_]{20,}|eyJ[A-Za-z0-9_-]{10,}\.eyJ[A-Za-z0-9_-]{10,}\.[A-Za-z0-9_\-]+)",
        RegexOptions.Compiled, Budget);
    private static readonly Regex PrivateKey = new(
        @"-----BEGIN[A-Z ]*PRIVATE KEY-----.*?(?:-----END[A-Z ]*PRIVATE KEY-----|$)",
        RegexOptions.Compiled | RegexOptions.Singleline, Budget);
    private static readonly Regex UrlCredentials = new(
        @"(?<head>[a-z][a-z0-9+.-]*://[^\s:/@]+:)[^\s@/]+@",
        RegexOptions.Compiled | RegexOptions.IgnoreCase, Budget);

    /// <summary>
    /// The command a person sees for a tool call: the shell command with secrets hidden by
    /// their shape and by the platform's credential patterns, or just the tool's name for a
    /// tool with no command (its arguments are not shown).
    /// </summary>
    public static string ShownCommand(string toolName, string? argumentsJson)
    {
        var command = ReadCommand(argumentsJson);
        if (string.IsNullOrWhiteSpace(command)) return toolName;
        string shown;
        try
        {
            shown = Heredoc.Replace(command, m => m.Value[..(m.Value.IndexOf('\n') + 1)] + "<heredoc body hidden>");
            shown = UserFlag.Replace(shown, m => $"{m.Groups["flag"].Value}{m.Groups["user"].Value}:***");
            shown = SecretFlag.Replace(shown, m => $"{m.Groups["flag"].Value}***");
            shown = MysqlPassword.Replace(shown, m => $"{m.Groups["head"].Value}-p***");
            shown = SecretAssignment.Replace(shown, m => $"{m.Groups["name"].Value}=***");
            shown = AuthHeader.Replace(shown, m => $"{m.Groups["head"].Value}***");
            shown = UrlCredentials.Replace(shown, m => $"{m.Groups["head"].Value}***@");
            shown = BareToken.Replace(shown, "***");
            shown = PrivateKey.Replace(shown, "<private key hidden>");
        }
        catch (RegexMatchTimeoutException)
        {
            return $"{toolName} (command hidden: it could not be checked for secrets in time)";
        }
        // Then the platform's credential patterns (bearer tokens, key prefixes, URL
        // credentials, key=value). Not ToolOutputHelper's: its connection-string rule hides
        // everything after "Password=" to the end of the line, which loses the command.
        shown = Tamma.Core.Redaction.CredentialRedactor.Clean(shown, maxLength: 4 * MaxShownLength);
        return shown.Length <= MaxShownLength ? shown : shown[..MaxShownLength] + "…";
    }

    private static string? ReadCommand(string? argumentsJson)
    {
        if (string.IsNullOrWhiteSpace(argumentsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(argumentsJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("command", out var c)
                   && c.ValueKind == JsonValueKind.String
                ? c.GetString()
                : null;
        }
        catch (JsonException)
        {
            return null;
        }
    }
}
