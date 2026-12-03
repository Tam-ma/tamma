namespace Tamma.Core.Debugging;

/// <summary>The five environments a bug can live in. Anything else counts as prod.</summary>
public static class DebugEnvironment
{
    public const string Local = "local";
    public const string Dev = "dev";
    public const string Qa = "qa";
    public const string Staging = "staging";
    public const string Prod = "prod";

    /// <summary>The environment's canonical name. An empty, missing or unknown label is prod.</summary>
    public static string Normalize(string? environment)
        => (environment?.Trim().ToLowerInvariant()) switch
        {
            Local => Local,
            Dev => Dev,
            Qa => Qa,
            Staging => Staging,
            _ => Prod,
        };
}

/// <summary>Who may do something in an environment: the agent alone, the agent after a
/// person agrees, a person only, or nobody.</summary>
public enum DebugAccess
{
    Auto,
    Ask,
    Human,
    Never,
}

/// <summary>
/// The rows of the shared environment access table that the debug flows use. Pure.
///
/// <code>
///                       local  dev   qa    staging  prod
/// logs/metrics/traces   auto   auto  auto  auto     auto (redacted)
/// attach debugger       auto   auto  ask   human    never
/// server shell          auto   auto  ask   human    human (read-only; the debug flows never use it)
/// </code>
///
/// <para>The debug flows act only on <see cref="DebugAccess.Auto"/>. Anything else is not
/// done and the flow works from logs only (fail closed). Prod is debugged from telemetry
/// and then reproduced locally without prod data.</para>
/// </summary>
public static class DebugAccessTable
{
    /// <summary>Reading logs, metrics and traces. Always allowed; prod is redacted at the source.</summary>
    public static DebugAccess Telemetry(string? environment) => DebugAccess.Auto;

    /// <summary>Attaching a debugger to a running process.</summary>
    public static DebugAccess Attach(string? environment)
        => DebugEnvironment.Normalize(environment) switch
        {
            DebugEnvironment.Local or DebugEnvironment.Dev => DebugAccess.Auto,
            DebugEnvironment.Qa => DebugAccess.Ask,
            DebugEnvironment.Staging => DebugAccess.Human,
            _ => DebugAccess.Never,
        };

    /// <summary>Opening a shell on a server.</summary>
    public static DebugAccess Shell(string? environment)
        => DebugEnvironment.Normalize(environment) switch
        {
            DebugEnvironment.Local or DebugEnvironment.Dev => DebugAccess.Auto,
            DebugEnvironment.Qa => DebugAccess.Ask,
            _ => DebugAccess.Human,
        };

    /// <summary>The wire form of an access level (auto, ask, human, never).</summary>
    public static string ToWire(this DebugAccess access) => access switch
    {
        DebugAccess.Auto => "auto",
        DebugAccess.Ask => "ask",
        DebugAccess.Human => "human",
        _ => "never",
    };
}
