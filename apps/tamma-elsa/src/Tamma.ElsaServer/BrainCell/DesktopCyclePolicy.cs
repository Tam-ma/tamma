using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// The cycle state a desktop workflow carries in one persisted variable between steps.
/// Immutable: every transition returns a new value.
/// </summary>
public sealed record DesktopCycleState
{
    /// <summary>Current stage, or a terminal marker (<see cref="DesktopCyclePolicy.Complete"/> / Escalate / Halt).</summary>
    public required string Stage { get; init; }
    public required bool IsChild { get; init; }
    public required string IssueJson { get; init; }

    /// <summary>Revision attempts per retry budget key (verify and repair share "verify").</summary>
    public IReadOnlyDictionary<string, int> Attempts { get; init; } = new Dictionary<string, int>();

    /// <summary>Steps handed out so far (each receipt counts one).</summary>
    public int Steps { get; init; }

    /// <summary>Children to spawn for the implement stage (0 = no fan-out).</summary>
    public int FanOutWidth { get; init; }

    /// <summary>The fan-out already ran once; a review revision re-implements in this instance.</summary>
    public bool FannedOut { get; init; }

    /// <summary>Notes of the previous receipt, quoted into a revision brief.</summary>
    public string? LastNotes { get; init; }

    /// <summary>The current step re-does work the previous receipt did not get accepted.</summary>
    public bool IsRevision { get; init; }

    /// <summary>The last real stage before a terminal marker (the escalation's stage_id).</summary>
    public string? LastStage { get; init; }

    public string? ReasonCode { get; init; }
    public string? Message { get; init; }

    [JsonIgnore]
    public bool IsTerminal => DesktopCyclePolicy.IsTerminalStage(Stage);
}

/// <summary>
/// The deterministic rules of the desktop issue cycle (and its <c>desktop-subtask</c> child):
/// which step each stage hands out, and where each receipt outcome leads. Pure — the
/// workflow is a thin Elsa shell around it, so every branch is unit-testable without Elsa.
///
/// <code>
/// root : plan → implement (or fan-out of desktop-subtask children) → verify ⇄ repair → review → complete
/// child: implement → verify ⇄ repair → complete
/// NeedsRevision / Failed → retry the stage while its budget lasts, else escalate (retries_exhausted / step_failed)
/// review NeedsRevision   → implement again (in this instance)
/// Blocked                → escalate (blocked)
/// fan-in with a child that did not complete → escalate (child_not_completed)
/// more than <see cref="MaxSteps"/> receipts → halt (step_budget_exhausted)
/// </code>
/// </summary>
public static class DesktopCyclePolicy
{
    public const string RootWorkflowId = "desktop-issue-cycle";
    public const string ChildWorkflowId = "desktop-subtask";

    public const string Plan = "plan";
    public const string Implement = "implement";
    public const string Verify = "verify";
    public const string Repair = "repair";
    public const string Review = "review";

    public const string Complete = "@complete";
    public const string Escalate = "@escalate";
    public const string Halt = "@halt";

    /// <summary>Hard ceiling on receipts per instance (well under the gateway's own budget).</summary>
    public const int MaxSteps = 40;

    public const int DefaultFanOutWidth = 2;
    public const int MaxFanOutWidth = 8; // tamma-brain MAX_PENDING_CHILDREN

    public static readonly JsonSerializerOptions StateJson = new(JsonSerializerDefaults.Web);

    public static bool IsTerminalStage(string stage) => stage is Complete or Escalate or Halt;

    // ── Start ───────────────────────────────────────────────────────────

    public static DesktopCycleState Initial(string issueJson, bool isChild)
    {
        var issue = ParseIssue(issueJson);
        return new DesktopCycleState
        {
            Stage = isChild ? Implement : Plan,
            IsChild = isChild,
            IssueJson = BrainCellWire.Serialize(issue),
            FanOutWidth = isChild ? 0 : FanOutWidthFor(issue.Labels),
        };
    }

