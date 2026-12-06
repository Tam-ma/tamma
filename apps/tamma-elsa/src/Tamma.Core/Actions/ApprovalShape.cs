using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.Core.Actions;

/// <summary>
/// The shape a person's approval answer is remembered under (port of tamma-desktop #581).
/// The key is a versioned hash of a canonical shape that holds no values: the action, the
/// tool and, for a shell command, each piped part's program, subcommand, option names and
/// argument count. So a remembered answer never covers a request with another program,
/// subcommand, option set or argument count.
///
/// <para>Never remembered (each returns the reason): an ask that is not above the dial
/// (always-ask, unknown tool, unreadable policy); an effect rather than a tool action; a
/// tool that writes (its target is a value); a command that reaches a host or URL (the host
/// is a value); inline code for an interpreter; a shell, <c>sudo</c>, <c>cd</c> and the
/// like; an environment-variable prefix; and anything beyond simple pipes (<c>; &amp; &gt;
/// $ `</c>, subshells, newlines).</para>
/// </summary>
public static class ApprovalShape
{
    /// <summary>Bump when the shape changes; old entries then simply stop matching.</summary>
    public const int KeyVersion = 1;

    /// <summary>The shape of one request: a key and a display, or why it cannot be remembered.</summary>
    public sealed record Result(string? Key, string? Display, string? NotRememberableReason)
    {
        public bool IsRememberable => Key is not null;
    }

    private const string ShellAction = "tool:shell_execute";

    // Tool actions that write, or whose effect depends on a value the key leaves out.
    private static readonly HashSet<string> WriteTools = new(StringComparer.Ordinal)
    {
        "tool:file_write", "tool:git_operations.write", "tool:workflow_control",
    };

    private static readonly HashSet<string> NetworkPrograms = new(StringComparer.Ordinal)
    {
        "curl", "wget", "ssh", "scp", "sftp", "rsync", "nc", "ncat", "netcat", "telnet", "ftp",
        "http", "https", "ping", "dig", "nslookup", "host", "gh",
    };

    // program → subcommands that reach the network.
    private static readonly Dictionary<string, HashSet<string>> NetworkSubcommands = new(StringComparer.Ordinal)
    {
        ["git"] = new(StringComparer.Ordinal) { "push", "pull", "fetch", "clone", "remote", "ls-remote", "submodule" },
        ["npm"] = new(StringComparer.Ordinal) { "publish", "login", "adduser", "unpublish", "deprecate" },
        ["pnpm"] = new(StringComparer.Ordinal) { "publish", "login" },
        ["yarn"] = new(StringComparer.Ordinal) { "publish", "login" },
        ["docker"] = new(StringComparer.Ordinal) { "push", "pull", "login" },
        ["podman"] = new(StringComparer.Ordinal) { "push", "pull", "login" },
    };

    private static readonly HashSet<string> ShellOrEscalation = new(StringComparer.Ordinal)
    {
        "sh", "bash", "zsh", "dash", "fish", "ksh", "eval", "exec", "xargs", "env", "sudo", "su",
        "doas", "cd", "pushd", "popd", "source", ".", "nohup", "timeout", "watch",
    };

    private static readonly HashSet<string> Interpreters = new(StringComparer.Ordinal)
    {
        "python", "python3", "node", "ruby", "perl", "php", "deno", "bun", "pwsh", "powershell", "osascript",
    };

    private static readonly HashSet<string> InlineCodeFlags = new(StringComparer.Ordinal)
    {
        "-c", "-e", "-E", "--eval", "-p", "--print", "-r", "-command", "-Command",
    };

    private static readonly Regex SubcommandWord = new("^[a-z][a-z0-9:_-]*$", RegexOptions.Compiled);
    private static readonly Regex CountFlag = new("^-[0-9]+$", RegexOptions.Compiled);
    private static readonly Regex UserAtHost = new(@"^[^\s/@]+@[^\s/@]+", RegexOptions.Compiled);

    /// <summary>The shape of one tool call, or why it can never be remembered.</summary>
    public static Result For(string actionKeyWire, string toolName, string? argumentsJson, string gateReason)
    {
        // Only an ask the dial sends to a person can be answered from memory. Always-ask,
        // unknown tools and an unreadable policy always ask (managed rules win).
        if (gateReason != "below-min-autonomy") return No("not_above_dial");
        if (!actionKeyWire.StartsWith("tool:", StringComparison.Ordinal)) return No("not_a_tool_action");
        if (WriteTools.Contains(actionKeyWire)) return No("write_tool");

        if (actionKeyWire != ShellAction)
        {
            return Yes(new { v = KeyVersion, action = actionKeyWire, tool = toolName }, toolName);
        }

        var command = ReadCommand(argumentsJson);
        if (string.IsNullOrWhiteSpace(command)) return No("no_command");
        return ShellShape(command, actionKeyWire, toolName);
    }

