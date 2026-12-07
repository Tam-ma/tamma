using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Tamma.Api.Services.Actions.ShellReader;

/// <summary>
/// Where the runner's shell command runs, as the runner reports it with a tool approval
/// (<c>context</c>: <c>cwd</c>, <c>run_root</c>, <c>scratch_root</c>, <c>home_dir</c>). The reader
/// runs on the API server and never sees the runner's disk, so these paths are all it knows of
/// the run; a field it does not get is unknown, and the reader then takes the strictest reading.
/// Each is an absolute POSIX path of at most <see cref="MaxPathChars"/> UTF-8 bytes (as the reader counts them) with no
/// control characters; anything else is dropped.
/// </summary>
public sealed record ShellReadContext(string? Cwd, string? RunRoot, string? ScratchRoot, string? HomeDir)
{
    public const int MaxPathChars = 4096;

    public static readonly ShellReadContext None = new(null, null, null, null);

    /// <summary>The context from a tool approval's <c>context</c> object (absent or bad: unknown).</summary>
    public static ShellReadContext From(JsonNode? node)
    {
        if (node is not JsonObject o) return None;
        return new ShellReadContext(Path(o["cwd"]), Path(o["run_root"]), Path(o["scratch_root"]), Path(o["home_dir"]));
    }

    private static string? Path(JsonNode? node)
    {
        if (node is not JsonValue v || !v.TryGetValue<string>(out var s)) return null;
        if (s.Length == 0 || System.Text.Encoding.UTF8.GetByteCount(s) > MaxPathChars || s[0] != '/') return null;
        foreach (var c in s)
            if (char.IsControl(c)) return null;
        return s;
    }
}

/// <summary>
/// One part of a shell command as the reader read it (Desktop's serialized <c>PartDecision</c>):
/// names only, never an argument, path, host or URL.
/// </summary>
public sealed record ShellReadPart(
    string Command, string? Subcommand, string ActionId, int Level, string? Reason, string? RaisedBy, string? OpaqueCause);

/// <summary>
/// The reader's reading of one shell command: the deciding action and its level (0 to 101,
/// where 101 is "always a person"), its parts, and #587's routing kind for an ask
/// (<c>always_ask</c>, <c>unclear</c>, <c>unseeable_value</c>, or none). A reading the reader
/// could not give is <see cref="Failed"/>: <c>shell.opaque</c> at 101 with the failure's code,
/// so a configured reader that fails never lets a call run on its own.
/// </summary>
public sealed record ShellReading(
    string ActionId, int Level, IReadOnlyList<ShellReadPart> Parts, string? RoutingKind, string? Failure)
{
    /// <summary>Desktop's level no dial reaches: a person decides at every dial.</summary>
    public const int AlwaysAsk = 101;

    public const string OpaqueAction = "shell.opaque";

    /// <summary>The routing kinds of #587 an ask can carry.</summary>
    public static readonly IReadOnlySet<string> RoutingKinds =
        new HashSet<string>(StringComparer.Ordinal) { "always_ask", "unclear", "unseeable_value" };

    /// <summary>The closed codes of a part's <c>opaque_cause</c> (Desktop #584).</summary>
    public static readonly IReadOnlySet<string> OpaqueCauses =
        new HashSet<string>(StringComparer.Ordinal) { "unmodeled_shape", "dynamic_evaluation", "unknown_value_picks" };

    /// <summary>The reader could not read the command: fail closed.</summary>
    public static ShellReading Failed(string code) =>
        new(OpaqueAction, AlwaysAsk, Array.Empty<ShellReadPart>(), null, code);

    public bool IsFailed => Failure is not null;

    /// <summary>A name the reader gives (an action id, a reason or a code): short, no spaces.</summary>
    internal static bool IsName(string? s, int max = 100) =>
        s is { Length: > 0 } && s.Length <= max && NamePattern().IsMatch(s);

    /// <summary>A program or subcommand name as written: short, printable, no spaces.</summary>
    internal static bool IsProgram(string? s) =>
        s is { Length: > 0 and <= 200 } && !s.Any(c => char.IsControl(c) || char.IsWhiteSpace(c));

    private static Regex NamePattern() => NameRegex;

    private static readonly Regex NameRegex = new("^[A-Za-z0-9_.:<>-]+$", RegexOptions.Compiled | RegexOptions.CultureInvariant);
}

