using System.Text.RegularExpressions;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The fixed words a client puts in a receipt's notes that have a rule of their own here. All words a client can send are in the
/// contract file <c>client-result-words.v1.json</c>; the ones not named here say there why the receipt's status is enough.
/// </summary>
public static partial class DesktopResultWords
{
    /// <summary>The check right before a push, a pull request or a merge did not pass, so nothing was delivered. What is missing stays on the computer.</summary>
    public const string ChecksBeforeDeliveryFailed = "git_action.premerge_failed";

    /// <summary>The branch no longer has a commit of the run.</summary>
    public const string CommitLost = "git_action.commit_lost";

    /// <summary>Files changed while the checks ran, so their result says nothing.</summary>
    public const string ChangedCheckout = "verify_gate.changed_checkout";

    /// <summary>The base could not be merged in without a conflict. The client took the merge back.</summary>
    public const string SyncConflict = "git_action.sync_conflict";

    /// <summary>There was no change to commit.</summary>
    public const string NothingToCommit = "git_action.nothing_to_commit";

    public static readonly IReadOnlySet<string> WithARule = new HashSet<string>(StringComparer.Ordinal)
        { ChecksBeforeDeliveryFailed, CommitLost, ChangedCheckout, SyncConflict, NothingToCommit };

    /// <summary>Every fixed word a client can send (tamma-desktop v0.1.85).</summary>
    public static readonly IReadOnlySet<string> Known = new HashSet<string>(StringComparer.Ordinal)
    {
        "applied", "approved", "blocked-secret", "cancelled", "clean", "committed", "declined", "done_facts.unsupported",
        "existing_tests_edited", "failed", "file_issue.failed", "file_issue.invalid_call", "file_issue.no_permission",
        "file_issue.no_token", "fixed", "gaps-found", "git_action.commit_lost", "git_action.failed", "git_action.local_branch_ready",
        "git_action.merged_locally_no_pr", "git_action.no_executor", "git_action.no_remote", "git_action.no_workspace",
        "git_action.nothing_to_commit", "git_action.premerge_failed", "git_action.requires_approval", "git_action.sync_conflict",
        "governance.denied", "hash_changed", "hash_missing", "hygiene_action.unsupported", "inputs.invalid_reads_stages",
        "inputs.missing", "inputs.stage_missing", "inputs.stage_truncated", "mcp_tool.no_executor", "mcp_tool.not_approved", "needs-you",
        "no-remote", "no_base_commit", "not-needed", "not-requested", "nothing-to-commit", "nothing-to-propose", "output_invalid",
        "project_probe.unsupported", "prompt.template_invalid", "proposed", "provider_turn.failed",
        "provider_turn.invalid_tool_allowlist", "provider_turn.invalid_turn_budget", "provider_turn.no_executor",
        "provider_turn.no_provider_hub", "provider_turn.no_route", "provider_turn.no_workspace", "provider_turn.restrictions_unenforced",
        "provider_turn.tool_unavailable", "provider_turn.unknown_skill", "pushed", "reported", "review.missing_verdict",
        "review_diff_unreadable", "review_partial", "seats.invalid_directive", "secret-staged", "secret-tracked",
        "secret-tracked-rotate", "skipped", "staged", "step.failed", "tracker_action.denied", "tracker_action.failed",
        "tracker_action.unknown_action", "tracker_action.unsupported", "unsupported", "verify_gate.cancelled",
        "verify_gate.changed_checkout", "verify_gate.no_executor", "verify_gate.no_workspace", "verify_gate.unknown_check",
        "waiting-approval"
    };

    /// <summary>The words a step that did its work can carry: where the change was delivered, and the cell's own words about a step's output.</summary>
    public static readonly IReadOnlySet<string> WithSuccess = new HashSet<string>(StringComparer.Ordinal)
        { "git_action.no_remote", "git_action.merged_locally_no_pr", "git_action.local_branch_ready", "output_invalid", "hash_missing", "hash_changed" };

    /// <summary>
    /// Every known word that can stand beside a success: the ones above, and the outcomes that say something was done or that there was
    /// nothing to do. All others refuse it.
    /// </summary>
    public static readonly IReadOnlySet<string> Harmless = new HashSet<string>(WithSuccess, StringComparer.Ordinal)
    {
        "applied", "approved", "clean", "committed", "fixed", "no-remote", "not-needed", "not-requested", "nothing-to-commit",
        "nothing-to-propose", "proposed", "pushed", "reported", "staged",
    };

    /// <summary>
    /// Every exception to that: a word that one step may name beside a success, because its contract has it as an outcome of that step,
    /// and why it is no refusal there. It counts only together with the same outcome in the receipt. The outcomes about a secret are not
    /// here: git-commit-push ends with them whatever else the receipt says; repo-hygiene goes on to the repair, but only when nothing
    /// else in the receipt refuses the check. A catalog flow has no exception.
    /// </summary>
    public static readonly IReadOnlyDictionary<(string Step, string Word), string> AllowedInStep = new Dictionary<(string, string), string>
    {
        [(RepoGitPolicy.HygieneCheck, "gaps-found")] = "The check ran and found something to propose; the next step is about it.",
        [(RepoGitPolicy.Apply, "skipped")] = "The step changed nothing, and the run ends with that as its outcome.",
    };

    [GeneratedRegex(@"^[a-z][a-z0-9-]*(?:[._][a-z0-9-]+)+$")]
    private static partial Regex WordShape();

    /// <summary>The fixed words in <paramref name="notes"/>, joined as the client joins them; null without one. No other text is kept.</summary>
    public static string? Only(string? notes)
        => notes?.Split("; ").Where(Known.Contains).ToList() is { Count: > 0 } words ? string.Join("; ", words) : null;

    /// <summary>
    /// Whether notes that came with a success say otherwise. Each part is judged by itself, whatever stands beside it: a known word that
    /// is not <see cref="Harmless"/> does, and so does one in the shape of a fixed word (with a dot or an underscore) that is not known
    /// here. Such a receipt proves nothing. Free text says nothing either way, a single hyphenated word included.
    /// </summary>
    /// <param name="allowed">The one other word that this step may name (<see cref="AllowedInStep"/>); null for none.</param>
    public static bool DenySuccess(string? notes, string? allowed = null)
        => notes?.Split(';', StringSplitOptions.TrimEntries).Any(p => p != allowed && !Harmless.Contains(p) && (Known.Contains(p) || WordShape().IsMatch(p))) == true;

    /// <summary>Whether <paramref name="notes"/> are only fixed words, joined as the client joins them, and <paramref name="word"/> is one.</summary>
    public static bool Names(string? notes, string word)
        => notes is not null && notes.Split("; ").Contains(word, StringComparer.Ordinal);
}
