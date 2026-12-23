using Tamma.Activities.BrainCell;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// Which options of a coded flow's wait the client's Orchestrator may pick (<c>answered_by: auto</c>). Only for a run
/// whose client declared <see cref="BrainCellCapabilities.MarkedAnswers"/>: an older client sends unmarked answers its
/// autonomy level allows, and sends a refused one again for ever, so its waits stay as they were. A deadline changes
/// nothing: when it passes, the wait takes its own expiry path.
/// </summary>
public static class AutomaticAnswers
{
    /// <summary>Stopping the work is always the person's.</summary>
    public const string Abort = "abort";

    /// <summary>True when <paramref name="by"/> may pick <paramref name="choice"/>. A missing author is not a person.</summary>
    public static bool Allows(IEnumerable<DesktopWaitOption>? options, AnsweredBy? by, string choice)
        => by == AnsweredBy.User
           || (by == AnsweredBy.Auto && !IsAbort(choice)
               && options?.Any(o => o.Orchestrator && string.Equals(o.Id, choice, StringComparison.OrdinalIgnoreCase)) == true);

    public static bool IsAbort(string choice) => string.Equals(choice, Abort, StringComparison.OrdinalIgnoreCase);

    /// <summary>The wait's options with the Orchestrator's marked. A wait that is not named here has none.</summary>
    /// <param name="assumptions">What the wait shows as assumed (<see cref="DesktopAssumptions.WaitProperty"/>).</param>
    public static IReadOnlyList<DesktopWaitOption> Mark(string? workflowId, DesktopStepDirective wait, IReadOnlyList<Assumption>? assumptions)
        => (wait.Options ?? Array.Empty<DesktopWaitOption>())
            .Select(o => o with { Orchestrator = !IsAbort(o.Id) && MayPick(workflowId, wait, o.Id, assumptions) })
            .ToList();

    private static bool MayPick(string? workflowId, DesktopStepDirective wait, string option, IReadOnlyList<Assumption>? assumptions)
        => workflowId switch
        {
            DesktopRequirementsPolicy.WorkflowId => (wait.WaitReasonCode, option) switch
            {
                ("clarifying_questions", DesktopRequirementsPolicy.ChoiceAnswer) => true,
                ("requirements_review", DesktopRequirementsPolicy.ChoiceChange) => true,
                ("requirements_review", DesktopRequirementsPolicy.ChoiceApprove) => !MayChangeExisting(wait, assumptions),
                _ => false,
            },
            // More work only. Deferring findings finishes the work as done, and a commit the project's rules hold back is an approval.
            DesktopCodingPolicy.WorkflowId => option == DesktopLoopSettle.ChoiceRetry && wait.WaitReasonCode != "action_needs_approval",
            DesktopDebugPolicy.WorkflowId => option is DesktopDebugPolicy.ChoiceRetry or DesktopDebugPolicy.ChoiceAnswer
                or DesktopDebugPolicy.ChoiceProceed or DesktopDebugPolicy.ChoiceMoreInfo or DesktopDebugPolicy.ChoiceNoRepro,
            _ => false,
        };

    /// <summary>Also when the run went on with assumptions and none was listed: nobody said that they are harmless.</summary>
    private static bool MayChangeExisting(DesktopStepDirective wait, IReadOnlyList<Assumption>? assumptions)
        => assumptions is { Count: > 0 } ? assumptions.Any(a => !a.KeepsExisting) : wait.Assumed == true;
}
