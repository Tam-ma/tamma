using System.Text.Json;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Persisted state of a <c>git-commit-push</c> or <c>repo-hygiene</c> run. Holds step ids,
/// outcomes and counts only — never paths, file names or commit messages.
/// </summary>
public sealed record RepoGitState
{
    public required string WorkflowId { get; init; }
    public required string Step { get; init; }

    /// <summary>The workflow outcome once the run is over; null while it runs.</summary>
    public string? Outcome { get; init; }

    /// <summary>The step whose outcome ended the run (for the failure event type).</summary>
    public string? EndedAtStep { get; init; }

    /// <summary>repo-hygiene: a secret is already tracked, so it stays in history after any fix.</summary>
    public bool SecretTracked { get; init; }

    public int Secret { get; init; }
    public int Generated { get; init; }
    public int Local { get; init; }
    public int RulesAdded { get; init; }
    public int FilesUntracked { get; init; }

    public bool IsTerminal => Outcome is not null;
}

/// <summary>Counts and outcome read from one client receipt.</summary>
public sealed record RepoGitReceipt(
    string Outcome, int? Secret = null, int? Generated = null, int? Local = null,
    int? RulesAdded = null, int? FilesUntracked = null);

/// <summary>
/// The routing rules of the two repo-hygiene workflows (contract v1,
/// TammaDesktop <c>docs/spec/REPO-HYGIENE-CONTRACT.md</c>). Pure, so every route is unit-tested.
///
/// <list type="bullet">
///   <item><c>git-commit-push</c>: <c>stage → hygiene-check → approve → commit → push → report</c>.</item>
///   <item><c>repo-hygiene</c>: <c>hygiene-check → propose → approve → apply → report</c>.</item>
/// </list>
///
/// Every step except <c>approve</c> runs on the client that holds the checkout. A staged
/// secret ends <c>git-commit-push</c> as <c>blocked-secret</c> before <c>approve</c>, so no
/// approval can override it. An unknown step outcome fails closed.
/// </summary>
public static class RepoGitPolicy
{
    public const string GitCommitPushId = "git-commit-push";
    public const string RepoHygieneId = "repo-hygiene";

    // Step ids.
    public const string Stage = "stage";
    public const string HygieneCheck = "hygiene-check";
    public const string Propose = "propose";
    public const string Approve = "approve";
    public const string Apply = "apply";
    public const string Commit = "commit";
    public const string Push = "push";

    // Approval choices offered to the human.
    public const string ChoiceApprove = "approve";
    public const string ChoiceDecline = "decline";

    /// <summary>git-commit-push workflow outcomes.</summary>
    public static class GitOutcomes
    {
        public const string Committed = "committed";
        public const string Pushed = "pushed";
        public const string NothingToCommit = "nothing-to-commit";
        public const string BlockedSecret = "blocked-secret";
        public const string Declined = "declined";
        public const string Failed = "failed";
    }

    /// <summary>repo-hygiene workflow outcomes.</summary>
    public static class HygieneOutcomes
    {
        public const string Clean = "clean";
        public const string Fixed = "fixed";
        public const string NeedsYou = "needs-you";
        public const string SecretTrackedRotate = "secret-tracked-rotate";
        public const string Failed = "failed";
    }

    public static RepoGitState Initial(string workflowId) => workflowId switch
    {
        GitCommitPushId => new RepoGitState { WorkflowId = workflowId, Step = Stage },
        RepoHygieneId => new RepoGitState { WorkflowId = workflowId, Step = HygieneCheck },
        _ => throw new ArgumentOutOfRangeException(nameof(workflowId), workflowId, "unknown repo workflow"),
    };

    /// <summary>The approval step's outcome from the human wait.</summary>
    public static string ApprovalOutcome(string? choice, bool timedOut)
        => !timedOut && string.Equals(choice, ChoiceApprove, StringComparison.Ordinal) ? "approved" : "declined";

