using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Services.Actions.ShellReader;

/// <summary>
/// Puts the shell reader's reading of a command into the gate's decision for that shell call.
/// A reading only raises the call (my call, for this first version):
/// <list type="bullet">
///   <item><description>an ordinary command (<c>shell.run</c>) read at or below the shell's own
///   level for the tenant stays the shell call, decided as before the reader;</description></item>
///   <item><description>anything else (a reading above the shell's level, a reader that failed,
///   or one of the reader's own actions: <c>shell.opaque</c>, <c>shell.invalid</c>,
///   <c>shell.oversize</c>, <c>fs.read.outside</c>, <c>secret.read</c>) is graded as that effect
///   (<see cref="EffectFor"/>) at the highest of the shell's level, the effect's level for the
///   tenant and the reading's level. As an effect, a person's yes covers one call (a single-use
///   grant), and no grant or remembered answer for the shell covers it.</description></item>
/// </list>
/// Desktop's 101 is <see cref="AutonomyDial.AlwaysHuman"/>: no dial allows it. A refusal by
/// policy (turned off, limited to roles, an unreadable policy) stands as it is. Break-glass does
/// not skip the reading: the decision keeps its break-glass state and is graded the same way.
/// </summary>
public static class ShellReadingGate
{
    /// <summary>The gate reasons of a dial decision, the only refusals a reading grades again.</summary>
    private static readonly HashSet<string> DialReasons = new(StringComparer.Ordinal)
    {
        AutonomyGateEvaluator.ReasonAutomated,
        AutonomyGateEvaluator.ReasonBelowMinAutonomy,
        AutonomyGateEvaluator.ReasonAlwaysHuman,
        AutonomyGateEvaluator.ReasonBreakGlassBypass,
    };

    /// <summary>
    /// The SaaS action a reading's action id is graded as: the four the reader adds
    /// (<c>shell.opaque</c>, <c>shell.invalid</c>, <c>shell.oversize</c>, <c>fs.read.outside</c>), a
    /// secret read as <c>secret.read</c>, the reader's <c>unknown</c> as <c>shell.opaque</c>, and any
    /// other id as <c>shell.run</c> (Desktop's id is recorded beside it).
    /// </summary>
    public static ExternalEffect EffectFor(string readerActionId) => readerActionId switch
    {
        "shell.opaque" or "unknown" or "tool:unknown" => ExternalEffect.ShellOpaque,
        "shell.invalid" => ExternalEffect.ShellInvalid,
        "shell.oversize" => ExternalEffect.ShellOversize,
        "fs.read.outside" => ExternalEffect.FsReadOutside,
        "fs.read.secrets" => ExternalEffect.SecretRead,
        _ => ExternalEffect.ShellRun,
    };

    /// <summary>The reading's level on the SaaS dial: 101 and above is always a person.</summary>
    public static int LevelOf(ShellReading reading) =>
        reading.Level >= ShellReading.AlwaysAsk ? AutonomyDial.AlwaysHuman : Math.Max(AutonomyDial.Min, reading.Level);

    public static ToolLoopGateDecision Apply(IToolLoopAutonomyGate gate, ToolLoopGateDecision shell, ShellReading reading, int dial)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(shell);
        ArgumentNullException.ThrowIfNull(reading);
        // A refusal by policy (off, roles, an unreadable policy) is not a dial decision: it stands.
        if (shell.IsDenied && !DialReasons.Contains(shell.Reason)) return shell;

        var readingLevel = LevelOf(reading);
        var shellLevel = shell.MinAutonomy ?? AutonomyDial.Min;
        var effect = EffectFor(reading.ActionId);
        if (!reading.IsFailed && effect == ExternalEffect.ShellRun
            && readingLevel < AutonomyDial.AlwaysHuman && readingLevel <= shellLevel)
            return shell;

        var key = new ActionKey(ActionNamespace.Effect, effect.ToWire());
        var action = gate.EvaluateAction(key, dial);
        if (action.IsDenied && !DialReasons.Contains(action.Reason)) return action;

        var level = Math.Max(Math.Max(action.MinAutonomy ?? AutonomyDial.Min, readingLevel), shellLevel);
        var breakGlass = action.BreakGlass ?? shell.BreakGlass;
        return CatalogDefaultToolLoopAutonomyGate.IsAutomated(level, dial)
            ? new ToolLoopGateDecision(ToolLoopGateOutcome.Allowed, key, level, dial,
                breakGlass is null ? AutonomyGateEvaluator.ReasonAutomated : AutonomyGateEvaluator.ReasonBreakGlassBypass, breakGlass)
            : new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, key, level, dial,
                level == AutonomyDial.AlwaysHuman ? AutonomyGateEvaluator.ReasonAlwaysHuman : AutonomyGateEvaluator.ReasonBelowMinAutonomy,
                breakGlass);
    }
}
