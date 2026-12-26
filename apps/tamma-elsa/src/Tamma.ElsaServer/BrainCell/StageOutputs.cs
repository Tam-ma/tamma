using System.Text.Json.Nodes;
using Elsa.Workflows;
using Tamma.Activities.BrainCell;
using Tamma.ElsaServer.BrainFlows;

namespace Tamma.ElsaServer.BrainCell;

/// <summary>
/// One field a step's receipt carries: its path in <see cref="StepReceipt"/> (snake case, dots
/// between levels) and a value that lets the run carry on along the straight path.
/// </summary>
public sealed record StageOutput(string Field, JsonNode Passing);

/// <summary>
/// What each step's receipt must carry to pass, declared by the policy that reads it
/// (<c>OutputsOf(stage)</c> next to its rules). A dry run builds its receipts from this, so a flow
/// that uses these policies, or a new policy with its own declarations, needs no list elsewhere.
/// A list is empty when <c>status: succeeded</c> is all the stage needs.
/// </summary>
public static class StageOutputs
{
    /// <summary>The policy behind a flow, by the activity its definition prepares steps with.</summary>
    public static readonly IReadOnlyDictionary<string, Func<string, IReadOnlyList<StageOutput>?>> ByPrepareActivity =
        new Dictionary<string, Func<string, IReadOnlyList<StageOutput>?>>(StringComparer.Ordinal)
        {
            [TypeOf(nameof(DesktopCyclePrepareStepActivity))] = DesktopCyclePolicy.OutputsOf,
            [TypeOf(nameof(DesktopTriagePrepareStepActivity))] = DesktopTriagePolicy.OutputsOf,
            [TypeOf(nameof(DesktopRequirementsPrepareStepActivity))] = DesktopRequirementsPolicy.OutputsOf,
            [TypeOf(nameof(DesktopCodingPrepareStepActivity))] = DesktopCodingPolicy.OutputsOf,
            [TypeOf(nameof(DesktopDebugPrepareStepActivity))] = DesktopDebugPolicy.OutputsOf,
            [TypeOf(nameof(RepoGitPrepareStepActivity))] = RepoGitPolicy.OutputsOf,
        };

    /// <summary>The outputs of <paramref name="stage"/> in <paramref name="flow"/>; null when nothing declares them.</summary>
    public static IReadOnlyList<StageOutput>? For(BrainFlowFile flow, string stage)
    {
        var types = BrainActivityCatalog.ActivityTypesIn(flow.Json).ToList();
        if (types.Contains(CatalogFlowActivities.PrepareTypeName, StringComparer.Ordinal))
            return CatalogFlowPolicy.OutputsOf(flow, stage);

        return types
            .Select(type => ByPrepareActivity.TryGetValue(type, out var of) ? of(stage) : null)
            .FirstOrDefault(outputs => outputs is not null);
    }

    /// <summary>True when <paramref name="outputs"/> requests <c>action_outcome</c>.</summary>
    public static bool RequestsActionOutcome(IReadOnlyList<StageOutput>? outputs)
        => outputs is not null && outputs.Any(o => string.Equals(o.Field, ActionDone.Field, StringComparison.Ordinal));

    /// <summary>Clears the active step's <see cref="DesktopStepMailbox.StepRequestsActionOutcomeProperty"/> marker.</summary>
    public static void ClearStepRequestsActionOutcome(ActivityExecutionContext context)
        => context.WorkflowExecutionContext.Properties.Remove(DesktopStepMailbox.StepRequestsActionOutcomeProperty);

    /// <summary>Records on the workflow instance that step <paramref name="stageId"/> asks for <c>action_outcome</c>, if its requested outputs do.</summary>
    public static void SetStepRequestsActionOutcome(ActivityExecutionContext context, string stageId, IReadOnlyList<StageOutput>? outputs)
        => SetStepRequestsActionOutcome(context, stageId, RequestsActionOutcome(outputs));

    /// <summary>Records on the workflow instance that step <paramref name="stageId"/> asks for <c>action_outcome</c>, if it does.</summary>
    public static void SetStepRequestsActionOutcome(ActivityExecutionContext context, string stageId, bool requestsActionOutcome)
    {
        if (requestsActionOutcome)
            context.WorkflowExecutionContext.Properties[DesktopStepMailbox.StepRequestsActionOutcomeProperty] = stageId;
        else
            ClearStepRequestsActionOutcome(context);
    }

    private static string TypeOf(string activity) => "Tamma.BrainCell." + activity;

    // ── Building blocks for the policies' declarations ──────────────────

    internal static readonly IReadOnlyList<StageOutput> None = Array.Empty<StageOutput>();

    internal static readonly StageOutput TestsPassed = Of("tests_passed", true);
    internal static readonly StageOutput LintPassed = Of("lint_passed", true);
    internal static readonly StageOutput ReviewApproved = Of("review_approved", true);
    internal static readonly StageOutput ActionDone = Of("action_outcome", "done");

    internal static StageOutput Of(string field, JsonNode value) => new(field, value);

    internal static StageOutput Strings(string field, IEnumerable<string> values)
        => new(field, new JsonArray(values.Select(v => (JsonNode)v).ToArray()));

    /// <summary>One non-empty document of each kind (wire names).</summary>
    internal static StageOutput Documents(params string[] kinds) => new("documents", new JsonArray(kinds
        .Select(kind => (JsonNode)new JsonObject { ["kind"] = kind, ["sha256"] = Sha256, ["byte_len"] = 1, ["summary"] = "stub" })
        .ToArray()));

    /// <summary>One hash for every stage: a stage that reports an earlier one again must repeat it.</summary>
    internal static readonly string Sha256 = new('0', 64);

    /// <summary>The stages every flow shares: a capped review's settle and the deferred-findings issue; null for any other.</summary>
    internal static IReadOnlyList<StageOutput>? Shared(string stage) => stage switch
    {
        DesktopReviewSettle.TeamStage => new[]
        {
            Of("settle.votes", new JsonArray(DesktopReviewSettle.SlotsFor(1).Select(slot => (JsonNode)new JsonObject
            {
                ["slot"] = slot, ["account"] = "stub-" + slot, ["model"] = "stub",
                ["vote"] = DesktopReviewSettle.Accept, ["reason"] = "stub", ["red_flag"] = false,
            }).ToArray())),
        },
        DesktopReviewSettle.OrchestratorStage => new[]
        {
            Of("settle.decision", DesktopReviewSettle.Revise),
            Of("settle.reason", "stub"),
            Of("settle.direction", "Take the simplest approach."),
        },
        DesktopFileIssue.Stage => new[]
        {
            ActionDone,
            Of("filed_issue", new JsonObject { ["number"] = 1, ["reused"] = false, ["doc_location"] = "none" }),
        },
        _ => null,
    };
}
