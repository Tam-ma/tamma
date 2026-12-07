using Tamma.Api.Services.Agents;
using Tamma.Core.Actions;
using Tamma.Core.Documents.Policy;

namespace Tamma.Api.Services.Actions.ShellReader;

/// <summary>
/// Puts the shell reader's reading of a command into the gate's decision for that shell call.
/// A reading only raises the call (my call, for this first version): at or below the shell's own
/// level for the tenant, the decision stands as before the reader. Above it, the call is graded
/// as the reading's action (<see cref="EffectFor"/>) at the higher of that action's level for the
/// tenant and the reading's level, so a tenant setting can raise it further but never lower it
/// under the reading. Desktop's 101 is <see cref="AutonomyDial.AlwaysHuman"/>: no dial allows it.
/// A raised call is an effect, so a person's yes covers one call (a single-use grant) and is never
/// remembered.
/// </summary>
public static class ShellReadingGate
{
    /// <summary>The gate reasons of an ordinary dial decision, the only ones a reading changes.</summary>
    private static readonly HashSet<string> DialReasons = new(StringComparer.Ordinal)
    {
        AutonomyGateEvaluator.ReasonAutomated,
        AutonomyGateEvaluator.ReasonBelowMinAutonomy,
        AutonomyGateEvaluator.ReasonAlwaysHuman,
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
        // A policy refusal, an unreadable policy or a break-glass decision is not a dial
        // decision: the reading never turns it into anything else.
        if (!DialReasons.Contains(shell.Reason) || shell.IsBreakGlassBypass) return shell;

        var readingLevel = LevelOf(reading);
        if (readingLevel <= (shell.MinAutonomy ?? AutonomyDial.Min)) return shell;

        var key = new ActionKey(ActionNamespace.Effect, EffectFor(reading.ActionId).ToWire());
        var action = gate.EvaluateAction(key, dial);
        if (!DialReasons.Contains(action.Reason) || action.IsBreakGlassBypass) return action;

        var level = Math.Max(action.MinAutonomy ?? AutonomyDial.Min, readingLevel);
        return CatalogDefaultToolLoopAutonomyGate.IsAutomated(level, dial)
            ? new ToolLoopGateDecision(ToolLoopGateOutcome.Allowed, key, level, dial, AutonomyGateEvaluator.ReasonAutomated)
            : new ToolLoopGateDecision(ToolLoopGateOutcome.Denied, key, level, dial,
                level == AutonomyDial.AlwaysHuman ? AutonomyGateEvaluator.ReasonAlwaysHuman : AutonomyGateEvaluator.ReasonBelowMinAutonomy);
    }
}
