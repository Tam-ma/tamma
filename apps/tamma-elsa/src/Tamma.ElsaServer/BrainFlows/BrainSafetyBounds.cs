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
    /// <summary>An allowed range. With <paramref name="ZeroMeansUnset"/>, 0 or less is a marker (see the note), not a value.</summary>
    public sealed record Bound(int Min, int Max, string? Note = null, bool ZeroMeansUnset = false);

    private const string Cycle = "Tamma.BrainCell.DesktopCycleInitActivity";
    private const string Triage = "Tamma.BrainCell.DesktopTriageInitActivity";
    private const string Coding = "Tamma.BrainCell.DesktopCodingInitActivity";
    private const string Debug = "Tamma.BrainCell.DesktopDebugInitActivity";
    private const string Requirements = "Tamma.BrainCell.DesktopRequirementsInitActivity";
    private const string Catalog = CatalogFlowActivities.InitTypeName;

    private const string NoTimeoutNote = "0 or less means no timeout";
    private const string DefaultNote = "0 or less means the default";

    /// <summary>Bounds keyed <c>ActivityType</c> → input name (camelCase, as in the catalog).</summary>
    public static readonly IReadOnlyDictionary<string, IReadOnlyDictionary<string, Bound>> ByActivity =
        new Dictionary<string, IReadOnlyDictionary<string, Bound>>(StringComparer.Ordinal)
        {
            [Cycle] = new Dictionary<string, Bound>(StringComparer.OrdinalIgnoreCase)
            {
                ["maxSteps"] = new(1, DesktopCyclePolicy.MaxStepBudget),
                ["maxReviewRounds"] = new(1, DesktopReviewProgress.MaxMaxRounds, DefaultNote, true),
                ["fanOutDefaultWidth"] = new(2, DesktopCyclePolicy.MaxFanOutWidth),
                ["stageRetriesJson"] = new(0, DesktopCyclePolicy.MaxStageRetries, "each stage's retry count"),
                ["defaultHumanWaitTimeoutSeconds"] = new(1, WaitForHumanResponseActivity.MaxTimeoutSeconds, NoTimeoutNote, true),
            },
            [Triage] = new Dictionary<string, Bound>(StringComparer.OrdinalIgnoreCase)
            {
                ["maxSteps"] = new(1, DesktopTriagePolicy.MaxStepBudget),
                ["maxReviewRounds"] = new(0, DesktopTriagePolicy.MaxReviewRoundLimit),
                ["maxRetries"] = new(0, DesktopTriagePolicy.MaxRetryLimit),
            },
            [Coding] = new Dictionary<string, Bound>(StringComparer.OrdinalIgnoreCase)
            {
                ["maxSteps"] = new(1, DesktopCodingPolicy.MaxStepBudget),
                ["maxDebugRounds"] = new(0, DesktopCodingPolicy.MaxDebugRoundLimit),
                ["maxGreenAttempts"] = new(1, 10, DefaultNote, true),
                ["maxReviewRounds"] = new(1, DesktopReviewProgress.MaxMaxRounds, DefaultNote, true),
                ["waitTimeoutSeconds"] = new(1, WaitForHumanResponseActivity.MaxTimeoutSeconds, NoTimeoutNote, true),
            },
            [Debug] = new Dictionary<string, Bound>(StringComparer.OrdinalIgnoreCase)
            {
                ["maxIntakeRounds"] = new(0, 10),
                ["maxRetries"] = new(0, 10),
                ["maxReproAttempts"] = new(1, 5, DefaultNote, true),
                ["maxRounds"] = new(1, 10, DefaultNote, true),
                ["maxFixRounds"] = new(1, 10, DefaultNote, true),
                ["maxInstrumentRounds"] = new(0, 5, "below 0 means the default", true),
                ["maxReviewRounds"] = new(1, DesktopReviewProgress.MaxMaxRounds, DefaultNote, true),
                ["waitTimeoutSeconds"] = new(60, WaitForHumanResponseActivity.MaxTimeoutSeconds, NoTimeoutNote, true),
            },
            [Requirements] = new Dictionary<string, Bound>(StringComparer.OrdinalIgnoreCase)
            {
                ["maxRetries"] = new(0, 10),
                ["maxRounds"] = new(1, 10, DefaultNote, true),
                ["maxChangeRounds"] = new(1, 10, "0 or less means maxRounds", true),
                ["waitTimeoutSeconds"] = new(60, WaitForHumanResponseActivity.MaxTimeoutSeconds, NoTimeoutNote, true),
            },
            [Catalog] = new Dictionary<string, Bound>(StringComparer.OrdinalIgnoreCase)
            {
                ["maxSteps"] = new(1, CatalogFlowPolicy.MaxStepBudget, DefaultNote, true),
                ["maxReviseRounds"] = new(0, CatalogFlowPolicy.MaxReviseRounds, "below 0 means the default", true),
            },
        };

    public static Bound? For(string activityType, string inputName)
        => ByActivity.TryGetValue(activityType, out var inputs) && inputs.TryGetValue(inputName, out var b) ? b : null;
}