    /// <summary>
    /// Fan-out is opt-in per issue: label <c>fanout</c>, <c>epic</c> or <c>tamma:fanout</c>
    /// gives <see cref="DefaultFanOutWidth"/> children; <c>fanout:N</c> asks for N (2..8).
    /// </summary>
    public static int FanOutWidthFor(IEnumerable<string> labels)
    {
        var width = 0;
        foreach (var raw in labels)
        {
            var label = raw.Trim().ToLowerInvariant();
            if (label is "fanout" or "epic" or "tamma:fanout")
                width = Math.Max(width, DefaultFanOutWidth);
            else if (label.StartsWith("fanout:", StringComparison.Ordinal)
                     && int.TryParse(label["fanout:".Length..], NumberStyles.None, CultureInfo.InvariantCulture, out var n))
                width = Math.Max(width, Math.Clamp(n, DefaultFanOutWidth, MaxFanOutWidth));
        }
        return width;
    }

    // ── What the current stage hands out ────────────────────────────────

    /// <summary>True when the current stage is the fan-out (root implement, first pass, opted in).</summary>
    public static bool IsFanOutStage(DesktopCycleState s)
        => !s.IsChild && s.Stage == Implement && s.FanOutWidth > 0 && !s.FannedOut;

    /// <summary>The child requests of a fan-out stage, as the mailbox JSON (null otherwise).</summary>
    public static string? FanOutJsonFor(DesktopCycleState s)
    {
        if (!IsFanOutStage(s)) return null;
        var issue = ParseIssue(s.IssueJson);
        var requests = Enumerable.Range(1, s.FanOutWidth).Select(k =>
        {
            var childIssue = new IssueContext
            {
                Title = Truncate($"Part {k}/{s.FanOutWidth}: {issue.Title}", 256),
                Summary = Truncate(
                    $"Implement part {k} of {s.FanOutWidth} of the accepted plan for this issue. "
                    + "Change only what this part needs and keep the other parts' work intact.\n\n"
                    + issue.Summary, 4_000),
                Labels = issue.Labels.Where(l => FanOutWidthFor(new[] { l }) == 0).ToList(),
                Language = issue.Language,
            };
            return new DesktopChildRequest(ChildWorkflowId, "implementer", BrainCellWire.Serialize(childIssue));
        }).ToList();
        return JsonSerializer.Serialize(requests, DesktopStepMailbox.Json);
    }

    /// <summary>The wire <c>InternalStep</c> JSON for the current stage (null for fan-out / terminal).</summary>
    public static string? StepJsonFor(DesktopCycleState s)
        => s.IsTerminal || IsFanOutStage(s) ? null : BrainCellWire.Serialize(StepFor(s));

