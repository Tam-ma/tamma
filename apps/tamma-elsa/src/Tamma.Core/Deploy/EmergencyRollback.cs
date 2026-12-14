using System.Text.Json;
using System.Text.RegularExpressions;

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

    /// <summary>The longest <c>targetRef</c> accepted (a full SHA-256 commit id is 64).</summary>
    public const int MaxTargetRefLength = 128;

    /// <summary>The longest <c>reason</c> kept; the rest is cut.</summary>
    public const int MaxReasonLength = 500;

    // A commit SHA or a tag/branch-style name: letters, digits, '.', '_', '/', '-', starting
    // with a letter or digit. No spaces, brackets, quotes or shell characters.
    private static readonly Regex TargetRefPattern = new(@"^[A-Za-z0-9][A-Za-z0-9._/-]*$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Whether an explicit <c>targetRef</c> is safe to hand to the rollback agent: empty (no explicit
    /// target), or a commit SHA or tag name. The target goes into a tool-enabled prompt, so anything
    /// that could read as an instruction is refused rather than cleaned up.
    /// </summary>
    public static bool IsValidTargetRef(string? raw)
    {
        var value = raw?.Trim() ?? "";
        if (value.Length == 0) return true;
        return value.Length <= MaxTargetRefLength
            && !value.Contains("..", StringComparison.Ordinal)
            && TargetRefPattern.IsMatch(value);
    }

    /// <summary>
    /// The caller's <c>reason</c> as one short line: line breaks become spaces, square brackets are
    /// dropped (so the text cannot close its <c>[reason]</c> prompt block), and it is cut to
    /// <see cref="MaxReasonLength"/>.
    /// </summary>
    public static string CleanReason(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        var chars = raw.Select(c => c is '\r' or '\n' or '\t' ? ' ' : c).Where(c => c is not ('[' or ']')).ToArray();
        var line = Regex.Replace(new string(chars), @" {2,}", " ").Trim();
        return line.Length > MaxReasonLength ? line[..MaxReasonLength] : line;
    }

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
