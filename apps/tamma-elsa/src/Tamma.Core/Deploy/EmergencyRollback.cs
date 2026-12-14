using System.Text.Json;

namespace Tamma.Core.Deploy;

/// <summary>
/// Story 41-31 — the <c>emergency-rollback</c> workflow's typed results and its small pure
/// rules. Every run ends with exactly one <see cref="Status"/>; only
/// <see cref="Status.RolledBack"/> means production was rolled back.
/// </summary>
public static class EmergencyRollback
{
    public const string DefinitionId = "emergency-rollback";

    /// <summary>The <c>status</c> output.</summary>
    public static class Status
    {
        /// <summary>The rollback ran and the agent confirmed production is on the target.</summary>
        public const string RolledBack = "rolled_back";

        /// <summary>No known-good release was found in the deploy history. Nothing ran.</summary>
        public const string NoKnownGoodRelease = RollbackTarget.OutcomeNoKnownGood;

        /// <summary>A person rejected the rollback. Nothing ran.</summary>
        public const string Rejected = "rejected";

        /// <summary>Nobody answered within the approval window. Nothing ran.</summary>
        public const string ApprovalTimedOut = "approval_timed_out";

        /// <summary>The action gate refused <c>effect:deploy.rollback</c>. Nothing ran.</summary>
        public const string Denied = "denied";

        /// <summary>The rollback ran and did not confirm success, or the deploy history could not
        /// be read, or the run faulted before a result. The default until a terminal says otherwise.</summary>
        public const string Failed = "failed";

        public static readonly IReadOnlyList<string> All =
            new[] { RolledBack, NoKnownGoodRelease, Rejected, ApprovalTimedOut, Denied, Failed };
    }

    /// <summary>The status for a target that was not resolved: an empty history is
    /// <see cref="Status.NoKnownGoodRelease"/>; an unreadable one is <see cref="Status.Failed"/>.</summary>
    public static string StatusForUnresolved(string? resolverOutcome)
        => resolverOutcome == RollbackTarget.OutcomeNoKnownGood ? Status.NoKnownGoodRelease : Status.Failed;

    /// <summary>
    /// Whether a person must approve. The approval is on by default (<paramref name="requireApproval"/>
    /// defaults to true); a caller can only turn it off when the action gate also lets the
    /// orchestrator decide (<paramref name="gateAutomates"/>). Turning it off alone does nothing.
    /// </summary>
    public static bool NeedsApproval(bool requireApproval, bool gateAutomates) => requireApproval || !gateAutomates;

    /// <summary>Reads <c>requireApproval</c> from workflow input. Anything that is not an explicit
    /// false (missing, unreadable, a string other than "false") keeps the approval on.</summary>
    public static bool ReadRequireApproval(object? raw) => raw switch
    {
        bool b => b,
        JsonElement { ValueKind: JsonValueKind.False } => false,
        JsonElement { ValueKind: JsonValueKind.String } e => !string.Equals(e.GetString()?.Trim(), "false", StringComparison.OrdinalIgnoreCase),
        string s => !string.Equals(s.Trim(), "false", StringComparison.OrdinalIgnoreCase),
        _ => true,
    };
}