    public static InternalStep StepFor(DesktopCycleState s)
    {
        var issue = ParseIssue(s.IssueJson);
        var attempt = s.IsRevision
            ? Math.Max(1, s.Attempts.Values.DefaultIfEmpty(0).Max())
            : 0;
        var (role, tier, maxRetries, goal, checks, calls) = s.Stage switch
        {
            Plan => (BrainRole.Planner, ModelTier.Frontier, (byte)2,
                "Read the code the issue touches and write an implementation plan: the files to change, the order, and how each change is tested.",
                new List<string> { "plan lists every file to change", "plan names the tests that prove the change" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Planner, ModelTier.Frontier, new[] { "read", "grep", "glob" }, 24),
                }),
            Implement => (BrainRole.Implementer, ModelTier.Balanced, (byte)3,
                s.IsChild
                    ? "Implement this part of the plan. Keep the change small and add or update tests for it."
                    : "Implement the plan. Keep the change small and add or update tests for it.",
                new List<string> { "code compiles", "new behaviour is covered by tests" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Implementer, ModelTier.Balanced,
                        new[] { "read", "grep", "glob", "edit", "write", "bash" }, 60),
                    new ExactCall.GitAction("commit"),
                }),
            Verify => (BrainRole.Tester, ModelTier.Balanced, (byte)3,
                "Run the build, the tests and the linter, and report each result.",
                new List<string> { "build passes", "tests pass", "lint passes" },
                new List<ExactCall> { new ExactCall.VerifyGate("verify", new[] { "build", "test", "lint" }) }),
            Repair => (BrainRole.Repairer, ModelTier.Balanced, (byte)3,
                "Verification failed. Find the cause from the reported failures and fix it without weakening any test.",
                new List<string> { "the reported failures are fixed", "no test was deleted or skipped" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Repairer, ModelTier.Balanced,
                        new[] { "read", "grep", "glob", "edit", "write", "bash" }, 40),
                    new ExactCall.GitAction("commit"),
                }),
            Review => (BrainRole.Reviewer, ModelTier.Frontier, (byte)2,
                "Review the change against the issue and the plan. Approve it, or list the changes it needs.",
                new List<string> { "every requirement of the issue is met", "review_approved is reported" },
                new List<ExactCall>
                {
                    new ExactCall.ProviderTurn(BrainRole.Reviewer, ModelTier.Frontier, new[] { "read", "grep", "glob" }, 24),
                }),
            _ => throw new InvalidOperationException($"Stage '{s.Stage}' has no step."),
        };

        return new InternalStep
        {
            StageId = s.Stage,
            Role = role,
            RecommendedTier = tier,
            Brief = Brief(s.Stage, issue, goal, attempt, s.LastNotes),
            AcceptanceChecks = checks,
            ExactCalls = calls,
            MaxRetries = maxRetries,
        };
    }

    public static byte MaxRetriesFor(string stage) => stage switch
    {
        Plan => 2,
        Implement => 3,
        Verify or Repair => 3,
        Review => 2,
        _ => 0,
    };

    // ── Where an outcome leads ──────────────────────────────────────────

    /// <summary>
    /// Advances the cycle by one receipt. <paramref name="outcome"/> is a
    /// <see cref="WaitForDesktopStepActivity"/> outcome.
    /// </summary>
    public static DesktopCycleState Advance(DesktopCycleState s, string outcome, string? receiptJson)
    {
        if (s.IsTerminal) return s;
        var wasFanOut = IsFanOutStage(s);
        var next = s with
        {
            Steps = s.Steps + 1,
            LastNotes = NotesOf(receiptJson),
            FannedOut = s.FannedOut || wasFanOut,
        };

        if (next.Steps > MaxSteps)
            return Terminal(next, Halt, "step_budget_exhausted", $"More than {MaxSteps} steps without finishing.");

        if (wasFanOut)
            return outcome == WaitForDesktopStepActivity.OutcomeSucceeded
                ? next with { Stage = Verify }
                : Terminal(next, Escalate, "child_not_completed",
                    "At least one sub-workflow did not complete, so the parts cannot be merged.");

        switch (outcome)
        {
            case WaitForDesktopStepActivity.OutcomeSucceeded:
                return next with
                {
                    IsRevision = false,
                    Stage = s.Stage switch
                    {
                        Plan => Implement,
                        Implement => Verify,
                        Repair => Verify,
                        Verify => s.IsChild ? Complete : Review,
                        Review => Complete,
                        _ => Escalate,
                    },
                };

            case WaitForDesktopStepActivity.OutcomeBlocked:
                return Terminal(next, Escalate, "blocked", $"The {s.Stage} step reported it is blocked.");

            default: // NeedsRevision, Failed (and anything unknown, fail-closed)
            {
                var key = BudgetKey(s.Stage);
                var used = (s.Attempts.TryGetValue(key, out var a) ? a : 0) + 1;
                var attempts = new Dictionary<string, int>(s.Attempts) { [key] = used };
                next = next with { Attempts = attempts };
                if (used > MaxRetriesFor(s.Stage))
                {
                    var failed = outcome == WaitForDesktopStepActivity.OutcomeFailed;
                    return Terminal(next, Escalate,
                        failed ? "step_failed" : "retries_exhausted",
                        $"The {s.Stage} stage did not succeed after {used} attempts.");
                }
                return next with
                {
                    IsRevision = true,
                    Stage = s.Stage switch
                    {
                        Verify => Repair,
                        Review => Implement,
                        _ => s.Stage,
                    },
                };
            }
        }
    }

    /// <summary>The terminal mailbox directive for a finished cycle.</summary>
    public static DesktopStepDirective TerminalDirective(DesktopCycleState s) => s.Stage switch
    {
        Complete => new DesktopStepDirective { Kind = DesktopDirectiveKinds.Complete, StageId = "done" },
        Halt => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Halt, StageId = "done",
            ReasonCode = s.ReasonCode ?? "step_budget_exhausted", Message = s.Message ?? "halted",
        },
        _ => new DesktopStepDirective
        {
            Kind = DesktopDirectiveKinds.Escalate, StageId = LastRealStage(s),
            ReasonCode = s.ReasonCode ?? "escalated", Message = s.Message ?? "escalated",
        },
    };

    /// <summary>Wire <c>ChildOutcome</c> of a finished cycle.</summary>
    public static string ChildOutcomeOf(DesktopCycleState s) => s.Stage switch
    {
        Complete => "completed",
        Halt => "halted",
        _ => "escalated",
    };

    // ── Helpers ─────────────────────────────────────────────────────────

    /// <summary>Verify and repair share one budget so a verify ⇄ repair loop cannot run forever.</summary>
    public static string BudgetKey(string stage) => stage == Repair ? Verify : stage;

    public static string Serialize(DesktopCycleState s) => JsonSerializer.Serialize(s, StateJson);

    public static DesktopCycleState Deserialize(string json)
        => JsonSerializer.Deserialize<DesktopCycleState>(json, StateJson)
           ?? throw new InvalidOperationException("Empty desktop cycle state.");

    public static IssueContext ParseIssue(string? issueJson)
    {
        if (string.IsNullOrWhiteSpace(issueJson))
            throw new InvalidOperationException("Desktop cycle requires an issue.");
        return BrainCellWire.Deserialize<IssueContext>(issueJson);
    }

    private static DesktopCycleState Terminal(DesktopCycleState s, string stage, string reason, string message)
        => s with { Stage = stage, ReasonCode = reason, Message = message, LastStage = s.Stage };

    private static string LastRealStage(DesktopCycleState s) => s.LastStage ?? "done";

    private static string? NotesOf(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("notes", out var n) && n.ValueKind == JsonValueKind.String
                ? Truncate(n.GetString()!, 2_000)
                : null;
        }
        catch (JsonException) { return null; }
    }

    private static string Brief(string stage, IssueContext issue, string goal, int attempt, string? lastNotes)
    {
        var sb = new StringBuilder();
        sb.Append("# ").Append(char.ToUpperInvariant(stage[0])).Append(stage[1..]).Append("\n\n");
        sb.Append(goal).Append("\n\n");
        sb.Append("## Issue\n\n**").Append(Truncate(issue.Title, 256)).Append("**\n\n");
        if (!string.IsNullOrWhiteSpace(issue.Summary)) sb.Append(Truncate(issue.Summary, 4_000)).Append("\n\n");
        if (issue.Labels.Count > 0) sb.Append("Labels: ").Append(string.Join(", ", issue.Labels.Take(16))).Append('\n');
        if (!string.IsNullOrWhiteSpace(issue.Language)) sb.Append("Language: ").Append(issue.Language).Append('\n');
        if (attempt > 0)
        {
            sb.Append("\n## Revision ").Append(attempt.ToString(CultureInfo.InvariantCulture)).Append("\n\n");
            sb.Append("The previous attempt was not accepted. Address the findings before anything else.\n");
            if (!string.IsNullOrWhiteSpace(lastNotes)) sb.Append("\nPrevious notes:\n\n> ").Append(lastNotes.Replace("\n", "\n> ")).Append('\n');
        }
        return sb.ToString();
    }

    private static string Truncate(string s, int max) => s.Length <= max ? s : s[..max];
}
