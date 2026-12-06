using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Tamma.Core.Actions;

/// <summary>
/// The shape a person's approval answer is remembered under (port of tamma-desktop #581).
/// The key is a versioned hash of a canonical shape: the action, the tool and, for a shell
/// command, each piped part's program, subcommand, option names, argument count and any
/// script or target name. So a remembered answer never covers a request with another
/// program, subcommand, option set, argument count or script.
///
/// <para>Only listed commands are remembered: read-only programs (<c>ls</c>, <c>cat</c>,
/// <c>grep</c>, <c>git status/log/diff</c>, …) and test or build commands (<c>npm test</c>,
/// <c>npm run &lt;script&gt;</c>, <c>dotnet test</c>, <c>make &lt;target&gt;</c>), with the
/// script or target name in the key. Everything else is never remembered (each returns the
/// reason): an ask that is not above the dial (always-ask, unknown tool, unreadable policy);
/// an effect; a tool that writes, and <c>git_operations</c> reads (some write); a program
/// not on the list or named by a path; an option that writes or runs a command
/// (<c>find -exec</c>, <c>sort -o</c>); an option before a subcommand (<c>git -C x</c>); an
/// argument outside the workspace (absolute, <c>~</c>, <c>..</c>, hidden files); an
/// environment-variable prefix; and anything beyond simple pipes.</para>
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
    // git_operations reads are here too: some read-graded calls write a file
    // (log --output), delete refs (branch -D) or reach the network (fetch).
    private static readonly HashSet<string> WriteTools = new(StringComparer.Ordinal)
    {
        "tool:file_write", "tool:git_operations.write", "tool:workflow_control", "tool:git_operations.read",
    };

    /// <summary>How one listed program may be called and still be remembered.</summary>
    private sealed record Rule(
        string[]? BlockedOptions = null,
        int? MaxArgs = null,
        bool ArgsInKey = false,
        bool FirstArgInKey = false);

    private static readonly Rule Any = new();

    // Read-only programs: remembered with no values in the key. An option that writes or
    // runs a command is blocked.
    private static readonly Dictionary<string, Rule> Programs = new(StringComparer.Ordinal)
    {
        ["ls"] = Any, ["cat"] = Any, ["head"] = Any, ["tail"] = Any, ["wc"] = Any, ["nl"] = Any,
        ["grep"] = Any, ["egrep"] = Any, ["fgrep"] = Any,
        ["rg"] = new(BlockedOptions: new[] { "--pre", "--pre-glob" }),
        ["find"] = new(BlockedOptions: new[]
        {
            "-exec", "-execdir", "-ok", "-okdir", "-delete", "-fprint", "-fprint0", "-fprintf", "-fls",
        }),
        ["sort"] = new(BlockedOptions: new[] { "-o", "--output", "--compress-program" }),
        ["uniq"] = new(MaxArgs: 1), // a second argument is the output file
        ["cut"] = Any, ["tr"] = Any, ["diff"] = Any, ["cmp"] = Any, ["comm"] = Any,
        ["basename"] = Any, ["dirname"] = Any, ["realpath"] = Any, ["stat"] = Any, ["du"] = Any,
        ["df"] = Any, ["pwd"] = Any, ["echo"] = Any, ["printf"] = Any, ["which"] = Any,
        ["whoami"] = Any, ["uname"] = Any, ["column"] = Any, ["fold"] = Any, ["rev"] = Any,
        ["seq"] = Any, ["sha256sum"] = Any, ["sha1sum"] = Any, ["md5sum"] = Any, ["shasum"] = Any,
        ["od"] = Any, ["hexdump"] = Any, ["strings"] = Any, ["jq"] = Any, ["true"] = Any, ["false"] = Any,
        ["file"] = new(BlockedOptions: new[] { "-C", "--compile" }),
        ["date"] = new(BlockedOptions: new[] { "-s", "--set" }),
        ["tree"] = new(BlockedOptions: new[] { "-o" }),
        ["pytest"] = Any,
        // A make target is a name, so it is part of the key.
        ["make"] = new(ArgsInKey: true),
    };

    private static readonly string[] GitOutputOptions = { "--output", "--ext-diff" };

    // Programs with subcommands: only these subcommands, and no option before the subcommand.
    private static readonly Dictionary<string, Dictionary<string, Rule>> Subcommands = new(StringComparer.Ordinal)
    {
        ["git"] = new(StringComparer.Ordinal)
        {
            ["status"] = Any,
            ["log"] = new(BlockedOptions: GitOutputOptions),
            ["diff"] = new(BlockedOptions: GitOutputOptions),
            ["show"] = new(BlockedOptions: GitOutputOptions),
            ["shortlog"] = Any, ["describe"] = Any, ["rev-parse"] = Any, ["ls-files"] = Any, ["blame"] = Any,
            // Listing only: a name would create a branch or tag.
            ["branch"] = new(MaxArgs: 0, BlockedOptions: new[]
            {
                "-d", "-D", "-m", "-M", "-c", "-C", "-f", "-u", "--delete", "--move", "--copy", "--force",
                "--set-upstream-to", "--unset-upstream", "--edit-description", "--track", "--create-reflog",
            }),
            ["tag"] = new(MaxArgs: 0, BlockedOptions: new[]
            {
                "-d", "-a", "-s", "-f", "-m", "-F", "-u", "--delete", "--annotate", "--sign", "--force",
                "--message", "--file", "--local-user",
            }),
        },
        ["npm"] = PackageScripts(), ["pnpm"] = PackageScripts(), ["yarn"] = PackageScripts(),
        ["dotnet"] = new(StringComparer.Ordinal) { ["test"] = Any, ["build"] = Any },
        ["cargo"] = new(StringComparer.Ordinal) { ["test"] = Any, ["build"] = Any, ["check"] = Any, ["clippy"] = Any },
        ["go"] = new(StringComparer.Ordinal) { ["test"] = Any, ["build"] = Any, ["vet"] = Any },
    };

    // `npm run build` and `npm run deploy` are different requests: the script name is in the key.
    private static Dictionary<string, Rule> PackageScripts() => new(StringComparer.Ordinal)
    {
        ["test"] = Any, ["ls"] = Any, ["list"] = Any,
        ["run"] = new(FirstArgInKey: true),
    };

    private static readonly Regex CountFlag = new("^-[0-9]+$", RegexOptions.Compiled);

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
            if (program.Contains('/')) return No("program_path");

            var rest = tokens.Skip(1).ToList();
            string? sub = null;
            Rule rule;
            if (Subcommands.TryGetValue(program, out var subs))
            {
                // No option before the subcommand: `git -C x push`, `git -c alias…`, `--no-pager`.
                if (rest.Count == 0 || !subs.TryGetValue(rest[0], out rule!)) return No("not_a_listed_command");
                sub = rest[0];
                rest.RemoveAt(0);
            }
            else if (!Programs.TryGetValue(program, out rule!))
            {
                return No("not_a_listed_command");
            }

            var options = new SortedSet<string>(StringComparer.Ordinal);
            var names = new List<string>();
            var args = 0;
            foreach (var t in rest)
            {
                // `--` and what follows stay keyed by option name (`npm test -- --watch`).
                if (t.Length > 1 && t[0] == '-')
                {
                    var split = t.Split('=', 2);
                    var name = CountFlag.IsMatch(t) ? "-<n>" : split[0];
                    if (rule.BlockedOptions is { } blocked && IsBlocked(name, blocked)) return No("blocked_option");
                    if (split.Length == 2 && LeavesWorkspace(split[1])) return No("outside_workspace");
                    options.Add(name);
                    continue;
                }
                if (LeavesWorkspace(t)) return No("outside_workspace");
                if (rule.ArgsInKey || (rule.FirstArgInKey && args == 0)) names.Add(t);
                args++;
            }
            if (rule.MaxArgs is { } max && args > max) return No("too_many_arguments");

            shapes.Add(new { p = program, s = sub, o = options.ToArray(), n = args, k = names.ToArray() });
            var line = new StringBuilder(program);
            if (sub is not null) line.Append(' ').Append(sub);
            foreach (var k in names) line.Append(' ').Append(k);
            foreach (var o in options) line.Append(' ').Append(o);
            var unnamed = args - names.Count;
            if (unnamed > 0) line.Append(" <").Append(unnamed).Append(unnamed == 1 ? " arg>" : " args>");
            display.Add(line.ToString());
        }

        return Yes(new { v = KeyVersion, action, tool, parts = shapes }, string.Join(" · ", display));
    }

    /// <summary>A blocked one-letter option is also blocked inside a cluster of short flags or
    /// glued to its value (<c>sort -no out</c>, <c>sort -oout</c>, <c>git branch -rD x</c>).</summary>
    private static bool IsBlocked(string option, string[] blocked)
    {
        var cluster = option.Length > 1 && option[0] == '-' && option[1] != '-' ? option[1..] : null;
        foreach (var b in blocked)
        {
            if (option == b) return true;
            if (cluster is not null && b.Length == 2 && b[0] == '-' && cluster.Contains(b[1])) return true;
        }
        return false;
    }

    /// <summary>An absolute path, a home path, a parent step or a hidden file or folder
    /// (<c>.env</c>, <c>.ssh</c>, <c>.git</c>) — anything a workspace read should not reach.</summary>
    private static bool LeavesWorkspace(string value)
    {
        if (value.Length == 0) return false;
        if (value[0] is '/' or '~') return true;
        foreach (var segment in value.Split('/'))
        {
            if (segment == "..") return true;
            // `...` is a package pattern (`go test ./...`), not a hidden name.
            if (segment.Length > 1 && segment[0] == '.' && segment != "...") return true;
        }
        return false;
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
