using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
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
    public string ProtocolVersion { get; init; } = BrainCellProtocolVersion.V2;

    [JsonIgnore] public bool IsAtLeastV2 => BrainCellProtocolVersion.IsAtLeastV2(ProtocolVersion);
    [JsonIgnore] public bool IsV3 => BrainCellProtocolVersion.IsAtLeastV3(ProtocolVersion);

    /// <summary>The workflow outcome once the run is over; null while it runs.</summary>
    public string? Outcome { get; init; }

    /// <summary>The step whose outcome ended the run (for the failure event type).</summary>
    public string? EndedAtStep { get; init; }

    /// <summary>The commit step committed and reported a secret all the same.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingDefault)]
    public bool CommitMade { get; init; }

    public bool PushOnly { get; init; }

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
    int? RulesAdded = null, int? FilesUntracked = null)
{
    /// <summary>False when the check found a secret and something else about it failed: what it found is told, and nothing is built on it.</summary>
    public bool CheckCounts { get; init; } = true;
}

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
    public const string AgentCommitTrigger = "agent-commit";
    public const string AgentPushTrigger = "agent-push";
    public const string TriggerInput = "trigger";
    /// <summary>Workflow output: the typed outcome string.</summary>
    public const string OutcomeOutput = "outcome";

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

    public static bool IsRepoWorkflow(string? workflowId) => workflowId is GitCommitPushId or RepoHygieneId;

    public static RepoGitState Initial(string workflowId, bool pushOnly = false, string? protocolVersion = null) => workflowId switch
    {
        GitCommitPushId => new RepoGitState
        {
            WorkflowId = workflowId,
            Step = pushOnly ? Push : Stage,
            PushOnly = pushOnly,
            ProtocolVersion = BrainCellProtocolVersion.Normalize(protocolVersion ?? BrainCellProtocolVersion.V2),
        },
        RepoHygieneId => new RepoGitState
        {
            WorkflowId = workflowId,
            Step = HygieneCheck,
            ProtocolVersion = BrainCellProtocolVersion.Normalize(protocolVersion ?? BrainCellProtocolVersion.V2),
        },
        _ => throw new ArgumentOutOfRangeException(nameof(workflowId), workflowId, "unknown repo workflow"),
    };

    /// <summary>What a passing receipt of <paramref name="step"/> carries (<see cref="StageOutputs"/>); null for an unknown step.</summary>
    public static IReadOnlyList<StageOutput>? OutputsOf(string step)
    {
        var outcome = step switch
        {
            Stage => "staged",
            HygieneCheck => "clean",
            Propose => "proposed",
            Apply => "applied",
            Commit => "committed",
            Push => "pushed",
            _ => null,
        };
        return outcome is null ? null : new[]
        {
            StageOutputs.ActionDone,
            StageOutputs.Of("outcome", outcome),
            StageOutputs.Of("counts", new JsonObject { ["secret"] = 0, ["generated"] = 0, ["local"] = 0 }),
        };
    }

    /// <summary>The approval step's outcome from the human wait.</summary>
    public static string ApprovalOutcome(string? choice, bool timedOut)
        => !timedOut && string.Equals(choice, ChoiceApprove, StringComparison.Ordinal) ? "approved" : "declined";

    // Project onto the repo workflow contract before passing the input to Elsa.
    // The generic receipt also accepts notes, document summaries and arbitrary action keys.
    public static string ReceiptJsonFor(string step, StepReceipt receipt)
    {
        var secret = (step, receipt.Outcome) is (HygieneCheck, "secret-staged" or "secret-tracked") or (Push, "blocked-secret");
        // A success whose fixed words say otherwise is none. A step that found a secret may also call itself blocked by it.
        var allowed = receipt.Outcome is { } own && (secret || DesktopResultWords.AllowedInStep.ContainsKey((step, own))) ? own : null;
        var stands = (receipt.Status == ReceiptStatus.Succeeded || (secret && receipt.Status == ReceiptStatus.Blocked))
            && receipt.ActionOutcome is (null or ActionOutcome.Done)
            && !DesktopResultWords.DenySuccess(receipt.Notes, allowed);
        var outcome = (step, receipt.Outcome) switch
        {
            // What was found is told in any case; whether the check counts goes with it.
            _ when secret => receipt.Outcome,
            _ when !stands => "failed",
            (Stage, "staged" or "nothing-to-commit") or (HygieneCheck, "clean" or "gaps-found")
                or (Propose, "proposed" or "nothing-to-propose") or (Apply, "applied" or "skipped" or "proposal-changed")
                or (Commit, "committed") or (Push, "pushed" or "not-requested") => receipt.Outcome,
            _ => "failed",
        };
        var counts = new Dictionary<string, int>();
        foreach (var category in new[] { "secret", "generated", "local" })
        {
            if (receipt.Counts?.TryGetValue(category, out var count) == true && count >= 0)
                counts[category] = count;
        }
        return BrainCellWire.Serialize(new
        {
            status = outcome switch
            {
                "failed" => "failed",
                "secret-staged" or "secret-tracked" or "blocked-secret" => "blocked",
                _ => "succeeded",
            },
            outcome,
            check_counts = secret && !stands ? false : (bool?)null,
            counts,
            rules_added = receipt.RulesAdded is >= 0 ? receipt.RulesAdded : null,
            files_untracked = receipt.FilesUntracked is >= 0 ? receipt.FilesUntracked : null,
        });
    }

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
            var outcome = root.TryGetProperty("outcome", out var o) && o.ValueKind == JsonValueKind.String
                ? o.GetString()
                : null;
            var status = root.TryGetProperty("status", out var statusValue) && statusValue.ValueKind == JsonValueKind.String
                ? statusValue.GetString()
                : null;
            var isSecretBlock = status == "blocked" && outcome is "secret-staged" or "secret-tracked" or "blocked-secret";
            if (status != "succeeded" && !isSecretBlock)
                outcome = "failed";
            static int? nonnegative(JsonElement n) =>
                n.ValueKind == JsonValueKind.Number && n.TryGetInt32(out var value) && value >= 0 ? value : null;
            int? counts(string name) =>
                root.TryGetProperty("counts", out var c) && c.ValueKind == JsonValueKind.Object
                && c.TryGetProperty(name, out var n) ? nonnegative(n) : null;
            int? number(string name) =>
                root.TryGetProperty(name, out var n) ? nonnegative(n) : null;
            return new RepoGitReceipt(
                string.IsNullOrWhiteSpace(outcome) ? "failed" : outcome!,
                counts("secret"), counts("generated"), counts("local"),
                number("rules_added"), number("files_untracked"))
            {
                CheckCounts = !(root.TryGetProperty("check_counts", out var stands) && stands.ValueKind == JsonValueKind.False),
            };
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
        return s.WorkflowId == GitCommitPushId ? AdvanceGit(withCounts, r.Outcome) : AdvanceHygiene(withCounts, r);
    }

    private static RepoGitState AdvanceGit(RepoGitState s, string outcome) => (s.Step, outcome) switch
    {
        // Fail closed: a secret count blocks even if the outcome string says otherwise.
        (HygieneCheck or Commit or Push, _) when s.Secret > 0 => End(s with { CommitMade = s.Step == Commit && outcome == "committed" }, GitOutcomes.BlockedSecret),
        (Stage, "staged") => s with { Step = HygieneCheck },
        (Stage, "nothing-to-commit") => End(s, GitOutcomes.NothingToCommit),
        (HygieneCheck, "clean" or "gaps-found") => s with { Step = Approve },
        // Any secret in the change ends the run before approval: approval can never override it.
        (HygieneCheck, "secret-staged" or "secret-tracked") => End(s, GitOutcomes.BlockedSecret),
        (Approve, "approved") => s with { Step = Commit },
        (Approve, _) => End(s, GitOutcomes.Declined),
        (Commit, "committed") => s with { Step = Push },
        (Push, "pushed") => End(s, GitOutcomes.Pushed),
        (Push, "not-requested") when !s.PushOnly => End(s, GitOutcomes.Committed),
        (Push, "blocked-secret") => End(s, GitOutcomes.BlockedSecret),
        _ => End(s, GitOutcomes.Failed),
    };

    private static RepoGitState AdvanceHygiene(RepoGitState s, RepoGitReceipt r) => (s.Step, r.Outcome) switch
    {
        // Nothing is proposed after a check that does not count, and the end says that a secret has to be replaced.
        (HygieneCheck, "secret-staged" or "secret-tracked") when !r.CheckCounts => End(s, HygieneOutcomes.SecretTrackedRotate),
        (HygieneCheck, "clean") => End(s, HygieneOutcomes.Clean),
        (HygieneCheck, "gaps-found") => s with { Step = Propose },
        (HygieneCheck, "secret-staged") => s with { Step = Propose },
        (HygieneCheck, "secret-tracked") => s with { Step = Propose, SecretTracked = true },
        (Propose, "proposed") => s with { Step = Approve },
        (Propose, "nothing-to-propose") or (Approve, "declined") or (Apply, "skipped") => End(s, HygieneOutcomes.NeedsYou),
        (Approve, "approved") => s with { Step = Apply },
        (Apply, "proposal-changed") => s with { Step = Propose },
        (Apply, "applied") => End(s, HygieneOutcomes.Fixed),
        _ => End(s, HygieneOutcomes.Failed),
    };

    /// <summary>
    /// The one place a run ends. After a tracked secret no end reads as done or as open work: it stays in history after any fix.
    /// A failed run stays failed; <see cref="EndText"/> tells the secret beside it.
    /// </summary>
    private static RepoGitState End(RepoGitState s, string outcome) => s with
    {
        Outcome = s.SecretTracked && outcome != HygieneOutcomes.Failed ? HygieneOutcomes.SecretTrackedRotate : outcome,
        EndedAtStep = s.Step,
    };

    /// <summary>Instance property: <c>"true"</c> once <see cref="SecretToReplace"/> holds, for an end that comes from outside the workflow.</summary>
    public const string SecretToReplaceProperty = "Tamma:BrainCell:SecretToReplace";

    /// <summary>The check found a secret that has to be replaced, whatever becomes of the run.</summary>
    public static bool SecretToReplace(RepoGitState s) => s.SecretTracked || s.Outcome == HygieneOutcomes.SecretTrackedRotate;

    /// <summary>The text of any end of a run: what ended it and, when there is one, the secret that has to be replaced.</summary>
    public static string EndText(string text, bool secretToReplace)
        => secretToReplace ? $"{text.TrimEnd('.')}. A secret was found in the repository and has to be replaced." : text;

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
            Commit => "Commit only the approved staged snapshot. Recheck its paths locally before writing. "
                + "If a secret is present, report failed and the secret count. If the approval is stale, do not commit.",
            Push => "Push the commit if the run asked for it. Recheck the pushed paths against the secret-path list first.",
            _ => s.Step,
        },
        // The existing unscoped commit and push actions belong to the issue cycle.
        // They must never serve as a fallback for a client without the repo safety checks.
        ExactCalls = new List<ExactCall>
        {
            new ExactCall.GitAction(s.Step is Commit or Push ? $"{s.WorkflowId}.{s.Step}" : s.Step),
        },
        MaxRetries = 0,
    };

    public static string? StepJsonFor(RepoGitState s)
        => s.IsTerminal || s.Step == Approve ? null : BrainCellWire.Serialize(StepFor(s));

    public static string ApprovalQuestion(RepoGitState s) => s.WorkflowId == GitCommitPushId
        ? $"Commit the staged changes? Check found {s.Generated} generated and {s.Local} local files."
        : $"Apply the proposed .gitignore rules and untrack the proposed files? Check found {s.Secret} secret, {s.Generated} generated and {s.Local} local files.";

    /// <summary>The action the approval is for. The push asks for its own on the client; a run that only pushes never gets here.</summary>
    public static string ApprovalActionOf(RepoGitState s) => s.WorkflowId == GitCommitPushId ? WaitActions.RepoCommit : WaitActions.RepoHygiene;

    /// <summary>True for <see cref="ApprovalActionOf"/>. A wait from before it names the flow, which is no action.</summary>
    public static bool IsApprovalAction(string? key) => key is WaitActions.RepoHygiene or WaitActions.RepoCommit;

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
            ReasonCode = s.Outcome ?? "failed", Message = EndText(s.Outcome ?? "failed", SecretToReplace(s)),
        },
    };

    /// <summary>The DCB event type recorded at <c>report</c>.</summary>
    public static string EventType(RepoGitState s) => (s.WorkflowId, s.Outcome) switch
    {
        (GitCommitPushId, GitOutcomes.Committed) => "GIT.COMMIT.SUCCESS",
        (GitCommitPushId, GitOutcomes.Pushed) => "GIT.PUSH.SUCCESS",
        (GitCommitPushId, GitOutcomes.NothingToCommit) => "GIT.COMMIT.SKIPPED",
        // Found at the push, or by a commit step that did commit: the commit is already made.
        (GitCommitPushId, GitOutcomes.BlockedSecret) => s.EndedAtStep == Push || s.CommitMade ? "GIT.PUSH.BLOCKED" : "GIT.COMMIT.BLOCKED",
        (GitCommitPushId, GitOutcomes.Declined) => "GIT.COMMIT.DECLINED",
        (GitCommitPushId, _) => s.EndedAtStep == Push ? "GIT.PUSH.FAILED" : "GIT.COMMIT.FAILED",
        (_, HygieneOutcomes.Clean) => "REPO.HYGIENE.CLEAN",
        (_, HygieneOutcomes.Fixed) => "REPO.HYGIENE.APPLIED",
        // Nothing to propose: nobody was asked. Skipped after an approval: nobody declined.
        (_, HygieneOutcomes.NeedsYou) => s.EndedAtStep is Propose or Apply ? "REPO.HYGIENE.NEEDS_YOU" : "REPO.HYGIENE.DECLINED",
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
