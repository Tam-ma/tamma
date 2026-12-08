namespace Tamma.Api.Services.Agents;

/// <summary>
/// The inline tool loop threw after it ran a tool that may change something (port of
/// tamma-desktop #598). Carries the tools so the run is held, not run again on this or another
/// provider. The message is fixed text: the inner exception may hold provider detail and is only
/// logged server-side.
/// </summary>
public sealed class ToolLoopFailedAfterChangeException : Exception
{
    public ToolLoopFailedAfterChangeException(IReadOnlyList<string> changedTools, Exception inner)
        : base("The tool loop failed after running a tool that may change something.", inner)
    {
        ChangedTools = changedTools;
    }

    public IReadOnlyList<string> ChangedTools { get; }

    /// <summary>Port of tamma-desktop #621 — what the attempt did, so a workspace-only attempt
    /// can be handed over (null when not recorded).</summary>
    public ToolAttempt? Attempt { get; init; }
}
