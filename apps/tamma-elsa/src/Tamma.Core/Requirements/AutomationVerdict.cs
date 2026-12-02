using Tamma.Core.Actions;

namespace Tamma.Core.Requirements;

/// <summary>
/// How the governance gate answered for one action the run will request, read without
/// spending a grant or opening an approval (a preview).
/// </summary>
/// <param name="Action">The catalog key wire, e.g. <c>effect:deploy.prod</c>.</param>
/// <param name="Outcome"><c>automated</c> | <c>requires-human</c> | <c>denied</c> | <c>unavailable</c>.</param>
/// <param name="Enforced">False means observe-only: the gate reports but will not block.</param>
/// <param name="AutonomyLevel">The dial position the gate used (recorded for the reader, never branched on).</param>
/// <param name="EffectiveMinAutonomy">The threshold the gate applied (recorded, never branched on).</param>
/// <param name="Reason">The gate's machine-readable reason.</param>
public sealed record ActionPreview(
    string Action,
    string Outcome,
    bool Enforced,
    int AutonomyLevel,
    int EffectiveMinAutonomy,
    string? Reason)
{
    public const string OutcomeAutomated = "automated";
    public const string OutcomeRequiresHuman = "requires-human";
    public const string OutcomeDenied = "denied";
    public const string OutcomeUnavailable = "unavailable";
}

/// <summary>The recorded verdict.</summary>
/// <param name="Verdict"><see cref="AutomationVerdict.FullyAutomatic"/> | <see cref="AutomationVerdict.AutomaticWithCheckpoints"/> | <see cref="AutomationVerdict.NeedsYouFirst"/>.</param>
/// <param name="Clarity">The normalized clarity input.</param>
/// <param name="Checkpoints">Actions or stages that will pause for a person.</param>
/// <param name="Denied">Actions the gate refuses outright.</param>
/// <param name="Reasons">Plain-English reasons, one per finding.</param>
public sealed record AutomationVerdictResult(
    string Verdict,
    string Clarity,
    IReadOnlyList<string> Checkpoints,
    IReadOnlyList<string> Denied,
    IReadOnlyList<string> Reasons);

/// <summary>
/// The up-front answer to "can this run fully automatic?", recorded at intake (and again after
/// clarification). It combines two inputs:
/// <list type="bullet">
///   <item><b>Clarity</b> — whether the request is clear (from the ambiguity score).</item>
///   <item><b>Action preview</b> — the governance gate's answer for each action the run will
///   request. The gate already applies the autonomy dial and the action levels, so this code
///   never reads or compares the dial number.</item>
/// </list>
/// <para>The verdict is ADVISORY. The workflow does not branch on it; the enforcing gates stay
/// authoritative at each action, and the orchestrator decides what to do with the record.</para>
/// </summary>
public static class AutomationVerdict
{
    public const string FullyAutomatic = "fully-automatic";
    public const string AutomaticWithCheckpoints = "automatic-with-checkpoints";
    public const string NeedsYouFirst = "needs-you-first";

    public const string ClarityClear = "clear";
    public const string ClarityClarified = "clarified";
    public const string ClarityUnclear = "unclear";

    /// <summary>
    /// The delivery actions <c>single-issue-cycle</c> requests, as catalog key wires: progress
    /// comments, branch, coding-agent run, PR, un-draft, branch sync, merge to main and the three deploy
    /// stages. Built from the enums so a renamed member is a compile error.
    /// </summary>
    public static IReadOnlyList<string> CycleDeliveryActions { get; } = new[]
    {
        Effect(ExternalEffect.GitIssueComment),
        Effect(ExternalEffect.GitBranchCreate),
        Effect(ExternalEffect.AgentDispatchRun),
        Effect(ExternalEffect.GitPullRequestCreate),
        Effect(ExternalEffect.GitPullRequestSetDraft),
        Effect(ExternalEffect.GitPullRequestSyncBranch),
        Effect(ExternalEffect.GitMergeMain),
        Effect(ExternalEffect.DeployDev),
        Effect(ExternalEffect.DeployStaging),
        Effect(ExternalEffect.DeployProd),
    };

    /// <summary>Decide the verdict. Pure and total; unknown inputs fail toward "a person".</summary>
    public static AutomationVerdictResult Decide(
        string? clarity,
        IEnumerable<ActionPreview> actions,
        IEnumerable<string>? fixedCheckpoints = null)
    {
        var normalizedClarity = clarity is ClarityClear or ClarityClarified ? clarity : ClarityUnclear;
        var checkpoints = new List<string>();
        var denied = new List<string>();
        var reasons = new List<string>();

        if (normalizedClarity == ClarityUnclear)
            reasons.Add("The request is not clear enough yet; it needs clarification first.");

        foreach (var a in actions ?? Array.Empty<ActionPreview>())
        {
            switch (a.Outcome)
            {
                case ActionPreview.OutcomeAutomated:
                    break;
                case ActionPreview.OutcomeRequiresHuman when !a.Enforced:
                case ActionPreview.OutcomeDenied when !a.Enforced:
                    // Observe-only: the gate reports but does not block.
                    break;
                case ActionPreview.OutcomeRequiresHuman:
                    checkpoints.Add(a.Action);
                    reasons.Add($"{a.Action} needs a person's approval.");
                    break;
                case ActionPreview.OutcomeDenied:
                    denied.Add(a.Action);
                    reasons.Add($"{a.Action} is not allowed for this run.");
                    break;
                default:
                    // Unavailable or an answer we do not know: we cannot promise it runs alone.
                    checkpoints.Add(a.Action);
                    reasons.Add($"{a.Action}: the governance answer could not be read, so it may pause.");
                    break;
            }
        }

        foreach (var gate in fixedCheckpoints ?? Array.Empty<string>())
        {
            if (string.IsNullOrWhiteSpace(gate) || checkpoints.Contains(gate)) continue;
            checkpoints.Add(gate);
            reasons.Add($"{gate} always waits for a person in this workflow.");
        }

        var verdict = normalizedClarity == ClarityUnclear || denied.Count > 0
            ? NeedsYouFirst
            : checkpoints.Count > 0 ? AutomaticWithCheckpoints : FullyAutomatic;

        return new AutomationVerdictResult(verdict, normalizedClarity!, checkpoints, denied, reasons);
    }

    private static string Effect(ExternalEffect effect)
        => new ActionKey(ActionNamespace.Effect, effect.ToWire()).ToWire();
}