    /// <summary>
    /// Reads a receipt JSON: the contract <c>outcome</c> string plus counts. A missing
    /// receipt, a <c>failed</c> status or a missing outcome reads as <c>failed</c>.
    /// </summary>
    public static RepoGitReceipt ReadReceipt(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return new RepoGitReceipt("failed");
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return new RepoGitReceipt("failed");
            if (root.TryGetProperty("status", out var status) && status.ValueKind == JsonValueKind.String
                && status.GetString() == "failed")
                return new RepoGitReceipt("failed");
            var outcome = root.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String
                ? o.GetString()
                : null;
            int? counts(string name) =>
                root.TryGetProperty("counts", out var c) && c.ValueKind == JsonValueKind.Object
                && c.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number
                    ? n.GetInt32() : null;
            int? number(string name) =>
                root.TryGetProperty(name, out var n) && n.ValueKind == JsonValueKind.Number ? n.GetInt32() : null;
            return new RepoGitReceipt(
                string.IsNullOrWhiteSpace(outcome) ? "failed" : outcome!,
                counts("secret"), counts("generated"), counts("local"),
                number("rules_added"), number("files_untracked"));
        }
        catch (JsonException)
        {
            return new RepoGitReceipt("failed");
        }
    }

    /// <summary>Moves the run on from <paramref name="s"/>'s current step given that step's outcome.</summary>
    public static RepoGitState Advance(RepoGitState s, RepoGitReceipt r)
    {
        if (s.IsTerminal) return s;
        var withCounts = s with
        {
            Secret = r.Secret ?? s.Secret,
            Generated = r.Generated ?? s.Generated,
            Local = r.Local ?? s.Local,
            RulesAdded = r.RulesAdded ?? s.RulesAdded,
            FilesUntracked = r.FilesUntracked ?? s.FilesUntracked,
        };
        return s.WorkflowId == GitCommitPushId ? AdvanceGit(withCounts, r.Outcome) : AdvanceHygiene(withCounts, r.Outcome);
    }

    private static RepoGitState AdvanceGit(RepoGitState s, string outcome) => (s.Step, outcome) switch
    {
        // Fail closed: a secret count blocks even if the outcome string says otherwise.
        (HygieneCheck, _) when s.Secret > 0 => End(s, GitOutcomes.BlockedSecret),
        (Stage, "staged") => s with { Step = HygieneCheck },
        (Stage, "nothing-to-commit") => End(s, GitOutcomes.NothingToCommit),
        (HygieneCheck, "clean" or "gaps-found") => s with { Step = Approve },
        // Any secret in the change ends the run before approval: approval can never override it.
        (HygieneCheck, "secret-staged" or "secret-tracked") => End(s, GitOutcomes.BlockedSecret),
        (Approve, "approved") => s with { Step = Commit },
        (Approve, _) => End(s, GitOutcomes.Declined),
        (Commit, "committed") => s with { Step = Push },
        (Push, "pushed") => End(s, GitOutcomes.Pushed),
        (Push, "not-requested") => End(s, GitOutcomes.Committed),
        (Push, "blocked-secret") => End(s, GitOutcomes.BlockedSecret),
        _ => End(s, GitOutcomes.Failed),
    };

    private static RepoGitState AdvanceHygiene(RepoGitState s, string outcome) => (s.Step, outcome) switch
    {
        (HygieneCheck, "clean") => End(s, HygieneOutcomes.Clean),
        (HygieneCheck, "gaps-found") => s with { Step = Propose },
        (HygieneCheck, "secret-staged" or "secret-tracked") => s with { Step = Propose, SecretTracked = true },
        (Propose, "proposed") => s with { Step = Approve },
        (Propose, "nothing-to-propose") => End(s, s.SecretTracked ? HygieneOutcomes.SecretTrackedRotate : HygieneOutcomes.Clean),
        (Approve, "approved") => s with { Step = Apply },
        (Approve, _) => End(s, HygieneOutcomes.NeedsYou),
        // secret-tracked-rotate wins over fixed: the secret stays in history.
        (Apply, "applied") => End(s, s.SecretTracked ? HygieneOutcomes.SecretTrackedRotate : HygieneOutcomes.Fixed),
        (Apply, "skipped") => End(s, HygieneOutcomes.NeedsYou),
        _ => End(s, HygieneOutcomes.Failed),
    };

    private static RepoGitState End(RepoGitState s, string outcome) => s with { Outcome = outcome, EndedAtStep = s.Step };

    /// <summary>The wire <c>InternalStep</c> the client executes for the current step.</summary>
    public static InternalStep StepFor(RepoGitState s) => new()
    {
        StageId = s.Step,
        Role = BrainRole.Orchestrator,
        RecommendedTier = ModelTier.Fast,
        Brief = s.Step switch
        {
            Stage => "Stage the changes to commit. Report staged or nothing-to-commit.",
            HygieneCheck => "Run the shared secret-path check over the repository and the staged paths. Report counts only.",
            Propose => "Propose .gitignore additions and files to untrack. Report counts only.",
            Apply => "Apply the approved .gitignore additions and untrack the approved files. Do not rewrite history.",
            Commit => "Commit the staged changes.",
            Push => "Push the commit if the run asked for it. Recheck the pushed paths against the secret-path list first.",
            _ => s.Step,
        },
        ExactCalls = new List<ExactCall> { new ExactCall.GitAction(s.Step) },
        MaxRetries = 0,
    };

    public static string? StepJsonFor(RepoGitState s)
        => s.IsTerminal || s.Step == Approve ? null : BrainCellWire.Serialize(StepFor(s));

    public static string ApprovalQuestion(RepoGitState s) => s.WorkflowId == GitCommitPushId
        ? $"Commit the staged changes? Check found {s.Generated} generated and {s.Local} local files."
        : $"Apply the proposed .gitignore rules and untrack the proposed files? Check found {s.Secret} secret, {s.Generated} generated and {s.Local} local files.";

    public const string ApprovalOptionsJson =
        "[{\"id\":\"approve\",\"label\":\"Approve\"},{\"id\":\"decline\",\"label\":\"Decline\"}]";

    /// <summary>The terminal directive the bridge returns once the run is over.</summary>
    public static DesktopStepDirective TerminalDirective(RepoGitState s) => s.Outcome switch
    {
        GitOutcomes.Committed or GitOutcomes.Pushed or GitOutcomes.NothingToCommit
            or HygieneOutcomes.Clean or HygieneOutcomes.Fixed
            => new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "report" },
        GitOutcomes.Declined or HygieneOutcomes.NeedsYou
            => new DesktopStepDirective
            {
                Kind = DesktopDirectiveKinds.NotDelivered, StageId = "report",
                ReasonCode = s.Outcome, Message = s.Outcome,
            },
        _ => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Escalate, StageId = s.EndedAtStep ?? "report",
            ReasonCode = s.Outcome ?? "failed", Message = s.Outcome ?? "failed",
        },
    };

    /// <summary>The DCB event type recorded at <c>report</c>.</summary>
    public static string EventType(RepoGitState s) => (s.WorkflowId, s.Outcome) switch
    {
        (GitCommitPushId, GitOutcomes.Committed) => "GIT.COMMIT.SUCCESS",
        (GitCommitPushId, GitOutcomes.Pushed) => "GIT.PUSH.SUCCESS",
        (GitCommitPushId, GitOutcomes.NothingToCommit) => "GIT.COMMIT.SKIPPED",
        (GitCommitPushId, GitOutcomes.BlockedSecret) => "GIT.COMMIT.BLOCKED",
        (GitCommitPushId, GitOutcomes.Declined) => "GIT.COMMIT.DECLINED",
        (GitCommitPushId, _) => s.EndedAtStep == Push ? "GIT.PUSH.FAILED" : "GIT.COMMIT.FAILED",
        (_, HygieneOutcomes.Clean) => "REPO.HYGIENE.CLEAN",
        (_, HygieneOutcomes.Fixed) => "REPO.HYGIENE.APPLIED",
        (_, HygieneOutcomes.NeedsYou) => "REPO.HYGIENE.DECLINED",
        (_, HygieneOutcomes.SecretTrackedRotate) => "REPO.HYGIENE.SECRET_TRACKED",
        _ => "REPO.HYGIENE.FAILED",
    };

    /// <summary>Event payload: ids, outcome and counts only.</summary>
    public static Dictionary<string, object?> EventData(RepoGitState s, string? runId) => new()
    {
        ["workflowId"] = s.WorkflowId,
        ["runId"] = runId,
        ["outcome"] = s.Outcome,
        ["stepId"] = s.EndedAtStep,
        ["counts"] = new Dictionary<string, int>
        {
            ["secret"] = s.Secret,
            ["generated"] = s.Generated,
            ["local"] = s.Local,
        },
        ["rulesAdded"] = s.RulesAdded,
        ["filesUntracked"] = s.FilesUntracked,
    };

    public static string Serialize(RepoGitState s) => JsonSerializer.Serialize(s);

    public static RepoGitState Deserialize(string? json)
        => string.IsNullOrWhiteSpace(json)
            ? throw new InvalidOperationException("Repo workflow state is not initialised.")
            : JsonSerializer.Deserialize<RepoGitState>(json) ?? throw new InvalidOperationException("null state");
}
