using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainCell;

namespace Tamma.ElsaServer.BrainFlows;

/// <summary>
/// The safety floors behind the policy inputs a flow sets: the cell clamps each value into
/// <c>[Min, Max]</c> whatever the definition says, so a flow can only tighten them. Each entry
/// names the constant the policy clamps with, so the two cannot drift; a test feeds every policy
/// out-of-range values and checks it lands on these bounds. Exported in the activity catalog.
/// </summary>
public static class BrainSafetyBounds
{
    public sealed record Bound(int Min, int Max, string? Note = null);

    private const string Cycle = "Tamma.BrainCell.DesktopCycleInitActivity";
    private const string Triage = "Tamma.BrainCell.DesktopTriageInitActivity";
    private const string Coding = "Tamma.BrainCell.DesktopCodingInitActivity";
    private const string Debug = "Tamma.BrainCell.DesktopDebugInitActivity";
    private const string Requirements = "Tamma.BrainCell.DesktopRequirementsInitActivity";

    private const string NoTimeoutNote = "0 or less means no timeout";
    private const string DefaultNote = "0 or less means the default";

    /// <summary>Bounds keyed <c>ActivityType</c> → input name (camelCase, as in the catalog).</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, Bound>> ByActivity =
        new Dictionary<string, IReadOnlyDictionary<string, Bound>>(StringComparer.Ordinal)
        {
            [Cycle] = new Dictionary<string, Bound>(StringComparer.Ordinal)
            {
                ["maxSteps"] = new(1, DesktopCyclePolicy.MaxStepBudget),
                ["maxReviewRounds"] = new(1, DesktopReviewProgress.MaxMaxRounds, DefaultNote),
                ["fanOutDefaultWidth"] = new(2, DesktopCyclePolicy.MaxFanOutWidth),
                ["stageRetriesJson"] = new(0, DesktopCyclePolicy.MaxStageRetries, "each stage's retry count"),
                ["defaultHumanWaitTimeoutSeconds"] = new(1, WaitForHumanResponseActivity.MaxTimeoutSeconds, NoTimeoutNote),
            },
            [Triage] = new Dictionary<string, Bound>(StringComparer.Ordinal)
            {
                ["maxSteps"] = new(1, DesktopTriagePolicy.MaxStepBudget),
                ["maxReviewRounds"] = new(0, DesktopTriagePolicy.MaxReviewRoundLimit),
                ["maxRetries"] = new(0, DesktopTriagePolicy.MaxRetryLimit),
            },
            [Coding] = new Dictionary<string, Bound>(StringComparer.Ordinal)
            {
                ["maxSteps"] = new(1, DesktopCodingPolicy.MaxStepBudget),
                ["maxDebugRounds"] = new(0, DesktopCodingPolicy.MaxDebugRoundLimit),
                ["maxGreenAttempts"] = new(1, 10, DefaultNote),
                ["maxReviewRounds"] = new(1, DesktopReviewProgress.MaxMaxRounds, DefaultNote),
                ["waitTimeoutSeconds"] = new(1, WaitForHumanResponseActivity.MaxTimeoutSeconds, NoTimeoutNote),
            },
            [Debug] = new Dictionary<string, Bound>(StringComparer.Ordinal)
            {
                ["maxIntakeRounds"] = new(0, 10),
                ["maxRetries"] = new(0, 10),
                ["maxReproAttempts"] = new(1, 5, DefaultNote),
                ["maxRounds"] = new(1, 10, DefaultNote),
                ["maxFixRounds"] = new(1, 10, DefaultNote),
                ["maxInstrumentRounds"] = new(0, 5, "below 0 means the default"),
                ["maxReviewRounds"] = new(1, DesktopReviewProgress.MaxMaxRounds, DefaultNote),
                ["waitTimeoutSeconds"] = new(60, WaitForHumanResponseActivity.MaxTimeoutSeconds, NoTimeoutNote),
            },
            [Requirements] = new Dictionary<string, Bound>(StringComparer.Ordinal)
            {
                ["maxRetries"] = new(0, 10),
                ["maxRounds"] = new(1, 10, DefaultNote),
                ["waitTimeoutSeconds"] = new(60, WaitForHumanResponseActivity.MaxTimeoutSeconds, NoTimeoutNote),
            },
        };

    public static Bound? For(string activityType, string inputName)
        => ByActivity.TryGetValue(activityType, out var inputs) && inputs.TryGetValue(inputName, out var b) ? b : null;
}
