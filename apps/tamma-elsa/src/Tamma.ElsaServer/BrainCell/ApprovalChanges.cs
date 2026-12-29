using System.Text.Json;
using System.Text.Json.Serialization;
using Elsa.Extensions;
using Elsa.Workflows;
using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// "Change something first" on the approval of a commit, push, pull request or merge. The work goes back, and the approval is
/// asked again for what comes out of it. It is the person's wish and not a failure: it counts nowhere, the counts start over,
/// and it can be asked any number of times. What the person wrote stays on the computer. Only for a run whose client declared
/// <see cref="BrainCellCapabilities.ApprovalChanges"/>; in such a run a subtask asks for its own approvals too.
/// </summary>
public static class ApprovalChanges
{
    /// <summary>The option.</summary>
    public const string Choice = "request_changes";

    public const string Label = "Change something first";

    /// <summary>The only value of <c>rework.reason</c>.</summary>
    public const string Reason = "changes_requested";

    /// <summary>Workflow input: true when the client declared the capability (absent otherwise).</summary>
    public const string InputSupported = "approvalChangesSupported";

    /// <summary>The engine a run with this needs: an older cell would take the choice for a "no".</summary>
    public const int SinceEngine = 26;

    public static bool IsSupported(ActivityExecutionContext context)
        => context.TryGetWorkflowInput<bool>(InputSupported, out var supported) && supported;

    public static bool IsChoice(string? choice) => string.Equals(choice?.Trim(), Choice, StringComparison.OrdinalIgnoreCase);

    public static bool IsOffered(PendingHumanWait wait) => wait.Options.Any(o => IsChoice(o.Id));

    /// <summary>The options with this one after <c>approve</c>. It stands for no action, so it is the person's.</summary>
    public static IReadOnlyList<DesktopWaitOption> With(IReadOnlyList<DesktopWaitOption> options)
        => options.Take(1).Append(new DesktopWaitOption(Choice, Label)).Concat(options.Skip(1)).ToList();

    /// <summary>What the step that does the work again is told.</summary>
    public static string NoteFor(string action)
        => $"The person wants a change before the {NameOf(action)}. What they wrote is in the thread on this computer: do that, with tests "
           + "where it changes behaviour, and leave the rest as it is. If it needs no change to the work, change nothing, and say in "
           + "that thread what you looked at or tried and why nothing changed.";

    /// <summary>The line that stays in every later brief, so no later step takes the change back.</summary>
    public static string SaidFor(string action) => $"change asked for before the {NameOf(action)} (the words are in the thread on this computer)";

    /// <summary>The explanation is about the person's own words, so it stays with them: the client shows it beside the question.</summary>
    public const string UnchangedNote = "The work came back without a change. What was tried and why nothing changed is in the thread on this computer. ";

    /// <summary>What the step is told once the person approved its commit.</summary>
    public const string CommitApprovedNote =
        "The person approved the commit. The work is already there: commit it as it is, change nothing else, and report this step again in full.";

    /// <summary>The approval of a commit, in a run that can change something first.</summary>
    /// <param name="stage">The stage whose commit it is.</param>
    /// <param name="seq">The wait's number in the run.</param>
    /// <param name="timeoutSeconds">How long it stays open.</param>
    /// <param name="sentBack">The person wanted a change before: this one is theirs to approve.</param>
    public static PendingHumanWait CommitApproval(string stage, int seq, int timeoutSeconds, bool sentBack = false)
        => CommitApproval(stage, seq, timeoutSeconds) is var wait && sentBack ? wait.ForThePerson() : wait;

    private static PendingHumanWait CommitApproval(string stage, int seq, int timeoutSeconds) => new()
    {
        WaitId = $"wait-{stage}-{seq}",
        Kind = "action_approval",
        Purpose = WaitPurposes.Approval,
        ReasonCode = "action_approval_required",
        Question = $"Approval requested for action 'commit' at stage '{stage}'.",
        Options = With(new[]
        {
            new DesktopWaitOption("approve", "Approve", ActionKey: WaitActions.Commit),
            new DesktopWaitOption("deny", "Deny"),
        }),
        ActionKey = "commit",
        TimeoutSeconds = timeoutSeconds,
        OriginalReasonCode = "action_denied",
    };

    /// <summary>True when the step that did the work again says it changed nothing: <c>changed: false</c>. Left out, nobody knows, and the run goes on.</summary>
    public static bool IsUnchanged(string? receiptJson)
    {
        if (string.IsNullOrWhiteSpace(receiptJson)) return false;
        try
        {
            using var doc = JsonDocument.Parse(receiptJson);
            return doc.RootElement.ValueKind == JsonValueKind.Object
                   && doc.RootElement.TryGetProperty("changed", out var changed) && changed.ValueKind == JsonValueKind.False;
        }
        catch (JsonException) { return false; }
    }

    private static string NameOf(string action) => action switch
    {
        "open_pull_request" => "pull request",
        _ => action,
    };
}

/// <summary>The change the person asked for, while a step works on it.</summary>
/// <param name="WaitId">The approval it was asked at.</param>
/// <param name="Stage">The stage that asked, which asks again when nothing changed.</param>
/// <param name="ActionKey">The action it asked about.</param>
/// <param name="Denied">It was the question about a denied commit.</param>
public sealed record ApprovalRework(string WaitId, string Stage, string ActionKey, bool Denied)
{
    /// <summary>A result came back for it: a step after that is no longer new work, but still about this change.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool Answered { get; init; }

    /// <summary>How the work was accepted, and whether its pull request was open. Both hold again when nothing changed.</summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Acceptance { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool DeliveredViaPr { get; init; }

    /// <summary>What the step says about it; null once a result came back.</summary>
    [JsonIgnore]
    public StepRework? OnStep => Answered ? null : new StepRework { Reason = ApprovalChanges.Reason, WaitId = WaitId };
}

/// <summary>Why a step does the work again (<c>rework</c>). It stays the same when the step is handed out again.</summary>
public sealed record StepRework
{
    [JsonPropertyName("reason")] public required string Reason { get; init; }

    /// <summary>The approval the person answered with <c>request_changes</c>. The client finds their words by it.</summary>
    [JsonPropertyName("wait_id")] public required string WaitId { get; init; }
}