/// <summary>
/// Desktop's shell command reader (<c>tamma-shell-reader</c>, the same reader in both products),
/// pinned in <c>shell-reader.lock</c>. <see cref="IsConfigured"/> is false while nothing is
/// pinned: a shell call is then graded as one action, as before the reader. Once configured,
/// every failure is a <see cref="ShellReading.Failed"/> reading, never an exception.
/// </summary>
public interface IShellCommandReader
{
    bool IsConfigured { get; }

    /// <summary>
    /// The reading of <paramref name="command"/>. <paramref name="dial"/> is the tenant's dial: the
    /// reader gives the routing kind of an ask at it (Desktop reads it at 100 when none is sent).
    /// </summary>
    Task<ShellReading> ReadAsync(string command, ShellReadContext context, int? dial = null, CancellationToken ct = default);

    /// <summary>#587: the judge's prompt for an unclear command at <paramref name="dial"/>, or why a person decides instead.</summary>
    Task<ShellJudgePrompt> JudgePromptAsync(string command, ShellReadContext context, int dial, CancellationToken ct = default) =>
        Task.FromResult(ShellJudgePrompt.ToAPerson("not_configured"));

    /// <summary>#587: the engine's decision on the model's reply, by the levels of what it names.</summary>
    Task<ShellJudgeVerdict> JudgeReplyAsync(string command, ShellReadContext context, int dial, string reply, CancellationToken ct = default) =>
        Task.FromResult(ShellJudgeVerdict.NotJudged("not_configured"));
}

/// <summary>
/// The reader's answer to <c>judge_prompt</c>: the prompt for the Orchestrator's model, or the
/// code of why the call goes to a person with no model call (<c>unseeable_value</c>,
/// <c>too_large</c>, <c>withheld</c>, <c>not_unclear</c>, …).
/// </summary>
public sealed record ShellJudgePrompt(string? Prompt, string? ToPerson)
{
    public static ShellJudgePrompt ToAPerson(string code) => new(null, code);
}

/// <summary>One action the judged reply named for a numbered part, with its level.</summary>
public sealed record ShellJudgedAction(int Part, string ActionId, int Level);

/// <summary>
/// The reader's answer to <c>judge_reply</c> (Desktop #587): <c>allowed</c> when every action,
/// path and host the model named is within the dial and allowed; otherwise why a person decides
/// (<c>escalated</c>, <c>unmapped</c>, <c>unseeable_value</c>, <c>cannot_map</c>,
/// <c>unreadable</c>). The model's word grants nothing: only the engine's levels do.
/// </summary>
public sealed record ShellJudgeVerdict(string Outcome, string? ActionId, int Level, IReadOnlyList<ShellJudgedAction> Actions)
{
    public const string Allowed = "allowed";

    public static readonly IReadOnlySet<string> Outcomes = new HashSet<string>(StringComparer.Ordinal)
    {
        Allowed, "escalated", "unmapped", "unseeable_value", "cannot_map", "unreadable",
    };

    /// <summary>No verdict: a person decides, for <paramref name="code"/>.</summary>
    public static ShellJudgeVerdict NotJudged(string code) => new(code, null, ShellReading.AlwaysAsk, Array.Empty<ShellJudgedAction>());
}

/// <summary>No reader pinned: nothing is read.</summary>
public sealed class NoShellCommandReader : IShellCommandReader
{
    public static readonly NoShellCommandReader Instance = new();

    public bool IsConfigured => false;

    public Task<ShellReading> ReadAsync(string command, ShellReadContext context, int? dial = null, CancellationToken ct = default) =>
        Task.FromResult(ShellReading.Failed("not_configured"));
}