    private static Result ShellShape(string command, string action, string tool)
    {
        if (!TrySplit(command, out var parts)) return No("complex_shell");

        var shapes = new List<object>();
        var display = new List<string>();
        foreach (var tokens in parts)
        {
            if (tokens.Count == 0) return No("complex_shell");
            var program = tokens[0];
            if (program.Contains('=')) return No("env_assignment");
            if (ShellOrEscalation.Contains(program)) return No("shell_or_escalation");
            if (NetworkPrograms.Contains(program)) return No("network");
            if (tokens.Any(IsHostOrUrl)) return No("network");

            string? sub = null;
            var rest = tokens.Skip(1).ToList();
            if (rest.Count > 0 && SubcommandWord.IsMatch(rest[0]))
            {
                sub = rest[0];
                rest.RemoveAt(0);
            }
            if (sub is not null && NetworkSubcommands.TryGetValue(program, out var net) && net.Contains(sub))
            {
                return No("network");
            }

            var options = new SortedSet<string>(StringComparer.Ordinal);
            var positionals = 0;
            foreach (var t in rest)
            {
                if (t.Length > 1 && t[0] == '-')
                {
                    var name = CountFlag.IsMatch(t) ? "-<n>" : t.Split('=', 2)[0];
                    options.Add(name);
                }
                else
                {
                    positionals++;
                }
            }
            if (Interpreters.Contains(program) && options.Overlaps(InlineCodeFlags)) return No("inline_code");

            shapes.Add(new { p = program, s = sub, o = options.ToArray(), n = positionals });
            var line = new StringBuilder(program);
            if (sub is not null) line.Append(' ').Append(sub);
            foreach (var o in options) line.Append(' ').Append(o);
            if (positionals > 0) line.Append(" <").Append(positionals).Append(positionals == 1 ? " arg>" : " args>");
            display.Add(line.ToString());
        }

        return Yes(new { v = KeyVersion, action, tool, parts = shapes }, string.Join(" · ", display));
    }

    /// <summary>
    /// Split on single pipes into parts of words, honouring single and double quotes. False for
    /// anything beyond simple pipes: <c>; &amp; &lt; &gt; $ ` ( ) { } \</c>, <c>||</c> and newlines.
    /// </summary>
    private static bool TrySplit(string command, out List<List<string>> parts)
    {
        parts = new List<List<string>> { new() };
        var word = new StringBuilder();
        var inWord = false;
        char quote = '\0';
        for (var i = 0; i < command.Length; i++)
        {
            var c = command[i];
            if (quote != '\0')
            {
                if (c == quote) { quote = '\0'; continue; }
                if (c is '\n' or '\r' || (quote == '"' && c is '$' or '`' or '\\')) return false;
                word.Append(c);
                continue;
            }
            switch (c)
            {
                case '\'' or '"':
                    quote = c; inWord = true; break;
                case ' ' or '\t':
                    if (inWord) { parts[^1].Add(word.ToString()); word.Clear(); inWord = false; }
                    break;
                case '|':
                    if (i + 1 < command.Length && command[i + 1] == '|') return false;
                    if (inWord) { parts[^1].Add(word.ToString()); word.Clear(); inWord = false; }
                    parts.Add(new List<string>());
                    break;
                case ';' or '&' or '<' or '>' or '$' or '`' or '(' or ')' or '{' or '}' or '\\' or '\n' or '\r':
                    return false;
                default:
                    word.Append(c); inWord = true; break;
            }
        }
        if (quote != '\0') return false;
        if (inWord) parts[^1].Add(word.ToString());
        return true;
    }

    private static bool IsHostOrUrl(string token)
        => token.Contains("://", StringComparison.Ordinal) || UserAtHost.IsMatch(token);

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

    private static Result No(string reason) => new(null, null, reason);

    private static Result Yes(object canonical, string display)
    {
        var json = JsonSerializer.Serialize(canonical);
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(json))).ToLowerInvariant();
        return new Result($"v{KeyVersion}:{hash}", display.Length <= 500 ? display : display[..500], null);
    }
}
